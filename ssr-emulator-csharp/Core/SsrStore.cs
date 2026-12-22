using System.Text.Json;
using SsrEmulator.Models;

namespace SsrEmulator.Core;

public sealed class SsrStore
{
    private readonly object _sync = new();
    private readonly string _filePath;
    private readonly JsonSerializerOptions _jsonOpts = new() { WriteIndented = true };
    private SsrDatabaseSnapshot _data = new();

    public SsrStore(string? customPath = null)
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(baseDir);
        _filePath = customPath ?? Path.Combine(baseDir, "ssr_data.json");
        LoadOrSeed();
    }

    public static string NowIso() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    private void LoadOrSeed()
    {
        lock (_sync)
        {
            if (File.Exists(_filePath))
            {
                try
                {
                    var text = File.ReadAllText(_filePath);
                    var loaded = JsonSerializer.Deserialize<SsrDatabaseSnapshot>(text);
                    if (loaded is not null)
                    {
                        _data = loaded;
                        EnsureMinimumSeed();
                        return;
                    }
                }
                catch
                {
                    // Se o arquivo estiver corrompido, recria o seed limpo
                }
            }

            _data = new SsrDatabaseSnapshot();
            EnsureMinimumSeed();
            SaveLocked();
        }
    }

    private void EnsureMinimumSeed()
    {
        if (_data.Tariffs.Count == 0)
        {
            _data.Tariffs.Add(new TariffTable { Id = 1, UpdatedAt = NowIso() });
        }
        if (_data.Technicians.Count == 0)
        {
            _data.Technicians.Add(new Technician { Id = 1, Code = "000001", Password = "1234", Name = "Técnico Bancada 01" });
            _data.Technicians.Add(new Technician { Id = 2, Code = "123456", Password = "0000", Name = "Técnico Padrão Teste" });
        }
        if (_data.Terminals.Count == 0)
        {
            _data.Terminals.Add(new TerminalTpci
            {
                Id = 1,
                TerminalNumber = "101",
                SerialNumber = "TIP200-TESTE-01",
                Cnl = "11000",
                Status = "pendente",
                BillingMode = "autotarifado",
                DisplayMode = "unidades",
                MediaMessage = "TIP-200 BANCADA",
                Notes = "Ramal 101 — pronto para teste físico ou virtual",
            });
        }
        if (_data.Rules.Count == 0)
        {
            _data.Rules.Add(new AutoReplyRule
            {
                Id = 1,
                Name = "Responder ENQ (05) com ACK (06)",
                Enabled = false,
                MatchType = "contains_hex",
                MatchValue = "05",
                ReplyHex = "06",
                DelayMs = 80,
                Priority = 10,
            });
            _data.Rules.Add(new AutoReplyRule
            {
                Id = 2,
                Name = "Enviar ENQ (05) ao conectar (CONNECT)",
                Enabled = false,
                MatchType = "on_connect",
                MatchValue = "",
                ReplyHex = "05",
                DelayMs = 300,
                Priority = 20,
            });
        }
    }

    private void SaveLocked()
    {
        var json = JsonSerializer.Serialize(_data, _jsonOpts);
        File.WriteAllText(_filePath, json);
    }

    public SsrConfig GetConfig()
    {
        lock (_sync)
        {
            return JsonSerializer.Deserialize<SsrConfig>(JsonSerializer.Serialize(_data.Config))!;
        }
    }

    public void UpdateConfig(Action<SsrConfig> mutator)
    {
        lock (_sync)
        {
            mutator(_data.Config);
            SaveLocked();
        }
    }

    // --- Terminals ---
    public List<TerminalTpci> ListTerminals()
    {
        lock (_sync) return _data.Terminals.OrderByDescending(t => t.Id).ToList();
    }

    public TerminalTpci? GetTerminalByNumber(string number)
    {
        lock (_sync) return _data.Terminals.FirstOrDefault(t => t.TerminalNumber == number.Trim());
    }

    public TerminalTpci AddTerminal(TerminalTpci t)
    {
        lock (_sync)
        {
            if (_data.Terminals.Any(x => x.TerminalNumber == t.TerminalNumber.Trim()))
                throw new InvalidOperationException($"Terminal '{t.TerminalNumber}' já cadastrado.");
            t.Id = _data.Terminals.Count == 0 ? 1 : _data.Terminals.Max(x => x.Id) + 1;
            t.TerminalNumber = t.TerminalNumber.Trim();
            t.MediaMessage = t.MediaMessage.Length > 16 ? t.MediaMessage[..16] : t.MediaMessage;
            _data.Terminals.Add(t);
            SaveLocked();
            return t;
        }
    }

    public void UpdateTerminal(int id, Action<TerminalTpci> mutator)
    {
        lock (_sync)
        {
            var t = _data.Terminals.FirstOrDefault(x => x.Id == id);
            if (t is null) return;
            mutator(t);
            if (t.MediaMessage.Length > 16) t.MediaMessage = t.MediaMessage[..16];
            SaveLocked();
        }
    }

    public void DeleteTerminal(int id)
    {
        lock (_sync)
        {
            _data.Terminals.RemoveAll(x => x.Id == id);
            SaveLocked();
        }
    }

    // --- Technicians ---
    public List<Technician> ListTechnicians()
    {
        lock (_sync) return _data.Technicians.OrderBy(t => t.Id).ToList();
    }

    public Technician? ValidateTechnician(string reg10)
    {
        reg10 = reg10.Trim();
        if (reg10.Length != 10 || !reg10.All(char.IsDigit)) return null;
        var code = reg10[..6];
        var pass = reg10[6..];
        lock (_sync)
        {
            return _data.Technicians.FirstOrDefault(t => t.Active && t.Code == code && t.Password == pass);
        }
    }

    public Technician AddTechnician(string code, string password, string name)
    {
        code = code.Trim();
        password = password.Trim();
        if (code.Length != 6 || !code.All(char.IsDigit))
            throw new ArgumentException("Código do técnico deve ter exatamente 6 dígitos.");
        if (password.Length != 4 || !password.All(char.IsDigit))
            throw new ArgumentException("Senha do técnico deve ter exatamente 4 dígitos.");
        lock (_sync)
        {
            if (_data.Technicians.Any(x => x.Code == code))
                throw new InvalidOperationException("Código de técnico já existe.");
            var tech = new Technician
            {
                Id = _data.Technicians.Count == 0 ? 1 : _data.Technicians.Max(x => x.Id) + 1,
                Code = code,
                Password = password,
                Name = string.IsNullOrWhiteSpace(name) ? "Técnico" : name.Trim(),
                Active = true,
            };
            _data.Technicians.Add(tech);
            SaveLocked();
            return tech;
        }
    }

    public void DeleteTechnician(int id)
    {
        lock (_sync)
        {
            _data.Technicians.RemoveAll(x => x.Id == id);
            SaveLocked();
        }
    }

    // --- Tariffs ---
    public TariffTable GetDefaultTariff()
    {
        lock (_sync) return _data.Tariffs[0];
    }

    public void UpdateTariff(TariffTable updated)
    {
        lock (_sync)
        {
            updated.UpdatedAt = NowIso();
            if (_data.Tariffs.Count == 0) _data.Tariffs.Add(updated);
            else _data.Tariffs[0] = updated;
            SaveLocked();
        }
    }

    // --- Call Records ---
    public List<CallRecord> ListCallRecords()
    {
        lock (_sync) return _data.CallRecords.OrderByDescending(r => r.Id).Take(200).ToList();
    }

    public CallRecord AddCallRecord(CallRecord rec)
    {
        lock (_sync)
        {
            rec.Id = _data.CallRecords.Count == 0 ? 1 : _data.CallRecords.Max(x => x.Id) + 1;
            if (string.IsNullOrWhiteSpace(rec.RecordedAt)) rec.RecordedAt = NowIso();
            _data.CallRecords.Add(rec);
            SaveLocked();
            return rec;
        }
    }

    // --- Sessions & Events ---
    public List<CommSession> ListSessions()
    {
        lock (_sync) return _data.Sessions.OrderByDescending(s => s.StartedAt).Take(100).ToList();
    }

    public CommSession? GetSession(string sessionId)
    {
        lock (_sync) return _data.Sessions.FirstOrDefault(s => s.SessionId == sessionId);
    }

    public CommSession CreateSession(string sessionId, string transport, string mode)
    {
        lock (_sync)
        {
            var s = new CommSession
            {
                SessionId = sessionId,
                Transport = transport,
                ProtocolMode = mode,
                StartedAt = NowIso(),
                Status = "em_andamento",
            };
            _data.Sessions.Insert(0, s);
            if (_data.Sessions.Count > 100) _data.Sessions.RemoveRange(100, _data.Sessions.Count - 100);
            SaveLocked();
            return s;
        }
    }

    public void UpdateSession(string sessionId, Action<CommSession> mutator)
    {
        lock (_sync)
        {
            var s = _data.Sessions.FirstOrDefault(x => x.SessionId == sessionId);
            if (s is null) return;
            mutator(s);
            SaveLocked();
        }
    }

    public CaptureEvent AppendEvent(string sessionId, string direction, byte[] rawBytes, string note = "")
    {
        var ev = new CaptureEvent
        {
            TsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            SessionId = sessionId,
            Direction = direction,
            HexData = rawBytes.Length > 0 ? BitConverter.ToString(rawBytes).Replace('-', ' ') : "",
            AsciiPreview = rawBytes.Length > 0
                ? new string(rawBytes.Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray())
                : "",
            Length = rawBytes.Length,
            Note = note,
        };
        lock (_sync)
        {
            var s = _data.Sessions.FirstOrDefault(x => x.SessionId == sessionId);
            if (s is not null)
            {
                s.Events.Add(ev);
                if (direction == "RX") s.BytesRx += rawBytes.Length;
                else if (direction == "TX") s.BytesTx += rawBytes.Length;
                SaveLocked();
            }
        }
        return ev;
    }

    public string ExportSessionJson(string sessionId)
    {
        lock (_sync)
        {
            var s = _data.Sessions.FirstOrDefault(x => x.SessionId == sessionId)
                ?? throw new InvalidOperationException("Sessão não encontrada.");
            return JsonSerializer.Serialize(s, _jsonOpts);
        }
    }

    // --- Rules ---
    public List<AutoReplyRule> ListRules()
    {
        lock (_sync) return _data.Rules.OrderBy(r => r.Priority).ThenBy(r => r.Id).ToList();
    }

    public AutoReplyRule AddRule(AutoReplyRule rule)
    {
        lock (_sync)
        {
            rule.Id = _data.Rules.Count == 0 ? 1 : _data.Rules.Max(x => x.Id) + 1;
            _data.Rules.Add(rule);
            SaveLocked();
            return rule;
        }
    }

    public void ToggleRule(int id, bool enabled)
    {
        lock (_sync)
        {
            var r = _data.Rules.FirstOrDefault(x => x.Id == id);
            if (r is null) return;
            r.Enabled = enabled;
            SaveLocked();
        }
    }

    public void DeleteRule(int id)
    {
        lock (_sync)
        {
            _data.Rules.RemoveAll(x => x.Id == id);
            SaveLocked();
        }
    }
}
