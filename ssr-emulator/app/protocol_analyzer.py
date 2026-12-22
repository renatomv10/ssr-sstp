"""Analisador de protocolos binários/seriais para engenharia reversa do enlace TPCI (TIP-200) <-> SSR."""

from __future__ import annotations

import re
from typing import Any

ASCII_CONTROL_NAMES = {
    0x00: "NUL",
    0x01: "SOH",
    0x02: "STX",
    0x03: "ETX",
    0x04: "EOT",
    0x05: "ENQ",
    0x06: "ACK",
    0x07: "BEL",
    0x0A: "LF",
    0x0D: "CR",
    0x10: "DLE",
    0x15: "NAK",
    0x16: "SYN",
    0x17: "ETB",
    0x1B: "ESC",
    0x7E: "HDLC_FLAG",
}


def parse_hex_string(hex_str: str) -> bytes:
    """Converte string hexadecimal flexível ('02 41 42 03', '0x02,0x03', '02414203') em bytes."""
    cleaned = re.sub(r"0x", "", hex_str, flags=re.IGNORECASE)
    cleaned = re.sub(r"[^0-9a-fA-F]", "", cleaned)
    if len(cleaned) % 2 != 0:
        raise ValueError("String hexadecimal com número ímpar de dígitos.")
    return bytes.fromhex(cleaned)


def crc16_ccitt(data: bytes, init: int = 0xFFFF, poly: int = 0x1021) -> int:
    crc = init
    for b in data:
        crc ^= b << 8
        for _ in range(8):
            if crc & 0x8000:
                crc = ((crc << 1) ^ poly) & 0xFFFF
            else:
                crc = (crc << 1) & 0xFFFF
    return crc


def crc16_modbus(data: bytes, init: int = 0xFFFF) -> int:
    crc = init
    for b in data:
        crc ^= b
        for _ in range(8):
            if crc & 1:
                crc = (crc >> 1) ^ 0xA001
            else:
                crc >>= 1
    return crc & 0xFFFF


def crc16_x25(data: bytes) -> int:
    """CRC-16/X-25 (muito comum em HDLC/LAPB/modems telecom ITU-T)."""
    crc = 0xFFFF
    for b in data:
        crc ^= b
        for _ in range(8):
            if crc & 1:
                crc = (crc >> 1) ^ 0x8408
            else:
                crc >>= 1
    return (~crc) & 0xFFFF


def xor_lrc(data: bytes) -> int:
    v = 0
    for b in data:
        v ^= b
    return v & 0xFF


def sum8(data: bytes) -> int:
    return sum(data) & 0xFF


def twos_complement_sum8(data: bytes) -> int:
    return (-sum(data)) & 0xFF


def check_parity_7e1(data: bytes) -> dict[str, Any]:
    """Verifica se os bytes parecem ser 7E1 ou 7O1 recebidos como 8N1 (bit MSB sendo paridade)."""
    if not data:
        return {"likely_7bit": False, "even_matches": 0, "odd_matches": 0, "decoded_7bit": ""}
    even_ok = sum(1 for b in data if bin(b).count("1") % 2 == 0)
    odd_ok = sum(1 for b in data if bin(b).count("1") % 2 == 1)
    ratio_even = even_ok / len(data)
    ratio_odd = odd_ok / len(data)
    stripped = bytes(b & 0x7F for b in data)
    printable = sum(1 for b in stripped if 32 <= b < 127 or b in (0x02, 0x03, 0x04, 0x05, 0x06, 0x0A, 0x0D, 0x15))
    has_high_bits = any(b >= 0x80 for b in data)
    likely = has_high_bits and (ratio_even >= 0.95 or ratio_odd >= 0.95) and (printable / len(data) >= 0.8)
    decoded = "".join(
        f"<{ASCII_CONTROL_NAMES[b]}>" if b in ASCII_CONTROL_NAMES else (chr(b) if 32 <= b < 127 else ".")
        for b in stripped
    )
    return {
        "likely_7bit": likely,
        "suggested_framing": "7E1" if ratio_even >= 0.95 else ("7O1" if ratio_odd >= 0.95 else "8N1"),
        "even_parity_ratio": round(ratio_even, 3),
        "odd_parity_ratio": round(ratio_odd, 3),
        "decoded_7bit": decoded,
    }


def detect_bcd_digits(data: bytes) -> list[dict[str, Any]]:
    """Procura sequências de 3+ bytes que sejam BCD válido (muito usado em números telefônicos embarcados)."""
    findings: list[dict[str, Any]] = []
    i = 0
    while i < len(data):
        j = i
        digits = []
        while j < len(data):
            hi = (data[j] >> 4) & 0x0F
            lo = data[j] & 0x0F
            if hi <= 9 and lo <= 9:
                digits.append(f"{hi}{lo}")
                j += 1
            else:
                break
        if j - i >= 3:
            seq = "".join(digits)
            if set(seq) != {"0"}:
                findings.append({"offset": i, "length": j - i, "bcd_value": seq})
        i = j + 1 if j > i else i + 1
    return findings


def detect_checksums(data: bytes) -> list[dict[str, Any]]:
    """Testa automaticamente algoritmos clássicos de checksum/CRC nos últimos 1 ou 2 bytes."""
    matches: list[dict[str, Any]] = []
    if len(data) < 3:
        return matches

    # Testa diferentes fatias iniciais (ex: pacote inteiro ou pulando STX/SOH/FLAG no índice 0)
    starts = [0]
    if data[0] in (0x01, 0x02, 0x10, 0x16, 0x7E) and len(data) >= 4:
        starts.append(1)

    for start in starts:
        # 1-byte checksums (último byte)
        body1 = data[start:-1]
        tail1 = data[-1]
        if body1:
            checks_1b = [
                ("LRC / XOR-8", xor_lrc(body1)),
                ("SUM-8", sum8(body1)),
                ("SUM-8 (Complemento de 2)", twos_complement_sum8(body1)),
            ]
            for name, calc in checks_1b:
                if calc == tail1:
                    matches.append(
                        {
                            "algorithm": name,
                            "slice": f"[{start}:-1]",
                            "expected_hex": f"{tail1:02X}",
                            "endian": "1-byte",
                        }
                    )

        # 2-byte CRCs (últimos 2 bytes, Big-Endian e Little-Endian)
        if len(data) - start >= 4:
            # Também testa se há ETX/FLAG no último byte e CRC nos 2 anteriores
            end_candidates = [(len(data) - 2, data[-2:], "final")]
            if data[-1] in (0x03, 0x04, 0x0D, 0x7E) and len(data) - start >= 5:
                end_candidates.append((len(data) - 3, data[-3:-1], "antes do terminador"))

            for end_idx, tail2, pos_label in end_candidates:
                body2 = data[start:end_idx]
                if len(body2) < 2:
                    continue
                val_be = (tail2[0] << 8) | tail2[1]
                val_le = (tail2[1] << 8) | tail2[0]
                checks_2b = [
                    ("CRC-16/CCITT-FALSE (init FFFF)", crc16_ccitt(body2, 0xFFFF)),
                    ("CRC-16/XMODEM (init 0000)", crc16_ccitt(body2, 0x0000)),
                    ("CRC-16/MODBUS (poly A001)", crc16_modbus(body2, 0xFFFF)),
                    ("CRC-16/IBM (init 0000)", crc16_modbus(body2, 0x0000)),
                    ("CRC-16/X-25 (HDLC ITU-T)", crc16_x25(body2)),
                ]
                for name, calc in checks_2b:
                    if calc == val_be:
                        matches.append(
                            {
                                "algorithm": name,
                                "slice": f"[{start}:{end_idx}] ({pos_label})",
                                "expected_hex": tail2.hex(" ").upper(),
                                "endian": "Big-Endian",
                            }
                        )
                    if calc == val_le and val_le != val_be:
                        matches.append(
                            {
                                "algorithm": name,
                                "slice": f"[{start}:{end_idx}] ({pos_label})",
                                "expected_hex": tail2.hex(" ").upper(),
                                "endian": "Little-Endian",
                            }
                        )
    return matches


def analyze_frame(data: bytes) -> dict[str, Any]:
    """Retorna relatório completo de engenharia reversa para um bloco de bytes capturado."""
    control_markers = [
        {"offset": idx, "byte": f"0x{b:02X}", "name": ASCII_CONTROL_NAMES[b]}
        for idx, b in enumerate(data)
        if b in ASCII_CONTROL_NAMES
    ]

    framing_hints: list[str] = []
    if data:
        if data[0] == 0x7E or data[-1] == 0x7E:
            framing_hints.append("Possível quadro HDLC / LAPB (delimitador 0x7E)")
        if 0x02 in data and 0x03 in data:
            framing_hints.append("Possível quadro STX (0x02) ... ETX (0x03)")
        if 0x10 in data:
            framing_hints.append("Presença de DLE (0x10) — possível byte stuffing DLE-STX/DLE-ETX")
        if len(data) == 1 and data[0] in (0x04, 0x05, 0x06, 0x15):
            framing_hints.append(f"Byte de controle único: {ASCII_CONTROL_NAMES[data[0]]} (0x{data[0]:02X})")
        if data[0] == 0x16:
            framing_hints.append("Inicia com SYN (0x16) — possível sincronismo BSC / síncrono")

    ascii_strings = [
        {"offset": m.start(), "text": m.group().decode("ascii", errors="ignore")}
        for m in re.finditer(rb"[\x20-\x7E]{3,}", data)
    ]

    parity_info = check_parity_7e1(data)
    if parity_info["likely_7bit"]:
        framing_hints.append(
            f"ATENÇÃO: Dados parecem usar paridade {parity_info['suggested_framing']} (recebidos em 8N1)!"
        )

    checksum_matches = detect_checksums(data)
    bcd_findings = detect_bcd_digits(data)

    return {
        "length": len(data),
        "hex": data.hex(" ").upper(),
        "ascii_annotated": "".join(
            f"<{ASCII_CONTROL_NAMES[b]}>" if b in ASCII_CONTROL_NAMES else (chr(b) if 32 <= b < 127 else f"[{b:02X}]")
            for b in data
        ),
        "control_markers": control_markers,
        "framing_hints": framing_hints,
        "ascii_strings": ascii_strings,
        "bcd_candidates": bcd_findings,
        "parity_check": parity_info,
        "checksum_matches": checksum_matches,
    }
