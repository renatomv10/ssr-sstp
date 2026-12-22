namespace SsrEmulator.Core;

public sealed class Tip200StateSnapshot
{
    public string Line1 { get; set; } = "FORA DE OPERACAO";
    public string Line2 { get; set; } = "                ";
    public bool Installed { get; set; }
    public string ClockStr { get; set; } = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
    public string BillingMode { get; set; } = "autotarifado";
}

public sealed class Tip200Simulator
{
    private readonly ModemGateway _gateway;
    private readonly object _sync = new();
    private readonly List<byte> _rxBuf = new();

    public string TerminalNumber { get; set; } = "101";
    public string SstpNumber { get; set; } = "200";
    public string SerialNumber { get; set; } = "TIP200-TESTE-01";
    public string EpromVersion { get; set; } = "0100";
    public string TechnicianReg { get; set; } = "0000011234";
    public int SeqNumber { get; private set; }
    public bool Installed { get; private set; }
    public string BillingMode { get; private set; } = "autotarifado";
    public string MediaMessage { get; private set; } = "TIP-200 VIRTUAL";
    public string ClockStr { get; private set; } = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
    public string Line1 { get; private set; } = "FORA DE OPERACAO";
    public string Line2 { get; private set; } = "                ";
    private string? _activeCommType;

    public event Action<Tip200StateSnapshot>? StateChanged;

    public Tip200Simulator(ModemGateway gateway)
    {
        _gateway = gateway;
    }

    public Tip200StateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new Tip200StateSnapshot
            {
                Line1 = Line1,
                Line2 = Line2,
                Installed = Installed,
                ClockStr = ClockStr,
                BillingMode = BillingMode,
            };
        }
    }

    private void SetDisplay(string l1, string l2 = "")
    {
        lock (_sync)
        {
            Line1 = (l1.Length > 16 ? l1[..16] : l1).PadRight(16);
            Line2 = (l2.Length > 16 ? l2[..16] : l2).PadRight(16);
        }
        StateChanged?.Invoke(GetSnapshot());
    }

    public void RunAutotest()
    {
        Task.Run(async () =>
        {
            var steps = new (string L1, string L2)[]
            {
                ("Testando MODEM", ""),
                ("MODEM OK", ""),
                ("Testando EEPROM", ""),
                ("EEPROM OK", ""),
                ("Testando RAM", ""),
                ("RAM OK", ""),
                ("TECLADO OK", ""),
                ("Testando VISOR", "MEMORIA VISOR OK"),
                ("Testando LEITORA", "LEITORA OK"),
                ("Testando RELOGIO", DateTime.Now.ToString("HH:mm:ss")),
            };
            foreach (var (l1, l2) in steps)
            {
                SetDisplay(l1, l2);
                await Task.Delay(320);
            }
            SetDisplay(Installed ? MediaMessage : "FORA DE OPERACAO", "AUTOTESTE OK");
        });
    }

    public void StartCommunication(string commType)
    {
        if (_gateway.Mode != "virtual")
            throw new InvalidOperationException("Ative o Gateway em Modo Virtual antes de usar o Simulador TIP-200.");

        commType = commType.PadLeft(2, '0');
        lock (_sync)
        {
            _activeCommType = commType;
            _rxBuf.Clear();
        }
        SetDisplay("AGUARDE ...", $"{commType} DISCANDO {SstpNumber}");

        Task.Run(async () =>
        {
            await Task.Delay(220);
            _gateway.VirtualIncomingRing($"TIP-200 {TerminalNumber} (Tipo {commType})");
            await Task.Delay(320);
            if (_gateway.State != "online")
            {
                SetDisplay("SSTP NAO", "RESPONDE");
                return;
            }

            if (commType is "04" or "09")
            {
                var recs = new
                {
                    terminal_number = TerminalNumber,
                    records = new object[]
                    {
                        new { call_type = "tarifada", dialed_number = "32224455", credits_used = 3, card_serial = "IND-998122", duration_sec = 185 },
                        new { call_type = "nao_tarifada", dialed_number = "0800707000", credits_used = 0, card_serial = "", duration_sec = 62 },
                    },
                };
                _gateway.VirtualReceiveFromTpci(ProtocolEngine.BuildRefFrame(0x20, recs));
                await Task.Delay(150);
            }

            var hello = new
            {
                comm_type = commType,
                terminal_number = TerminalNumber,
                serial_number = SerialNumber,
                technician_reg = TechnicianReg,
                eprom_version = EpromVersion,
                seq_number = SeqNumber,
            };
            _gateway.VirtualReceiveFromTpci(ProtocolEngine.BuildRefFrame(0x10, hello));
        });
    }

    public void OnBytesFromSsr(byte[] data)
    {
        List<(byte Cmd, System.Text.Json.JsonElement Payload, byte[] Raw)> frames;
        lock (_sync)
        {
            _rxBuf.AddRange(data);
            frames = ProtocolEngine.ParseRefFrames(_rxBuf);
        }

        foreach (var (cmd, payload, _) in frames)
        {
            if (cmd == 0x11)
            {
                bool sendTable = payload.TryGetProperty("send_table", out var st) && st.GetBoolean();
                lock (_sync)
                {
                    if (payload.TryGetProperty("seq_number", out var sq)) SeqNumber = sq.GetInt32();
                    if (payload.TryGetProperty("billing_mode", out var bm)) BillingMode = bm.GetString() ?? BillingMode;
                    if (payload.TryGetProperty("media_message", out var mm)) MediaMessage = mm.GetString() ?? MediaMessage;
                    if (payload.TryGetProperty("datetime", out var dt)) ClockStr = dt.GetString() ?? ClockStr;
                }
                if (sendTable) SetDisplay("INICIANDO", "TABELA...");
                else FinishSuccess(_activeCommType ?? "06");
            }
            else if (cmd == 0x31)
            {
                int pct = payload.TryGetProperty("pct", out var p) ? p.GetInt32() : 0;
                SetDisplay("RECEBENDO TABELA", $"     {pct,3} %");
                if (pct >= 100)
                {
                    Thread.Sleep(180);
                    SetDisplay("RECEBIDO 100%", "");
                    _gateway.VirtualReceiveFromTpci(ProtocolEngine.BuildRefFrame(0x30, new { pct = 100 }));
                    Thread.Sleep(220);
                    FinishSuccess(_activeCommType ?? "00");
                }
            }
            else if (cmd == 0x12)
            {
                string msg = payload.TryGetProperty("display_message", out var dm) ? dm.GetString() ?? "FALHA PROTOCOLO" : "FALHA PROTOCOLO";
                SetDisplay(msg.Length > 16 ? msg[..16] : msg, msg.Length > 16 ? msg[16..] : "");
                Thread.Sleep(250);
                _gateway.VirtualTpciHangup();
            }
        }
    }

    private void FinishSuccess(string commType)
    {
        string l1, l2;
        lock (_sync)
        {
            if (commType == "00") { Installed = true; l1 = "INSTALACAO OK"; l2 = MediaMessage; }
            else if (commType == "05") { Installed = false; l1 = "DESATIVACAO OK"; l2 = "FORA DE OPERACAO"; }
            else if (commType is "03" or "08" or "11") { Installed = false; l1 = "FALHA ENVIADA"; l2 = "FORA DE OPERACAO"; }
            else { l1 = "COMUNICACAO OK"; l2 = Installed ? MediaMessage : "FORA DE OPERACAO"; }
            _activeCommType = null;
        }
        SetDisplay(l1, l2);
        _gateway.VirtualReceiveFromTpci(ProtocolEngine.BuildRefFrame(0x40, new { bye = true }));
        Thread.Sleep(220);
        _gateway.VirtualTpciHangup();
    }

    public void OnSsrHangup()
    {
        lock (_sync) _activeCommType = null;
        StateChanged?.Invoke(GetSnapshot());
    }
}
