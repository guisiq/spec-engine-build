"use strict";

(function (root) {
  const cut = (value, limit) => {
    if (value == null) return null;
    const text = typeof value === "string" ? value : JSON.stringify(value);
    return text.length > limit ? `${text.slice(0, limit)}... [+${text.length - limit} chars]` : text;
  };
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
        if (index === lines.length - 1 && !text.endsWith("\n")) {
          warnings.add(`Linha final incompleta em ${path}; sera relida na proxima atualizacao.`);
        } else {
          throw new Error(`JSONL invalido em ${path}, linha ${index + 1}: ${error.message}`);
        }
      }
    }
    return rows;
  }

  function directoryFromFiles(files) {
    const root = { kind:"directory", name:null, snapshot:true, children:new Map() };
    const missing = () => Object.assign(new Error("Arquivo ou pasta ausente na selecao"), { name:"NotFoundError" });
    const attach = node => {
      node.getDirectoryHandle = async name => {
        const child = node.children.get(name);
        if (child?.kind !== "directory") throw missing();
        return child;
      };
      node.getFileHandle = async name => {
        const child = node.children.get(name);
        if (child?.kind !== "file") throw missing();
        return child;
      };
      node.values = async function* () { yield* node.children.values(); };
      return node;
    };
    attach(root);
    for (const file of files) {
      const parts = file.webkitRelativePath.split("/");
      const folder = parts.shift();
      if (!folder || !parts.length || parts.some(part => !part || part === ".." || part.includes(":")))
        throw new Error("Selecione uma pasta inteira pelo seletor tradicional.");
      if (root.name && root.name !== folder) throw new Error("Selecione apenas uma pasta por vez.");
      root.name = folder;
      const name = parts.pop();
      let node = root;
      for (const part of parts) {
        if (!node.children.has(part))
          node.children.set(part, attach({ kind:"directory", name:part, children:new Map() }));
        node = node.children.get(part);
      }
      node.children.set(name, { kind:"file", name, async getFile() { return file; } });
    }
    if (!root.name) throw new Error("A pasta selecionada esta vazia ou nao tem arquivos acessiveis.");
    return root;
  }

  class DirectoryReader {
    constructor(handle) {
      this.handle = handle;
      this.cache = new Map();
    }
    async directory(path, optional = false) {
      let directory = this.handle;
      const parts = path.split(/[\\/]/).filter(Boolean);
      if (parts.some(part => part === ".." || part.includes(":")))
        throw new Error(`Caminho fora da pasta autorizada: ${path}`);
      try {
        for (const part of parts) directory = await directory.getDirectoryHandle(part);
        return directory;
      } catch (error) {
        if (optional && error.name === "NotFoundError") return null;
        throw new Error(`Nao foi possivel ler a pasta ${path || this.handle.name}: ${error.message}`);
      }
    }
    async directories(path, optional = false) {
      const directory = await this.directory(path, optional), result = [];
      if (directory) {
        for await (const entry of directory.values()) if (entry.kind === "directory") result.push(entry.name);
      }
      return result.sort();
    }
    async file(path, optional = false) {
      const parts = path.split(/[\\/]/), name = parts.pop();
      const directory = await this.directory(parts.join("/"), optional);
      if (!directory) return null;
      if (!name || name.includes(":") || name === "..") throw new Error(`Caminho invalido: ${path}`);
      try { return await (await directory.getFileHandle(name)).getFile(); }
      catch (error) {
        if (optional && error.name === "NotFoundError") return null;
        throw new Error(`Nao foi possivel ler ${path}: ${error.message}`);
      }
    }
    async text(path, optional = false) {
      const file = await this.file(path, optional);
      if (!file) return null;
      const old = this.cache.get(path);
      if (old?.modified === file.lastModified && old.size === file.size) return old.text;
      const text = await file.text();
      this.cache.set(path, { modified:file.lastModified, size:file.size, text });
      return text;
    }
    async json(path, optional = false) {
      const text = await this.text(path, optional);
      return text == null ? null : parseJson(text, path);
    }
    async lines(path, warnings, optional = false) {
      const text = await this.text(path, optional);
      return text == null ? [] : parseLines(text, path, warnings);
    }
    async tail(path) {
      const file = await this.file(path, true);
      if (!file) return null;
      const start = Math.max(0, file.size - 6000);
      const text = await file.slice(start).text();
      return start ? "..." + text.slice(text.indexOf("\n") + 1) : text;
    }
  }

  function summarizeSession(events, sessionId, executionId) {
    const info = { sessionId, executionId }, tools = new Map(), turns = new Map();
    const reasons = new Map(), llm = [], messages = [], other = [];
    for (const event of events) {
      const d = event.data ?? {}, at = event.timestamp;
      const toolArguments = text => {
        try { return JSON.parse(text); }
        catch (error) {
          other.push({ at, type:"tool.arguments.invalid", text:`Argumentos invalidos de ${d.toolCallId}: ${error.message}` });
          return text;
        }
      };
      switch (event.type) {
        case "session.start":
          Object.assign(info, { start:at, model:d.selectedModel, copilotVersion:d.copilotVersion,
            maxAiCredits:d.sessionLimits?.maxAiCredits });
          break;
        case "user.message": messages.push({ at, kind:"user", text:cut(d.content, 6000) ?? "" }); break;
        case "assistant.message":
          if (d.content) messages.push({ at, kind:"assistant", text:cut(d.content, 6000) });
          if (d.apiCallId) reasons.set(d.apiCallId, { text:cut(d.reasoningText, 12000),
            tools:(d.toolRequests ?? []).map(tool => tool.name + (tool.name === "engine_call" ? ":" + tool.arguments?.name : "")) });
          break;
        case "assistant.turn_start": turns.set(String(d.turnId), { id:d.turnId, start:at }); break;
        case "assistant.turn_end":
          if (turns.has(String(d.turnId))) turns.get(String(d.turnId)).end = at;
          break;
        case "tool.execution_start": {
          const args = d.arguments ?? {};
          let innerArgs = args, inner = null;
          if (d.toolName === "engine_call") {
            inner = args.name;
            innerArgs = typeof args.arguments === "string" ? toolArguments(args.arguments) : args.arguments ?? {};
          } else if (d.toolName === "engine_submit" && args.resultJson) {
            const result = toolArguments(args.resultJson);
            innerArgs = typeof result === "string" ? result : { verdict:result.verdict, summary:cut(result.summary, 4000),
              coveredCriteria:result.coveredCriteria, findings:result.findings, handoff:cut(result.handoff, 8000) };
          }
          const target = ["path", "cwd", "workingDirectory", "query", "url"].map(key => innerArgs?.[key] ?? args[key])
            .find(value => value != null);
          const body = ["content", "source", "command", "commandLine", "script", "code"]
            .map(key => innerArgs?.[key] ?? args[key]).find(value => typeof value === "string");
          const tool = { id:d.toolCallId, tool:d.toolName, name:inner ? `engine_call:${inner}` : d.toolName,
            target:cut(target, 300), args:cut(innerArgs, d.toolName === "engine_submit" ? 16000 : 6000), start:at, turn:d.turnId };
          if (body != null) {
            Object.assign(tool, { body:cut(body, 8000), lines:body.split("\n").length, chars:body.length });
            if (innerArgs?.content != null) tool.args = cut({ path:innerArgs.path }, 600);
          }
          tools.set(d.toolCallId, tool);
          break;
        }
        case "tool.execution_complete": {
          const tool = tools.get(d.toolCallId);
          if (!tool) break;
          const result = d.result?.content ?? (d.error ? cut(d.error, 2000) : "");
          const text = typeof result === "string" ? result : JSON.stringify(result);
          Object.assign(tool, { end:at, success:!!d.success, resultChars:text.length, result:cut(text, 2500),
            resultTokens:d.toolTelemetry?.metrics?.result_token_count, contextTokens:d.toolTelemetry?.metrics?.context_current_tokens });
          break;
        }
        case "session.usage_record": {
          const usage = d.usage ?? {};
          llm.push({ at, model:usage.model, ms:usage.duration, ttft:usage.timeToFirstTokenMs,
            input:usage.inputTokens, output:usage.outputTokens, cacheRead:usage.cacheReadTokens, cacheWrite:usage.cacheWriteTokens,
            reasoning:usage.reasoningTokens, initiator:usage.initiator, apiCallId:usage.apiCallId, finish:usage.finishReason,
            effort:usage.reasoningEffort, cost:usage.cost, itl:usage.interTokenLatencyMs, maxPrompt:usage.maxPromptTokens,
            bodyBytes:usage.requestBodyBytes, toolCalls:usage.numToolCalls, toolTokens:usage.toolTokenCount });
          break;
        }
        case "session.shutdown":
          Object.assign(info, { end:at, apiMs:d.accountingSnapshot?.totalApiDurationMs, nanoAiu:d.accountingSnapshot?.totalNanoAiu });
          break;
        default:
          if (/^session\.(compaction|warning)|error/.test(event.type)) other.push({ at, type:event.type, text:cut(d, 800) });
      }
    }
    for (const call of llm) {
      const reason = reasons.get(call.apiCallId);
      if (reason) Object.assign(call, { thought:reason.text, produced:reason.tools });
    }
    return { info, tools:[...tools.values()], llm, turns:[...turns.values()], messages, other };
  }

  class ReportSource {
    constructor(workspace, sessions = null) {
      this.workspace = new DirectoryReader(workspace);
      this.sessions = sessions ? new DirectoryReader(sessions) : null;
      this.sessionCache = new Map();
    }
    async read() {
      const reader = this.workspace, warnings = new Set(), specs = [];
      const journal = await reader.lines(".spec-engine/journal.jsonl", warnings);
      for (const id of await reader.directories(".spec-engine/specs")) {
        const base = `.spec-engine/specs/${id}`;
        const spec = { id, state:await reader.json(`${base}/state.json`, true),
          credits:await reader.lines(`${base}/credits.jsonl`, warnings, true), envelopes:[], verifications:[] };
        for (const run of await reader.directories(`${base}/runs`, true)) {
          const envelope = await reader.json(`${base}/runs/${run}/envelope.json`, true);
          if (envelope) spec.envelopes.push(envelope);
          const path = `${base}/runs/${run}/verification.json`, file = await reader.file(path, true);
          if (file) {
            const gates = parseJson(await file.text(), path);
            spec.verifications.push({ run, at:new Date(file.lastModified).toISOString(),
              gates:gates.map(gate => ({ ...gate, output:String(gate.output ?? "").slice(-4000) })) });
          }
        }
        specs.push(spec);
      }
      const sessions = [];
      if (this.sessions) {
        const ids = new Set(specs.flatMap(spec => spec.envelopes.map(envelope => envelope.executionId)));
        for (const directory of await this.sessions.directories("")) {
          const yaml = await this.sessions.text(`${directory}/workspace.yaml`, true);
          const cwd = yaml?.match(/^cwd:\s*(.+)$/m)?.[1];
          const execution = cwd?.match(/[\\/]\.spec-engine[\\/]runtime[\\/]([^\\/\r\n"']+)/i)?.[1]?.trim();
          if (!execution || !ids.has(execution)) continue;
          const path = `${directory}/events.jsonl`, text = await this.sessions.text(path, true);
          if (text == null) continue;
          let cached = this.sessionCache.get(directory);
          if (!cached || cached.text !== text) {
            const sessionWarnings = new Set();
            const events = parseLines(text, path, sessionWarnings);
            cached = { text, summary:summarizeSession(events, directory, execution), warnings:[...sessionWarnings] };
            this.sessionCache.set(directory, cached);
          }
          for (const warning of cached.warnings) warnings.add(warning);
          const summary = cached.summary;
          for (const event of summary.other) {
            if (event.type === "tool.arguments.invalid") warnings.add(`${directory}: ${event.text}; conteudo original preservado no detalhe da ferramenta.`);
          }
          sessions.push(summary);
        }
      }
      return { generatedAt:new Date().toISOString(), journal, specs, sessions,
        activity:await this.readActivity(warnings), warnings:[...warnings] };
    }
    async readActivity(warnings) {
      const reader = this.workspace, events = [], tails = {}, orphans = [];
      for (const project of await reader.directories("research", true)) {
        const base = `research/${project}/runs`;
        if (!await reader.directory(base, true)) continue;
        const rows = (await reader.lines(`${base}/gate-events.jsonl`, warnings, true)).slice(-5000);
        const keep = [...new Set(rows.map(row => row.gateRun))].slice(-15);
        const kept = rows.filter(row => keep.includes(row.gateRun));
        events.push(...kept);
        const ended = new Set(kept.filter(row => row.event === "step-end").map(row => `${row.gateRun}/${row.step}`));
        for (const row of kept) {
          if (row.event === "step-start" && row.log && (!ended.has(`${row.gateRun}/${row.step}`) || row.gateRun === keep.at(-1)))
            tails[row.log] = await reader.tail(row.log);
        }
        const known = new Set(kept.filter(row => row.key).map(row => `${row.experiment}/${row.key}`));
        for (const row of await reader.lines(`${base}/registry.jsonl`, warnings, true)) known.add(`${row.experiment}/${row.key}`);
        for (const experiment of await reader.directories(base)) {
          for (const key of await reader.directories(`${base}/${experiment}`)) {
            if (known.has(`${experiment}/${key}`)) continue;
            const run = `${base}/${experiment}/${key}`;
            if (await reader.file(`${run}/result.json`, true)) continue;
            const file = await reader.file(`${run}/stdout.log`, true);
            if (!file || file.lastModified < Date.now() - 2 * 86400000) continue;
            const progress = await reader.json(`${run}/progress.json`, true);
            orphans.push({ experiment, key, log:`${run}/stdout.log`, start:progress?.startedAtUtc,
              lastWrite:new Date(file.lastModified).toISOString(), bytes:file.size, writing:null,
              tail:await reader.tail(`${run}/stdout.log`) });
          }
        }
      }
      return { events, rest:{ alive:{}, tails, orphans } };
    }
  }

  class ServerReportSource {
    constructor(config, request = globalThis.fetch.bind(globalThis)) {
      this.config = config;
      this.request = request;
    }
    async read() {
      const response = await this.request("/api/snapshot", {
        cache:"no-store", headers:{ "X-Report-Token":this.config.token }, signal:AbortSignal.timeout(120000)
      });
      if (!response.ok) throw new Error(`Servidor do relatorio: HTTP ${response.status}. Verifique o terminal e recarregue a pagina.`);
      const snapshot = await response.json();
      const directory = (name, records) => directoryFromFiles(records.map(record => ({
        webkitRelativePath:`${name}/${record.path}`, lastModified:record.lastModified,
        size:new TextEncoder().encode(record.text).length,
        async text() { return record.text; },
        slice(start) { return new Blob([record.text]).slice(start); }
      })));
      const project = directory("project", snapshot.workspace);
      const sessions = snapshot.sessions.length ? directory("session-state", snapshot.sessions) : null;
      return new ReportSource(project, sessions).read();
    }
  }

  const api = { DirectoryReader, ReportSource, ServerReportSource, parseLines, summarizeSession, directoryFromFiles };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else root.SpecReportFiles = api;
})(globalThis);
