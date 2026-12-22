using System.Text;
using System.Text.Json;
using SsrEmulator.Models;

namespace SsrEmulator.Core;

public sealed class ProtocolEngine
{
    public const byte STX = 0x02;
    public const byte ETX = 0x03;
    public const byte EOT = 0x04;
    public const byte ENQ = 0x05;
    public const byte ACK = 0x06;
    public const byte NAK = 0x15;

    private readonly SsrStore _store;
    private readonly Action<byte[]> _sendBytes;
    private readonly object _sync = new();
    private readonly Dictionary<string, List<byte>> _sessionBuffers = new();
    private readonly Dictionary<string, List<byte>> _sessionRaw = new();
    private readonly Dictionary<string, System.Threading.Timer> _idleTimers = new();

    public event Action<CaptureEvent>? CaptureEventLogged;
    public event Action? DataChanged;

    public ProtocolEngine(SsrStore store, Action<byte[]> sendBytes)
    {
        _store = store;
        _sendBytes = sendBytes;
    }

    public static byte[] BuildRefFrame(byte cmd, object payloadObj)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
        int len = 1 + body.Length;
        var core = new byte[4 + body.Length + 1];
        core[0] = STX;
        core[1] = (byte)((len >> 8) & 0xFF);
        core[2] = (byte)(len & 0xFF);
        core[3] = cmd;
        Buffer.BlockCopy(body, 0, core, 4, body.Length);
        core[^1] = ETX;
        ushort crc = ProtocolAnalyzer.Crc16Ccitt(core.AsSpan(1), 0xFFFF);
        var full = new byte[core.Length + 2];
        Buffer.BlockCopy(core, 0, full, 0, core.Length);
        full[^2] = (byte)((crc >> 8) & 0xFF);
        full[^1] = (byte)(crc & 0xFF);
        return full;
    }

    public static List<(byte Cmd, JsonElement Payload, byte[] Raw)> ParseRefFrames(List<byte> buf)
    {
        var results = new List<(byte, JsonElement, byte[])>();
        while (true)
        {
            int stxIdx = buf.IndexOf(STX);
            if (stxIdx < 0) break;
            if (stxIdx > 0) buf.RemoveRange(0, stxIdx);
            if (buf.Count < 7) break;

            int length = (buf[1] << 8) | buf[2];
            int totalLen = 3 + length + 3;
            if (totalLen > 8192)
            {
                buf.RemoveAt(0);
                continue;
            }
            if (buf.Count < totalLen) break;

            var cand = buf.Take(totalLen).ToArray();
            if (cand[3 + length] != ETX)
            {
                buf.RemoveAt(0);
                continue;
            }
            ushort recvCrc = (ushort)((cand[^2] << 8) | cand[^1]);
            ushort calcCrc = ProtocolAnalyzer.Crc16Ccitt(cand.AsSpan(1, cand.Length - 3), 0xFFFF);
            if (recvCrc != calcCrc)
            {
                buf.RemoveAt(0);
                continue;
            }

            byte cmd = cand[3];
            var jsonStr = Encoding.UTF8.GetString(cand, 4, length - 1);
            using var doc = JsonDocument.Parse(jsonStr);
            results.Add((cmd, doc.RootElement.Clone(), cand));
            buf.RemoveRange(0, totalLen);
        }
        return results;
    }

    public void OnSessionOpen(string sessionId, string transport, string banner)
    {
        var cfg = _store.GetConfig();
        _store.CreateSession(sessionId, transport, cfg.ProtocolMode);
        var ev = _store.AppendEvent(sessionId, "EVENT", Array.Empty<byte>(), $"Conectado: {banner} (modo={cfg.ProtocolMode})");
        lock (_sync)
        {
            _sessionBuffers[sessionId] = new List<byte>();
            _sessionRaw[sessionId] = new List<byte>();
        }
        CaptureEventLogged?.Invoke(ev);
        DataChanged?.Invoke();

        if (cfg.ProtocolMode == "auto_reply")
        {
            TriggerRules(sessionId, "on_connect", Array.Empty<byte>());
        }
        else if (cfg.ProtocolMode == "ssr_emulator")
        {
            Transmit(sessionId, new[] { ENQ }, "SSR pronto (ENQ 0x05)");
        }
    }

    public void OnSessionClose(string sessionId, string reason)
    {
        byte[] allRx;
        lock (_sync)
        {
            if (_idleTimers.Remove(sessionId, out var t)) t.Dispose();
            allRx = _sessionRaw.Remove(sessionId, out var r) ? r.ToArray() : Array.Empty<byte>();
            _sessionBuffers.Remove(sessionId);
        }

        var ev = _store.AppendEvent(sessionId, "EVENT", Array.Empty<byte>(), $"Sessão encerrada: {reason}");
        string summary = reason;
        if (allRx.Length > 0)
        {
            var rep = ProtocolAnalyzer.Analyze(allRx);
            var hints = rep.FramingHints.Count > 0 ? string.Join("; ", rep.FramingHints) : "Sem padrão conhecido ainda";
            summary = $"{allRx.Length}B RX | {hints}";
        }
        _store.UpdateSession(sessionId, s =>
        {
            s.EndedAt = SsrStore.NowIso();
            if (string.IsNullOrEmpty(s.Summary)) s.Summary = summary;
        });

        CaptureEventLogged?.Invoke(ev);
        DataChanged?.Invoke();
    }

    public void SendManual(string sessionId, byte[] rawBytes, string note = "TX Manual")
        => Transmit(sessionId, rawBytes, note);

    private void Transmit(string sessionId, byte[] data, string note)
    {
        var ev = _store.AppendEvent(sessionId, "TX", data, note);
        CaptureEventLogged?.Invoke(ev);
        _sendBytes(data);
    }

    public void OnDataRx(string sessionId, byte[] chunk)
    {
        if (chunk.Length == 0) return;
        var cfg = _store.GetConfig();

        lock (_sync)
        {
            if (!_sessionBuffers.TryGetValue(sessionId, out var buf))
                _sessionBuffers[sessionId] = buf = new List<byte>();
            if (!_sessionRaw.TryGetValue(sessionId, out var raw))
                _sessionRaw[sessionId] = raw = new List<byte>();
            buf.AddRange(chunk);
            raw.AddRange(chunk);
        }

        var rep = ProtocolAnalyzer.Analyze(chunk);
        var notes = new List<string>();
        if (rep.FramingHints.Count > 0) notes.Add(string.Join(" | ", rep.FramingHints));
        if (rep.ChecksumMatches.Count > 0) notes.Add("CRC/CHK: " + string.Join(", ", rep.ChecksumMatches.Take(2)));

        var ev = _store.AppendEvent(sessionId, "RX", chunk, string.Join(" — ", notes));
        CaptureEventLogged?.Invoke(ev);

        if (cfg.ProtocolMode == "auto_reply")
        {
            TriggerRules(sessionId, "on_rx", chunk);
            ScheduleIdleRule(sessionId);
        }
        else if (cfg.ProtocolMode == "ssr_emulator")
        {
            ProcessReferenceProtocol(sessionId);
        }
    }

    private void TriggerRules(string sessionId, string trigger, byte[] data)
    {
        var rules = _store.ListRules().Where(r => r.Enabled);
        foreach (var rule in rules)
        {
            bool matched = false;
            if (trigger == "on_connect" && rule.MatchType == "on_connect") matched = true;
            else if (trigger == "on_rx" && rule.MatchType is "contains_hex" or "starts_with_hex")
            {
                try
                {
                    var needle = ProtocolAnalyzer.ParseHexString(rule.MatchValue);
                    if (needle.Length > 0)
                    {
                        if (rule.MatchType == "starts_with_hex")
                            matched = data.Length >= needle.Length && data.AsSpan(0, needle.Length).SequenceEqual(needle);
                        else
                            matched = IndexOfBytes(data, needle) >= 0;
                    }
                }
                catch { continue; }
            }

            if (matched)
            {
                FireRuleAsync(sessionId, rule);
                break;
            }
        }
    }

    private void ScheduleIdleRule(string sessionId)
    {
        var rule = _store.ListRules().FirstOrDefault(r => r.Enabled && r.MatchType == "on_idle_ms");
        if (rule is null) return;
        if (!int.TryParse(rule.MatchValue, out int idleMs) || idleMs < 50) idleMs = 300;
        lock (_sync)
        {
            if (_idleTimers.Remove(sessionId, out var old)) old.Dispose();
            _idleTimers[sessionId] = new System.Threading.Timer(_ => FireRuleAsync(sessionId, rule), null, idleMs, Timeout.Infinite);
        }
    }

    private void FireRuleAsync(string sessionId, AutoReplyRule rule)
    {
        Task.Run(async () =>
        {
            byte[] reply;
            try { reply = ProtocolAnalyzer.ParseHexString(rule.ReplyHex); }
            catch { return; }
            if (reply.Length == 0) return;
            if (rule.DelayMs > 0) await Task.Delay(rule.DelayMs);
            lock (_sync)
            {
                if (!_sessionRaw.ContainsKey(sessionId)) return;
            }
            Transmit(sessionId, reply, $"Auto-Resposta: {rule.Name}");
        });
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    // --- Protocolo SSR de Referência ---
    private void ProcessReferenceProtocol(string sessionId)
    {
        List<(byte Cmd, JsonElement Payload, byte[] Raw)> frames;
        lock (_sync)
        {
            if (!_sessionBuffers.TryGetValue(sessionId, out var buf)) return;
            frames = ParseRefFrames(buf);
        }

        foreach (var (cmd, payload, _) in frames)
        {
            if (cmd == 0x10) HandleHello(sessionId, payload);
            else if (cmd == 0x20) HandleRecords(sessionId, payload);
            else if (cmd == 0x30) Transmit(sessionId, new[] { ACK }, "ACK confirmação tabela 100%");
            else if (cmd == 0x40) Transmit(sessionId, new[] { EOT }, "SSR finalizou comunicação (EOT 0x04)");
        }
    }

    private void HandleHello(string sessionId, JsonElement payload)
    {
        var cfg = _store.GetConfig();
        string commType = (payload.TryGetProperty("comm_type", out var ct) ? ct.GetString() : "00")!.PadLeft(2, '0');
        string termNum = (payload.TryGetProperty("terminal_number", out var tn) ? tn.GetString() : "")!.Trim();
        string serialNum = (payload.TryGetProperty("serial_number", out var sn) ? sn.GetString() : "")!.Trim();
        string techReg = (payload.TryGetProperty("technician_reg", out var tr) ? tr.GetString() : "")!.Trim();
        string epromVer = (payload.TryGetProperty("eprom_version", out var ev) ? ev.GetString() : "0100")!.Trim();
        int seqNum = payload.TryGetProperty("seq_number", out var sq) ? sq.GetInt32() : 0;

        _store.UpdateSession(sessionId, s => { s.TerminalNumber = termNum; s.CommType = commType; });

        if (commType is "00" or "05" && cfg.ValidateTechnician && _store.ValidateTechnician(techReg) is null)
        {
            SendReject(sessionId, "TÉCNICO INVÁLIDO", "TECH_INVALID");
            return;
        }

        var terminal = _store.GetTerminalByNumber(termNum);
        if (terminal is null)
        {
            if (cfg.ValidateTerminal)
            {
                SendReject(sessionId, "NÃO CADASTRADO", "NOT_REGISTERED");
                return;
            }
            terminal = _store.AddTerminal(new TerminalTpci
            {
                TerminalNumber = termNum,
                SerialNumber = string.IsNullOrEmpty(serialNum) ? "AUTO-DISCOVER" : serialNum,
                Status = "pendente",
            });
        }

        if (commType == "00" && terminal.Status == "instalado" && !cfg.AllowReinstallInstalled)
        {
            SendReject(sessionId, "EST. SSTP INVÁLIDO", "INVALID_STATE");
            return;
        }

        if (cfg.ValidateEprom && !cfg.EnabledEproms.Contains(epromVer))
        {
            SendReject(sessionId, "EPROM INVÁLIDA", "INVALID_EPROM");
            return;
        }

        if (commType != "00" && cfg.ValidateSeq && seqNum != terminal.SeqNumber)
        {
            SendReject(sessionId, "NUM. SEQ. INVÁLIDO", "INVALID_SEQ");
            return;
        }

        int newSeq = terminal.SeqNumber + 1;
        string commDesc = SsrConstants.CommTypes.TryGetValue(commType, out var label) ? $"{commType} - {label}" : commType;
        _store.UpdateTerminal(terminal.Id, t =>
        {
            t.LastCommAt = SsrStore.NowIso();
            t.LastCommType = commDesc;
            t.SeqNumber = newSeq;
            if (!string.IsNullOrEmpty(serialNum)) t.SerialNumber = serialNum;
            if (!string.IsNullOrEmpty(epromVer)) t.EpromVersion = epromVer;
            if (commType == "00") t.Status = "instalado";
            else if (commType == "05") t.Status = "desativado";
            else if (commType is "03" or "08" or "11") t.Status = "fora_de_operacao";
            else if (commType == "02") t.Status = "leitora_obstruida";
        });
        terminal = _store.GetTerminalByNumber(termNum)!;
        var tariff = _store.GetDefaultTariff();
        bool sendTable = commType is "00" or "04" or "07";

        var authResp = new
        {
            accepted = true,
            comm_type = commType,
            datetime = SsrStore.NowIso(),
            seq_number = newSeq,
            billing_mode = terminal.BillingMode,
            display_mode = terminal.DisplayMode,
            media_message = terminal.MediaMessage,
            f1 = terminal.F1Number,
            f2 = terminal.F2Number,
            f3 = terminal.F3Number,
            next_comm_hour = terminal.NextCommHour,
            send_table = sendTable,
            tariff_version = tariff.Version,
            total_blocks = sendTable ? 4 : 0,
        };
        Transmit(sessionId, BuildRefFrame(0x11, authResp), $"SSR Autorizou {commDesc} (TPCI {termNum})");

        if (sendTable)
        {
            var blocks = new object[]
            {
                new { block = 1, total = 4, pct = 25, section = "prefixos_gratis", data = tariff.FreePrefixes },
                new { block = 2, total = 4, pct = 50, section = "cadencias", data = tariff.Cadences },
                new { block = 3, total = 4, pct = 75, section = "tarifa_moeda", data = new { unit_value_brl = tariff.UnitValueBrl } },
                new { block = 4, total = 4, pct = 100, section = "teclas_e_midia", data = new { f1 = terminal.F1Number, f2 = terminal.F2Number, f3 = terminal.F3Number, media = terminal.MediaMessage } },
            };
            int idx = 1;
            foreach (var blk in blocks)
            {
                Thread.Sleep(180);
                Transmit(sessionId, BuildRefFrame(0x31, blk), $"Enviando Tabela bloco {idx}/4 ({idx * 25}%)");
                idx++;
            }
        }

        _store.UpdateSession(sessionId, s => { s.Status = "ok"; s.Summary = $"Sucesso ({commType}) TPCI {termNum}"; });
        DataChanged?.Invoke();
    }

    private void HandleRecords(string sessionId, JsonElement payload)
    {
        string termNum = payload.TryGetProperty("terminal_number", out var tn) ? tn.GetString() ?? "" : "";
        int saved = 0;
        if (payload.TryGetProperty("records", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                _store.AddCallRecord(new CallRecord
                {
                    TerminalNumber = termNum,
                    CallType = item.TryGetProperty("call_type", out var ct) ? ct.GetString() ?? "tarifada" : "tarifada",
                    DialedNumber = item.TryGetProperty("dialed_number", out var dn) ? dn.GetString() ?? "" : "",
                    CreditsUsed = item.TryGetProperty("credits_used", out var cr) ? cr.GetInt32() : 0,
                    CardSerial = item.TryGetProperty("card_serial", out var cs) ? cs.GetString() ?? "" : "",
                    DurationSec = item.TryGetProperty("duration_sec", out var du) ? du.GetInt32() : 0,
                });
                saved++;
            }
        }
        Transmit(sessionId, BuildRefFrame(0x21, new { ack = true, saved }), $"SSR recebeu {saved} bilhete(s) de chamada");
        DataChanged?.Invoke();
    }

    private void SendReject(string sessionId, string displayMsg, string code)
    {
        _store.UpdateSession(sessionId, s =>
        {
            s.Status = "rejeitado";
            s.RejectReason = displayMsg;
            s.Summary = $"Rejeitado: {displayMsg}";
        });
        Transmit(sessionId, BuildRefFrame(0x12, new { accepted = false, code, display_message = displayMsg }), $"SSR REJEITOU: {displayMsg}");
        DataChanged?.Invoke();
    }
}
