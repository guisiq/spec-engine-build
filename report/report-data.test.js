"use strict";
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { DirectoryReader, ReportSource, ServerReportSource, parseLines, summarizeSession, summarizeGraph, graphAgents, extractProgress, directoryFromFiles } = require("./report-data.js");

function directoryFixture(name = "project") {
  const files = new Map(), directories = new Set([""]), reads = new Map();
  const missing = () => Object.assign(new Error("not found"), { name:"NotFoundError" });
  const handle = path => ({ kind:"directory", name:path.split("/").at(-1) || name,
    async getDirectoryHandle(child) { const target = [path, child].filter(Boolean).join("/"); if (!directories.has(target)) throw missing(); return handle(target); },
    async getFileHandle(child) { const target = [path, child].filter(Boolean).join("/"); if (!files.has(target)) throw missing(); return { async getFile() { const entry = files.get(target), blob = new Blob([entry.text]); return { size:blob.size, lastModified:entry.modified, async text() { reads.set(target, (reads.get(target) ?? 0) + 1); return entry.text; }, slice:start => blob.slice(start) }; } }; },
    async *values() { const prefix = path ? path + "/" : ""; for (const directory of directories) if (directory.startsWith(prefix) && directory !== path && !directory.slice(prefix.length).includes("/")) yield handle(directory); for (const file of files.keys()) if (file.startsWith(prefix) && !file.slice(prefix.length).includes("/")) yield { kind:"file", name:file.slice(prefix.length) }; }
  });
  return { root:handle(""), files, reads,
    set(path, value, modified = Date.now()) { const parts = path.split("/"); for (let i = 1; i < parts.length; i++) directories.add(parts.slice(0, i).join("/")); files.set(path, { text:typeof value === "string" ? value : JSON.stringify(value), modified }); }
  };
}
const jsonl = rows => rows.map(row => JSON.stringify(row)).join("\n") + "\n";
function projectFixture() {
  const f = directoryFixture();
  f.set(".spec-engine/journal.jsonl", jsonl([{ executionId:"exec", at:"2026-11-03T13:51:27Z", kind:"ToolIntent", data:{ callId:"call", name:"files.read" } }]));
  f.set(".spec-engine/specs/SPEC/state.json", { phase:"Implementing", attempts:1 });
  f.set(".spec-engine/specs/SPEC/credits.jsonl", jsonl([{ executionId:"exec", charged:2 }]));
  f.set(".spec-engine/specs/SPEC/runs/exec/envelope.json", { executionId:"exec", role:"Repairer", at:"2026-11-03T13:51:27Z", attempt:1 });
  f.set(".spec-engine/specs/SPEC/runs/verify/verification.json", [{ id:"research", exitCode:0, output:"x".repeat(5000) }]);
  return f;
}

test("reads raw project files and observes new agent completion without rebuilding", async () => {
  const f = projectFixture(), source = new ReportSource(f.root), before = await source.read();
  assert.equal(before.specs[0].envelopes[0].executionId, "exec"); assert.equal(before.specs[0].credits[0].charged, 2); assert.equal(before.specs[0].verifications[0].gates[0].output.length, 4000);
  f.set(".spec-engine/journal.jsonl", jsonl([...before.journal, { executionId:"exec", kind:"AgentCompleted", at:"2026-11-03T14:03:52Z", data:{ verdict:"Pass" } }]));
  assert.equal((await source.read()).journal.at(-1).data.verdict, "Pass"); assert.equal(before.journal.length, 1);
});
test("caches unchanged text but reads changed file metadata and contents", async () => {
  const f = directoryFixture(); f.set("file.json", { value:1 }, 1); const reader = new DirectoryReader(f.root); await reader.json("file.json"); await reader.json("file.json"); assert.equal(f.reads.get("file.json"), 1); f.set("file.json", { value:2 }, 2); assert.deepEqual(await reader.json("file.json"), { value:2 }); assert.equal(f.reads.get("file.json"), 2);
});
test("only tolerates an incomplete final JSONL line and reports its omission", () => {
  const warnings = new Set(); assert.deepEqual(parseLines('\uFEFF{"a":1}\n{"a":', "journal", warnings), [{ a:1 }]); assert.equal(warnings.size, 1); assert.throws(() => parseLines('{"a":1}\nbroken\n', "journal", warnings), /linha 2/); assert.throws(() => parseLines('broken\n{"a":2}', "journal", warnings), /linha 1/);
});
test("rejects unauthorized traversal, missing required files, malformed JSON and denied permissions", async () => {
  const f = directoryFixture(), reader = new DirectoryReader(f.root); await assert.rejects(reader.text("../private/file"), /fora da pasta/); await assert.rejects(reader.text("C:\\private\\file"), /fora da pasta/); await assert.rejects(reader.text("missing"), /Nao foi possivel/); assert.equal(await reader.text("missing", true), null); f.set("bad.json", "{"); await assert.rejects(reader.json("bad.json"), /JSON invalido/); const denied = new DirectoryReader({ async getDirectoryHandle() { throw Object.assign(new Error("permission denied"), { name:"NotAllowedError" }); } }); await assert.rejects(denied.directory("private", true), /permission denied/);
});
test("reads gate events, tails, heartbeat and progress directly", async () => {
  const f = projectFixture(), log = "research/project/runs/exp/key/stdout.log"; f.set("research/project/runs/gate-events.jsonl", jsonl([{ gateRun:"gate", event:"gate-start", at:"2026-11-03T13:00:00Z", pid:123 }, { gateRun:"gate", step:"step", event:"step-start", log, name:"experiment", kind:"experiment", at:"2026-11-03T13:00:01Z" }])); f.set(log, "old\n" + "line\n".repeat(1500)); f.set("research/project/runs/registry.jsonl", jsonl([{ experiment:"exp", key:"key" }])); f.set("research/project/runs/orphan/key/stdout.log", "[PROGRESSO] 3/10\n"); f.set("research/project/runs/orphan/key/progress.json", { startedAtUtc:"2026-11-03T13:00:00Z", phase:"treino", heartbeatAtUtc:"2026-11-03T13:02:00Z", etaUtc:"2026-11-03T13:10:00Z" }); const data = await new ReportSource(f.root).read(); assert.equal(data.activity.events.length, 2); assert.ok(data.activity.rest.tails[log].startsWith("...")); assert.deepEqual(data.activity.rest.orphans[0].progress, { startedAtUtc:"2026-11-03T13:00:00Z", phase:"treino", heartbeatAtUtc:"2026-11-03T13:02:00Z", etaUtc:"2026-11-03T13:10:00Z", done:3, total:10, heartbeat:"2026-11-03T13:02:00Z", eta:"2026-11-03T13:10:00Z" });
});
test("summarizes graph visits, edges, FanOut/FanIn and MiddlewareRejected", () => {
  const graph = summarizeGraph([{ specId:"S", kind:"NodeEntered", data:{ graph:"g", node:"fan", visit:2, nodePath:"root" } }, { specId:"S", kind:"NodeCompleted", data:{ graph:"g", node:"fan", nodePath:"root", result:{ type:"FanOut", branchResults:[{ branchId:"a", result:{ terminalNode:"done", visitedNodes:["x"], nodeResults:[{ verdict:"Pass" }] } }] } } }, { specId:"S", kind:"EdgeTaken", data:{ graph:"g", nodePath:"root", from:"fan", to:"join" } }, { specId:"S", kind:"MiddlewareRejected", data:{ graph:"g", nodePath:"root", node:"join", phase:"before", stopReason:"InsufficientCredits" } }])[0]; assert.equal(graph.nodes[0].visits, 2); assert.equal(graph.transitions[0].count, 1); assert.equal(graph.nodes[0].branches[0].branchId, "a"); assert.equal(graph.rejections[0].stopReason, "InsufficientCredits");
});
test("derives Graph mode phases from journal, trace run state and completion proofs", async () => {
  const f = directoryFixture(), entered = (spec, run, node, at) => ({ executionId:run, specId:spec, kind:"NodeEntered", at, data:{ graph:"g", node, visit:1, nodePath:"g", depth:0 } });
  f.set(".spec-engine/journal.jsonl", jsonl([
    entered("RUN", "old", "architect", "2026-11-28T16:32:25.3812689+00:00"),
    { executionId:"old", specId:"RUN", kind:"MiddlewareRejected", at:"2026-11-28T16:38:05Z", data:{ graph:"g", node:"implement", nodePath:"g", phase:"before", error:"Arvore suja" } },
    entered("RUN", "new", "implement", "2026-11-28T16:52:21Z"),
    { executionId:"new", specId:"RUN", kind:"MiddlewareRejected", at:"2026-11-28T16:52:40Z", data:{ graph:"g", node:"implement", nodePath:"g", phase:"tool", error:"missing file" } },
    entered("FAIL", "fail", "implement", "2026-11-28T16:00:00Z"),
    entered("DONE", "done", "verify", "2026-11-28T15:00:00Z"),
    entered("PARENT", "parent", "analyze", "2026-11-28T14:00:00Z")]));
  f.set(".spec-engine/traces/obj/old/run.json", { runId:"old", state:"Falhou" });
  f.set(".spec-engine/traces/obj/fail/run.json", { runId:"fail", state:"Falhou", finishedAt:"2026-11-28T16:05:00Z" });
  for (const id of ["RUN", "FAIL", "DONE", "PARENT", "PENDING"]) f.set(`.spec-engine/specs/${id}/credits.jsonl`, "");
  f.set(".spec-engine/specs/DONE/graph-completion.json", { specId:"DONE", graphId:"g", at:"2026-11-28T15:10:00Z" });
  f.set(".spec-engine/specs/PARENT/graph-split.json", { proposal:{ parent:"PARENT", subspecs:[{ id:"PARENT-A" }] }, at:"2026-11-28T14:05:00Z" });
  const data = await new ReportSource(f.root).read(), phase = id => data.specs.find(spec => spec.id === id).state;
  assert.deepEqual([phase("RUN").phase, phase("RUN").attempts, phase("RUN").node], ["Running", 2, "implement"]);
  assert.match(phase("FAIL").message, /falhou no nó implement/); assert.equal(phase("FAIL").phase, "Blocked");
  assert.equal(phase("DONE").phase, "Done"); assert.equal(phase("PARENT").phase, "AwaitingSubspecs"); assert.equal(phase("PENDING"), null);
  assert.equal(data.graphs.find(graph => graph.specId === "RUN").terminal, null); assert.equal(data.graphs.find(graph => graph.specId === "FAIL").terminal.node, "Falhou");
});
test("rebuilds Graph agent executions from legacy and enriched journal events", () => {
  const ev = (executionId, kind, at, data) => ({ executionId, specId:"S", kind, at, data:{ graph:"g", nodePath:"", ...data } });
  const journal = [
    ev("r1", "NodeEntered", "2026-11-28T13:00:00-03:00", { node:"architect", visit:1 }),
    ev("r1", "ToolIntent", "2026-11-28T13:01:00-03:00", { role:"Architect", callId:"c1" }),
    ev("r1", "NodeCompleted", "2026-11-28T13:05:00-03:00", { node:"architect", verdict:"Pass", result:{ type:"Agent" }, input:{ coveredCriteria:"[\r\n \"A1\"\r\n]", summary:"plano" } }),
    ev("r1", "NodeEntered", "2026-11-28T13:05:01-03:00", { node:"gate", visit:1 }),
    ev("r1", "NodeCompleted", "2026-11-28T13:06:00-03:00", { node:"gate", verdict:"Pass", result:{ type:"Gate" } }),
    ev("r1", "NodeEntered", "2026-11-28T13:06:01-03:00", { node:"architect", visit:2 }),
    ev("r1", "MiddlewareRejected", "2026-11-28T13:06:01-03:00", { node:"architect", phase:"before", error:"Arvore suja" }),
    ev("r2", "NodeEntered", "2026-11-28T14:00:00-03:00", { node:"implement", visit:1, type:"Agent", role:"Implementer" }),
    ev("r2", "AgentInvoked", "2026-11-28T14:00:01-03:00", { node:"implement", agentId:"A2", role:"Implementer", model:"m2", maxAiCredits:20 }),
    ev("r2", "NodeCompleted", "2026-11-28T14:10:00-03:00", { node:"implement", verdict:"Pass", result:{ type:"Agent" } }),
    ev("r2", "NodeEntered", "2026-11-28T14:10:01-03:00", { node:"repair", visit:1, type:"Agent", role:"Implementer" }),
    ev("r2", "MiddlewareRejected", "2026-11-28T14:10:02-03:00", { node:"repair", phase:"before", error:"Arvore suja" }),
    ev("r2", "NodeEntered", "2026-11-28T14:11:00-03:00", { node:"review", visit:2, type:"Agent", role:"Reviewer" }),
  ];
  const credits = [{ executionId:"random", role:"Architect", model:"m1", charged:10, at:"2026-11-28T16:04:59.95+00:00" }, { executionId:"A2", role:"Implementer", model:"m2", charged:7, at:"2026-11-28T18:00:00+00:00" }];
  const agents = graphAgents("S", journal, credits, new Map()), byNode = Object.fromEntries(agents.filter(agent => agent.visit === 1 || agent.node === "review").map(agent => [agent.node, agent]));
  assert.deepEqual(agents.map(agent => agent.executionId), ["r1:architect#1", "r1:architect#2", "r2:implement#1", "r2:repair#1", "r2:review#2"]);
  assert.deepEqual([agents[1].role, agents[1].verdict, agents[1].credit], ["Architect", "Bloqueado antes de iniciar", undefined]);
  assert.deepEqual([byNode.architect.role, byNode.architect.model, byNode.architect.credit.charged, byNode.architect.callIds, byNode.architect.coveredCriteria, byNode.architect.attempt, byNode.architect.finished], ["Architect", "m1", 10, ["c1"], ["A1"], 1, true]);
  assert.deepEqual([byNode.implement.credit.executionId, byNode.implement.maxAiCredits, byNode.implement.attempt], ["A2", 20, 2]);
  assert.deepEqual([byNode.repair.verdict, byNode.repair.error, byNode.repair.credit], ["Bloqueado antes de iniciar", "Arvore suja", undefined]);
  assert.deepEqual([byNode.review.executionId, byNode.review.end, byNode.review.finished], ["r2:review#2", null, false]);
  assert.equal(graphAgents("S", journal, credits, new Map([["r2", {}]])).find(agent => agent.node === "review").finished, true);
});
test("extracts progress and HarnessArchive Pareto frontier", async () => {
  assert.equal(extractProgress("x\n[PROGRESSO] 7/9", { phase:"gate" }).done, 7); const f = projectFixture(); const metricsA = { passRate:0.8, creditsSpent:10, totalRetries:1, wallSeconds:10, gateFailures:0 }, metricsB = { passRate:0.9, creditsSpent:5, totalRetries:0, wallSeconds:5, gateFailures:0 }; f.set(".spec-engine/harness-archive/snapshots/aaa.json", { harnessHash:"aaa", metrics:metricsA, createdAt:"1" }); f.set(".spec-engine/harness-archive/snapshots/bbb.json", { harnessHash:"bbb", metrics:metricsB, createdAt:"2" }); const data = await new ReportSource(f.root).read(); assert.equal(data.harness.snapshots.length, 2); assert.deepEqual(data.harness.frontier.map(x => x.harnessHash), ["bbb"]);
});
test("optional sessions enrich only matching executions and preserve malformed arguments", async () => {
  const project = projectFixture(), sessions = directoryFixture("session-state"); sessions.set("session/workspace.yaml", "cwd: D:\\repo\\project\\.spec-engine\\runtime\\exec\n"); sessions.set("unrelated/workspace.yaml", "cwd: D:\\repo\\other\\.spec-engine\\runtime\\other\n"); sessions.set("session/events.jsonl", jsonl([{ type:"session.start", timestamp:"2026-11-03T13:00:00Z", data:{ selectedModel:"model" } }, { type:"tool.execution_start", timestamp:"2026-11-03T13:00:01Z", data:{ toolCallId:"tool", toolName:"engine_call", arguments:{ name:"files.read", arguments:'{"path":"file"} trailing' } } }])); const data = await new ReportSource(project.root, sessions.root).read(); assert.equal(data.sessions.length, 1); assert.equal(data.sessions[0].tools[0].args, '{"path":"file"} trailing'); assert.equal(data.sessions[0].other[0].type, "tool.arguments.invalid");
});
test("session summary preserves terminal commands, LLM usage, turns and shutdown", () => {
  const events = [{ type:"assistant.turn_start", timestamp:"start", data:{ turnId:1 } }, { type:"tool.execution_start", timestamp:"start", data:{ toolName:"powershell", toolCallId:"tool", arguments:{ command:"dotnet test" } } }, { type:"assistant.message", timestamp:"message", data:{ content:"done", apiCallId:"api", reasoningText:"summary", toolRequests:[{ name:"powershell" }] } }, { type:"session.usage_record", timestamp:"usage", data:{ usage:{ apiCallId:"api", duration:2000, inputTokens:50, outputTokens:10 } } }, { type:"assistant.turn_end", timestamp:"end", data:{ turnId:1 } }, { type:"session.shutdown", timestamp:"end", data:{ accountingSnapshot:{ totalApiDurationMs:2000 } } }]; const summary = summarizeSession(events, "session", "exec"); assert.equal(summary.tools[0].body, "dotnet test"); assert.equal(summary.llm[0].thought, "summary"); assert.equal(summary.turns[0].end, "end"); assert.equal(summary.info.end, "end");
});

function reportPage(picker) {
  const fs = require("node:fs"), vm = require("node:vm"), path = require("node:path"), html = fs.readFileSync(path.join(__dirname, "index.html"), "utf8"), elements = new Map();
  const element = selector => { if (!elements.has(selector)) elements.set(selector, { hidden:false, textContent:"", disabled:false, click() { this.clicks = (this.clicks ?? 0) + 1; } }); return elements.get(selector); };
  const context = vm.createContext({ document:{ querySelector:element }, localStorage:{ getItem:() => null, setItem() {} }, console:{ error() {} }, setTimeout, clearTimeout, showDirectoryPicker:picker, SpecReportFiles:{}, URLSearchParams }); context.window = context; for (const match of html.matchAll(/<script>([\s\S]*?)<\/script>/g)) vm.runInContext(match[1], context); return { context, element, run:code => vm.runInContext(code, context) };
}
test("traditional selector opens file input and handles errors or cancellation", async () => {
  const page = reportPage(() => { throw new Error("native picker must not be used"); }); page.run('chooseDirectory("workspace")'); assert.equal(page.element("#workspaceFiles").clicks, 1); assert.match(page.element("#sourceStatus").textContent, /sem atualização automática/); page.element("#workspaceFiles").oncancel(); assert.match(page.element("#sourceStatus").textContent, /mantidos/); page.context.SpecReportFiles.directoryFromFiles = () => { throw new Error("invalid selection"); }; await page.run('loadFiles("workspace", [1])'); assert.match(page.element("#readError").textContent, /invalid selection/); await page.run('loadFiles("workspace", [])'); assert.match(page.element("#sourceStatus").textContent, /mantidos/);
});
test("traditional files load a complete report and new selection captures new data", async () => {
  const f = projectFixture(), files = () => [...f.files].map(([path, entry]) => { const blob = new Blob([entry.text]); Object.defineProperties(blob, { webkitRelativePath:{ value:`project/${path}` }, lastModified:{ value:entry.modified } }); return blob; }); const handle = directoryFromFiles(files()); assert.equal(handle.snapshot, true); assert.equal((await new ReportSource(handle).read()).specs.length, 1); f.set(".spec-engine/journal.jsonl", jsonl([{ kind:"AgentCompleted" }])); assert.equal((await new ReportSource(directoryFromFiles(files())).read()).journal[0].kind, "AgentCompleted"); assert.throws(() => directoryFromFiles([]), /vazia/); assert.throws(() => directoryFromFiles([{ webkitRelativePath:"project/../secret" }]), /pasta inteira/);
});
test("snapshot refresh requests a new selection and drag and drop uses a live handle", async () => {
  const page = reportPage(() => { throw new Error("picker must not be used"); }); page.run("workspaceHandle = {snapshot:true}; source = {}; auto.checked = true; scheduleRefresh()"); assert.equal(page.run("timer"), null); page.element("#refresh").onclick(); assert.equal(page.element("#workspaceFiles").clicks, 1); page.run("useDirectory = async (handle, kind) => { window.received = {name:handle.name, kind}; }"); let prevented = false; await page.element("#folderDrop").ondrop({ preventDefault() { prevented = true; }, dataTransfer:{ items:[{ kind:"file", getAsFileSystemHandle:async () => ({ kind:"directory", name:"project" }) }] } }); assert.equal(prevented, true); assert.equal(page.context.received.kind, "workspace");
});
test("server source fetches current files with token and rejects HTTP failures", async () => {
  const project = projectFixture(); let calls = 0; const source = new ServerReportSource({ token:"secret" }, async (url, options) => { assert.equal(url, "/api/snapshot"); assert.equal(options.headers["X-Report-Token"], "secret"); calls++; return { ok:true, async json() { return { workspace:[...project.files].map(([path, value]) => ({ path, text:value.text, lastModified:value.modified })), sessions:[] }; } }; }); assert.equal((await source.read()).specs[0].id, "SPEC"); project.set(".spec-engine/journal.jsonl", jsonl([{ kind:"AgentCompleted" }])); assert.equal((await source.read()).journal[0].kind, "AgentCompleted"); assert.equal(calls, 2); await assert.rejects(new ServerReportSource({ token:"secret" }, async () => ({ ok:false, status:403 })).read(), /HTTP 403/);
});
