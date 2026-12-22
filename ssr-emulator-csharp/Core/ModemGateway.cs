using System.IO.Ports;
using System.Text;
using SsrEmulator.Models;

namespace SsrEmulator.Core;

public sealed class ModemStatusSnapshot
{
    public string Mode { get; set; } = "disconnected"; // disconnected | serial | virtual
    public string State { get; set; } = "disconnected"; // disconnected | idle | ringing | dialing | online
    public string Port { get; set; } = "";
    public int BaudRate { get; set; } = 9600;
    public string Framing { get; set; } = "8N1";
    public int RingCount { get; set; }
    public string ConnectBanner { get; set; } = "";
    public string? CurrentSessionId { get; set; }
    public bool Cd { get; set; }
    public bool Ri { get; set; }
    public bool Dsr { get; set; }
    public bool Cts { get; set; }
    public string Message { get; set; } = "";
}

public sealed class ModemGateway : IDisposable
{
    public static readonly List<ModemPreset> Presets = new()
    {
        new ModemPreset
        {
            Key = "v22_1200_raw",
            Label = "ITU V.22 — 1200 bps Full-Duplex (Recomendado CPqD/TIP-200)",
            Description = "Desativa V.42/MNP e compressão, travando modulação V.22 1200 bps.",
            BaudRate = 9600,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "ATX4", "AT&K0", "AT%C0", "AT\\N0", "AT+MS=V22,0,1200,1200,1200,1200", "ATS0=0" },
        },
        new ModemPreset
        {
            Key = "v22_1200_usr",
            Label = "USRobotics / Conexant — V.22 1200 bps Direto (&Q0/&N2)",
            Description = "Alternativa para modems USR/Rockwell/Conexant que usam &N e &Q.",
            BaudRate = 1200,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "AT&K0", "AT&Q0", "AT&N2", "AT&M0", "ATS0=0" },
        },
        new ModemPreset
        {
            Key = "v23_1200_75",
            Label = "ITU V.23 — 1200/75 bps FSK Assimétrico",
            Description = "Caso o modem do TIP-200 negocie em FSK V.23 (1200/75).",
            BaudRate = 9600,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "AT&K0", "AT%C0", "AT\\N0", "AT+MS=V23C,0,75,1200,75,1200", "ATS0=0" },
        },
        new ModemPreset
        {
            Key = "bell212_1200",
            Label = "Bell 212A — 1200 bps Full-Duplex",
            Description = "Modulação Bell 212A (1200 bps), variante americana do V.22.",
            BaudRate = 9600,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "AT&K0", "AT%C0", "AT\\N0", "AT+MS=B212,0,1200,1200,1200,1200", "ATS0=0" },
        },
        new ModemPreset
        {
            Key = "v21_300",
            Label = "ITU V.21 — 300 bps FSK (Teste Baixa Velocidade)",
            Description = "Diagnóstico caso o modem do orelhão faça fallback em 300 bps.",
            BaudRate = 9600,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "AT&K0", "AT\\N0", "AT+MS=V21,0,300,300,300,300", "ATS0=0" },
        },
        new ModemPreset
        {
            Key = "auto_safe",
            Label = "Auto-Negociação Segura (300–2400 bps sem V.42)",
            Description = "Deixa o modem negociar velocidade baixa sem protocolos modernos.",
            BaudRate = 9600,
            Framing = "8N1",
            InitCommands = new() { "ATZ", "ATE0", "ATV1", "AT&K0", "AT%C0", "AT\\N0", "AT+MS=V22B,1,300,2400,300,2400", "ATS0=0" },
        },
    };

    private readonly object _sync = new();
    private SerialPort? _port;
    private Thread? _readerThread;
    private volatile bool _stopRequested;
    private readonly List<byte> _cmdBuffer = new();

    private Action<byte[]>? _virtualTxCallback;
    private Action? _virtualHangupCallback;

    public string Mode { get; private set; } = "disconnected";
    public string State { get; private set; } = "disconnected";
    public string PortName { get; private set; } = "";
    public int BaudRate { get; private set; } = 9600;
    public string Framing { get; private set; } = "8N1";
    public bool AutoAnswer { get; set; } = true;
    public int AnswerAfterRings { get; set; } = 1;
    public int RingCount { get; private set; }
    public string ConnectBanner { get; private set; } = "";
    public string? CurrentSessionId { get; private set; }
    private bool _cd, _ri, _dsr, _cts;

    public event Action<ModemStatusSnapshot>? StatusChanged;
    public event Action<string, string>? AtLog;
    public event Action<string, string, string>? SessionOpened;
    public event Action<string, string>? SessionClosed;
    public event Action<string, byte[]>? DataReceived;

    public static string[] ListPorts() => SerialPort.GetPortNames().OrderBy(p => p).ToArray();

    public ModemStatusSnapshot GetStatus(string message = "")
    {
        lock (_sync)
        {
            return new ModemStatusSnapshot
            {
                Mode = Mode,
                State = State,
                Port = PortName,
                BaudRate = BaudRate,
                Framing = Framing,
                RingCount = RingCount,
                ConnectBanner = ConnectBanner,
                CurrentSessionId = CurrentSessionId,
                Cd = _cd,
                Ri = _ri,
                Dsr = _dsr,
                Cts = _cts,
                Message = message,
            };
        }
    }

    private void EmitStatus(string message = "") => StatusChanged?.Invoke(GetStatus(message));
    private void EmitAt(string dir, string text) => AtLog?.Invoke(dir, text);

    public void ConnectVirtual(Action<byte[]> txCallback, Action? hangupCallback = null)
    {
        Disconnect();
        lock (_sync)
        {
            Mode = "virtual";
            State = "idle";
            PortName = "VIRTUAL-LOOPBACK";
            BaudRate = 1200;
            Framing = "8N1";
            _cd = false; _ri = false; _dsr = true; _cts = true;
            _virtualTxCallback = txCallback;
            _virtualHangupCallback = hangupCallback;
        }
        EmitAt("EVENT", "Modem Virtual inicializado (1200 bps V.22 loopback) — aguardando TIP-200");
        EmitStatus("Modo Virtual ativo");
    }

    public void ConnectSerial(string portName, ModemPreset preset, int baudRate, string framing, bool autoAnswer, int rings)
    {
        Disconnect();
        var fr = framing.ToUpperInvariant();
        int dataBits = fr.StartsWith('7') ? 7 : 8;
        Parity parity = fr.Length >= 2 ? fr[1] switch
        {
            'E' => Parity.Even,
            'O' => Parity.Odd,
            _ => Parity.None,
        } : Parity.None;
        StopBits stopBits = fr.EndsWith('2') ? StopBits.Two : StopBits.One;

        var sp = new SerialPort(portName, baudRate, parity, dataBits, stopBits)
        {
            ReadTimeout = 60,
            WriteTimeout = 1000,
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
        };
        sp.Open();

        lock (_sync)
        {
            _port = sp;
            Mode = "serial";
            State = "idle";
            PortName = portName;
            BaudRate = baudRate;
            Framing = fr;
            AutoAnswer = autoAnswer;
            AnswerAfterRings = Math.Max(1, rings);
            RingCount = 0;
            _cmdBuffer.Clear();
            _stopRequested = false;
        }

        _readerThread = new Thread(SerialReaderLoop) { IsBackground = true, Name = "SSR-Modem-Reader" };
        _readerThread.Start();

        foreach (var cmd in preset.InitCommands)
        {
            SendAtCommand(cmd);
            Thread.Sleep(150);
        }

        EmitStatus($"Conectado em {portName} ({baudRate} {fr})");
    }

    public void Disconnect()
    {
        _stopRequested = true;
        if (CurrentSessionId is not null) CloseOnlineSession("Gateway desconectado");
        if (_readerThread is { IsAlive: true }) _readerThread.Join(1200);

        lock (_sync)
        {
            if (_port is not null)
            {
                try { _port.DtrEnable = false; _port.Close(); _port.Dispose(); } catch { }
                _port = null;
            }
            Mode = "disconnected";
            State = "disconnected";
            PortName = "";
            RingCount = 0;
            ConnectBanner = "";
            _cd = _ri = _dsr = _cts = false;
            _virtualTxCallback = null;
            _virtualHangupCallback = null;
        }
        EmitStatus("Desconectado");
    }

    public void SendAtCommand(string cmd)
    {
        cmd = cmd.Trim();
        if (string.IsNullOrEmpty(cmd)) return;
        lock (_sync)
        {
            if (Mode == "virtual")
            {
                EmitAt("AT_TX", cmd);
                EmitAt("AT_RX", "OK (virtual)");
                return;
            }
            if (_port is null || !_port.IsOpen)
                throw new InvalidOperationException("Porta serial não está aberta.");
            EmitAt("AT_TX", cmd);
            var bytes = Encoding.ASCII.GetBytes(cmd + "\r");
            _port.Write(bytes, 0, bytes.Length);
        }
    }

    public void AnswerCall()
    {
        if (Mode == "virtual")
        {
            OpenOnlineSession("CONNECT 1200 V.22 (VIRTUAL)");
            return;
        }
        SendAtCommand("ATA");
    }

    public void DialTpci(string number)
    {
        var digits = new string(number.Where(c => "0123456789*#,".Contains(c)).ToArray());
        if (string.IsNullOrEmpty(digits)) throw new ArgumentException("Número inválido para discagem.");
        lock (_sync) State = "dialing";
        EmitStatus($"Discando para TPCI {digits} (Tipo 07)...");
        if (Mode == "virtual")
        {
            EmitAt("AT_TX", $"ATDT{digits}");
            OpenOnlineSession($"CONNECT 1200 (SSR->TPCI {digits})");
            return;
        }
        SendAtCommand($"ATDT{digits}");
    }

    public void Hangup()
    {
        string mode;
        SerialPort? sp;
        Action? virtHangup;
        lock (_sync)
        {
            mode = Mode;
            sp = _port;
            virtHangup = _virtualHangupCallback;
        }
        if (mode == "virtual")
        {
            EmitAt("AT_TX", "ATH0 (virtual)");
            CloseOnlineSession("Desligado manualmente (ATH)");
            virtHangup?.Invoke();
            return;
        }
        if (sp is { IsOpen: true })
        {
            try
            {
                if (State == "online")
                {
                    Thread.Sleep(350);
                    sp.Write("+++");
                    EmitAt("AT_TX", "+++");
                    Thread.Sleep(550);
                }
                sp.Write("ATH0\r");
                EmitAt("AT_TX", "ATH0");
                Thread.Sleep(200);
                sp.DtrEnable = false;
                Thread.Sleep(250);
                sp.DtrEnable = true;
            }
            catch (Exception ex)
            {
                EmitAt("EVENT", $"Erro ao desligar: {ex.Message}");
            }
        }
        CloseOnlineSession("Desligado manualmente (ATH)");
    }

    public void SendRawBytes(byte[] data)
    {
        if (data.Length == 0) return;
        string mode;
        SerialPort? sp;
        Action<byte[]>? virtTx;
        lock (_sync)
        {
            mode = Mode;
            sp = _port;
            virtTx = _virtualTxCallback;
        }
        if (mode == "virtual")
        {
            virtTx?.Invoke(data);
            return;
        }
        if (sp is null || !sp.IsOpen)
            throw new InvalidOperationException("Modem não conectado.");
        sp.Write(data, 0, data.Length);
    }

    // --- Hooks do Simulador Virtual ---
    public void VirtualIncomingRing(string callerDesc)
    {
        bool shouldAnswer;
        lock (_sync)
        {
            if (Mode != "virtual") return;
            State = "ringing";
            RingCount++;
            shouldAnswer = AutoAnswer && RingCount >= AnswerAfterRings;
        }
        EmitAt("AT_RX", $"RING ({callerDesc})");
        EmitStatus($"RING recebido ({callerDesc})");
        if (shouldAnswer)
        {
            Thread.Sleep(150);
            EmitAt("AT_TX", "ATA");
            OpenOnlineSession("CONNECT 1200 V.22 (VIRTUAL)");
        }
    }

    public void VirtualReceiveFromTpci(byte[] data)
    {
        var sid = CurrentSessionId;
        if (sid is null || data.Length == 0) return;
        DataReceived?.Invoke(sid, data);
    }

    public void VirtualTpciHangup()
    {
        EmitAt("AT_RX", "NO CARRIER (TPCI desligou)");
        CloseOnlineSession("TPCI encerrou a chamada");
    }

    private void OpenOnlineSession(string banner)
    {
        string sid;
        string transport;
        lock (_sync)
        {
            if (CurrentSessionId is not null) return;
            sid = $"S-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
            CurrentSessionId = sid;
            State = "online";
            ConnectBanner = banner;
            RingCount = 0;
            _cd = true;
            transport = Mode;
        }
        EmitAt("AT_RX", banner);
        EmitStatus($"ONLINE: {banner}");
        SessionOpened?.Invoke(sid, transport, banner);
    }

    private void CloseOnlineSession(string reason)
    {
        string? sid;
        lock (_sync)
        {
            sid = CurrentSessionId;
            CurrentSessionId = null;
            RingCount = 0;
            ConnectBanner = "";
            _cd = false;
        }
        if (sid is not null) SessionClosed?.Invoke(sid, reason);
        lock (_sync)
        {
            if (Mode != "disconnected") State = "idle";
        }
        EmitStatus($"Aguardando chamada ({reason})");
    }

    private void SerialReaderLoop()
    {
        var buf = new byte[1024];
        bool cdWasHigh = false;
        var lastPoll = Environment.TickCount64;

        while (!_stopRequested)
        {
            var sp = _port;
            if (sp is null || !sp.IsOpen) break;

            try
            {
                var now = Environment.TickCount64;
                if (now - lastPoll >= 250)
                {
                    lastPoll = now;
                    try
                    {
                        bool cd = sp.CDHolding;
                        bool dsr = sp.DsrHolding;
                        bool cts = sp.CtsHolding;
                        bool changed = cd != _cd || dsr != _dsr || cts != _cts;
                        if (changed)
                        {
                            _cd = cd; _dsr = dsr; _cts = cts;
                            EmitStatus();
                        }
                        if (State == "online")
                        {
                            if (cd) cdWasHigh = true;
                            else if (cdWasHigh && !cd)
                            {
                                cdWasHigh = false;
                                EmitAt("EVENT", "DCD caiu (perda de portadora)");
                                CloseOnlineSession("DCD perdido (NO CARRIER)");
                            }
                        }
                    }
                    catch { }
                }

                int read = 0;
                try
                {
                    int toRead = sp.BytesToRead > 0 ? Math.Min(sp.BytesToRead, buf.Length) : 1;
                    read = sp.Read(buf, 0, toRead);
                }
                catch (TimeoutException)
                {
                    continue;
                }

                if (read <= 0) continue;
                var chunk = new byte[read];
                Buffer.BlockCopy(buf, 0, chunk, 0, read);

                if (State == "online")
                {
                    var textCheck = Encoding.ASCII.GetString(chunk);
                    if (textCheck.Contains("NO CARRIER", StringComparison.OrdinalIgnoreCase))
                    {
                        EmitAt("AT_RX", "NO CARRIER");
                        CloseOnlineSession("NO CARRIER recebido do modem");
                        cdWasHigh = false;
                        continue;
                    }
                    var sid = CurrentSessionId;
                    if (sid is not null) DataReceived?.Invoke(sid, chunk);
                }
                else
                {
                    ProcessAtBytes(chunk);
                }
            }
            catch (Exception ex)
            {
                if (!_stopRequested)
                {
                    EmitAt("EVENT", $"Erro serial: {ex.Message}");
                    EmitStatus($"Erro: {ex.Message}");
                    break;
                }
            }
        }
    }

    private void ProcessAtBytes(byte[] chunk)
    {
        _cmdBuffer.AddRange(chunk);
        while (true)
        {
            int idx = _cmdBuffer.FindIndex(b => b == '\r' || b == '\n');
            if (idx < 0) break;
            var lineBytes = _cmdBuffer.Take(idx).ToArray();
            _cmdBuffer.RemoveRange(0, idx + 1);
            var line = Encoding.ASCII.GetString(lineBytes).Trim();
            if (string.IsNullOrEmpty(line)) continue;
            HandleAtLine(line);
        }
    }

    private void HandleAtLine(string line)
    {
        var upper = line.ToUpperInvariant();
        EmitAt("AT_RX", line);

        if (upper == "RING")
        {
            bool shouldAnswer;
            lock (_sync)
            {
                State = "ringing";
                RingCount++;
                _ri = true;
                shouldAnswer = AutoAnswer && RingCount >= AnswerAfterRings;
            }
            EmitStatus($"RING #{RingCount} detectado");
            if (shouldAnswer) SendAtCommand("ATA");
        }
        else if (upper.StartsWith("CONNECT"))
        {
            _ri = false;
            OpenOnlineSession(line);
        }
        else if (upper is "NO CARRIER" or "BUSY" or "NO DIALTONE" or "NO ANSWER" or "ERROR")
        {
            lock (_sync)
            {
                if (Mode != "disconnected") State = "idle";
                RingCount = 0;
                _ri = false;
            }
            EmitStatus($"Modem: {line}");
        }
    }

    public void Dispose() => Disconnect();
}
