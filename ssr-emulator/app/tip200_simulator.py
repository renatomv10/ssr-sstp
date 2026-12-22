"""
Simulador Virtual do Telefone Público Daruma TIP-200 (para testes de bancada sem hardware).
Reproduz o display LCD 2x16, modos de operação, instalação (00), comunicação (04/06), desativação (05) e falhas.
"""

from __future__ import annotations

import threading
import time
from typing import Any, Callable, Optional

from .modem_gateway import ModemGateway
from .protocol_engine import ACK, ENQ, EOT, build_ref_frame, parse_ref_frames


class TIP200Simulator:
    def __init__(
        self,
        gateway: ModemGateway,
        emit_ws: Callable[[str, dict[str, Any]], None],
    ) -> None:
        self.gateway = gateway
        self._emit_ws = emit_ws
        self._lock = threading.RLock()
        self._rx_buf = bytearray()

        # Estado interno do TIP-200 simulado
        self.terminal_number: str = "101"
        self.sstp_number: str = "200"
        self.serial_number: str = "TIP200-TESTE-01"
        self.eprom_version: str = "0100"
        self.technician_reg: str = "0000011234"
        self.seq_number: int = 0
        self.installed: bool = False
        self.off_hook: bool = False
        self.card_credits: int = 0
        self.billing_mode: str = "autotarifado"
        self.display_mode: str = "unidades"
        self.media_message: str = "TIP-200 VIRTUAL"
        self.clock_str: str = time.strftime("%d/%m/%Y %H:%M:%S")
        self.line1: str = "FORA DE OPERACAO"
        self.line2: str = "                "
        self.active_comm_type: Optional[str] = None
        self.counters = {
            "reiniciacoes": 1,
            "falha_comunicacao": 0,
            "falha_protocolo": 0,
            "falha_cabecote": 0,
            "cartoes_recusados": 0,
            "registros_armazenados": 2,
            "registros_descartados": 0,
        }

    def get_state(self) -> dict[str, Any]:
        with self._lock:
            return {
                "terminal_number": self.terminal_number,
                "sstp_number": self.sstp_number,
                "serial_number": self.serial_number,
                "eprom_version": self.eprom_version,
                "technician_reg": self.technician_reg,
                "seq_number": self.seq_number,
                "installed": self.installed,
                "off_hook": self.off_hook,
                "card_credits": self.card_credits,
                "billing_mode": self.billing_mode,
                "display_mode": self.display_mode,
                "media_message": self.media_message,
                "clock_str": self.clock_str,
                "line1": self.line1,
                "line2": self.line2,
                "active_comm_type": self.active_comm_type,
                "counters": dict(self.counters),
            }

    def _set_display(self, l1: str, l2: str = "") -> None:
        with self._lock:
            self.line1 = l1[:16].ljust(16)
            self.line2 = l2[:16].ljust(16)
        self._emit_ws("tip200_state", self.get_state())

    def configure(self, data: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            for k in ("terminal_number", "sstp_number", "serial_number", "eprom_version", "technician_reg"):
                if k in data and data[k] is not None:
                    setattr(self, k, str(data[k]).strip())
        self._emit_ws("tip200_state", self.get_state())
        return self.get_state()

    def run_autotest(self) -> None:
        def _seq() -> None:
            steps = [
                ("Testando MODEM", ""),
                ("MODEM OK", ""),
                ("Testando EEPROM", ""),
                ("EEPROM OK", ""),
                ("Testando RAM", ""),
                ("RAM OK", ""),
                ("TECLADO OK", ""),
                ("Testando VISOR", "MEMORIA VISOR OK"),
                ("Testando LEITORA", "LEITORA OK"),
                ("Testando RELOGIO", time.strftime("%H:%M:%S")),
            ]
            for l1, l2 in steps:
                self._set_display(l1, l2)
                time.sleep(0.35)
            self._set_display(self.media_message if self.installed else "FORA DE OPERACAO", "AUTOTESTE OK")

        threading.Thread(target=_seq, daemon=True).start()

    def start_communication(self, comm_type: str = "00") -> dict[str, Any]:
        """Inicia uma chamada virtual do TIP-200 para o SSR (ex: 00=Instalação, 04=Dados, 05=Desativação, 06=Teste)."""
        if self.gateway.mode != "virtual":
            raise RuntimeError("Ative o Gateway em modo VIRTUAL antes de disparar o simulador TIP-200.")

        comm_type = str(comm_type).zfill(2)
        with self._lock:
            self.active_comm_type = comm_type
            self._rx_buf.clear()

        self._set_display("AGUARDE ...", f"{comm_type} DISCANDO {self.sstp_number}")

        def _flow() -> None:
            time.sleep(0.25)
            self.gateway.virtual_incoming_ring(f"TIP-200 {self.terminal_number} (Tipo {comm_type})")
            time.sleep(0.35)
            if self.gateway.state != "online":
                self._set_display("SSTP NAO", "RESPONDE")
                return

            # Se for comunicação de dados (04) ou overflow (09), envia bilhetes acumulados antes da consolidação
            if comm_type in ("04", "09"):
                recs = {
                    "terminal_number": self.terminal_number,
                    "records": [
                        {
                            "call_type": "tarifada",
                            "dialed_number": "32224455",
                            "credits_used": 3,
                            "card_serial": "IND-998122",
                            "duration_sec": 185,
                        },
                        {
                            "call_type": "nao_tarifada",
                            "dialed_number": "0800707000",
                            "credits_used": 0,
                            "card_serial": "",
                            "duration_sec": 62,
                        },
                    ],
                }
                self.gateway.virtual_receive_from_tpci(build_ref_frame(0x20, recs))
                time.sleep(0.15)

            # Envia pacote HELLO do TIP-200
            hello = {
                "comm_type": comm_type,
                "terminal_number": self.terminal_number,
                "serial_number": self.serial_number,
                "technician_reg": self.technician_reg,
                "eprom_version": self.eprom_version,
                "seq_number": self.seq_number,
                "counters": self.counters,
            }
            self.gateway.virtual_receive_from_tpci(build_ref_frame(0x10, hello))

        threading.Thread(target=_flow, daemon=True).start()
        return self.get_state()

    def on_bytes_from_ssr(self, data: bytes) -> None:
        """Recebe bytes vindos do Gateway (SSR -> TIP-200 Virtual)."""
        with self._lock:
            self._rx_buf.extend(data)
            frames = parse_ref_frames(self._rx_buf)

        if bytes([ENQ]) in data and not frames:
            return

        for cmd, payload, _raw in frames:
            if cmd == 0x11:
                # Autorização recebida
                with self._lock:
                    self.seq_number = int(payload.get("seq_number", self.seq_number + 1))
                    self.billing_mode = payload.get("billing_mode", self.billing_mode)
                    self.display_mode = payload.get("display_mode", self.display_mode)
                    self.media_message = payload.get("media_message", self.media_message)
                    self.clock_str = payload.get("datetime", self.clock_str)
                    comm_type = self.active_comm_type
                if payload.get("send_table"):
                    self._set_display("INICIANDO", "TABELA...")
                else:
                    self._finish_success(comm_type or "06")
            elif cmd == 0x31:
                pct = int(payload.get("pct", 0))
                self._set_display("RECEBENDO TABELA", f"     {pct:3d} %")
                if pct >= 100:
                    time.sleep(0.2)
                    self._set_display("RECEBIDO 100%", "")
                    self.gateway.virtual_receive_from_tpci(build_ref_frame(0x30, {"pct": 100}))
                    time.sleep(0.25)
                    self._finish_success(self.active_comm_type or "00")
            elif cmd == 0x12:
                # Rejeição do SSR
                msg = str(payload.get("display_message", "FALHA PROTOCOLO"))
                self._set_display(msg[:16], msg[16:32])
                time.sleep(0.3)
                self.gateway.virtual_tpci_hangup()

    def _finish_success(self, comm_type: str) -> None:
        with self._lock:
            if comm_type == "00":
                self.installed = True
                l1, l2 = "INSTALACAO OK", self.media_message
            elif comm_type == "05":
                self.installed = False
                l1, l2 = "DESATIVACAO OK", "FORA DE OPERACAO"
            elif comm_type == "06":
                l1, l2 = "COMUNICACAO OK", self.media_message if self.installed else "FORA DE OPERACAO"
            elif comm_type in ("03", "08", "11"):
                self.installed = False
                l1, l2 = "FALHA ENVIADA", "FORA DE OPERACAO"
            else:
                l1, l2 = "COMUNICACAO OK", self.media_message
            self.active_comm_type = None
        self._set_display(l1, l2)
        self.gateway.virtual_receive_from_tpci(build_ref_frame(0x40, {"bye": True}))
        time.sleep(0.25)
        self.gateway.virtual_tpci_hangup()

    def on_ssr_hangup(self) -> None:
        with self._lock:
            self.active_comm_type = None
        self._emit_ws("tip200_state", self.get_state())
