"use strict";
(() => {
  const config = window.SPEC_REPORT_SERVER;
  if (!config) return;
  const headers = { "X-Report-Token":config.token };
  const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" })[c]);
  const section = document.createElement("section");
  section.id = "controlCenter";
  section.innerHTML = '<h2>Centro de controle</h2><div id="streamStatus" class="muted">Conectando ao streaming...</div><div id="pendingHuman"></div><div id="controlError" class="bad" hidden></div>';
  document.querySelector("main")?.appendChild(section);
  const status = section.querySelector("#streamStatus");
  const errorBox = section.querySelector("#controlError");
  const pendingBox = section.querySelector("#pendingHuman");
  let fallback = null;
  const parse = (text, fallbackValue = null) => { try { return JSON.parse(text); } catch { return fallbackValue; } };
  const lines = text => String(text ?? "").split(/\r?\n/).filter(Boolean).map(line => parse(line)).filter(Boolean);
  async function action(endpoint, body) {
    errorBox.hidden = true;
    try {
      const response = await fetch(endpoint, { method:"POST", headers:{ ...headers, "Content-Type":"application/json", "X-Control-Confirm":"true" }, body:JSON.stringify(body) });
      const result = await response.json(); if (!response.ok) throw new Error(result.error || `HTTP ${response.status}`);
      status.textContent = `${result.summary} ${result.processId ? `PID ${result.processId}` : ""}`;
      document.querySelector("#refresh")?.click();
    } catch (error) { errorBox.hidden = false; errorBox.textContent = error.message; }
  }
  function button(label, endpoint, body) { return `<button type="button" data-control="${esc(endpoint)}" data-body="${esc(JSON.stringify(body))}">${esc(label)}</button>`; }
  function renderSnapshot(snapshot) {
    const files = new Map((snapshot.workspace || []).map(file => [file.path, file.text]));
    const audit = lines(files.get(".spec-engine/control-audit.jsonl"));
    const loop = parse(files.get(".spec-engine/loop.json"));
    const journal = lines(files.get(".spec-engine/journal.jsonl"));
    const pending = [];
    if (loop?.pendingProposalHash) pending.push({ label:`Loop aguardando aprovacao (${loop.decision || loop.outcome || "pendente"})`, endpoint:"/api/control/approve-loop", body:{} });
    for (const event of journal) {
      const data = event.data || {};
      if (["ScaleUp", "ApprovalRequired", "LoopAwaitingApproval"].includes(data.decision || event.kind) && !pending.some(item => item.endpoint === "/api/control/approve-loop")) pending.push({ label:"Decisao humana do loop", endpoint:"/api/control/approve-loop", body:{} });
      if (event.kind === "AuthorityAmendmentProposal" && data.id) pending.push({ label:`Emenda ${data.id}`, endpoint:"/api/control/authority-amendment", body:{ action:"approve", proposalId:data.id } });
    }
    for (const [filePath, text] of files) {
      const match = filePath.match(/^\.spec-engine\/specs\/([^/]+)\/(state|split-proposal)\.json$/);
      if (match) {
        const state = parse(text) || {}; const id = match[1];
        if (state.pendingSplit || state.splitProposal || String(state.phase).toLowerCase().includes("split")) pending.push({ label:`Split ${id}`, endpoint:"/api/control/split", body:{ action:"approve", specId:id } });
        if (/commit.*(blocked|pending)|blocked.*commit/i.test(`${state.phase} ${state.message} ${state.stopReason}`)) pending.push({ label:`Commit bloqueado ${id}`, endpoint:"/api/control/reconcile-writes", body:{ specId:id } });
      }
    }
    const enabled = config.controlEnabled;
    pendingBox.innerHTML = pending.length ? pending.map(item => `<div class="live"><b>${esc(item.label)}</b> ${enabled ? button("Executar aprovacao", item.endpoint, item.body) : '<span class="muted">Somente leitura</span>'}</div>`).join("") : '<span class="muted">Nenhuma pendencia humana detectada.</span>';
    if (audit.length) pendingBox.insertAdjacentHTML("beforeend", `<details><summary class="muted">Auditoria (${audit.length})</summary><pre>${esc(audit.slice(-10).map(row => `${row.timestamp} ${row.action} exit=${row.exitCode ?? "-"} ${row.summary || ""}`).join("\n"))}</pre></details>`);
    pendingBox.querySelectorAll("[data-control]").forEach(node => node.onclick = () => action(node.dataset.control, JSON.parse(node.dataset.body)));
    document.querySelector("#refresh")?.click();
  }
  async function stream() {
    clearInterval(fallback); status.textContent = "SSE: conectando";
    try {
      const response = await fetch("/api/events", { headers }); if (!response.ok || !response.body) throw new Error(`HTTP ${response.status}`);
      const reader = response.body.getReader(), decoder = new TextDecoder(); let buffer = ""; status.textContent = "SSE: ao vivo";
      while (true) {
        const item = await reader.read(); if (item.done) break; buffer += decoder.decode(item.value, { stream:true });
        let boundary; while ((boundary = buffer.indexOf("\n\n")) >= 0) { const frame = buffer.slice(0, boundary); buffer = buffer.slice(boundary + 2); if (frame.startsWith(":")) continue; const data = frame.split(/\r?\n/).find(line => line.startsWith("data: "))?.slice(6); if (data) renderSnapshot(parse(data, {})); }
      }
      throw new Error("stream encerrado");
    } catch (error) {
      status.textContent = `SSE indisponivel; polling a cada 5 s (${error.message})`;
      const poll = async () => { try { const response = await fetch("/api/snapshot", { headers, cache:"no-store" }); if (!response.ok) throw new Error(`HTTP ${response.status}`); renderSnapshot(await response.json()); } catch (pollError) { status.textContent = `Falha no polling: ${pollError.message}`; } };
      poll(); fallback = setInterval(poll, 5000);
    }
  }
  setTimeout(stream, 0);
})();
