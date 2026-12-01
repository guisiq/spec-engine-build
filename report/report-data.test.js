"use strict";
const { test } = require("node:test");
const assert = require("node:assert/strict");
const { DirectoryReader, ReportSource, ServerReportSource, parseLines, summarizeSession, summarizeGraph, graphAgents, graphNodes, graphEvents, extractProgress, directoryFromFiles, manifestFragments, mergeManifest } = require("./report-data.js");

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
test("reads standardized gate logs when the workspace is the research project itself", async () => {
  const f = projectFixture(), dir = "research/p/runs/gates/g1"; f.set("runs/gate-events.jsonl", jsonl([{ gateRun:"g1", event:"gate-start", at:"2026-11-03T13:00:00Z", logDir:dir, log:`${dir}/gate.log` }, { gateRun:"g1", step:"001-build", event:"step-start", stepLog:`${dir}/001-build.log`, at:"2026-11-03T13:00:01Z" }]));
  f.set("runs/gates/g1/gate.log", "linha do gate\n"); f.set("runs/gates/g1/001-build.log", "# 001-build build — lib\nok\n"); f.set("runs/gates/g1/summary.json", { gateRun:"g1", status:"ok" });
  const data = await new ReportSource(f.root).read(), logs = data.activity.rest.gateLogs;
  assert.equal(data.activity.events.length, 2); assert.equal(logs[`${dir}/gate.log`], "linha do gate\n"); assert.match(logs[`${dir}/001-build.log`], /ok/); assert.equal(JSON.parse(logs[`${dir}/summary.json`]).status, "ok");
  assert.ok(!data.activity.rest.orphans.some(o => o.experiment === "gates"));
});
test("reads and renders nested gate events with absolute log paths", async () => {
  const f = projectFixture(), dir = "runs/gates/g1", absolute = "D:\\repo\\research\\project\\runs\\gates\\g1";
  const event = (type, timestamp, detail) => ({ type, timestamp, gateRun:"g1", detail });
  f.set("runs/gate-events.jsonl", jsonl([
    event("gate-start", "2026-11-03T13:00:00Z", { mode:"full", logDir:absolute, log:`${absolute}\\gate.log` }),
    event("step-start", "2026-11-03T13:00:01Z", { step:"build", source:"run", log:`${absolute}\\build.log`, stepLog:`${absolute}\\build.log` }),
    event("step-end", "2026-11-03T13:00:03Z", { step:"build", status:"passed", elapsedSeconds:2 }),
    event("gate-end", "2026-11-03T13:00:04Z", { status:"passed" }),
  ]));
  f.set(`${dir}/gate.log`, "gate ok\n"); f.set(`${dir}/build.log`, "build ok\n");
  f.set(`${dir}/summary.json`, { status:"passed", steps:[{ step:"build", status:"passed", elapsedSeconds:2 }] });
  const data = await new ReportSource(f.root).read();
  assert.equal(data.activity.events[1].name, "build");
  assert.equal(data.activity.events[1].stepLog, `${dir}/build.log`);
  assert.equal(data.activity.rest.gateLogs[`${dir}/build.log`], "build ok\n");
  const page = reportPage(null); page.context.data = data; page.run("renderReport(data)");
  assert.match(page.element("#gateHead").innerHTML, /class="ok">passed/);
  assert.match(page.element("#steps").innerHTML, /build/);
  assert.match(page.element("#steps").innerHTML, /class="ok">passed/);
  assert.doesNotMatch(page.element("#now").innerHTML, /rodando há/);
  page.element("#gateLogBtn").onclick();
  assert.match(page.element("#itemModalBody").innerHTML, /gate ok/);
  assert.match(page.element("#itemModalBody").innerHTML, /2\.0 s/);
});
test("shows a real running nested gate step and rejects unassociated absolute logs", async () => {
  const f = projectFixture(), at = new Date().toISOString();
  f.set("runs/gate-events.jsonl", jsonl([
    { type:"gate-start", gateRun:"g1", timestamp:at, detail:{ logDir:"D:\\outside\\other" } },
    { type:"step-start", gateRun:"g1", timestamp:at, detail:{ step:"experiment" } },
    { type:"broken", gateRun:"g1", detail:{} },
  ]));
  const data = await new ReportSource(f.root).read();
  assert.equal(data.activity.events.length, 2);
  assert.ok(data.warnings.some(w => w.includes("Caminho absoluto")));
  assert.ok(data.warnings.some(w => w.includes("Evento de gate incompleto")));
  const page = reportPage(null); page.context.data = data; page.run("renderReport(data)");
  assert.match(page.element("#now").innerHTML, /experiment/);
  assert.match(page.element("#now").innerHTML, /sem linhas \[PROGRESSO\] ainda/);
});
test("resolves nested gate logs from a repository workspace and preserves failures", async () => {
  const f = projectFixture(), dir = "research/project/runs/gates/g2", absolute = "D:\\repo\\research\\project\\runs\\gates\\g2", at = "2026-11-03T13:00:00Z";
  f.set("research/project/runs/gate-events.jsonl", jsonl([
    { type:"gate-start", gateRun:"g2", timestamp:at, detail:{ logDir:absolute } },
    { type:"step-start", gateRun:"g2", timestamp:at, detail:{ step:"tests", stepLog:`${absolute}\\tests.log` } },
    { type:"step-end", gateRun:"g2", timestamp:at, detail:{ step:"tests", status:"failed", error:"compilacao falhou" } },
    { type:"gate-end", gateRun:"g2", timestamp:at, detail:{ status:"failed" } },
  ]));
  f.set(`${dir}/tests.log`, "erro\n");
  const data = await new ReportSource(f.root).read();
  assert.equal(data.activity.rest.gateLogs[`${dir}/tests.log`], "erro\n");
  assert.deepEqual(data.activity.events[2].errors, ["compilacao falhou"]);
  const page = reportPage(null); page.context.data = data; page.run("renderReport(data)");
  assert.match(page.element("#steps").innerHTML, /compilacao falhou/);
  assert.match(page.element("#steps").innerHTML, /class="bad">failed/);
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
  const project = projectFixture(), sessions = directoryFixture("session-state"); sessions.set("session/workspace.yaml", "cwd: D:\\repo\\project\\.spec-engine\\runtime\\exec\n"); sessions.set("unrelated/workspace.yaml", "cwd: D:\\repo\\other\\.spec-engine\\runtime\\other\n"); sessions.set("session/events.jsonl", jsonl([{ type:"session.start", timestamp:"2026-11-03T13:00:00Z", data:{ selectedModel:"model" } }, { type:"tool.execution_start", timestamp:"2026-11-03T13:00:01Z", data:{ toolCallId:"tool", toolName:"engine_call", arguments:{ name:"files.read", arguments:'{"path":"file"} trailing' } } }])); const data = await new ReportSource(project.root, sessions.root).read(); assert.equal(data.sessions.length, 1); assert.equal(data.sessions[0].tools[0].args, '{"path":"file"} trailing'); assert.equal(data.sessions[0].other[0].type, "tool.arguments.invalid"); assert.match(data.rawSessions.get("session"), /files\.read/); assert.ok(!Object.keys(data).includes("rawSessions"));
});
test("session summary preserves terminal commands, LLM usage, turns and shutdown", () => {
  const events = [{ type:"assistant.turn_start", timestamp:"start", data:{ turnId:1 } }, { type:"tool.execution_start", timestamp:"start", data:{ toolName:"powershell", toolCallId:"tool", arguments:{ command:"dotnet test" } } }, { type:"assistant.message", timestamp:"message", data:{ content:"done", apiCallId:"api", reasoningText:"summary", toolRequests:[{ name:"powershell" }] } }, { type:"session.usage_record", timestamp:"usage", data:{ usage:{ apiCallId:"api", duration:2000, inputTokens:50, outputTokens:10 } } }, { type:"assistant.turn_end", timestamp:"end", data:{ turnId:1 } }, { type:"session.shutdown", timestamp:"end", data:{ accountingSnapshot:{ totalApiDurationMs:2000 } } }]; const summary = summarizeSession(events, "session", "exec"); assert.equal(summary.tools[0].body, "dotnet test"); assert.equal(summary.llm[0].thought, "summary"); assert.equal(summary.turns[0].end, "end"); assert.equal(summary.info.end, "end");
});

test("formats double-encoded and truncated tool results without changing literal backslash-n", () => {
  const tree = "src/\n  A.cs\n  literal\\n.txt\n" + "  other.cs\n".repeat(500);
  const listing = { path:"src", index:"git", truncated:false, tree };
  const wrap = value => JSON.stringify(JSON.stringify(value));
  const calls = [
    { id:"list", args:{ path:"src" }, result:wrap(listing) },
    { id:"read", args:{ path:"A.cs" }, result:wrap({ path:"A.cs", content:"primeira\r\nsegunda\\n literal\n" + "texto\n".repeat(1000) }) },
    { id:"other", args:{ message:"um\ndois", literal:"\\n", long:"linha\n".repeat(1500) }, result:wrap({ details:[{ message:"um\ndois\\n literal" }] }) },
    { id:"single", args:{}, result:JSON.stringify({ content:"simples\nlinha" }) },
    { id:"plain", args:{}, result:"linha um\nlinha dois\\n literal" },
  ];
  const events = calls.flatMap(call => [
    { type:"tool.execution_start", data:{ toolCallId:call.id, toolName:call.id, arguments:call.args } },
    { type:"tool.execution_complete", data:{ toolCallId:call.id, success:true, result:{ content:call.result } } },
  ]);
  const [list, read, other, single, plain] = summarizeSession(events, "session", "exec").tools;
  assert.ok(list.resultChars > 2500);
  assert.ok(list.result.startsWith(calls[0].result.slice(0, 100)));
  assert.match(list.resultPreview, /"index": "git"/);
  assert.ok(list.resultPreview.includes("src/\n  A.cs\n  literal\\n.txt\n"));
  assert.match(list.resultPreview, /\[\+\d+ chars\]$/);
  assert.ok(read.resultPreview.startsWith("primeira\r\nsegunda\\n literal\n"));
  assert.match(read.resultPreview, /\[\+\d+ chars\]$/);
  assert.ok(other.resultPreview.includes("um\ndois\\\\n literal"));
  assert.ok(other.argsPreview.includes("um\ndois"));
  assert.ok(other.argsPreview.includes('"literal": "\\\\n"'));
  assert.match(other.argsPreview, /\[\+\d+ chars\]$/);
  assert.equal(single.resultPreview, "simples\nlinha");
  assert.equal(plain.resultPreview, "linha um\nlinha dois\\n literal");
});

test("formats long error and session event previews before truncation", () => {
  const events = [
    { type:"tool.execution_start", data:{ toolCallId:"failed", toolName:"example", arguments:{} } },
    { type:"tool.execution_complete", data:{ toolCallId:"failed", success:false, error:{ message:"falha\nlinha\\n literal\n" + "x".repeat(3000) } } },
    { type:"session.error", data:{ message:"aviso\nlinha\\n literal\n" + "x".repeat(1000) } },
  ];
  const summary = summarizeSession(events, "session", "exec"), result = summary.tools[0], event = summary.other[0];
  assert.ok(result.resultPreview.includes("falha\nlinha\\\\n literal\n"));
  assert.match(result.resultPreview, /\[\+\d+ chars\]$/);
  assert.match(result.result, /\[\+\d+ chars\]$/);
  assert.ok(event.textPreview.includes("aviso\nlinha\\\\n literal\n"));
  assert.match(event.textPreview, /\[\+\d+ chars\]$/);
});

function reportPage(picker, { view = "conv", agent = "" } = {}) {
  const fs = require("node:fs"), vm = require("node:vm"), path = require("node:path"), html = fs.readFileSync(path.join(__dirname, "index.html"), "utf8"), elements = new Map();
  const element = selector => { if (!elements.has(selector)) elements.set(selector, { id:selector.replace(/^#/, ""), hidden:false, textContent:"", innerHTML:"", disabled:false, classes:new Set(), get classList() { const c = this.classes; return { remove:x => c.delete(x), toggle:x => c.has(x) ? (c.delete(x), false) : (c.add(x), true) }; }, insertAdjacentHTML(_, html) { this.innerHTML += html; }, showModal() { this.open = true; }, addEventListener() {}, setAttribute() {}, querySelectorAll() { return []; }, click() { this.clicks = (this.clicks ?? 0) + 1; } }); return elements.get(selector); };
  const context = vm.createContext({ document:{ querySelector:element }, location:{ hash:agent ? `#agent=${agent}` : "" }, sessionStorage:{ getItem:() => null, setItem() {} }, localStorage:{ getItem:key => key === "specReportView" ? view : null, setItem() {} }, console:{ error() {} }, setTimeout, clearTimeout, showDirectoryPicker:picker, SpecReportFiles:{ ...require("./report-data.js") }, URLSearchParams }); context.window = context; for (const match of html.matchAll(/<script>([\s\S]*?)<\/script>/g)) vm.runInContext(match[1], context); return { context, element, run:code => vm.runInContext(code, context) };
}
test("renders readable and escaped tool content in conversation, terminal and table", () => {
  const at = "2026-11-28T13:00:00Z", end = "2026-11-28T13:00:01Z";
  const events = [
    { type:"session.start", timestamp:at, data:{} },
    { type:"tool.execution_start", timestamp:at, data:{ toolCallId:"list", toolName:"engine_call", arguments:{ name:"files.list", arguments:JSON.stringify({ path:".", note:"argumento\n<script>arg</script>" }) } } },
    { type:"tool.execution_complete", timestamp:end, data:{ toolCallId:"list", success:true, result:{ content:JSON.stringify(JSON.stringify({ path:".", tree:"./\n  <script>tree</script>\n  literal\\n.txt\n" + "  entry\n".repeat(500) })) } } },
    { type:"tool.execution_start", timestamp:at, data:{ toolCallId:"cmd", toolName:"powershell", arguments:{ command:"echo first\necho second" } } },
    { type:"tool.execution_complete", timestamp:end, data:{ toolCallId:"cmd", success:true, result:{ content:JSON.stringify(JSON.stringify({ content:"primeira\r\n<script>alert(1)</script>\n\\n literal\n" + "x".repeat(3000) })) } } },
    { type:"session.error", timestamp:end, data:{ message:"aviso\n<script>warning</script>" } },
  ];
  const data = { specs:[{ id:"SPEC", state:{ phase:"Done" }, credits:[], verifications:[], envelopes:[{ executionId:"exec", role:"Tester", model:"m", attempt:1, at }] }], journal:[{ executionId:"exec", kind:"AgentCompleted", at:end, data:{ verdict:"Pass" } }], sessions:[summarizeSession(events, "session", "exec")] };
  for (const view of ["conv", "commands", "table"]) {
    const page = reportPage(null, { view, agent:"exec" }); page.context.data = data; page.run("renderReport(data)");
    const html = page.element(view === "table" ? "#calls" : `#${view}`).innerHTML;
    assert.ok(html.includes("primeira\r\n&lt;script&gt;alert(1)&lt;/script&gt;\n\\n literal\n"), view);
    assert.ok(!html.includes("<script>alert(1)</script>"), view);
    assert.ok(html.includes('tabindex="0" role="region" aria-label="Resultado da ferramenta"'), view);
    if (view !== "commands") {
      assert.ok(html.includes("./\n  &lt;script&gt;tree&lt;/script&gt;\n  literal\\n.txt\n"), view);
      assert.ok(html.includes("argumento\n&lt;script&gt;arg&lt;/script&gt;"), view);
      assert.ok(html.includes("aviso\n&lt;script&gt;warning&lt;/script&gt;"), view);
    }
  }
});
test("timeline separates tool categories and modal expands full untruncated session data", () => {
  const at = "2026-11-28T13:00:00Z", mid = "2026-11-28T13:00:01Z", end = "2026-11-28T13:00:02Z", big = "linha completa\n" + "y".repeat(5000) + "FIM";
  const events = [
    { type:"session.start", timestamp:at, data:{} },
    { type:"tool.execution_start", timestamp:at, data:{ toolCallId:"r", toolName:"files_read", arguments:{ path:"src/a.cs" } } },
    { type:"tool.execution_complete", timestamp:mid, data:{ toolCallId:"r", success:true, result:{ content:big } } },
    { type:"tool.execution_start", timestamp:mid, data:{ toolCallId:"l", toolName:"files_list", arguments:{ path:"." } } },
    { type:"tool.execution_complete", timestamp:end, data:{ toolCallId:"l", success:true, result:{ content:"[]" } } },
  ];
  const raw = events.map(e => JSON.stringify(e)).join("\n");
  assert.deepEqual(require("./report-data.js").sessionEvents(raw, { toolCallId:"r" }).map(e => e.type), ["tool.execution_start", "tool.execution_complete"]);
  const data = { specs:[{ id:"SPEC", state:{ phase:"Done" }, credits:[], verifications:[], envelopes:[{ executionId:"exec", role:"Tester", model:"m", attempt:1, at }] }], journal:[{ executionId:"exec", kind:"AgentCompleted", at:end, data:{ verdict:"Pass" } }], sessions:[summarizeSession(events, "session", "exec")] };
  Object.defineProperty(data, "rawSessions", { value:new Map([["session", raw]]) });
  const page = reportPage(null, { view:"timeline", agent:"exec" }); page.context.data = data; page.run("renderReport(data)");
  const html = page.element("#timeline").innerHTML;
  assert.match(html, /class="wfrow Read" data-i="0"[\s\S]*Leu[\s\S]*class="wfrow List" data-i="1"[\s\S]*Listou/);
  page.element("#timeline").onclick({ target:{ closest:() => ({ dataset:{ i:"0" } }) } });
  assert.ok(page.element("#itemModal").open);
  assert.ok(!page.element("#itemModalBody").innerHTML.includes("FIM"));
  assert.match(page.element("#itemModalBody").innerHTML, /cortado no resumo/);
  page.element("#itemModalFull").onclick();
  assert.ok(page.element("#itemModalBody").innerHTML.includes("y".repeat(5000) + "FIM"));
});
test("step table lists gates and engine events and manifest graph overlays live execution", () => {
  const at = n => `2026-11-28T13:00:0${n}Z`, base = { graph:"g", nodePath:"g", depth:0 };
  const journal = [
    { executionId:"r", specId:"S", kind:"NodeEntered", at:at(0), data:{ ...base, node:"impl", type:"Agent", role:"Implementer", visit:1 } },
    { executionId:"r", specId:"S", kind:"NodeCompleted", at:at(2), data:{ ...base, node:"impl", verdict:"Pass" } },
    { executionId:"r", specId:"S", kind:"EdgeTaken", at:at(2), data:{ ...base, from:"impl", to:"gate" } },
    { executionId:"r", specId:"S", kind:"NodeEntered", at:at(2), data:{ ...base, node:"gate", type:"Gate", visit:1 } },
    { executionId:"r", specId:"S", kind:"NodeCompleted", at:at(7), data:{ ...base, node:"gate", verdict:"Pass", gateOk:true, exitCode:0, result:{ type:"Gate", gateOk:true, commands:[{ id:"build", exitCode:0, timedOut:false, output:"saida <b>do gate</b>" }] } } },
    { executionId:"r", specId:"S", kind:"EdgeTaken", at:at(7), data:{ ...base, from:"gate", to:"done" } },
    { executionId:"r", specId:"S", kind:"CommitIntent", at:at(7), data:{ paths:["a.cs"] } },
    { executionId:"r", specId:"S", kind:"CommitCompleted", at:at(8), data:{ commit:"abcdef1234567", paths:["a.cs"] } },
    { executionId:"r", specId:"S", kind:"MiddlewareRejected", at:at(8), data:{ node:"impl", phase:"tool", error:"ignorado" } },
  ];
  const nodes = graphNodes("S", journal, [], new Map());
  assert.deepEqual(nodes.map(n => [n.node, n.agent]), [["impl", true], ["gate", false]]);
  assert.equal(nodes[1].result.commands[0].id, "build");
  assert.deepEqual(graphEvents("S", journal).map(e => e.kind), ["CommitIntent", "CommitCompleted"]);
  const manifest = { specs:[{ id:"S" }], verification:[{ id:"build", fileName:"dotnet", arguments:["build"] }],
    roleSets:[{ id:"rs", roles:[{ id:"Implementer", model:"m1", maxAiCredits:5, allowedTools:["files.read"] }] }],
    graphs:[{ id:"g", roleSet:"rs", entryNode:"impl", terminalNodes:["done"], nodes:[{ id:"impl", type:"Agent", role:"Implementer", maxCalls:3 }, { id:"gate", type:"Gate", verifyIds:["build"] }, { id:"done", type:"Decision" }],
      edges:[{ from:"impl", to:"gate", priority:10 }, { from:"gate", to:"done", priority:10, guard:{ gateOk:true } }, { from:"gate", to:"impl", priority:5, guard:{ gateOk:false } }] }] };
  const data = { specs:[{ id:"S", state:{ phase:"Done" }, credits:[], verifications:[], envelopes:[], graphAgents:nodes.filter(n => n.agent), graphSteps:nodes.filter(n => !n.agent), engineEvents:graphEvents("S", journal) }],
    journal, graphs:summarizeGraph(journal), manifests:[{ path:"orchestrator/manifest.json", manifest }] };
  const page = reportPage(null); page.context.data = data; page.run("renderReport(data)");
  const rows = page.element("#agents").innerHTML;
  assert.match(rows, /stepk gate">Gate<\/span> gate/);
  assert.match(rows, /class="ok">build<\/span>/);
  assert.match(rows, /Commit[\s\S]*abcdef1234/);
  assert.ok(!rows.includes("ignorado"));
  assert.match(page.element("#specs").innerHTML, /2\.0 s<\/td><td class="num ">5\.0 s/);
  const svg = page.element("#manifestGraphView").innerHTML;
  assert.match(svg, /class="node Agent[^"]*" data-id="impl"/);
  assert.match(svg, /class="edge loop[^"]*" data-from="gate" data-to="impl"/);
  assert.match(svg, /class="edge pass used" data-from="gate" data-to="done"/);
  assert.match(svg, />×1</);
  assert.equal(page.element("#manifestSection").hidden, false);
  page.element("#manifestGraphView").onclick({ target:{ closest:() => ({ dataset:{ id:"gate" } }) } });
  assert.ok(page.element("#itemModal").open);
  assert.match(page.element("#itemModalBody").innerHTML, /dotnet build/);
});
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

test("formatToolResult decodes truncated SDK previews without touching shell paths", () => {
  const { formatToolResult } = require("./report-data.js");
  const inner = JSON.stringify({ path:"runs", tree:"runs/\n  cache/\n    a.dataset  [evidence, 1 KB]\n" }, null, 2).replace(/\n/g, "\r\n");
  const preview = `Output too large to read at once (20.4 KB). Saved to: C:\\Users\\x\\out.txt\n\nPreview (first 500 chars):\n${JSON.stringify(inner).slice(0, 80)}`;
  const shown = formatToolResult(preview);
  assert.match(shown, /Saved to: C:\\Users\\x\\out\.txt/);
  assert.match(shown, /"path": "runs",\n/);
  assert.doesNotMatch(shown, /\\[nr]/);
  const shell = "[EXECUTANDO] exp c8\r\nlog: D:\\repo\\runs\\new";
  assert.equal(formatToolResult(shell), shell);
});

test("checkGateEvents valida pares start/end, cache e coerencia de status", () => {
  const { checkGateEvents } = require("./check-gate-events.js");
  const at = "2026-11-28T22:00:00.000Z", run = "20261128T220000Z-1-full", jsonl = rows => rows.map(row => JSON.stringify({ gateRun:run, at, ...row })).join("\n") + "\n";
  const valid = [{ event:"gate-start", pid:1, mode:"full", args:[] },
    { event:"step-start", step:"001-experiment", kind:"experiment", name:"exp", source:"cache", log:"research/p/runs/exp/k/stdout.log" },
    { event:"step-end", step:"001-experiment", status:"cache", seconds:0 },
    { event:"gate-end", status:"pausado", exitCode:3, seconds:1 }];
  assert.deepEqual(checkGateEvents(jsonl(valid)), { ok:true, errors:[], warnings:[], gateRuns:1 });
  const broken = checkGateEvents(jsonl([valid[0], valid[1], { ...valid[3], status:"ok" }]));
  assert.equal(broken.ok, false);
  assert.ok(broken.errors.some(error => error.includes("sem step-end")) && broken.errors.some(error => error.includes("incoerente")));
  assert.deepEqual(checkGateEvents(jsonl(valid.slice(0, 2))).warnings.length, 1);
  assert.equal(checkGateEvents(jsonl(valid.slice(0, 2)), { strict:true }).ok, false);
});
test("merges manifest fragments named by prefix or suffix with ManifestSources rules", () => {
  const files = ["manifest.json", "manifest.specs.json", "roles.manifest.json", "manifest-old.json", "outro.json", "manifest.prompts.txt"];
  assert.deepEqual(manifestFragments("manifest.json", files), ["manifest.specs.json", "roles.manifest.json"]);
  const merged = mergeManifest([
    { file:"manifest.json", value:{ workspace:"..", specs:[{ id:"001" }], execution:{ mode:"Graph" } } },
    { file:"manifest.specs.json", value:{ $comment:"x", specs:[{ id:"002" }], execution:{ defaultGraph:"g" } } },
    { file:"roles.manifest.json", value:{ prompts:{ passRule:["a", "b"] } } }]);
  assert.deepEqual(merged.specs.map(s => s.id), ["001", "002"]);
  assert.deepEqual(merged.execution, { mode:"Graph", defaultGraph:"g" });
  assert.equal(merged.$comment, undefined);
  assert.throws(() => mergeManifest([{ file:"a", value:{ specs:[{ id:"1" }] } }, { file:"b", value:{ specs:[{ id:"1" }] } }]), /repete o id '1'/);
  assert.throws(() => mergeManifest([{ file:"a", value:{ workspace:"." } }, { file:"b", value:{ workspace:".." } }]), /já foi definido/);
});