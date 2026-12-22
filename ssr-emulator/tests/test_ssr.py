"""Testes automatizados do Emulador SSR / SSTP, Analisador de Protocolo e Simulador TIP-200."""

from __future__ import annotations

import json
import tempfile
import threading
import time
import urllib.request
from pathlib import Path

import uvicorn

from app.database import SSRDatabase
from app.main import app
from app.modem_gateway import ModemGateway
from app.protocol_analyzer import analyze_frame, crc16_ccitt, parse_hex_string, xor_lrc
from app.protocol_engine import ProtocolEngine, build_ref_frame, parse_ref_frames
from app.tip200_simulator import TIP200Simulator


def test_protocol_analyzer_checksums_and_framing() -> None:
    # Frame STX + dados + ETX + CRC16-CCITT (Big-Endian)
    body = b"\x02HELLO123\x03"
    crc = crc16_ccitt(body[1:], init=0xFFFF)
    pkt = body + bytes([(crc >> 8) & 0xFF, crc & 0xFF])
    rep = analyze_frame(pkt)
    assert rep["length"] == len(pkt)
    assert any("STX" in h for h in rep["framing_hints"])
    assert any("CRC-16/CCITT-FALSE" in m["algorithm"] for m in rep["checksum_matches"])

    # Frame com LRC / XOR-8
    data = b"\x02TESTE\x03"
    lrc = xor_lrc(data)
    rep_lrc = analyze_frame(data + bytes([lrc]))
    assert any("LRC / XOR-8" in m["algorithm"] for m in rep_lrc["checksum_matches"])

    # Detecção de 7E1 recebido como 8N1
    ascii_msg = b"TPCI0101"
    encoded_7e1 = bytes((b | 0x80) if (bin(b).count("1") % 2 == 1) else b for b in ascii_msg)
    rep_7e1 = analyze_frame(encoded_7e1)
    assert rep_7e1["parity_check"]["likely_7bit"] is True
    assert rep_7e1["parity_check"]["suggested_framing"] == "7E1"


def test_ref_frame_roundtrip() -> None:
    raw = build_ref_frame(0x10, {"comm_type": "00", "terminal_number": "101"})
    buf = bytearray(b"\xFF\x00" + raw)
    frames = parse_ref_frames(buf)
    assert len(frames) == 1
    cmd, payload, _ = frames[0]
    assert cmd == 0x10
    assert payload["terminal_number"] == "101"
    assert len(buf) == 0


def test_virtual_tip200_installation_and_rejection_flow() -> None:
    with tempfile.TemporaryDirectory() as tmpdir:
        db = SSRDatabase(db_path=Path(tmpdir) / "test_ssr.db")
        db.update_config({"protocol_mode": "ssr_emulator"})

        ws_events: list[tuple[str, dict]] = []
        engine_ref: dict[str, ProtocolEngine] = {}

        gw = ModemGateway(
            on_event=lambda t, d: ws_events.append((t, d)),
            on_data_rx=lambda sid, b: engine_ref["e"].on_data_rx(sid, b),
            on_session_open=lambda sid, tr, bn: engine_ref["e"].on_session_open(sid, tr, bn),
            on_session_close=lambda sid, rs: engine_ref["e"].on_session_close(sid, rs),
        )
        eng = ProtocolEngine(
            db=db,
            send_bytes=gw.send_raw_bytes,
            emit_ws=lambda t, d: ws_events.append((t, d)),
        )
        engine_ref["e"] = eng
        sim = TIP200Simulator(gateway=gw, emit_ws=lambda t, d: ws_events.append((t, d)))
        gw.connect_virtual(tx_callback=sim.on_bytes_from_ssr, hangup_callback=sim.on_ssr_hangup)

        # 1) Instalação bem-sucedida (00)
        sim.start_communication("00")
        deadline = time.time() + 5.0
        while not sim.installed and time.time() < deadline:
            time.sleep(0.05)
        assert sim.installed is True
        assert "INSTALACAO OK" in sim.line1
        term = db.get_terminal_by_number("101")
        assert term is not None and term["status"] == "instalado"

        # Aguarda encerramento completo da sessão anterior
        deadline = time.time() + 5.0
        while gw.state != "idle" and time.time() < deadline:
            time.sleep(0.05)

        # 2) Comunicação de dados (04) enviando bilhetes
        sim.start_communication("04")
        deadline = time.time() + 5.0
        while (len(db.list_call_records()) < 2 or gw.state != "idle") and time.time() < deadline:
            time.sleep(0.05)
        assert len(db.list_call_records()) >= 2

        # 3) Teste de rejeição: Técnico Inválido
        sim.configure({"technician_reg": "9999999999"})
        sim.start_communication("05")
        deadline = time.time() + 5.0
        while ("TECNICO" not in sim.line1.upper().replace("É", "E") or gw.state != "idle") and time.time() < deadline:
            time.sleep(0.05)
        assert "TÉCNICO" in sim.line1.upper() or "TECNICO" in sim.line1.upper()
        gw.disconnect()


def test_http_api_smoke() -> None:
    config = uvicorn.Config(app, host="127.0.0.1", port=18088, log_level="error")
    server = uvicorn.Server(config)
    thread = threading.Thread(target=server.run, daemon=True)
    thread.start()

    deadline = time.time() + 5.0
    while not server.started and time.time() < deadline:
        time.sleep(0.05)
    assert server.started, "Uvicorn não iniciou no tempo esperado."

    try:
        base = "http://127.0.0.1:18088"
        with urllib.request.urlopen(f"{base}/") as resp:
            assert resp.status == 200
            html = resp.read().decode("utf-8")
            assert "Emulador SSR / SSTP" in html

        with urllib.request.urlopen(f"{base}/api/modem/presets") as resp:
            assert resp.status == 200
            data = json.loads(resp.read().decode("utf-8"))
            assert "v22_1200_raw" in data["presets"]

        req = urllib.request.Request(
            f"{base}/api/analyze",
            data=json.dumps({"hex_data": "02 30 30 03 03"}).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req) as resp:
            assert resp.status == 200
            data = json.loads(resp.read().decode("utf-8"))
            assert data["analysis"]["length"] == 5

        with urllib.request.urlopen(f"{base}/api/terminals") as resp:
            assert resp.status == 200
            data = json.loads(resp.read().decode("utf-8"))
            assert len(data["terminals"]) >= 1
    finally:
        server.should_exit = True
        thread.join(timeout=3.0)


if __name__ == "__main__":
    test_protocol_analyzer_checksums_and_framing()
    test_ref_frame_roundtrip()
    test_virtual_tip200_installation_and_rejection_flow()
    test_http_api_smoke()
    print("TODOS OS TESTES PASSARAM COM SUCESSO!")
