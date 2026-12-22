"""Servidor Web/API/WebSocket do Emulador de Sistema de Supervisão Remota (SSR / SSTP)."""

from __future__ import annotations

import asyncio
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any, Optional

from fastapi import FastAPI, HTTPException, WebSocket, WebSocketDisconnect
from fastapi.responses import FileResponse, JSONResponse
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel

from .database import COMM_TYPES, SSRDatabase
from .modem_gateway import MODEM_PRESETS, ModemGateway, list_serial_ports
from .protocol_analyzer import analyze_frame, parse_hex_string
from .protocol_engine import ProtocolEngine
from .tip200_simulator import TIP200Simulator

STATIC_DIR = Path(__file__).resolve().parent.parent / "static"


class WSManager:
    def __init__(self) -> None:
        self.clients: set[WebSocket] = set()
        self.loop: Optional[asyncio.AbstractEventLoop] = None

    def set_loop(self, loop: asyncio.AbstractEventLoop) -> None:
        self.loop = loop

    async def connect(self, ws: WebSocket) -> None:
        await ws.accept()
        self.clients.add(ws)

    def disconnect(self, ws: WebSocket) -> None:
        self.clients.discard(ws)

    def broadcast_threadsafe(self, event_type: str, data: dict[str, Any]) -> None:
        if not self.loop or not self.clients:
            return
        msg = {"type": event_type, "data": data}
        asyncio.run_coroutine_threadsafe(self._broadcast(msg), self.loop)

    async def _broadcast(self, payload: dict[str, Any]) -> None:
        dead: list[WebSocket] = []
        for ws in list(self.clients):
            try:
                await ws.send_json(payload)
            except Exception:
                dead.append(ws)
        for ws in dead:
            self.clients.discard(ws)


ws_manager = WSManager()
db = SSRDatabase()

# Instanciação cruzada: Gateway <-> ProtocolEngine <-> TIP200Simulator
engine_holder: dict[str, ProtocolEngine] = {}


def _on_gateway_event(evt_type: str, payload: dict[str, Any]) -> None:
    ws_manager.broadcast_threadsafe(evt_type, payload)


def _on_gateway_rx(session_id: str, chunk: bytes) -> None:
    eng = engine_holder.get("engine")
    if eng:
        eng.on_data_rx(session_id, chunk)


def _on_session_open(session_id: str, transport: str, banner: str) -> None:
    eng = engine_holder.get("engine")
    if eng:
        eng.on_session_open(session_id, transport, banner)


def _on_session_close(session_id: str, reason: str) -> None:
    eng = engine_holder.get("engine")
    if eng:
        eng.on_session_close(session_id, reason)


gateway = ModemGateway(
    on_event=_on_gateway_event,
    on_data_rx=_on_gateway_rx,
    on_session_open=_on_session_open,
    on_session_close=_on_session_close,
)

engine = ProtocolEngine(
    db=db,
    send_bytes=gateway.send_raw_bytes,
    emit_ws=ws_manager.broadcast_threadsafe,
)
engine_holder["engine"] = engine

simulator = TIP200Simulator(gateway=gateway, emit_ws=ws_manager.broadcast_threadsafe)


@asynccontextmanager
async def lifespan(_app: FastAPI):
    ws_manager.set_loop(asyncio.get_running_loop())
    yield
    gateway.disconnect()


app = FastAPI(title="Emulador SSR / SSTP — Daruma TIP-200", lifespan=lifespan)
app.mount("/static", StaticFiles(directory=str(STATIC_DIR)), name="static")


# --- Schemas ---
class ModemConnectReq(BaseModel):
    port: str
    preset: str = "v22_1200_raw"
    baudrate: Optional[int] = None
    framing: str = "8N1"
    auto_answer: bool = True
    answer_after_rings: int = 1
    custom_init_commands: Optional[list[str]] = None


class ATCommandReq(BaseModel):
    command: str


class DialReq(BaseModel):
    number: str


class ManualTxReq(BaseModel):
    payload: str
    format: str = "hex"  # "hex" | "ascii"
    append_crlf: bool = False
    note: str = "TX Manual"


class AnalyzeReq(BaseModel):
    hex_data: str


class TerminalReq(BaseModel):
    terminal_number: str
    serial_number: str = "TIP200-0001"
    cnl: str = "11000"
    status: str = "pendente"
    billing_mode: str = "autotarifado"
    tariff_table_id: int = 1
    eprom_version: str = "0100"
    seq_number: int = 0
    display_mode: str = "unidades"
    media_message: str = "TIP-200 TESTE"
    f1_number: str = "190"
    f2_number: str = "192"
    f3_number: str = "193"
    next_comm_hour: str = "03:00"
    notes: str = ""


class TechnicianReq(BaseModel):
    code: str
    password: str
    name: str


class RuleReq(BaseModel):
    name: str
    enabled: bool = True
    match_type: str = "contains_hex"
    match_value: str = ""
    reply_hex: str = ""
    delay_ms: int = 50
    priority: int = 10


class SimCommReq(BaseModel):
    comm_type: str = "00"


# --- Root & WebSocket ---
@app.get("/")
def index() -> FileResponse:
    return FileResponse(str(STATIC_DIR / "index.html"))


@app.websocket("/ws")
async def websocket_endpoint(ws: WebSocket) -> None:
    await ws_manager.connect(ws)
    try:
        await ws.send_json(
            {
                "type": "bootstrap",
                "data": {
                    "modem": gateway.get_status(),
                    "config": db.get_config(),
                    "simulator": simulator.get_state(),
                },
            }
        )
        while True:
            await ws.receive_text()
    except WebSocketDisconnect:
        ws_manager.disconnect(ws)
    except Exception:
        ws_manager.disconnect(ws)


# --- Modem ---
@app.get("/api/modem/ports")
def api_modem_ports() -> dict[str, Any]:
    return {"ports": list_serial_ports(), "status": gateway.get_status()}


@app.get("/api/modem/presets")
def api_modem_presets() -> dict[str, Any]:
    return {"presets": MODEM_PRESETS, "comm_types": COMM_TYPES}


@app.post("/api/modem/connect")
def api_modem_connect(req: ModemConnectReq) -> dict[str, Any]:
    try:
        status = gateway.connect_serial(
            port=req.port,
            preset=req.preset,
            baudrate=req.baudrate,
            framing=req.framing,
            auto_answer=req.auto_answer,
            answer_after_rings=req.answer_after_rings,
            custom_init_commands=req.custom_init_commands,
        )
        return {"ok": True, "status": status}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.post("/api/modem/connect-virtual")
def api_modem_connect_virtual() -> dict[str, Any]:
    status = gateway.connect_virtual(
        tx_callback=simulator.on_bytes_from_ssr,
        hangup_callback=simulator.on_ssr_hangup,
    )
    return {"ok": True, "status": status}


@app.post("/api/modem/disconnect")
def api_modem_disconnect() -> dict[str, Any]:
    return {"ok": True, "status": gateway.disconnect()}


@app.post("/api/modem/at")
def api_modem_at(req: ATCommandReq) -> dict[str, Any]:
    try:
        gateway.send_at_command(req.command)
        return {"ok": True}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.post("/api/modem/answer")
def api_modem_answer() -> dict[str, Any]:
    try:
        gateway.answer_call()
        return {"ok": True}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.post("/api/modem/dial")
def api_modem_dial(req: DialReq) -> dict[str, Any]:
    try:
        gateway.dial_tpci(req.number)
        return {"ok": True}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.post("/api/modem/hangup")
def api_modem_hangup() -> dict[str, Any]:
    gateway.hangup()
    return {"ok": True, "status": gateway.get_status()}


# --- Sniffer / Engenharia Reversa ---
@app.post("/api/sniffer/send")
def api_sniffer_send(req: ManualTxReq) -> dict[str, Any]:
    sid = gateway.current_session_id
    if not sid:
        raise HTTPException(status_code=400, detail="Nenhuma chamada online ativa (CONNECT) para transmitir bytes.")
    try:
        if req.format == "hex":
            raw = parse_hex_string(req.payload)
        else:
            text = req.payload + ("\r\n" if req.append_crlf else "")
            raw = text.encode("latin-1", errors="replace")
        ev = engine.send_manual(sid, raw, req.note)
        return {"ok": True, "event": ev}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.post("/api/analyze")
def api_analyze(req: AnalyzeReq) -> dict[str, Any]:
    try:
        raw = parse_hex_string(req.hex_data)
        return {"ok": True, "analysis": analyze_frame(raw)}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.get("/api/sessions")
def api_sessions() -> dict[str, Any]:
    return {"sessions": db.list_sessions(limit=50)}


@app.get("/api/sessions/{session_id}")
def api_session_detail(session_id: str) -> dict[str, Any]:
    events = db.get_session_events(session_id)
    rx_concat = bytearray()
    for ev in events:
        if ev["direction"] == "RX" and ev["hex_data"]:
            try:
                rx_concat.extend(parse_hex_string(ev["hex_data"]))
            except ValueError:
                pass
    analysis = analyze_frame(bytes(rx_concat)) if rx_concat else None
    return {"session_id": session_id, "events": events, "rx_analysis": analysis}


@app.get("/api/sessions/{session_id}/export")
def api_session_export(session_id: str) -> JSONResponse:
    detail = api_session_detail(session_id)
    return JSONResponse(
        content=detail,
        headers={"Content-Disposition": f'attachment; filename="captura_{session_id}.json"'},
    )


# --- Regras de Auto-Resposta ---
@app.get("/api/rules")
def api_list_rules() -> dict[str, Any]:
    return {"rules": db.list_rules()}


@app.post("/api/rules")
def api_create_rule(req: RuleReq) -> dict[str, Any]:
    return {"rule": db.create_rule(req.model_dump())}


@app.put("/api/rules/{rule_id}")
def api_update_rule(rule_id: int, updates: dict[str, Any]) -> dict[str, Any]:
    rule = db.update_rule(rule_id, updates)
    if not rule:
        raise HTTPException(status_code=404, detail="Regra não encontrada.")
    return {"rule": rule}


@app.delete("/api/rules/{rule_id}")
def api_delete_rule(rule_id: int) -> dict[str, Any]:
    if not db.delete_rule(rule_id):
        raise HTTPException(status_code=404, detail="Regra não encontrada.")
    return {"ok": True}


# --- Config SSR ---
@app.get("/api/config")
def api_get_config() -> dict[str, Any]:
    return {"config": db.get_config()}


@app.put("/api/config")
def api_update_config(updates: dict[str, Any]) -> dict[str, Any]:
    cfg = db.update_config(updates)
    ws_manager.broadcast_threadsafe("config_update", cfg)
    return {"config": cfg}


# --- Terminais TPCI ---
@app.get("/api/terminals")
def api_list_terminals() -> dict[str, Any]:
    return {"terminals": db.list_terminals()}


@app.post("/api/terminals")
def api_create_terminal(req: TerminalReq) -> dict[str, Any]:
    try:
        term = db.create_terminal(req.model_dump())
        return {"terminal": term}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.put("/api/terminals/{terminal_id}")
def api_update_terminal(terminal_id: int, updates: dict[str, Any]) -> dict[str, Any]:
    term = db.update_terminal(terminal_id, updates)
    if not term:
        raise HTTPException(status_code=404, detail="Terminal não encontrado.")
    return {"terminal": term}


@app.delete("/api/terminals/{terminal_id}")
def api_delete_terminal(terminal_id: int) -> dict[str, Any]:
    if not db.delete_terminal(terminal_id):
        raise HTTPException(status_code=404, detail="Terminal não encontrado.")
    return {"ok": True}


# --- Técnicos ---
@app.get("/api/technicians")
def api_list_technicians() -> dict[str, Any]:
    return {"technicians": db.list_technicians()}


@app.post("/api/technicians")
def api_create_technician(req: TechnicianReq) -> dict[str, Any]:
    if len(req.code.strip()) != 6 or not req.code.strip().isdigit():
        raise HTTPException(status_code=400, detail="Código do técnico deve ter exatamente 6 dígitos numéricos.")
    if len(req.password.strip()) != 4 or not req.password.strip().isdigit():
        raise HTTPException(status_code=400, detail="Senha do técnico deve ter exatamente 4 dígitos numéricos.")
    try:
        return {"technician": db.create_technician(req.code, req.password, req.name)}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))


@app.delete("/api/technicians/{tech_id}")
def api_delete_technician(tech_id: int) -> dict[str, Any]:
    if not db.delete_technician(tech_id):
        raise HTTPException(status_code=404, detail="Técnico não encontrado.")
    return {"ok": True}


# --- Tabelas de Tarifação ---
@app.get("/api/tariffs")
def api_list_tariffs() -> dict[str, Any]:
    return {"tariffs": db.list_tariff_tables()}


@app.put("/api/tariffs/{table_id}")
def api_update_tariff(table_id: int, updates: dict[str, Any]) -> dict[str, Any]:
    tbl = db.update_tariff_table(table_id, updates)
    if not tbl:
        raise HTTPException(status_code=404, detail="Tabela não encontrada.")
    return {"tariff": tbl}


# --- Bilhetes ---
@app.get("/api/records")
def api_list_records() -> dict[str, Any]:
    return {"records": db.list_call_records(limit=100)}


# --- Simulador TIP-200 Virtual ---
@app.get("/api/simulator")
def api_get_simulator() -> dict[str, Any]:
    return {"simulator": simulator.get_state()}


@app.post("/api/simulator/config")
def api_config_simulator(data: dict[str, Any]) -> dict[str, Any]:
    return {"simulator": simulator.configure(data)}


@app.post("/api/simulator/autotest")
def api_sim_autotest() -> dict[str, Any]:
    simulator.run_autotest()
    return {"ok": True}


@app.post("/api/simulator/comm")
def api_sim_comm(req: SimCommReq) -> dict[str, Any]:
    try:
        state = simulator.start_communication(req.comm_type)
        return {"ok": True, "simulator": state}
    except Exception as exc:
        raise HTTPException(status_code=400, detail=str(exc))
