"""
Motor de Protocolo Plugável para o Emulador SSR.

Modos suportados:
  1. sniffer      - Captura passiva byte-a-byte + análise automática (CRC/framing/ASCII/BCD/7E1).
  2. auto_reply   - Sniffer + regras configuráveis de resposta automática (engenharia reversa iterativa).
  3. ssr_emulator - Protocolo SSR de referência (usado com o simulador TIP-200 e como base para o protocolo real).

Protocolo de Referência (Draft CPqD-TIP200):
  Frame: [STX 0x02] [LEN_HI LEN_LO] [CMD] [PAYLOAD UTF-8/JSON] [ETX 0x03] [CRC16_HI CRC16_LO]
  Controle simples: ENQ (0x05), ACK (0x06), NAK (0x15), EOT (0x04)
"""

from __future__ import annotations

import json
import threading
import time
from typing import Any, Callable, Optional

from .database import COMM_TYPES, SSRDatabase, now_iso
from .protocol_analyzer import analyze_frame, crc16_ccitt, parse_hex_string

STX = 0x02
ETX = 0x03
EOT = 0x04
ENQ = 0x05
ACK = 0x06
NAK = 0x15


def build_ref_frame(cmd: int, payload_obj: dict[str, Any]) -> bytes:
    """Empacota um frame do protocolo SSR de referência com CRC-16/CCITT."""
    body = json.dumps(payload_obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    length = 1 + len(body)  # CMD + payload
    header = bytes([STX, (length >> 8) & 0xFF, length & 0xFF, cmd & 0xFF])
    core = header + body + bytes([ETX])
    crc = crc16_ccitt(core[1:], init=0xFFFF)  # CRC sobre LEN..ETX
    return core + bytes([(crc >> 8) & 0xFF, crc & 0xFF])


def parse_ref_frames(buf: bytearray) -> list[tuple[int, dict[str, Any], bytes]]:
    """Extrai frames completos válidos do buffer (e remove bytes consumidos)."""
    frames: list[tuple[int, dict[str, Any], bytes]] = []
    while True:
        stx_idx = buf.find(bytes([STX]))
        if stx_idx < 0:
            break
        if stx_idx > 0:
            del buf[:stx_idx]
        if len(buf) < 7:
            break
        length = (buf[1] << 8) | buf[2]
        total_len = 3 + length + 3  # STX + LEN(2) + (CMD+BODY) + ETX + CRC(2)
        if total_len > 8192:
            # Falso STX — descarta 1 byte e continua
            del buf[:1]
            continue
        if len(buf) < total_len:
            break
        candidate = bytes(buf[:total_len])
        if candidate[3 + length] != ETX:
            del buf[:1]
            continue
        recv_crc = (candidate[-2] << 8) | candidate[-1]
        calc_crc = crc16_ccitt(candidate[1:-2], init=0xFFFF)
        if recv_crc != calc_crc:
            del buf[:1]
            continue
        cmd = candidate[3]
        payload_bytes = candidate[4 : 3 + length]
        try:
            payload = json.loads(payload_bytes.decode("utf-8"))
        except Exception:
            payload = {"raw": payload_bytes.hex(" ").upper()}
        frames.append((cmd, payload, candidate))
        del buf[:total_len]
    return frames


class ProtocolEngine:
    """Orquestra captura, análise de frames e respostas do Emulador SSR."""

    def __init__(
        self,
        db: SSRDatabase,
        send_bytes: Callable[[bytes, str], None],
        emit_ws: Callable[[str, dict[str, Any]], None],
    ) -> None:
        self.db = db
        self._send_bytes = send_bytes
        self._emit_ws = emit_ws
        self._lock = threading.RLock()
        self._session_buffers: dict[str, bytearray] = {}
        self._session_raw: dict[str, bytearray] = {}
        self._last_rx_time: dict[str, float] = {}
        self._idle_timers: dict[str, threading.Timer] = {}

    def on_session_open(self, session_id: str, transport: str, banner: str) -> None:
        cfg = self.db.get_config()
        mode = cfg["protocol_mode"]
        self.db.create_session(
            session_id=session_id,
            transport=transport,
            protocol_mode=mode,
            comm_type="RAW",
        )
        ev = self.db.append_capture_event(session_id, "EVENT", b"", f"Conectado: {banner} (modo={mode})")
        with self._lock:
            self._session_buffers[session_id] = bytearray()
            self._session_raw[session_id] = bytearray()
            self._last_rx_time[session_id] = time.monotonic()

        self._emit_ws("capture_event", ev)
        self._emit_ws("session_update", {"session_id": session_id, "status": "em_andamento", "mode": mode})

        if mode == "auto_reply":
            self._trigger_rules(session_id, trigger="on_connect", data=b"")
        elif mode == "ssr_emulator":
            # No emulador de referência, o SSR envia ENQ pronto para receber identificação do TPCI
            self._transmit(session_id, bytes([ENQ]), "SSR pronto (ENQ 0x05)")

    def on_session_close(self, session_id: str, reason: str) -> None:
        with self._lock:
            timer = self._idle_timers.pop(session_id, None)
            if timer:
                timer.cancel()
            raw_all = bytes(self._session_raw.pop(session_id, b""))
            self._session_buffers.pop(session_id, None)
            self._last_rx_time.pop(session_id, None)

        ev = self.db.append_capture_event(session_id, "EVENT", b"", f"Sessão encerrada: {reason}")
        analysis_summary = ""
        if raw_all:
            report = analyze_frame(raw_all)
            hints = "; ".join(report["framing_hints"]) if report["framing_hints"] else "Sem padrão conhecido ainda"
            analysis_summary = f"{len(raw_all)} bytes RX | {hints}"
        self.db.update_session(
            session_id,
            ended_at=now_iso(),
            summary=analysis_summary or reason,
        )
        self._emit_ws("capture_event", ev)
        self._emit_ws("session_update", {"session_id": session_id, "status": "encerrada", "reason": reason})

    def send_manual(self, session_id: str, raw_bytes: bytes, note: str = "TX Manual") -> dict[str, Any]:
        return self._transmit(session_id, raw_bytes, note)

    def _transmit(self, session_id: str, data: bytes, note: str = "") -> dict[str, Any]:
        ev = self.db.append_capture_event(session_id, "TX", data, note)
        self._emit_ws("capture_event", ev)
        self._send_bytes(data, note)
        return ev

    def on_data_rx(self, session_id: str, chunk: bytes) -> None:
        if not chunk:
            return
        cfg = self.db.get_config()
        mode = cfg["protocol_mode"]

        with self._lock:
            buf = self._session_buffers.setdefault(session_id, bytearray())
            raw_acc = self._session_raw.setdefault(session_id, bytearray())
            buf.extend(chunk)
            raw_acc.extend(chunk)
            self._last_rx_time[session_id] = time.monotonic()

        analysis = analyze_frame(chunk)
        note_parts = []
        if analysis["framing_hints"]:
            note_parts.append(" | ".join(analysis["framing_hints"]))
        if analysis["checksum_matches"]:
            algos = ", ".join(m["algorithm"] for m in analysis["checksum_matches"][:2])
            note_parts.append(f"CRC/CHK detectado: {algos}")

        ev = self.db.append_capture_event(session_id, "RX", chunk, " — ".join(note_parts))
        ev["analysis"] = analysis
        self._emit_ws("capture_event", ev)

        if mode == "auto_reply":
            self._trigger_rules(session_id, trigger="on_rx", data=chunk)
            self._schedule_idle_rules(session_id)
        elif mode == "ssr_emulator":
            self._process_reference_protocol(session_id)

    # --- Regras de Auto-Resposta (para Engenharia Reversa) ---
    def _trigger_rules(self, session_id: str, trigger: str, data: bytes) -> None:
        rules = [r for r in self.db.list_rules() if r["enabled"]]
        for rule in rules:
            matched = False
            mtype = rule["match_type"]
            mval = rule["match_value"]
            if trigger == "on_connect" and mtype == "on_connect":
                matched = True
            elif trigger == "on_rx" and mtype in ("contains_hex", "starts_with_hex"):
                try:
                    needle = parse_hex_string(mval)
                except ValueError:
                    continue
                if needle:
                    if mtype == "contains_hex" and needle in data:
                        matched = True
                    elif mtype == "starts_with_hex" and data.startswith(needle):
                        matched = True
            if matched:
                self._fire_rule_delayed(session_id, rule)
                break

    def _schedule_idle_rules(self, session_id: str) -> None:
        rules = [r for r in self.db.list_rules() if r["enabled"] and r["match_type"] == "on_idle_ms"]
        if not rules:
            return
        rule = rules[0]
        try:
            idle_ms = max(50, int(rule["match_value"] or 300))
        except ValueError:
            idle_ms = 300

        with self._lock:
            old = self._idle_timers.pop(session_id, None)
            if old:
                old.cancel()
            t = threading.Timer(idle_ms / 1000.0, self._fire_rule_delayed, args=(session_id, rule))
            t.daemon = True
            self._idle_timers[session_id] = t
            t.start()

    def _fire_rule_delayed(self, session_id: str, rule: dict[str, Any]) -> None:
        try:
            reply_bytes = parse_hex_string(rule["reply_hex"])
        except ValueError:
            return
        if not reply_bytes:
            return
        delay = max(0, int(rule.get("delay_ms", 0))) / 1000.0
        if delay > 0:
            time.sleep(delay)
        with self._lock:
            if session_id not in self._session_raw:
                return
        self._transmit(session_id, reply_bytes, f"Auto-Resposta: {rule['name']}")

    # --- Protocolo SSR de Referência (fluxo completo do Manual TIP-200) ---
    def _process_reference_protocol(self, session_id: str) -> None:
        with self._lock:
            buf = self._session_buffers.get(session_id)
            if buf is None:
                return
            frames = parse_ref_frames(buf)

        for cmd, payload, _raw in frames:
            if cmd == 0x10:
                self._handle_tpci_hello(session_id, payload)
            elif cmd == 0x20:
                self._handle_tpci_records(session_id, payload)
            elif cmd == 0x30:
                self._handle_table_ack(session_id, payload)
            elif cmd == 0x40:
                self._handle_tpci_bye(session_id, payload)

    def _handle_tpci_hello(self, session_id: str, payload: dict[str, Any]) -> None:
        cfg = self.db.get_config()
        comm_type = str(payload.get("comm_type", "00")).zfill(2)
        terminal_number = str(payload.get("terminal_number", "")).strip()
        serial_number = str(payload.get("serial_number", "")).strip()
        tech_reg = str(payload.get("technician_reg", "")).strip()
        eprom_version = str(payload.get("eprom_version", "0100")).strip()
        seq_number = int(payload.get("seq_number", 0))
        counters = payload.get("counters")

        self.db.update_session(
            session_id,
            terminal_number=terminal_number,
            comm_type=comm_type,
        )

        # 1. Validação do Técnico (em Instalação 00 e Desativação 05)
        if comm_type in ("00", "05") and cfg["validate_technician"]:
            tech = self.db.validate_technician(tech_reg)
            if not tech:
                self._send_reject(session_id, "TÉCNICO INVÁLIDO", "TECH_INVALID")
                return

        # 2. Validação do Terminal na base SSR
        terminal = self.db.get_terminal_by_number(terminal_number)
        if not terminal:
            if cfg["validate_terminal"]:
                self._send_reject(session_id, "NÃO CADASTRADO", "NOT_REGISTERED")
                return
            terminal = self.db.create_terminal(
                {
                    "terminal_number": terminal_number,
                    "serial_number": serial_number or "AUTO-DISCOVER",
                    "status": "pendente",
                }
            )

        # 3. Validação de estado (Seção 4.8.4.A: EST. SSTP INVÁLIDO)
        if comm_type == "00" and terminal["status"] == "instalado" and not cfg["allow_reinstall_installed"]:
            self._send_reject(session_id, "EST. SSTP INVÁLIDO", "INVALID_STATE")
            return

        # 4. Validação de EPROM (Seção 4.8.4.E)
        if cfg["validate_eprom"] and eprom_version not in cfg["enabled_eproms"]:
            self._send_reject(session_id, "EPROM INVÁLIDA", "INVALID_EPROM")
            return

        # 5. Validação de Número Sequencial (Seção 4.8.4.D)
        if comm_type not in ("00",) and cfg["validate_seq"] and seq_number != terminal["seq_number"]:
            self._send_reject(session_id, "NUM. SEQ. INVÁLIDO", "INVALID_SEQ")
            return

        # Atualiza contadores e informações recebidas
        new_seq = terminal["seq_number"] + 1
        updates: dict[str, Any] = {
            "last_comm_at": now_iso(),
            "last_comm_type": f"{comm_type} - {COMM_TYPES.get(comm_type, 'Outro')}",
            "seq_number": new_seq,
        }
        if serial_number:
            updates["serial_number"] = serial_number
        if eprom_version:
            updates["eprom_version"] = eprom_version
        if isinstance(counters, dict):
            merged = dict(terminal["counters"])
            merged.update(counters)
            updates["counters"] = merged

        if comm_type == "05":
            updates["status"] = "desativado"
        elif comm_type in ("03", "08", "11"):
            updates["status"] = "fora_de_operacao"
        elif comm_type == "02":
            updates["status"] = "leitora_obstruida"
        elif comm_type == "00":
            updates["status"] = "instalado"

        terminal = self.db.update_terminal(terminal["id"], updates) or terminal
        tariff = self.db.get_tariff_table(terminal["tariff_table_id"]) or self.db.list_tariff_tables()[0]

        # Envia resposta de autorização + relógio + configuração + tabela em blocos
        auth_resp = {
            "accepted": True,
            "comm_type": comm_type,
            "datetime": now_iso(),
            "seq_number": new_seq,
            "billing_mode": terminal["billing_mode"],
            "display_mode": terminal["display_mode"],
            "media_message": terminal["media_message"],
            "f1": terminal["f1_number"],
            "f2": terminal["f2_number"],
            "f3": terminal["f3_number"],
            "next_comm_hour": terminal["next_comm_hour"],
            "send_table": comm_type in ("00", "04", "07"),
            "tariff_version": tariff["version"],
            "total_blocks": 4 if comm_type in ("00", "04", "07") else 0,
        }
        self._transmit(
            session_id,
            build_ref_frame(0x11, auth_resp),
            f"SSR Autorizou {COMM_TYPES.get(comm_type, comm_type)} (TPCI {terminal_number})",
        )

        # Se precisa baixar tabela, envia os 4 blocos simulando RECEBENDO TABELA 25%..100%
        if auth_resp["send_table"]:
            blocks = [
                {"block": 1, "total": 4, "pct": 25, "section": "prefixos_gratis", "data": tariff["free_prefixes"]},
                {"block": 2, "total": 4, "pct": 50, "section": "cadencias", "data": tariff["cadences"]},
                {
                    "block": 3,
                    "total": 4,
                    "pct": 75,
                    "section": "tarifa_moeda",
                    "data": {"unit_value_brl": tariff["unit_value_brl"], "blocked_cards": tariff["blocked_cards"]},
                },
                {
                    "block": 4,
                    "total": 4,
                    "pct": 100,
                    "section": "teclas_e_midia",
                    "data": {
                        "f1": terminal["f1_number"],
                        "f2": terminal["f2_number"],
                        "f3": terminal["f3_number"],
                        "media": terminal["media_message"],
                    },
                },
            ]
            for blk in blocks:
                time.sleep(0.18)
                self._transmit(
                    session_id,
                    build_ref_frame(0x31, blk),
                    f"Enviando Tabela bloco {blk['block']}/4 ({blk['pct']}%)",
                )

        self.db.update_session(session_id, status="ok", summary=f"Sucesso ({comm_type}) TPCI {terminal_number}")
        self._emit_ws("terminals_changed", {"terminal_number": terminal_number})

    def _handle_tpci_records(self, session_id: str, payload: dict[str, Any]) -> None:
        terminal_number = str(payload.get("terminal_number", ""))
        records = payload.get("records", [])
        count = 0
        for rec in records:
            rec["terminal_number"] = terminal_number
            self.db.add_call_record(rec)
            count += 1
        self._transmit(
            session_id,
            build_ref_frame(0x21, {"ack": True, "saved": count}),
            f"SSR recebeu {count} bilhete(s) de chamada",
        )
        self._emit_ws("records_changed", {"count": count})

    def _handle_table_ack(self, session_id: str, payload: dict[str, Any]) -> None:
        pct = payload.get("pct", 100)
        self._transmit(session_id, bytes([ACK]), f"ACK confirmação tabela {pct}%")

    def _handle_tpci_bye(self, session_id: str, payload: dict[str, Any]) -> None:
        self._transmit(session_id, bytes([EOT]), "SSR finalizou comunicação (EOT 0x04)")

    def _send_reject(self, session_id: str, display_msg: str, code: str) -> None:
        self.db.update_session(
            session_id,
            status="rejeitado",
            reject_reason=display_msg,
            summary=f"Rejeitado: {display_msg}",
        )
        self._transmit(
            session_id,
            build_ref_frame(0x12, {"accepted": False, "code": code, "display_message": display_msg}),
            f"SSR REJEITOU: {display_msg}",
        )
