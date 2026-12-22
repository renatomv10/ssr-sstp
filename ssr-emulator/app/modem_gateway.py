"""Gateway de Modem Analógico (Serial COMx via pyserial) + Transporte Virtual Loopback."""

from __future__ import annotations

import queue
import threading
import time
import uuid
from typing import Any, Callable, Optional

import serial
import serial.tools.list_ports

MODEM_PRESETS: dict[str, dict[str, Any]] = {
    "v22_1200_raw": {
        "label": "ITU V.22 — 1200 bps Full-Duplex (Recomendado CPqD/TIP-200)",
        "description": "Desativa correção de erro (V.42/MNP) e compressão, travando em V.22 1200 bps.",
        "baudrate": 9600,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "ATX4",
            "AT&K0",
            "AT%C0",
            "AT\\N0",
            "AT+MS=V22,0,1200,1200,1200,1200",
            "ATS0=0",
        ],
    },
    "v22_1200_usr": {
        "label": "USRobotics / Conexant — V.22 1200 bps Direto (&Q0/&N2)",
        "description": "Alternativa para modems USR/Rockwell/Conexant que usam comandos &N e &Q.",
        "baudrate": 1200,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "AT&K0",
            "AT&Q0",
            "AT&N2",
            "AT&M0",
            "ATS0=0",
        ],
    },
    "v23_1200_75": {
        "label": "ITU V.23 — 1200/75 bps FSK Assimétrico",
        "description": "Para testar caso o modem do TIP-200 negocie em FSK V.23 (1200/75).",
        "baudrate": 9600,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "AT&K0",
            "AT%C0",
            "AT\\N0",
            "AT+MS=V23C,0,75,1200,75,1200",
            "ATS0=0",
        ],
    },
    "bell212_1200": {
        "label": "Bell 212A — 1200 bps Full-Duplex",
        "description": "Modulação Bell 212A (1200 bps), variante americana equivalente ao V.22.",
        "baudrate": 9600,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "AT&K0",
            "AT%C0",
            "AT\\N0",
            "AT+MS=B212,0,1200,1200,1200,1200",
            "ATS0=0",
        ],
    },
    "v21_300": {
        "label": "ITU V.21 — 300 bps FSK (Teste Baixa Velocidade)",
        "description": "Útil para diagnosticar se o modem do orelhão tenta fallback em 300 bps.",
        "baudrate": 9600,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "AT&K0",
            "AT\\N0",
            "AT+MS=V21,0,300,300,300,300",
            "ATS0=0",
        ],
    },
    "auto_safe": {
        "label": "Auto-Negociação Segura (300–2400 bps sem V.42)",
        "description": "Deixa o modem auto-negociar velocidade baixa sem travar em protocolos modernos.",
        "baudrate": 9600,
        "bytesize": 8,
        "parity": "N",
        "stopbits": 1,
        "init_commands": [
            "ATZ",
            "ATE0",
            "ATV1",
            "AT&K0",
            "AT%C0",
            "AT\\N0",
            "AT+MS=V22B,1,300,2400,300,2400",
            "ATS0=0",
        ],
    },
}


def list_serial_ports() -> list[dict[str, str]]:
    ports = []
    for p in serial.tools.list_ports.comports():
        ports.append(
            {
                "device": p.device,
                "description": p.description or p.device,
                "hwid": p.hwid or "",
            }
        )
    return ports


class ModemGateway:
    """
    Gerencia conexão física com modem analógico (COMx) ou canal virtual com o simulador TIP-200.

    Estados:
      - disconnected: Porta fechada
      - idle: Porta aberta, modem inicializado, aguardando RING ou discagem ATDT
      - ringing: Detectou RING na linha telefônica
      - dialing: Discando para um TPCI (comunicação tipo 07)
      - online: Enlace estabelecido (CONNECT) — tráfego binário fluindo para o ProtocolEngine
    """

    def __init__(
        self,
        on_event: Callable[[str, dict[str, Any]], None],
        on_data_rx: Callable[[str, bytes], None],
        on_session_open: Callable[[str, str, str], None],
        on_session_close: Callable[[str, str], None],
    ) -> None:
        self._on_event = on_event
        self._on_data_rx = on_data_rx
        self._on_session_open = on_session_open
        self._on_session_close = on_session_close

        self._lock = threading.RLock()
        self._ser: Optional[serial.Serial] = None
        self._reader_thread: Optional[threading.Thread] = None
        self._stop_event = threading.Event()

        self.mode: str = "disconnected"  # "serial" | "virtual" | "disconnected"
        self.state: str = "disconnected"  # disconnected | idle | ringing | dialing | online
        self.port: str = ""
        self.preset: str = "v22_1200_raw"
        self.baudrate: int = 9600
        self.framing: str = "8N1"
        self.auto_answer: bool = True
        self.answer_after_rings: int = 1
        self.ring_count: int = 0
        self.connect_banner: str = ""
        self.current_session_id: Optional[str] = None
        self.last_error: str = ""
        self.line_signals: dict[str, bool] = {"cd": False, "ri": False, "dsr": False, "cts": False}

        # Filas do modo virtual (TIP-200 simulado <-> SSR Gateway)
        self._virtual_rx_queue: queue.Queue[bytes] = queue.Queue()
        self._virtual_tx_callback: Optional[Callable[[bytes], None]] = None
        self._virtual_hangup_callback: Optional[Callable[[], None]] = None

        self._cmd_buffer = bytearray()

    def get_status(self) -> dict[str, Any]:
        with self._lock:
            return {
                "mode": self.mode,
                "state": self.state,
                "port": self.port,
                "preset": self.preset,
                "baudrate": self.baudrate,
                "framing": self.framing,
                "auto_answer": self.auto_answer,
                "answer_after_rings": self.answer_after_rings,
                "ring_count": self.ring_count,
                "connect_banner": self.connect_banner,
                "current_session_id": self.current_session_id,
                "last_error": self.last_error,
                "line_signals": dict(self.line_signals),
            }

    def _emit_status(self, message: str = "") -> None:
        payload = self.get_status()
        if message:
            payload["message"] = message
        self._on_event("modem_status", payload)

    def _emit_at(self, direction: str, text: str) -> None:
        self._on_event(
            "modem_at",
            {
                "direction": direction,
                "text": text,
                "ts_ms": int(time.time() * 1000),
                "session_id": self.current_session_id or "",
            },
        )

    def connect_virtual(
        self,
        tx_callback: Callable[[bytes], None],
        hangup_callback: Optional[Callable[[], None]] = None,
    ) -> dict[str, Any]:
        self.disconnect()
        with self._lock:
            self.mode = "virtual"
            self.state = "idle"
            self.port = "VIRTUAL-LOOPBACK"
            self.baudrate = 1200
            self.framing = "8N1"
            self.last_error = ""
            self._virtual_tx_callback = tx_callback
            self._virtual_hangup_callback = hangup_callback
            self.line_signals = {"cd": False, "ri": False, "dsr": True, "cts": True}
        self._emit_at("EVENT", "Modem Virtual inicializado (1200 bps V.22 loopback) — aguardando chamada do TIP-200")
        self._emit_status("Modo Virtual ativo")
        return self.get_status()

    def connect_serial(
        self,
        port: str,
        preset: str = "v22_1200_raw",
        baudrate: Optional[int] = None,
        framing: str = "8N1",
        auto_answer: bool = True,
        answer_after_rings: int = 1,
        custom_init_commands: Optional[list[str]] = None,
    ) -> dict[str, Any]:
        self.disconnect()
        preset_cfg = MODEM_PRESETS.get(preset, MODEM_PRESETS["v22_1200_raw"])
        effective_baud = int(baudrate or preset_cfg["baudrate"])
        framing_clean = framing.upper()
        bytesize = serial.SEVENBITS if framing_clean.startswith("7") else serial.EIGHTBITS
        parity_char = framing_clean[1] if len(framing_clean) >= 2 else "N"
        parity_map = {
            "N": serial.PARITY_NONE,
            "E": serial.PARITY_EVEN,
            "O": serial.PARITY_ODD,
        }
        stopbits = serial.STOPBITS_TWO if framing_clean.endswith("2") else serial.STOPBITS_ONE

        try:
            ser = serial.Serial(
                port=port,
                baudrate=effective_baud,
                bytesize=bytesize,
                parity=parity_map.get(parity_char, serial.PARITY_NONE),
                stopbits=stopbits,
                timeout=0.05,
                write_timeout=1.0,
                rtscts=False,
                dsrdtr=False,
            )
            ser.dtr = True
            ser.rts = True
        except Exception as exc:
            with self._lock:
                self.last_error = f"Falha ao abrir {port}: {exc}"
                self.state = "disconnected"
                self.mode = "disconnected"
            self._emit_status(self.last_error)
            raise

        with self._lock:
            self._ser = ser
            self.mode = "serial"
            self.state = "idle"
            self.port = port
            self.preset = preset
            self.baudrate = effective_baud
            self.framing = framing_clean
            self.auto_answer = auto_answer
            self.answer_after_rings = max(1, int(answer_after_rings))
            self.ring_count = 0
            self.last_error = ""
            self._cmd_buffer.clear()
            self._stop_event.clear()

        self._reader_thread = threading.Thread(target=self._serial_loop, name="SSR-Modem-Reader", daemon=True)
        self._reader_thread.start()

        cmds = custom_init_commands if custom_init_commands is not None else preset_cfg["init_commands"]
        for cmd in cmds:
            cmd = cmd.strip()
            if cmd:
                self.send_at_command(cmd)
                time.sleep(0.18)

        self._emit_status(f"Modem conectado em {port} ({effective_baud} {framing_clean})")
        return self.get_status()

    def disconnect(self) -> dict[str, Any]:
        self._stop_event.set()
        if self.current_session_id:
            self._close_online_session("Gateway desconectado")
        if self._reader_thread and self._reader_thread.is_alive():
            self._reader_thread.join(timeout=1.5)
        with self._lock:
            if self._ser and self._ser.is_open:
                try:
                    self._ser.dtr = False
                    self._ser.close()
                except Exception:
                    pass
            self._ser = None
            self.mode = "disconnected"
            self.state = "disconnected"
            self.ring_count = 0
            self.connect_banner = ""
            self.line_signals = {"cd": False, "ri": False, "dsr": False, "cts": False}
            self._virtual_tx_callback = None
            self._virtual_hangup_callback = None
        self._emit_status("Desconectado")
        return self.get_status()

    def send_at_command(self, cmd: str) -> None:
        cmd_clean = cmd.strip()
        if not cmd_clean:
            return
        with self._lock:
            if self.mode == "virtual":
                self._emit_at("AT_TX", cmd_clean)
                self._emit_at("AT_RX", "OK (virtual)")
                return
            if not self._ser or not self._ser.is_open:
                raise RuntimeError("Porta serial não está aberta.")
            self._emit_at("AT_TX", cmd_clean)
            self._ser.write((cmd_clean + "\r").encode("ascii", errors="ignore"))
            self._ser.flush()

    def answer_call(self) -> None:
        with self._lock:
            if self.mode == "virtual":
                self._open_online_session("CONNECT 1200 V.22 (VIRTUAL)")
                return
        self.send_at_command("ATA")

    def dial_tpci(self, number: str) -> None:
        """Dispara chamada ativa do SSR para o TPCI (Comunicação tipo 07)."""
        digits = "".join(ch for ch in number if ch in "0123456789*#,")
        if not digits:
            raise ValueError("Número inválido para discagem.")
        with self._lock:
            self.state = "dialing"
        self._emit_status(f"Discando para TPCI {digits} (Tipo 07)...")
        if self.mode == "virtual":
            self._emit_at("AT_TX", f"ATDT{digits}")
            self._open_online_session(f"CONNECT 1200 (SSR->TPCI {digits})")
            return
        self.send_at_command(f"ATDT{digits}")

    def hangup(self) -> None:
        with self._lock:
            mode = self.mode
            ser = self._ser
            virt_cb = self._virtual_hangup_callback
        if mode == "virtual":
            self._emit_at("AT_TX", "ATH (virtual)")
            self._close_online_session("Desligado manualmente (ATH)")
            if virt_cb:
                virt_cb()
            return
        if ser and ser.is_open:
            try:
                if self.state == "online":
                    # Tenta escape sequence +++ e queda de DTR
                    time.sleep(0.35)
                    ser.write(b"+++")
                    ser.flush()
                    self._emit_at("AT_TX", "+++")
                    time.sleep(0.55)
                ser.write(b"ATH0\r")
                ser.flush()
                self._emit_at("AT_TX", "ATH0")
                time.sleep(0.2)
                ser.dtr = False
                time.sleep(0.25)
                ser.dtr = True
            except Exception as exc:
                self._emit_at("EVENT", f"Erro ao desligar: {exc}")
        self._close_online_session("Desligado manualmente (ATH)")

    def send_raw_bytes(self, data: bytes, note: str = "") -> None:
        if not data:
            return
        with self._lock:
            mode = self.mode
            ser = self._ser
            virt_cb = self._virtual_tx_callback
        if mode == "virtual":
            if virt_cb:
                virt_cb(data)
            return
        if not ser or not ser.is_open:
            raise RuntimeError("Modem não conectado.")
        ser.write(data)
        ser.flush()

    # --- Virtual Hooks (chamados pelo simulador TIP-200) ---
    def virtual_incoming_ring(self, caller_desc: str = "TIP-200 Virtual") -> None:
        with self._lock:
            if self.mode != "virtual":
                return
            self.state = "ringing"
            self.ring_count += 1
        self._emit_at("AT_RX", f"RING ({caller_desc})")
        self._emit_status(f"RING recebido ({caller_desc})")
        if self.auto_answer and self.ring_count >= self.answer_after_rings:
            time.sleep(0.15)
            self._emit_at("AT_TX", "ATA")
            self._open_online_session("CONNECT 1200 V.22 (VIRTUAL)")

    def virtual_receive_from_tpci(self, data: bytes) -> None:
        if not data:
            return
        sid = self.current_session_id
        if not sid:
            return
        self._on_data_rx(sid, data)

    def virtual_tpci_hangup(self) -> None:
        self._emit_at("AT_RX", "NO CARRIER (TPCI desligou)")
        self._close_online_session("TPCI encerrou a chamada")

    # --- Gerenciamento de sessão online ---
    def _open_online_session(self, banner: str) -> None:
        with self._lock:
            if self.current_session_id:
                return
            sid = f"S-{time.strftime('%Y%m%d-%H%M%S')}-{uuid.uuid4().hex[:4].upper()}"
            self.current_session_id = sid
            self.state = "online"
            self.connect_banner = banner
            self.ring_count = 0
            self.line_signals["cd"] = True
            transport = self.mode
        self._emit_at("AT_RX", banner)
        self._emit_status(f"ONLINE: {banner}")
        self._on_session_open(sid, transport, banner)

    def _close_online_session(self, reason: str) -> None:
        with self._lock:
            sid = self.current_session_id
            self.current_session_id = None
            self.ring_count = 0
            self.connect_banner = ""
            self.line_signals["cd"] = False
        if sid:
            self._on_session_close(sid, reason)
        with self._lock:
            if self.mode != "disconnected":
                self.state = "idle"
        self._emit_status(f"Aguardando chamada ({reason})")

    # --- Loop da porta serial real ---
    def _serial_loop(self) -> None:
        last_signal_poll = 0.0
        cd_was_high = False
        while not self._stop_event.is_set():
            ser = self._ser
            if not ser or not ser.is_open:
                break
            try:
                now = time.monotonic()
                if now - last_signal_poll >= 0.25:
                    last_signal_poll = now
                    try:
                        cd = bool(ser.cd)
                        ri = bool(ser.ri)
                        dsr = bool(ser.dsr)
                        cts = bool(ser.cts)
                        changed = (
                            cd != self.line_signals["cd"]
                            or ri != self.line_signals["ri"]
                            or dsr != self.line_signals["dsr"]
                            or cts != self.line_signals["cts"]
                        )
                        if changed:
                            self.line_signals = {"cd": cd, "ri": ri, "dsr": dsr, "cts": cts}
                            self._emit_status()
                        if self.state == "online":
                            if cd:
                                cd_was_high = True
                            elif cd_was_high and not cd:
                                cd_was_high = False
                                self._emit_at("EVENT", "DCD caiu (perda de portadora)")
                                self._close_online_session("DCD perdido (NO CARRIER)")
                    except Exception:
                        pass

                waiting = ser.in_waiting
                chunk = ser.read(waiting if waiting > 0 else 1)
                if not chunk:
                    continue

                if self.state == "online":
                    # Verifica se o modem reportou NO CARRIER em texto no fluxo
                    if b"NO CARRIER" in chunk:
                        before, _, _ = chunk.partition(b"NO CARRIER")
                        before_clean = before.strip(b"\r\n")
                        if before_clean and self.current_session_id:
                            self._on_data_rx(self.current_session_id, before_clean)
                        self._emit_at("AT_RX", "NO CARRIER")
                        self._close_online_session("NO CARRIER recebido do modem")
                        cd_was_high = False
                        continue
                    if self.current_session_id:
                        self._on_data_rx(self.current_session_id, chunk)
                else:
                    self._process_command_bytes(chunk)
            except Exception as exc:
                if not self._stop_event.is_set():
                    with self._lock:
                        self.last_error = f"Erro serial: {exc}"
                    self._emit_at("EVENT", self.last_error)
                    self._emit_status(self.last_error)
                    break

    def _process_command_bytes(self, chunk: bytes) -> None:
        self._cmd_buffer.extend(chunk)
        while b"\n" in self._cmd_buffer or b"\r" in self._cmd_buffer:
            idx_n = self._cmd_buffer.find(b"\n")
            idx_r = self._cmd_buffer.find(b"\r")
            candidates = [i for i in (idx_n, idx_r) if i >= 0]
            pos = min(candidates)
            line_bytes = bytes(self._cmd_buffer[:pos])
            del self._cmd_buffer[: pos + 1]
            line = line_bytes.decode("ascii", errors="replace").strip()
            if not line:
                continue
            self._handle_at_line(line)

    def _handle_at_line(self, line: str) -> None:
        upper = line.upper()
        self._emit_at("AT_RX", line)

        if upper == "RING":
            with self._lock:
                self.state = "ringing"
                self.ring_count += 1
                should_answer = self.auto_answer and self.ring_count >= self.answer_after_rings
            self._emit_status(f"RING #{self.ring_count} detectado")
            if should_answer:
                self.send_at_command("ATA")
        elif upper.startswith("CONNECT"):
            self._open_online_session(line)
        elif upper in ("NO CARRIER", "BUSY", "NO DIALTONE", "NO ANSWER", "ERROR"):
            with self._lock:
                if self.state != "disconnected":
                    self.state = "idle"
                self.ring_count = 0
            self._emit_status(f"Modem: {line}")
