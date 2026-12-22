from __future__ import annotations

from contextlib import contextmanager
import json
import sqlite3
import threading
import time
from datetime import datetime
from pathlib import Path
from typing import Any, Iterator, Optional

DB_PATH = Path(__file__).resolve().parent.parent / "data" / "ssr.db"

COMM_TYPES: dict[str, str] = {
    "00": "Instalação",
    "02": "Falha (Geral / Leitora)",
    "03": "Falha — Rompimento do Cordão do Monofone",
    "04": "Comunicação de Dados (Horário Programado)",
    "05": "Desativação",
    "06": "Comunicação Forçada (Teste Técnico)",
    "07": "Comunicação por Iniciativa do SSR",
    "08": "Falha na Tarifação",
    "09": "Descarga de Dados — Overflow de Memória (80%)",
    "11": "Falha — Perda de Relógio / Reiniciação",
}

DEFAULT_COUNTERS = {
    "reiniciacoes": 0,
    "falha_comunicacao": 0,
    "falha_protocolo": 0,
    "falha_cabecote": 0,
    "cartoes_recusados": 0,
    "registros_armazenados": 0,
    "registros_descartados": 0,
}


def now_iso() -> str:
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


class SSRDatabase:
    """Camada de persistência SQLite thread-safe para o Emulador SSR."""

    def __init__(self, db_path: Path = DB_PATH) -> None:
        self.db_path = Path(db_path)
        self.db_path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        self._init_schema()
        self._seed_defaults()

    @contextmanager
    def _connect(self) -> Iterator[sqlite3.Connection]:
        conn = sqlite3.connect(str(self.db_path), check_same_thread=False)
        conn.row_factory = sqlite3.Row
        try:
            yield conn
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def _init_schema(self) -> None:
        with self._lock, self._connect() as conn:
            conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS ssr_config (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS tariff_tables (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    version TEXT NOT NULL DEFAULT '001',
                    unit_value_brl REAL NOT NULL DEFAULT 0.15,
                    free_prefixes_json TEXT NOT NULL,
                    cadences_json TEXT NOT NULL,
                    blocked_cards_json TEXT NOT NULL DEFAULT '[]',
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS technicians (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    code TEXT NOT NULL UNIQUE,
                    password TEXT NOT NULL,
                    name TEXT NOT NULL,
                    active INTEGER NOT NULL DEFAULT 1,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS terminals (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    terminal_number TEXT NOT NULL UNIQUE,
                    serial_number TEXT NOT NULL DEFAULT 'TIP200-0001',
                    cnl TEXT NOT NULL DEFAULT '11000',
                    status TEXT NOT NULL DEFAULT 'pendente',
                    billing_mode TEXT NOT NULL DEFAULT 'autotarifado',
                    tariff_table_id INTEGER DEFAULT 1,
                    eprom_version TEXT NOT NULL DEFAULT '0100',
                    seq_number INTEGER NOT NULL DEFAULT 0,
                    display_mode TEXT NOT NULL DEFAULT 'unidades',
                    media_message TEXT NOT NULL DEFAULT 'TELEFONE TESTE',
                    f1_number TEXT NOT NULL DEFAULT '190',
                    f2_number TEXT NOT NULL DEFAULT '192',
                    f3_number TEXT NOT NULL DEFAULT '193',
                    next_comm_hour TEXT NOT NULL DEFAULT '03:00',
                    last_comm_at TEXT,
                    last_comm_type TEXT,
                    counters_json TEXT NOT NULL,
                    notes TEXT DEFAULT '',
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS call_records (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    terminal_number TEXT NOT NULL,
                    call_type TEXT NOT NULL,
                    dialed_number TEXT NOT NULL,
                    credits_used INTEGER NOT NULL DEFAULT 0,
                    card_serial TEXT DEFAULT '',
                    duration_sec INTEGER NOT NULL DEFAULT 0,
                    recorded_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS comm_sessions (
                    session_id TEXT PRIMARY KEY,
                    terminal_number TEXT DEFAULT '',
                    comm_type TEXT DEFAULT 'RAW',
                    transport TEXT NOT NULL DEFAULT 'serial',
                    protocol_mode TEXT NOT NULL DEFAULT 'sniffer',
                    status TEXT NOT NULL DEFAULT 'em_andamento',
                    reject_reason TEXT DEFAULT '',
                    bytes_rx INTEGER NOT NULL DEFAULT 0,
                    bytes_tx INTEGER NOT NULL DEFAULT 0,
                    started_at TEXT NOT NULL,
                    ended_at TEXT,
                    summary TEXT DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS capture_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    session_id TEXT NOT NULL,
                    ts_ms INTEGER NOT NULL,
                    direction TEXT NOT NULL,
                    hex_data TEXT NOT NULL DEFAULT '',
                    ascii_preview TEXT NOT NULL DEFAULT '',
                    note TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS auto_reply_rules (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    match_type TEXT NOT NULL DEFAULT 'contains_hex',
                    match_value TEXT NOT NULL DEFAULT '',
                    reply_hex TEXT NOT NULL DEFAULT '',
                    delay_ms INTEGER NOT NULL DEFAULT 50,
                    priority INTEGER NOT NULL DEFAULT 10
                );
                """
            )

    def _seed_defaults(self) -> None:
        with self._lock, self._connect() as conn:
            defaults = {
                "sstp_number": "200",
                "protocol_mode": "sniffer",
                "validate_technician": "true",
                "validate_terminal": "true",
                "validate_eprom": "false",
                "validate_seq": "false",
                "allow_reinstall_installed": "true",
                "default_media_message": "BANCO TESTE SSR",
                "enabled_eproms": json.dumps(["0100", "0101", "0200", "0900"]),
            }
            for k, v in defaults.items():
                conn.execute(
                    "INSERT OR IGNORE INTO ssr_config (key, value) VALUES (?, ?)",
                    (k, v),
                )

            # Tabela de tarifação padrão (conforme Manual TIP-200)
            row = conn.execute("SELECT COUNT(*) AS c FROM tariff_tables").fetchone()
            if row["c"] == 0:
                conn.execute(
                    """
                    INSERT INTO tariff_tables
                    (name, version, unit_value_brl, free_prefixes_json, cadences_json, blocked_cards_json, updated_at)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    """,
                    (
                        "Tabela Bancada Padrão (Autotarifado)",
                        "001",
                        0.15,
                        json.dumps(
                            ["0800", "190", "192", "193", "100", "102", "103", "180", "197", "199", "9090"]
                        ),
                        json.dumps(
                            [
                                {"prefix": "LOCAL", "initial_units": 1, "cadence_sec": 120, "desc": "Chamada Local"},
                                {"prefix": "0", "initial_units": 2, "cadence_sec": 30, "desc": "DDD / Longa Distância"},
                                {"prefix": "9", "initial_units": 2, "cadence_sec": 45, "desc": "Celular Local"},
                            ]
                        ),
                        json.dumps([]),
                        now_iso(),
                    ),
                )

            # Técnicos de teste (6 dígitos código + 4 dígitos senha)
            row = conn.execute("SELECT COUNT(*) AS c FROM technicians").fetchone()
            if row["c"] == 0:
                conn.execute(
                    "INSERT INTO technicians (code, password, name, active, created_at) VALUES (?, ?, ?, 1, ?)",
                    ("000001", "1234", "Técnico Bancada 01", now_iso()),
                )
                conn.execute(
                    "INSERT INTO technicians (code, password, name, active, created_at) VALUES (?, ?, ?, 1, ?)",
                    ("123456", "0000", "Técnico Padrão Teste", now_iso()),
                )

            # Terminal TPCI de bancada pronto para instalação (status pendente)
            row = conn.execute("SELECT COUNT(*) AS c FROM terminals").fetchone()
            if row["c"] == 0:
                conn.execute(
                    """
                    INSERT INTO terminals
                    (terminal_number, serial_number, cnl, status, billing_mode, tariff_table_id,
                     eprom_version, seq_number, display_mode, media_message, f1_number, f2_number, f3_number,
                     next_comm_hour, counters_json, notes, created_at)
                    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    (
                        "101",
                        "TIP200-TESTE-01",
                        "11000",
                        "pendente",
                        "autotarifado",
                        1,
                        "0100",
                        0,
                        "unidades",
                        "TIP-200 BANCADA",
                        "190",
                        "192",
                        "193",
                        "03:00",
                        json.dumps(DEFAULT_COUNTERS),
                        "Ramal 101 — pronto para teste de instalação física ou virtual",
                        now_iso(),
                    ),
                )

            # Regras iniciais de exemplo (desativadas por padrão para não interferir no sniffer passivo)
            row = conn.execute("SELECT COUNT(*) AS c FROM auto_reply_rules").fetchone()
            if row["c"] == 0:
                conn.execute(
                    """
                    INSERT INTO auto_reply_rules (name, enabled, match_type, match_value, reply_hex, delay_ms, priority)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    """,
                    ("Responder ENQ (05) com ACK (06)", 0, "contains_hex", "05", "06", 80, 10),
                )
                conn.execute(
                    """
                    INSERT INTO auto_reply_rules (name, enabled, match_type, match_value, reply_hex, delay_ms, priority)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    """,
                    ("Enviar ENQ (05) ao conectar (CONNECT)", 0, "on_connect", "", "05", 300, 20),
                )

    # --- Config ---
    def get_config(self) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            rows = conn.execute("SELECT key, value FROM ssr_config").fetchall()
            cfg = {r["key"]: r["value"] for r in rows}
            return {
                "sstp_number": cfg.get("sstp_number", "200"),
                "protocol_mode": cfg.get("protocol_mode", "sniffer"),
                "validate_technician": cfg.get("validate_technician", "true") == "true",
                "validate_terminal": cfg.get("validate_terminal", "true") == "true",
                "validate_eprom": cfg.get("validate_eprom", "false") == "true",
                "validate_seq": cfg.get("validate_seq", "false") == "true",
                "allow_reinstall_installed": cfg.get("allow_reinstall_installed", "true") == "true",
                "default_media_message": cfg.get("default_media_message", "BANCO TESTE SSR"),
                "enabled_eproms": json.loads(cfg.get("enabled_eproms", '["0100"]')),
            }

    def update_config(self, updates: dict[str, Any]) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            for k, v in updates.items():
                if isinstance(v, bool):
                    val = "true" if v else "false"
                elif isinstance(v, (list, dict)):
                    val = json.dumps(v)
                else:
                    val = str(v)
                conn.execute(
                    "INSERT OR REPLACE INTO ssr_config (key, value) VALUES (?, ?)",
                    (k, val),
                )
        return self.get_config()

    # --- Terminals ---
    def _row_to_terminal(self, r: sqlite3.Row) -> dict[str, Any]:
        d = dict(r)
        try:
            d["counters"] = json.loads(d.pop("counters_json", "{}"))
        except json.JSONDecodeError:
            d["counters"] = dict(DEFAULT_COUNTERS)
        return d

    def list_terminals(self) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute("SELECT * FROM terminals ORDER BY id DESC").fetchall()
            return [self._row_to_terminal(r) for r in rows]

    def get_terminal_by_number(self, terminal_number: str) -> Optional[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            row = conn.execute(
                "SELECT * FROM terminals WHERE terminal_number = ?", (terminal_number,)
            ).fetchone()
            return self._row_to_terminal(row) if row else None

    def create_terminal(self, data: dict[str, Any]) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            cur = conn.execute(
                """
                INSERT INTO terminals
                (terminal_number, serial_number, cnl, status, billing_mode, tariff_table_id,
                 eprom_version, seq_number, display_mode, media_message, f1_number, f2_number,
                 f3_number, next_comm_hour, counters_json, notes, created_at)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    str(data["terminal_number"]).strip(),
                    str(data.get("serial_number", "TIP200-0001")).strip(),
                    str(data.get("cnl", "11000")).strip(),
                    data.get("status", "pendente"),
                    data.get("billing_mode", "autotarifado"),
                    int(data.get("tariff_table_id", 1)),
                    str(data.get("eprom_version", "0100")).strip(),
                    int(data.get("seq_number", 0)),
                    data.get("display_mode", "unidades"),
                    str(data.get("media_message", "TELEFONE PUBLICO"))[:16],
                    str(data.get("f1_number", "190")).strip(),
                    str(data.get("f2_number", "192")).strip(),
                    str(data.get("f3_number", "193")).strip(),
                    str(data.get("next_comm_hour", "03:00")).strip(),
                    json.dumps(data.get("counters", DEFAULT_COUNTERS)),
                    str(data.get("notes", "")),
                    now_iso(),
                ),
            )
            row = conn.execute("SELECT * FROM terminals WHERE id = ?", (cur.lastrowid,)).fetchone()
            return self._row_to_terminal(row)

    def update_terminal(self, terminal_id: int, data: dict[str, Any]) -> Optional[dict[str, Any]]:
        allowed = {
            "terminal_number",
            "serial_number",
            "cnl",
            "status",
            "billing_mode",
            "tariff_table_id",
            "eprom_version",
            "seq_number",
            "display_mode",
            "media_message",
            "f1_number",
            "f2_number",
            "f3_number",
            "next_comm_hour",
            "last_comm_at",
            "last_comm_type",
            "notes",
        }
        fields: list[str] = []
        values: list[Any] = []
        for k, v in data.items():
            if k == "counters":
                fields.append("counters_json = ?")
                values.append(json.dumps(v))
            elif k in allowed:
                fields.append(f"{k} = ?")
                values.append(str(v)[:16] if k == "media_message" else v)
        if not fields:
            return None
        values.append(terminal_id)
        with self._lock, self._connect() as conn:
            conn.execute(f"UPDATE terminals SET {', '.join(fields)} WHERE id = ?", values)
            row = conn.execute("SELECT * FROM terminals WHERE id = ?", (terminal_id,)).fetchone()
            return self._row_to_terminal(row) if row else None

    def delete_terminal(self, terminal_id: int) -> bool:
        with self._lock, self._connect() as conn:
            cur = conn.execute("DELETE FROM terminals WHERE id = ?", (terminal_id,))
            return cur.rowcount > 0

    # --- Technicians ---
    def list_technicians(self) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute("SELECT * FROM technicians ORDER BY id ASC").fetchall()
            return [dict(r) for r in rows]

    def validate_technician(self, reg10: str) -> Optional[dict[str, Any]]:
        reg10 = reg10.strip()
        if len(reg10) != 10 or not reg10.isdigit():
            return None
        code, pwd = reg10[:6], reg10[6:]
        with self._lock, self._connect() as conn:
            row = conn.execute(
                "SELECT * FROM technicians WHERE code = ? AND password = ? AND active = 1",
                (code, pwd),
            ).fetchone()
            return dict(row) if row else None

    def create_technician(self, code: str, password: str, name: str) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            cur = conn.execute(
                "INSERT INTO technicians (code, password, name, active, created_at) VALUES (?, ?, ?, 1, ?)",
                (code.strip(), password.strip(), name.strip(), now_iso()),
            )
            row = conn.execute("SELECT * FROM technicians WHERE id = ?", (cur.lastrowid,)).fetchone()
            return dict(row)

    def delete_technician(self, tech_id: int) -> bool:
        with self._lock, self._connect() as conn:
            cur = conn.execute("DELETE FROM technicians WHERE id = ?", (tech_id,))
            return cur.rowcount > 0

    # --- Tariff Tables ---
    def _row_to_tariff(self, r: sqlite3.Row) -> dict[str, Any]:
        d = dict(r)
        d["free_prefixes"] = json.loads(d.pop("free_prefixes_json", "[]"))
        d["cadences"] = json.loads(d.pop("cadences_json", "[]"))
        d["blocked_cards"] = json.loads(d.pop("blocked_cards_json", "[]"))
        return d

    def list_tariff_tables(self) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute("SELECT * FROM tariff_tables ORDER BY id ASC").fetchall()
            return [self._row_to_tariff(r) for r in rows]

    def get_tariff_table(self, table_id: int) -> Optional[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            row = conn.execute("SELECT * FROM tariff_tables WHERE id = ?", (table_id,)).fetchone()
            return self._row_to_tariff(row) if row else None

    def update_tariff_table(self, table_id: int, data: dict[str, Any]) -> Optional[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            existing = self.get_tariff_table(table_id)
            if not existing:
                return None
            conn.execute(
                """
                UPDATE tariff_tables
                SET name = ?, version = ?, unit_value_brl = ?,
                    free_prefixes_json = ?, cadences_json = ?, blocked_cards_json = ?, updated_at = ?
                WHERE id = ?
                """,
                (
                    data.get("name", existing["name"]),
                    data.get("version", existing["version"]),
                    float(data.get("unit_value_brl", existing["unit_value_brl"])),
                    json.dumps(data.get("free_prefixes", existing["free_prefixes"])),
                    json.dumps(data.get("cadences", existing["cadences"])),
                    json.dumps(data.get("blocked_cards", existing["blocked_cards"])),
                    now_iso(),
                    table_id,
                ),
            )
            return self.get_tariff_table(table_id)

    # --- Call Records ---
    def add_call_record(self, data: dict[str, Any]) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            cur = conn.execute(
                """
                INSERT INTO call_records
                (terminal_number, call_type, dialed_number, credits_used, card_serial, duration_sec, recorded_at)
                VALUES (?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    data["terminal_number"],
                    data.get("call_type", "tarifada"),
                    data.get("dialed_number", ""),
                    int(data.get("credits_used", 0)),
                    data.get("card_serial", ""),
                    int(data.get("duration_sec", 0)),
                    data.get("recorded_at", now_iso()),
                ),
            )
            row = conn.execute("SELECT * FROM call_records WHERE id = ?", (cur.lastrowid,)).fetchone()
            return dict(row)

    def list_call_records(self, limit: int = 100) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM call_records ORDER BY id DESC LIMIT ?", (limit,)
            ).fetchall()
            return [dict(r) for r in rows]

    # --- Sessions & Captures ---
    def create_session(
        self,
        session_id: str,
        transport: str = "serial",
        protocol_mode: str = "sniffer",
        terminal_number: str = "",
        comm_type: str = "RAW",
    ) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            conn.execute(
                """
                INSERT INTO comm_sessions
                (session_id, terminal_number, comm_type, transport, protocol_mode, status, started_at)
                VALUES (?, ?, ?, ?, ?, 'em_andamento', ?)
                """,
                (session_id, terminal_number, comm_type, transport, protocol_mode, now_iso()),
            )
            row = conn.execute(
                "SELECT * FROM comm_sessions WHERE session_id = ?", (session_id,)
            ).fetchone()
            return dict(row)

    def update_session(self, session_id: str, **kwargs: Any) -> None:
        if not kwargs:
            return
        fields = [f"{k} = ?" for k in kwargs]
        values = list(kwargs.values()) + [session_id]
        with self._lock, self._connect() as conn:
            conn.execute(f"UPDATE comm_sessions SET {', '.join(fields)} WHERE session_id = ?", values)

    def append_capture_event(
        self,
        session_id: str,
        direction: str,
        raw_bytes: bytes = b"",
        note: str = "",
    ) -> dict[str, Any]:
        ts_ms = int(time.time() * 1000)
        hex_data = raw_bytes.hex(" ").upper() if raw_bytes else ""
        ascii_preview = "".join(chr(b) if 32 <= b < 127 else "." for b in raw_bytes)
        with self._lock, self._connect() as conn:
            cur = conn.execute(
                """
                INSERT INTO capture_events (session_id, ts_ms, direction, hex_data, ascii_preview, note)
                VALUES (?, ?, ?, ?, ?, ?)
                """,
                (session_id, ts_ms, direction, hex_data, ascii_preview, note),
            )
            if direction == "RX" and raw_bytes:
                conn.execute(
                    "UPDATE comm_sessions SET bytes_rx = bytes_rx + ? WHERE session_id = ?",
                    (len(raw_bytes), session_id),
                )
            elif direction == "TX" and raw_bytes:
                conn.execute(
                    "UPDATE comm_sessions SET bytes_tx = bytes_tx + ? WHERE session_id = ?",
                    (len(raw_bytes), session_id),
                )
            return {
                "id": cur.lastrowid,
                "session_id": session_id,
                "ts_ms": ts_ms,
                "direction": direction,
                "hex_data": hex_data,
                "ascii_preview": ascii_preview,
                "length": len(raw_bytes),
                "note": note,
            }

    def list_sessions(self, limit: int = 50) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM comm_sessions ORDER BY started_at DESC LIMIT ?", (limit,)
            ).fetchall()
            return [dict(r) for r in rows]

    def get_session_events(self, session_id: str) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM capture_events WHERE session_id = ? ORDER BY id ASC",
                (session_id,),
            ).fetchall()
            return [dict(r) for r in rows]

    # --- Auto-Reply Rules ---
    def list_rules(self) -> list[dict[str, Any]]:
        with self._lock, self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM auto_reply_rules ORDER BY priority ASC, id ASC"
            ).fetchall()
            return [dict(r) for r in rows]

    def create_rule(self, data: dict[str, Any]) -> dict[str, Any]:
        with self._lock, self._connect() as conn:
            cur = conn.execute(
                """
                INSERT INTO auto_reply_rules
                (name, enabled, match_type, match_value, reply_hex, delay_ms, priority)
                VALUES (?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    data["name"].strip(),
                    1 if data.get("enabled", True) else 0,
                    data.get("match_type", "contains_hex"),
                    data.get("match_value", "").strip(),
                    data.get("reply_hex", "").strip(),
                    int(data.get("delay_ms", 50)),
                    int(data.get("priority", 10)),
                ),
            )
            row = conn.execute("SELECT * FROM auto_reply_rules WHERE id = ?", (cur.lastrowid,)).fetchone()
            return dict(row)

    def update_rule(self, rule_id: int, data: dict[str, Any]) -> Optional[dict[str, Any]]:
        allowed = {"name", "enabled", "match_type", "match_value", "reply_hex", "delay_ms", "priority"}
        fields = []
        values = []
        for k, v in data.items():
            if k in allowed:
                fields.append(f"{k} = ?")
                values.append(1 if (k == "enabled" and v) else (0 if k == "enabled" else v))
        if not fields:
            return None
        values.append(rule_id)
        with self._lock, self._connect() as conn:
            conn.execute(f"UPDATE auto_reply_rules SET {', '.join(fields)} WHERE id = ?", values)
            row = conn.execute("SELECT * FROM auto_reply_rules WHERE id = ?", (rule_id,)).fetchone()
            return dict(row) if row else None

    def delete_rule(self, rule_id: int) -> bool:
        with self._lock, self._connect() as conn:
            cur = conn.execute("DELETE FROM auto_reply_rules WHERE id = ?", (rule_id,))
            return cur.rowcount > 0
