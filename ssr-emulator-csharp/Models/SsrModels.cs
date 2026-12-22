namespace SsrEmulator.Models;

public static class SsrConstants
{
    public static readonly Dictionary<string, string> CommTypes = new()
    {
        ["00"] = "Instalação",
        ["02"] = "Falha (Geral / Leitora)",
        ["03"] = "Falha — Rompimento do Cordão do Monofone",
        ["04"] = "Comunicação de Dados (Horário Programado)",
        ["05"] = "Desativação",
        ["06"] = "Comunicação Forçada (Teste Técnico)",
        ["07"] = "Comunicação por Iniciativa do SSR",
        ["08"] = "Falha na Tarifação",
        ["09"] = "Descarga de Dados — Overflow de Memória (80%)",
        ["11"] = "Falha — Perda de Relógio / Reiniciação",
    };
}

public sealed class SsrConfig
{
    public string SstpNumber { get; set; } = "200";
    public string ProtocolMode { get; set; } = "sniffer"; // sniffer | auto_reply | ssr_emulator
    public bool ValidateTechnician { get; set; } = true;
    public bool ValidateTerminal { get; set; } = true;
    public bool ValidateEprom { get; set; } = false;
    public bool ValidateSeq { get; set; } = false;
    public bool AllowReinstallInstalled { get; set; } = true;
    public string DefaultMediaMessage { get; set; } = "BANCO TESTE SSR";
    public List<string> EnabledEproms { get; set; } = new() { "0100", "0101", "0200", "0900" };
}

public sealed class TerminalCounters
{
    public int Reiniciacoes { get; set; }
    public int FalhaComunicacao { get; set; }
    public int FalhaProtocolo { get; set; }
    public int FalhaCabecote { get; set; }
    public int CartoesRecusados { get; set; }
    public int RegistrosArmazenados { get; set; }
    public int RegistrosDescartados { get; set; }
}

public sealed class TerminalTpci
{
    public int Id { get; set; }
    public string TerminalNumber { get; set; } = "101";
    public string SerialNumber { get; set; } = "TIP200-TESTE-01";
    public string Cnl { get; set; } = "11000";
    public string Status { get; set; } = "pendente"; // pendente | instalado | desativado | fora_de_operacao | leitora_obstruida
    public string BillingMode { get; set; } = "autotarifado"; // autotarifado | teletarifado
    public int TariffTableId { get; set; } = 1;
    public string EpromVersion { get; set; } = "0100";
    public int SeqNumber { get; set; } = 0;
    public string DisplayMode { get; set; } = "unidades"; // unidades | moeda
    public string MediaMessage { get; set; } = "TIP-200 BANCADA";
    public string F1Number { get; set; } = "190";
    public string F2Number { get; set; } = "192";
    public string F3Number { get; set; } = "193";
    public string NextCommHour { get; set; } = "03:00";
    public string LastCommAt { get; set; } = "";
    public string LastCommType { get; set; } = "";
    public TerminalCounters Counters { get; set; } = new();
    public string Notes { get; set; } = "";
}

public sealed class Technician
{
    public int Id { get; set; }
    public string Code { get; set; } = "000001"; // 6 dígitos
    public string Password { get; set; } = "1234"; // 4 dígitos
    public string Name { get; set; } = "Técnico Bancada";
    public bool Active { get; set; } = true;
    public string FullReg => $"{Code}{Password}";
}

public sealed class TariffCadence
{
    public string Prefix { get; set; } = "LOCAL";
    public int InitialUnits { get; set; } = 1;
    public int CadenceSec { get; set; } = 120;
    public string Desc { get; set; } = "Chamada Local";
}

public sealed class TariffTable
{
    public int Id { get; set; } = 1;
    public string Name { get; set; } = "Tabela Bancada Padrão (Autotarifado)";
    public string Version { get; set; } = "001";
    public double UnitValueBrl { get; set; } = 0.15;
    public List<string> FreePrefixes { get; set; } = new()
    {
        "0800", "190", "192", "193", "100", "102", "103", "180", "197", "199", "9090"
    };
    public List<TariffCadence> Cadences { get; set; } = new()
    {
        new TariffCadence { Prefix = "LOCAL", InitialUnits = 1, CadenceSec = 120, Desc = "Chamada Local" },
        new TariffCadence { Prefix = "0", InitialUnits = 2, CadenceSec = 30, Desc = "DDD / Longa Distância" },
        new TariffCadence { Prefix = "9", InitialUnits = 2, CadenceSec = 45, Desc = "Celular Local" },
    };
    public List<string> BlockedCards { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
}

public sealed class CallRecord
{
    public int Id { get; set; }
    public string TerminalNumber { get; set; } = "";
    public string CallType { get; set; } = "tarifada";
    public string DialedNumber { get; set; } = "";
    public int CreditsUsed { get; set; }
    public string CardSerial { get; set; } = "";
    public int DurationSec { get; set; }
    public string RecordedAt { get; set; } = "";
}

public sealed class CommSession
{
    public string SessionId { get; set; } = "";
    public string TerminalNumber { get; set; } = "";
    public string CommType { get; set; } = "RAW";
    public string Transport { get; set; } = "serial";
    public string ProtocolMode { get; set; } = "sniffer";
    public string Status { get; set; } = "em_andamento";
    public string RejectReason { get; set; } = "";
    public int BytesRx { get; set; }
    public int BytesTx { get; set; }
    public string StartedAt { get; set; } = "";
    public string EndedAt { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<CaptureEvent> Events { get; set; } = new();
}

public sealed class CaptureEvent
{
    public long TsMs { get; set; }
    public string SessionId { get; set; } = "";
    public string Direction { get; set; } = "RX"; // RX | TX | EVENT | AT_TX | AT_RX
    public string HexData { get; set; } = "";
    public string AsciiPreview { get; set; } = "";
    public int Length { get; set; }
    public string Note { get; set; } = "";
}

public sealed class AutoReplyRule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string MatchType { get; set; } = "contains_hex"; // contains_hex | starts_with_hex | on_connect | on_idle_ms
    public string MatchValue { get; set; } = "";
    public string ReplyHex { get; set; } = "";
    public int DelayMs { get; set; } = 60;
    public int Priority { get; set; } = 10;
}

public sealed class ModemPreset
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    public int BaudRate { get; set; } = 9600;
    public string Framing { get; set; } = "8N1";
    public List<string> InitCommands { get; set; } = new();
    public override string ToString() => Label;
}

public sealed class SsrDatabaseSnapshot
{
    public SsrConfig Config { get; set; } = new();
    public List<TerminalTpci> Terminals { get; set; } = new();
    public List<Technician> Technicians { get; set; } = new();
    public List<TariffTable> Tariffs { get; set; } = new();
    public List<CallRecord> CallRecords { get; set; } = new();
    public List<CommSession> Sessions { get; set; } = new();
    public List<AutoReplyRule> Rules { get; set; } = new();
}
