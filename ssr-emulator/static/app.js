const $ = (id) => document.getElementById(id);

let presetsCache = {};
let activeSessionId = null;
let ws = null;

function showToast(msg, isError = false) {
  const el = $("toast");
  el.textContent = msg;
  el.style.borderColor = isError ? "#ef4444" : "#3b82f6";
  el.classList.remove("hidden");
  clearTimeout(window.__toastTimer);
  window.__toastTimer = setTimeout(() => el.classList.add("hidden"), 3200);
}

async function api(url, opts = {}) {
  const res = await fetch(url, {
    headers: { "Content-Type": "application/json" },
    ...opts,
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    throw new Error(data.detail || `Erro HTTP ${res.status}`);
  }
  return data;
}

function fmtTime(tsMs) {
  const d = new Date(tsMs);
  return d.toLocaleTimeString("pt-BR", { hour12: false }) + "." + String(d.getMilliseconds()).padStart(3, "0");
}

function escapeHtml(s) {
  return String(s ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;");
}

// --- Tabs ---
document.querySelectorAll(".tab").forEach((btn) => {
  btn.addEventListener("click", () => {
    document.querySelectorAll(".tab").forEach((b) => b.classList.remove("active"));
    document.querySelectorAll(".tab-panel").forEach((p) => p.classList.remove("active"));
    btn.classList.add("active");
    $(btn.dataset.tab).classList.add("active");
  });
});

// --- WebSocket ---
function connectWS() {
  const proto = location.protocol === "https:" ? "wss:" : "ws:";
  ws = new WebSocket(`${proto}//${location.host}/ws`);
  ws.onopen = () => {
    $("wsStateBadge").textContent = "WS ONLINE";
    $("wsStateBadge").className = "pill pill-online";
  };
  ws.onclose = () => {
    $("wsStateBadge").textContent = "WS RECONECT...";
    $("wsStateBadge").className = "pill pill-warn";
    setTimeout(connectWS, 2000);
  };
  ws.onmessage = (e) => {
    const msg = JSON.parse(e.data);
    handleWsMessage(msg);
  };
}

function handleWsMessage(msg) {
  const { type, data } = msg;
  if (type === "bootstrap") {
    renderModemStatus(data.modem);
    renderConfig(data.config);
    renderSimulator(data.simulator);
  } else if (type === "modem_status") {
    renderModemStatus(data);
  } else if (type === "modem_at") {
    appendATLog(data);
  } else if (type === "capture_event") {
    appendSnifferEvent(data);
  } else if (type === "session_update") {
    loadSessions();
  } else if (type === "terminals_changed") {
    loadTerminals();
  } else if (type === "records_changed") {
    loadRecords();
  } else if (type === "config_update") {
    renderConfig(data);
  } else if (type === "tip200_state") {
    renderSimulator(data);
  }
}

// --- Modem Status & Logs ---
function renderModemStatus(st) {
  if (!st) return;
  activeSessionId = st.current_session_id || null;
  $("activeSessionLabel").textContent = activeSessionId
    ? `Sessão ativa: ${activeSessionId} (${st.connect_banner || st.port})`
    : "Nenhuma sessão online";

  const badge = $("modemStateBadge");
  const stateMap = {
    disconnected: ["DESCONECTADO", "pill-off"],
    idle: [`AGUARDANDO (${st.port})`, "pill-idle"],
    ringing: [`RING #${st.ring_count}!`, "pill-warn"],
    dialing: ["DISCANDO (07)...", "pill-warn"],
    online: [`ONLINE • ${st.connect_banner || "1200"}`, "pill-online"],
  };
  const [label, cls] = stateMap[st.state] || [st.state, "pill-off"];
  badge.textContent = label;
  badge.className = `pill ${cls}`;

  const sig = st.line_signals || {};
  ["cd", "ri", "dsr", "cts"].forEach((k) => {
    $(`led-${k}`).classList.toggle("on", !!sig[k]);
  });
}

function appendATLog(ev) {
  const box = $("atConsole");
  const div = document.createElement("div");
  div.className = `log-line log-${ev.direction}`;
  div.innerHTML = `<span class="log-meta">[${fmtTime(ev.ts_ms)}]</span><span class="log-dir">${escapeHtml(ev.direction)}</span>${escapeHtml(ev.text)}`;
  box.appendChild(div);
  box.scrollTop = box.scrollHeight;
}

function appendSnifferEvent(ev) {
  const box = $("snifferLog");
  const div = document.createElement("div");
  const hasHex = !!(ev.hex_data && ev.hex_data.trim());
  div.className = `log-line log-${ev.direction} ${hasHex ? "clickable" : ""}`;
  div.innerHTML = `
    <span class="log-meta">[${fmtTime(ev.ts_ms)}]</span>
    <span class="log-dir">${escapeHtml(ev.direction)}</span>
    ${hasHex ? `<span class="log-hex">${escapeHtml(ev.hex_data)}</span>` : ""}
    ${ev.ascii_preview ? `<span class="log-ascii">| ${escapeHtml(ev.ascii_preview)} |</span>` : ""}
    ${ev.note ? `<span class="log-note">${escapeHtml(ev.note)}</span>` : ""}
  `;
  if (hasHex) {
    div.title = "Clique para inspecionar estes bytes no Analisador de CRC/Framing";
    div.addEventListener("click", () => {
      $("analyzeInput").value = ev.hex_data;
      runAnalyze();
    });
  }
  box.appendChild(div);
  box.scrollTop = box.scrollHeight;
}

// --- Loaders ---
async function loadPortsAndPresets() {
  const [portsRes, presetsRes] = await Promise.all([
    api("/api/modem/ports"),
    api("/api/modem/presets"),
  ]);
  presetsCache = presetsRes.presets || {};

  const portSel = $("modemPort");
  portSel.innerHTML = "";
  if (!portsRes.ports.length) {
    portSel.innerHTML = `<option value="">Nenhuma porta COM detectada</option>`;
  } else {
    portsRes.ports.forEach((p) => {
      const opt = document.createElement("option");
      opt.value = p.device;
      opt.textContent = `${p.device} — ${p.description}`;
      portSel.appendChild(opt);
    });
  }

  const presetSel = $("modemPreset");
  presetSel.innerHTML = "";
  Object.entries(presetsCache).forEach(([k, v]) => {
    const opt = document.createElement("option");
    opt.value = k;
    opt.textContent = v.label;
    presetSel.appendChild(opt);
  });
  updatePresetDesc();
  renderModemStatus(portsRes.status);
}

function updatePresetDesc() {
  const p = presetsCache[$("modemPreset").value];
  if (!p) return;
  $("presetDesc").innerHTML = `<strong>${escapeHtml(p.description)}</strong><br><span class="muted">AT Init: <code>${escapeHtml(p.init_commands.join(" | "))}</code></span>`;
  $("modemBaud").value = String(p.baudrate || 9600);
}

async function loadConfig() {
  const res = await api("/api/config");
  renderConfig(res.config);
}

function renderConfig(cfg) {
  if (!cfg) return;
  $("globalProtocolMode").value = cfg.protocol_mode || "sniffer";
  $("cfgSstpNumber").value = cfg.sstp_number || "200";
  $("cfgValTech").checked = !!cfg.validate_technician;
  $("cfgValTerm").checked = !!cfg.validate_terminal;
  $("cfgValEprom").checked = !!cfg.validate_eprom;
  $("cfgValSeq").checked = !!cfg.validate_seq;
  $("cfgAllowReinstall").checked = !!cfg.allow_reinstall_installed;
}

async function loadTerminals() {
  const res = await api("/api/terminals");
  const tbody = $("terminalsTableBody");
  tbody.innerHTML = "";
  res.terminals.forEach((t) => {
    const statusCls =
      t.status === "instalado" ? "pill-online" :
      t.status === "pendente" ? "pill-idle" :
      t.status === "fora_de_operacao" ? "pill-danger" : "pill-warn";
    const tr = document.createElement("tr");
    tr.innerHTML = `
      <td><strong>${escapeHtml(t.terminal_number)}</strong><br><span class="muted small">CNL ${escapeHtml(t.cnl)} • Seq ${t.seq_number}</span></td>
      <td><code>${escapeHtml(t.serial_number)}</code><br><span class="muted small">EPROM ${escapeHtml(t.eprom_version)}</span></td>
      <td><span class="pill ${statusCls}">${escapeHtml(t.status)}</span></td>
      <td>${escapeHtml(t.billing_mode)}<br><span class="muted small">${escapeHtml(t.display_mode)}</span></td>
      <td><code>${escapeHtml(t.media_message)}</code></td>
      <td class="small">${escapeHtml(t.last_comm_at || "Nunca")}<br><span class="muted">${escapeHtml(t.last_comm_type || "")}</span></td>
      <td>
        <div class="btn-row-tight">
          <button class="btn btn-xs" onclick="setTerminalStatus(${t.id}, 'pendente')">Pendente</button>
          <button class="btn btn-xs" onclick="dialFromTable('${escapeHtml(t.terminal_number)}')">Chamar 07</button>
          <button class="btn btn-xs btn-danger" onclick="deleteTerminal(${t.id})">X</button>
        </div>
      </td>
    `;
    tbody.appendChild(tr);
  });
}

window.setTerminalStatus = async (id, status) => {
  await api(`/api/terminals/${id}`, { method: "PUT", body: JSON.stringify({ status }) });
  showToast(`Terminal alterado para ${status}`);
  loadTerminals();
};

window.dialFromTable = async (num) => {
  try {
    await api("/api/modem/dial", { method: "POST", body: JSON.stringify({ number: num }) });
    showToast(`Discando para TPCI ${num} (Tipo 07)...`);
  } catch (e) {
    showToast(e.message, true);
  }
};

window.deleteTerminal = async (id) => {
  await api(`/api/terminals/${id}`, { method: "DELETE" });
  loadTerminals();
};

async function loadTechnicians() {
  const res = await api("/api/technicians");
  const list = $("techList");
  list.innerHTML = "";
  res.technicians.forEach((t) => {
    const div = document.createElement("div");
    div.className = "list-item";
    div.innerHTML = `
      <div>
        <strong>${escapeHtml(t.name)}</strong>
        <div class="small muted">Registro 10 dig: <code>${escapeHtml(t.code + t.password)}</code> (Cód ${escapeHtml(t.code)} / Senha ${escapeHtml(t.password)})</div>
      </div>
      <button class="btn btn-xs btn-danger" onclick="deleteTech(${t.id})">Remover</button>
    `;
    list.appendChild(div);
  });
}

window.deleteTech = async (id) => {
  await api(`/api/technicians/${id}`, { method: "DELETE" });
  loadTechnicians();
};

async function loadRules() {
  const res = await api("/api/rules");
  const list = $("rulesList");
  list.innerHTML = "";
  res.rules.forEach((r) => {
    const div = document.createElement("div");
    div.className = "list-item";
    div.innerHTML = `
      <div>
        <label class="checkbox-label">
          <input type="checkbox" ${r.enabled ? "checked" : ""} onchange="toggleRule(${r.id}, this.checked)" />
          <strong>${escapeHtml(r.name)}</strong>
        </label>
        <div class="small muted">Se <code>${escapeHtml(r.match_type)}</code> = <code>${escapeHtml(r.match_value || "-")}</code> → TX <code>${escapeHtml(r.reply_hex)}</code> (${r.delay_ms}ms)</div>
      </div>
      <button class="btn btn-xs btn-danger" onclick="deleteRule(${r.id})">X</button>
    `;
    list.appendChild(div);
  });
}

window.toggleRule = async (id, enabled) => {
  await api(`/api/rules/${id}`, { method: "PUT", body: JSON.stringify({ enabled }) });
  showToast(enabled ? "Regra ativada" : "Regra desativada");
};

window.deleteRule = async (id) => {
  await api(`/api/rules/${id}`, { method: "DELETE" });
  loadRules();
};

async function loadTariffs() {
  const res = await api("/api/tariffs");
  const t = res.tariffs[0];
  if (!t) return;
  window.__tariffId = t.id;
  $("tariffName").value = t.name;
  $("tariffVersion").value = t.version;
  $("tariffUnitValue").value = t.unit_value_brl;
  $("tariffFreePrefixes").value = (t.free_prefixes || []).join(", ");
  $("tariffCadences").value = JSON.stringify(t.cadences || [], null, 2);
}

async function loadRecords() {
  const res = await api("/api/records");
  const tbody = $("recordsTableBody");
  tbody.innerHTML = "";
  if (!res.records.length) {
    tbody.innerHTML = `<tr><td colspan="6" class="muted">Nenhum bilhete coletado ainda.</td></tr>`;
    return;
  }
  res.records.forEach((r) => {
    const tr = document.createElement("tr");
    tr.innerHTML = `
      <td class="small">${escapeHtml(r.recorded_at)}</td>
      <td><strong>${escapeHtml(r.terminal_number)}</strong></td>
      <td>${escapeHtml(r.call_type)}</td>
      <td><code>${escapeHtml(r.dialed_number)}</code></td>
      <td>${r.credits_used}</td>
      <td>${r.duration_sec}s</td>
    `;
    tbody.appendChild(tr);
  });
}

async function loadSessions() {
  const res = await api("/api/sessions");
  const tbody = $("sessionsTableBody");
  tbody.innerHTML = "";
  if (!res.sessions.length) {
    tbody.innerHTML = `<tr><td colspan="8" class="muted">Nenhuma sessão registrada ainda.</td></tr>`;
    return;
  }
  res.sessions.forEach((s) => {
    const tr = document.createElement("tr");
    tr.innerHTML = `
      <td><code>${escapeHtml(s.session_id)}</code></td>
      <td class="small">${escapeHtml(s.started_at)}</td>
      <td>${escapeHtml(s.transport)}</td>
      <td>${escapeHtml(s.protocol_mode)}</td>
      <td>${escapeHtml(s.terminal_number || "-")} / <code>${escapeHtml(s.comm_type)}</code></td>
      <td class="small">RX ${s.bytes_rx}B / TX ${s.bytes_tx}B</td>
      <td class="small"><strong>${escapeHtml(s.status)}</strong> ${escapeHtml(s.summary || "")}</td>
      <td>
        <div class="btn-row-tight">
          <button class="btn btn-xs" onclick="inspectSession('${escapeHtml(s.session_id)}')">Ver</button>
          <a class="btn btn-xs" href="/api/sessions/${encodeURIComponent(s.session_id)}/export" target="_blank">JSON</a>
        </div>
      </td>
    `;
    tbody.appendChild(tr);
  });
}

window.inspectSession = async (sid) => {
  const res = await api(`/api/sessions/${encodeURIComponent(sid)}`);
  $("sessionInspector").classList.remove("hidden");
  $("inspectorTitle").textContent = `Sessão ${sid} (${res.events.length} eventos)`;
  const body = $("inspectorBody");
  body.innerHTML = "";
  res.events.forEach((ev) => {
    const div = document.createElement("div");
    div.className = `log-line log-${ev.direction}`;
    div.innerHTML = `<span class="log-meta">[${fmtTime(ev.ts_ms)}]</span><span class="log-dir">${escapeHtml(ev.direction)}</span><span class="log-hex">${escapeHtml(ev.hex_data)}</span> <span class="log-ascii">${escapeHtml(ev.ascii_preview)}</span> <span class="muted">${escapeHtml(ev.note)}</span>`;
    body.appendChild(div);
  });
};

// --- Analyzer ---
async function runAnalyze() {
  const hex = $("analyzeInput").value.trim();
  if (!hex) return;
  try {
    const res = await api("/api/analyze", { method: "POST", body: JSON.stringify({ hex_data: hex }) });
    const a = res.analysis;
    const hints = a.framing_hints.map((h) => `<span class="badge-warn">${escapeHtml(h)}</span>`).join("") || "<span class='muted'>Nenhum delimitador padrão detectado</span>";
    const crcs = a.checksum_matches.map((m) => `<span class="badge-ok">${escapeHtml(m.algorithm)} ${escapeHtml(m.slice)} (${escapeHtml(m.endian)}) = ${escapeHtml(m.expected_hex)}</span>`).join("") || "<span class='muted'>Nenhum checksum padrão casou no final deste bloco</span>";
    const bcds = a.bcd_candidates.map((b) => `<code>@${b.offset}: ${escapeHtml(b.bcd_value)}</code>`).join(" ") || "<span class='muted'>Nenhum</span>";
    const strs = a.ascii_strings.map((s) => `<code>@${s.offset}: "${escapeHtml(s.text)}"</code>`).join(" ") || "<span class='muted'>Nenhuma</span>";
    const par = a.parity_check;
    $("analyzeOutput").innerHTML = `
      <div><strong>Tamanho:</strong> ${a.length} bytes</div>
      <div class="mt-8"><strong>ASCII Anotado:</strong> <code>${escapeHtml(a.ascii_annotated)}</code></div>
      <div class="mt-8"><strong>Pistas de Framing:</strong><br>${hints}</div>
      <div class="mt-8"><strong>Checksums / CRCs compatíveis:</strong><br>${crcs}</div>
      <div class="mt-8"><strong>Strings ASCII:</strong> ${strs}</div>
      <div class="mt-8"><strong>Candidatos BCD (números):</strong> ${bcds}</div>
      <div class="mt-8"><strong>Checagem de Paridade (7E1/7O1):</strong> sugerido <code>${escapeHtml(par.suggested_framing)}</code> (par=${par.even_parity_ratio}, ímpar=${par.odd_parity_ratio}) ${par.likely_7bit ? `<br>Decodificado 7-bit: <code>${escapeHtml(par.decoded_7bit)}</code>` : ""}</div>
    `;
  } catch (e) {
    showToast(e.message, true);
  }
}

// --- Simulator ---
function renderSimulator(sim) {
  if (!sim) return;
  $("lcdLine1").textContent = sim.line1 || "";
  $("lcdLine2").textContent = sim.line2 || "";
  $("simClock").textContent = sim.clock_str || "";
  const pill = $("simStatusPill");
  pill.textContent = sim.installed ? "EM OPERAÇÃO" : "FORA DE OPERAÇÃO";
  pill.className = `pill ${sim.installed ? "pill-online" : "pill-warn"}`;
}

// --- Event Bindings ---
$("modemPreset").addEventListener("change", updatePresetDesc);
$("btnRefreshPorts").addEventListener("click", loadPortsAndPresets);

$("globalProtocolMode").addEventListener("change", async (e) => {
  await api("/api/config", { method: "PUT", body: JSON.stringify({ protocol_mode: e.target.value }) });
  showToast(`Modo do motor alterado para: ${e.target.value}`);
});

$("btnConnectSerial").addEventListener("click", async () => {
  const port = $("modemPort").value;
  if (!port) return showToast("Selecione uma porta COM.", true);
  try {
    await api("/api/modem/connect", {
      method: "POST",
      body: JSON.stringify({
        port,
        preset: $("modemPreset").value,
        baudrate: Number($("modemBaud").value),
        framing: $("modemFraming").value,
        auto_answer: $("modemAutoAnswer").checked,
        answer_after_rings: Number($("modemRings").value || 1),
      }),
    });
    showToast(`Modem conectado em ${port}`);
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnConnectVirtual").addEventListener("click", async () => {
  await api("/api/modem/connect-virtual", { method: "POST" });
  showToast("Modo Virtual ativado! Use a aba Simulador TIP-200.");
});

$("btnDisconnect").addEventListener("click", async () => {
  await api("/api/modem/disconnect", { method: "POST" });
  showToast("Modem desconectado.");
});

$("btnAnswer").addEventListener("click", async () => {
  try { await api("/api/modem/answer", { method: "POST" }); } catch (e) { showToast(e.message, true); }
});

$("btnHangup").addEventListener("click", async () => {
  await api("/api/modem/hangup", { method: "POST" });
});

$("btnDial").addEventListener("click", async () => {
  try {
    await api("/api/modem/dial", { method: "POST", body: JSON.stringify({ number: $("dialNumber").value }) });
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnSendAT").addEventListener("click", async () => {
  try {
    await api("/api/modem/at", { method: "POST", body: JSON.stringify({ command: $("atInput").value }) });
    $("atInput").value = "";
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnClearSniffer").addEventListener("click", () => { $("snifferLog").innerHTML = ""; });

$("btnExportActiveSession").addEventListener("click", () => {
  if (!activeSessionId) return showToast("Sem sessão ativa. Exporte pelo Histórico na Aba 3.", true);
  window.open(`/api/sessions/${encodeURIComponent(activeSessionId)}/export`, "_blank");
});

$("btnSendManualTx").addEventListener("click", async () => {
  try {
    await api("/api/sniffer/send", {
      method: "POST",
      body: JSON.stringify({
        payload: $("txPayload").value,
        format: $("txFormat").value,
        note: "TX Manual",
      }),
    });
  } catch (e) {
    showToast(e.message, true);
  }
});

document.querySelectorAll("[data-quick-hex]").forEach((btn) => {
  btn.addEventListener("click", async () => {
    try {
      await api("/api/sniffer/send", {
        method: "POST",
        body: JSON.stringify({
          payload: btn.dataset.quickHex,
          format: "hex",
          note: btn.dataset.quickNote || "TX Rápido",
        }),
      });
    } catch (e) {
      showToast(e.message, true);
    }
  });
});

$("btnRunAnalyze").addEventListener("click", runAnalyze);

$("btnAddRule").addEventListener("click", async () => {
  try {
    await api("/api/rules", {
      method: "POST",
      body: JSON.stringify({
        name: $("ruleName").value || "Nova Regra",
        enabled: true,
        match_type: $("ruleMatchType").value,
        match_value: $("ruleMatchValue").value,
        reply_hex: $("ruleReplyHex").value,
        delay_ms: Number($("ruleDelayMs").value || 50),
      }),
    });
    $("ruleName").value = "";
    $("ruleMatchValue").value = "";
    $("ruleReplyHex").value = "";
    loadRules();
    showToast("Regra adicionada");
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnReloadTerminals").addEventListener("click", loadTerminals);
$("btnAddTerminal").addEventListener("click", async () => {
  try {
    await api("/api/terminals", {
      method: "POST",
      body: JSON.stringify({
        terminal_number: $("termNumber").value,
        serial_number: $("termSerial").value,
        cnl: $("termCnl").value,
        billing_mode: $("termBilling").value,
        display_mode: $("termDisplayMode").value,
        media_message: $("termMedia").value,
        f1_number: $("termF1").value,
        f2_number: $("termF2").value,
        f3_number: $("termF3").value,
      }),
    });
    $("termNumber").value = "";
    loadTerminals();
    showToast("Terminal TPCI cadastrado!");
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnAddTech").addEventListener("click", async () => {
  try {
    await api("/api/technicians", {
      method: "POST",
      body: JSON.stringify({
        code: $("techCode").value,
        password: $("techPass").value,
        name: $("techName").value || "Técnico",
      }),
    });
    $("techCode").value = "";
    $("techPass").value = "";
    $("techName").value = "";
    loadTechnicians();
    showToast("Técnico cadastrado!");
  } catch (e) {
    showToast(e.message, true);
  }
});

$("btnSaveConfig").addEventListener("click", async () => {
  await api("/api/config", {
    method: "PUT",
    body: JSON.stringify({
      sstp_number: $("cfgSstpNumber").value,
      validate_technician: $("cfgValTech").checked,
      validate_terminal: $("cfgValTerm").checked,
      validate_eprom: $("cfgValEprom").checked,
      validate_seq: $("cfgValSeq").checked,
      allow_reinstall_installed: $("cfgAllowReinstall").checked,
    }),
  });
  showToast("Configurações do SSR salvas!");
});

$("btnSaveTariff").addEventListener("click", async () => {
  try {
    const cadences = JSON.parse($("tariffCadences").value);
    const free_prefixes = $("tariffFreePrefixes").value.split(",").map((s) => s.trim()).filter(Boolean);
    await api(`/api/tariffs/${window.__tariffId || 1}`, {
      method: "PUT",
      body: JSON.stringify({
        name: $("tariffName").value,
        version: $("tariffVersion").value,
        unit_value_brl: Number($("tariffUnitValue").value),
        free_prefixes,
        cadences,
      }),
    });
    showToast("Tabela de tarifação atualizada!");
  } catch (e) {
    showToast("Erro ao salvar tabela: " + e.message, true);
  }
});

$("btnReloadRecords").addEventListener("click", loadRecords);
$("btnReloadSessions").addEventListener("click", loadSessions);

// Simulador TIP-200
$("btnQuickVirtualDemo").addEventListener("click", async () => {
  await api("/api/config", { method: "PUT", body: JSON.stringify({ protocol_mode: "ssr_emulator" }) });
  await api("/api/modem/connect-virtual", { method: "POST" });
  showToast("Modo Virtual + Emulador SSR prontos! Clique em Instalação (00).");
});

$("btnSaveSimConfig").addEventListener("click", async () => {
  await api("/api/simulator/config", {
    method: "POST",
    body: JSON.stringify({
      terminal_number: $("simTermNum").value,
      sstp_number: $("simSstpNum").value,
      technician_reg: $("simTechReg").value,
      serial_number: $("simSerial").value,
      eprom_version: $("simEprom").value,
    }),
  });
  showToast("Configuração do TIP-200 Virtual atualizada.");
});

$("btnSimAutotest").addEventListener("click", async () => {
  await api("/api/simulator/autotest", { method: "POST" });
});

document.querySelectorAll("[data-sim-comm]").forEach((btn) => {
  btn.addEventListener("click", async () => {
    try {
      await api("/api/simulator/comm", {
        method: "POST",
        body: JSON.stringify({ comm_type: btn.dataset.simComm }),
      });
    } catch (e) {
      showToast(e.message, true);
    }
  });
});

// Init
(async function init() {
  connectWS();
  await Promise.all([
    loadPortsAndPresets(),
    loadConfig(),
    loadTerminals(),
    loadTechnicians(),
    loadRules(),
    loadTariffs(),
    loadRecords(),
    loadSessions(),
  ]);
})();
