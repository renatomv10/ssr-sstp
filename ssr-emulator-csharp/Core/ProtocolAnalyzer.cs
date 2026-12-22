using System.Text;
using System.Text.RegularExpressions;

namespace SsrEmulator.Core;

public sealed class FrameAnalysisReport
{
    public int Length { get; set; }
    public string Hex { get; set; } = "";
    public string AsciiAnnotated { get; set; } = "";
    public List<string> FramingHints { get; set; } = new();
    public List<string> ChecksumMatches { get; set; } = new();
    public List<string> AsciiStrings { get; set; } = new();
    public List<string> BcdCandidates { get; set; } = new();
    public string ParitySummary { get; set; } = "";
    public string Decoded7Bit { get; set; } = "";
    public bool Likely7Bit { get; set; }

    public string ToFormattedText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Tamanho: {Length} byte(s)");
        sb.AppendLine($"HEX:     {Hex}");
        sb.AppendLine($"ASCII:   {AsciiAnnotated}");
        sb.AppendLine();
        sb.AppendLine("Pistas de Framing:");
        if (FramingHints.Count == 0) sb.AppendLine("  - Nenhum delimitador clássico detectado.");
        else foreach (var h in FramingHints) sb.AppendLine($"  * {h}");

        sb.AppendLine();
        sb.AppendLine("Checksums / CRCs compatíveis:");
        if (ChecksumMatches.Count == 0) sb.AppendLine("  - Nenhum checksum padrão casou no final deste bloco.");
        else foreach (var c in ChecksumMatches) sb.AppendLine($"  [OK] {c}");

        sb.AppendLine();
        sb.AppendLine($"Strings ASCII: {(AsciiStrings.Count == 0 ? "nenhuma" : string.Join(", ", AsciiStrings))}");
        sb.AppendLine($"Candidatos BCD: {(BcdCandidates.Count == 0 ? "nenhum" : string.Join(", ", BcdCandidates))}");
        sb.AppendLine($"Paridade (7E1/7O1): {ParitySummary}");
        if (Likely7Bit) sb.AppendLine($"Decodificado 7-bit: {Decoded7Bit}");
        return sb.ToString();
    }
}

public static class ProtocolAnalyzer
{
    private static readonly Dictionary<byte, string> ControlNames = new()
    {
        [0x00] = "NUL", [0x01] = "SOH", [0x02] = "STX", [0x03] = "ETX",
        [0x04] = "EOT", [0x05] = "ENQ", [0x06] = "ACK", [0x07] = "BEL",
        [0x0A] = "LF",  [0x0D] = "CR",  [0x10] = "DLE", [0x15] = "NAK",
        [0x16] = "SYN", [0x17] = "ETB", [0x1B] = "ESC", [0x7E] = "HDLC_FLAG",
    };

    public static byte[] ParseHexString(string input)
    {
        var cleaned = Regex.Replace(input ?? "", "0x", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, "[^0-9a-fA-F]", "");
        if (cleaned.Length % 2 != 0)
            throw new FormatException("String hexadecimal com número ímpar de dígitos.");
        var result = new byte[cleaned.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = Convert.ToByte(cleaned.Substring(i * 2, 2), 16);
        return result;
    }

    public static ushort Crc16Ccitt(ReadOnlySpan<byte> data, ushort init = 0xFFFF, ushort poly = 0x1021)
    {
        ushort crc = init;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ poly) : (ushort)(crc << 1);
        }
        return crc;
    }

    public static ushort Crc16Modbus(ReadOnlySpan<byte> data, ushort init = 0xFFFF)
    {
        ushort crc = init;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    public static ushort Crc16X25(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0x8408) : (ushort)(crc >> 1);
        }
        return (ushort)~crc;
    }

    public static byte XorLrc(ReadOnlySpan<byte> data)
    {
        byte v = 0;
        foreach (var b in data) v ^= b;
        return v;
    }

    public static byte Sum8(ReadOnlySpan<byte> data)
    {
        int s = 0;
        foreach (var b in data) s += b;
        return (byte)(s & 0xFF);
    }

    public static byte TwosComplementSum8(ReadOnlySpan<byte> data)
    {
        int s = 0;
        foreach (var b in data) s += b;
        return (byte)((-s) & 0xFF);
    }

    private static int PopCount(byte b)
    {
        int c = 0;
        for (int i = 0; i < 8; i++) if (((b >> i) & 1) != 0) c++;
        return c;
    }

    public static FrameAnalysisReport Analyze(byte[] data)
    {
        var rep = new FrameAnalysisReport
        {
            Length = data.Length,
            Hex = BitConverter.ToString(data).Replace('-', ' '),
        };

        var asciiSb = new StringBuilder();
        foreach (var b in data)
        {
            if (ControlNames.TryGetValue(b, out var cname)) asciiSb.Append($"<{cname}>");
            else if (b is >= 32 and < 127) asciiSb.Append((char)b);
            else asciiSb.Append($"[{b:X2}]");
        }
        rep.AsciiAnnotated = asciiSb.ToString();

        if (data.Length > 0)
        {
            if (data[0] == 0x7E || data[^1] == 0x7E)
                rep.FramingHints.Add("Possível quadro HDLC / LAPB (delimitador 0x7E)");
            if (Array.IndexOf(data, (byte)0x02) >= 0 && Array.IndexOf(data, (byte)0x03) >= 0)
                rep.FramingHints.Add("Possível quadro STX (0x02) ... ETX (0x03)");
            if (Array.IndexOf(data, (byte)0x10) >= 0)
                rep.FramingHints.Add("Presença de DLE (0x10) — possível byte stuffing DLE-STX/DLE-ETX");
            if (data.Length == 1 && ControlNames.TryGetValue(data[0], out var singleName))
                rep.FramingHints.Add($"Byte de controle único: {singleName} (0x{data[0]:X2})");
            if (data[0] == 0x16)
                rep.FramingHints.Add("Inicia com SYN (0x16) — possível sincronismo BSC");
        }

        // Strings ASCII >= 3 chars
        int i = 0;
        while (i < data.Length)
        {
            int j = i;
            while (j < data.Length && data[j] is >= 32 and < 127) j++;
            if (j - i >= 3)
                rep.AsciiStrings.Add($"@{i}:\"{Encoding.ASCII.GetString(data, i, j - i)}\"");
            i = j > i ? j : i + 1;
        }

        // Candidatos BCD >= 3 bytes
        i = 0;
        while (i < data.Length)
        {
            int j = i;
            var digits = new StringBuilder();
            while (j < data.Length)
            {
                int hi = (data[j] >> 4) & 0x0F;
                int lo = data[j] & 0x0F;
                if (hi <= 9 && lo <= 9) { digits.Append(hi).Append(lo); j++; }
                else break;
            }
            if (j - i >= 3)
            {
                var seq = digits.ToString();
                if (seq.Any(c => c != '0')) rep.BcdCandidates.Add($"@{i}:{seq}");
            }
            i = j > i ? j : i + 1;
        }

        // Paridade 7E1/7O1
        if (data.Length > 0)
        {
            int evenOk = data.Count(b => PopCount(b) % 2 == 0);
            int oddOk = data.Count(b => PopCount(b) % 2 == 1);
            double rEven = (double)evenOk / data.Length;
            double rOdd = (double)oddOk / data.Length;
            bool hasHigh = data.Any(b => b >= 0x80);
            var stripped = data.Select(b => (byte)(b & 0x7F)).ToArray();
            int printable = stripped.Count(b => b is >= 32 and < 127 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x0A or 0x0D or 0x15);
            rep.Likely7Bit = hasHigh && (rEven >= 0.95 || rOdd >= 0.95) && ((double)printable / data.Length >= 0.8);
            string sug = rEven >= 0.95 ? "7E1" : (rOdd >= 0.95 ? "7O1" : "8N1");
            rep.ParitySummary = $"Sugerido {sug} (par={rEven:0.00}, ímpar={rOdd:0.00})";
            if (rep.Likely7Bit)
            {
                var dec = new StringBuilder();
                foreach (var b in stripped)
                {
                    if (ControlNames.TryGetValue(b, out var cn)) dec.Append($"<{cn}>");
                    else if (b is >= 32 and < 127) dec.Append((char)b);
                    else dec.Append('.');
                }
                rep.Decoded7Bit = dec.ToString();
                rep.FramingHints.Add($"ATENÇÃO: Dados parecem usar paridade {sug} (recebidos em 8N1)!");
            }
        }

        // Checksums / CRCs
        if (data.Length >= 3)
        {
            var starts = new List<int> { 0 };
            if (data[0] is 0x01 or 0x02 or 0x10 or 0x16 or 0x7E && data.Length >= 4)
                starts.Add(1);

            foreach (var start in starts)
            {
                var body1 = data.AsSpan(start, data.Length - start - 1);
                byte tail1 = data[^1];
                if (body1.Length > 0)
                {
                    if (XorLrc(body1) == tail1) rep.ChecksumMatches.Add($"LRC / XOR-8 [{start}:-1] = {tail1:X2}");
                    if (Sum8(body1) == tail1) rep.ChecksumMatches.Add($"SUM-8 [{start}:-1] = {tail1:X2}");
                    if (TwosComplementSum8(body1) == tail1) rep.ChecksumMatches.Add($"SUM-8 Comp2 [{start}:-1] = {tail1:X2}");
                }

                if (data.Length - start >= 4)
                {
                    var ends = new List<(int EndIdx, string Label)> { (data.Length - 2, "final") };
                    if (data[^1] is 0x03 or 0x04 or 0x0D or 0x7E && data.Length - start >= 5)
                        ends.Add((data.Length - 3, "antes do terminador"));

                    foreach (var (endIdx, label) in ends)
                    {
                        var body2 = data.AsSpan(start, endIdx - start);
                        if (body2.Length < 2) continue;
                        ushort valBe = (ushort)((data[endIdx] << 8) | data[endIdx + 1]);
                        ushort valLe = (ushort)((data[endIdx + 1] << 8) | data[endIdx]);

                        var checks = new (string Name, ushort Calc)[]
                        {
                            ("CRC-16/CCITT-FALSE (init FFFF)", Crc16Ccitt(body2, 0xFFFF)),
                            ("CRC-16/XMODEM (init 0000)", Crc16Ccitt(body2, 0x0000)),
                            ("CRC-16/MODBUS (poly A001)", Crc16Modbus(body2, 0xFFFF)),
                            ("CRC-16/IBM (init 0000)", Crc16Modbus(body2, 0x0000)),
                            ("CRC-16/X-25 (HDLC ITU-T)", Crc16X25(body2)),
                        };

                        foreach (var (name, calc) in checks)
                        {
                            if (calc == valBe)
                                rep.ChecksumMatches.Add($"{name} [{start}:{endIdx}] ({label}, BE) = {data[endIdx]:X2} {data[endIdx + 1]:X2}");
                            if (calc == valLe && valLe != valBe)
                                rep.ChecksumMatches.Add($"{name} [{start}:{endIdx}] ({label}, LE) = {data[endIdx]:X2} {data[endIdx + 1]:X2}");
                        }
                    }
                }
            }
        }

        return rep;
    }
}
