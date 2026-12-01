"use strict";

(function (root) {
  const cut = (value, limit) => {
    if (value == null) return null;
    const text = typeof value === "string" ? value : JSON.stringify(value);
    return text.length > limit ? `${text.slice(0, limit)}... [+${text.length - limit} chars]` : text;
  };
  const maybeJson = text => {
    try { return { parsed:true, value:JSON.parse(text) }; }
    catch (error) { if (error instanceof SyntaxError) return { parsed:false, value:text }; throw error; }
  };
  const displayJson = value => JSON.stringify(value, null, 2).replace(/\\(\\|n|r)/g, (match, escape) =>
    escape === "\\" ? match : escape === "n" ? "\n" : "\r");
  function formatToolArguments(value) {
    if (typeof value === "string") {
      const parsed = maybeJson(value);
      if (!parsed.parsed) return value;
      value = parsed.value;
    }
    return typeof value === "string" ? value : displayJson(value);
  }
  // Fragmentos JSON truncados (ex.: "Preview (first 500 chars)" do SDK) não podem ser parseados; desfaz só os escapes de forma tolerante.
  const looseUnescape = text => {
    const match = /^([\s\S]*?Preview \(first \d+ chars\):\s*)?(\s*"?[[{]\s*(?:\\r|\\n|\\"|"|\{|\[)[\s\S]*)$/.exec(text);
    if (!match) return text;
    let body = match[2];
    for (let level = 0; level < 5 && /\\[nrt"\\]/.test(body); level++) {
      const quoted = body.trimStart().startsWith("\"");
      body = body.replace(/\\(u[0-9a-fA-F]{4}|[nrt"\\/])/g, (_, e) =>
        e[0] === "u" ? String.fromCharCode(parseInt(e.slice(1), 16)) : e === "n" ? "\n" : e === "r" ? "" : e === "t" ? "\t" : e);
      if (quoted) body = body.trimStart().replace(/^"/, "");
    }
    return (match[1] ?? "") + body.replace(/\r\n/g, "\n");
  };
  function formatToolResult(text) {
    const parsed = maybeJson(text);
    if (!parsed.parsed) return looseUnescape(text);
    let value = parsed.value;
    if (typeof value === "string") {
      const inner = maybeJson(value);
      if (inner.parsed && inner.value !== null && typeof inner.value === "object") value = inner.value;
    }
    if (typeof value === "string") return value;
    if (value && !Array.isArray(value) && typeof value.content === "string") return value.content;
    if (value && !Array.isArray(value) && typeof value.tree === "string") {
      const { tree, ...metadata } = value;
      return `${displayJson(metadata)}\n\n${tree}`;
    }
    return displayJson(value);
  }
  const parseJson = (text, path) => {
    try { return JSON.parse(text.replace(/^\uFEFF/, "")); }
    catch (error) { throw new Error(`JSON invalido em ${path}: ${error.message}`); }
  };
  function parseLines(text, path, warnings) {
    const lines = text.replace(/^\uFEFF/, "").split("\n"), rows = [];
    for (let index = 0; index < lines.length; index++) {
      if (!lines[index].trim()) continue;
      try { rows.push(JSON.parse(lines[index])); }
      catch (error) {
        if (index === lines.length - 1 && !text.endsWith("\n")) warnings.add(`Linha final incompleta em ${path}; sera relida na proxima atualizacao.`);
        else throw new Error(`JSONL invalido em ${path}, linha ${index + 1}: ${error.message}`);
      }
    }
    return rows;
  }
  const dominates = (left, right) => {
    const a = left.metrics ?? {}, b = right.metrics ?? {};
    const noWorse = a.passRate >= b.passRate && a.creditsSpent <= b.creditsSpent && a.totalRetries <= b.totalRetries && a.wallSeconds <= b.wallSeconds && a.gateFailures <= b.gateFailures;
    return noWorse && (a.passRate > b.passRate || a.creditsSpent < b.creditsSpent || a.totalRetries < b.totalRetries || a.wallSeconds < b.wallSeconds || a.gateFailures < b.gateFailures);
  };
  function summarizeGraph(journal, runs = new Map()) {
    const entries = new Map();
    for (const event of journal) {
      if (!["NodeEntered", "NodeCompleted", "EdgeTaken", "MiddlewareRejected", "GraphStopped"].includes(event.kind)) continue;
      const d = event.data ?? {}, key = `${event.specId ?? ""}/${d.graph ?? "unknown"}/${d.nodePath ?? ""}`;
      let graph = entries.get(key);
      if (!graph) entries.set(key, graph = { specId:event.specId, graph:d.graph, nodePath:d.nodePath ?? "", nodes:new Map(), transitions:new Map(), rejections:[], terminal:null, lastAt:null });
      graph.lastAt = event.at ?? graph.lastAt;
      if (graph.executionId !== event.executionId) graph.terminal = null;
      graph.executionId = event.executionId;
      if (event.kind === "NodeEntered") {
        const node = graph.nodes.get(d.node) ?? { id:d.node, visits:0, result:null, branches:[] };
        node.visits = Math.max(node.visits, Number(d.visit ?? 0)); graph.nodes.set(d.node, node);
      } else if (event.kind === "NodeCompleted") {
        const node = graph.nodes.get(d.node) ?? { id:d.node, visits:0, result:null, branches:[] };
        node.result = d.result ?? { verdict:d.verdict, gateOk:d.gateOk, exitCode:d.exitCode };
        node.branches = (d.result?.branchResults ?? []).map(branch => ({ branchId:branch.branchId, terminalNode:branch.result?.terminalNode, visits:branch.result?.visitedNodes?.length ?? 0, verdict:branch.result?.nodeResults?.at(-1)?.verdict ?? null }));
        graph.nodes.set(d.node, node);
      } else if (event.kind === "EdgeTaken") {
        const edge = `${d.from}->${d.to}`, transition = graph.transitions.get(edge) ?? { from:d.from, to:d.to, count:0 };
        transition.count++; graph.transitions.set(edge, transition);
      } else if (event.kind === "MiddlewareRejected") graph.rejections.push({ at:event.at, node:d.node, phase:d.phase, outcome:d.outcome, stopReason:d.stopReason, error:d.error });
      else if (event.kind === "GraphStopped") graph.terminal = { node:d.terminal, reason:d.stopReason, remainingCredits:d.remainingCredits };
    }
    return [...entries.values()].map(graph => {
      const run = runs.get(graph.executionId);
      const terminal = graph.terminal ?? (run?.state ? { node:run.state, reason:run.state } : null);
      return { ...graph, terminal, nodes:[...graph.nodes.values()], transitions:[...graph.transitions.values()] };
    });
  }
  // O modo Graph não grava specs/<id>/state.json; a fase vem das provas de conclusão, do run.json do trace e do journal.
  function graphSpecState(specId, journal, runs, completion, split) {
    const events = journal.filter(event => event.specId === specId), entered = events.filter(event => event.kind === "NodeEntered");
    if (!entered.length && !completion && !split) return null;
    const executions = [...new Set(entered.map(event => event.executionId))], latest = executions.at(-1), current = events.filter(event => event.executionId === latest);
    const nodeEvent = current.filter(event => event.kind === "NodeEntered").at(-1), node = nodeEvent?.data, lastAt = current.at(-1)?.at ?? events.at(-1)?.at ?? null;
    const fatal = current.filter(event => event.kind === "MiddlewareRejected" && event.data?.phase !== "tool").at(-1)?.data;
    const where = node ? (node.depth ? `${node.nodePath}/${node.node}` : node.node) : null, run = runs.get(latest);
    const state = { mode:"Graph", attempts:executions.length, findings:[], node:where, executionId:latest ?? null, lastActivity:lastAt, at:nodeEvent?.at ?? lastAt };
    if (completion) return { ...state, phase:"Done", at:completion.at, message:`Concluída pelo grafo ${completion.graphId} em ${completion.at}` };
    if (split && !entered.some(event => Date.parse(event.at) > Date.parse(split.at))) return { ...state, phase:"AwaitingSubspecs", at:split.at, message:`Divisão aplicada: ${(split.proposal?.subspecs ?? []).map(sub => sub.id).join(", ")}` };
    if (run?.state === "Falhou" || run?.state === "SplitProposed" || fatal) return { ...state, phase:"Blocked", at:run?.finishedAt ?? lastAt, message:fatal ? `${fatal.node} (${fatal.phase}): ${fatal.error}` : run.state === "SplitProposed" ? "Divisão proposta não foi aplicada" : `Execução ${latest} falhou no nó ${where}` };
    if (run?.state === "PausedByDeadline") return { ...state, phase:"Paused", at:run.finishedAt ?? lastAt, message:`Pausada por deadline no nó ${where}` };
    if (run?.state) return { ...state, phase:"Verifying", at:run.finishedAt ?? lastAt, message:`Grafo terminou (${run.state}); conclusão ainda não registrada` };
    return { ...state, phase:"Running", message:`Nó ${where} · última atividade ${lastAt}` };
  }
  // O modo Graph não grava envelope.json nem AgentCompleted: cada visita a um nó agente vira uma execução de agente.
  // Papel, modelo e limite vêm de NodeEntered/AgentInvoked; em journals antigos, do ToolIntent e do crédito gravado no intervalo do nó.
  function graphAgents(specId, journal, credits = [], runs = new Map()) { return graphNodes(specId, journal, credits, runs).filter(step => step.agent); }
  // Todas as visitas a nós (agentes, gates, decisões) em ordem; nós não-agente guardam o resultado bruto (comandos do gate etc.).
  function graphNodes(specId, journal, credits = [], runs = new Map()) {
    const order = [], open = new Map(), agents = [], key = (runId, d) => `${runId}|${d.nodePath ?? ""}|${d.node}`;
    const list = value => { if (Array.isArray(value)) return value; try { const parsed = JSON.parse(value); return Array.isArray(parsed) ? parsed : null; } catch { return null; } };
    for (const event of journal) {
      if (event.specId !== specId) continue;
      const d = event.data ?? {}, runId = event.executionId;
      if (event.kind === "NodeEntered") {
        if (!order.includes(runId)) order.push(runId);
        const agent = { executionId:`${runId}:${d.nodePath ? d.nodePath + "/" : ""}${d.node}#${d.visit ?? 1}`, runId, graph:d.graph, node:d.node, nodePath:d.nodePath ?? "", visit:d.visit ?? 1,
          attempt:order.length, at:event.at, end:null, type:d.type ?? null, agent:d.type === "Agent", role:d.role ?? null, model:null, maxAiCredits:null, agentId:null, callIds:[], verdict:null, coveredCriteria:null, summary:null, error:null };
        agents.push(agent); open.set(key(runId, d), agent);
      } else if (event.kind === "AgentInvoked") {
        const agent = open.get(key(runId, d)); if (agent) Object.assign(agent, { agent:true, role:d.role ?? agent.role, model:d.model ?? null, maxAiCredits:d.maxAiCredits ?? null, agentId:d.agentId ?? null });
      } else if (event.kind === "ToolIntent") {
        const agent = [...open.values()].filter(a => a.runId === runId && (a.type == null || a.type === "Agent") && (a.role == null || a.role === d.role)).at(-1);
        if (agent) { agent.agent = true; agent.role ??= d.role ?? null; if (d.callId) agent.callIds.push(d.callId); }
      } else if (event.kind === "NodeCompleted" || event.kind === "MiddlewareRejected" && d.phase !== "tool") {
        const agent = open.get(key(runId, d)); if (!agent) continue;
        open.delete(key(runId, d)); agent.end = event.at;
        if (event.kind === "MiddlewareRejected") { agent.verdict = d.phase === "before" ? "Bloqueado antes de iniciar" : `Rejeitado (${d.phase})`; agent.error = d.error ?? d.stopReason ?? null; continue; }
        if (d.result?.type) { agent.type = d.result.type; agent.agent = d.result.type === "Agent"; }
        agent.verdict = d.verdict ?? d.result?.verdict ?? null; agent.coveredCriteria = list(d.input?.coveredCriteria); agent.summary = d.input?.summary ?? null;
        Object.assign(agent, { gateOk:d.gateOk ?? d.result?.gateOk ?? null, exitCode:d.exitCode ?? d.result?.exitCode ?? null, outcome:d.outcome ?? null, stopReason:d.stopReason ?? null });
        if (!agent.agent) agent.result = d.result ?? null;
      }
    }
    const tagged = new Set(agents.map(agent => agent.agentId).filter(Boolean)), used = new Set();
    const attach = (agent, credit) => { used.add(credit); Object.assign(agent, { credit, agent:true, role:agent.role ?? credit.role, model:agent.model ?? credit.model }); };
    for (const agent of agents) {
      const credit = agent.agentId && credits.find(c => c.executionId === agent.agentId);
      if (credit) attach(agent, credit);
    }
    for (const agent of agents) {
      if (agent.credit || agent.agentId || !agent.end || agent.type && agent.type !== "Agent") continue;
      const from = Date.parse(agent.at), to = Date.parse(agent.end) + 5000;
      const credit = credits.filter(c => !used.has(c) && !tagged.has(c.executionId) && Date.parse(c.at) >= from && Date.parse(c.at) <= to && (!agent.role || c.role === agent.role)).at(-1);
      if (credit) attach(agent, credit);
    }
    const nodeKey = agent => `${agent.graph}|${agent.nodePath}|${agent.node}`, knownRoles = new Map(agents.filter(agent => agent.agent).map(agent => [nodeKey(agent), agent.role]));
    for (const agent of agents) if (!agent.agent && agent.type == null && knownRoles.has(nodeKey(agent))) { agent.agent = true; agent.role ??= knownRoles.get(nodeKey(agent)); }
    for (const agent of agents) agent.finished = !!agent.end || runs.has(agent.runId) || agent.runId !== order.at(-1);
    for (const agent of agents) if (agent.agent) delete agent.result;
    return agents;
  }
  // Passos da engine fora dos nós: commits, invariantes, edições externas, rejeições de middleware e conclusão do grafo.
  const ENGINE_STEPS = new Set(["CommitIntent", "CommitCompleted", "CommitUnchanged", "CommitFailed", "CommitSkipped", "MiddlewareBeforeCommit", "InvariantRejected", "ExternalEditDetected", "ExternalEditAccepted", "ExternalEditRejected", "MiddlewareRejected", "GraphSpecCompleted", "GraphStopped", "AgentSubmitReserved"]);
  function graphEvents(specId, journal) {
    return journal.filter(event => event.specId === specId && ENGINE_STEPS.has(event.kind) && !(event.kind === "MiddlewareRejected" && event.data?.phase === "tool"))
      .map(event => ({ kind:event.kind, at:event.at, runId:event.executionId, node:event.data?.node ?? null, data:event.data ?? {} }));
  }
  // Manifesto em arquivos semânticos (mesmas regras de ManifestSources): fragmentos manifest.<x>.json ou <x>.manifest.json na mesma pasta,
  // mesclados em ordem ordinal; objetos por chave, listas concatenam (id/name repetido é erro), escalares não se repetem; chaves $ ignoradas.
  function manifestFragments(name, files) {
    const dot = name.lastIndexOf("."), stem = dot < 0 ? name : name.slice(0, dot), extension = dot < 0 ? "" : name.slice(dot);
    return files.filter(file => file !== name && file.endsWith(extension)).filter(file => { const base = file.slice(0, file.length - extension.length); return base.startsWith(`${stem}.`) || base.endsWith(`.${stem}`); })
      .sort((a, b) => a < b ? -1 : a > b ? 1 : 0);
  }
  function mergeManifest(documents) {
    const isObject = value => value != null && typeof value === "object" && !Array.isArray(value), idOf = item => isObject(item) && typeof (item.id ?? item.name) === "string" ? item.id ?? item.name : null;
    const into = (target, key, value, file, path) => {
      if (!Object.hasOwn(target, key)) { target[key] = value; return; }
      const existing = target[key];
      if (isObject(existing) && isObject(value)) { for (const [name, child] of Object.entries(value)) into(existing, name, child, file, `${path}.${name}`); return; }
      if (Array.isArray(existing) && Array.isArray(value)) {
        const ids = new Set(existing.map(idOf).filter(Boolean));
        for (const item of value) { const id = idOf(item); if (id != null) { if (ids.has(id)) throw new Error(`'${path}' repete o id '${id}' em ${file}`); ids.add(id); } existing.push(item); }
        return;
      }
      throw new Error(`'${path}' já foi definido antes de ${file}`);
    };
    if (documents.length === 1) return documents[0].value;
    const merged = {};
    for (const { file, value } of documents) {
      if (!isObject(value)) throw new Error(`${file} não é um objeto JSON`);
      for (const [key, child] of Object.entries(value)) if (!key.startsWith("$")) into(merged, key, structuredClone(child), file, key);
    }
    return merged;
  }
  function extractProgress(text, progress) {
    const tail = String(text ?? ""), match = tail.match(/\[PROGRESSO\]\s*(\d+)\s*\/\s*(\d+)/gi)?.at(-1)?.match(/(\d+)\s*\/\s*(\d+)/);
    const normalized = { ...(progress ?? {}) };
    if (match) { normalized.done = Number(match[1]); normalized.total = Number(match[2]); }
    normalized.heartbeat = progress?.heartbeatAtUtc ?? progress?.heartbeat ?? progress?.updatedAtUtc ?? progress?.at ?? null;
    normalized.phase = progress?.phase ?? progress?.status ?? null;
    normalized.eta = progress?.etaUtc ?? progress?.eta ?? progress?.estimatedEndUtc ?? null;
    return normalized;
  }

  function directoryFromFiles(files) {
    const root = { kind:"directory", name:null, snapshot:true, children:new Map() };
    const missing = () => Object.assign(new Error("Arquivo ou pasta ausente na selecao"), { name:"NotFoundError" });
    const attach = node => {
      node.getDirectoryHandle = async name => { const child = node.children.get(name); if (child?.kind !== "directory") throw missing(); return child; };
      node.getFileHandle = async name => { const child = node.children.get(name); if (child?.kind !== "file") throw missing(); return child; };
      node.values = async function* () { yield* node.children.values(); };
      return node;
    };
    attach(root);
    for (const file of files) {
      const parts = file.webkitRelativePath.split("/"), folder = parts.shift();
      if (!folder || !parts.length || parts.some(part => !part || part === ".." || part.includes(":"))) throw new Error("Selecione uma pasta inteira pelo seletor tradicional.");
      if (root.name && root.name !== folder) throw new Error("Selecione apenas uma pasta por vez.");
      root.name = folder;
      const name = parts.pop(); let node = root;
      for (const part of parts) { if (!node.children.has(part)) node.children.set(part, attach({ kind:"directory", name:part, children:new Map() })); node = node.children.get(part); }
      node.children.set(name, { kind:"file", name, async getFile() { return file; } });
    }
    if (!root.name) throw new Error("A pasta selecionada esta vazia ou nao tem arquivos acessiveis.");
    return root;
  }

  class DirectoryReader {
    constructor(handle) { this.handle = handle; this.cache = new Map(); }
    async directory(path, optional = false) {
      let directory = this.handle; const parts = path.split(/[\\/]/).filter(Boolean);
      if (parts.some(part => part === ".." || part.includes(":"))) throw new Error(`Caminho fora da pasta autorizada: ${path}`);
      try { for (const part of parts) directory = await directory.getDirectoryHandle(part); return directory; }
      catch (error) { if (optional && error.name === "NotFoundError") return null; throw new Error(`Nao foi possivel ler a pasta ${path || this.handle.name}: ${error.message}`); }
    }
    async directories(path, optional = false) {
      const directory = await this.directory(path, optional), result = [];
      if (directory) for await (const entry of directory.values()) if (entry.kind === "directory") result.push(entry.name);
      return result.sort();
    }
    async files(path, optional = false) {
      const directory = await this.directory(path, optional), result = [];
      if (directory) for await (const entry of directory.values()) if (entry.kind === "file") result.push(entry.name);
      return result.sort();
    }
    async file(path, optional = false) {
      const parts = path.split(/[\\/]/), name = parts.pop(); const directory = await this.directory(parts.join("/"), optional);
      if (!directory) return null;
      if (!name || name.includes(":") || name === "..") throw new Error(`Caminho invalido: ${path}`);
      try { return await (await directory.getFileHandle(name)).getFile(); }
      catch (error) { if (optional && error.name === "NotFoundError") return null; throw new Error(`Nao foi possivel ler ${path}: ${error.message}`); }
    }
    async text(path, optional = false) {
      const file = await this.file(path, optional); if (!file) return null; const old = this.cache.get(path);
      if (old?.modified === file.lastModified && old.size === file.size) return old.text;
      const text = await file.text(); this.cache.set(path, { modified:file.lastModified, size:file.size, text }); return text;
    }
    async json(path, optional = false) { const text = await this.text(path, optional); return text == null ? null : parseJson(text, path); }
    async lines(path, warnings, optional = false) { const text = await this.text(path, optional); return text == null ? [] : parseLines(text, path, warnings); }
    async tail(path, max = 6000) {
      const file = await this.file(path, true); if (!file) return null; const start = Math.max(0, file.size - max), text = await file.slice(start).text();
      return start ? "..." + text.slice(text.indexOf("\n") + 1) : text;
    }
  }

  function summarizeSession(events, sessionId, executionId) {
    const info = { sessionId, executionId }, tools = new Map(), turns = new Map(), reasons = new Map(), llm = [], messages = [], other = [];
    for (const event of events) {
      const d = event.data ?? {}, at = event.timestamp;
      const toolArguments = text => { try { return JSON.parse(text); } catch (error) { other.push({ at, type:"tool.arguments.invalid", text:`Argumentos invalidos de ${d.toolCallId}: ${error.message}` }); return text; } };
      switch (event.type) {
        case "session.start": Object.assign(info, { start:at, model:d.selectedModel, copilotVersion:d.copilotVersion, maxAiCredits:d.sessionLimits?.maxAiCredits }); break;
        case "user.message": messages.push({ at, kind:"user", text:cut(d.content, 6000) ?? "" }); break;
        case "assistant.message":
          if (d.content) messages.push({ at, kind:"assistant", text:cut(d.content, 6000) });
          if (d.apiCallId) reasons.set(d.apiCallId, { text:cut(d.reasoningText, 12000), tools:(d.toolRequests ?? []).map(tool => tool.name + (tool.name === "engine_call" ? ":" + tool.arguments?.name : "")) }); break;
        case "assistant.turn_start": turns.set(String(d.turnId), { id:d.turnId, start:at }); break;
        case "assistant.turn_end": if (turns.has(String(d.turnId))) turns.get(String(d.turnId)).end = at; break;
        case "tool.execution_start": {
          const args = d.arguments ?? {}; let innerArgs = args, inner = null;
          if (d.toolName === "engine_call") { inner = args.name; innerArgs = typeof args.arguments === "string" ? toolArguments(args.arguments) : args.arguments ?? {}; }
          else if (d.toolName === "engine_submit" && args.resultJson) { const result = toolArguments(args.resultJson); innerArgs = typeof result === "string" ? result : { verdict:result.verdict, summary:cut(result.summary, 4000), coveredCriteria:result.coveredCriteria, findings:result.findings, handoff:cut(result.handoff, 8000) }; }
          const target = ["path", "cwd", "workingDirectory", "query", "url"].map(key => innerArgs?.[key] ?? args[key]).find(value => value != null);
          const body = ["content", "source", "command", "commandLine", "script", "code"].map(key => innerArgs?.[key] ?? args[key]).find(value => typeof value === "string");
          const tool = { id:d.toolCallId, tool:d.toolName, name:inner ? `engine_call:${inner}` : d.toolName, target:cut(target, 300), args:cut(innerArgs, d.toolName === "engine_submit" ? 16000 : 6000), start:at, turn:d.turnId };
          let displayArgs = innerArgs, argsLimit = d.toolName === "engine_submit" ? 16000 : 6000;
          if (body != null) { Object.assign(tool, { body:cut(body, 8000), lines:body.split("\n").length, chars:body.length }); if (innerArgs?.content != null) { displayArgs = { path:innerArgs.path }; argsLimit = 600; tool.args = cut(displayArgs, argsLimit); } }
          tool.argsPreview = cut(formatToolArguments(displayArgs), argsLimit);
          tools.set(d.toolCallId, tool); break;
        }
        case "tool.execution_complete": {
          const tool = tools.get(d.toolCallId); if (!tool) break;
          const result = d.result?.content ?? (d.error || ""), full = typeof result === "string" ? result : JSON.stringify(result);
          const text = d.result?.content == null && d.error ? cut(full, 2000) : full;
          Object.assign(tool, { end:at, success:!!d.success, resultChars:text.length, result:cut(text, 2500), resultPreview:cut(formatToolResult(full), 2500), resultTokens:d.toolTelemetry?.metrics?.result_token_count, contextTokens:d.toolTelemetry?.metrics?.context_current_tokens }); break;
        }
        case "session.usage_record": {
          const usage = d.usage ?? {}; llm.push({ at, model:usage.model, ms:usage.duration, ttft:usage.timeToFirstTokenMs, input:usage.inputTokens, output:usage.outputTokens, cacheRead:usage.cacheReadTokens, cacheWrite:usage.cacheWriteTokens, reasoning:usage.reasoningTokens, initiator:usage.initiator, apiCallId:usage.apiCallId, finish:usage.finishReason, effort:usage.reasoningEffort, cost:usage.cost, itl:usage.interTokenLatencyMs, maxPrompt:usage.maxPromptTokens, bodyBytes:usage.requestBodyBytes, toolCalls:usage.numToolCalls, toolTokens:usage.toolTokenCount }); break;
        }
        case "session.shutdown": Object.assign(info, { end:at, apiMs:d.accountingSnapshot?.totalApiDurationMs, nanoAiu:d.accountingSnapshot?.totalNanoAiu }); break;
        default: if (/^session\.(compaction|warning)|error/.test(event.type)) other.push({ at, type:event.type, text:cut(d, 800), textPreview:cut(formatToolArguments(d), 800) });
      }
    }
    for (const call of llm) { const reason = reasons.get(call.apiCallId); if (reason) Object.assign(call, { thought:reason.text, produced:reason.tools }); }
    return { info, tools:[...tools.values()], llm, turns:[...turns.values()], messages, other };
  }

  /** Eventos completos (sem cortes) de uma sessão que correspondem a uma chamada de ferramenta, requisição ao LLM ou instante. */
  function sessionEvents(text, query) {
    const result = [];
    for (const line of String(text ?? "").split(/\r?\n/)) {
      if (!line.trim()) continue;
      let event; try { event = JSON.parse(line); } catch { continue; }
      const d = event.data ?? {};
      if (query.toolCallId ? d.toolCallId === query.toolCallId
        : query.apiCallId ? (d.apiCallId ?? d.usage?.apiCallId) === query.apiCallId
        : event.timestamp === query.at && (!query.type || event.type === query.type)) result.push(event);
    }
    return result;
  }

  class ReportSource {
    constructor(workspace, sessions = null) { this.workspace = new DirectoryReader(workspace); this.sessions = sessions ? new DirectoryReader(sessions) : null; this.sessionCache = new Map(); }
    async read() {
      const reader = this.workspace, warnings = new Set(), specs = [];
      const journal = await reader.lines(".spec-engine/journal.jsonl", warnings), runs = new Map();
      for (const objective of await reader.directories(".spec-engine/traces", true)) for (const run of await reader.directories(`.spec-engine/traces/${objective}`, true)) {
        const metadata = await reader.json(`.spec-engine/traces/${objective}/${run}/run.json`, true); if (metadata) runs.set(metadata.runId ?? run, metadata);
      }
      for (const id of await reader.directories(".spec-engine/specs")) {
        const base = `.spec-engine/specs/${id}`;
        const spec = { id, state:await reader.json(`${base}/state.json`, true), credits:await reader.lines(`${base}/credits.jsonl`, warnings, true), progress:await reader.lines(`${base}/progress.jsonl`, warnings, true), envelopes:[], verifications:[] };
        spec.state ??= graphSpecState(id, journal, runs, await reader.json(`${base}/graph-completion.json`, true), await reader.json(`${base}/graph-split.json`, true));
        const nodes = graphNodes(id, journal, spec.credits, runs);
        spec.graphAgents = nodes.filter(step => step.agent);
        spec.graphSteps = nodes.filter(step => !step.agent);
        spec.engineEvents = graphEvents(id, journal);
        for (const run of await reader.directories(`${base}/runs`, true)) {
          const envelope = await reader.json(`${base}/runs/${run}/envelope.json`, true); if (envelope) spec.envelopes.push(envelope);
          const path = `${base}/runs/${run}/verification.json`, file = await reader.file(path, true);
          if (file) { const gates = parseJson(await file.text(), path); spec.verifications.push({ run, at:new Date(file.lastModified).toISOString(), gates:gates.map(gate => ({ ...gate, output:String(gate.output ?? "").slice(-4000) })) }); }
        }
        specs.push(spec);
      }
      const sessions = [], rawSessions = new Map();
      if (this.sessions) {
        const ids = new Set(specs.flatMap(spec => [...spec.envelopes.map(envelope => envelope.executionId), ...spec.graphAgents.map(agent => agent.runId)]));
        for (const directory of await this.sessions.directories("")) {
          const yaml = await this.sessions.text(`${directory}/workspace.yaml`, true), cwd = yaml?.match(/^cwd:\s*(.+)$/m)?.[1];
          const execution = cwd?.match(/[\\/]\.spec-engine[\\/]runtime[\\/]([^\\/\r\n"']+)/i)?.[1]?.trim(); if (!execution || !ids.has(execution)) continue;
          const path = `${directory}/events.jsonl`, text = await this.sessions.text(path, true); if (text == null) continue;
          let cached = this.sessionCache.get(directory);
          if (!cached || cached.text !== text) { const sessionWarnings = new Set(), events = parseLines(text, path, sessionWarnings); cached = { text, summary:summarizeSession(events, directory, execution), warnings:[...sessionWarnings] }; this.sessionCache.set(directory, cached); }
          for (const warning of cached.warnings) warnings.add(warning);
          for (const event of cached.summary.other) if (event.type === "tool.arguments.invalid") warnings.add(`${directory}: ${event.text}; conteudo original preservado no detalhe da ferramenta.`);
          sessions.push(cached.summary); rawSessions.set(directory, text);
        }
      }
      const archiveRoot = ".spec-engine/harness-archive", history = await reader.lines(`${archiveRoot}/archive.jsonl`, warnings, true), snapshots = [];
      for (const file of await reader.files(`${archiveRoot}/snapshots`, true)) if (file.endsWith(".json")) snapshots.push(await reader.json(`${archiveRoot}/snapshots/${file}`));
      snapshots.sort((a, b) => String(a.createdAt).localeCompare(String(b.createdAt)));
      const frontier = snapshots.filter(candidate => !snapshots.some(other => other.harnessHash !== candidate.harnessHash && dominates(other, candidate)));
      const manifests = [];
      for (const path of ["orchestrator/manifest.json", "manifest.json", ...(await reader.directories("research", true)).map(project => `research/${project}/orchestrator/manifest.json`)]) {
        const text = await reader.text(path, true); if (text == null) continue;
        const slash = path.lastIndexOf("/"), folder = slash < 0 ? "" : path.slice(0, slash), name = path.slice(slash + 1);
        const fragments = manifestFragments(name, await reader.files(folder, true)), files = [path, ...fragments.map(file => folder ? `${folder}/${file}` : file)];
        try {
          const documents = [{ file:name, value:JSON.parse(text) }];
          for (const fragment of fragments) documents.push({ file:fragment, value:JSON.parse(await reader.text(folder ? `${folder}/${fragment}` : fragment)) });
          const manifest = mergeManifest(documents);
          if (manifest?.graphs || manifest?.roleSets || manifest?.specs?.length) manifests.push({ path, files, manifest });
        }
        catch (error) { warnings.add(`Manifest invalido em ${files.join(", ")}: ${error.message}`); }
      }
      const result = { generatedAt:new Date().toISOString(), journal, specs, sessions, manifests, graphs:summarizeGraph(journal, runs),
        harness:{ active:await reader.json(`${archiveRoot}/active.json`, true), history, snapshots, frontier, rollbacks:await reader.lines(`${archiveRoot}/rollbacks.jsonl`, warnings, true) },
        activity:await this.readActivity(warnings), warnings:[...warnings] };
      // Texto bruto das sessões fica fora da enumeração para o modal recuperar os dados sem cortes sob demanda.
      Object.defineProperty(result, "rawSessions", { value:rawSessions });
      root.SpecReportLatest = result; return result;
    }
    async readActivity(warnings) {
      const reader = this.workspace, events = [], tails = {}, orphans = [], gateLogs = {};
      // O workspace pode ser a raiz do repositório (research/<projeto>/runs) ou o próprio projeto (runs/); os caminhos
      // gravados pelo gate são relativos à raiz do repositório e são traduzidos para o workspace aberto.
      const projects = (await reader.directories("research", true)).map(project => ({ base:`research/${project}/runs`, local:path => path }));
      if (await reader.directory("runs", true)) projects.push({ base:"runs", local:path => String(path).replace(/^research\/[^/]+\//, "") });
      for (const { base, local } of projects) {
        if (!await reader.directory(base, true)) continue;
        const rows = (await reader.lines(`${base}/gate-events.jsonl`, warnings, true)).slice(-5000).map(row => {
          if (!row.event && row.type && row.detail && typeof row.detail === "object") {
            const detail = row.detail, normalized = { ...detail, gateRun:row.gateRun, event:row.type, at:row.timestamp };
            const run = String(row.gateRun ?? "");
            for (const field of ["log", "stepLog", "logDir", "summary"]) {
              const value = normalized[field];
              if (typeof value !== "string" || !/^(?:[a-z]:[\\/]|[\\/])|^\\\\/i.test(value)) continue;
              const path = value.replace(/\\/g, "/"), suffix = `/runs/gates/${run}`, index = path.toLowerCase().lastIndexOf(suffix.toLowerCase()), rest = index < 0 ? null : path.slice(index + suffix.length);
              if (!/^[\w.-]+$/.test(run) || run === "." || run === ".." || rest == null || !/^(?:\/[^/\\]+)?$/.test(rest) || rest === "/." || rest === "/..") {
                warnings.add(`Caminho absoluto de gate nao pode ser associado a ${base}: ${value}`);
                delete normalized[field];
              } else normalized[field] = `${base}/gates/${run}${rest}`;
            }
            if (normalized.event === "step-start") { normalized.name ??= normalized.step; normalized.kind ??= "etapa"; }
            if (normalized.event === "step-end") { normalized.seconds ??= normalized.elapsedSeconds; if (normalized.error && !normalized.errors) normalized.errors = [normalized.error]; }
            return normalized;
          }
          return row;
        });
        const valid = rows.filter(row => {
          if (row.gateRun && row.event && Number.isFinite(Date.parse(row.at))) return true;
          warnings.add(`Evento de gate incompleto em ${base}/gate-events.jsonl; ignorado.`);
          return false;
        });
        const keep = [...new Set(valid.map(row => row.gateRun))].slice(-15), kept = valid.filter(row => keep.includes(row.gateRun)); events.push(...kept);
        const ended = new Set(kept.filter(row => row.event === "step-end").map(row => `${row.gateRun}/${row.step}`));
        for (const row of kept) if (row.event === "step-start" && row.log && (!ended.has(`${row.gateRun}/${row.step}`) || row.gateRun === keep.at(-1))) tails[row.log] = await reader.tail(local(row.log));
        for (const row of kept) if (row.event === "gate-start" && row.logDir) for (const name of await reader.files(local(row.logDir), true))
          if (/\.(log|json)$/i.test(name)) gateLogs[`${row.logDir}/${name}`] = await reader.tail(`${local(row.logDir)}/${name}`, 400000);
        const known = new Set(kept.filter(row => row.key).map(row => `${row.experiment}/${row.key}`));
        for (const row of await reader.lines(`${base}/registry.jsonl`, warnings, true)) known.add(`${row.experiment}/${row.key}`);
        for (const experiment of (await reader.directories(base)).filter(name => name !== "gates")) for (const key of await reader.directories(`${base}/${experiment}`)) {
          if (known.has(`${experiment}/${key}`)) continue;
          const run = `${base}/${experiment}/${key}`; if (await reader.file(`${run}/result.json`, true)) continue;
          const file = await reader.file(`${run}/stdout.log`, true); if (!file || file.lastModified < Date.now() - 2 * 86400000) continue;
          const progress = await reader.json(`${run}/progress.json`, true), tail = await reader.tail(`${run}/stdout.log`);
          orphans.push({ experiment, key, log:`${run}/stdout.log`, start:progress?.startedAtUtc, lastWrite:new Date(file.lastModified).toISOString(), bytes:file.size, writing:null, progress:extractProgress(tail, progress), tail });
        }
      }
      return { events, rest:{ alive:{}, tails, orphans, gateLogs } };
    }
  }

  class ServerReportSource {
    constructor(config, request = globalThis.fetch.bind(globalThis)) { this.config = config; this.request = request; }
    async read() {
      const response = await this.request("/api/snapshot", { cache:"no-store", headers:{ "X-Report-Token":this.config.token }, signal:AbortSignal.timeout(120000) });
      if (!response.ok) throw new Error(`Servidor do relatorio: HTTP ${response.status}. Verifique o terminal e recarregue a pagina.`);
      const snapshot = await response.json();
      const directory = (name, records) => directoryFromFiles(records.map(record => ({ webkitRelativePath:`${name}/${record.path}`, lastModified:record.lastModified, size:new TextEncoder().encode(record.text).length, async text() { return record.text; }, slice(start) { return new Blob([record.text]).slice(start); } })));
      const project = directory("project", snapshot.workspace), sessions = snapshot.sessions.length ? directory("session-state", snapshot.sessions) : null;
      return new ReportSource(project, sessions).read();
    }
  }

  function renderHarnessObservability(data, documentObject = root.document) {
    if (!documentObject || !data) return;
    const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", "\"":"&quot;", "'":"&#39;" })[c]);
    let section = documentObject.querySelector("#harnessObservability");
    if (!section) { section = documentObject.createElement("section"); section.id = "harnessObservability"; section.innerHTML = "<h2>Harness v2: grafo e Pareto</h2><div id=\"harnessGraphBody\"></div><div id=\"harnessArchiveBody\"></div>"; documentObject.querySelector("main")?.appendChild(section); }
    const graphs = (data.graphs ?? []).map(graph => `<div><b>${esc(graph.graph)} · ${esc(graph.specId)}</b> <span class=muted>${esc(graph.terminal?.node ?? "em execução")}</span><div>${graph.nodes.map(node => `<span class=pill>${esc(node.id)} × ${node.visits}${node.branches.length ? ` · ${node.branches.map(branch => `FanOut ${esc(branch.branchId)} ${esc(branch.verdict ?? "")}`).join(", ")}` : ""}</span>`).join(" ")}</div><div class=muted>${graph.transitions.map(edge => `${esc(edge.from)} → ${esc(edge.to)} × ${edge.count}`).join(" · ")}</div>${graph.rejections.length ? `<div class=bad>MiddlewareRejected: ${graph.rejections.map(item => esc(item.stopReason ?? item.outcome ?? item.error ?? item.phase)).join(" · ")}</div>` : ""}</div>`).join("");
    section.querySelector("#harnessGraphBody").innerHTML = graphs || '<span class="muted">Nenhum evento de grafo registrado.</span>';
    const snapshots = data.harness?.snapshots ?? [], frontier = new Set((data.harness?.frontier ?? []).map(item => item.harnessHash));
    section.querySelector("#harnessArchiveBody").innerHTML = snapshots.length ? `<table><thead><tr><th>Versão</th><th>Pass rate</th><th>Créditos</th><th>Tempo</th><th>Retries</th><th>Fronteira</th></tr></thead><tbody>${snapshots.map(item => `<tr><td>${esc(item.harnessHash.slice(0, 12))}</td><td>${((item.metrics?.passRate ?? 0) * 100).toFixed(1)}%</td><td>${item.metrics?.creditsSpent ?? 0}</td><td>${item.metrics?.wallSeconds ?? 0}s</td><td>${item.metrics?.totalRetries ?? 0}</td><td>${frontier.has(item.harnessHash) ? "Pareto" : ""}</td></tr>`).join("")}</tbody></table>` : '<span class="muted">HarnessArchive vazio.</span>';
  }
  if (root.document) {
    const initial = () => renderHarnessObservability(root.SpecReportLatest);
    root.addEventListener?.("load", initial);
    root.setInterval?.(() => renderHarnessObservability(root.SpecReportLatest), 1000);
  }
  const api = { DirectoryReader, ReportSource, ServerReportSource, parseLines, summarizeSession, sessionEvents, summarizeGraph, graphAgents, graphNodes, graphEvents, extractProgress, renderHarnessObservability, directoryFromFiles, formatToolArguments, formatToolResult, manifestFragments, mergeManifest };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else root.SpecReportFiles = api;
})(globalThis);
