"use strict";

const { test } = require("node:test");
const assert = require("node:assert/strict");
const { DirectoryReader, ReportSource, ServerReportSource, parseLines, summarizeSession, directoryFromFiles } = require("./report-data.js");

function directoryFixture(name = "project") {
  const files = new Map(), directories = new Set([""]), reads = new Map();
  const notFound = () => Object.assign(new Error("not found"), { name:"NotFoundError" });
  const handle = path => ({
    kind:"directory", name:path.split("/").at(-1) || name,
    async getDirectoryHandle(child) {
      const target = [path, child].filter(Boolean).join("/");
      if (!directories.has(target)) throw notFound();
      return handle(target);
    },
    async getFileHandle(child) {
      const target = [path, child].filter(Boolean).join("/");
      if (!files.has(target)) throw notFound();
      return { async getFile() {
        const entry = files.get(target), blob = new Blob([entry.text]);
        return { size:blob.size, lastModified:entry.modified,
          async text() { reads.set(target, (reads.get(target) ?? 0) + 1); return entry.text; },
          slice:start => blob.slice(start) };
      } };
    },
    async *values() {
      const prefix = path ? path + "/" : "";
      for (const directory of directories) {
        if (directory.startsWith(prefix) && directory !== path && !directory.slice(prefix.length).includes("/")) yield handle(directory);
      }
    }
  });
  return {
    root:handle(""), files, reads,
    set(path, value, modified = Date.now()) {
      const parts = path.split("/");
      for (let index = 1; index < parts.length; index++) directories.add(parts.slice(0, index).join("/"));
      files.set(path, { text:typeof value === "string" ? value : JSON.stringify(value), modified });
    }
  };
}
const jsonl = rows => rows.map(row => JSON.stringify(row)).join("\n") + "\n";
function projectFixture() {
  const fixture = directoryFixture();
  fixture.set(".spec-engine/journal.jsonl", jsonl([
    { executionId:"exec", at:"2026-11-03T13:51:27Z", kind:"ToolIntent", data:{ callId:"call", name:"files.read" } }
  ]));
  fixture.set(".spec-engine/specs/SPEC/state.json", { phase:"Implementing", attempts:1 });
  fixture.set(".spec-engine/specs/SPEC/credits.jsonl", jsonl([{ executionId:"exec", charged:2 }]));
  fixture.set(".spec-engine/specs/SPEC/runs/exec/envelope.json",
    { executionId:"exec", role:"Repairer", at:"2026-11-03T13:51:27Z", attempt:1 });
  fixture.set(".spec-engine/specs/SPEC/runs/verify/verification.json",
    [{ id:"research", exitCode:0, output:"x".repeat(5000) }]);
  return fixture;
}

test("reads raw project files and observes new agent completion without rebuilding", async () => {
  const fixture = projectFixture(), source = new ReportSource(fixture.root);
  const before = await source.read();
  assert.equal(before.specs[0].envelopes[0].executionId, "exec");
  assert.equal(before.specs[0].credits[0].charged, 2);
  assert.equal(before.specs[0].verifications[0].gates[0].output.length, 4000);
  assert.deepEqual(before.sessions, []);
  const completed = { executionId:"exec", kind:"AgentCompleted", at:"2026-11-03T14:03:52Z", data:{ verdict:"Pass" } };
  fixture.set(".spec-engine/journal.jsonl", jsonl([...before.journal, completed]));
  const after = await source.read();
  assert.equal(after.journal.at(-1).data.verdict, "Pass");
  assert.equal(before.journal.length, 1);
});

test("caches unchanged text but reads changed file metadata and contents", async () => {
  const fixture = directoryFixture();
  fixture.set("file.json", { value:1 }, 1);
  const reader = new DirectoryReader(fixture.root);
  await reader.json("file.json");
  await reader.json("file.json");
  assert.equal(fixture.reads.get("file.json"), 1);
  fixture.set("file.json", { value:2 }, 2);
  assert.deepEqual(await reader.json("file.json"), { value:2 });
  assert.equal(fixture.reads.get("file.json"), 2);
});

test("only tolerates an incomplete final JSONL line and reports its omission", () => {
  const warnings = new Set();
  assert.deepEqual(parseLines('\uFEFF{"a":1}\n{"a":', "journal", warnings), [{ a:1 }]);
  assert.equal(warnings.size, 1);
  assert.throws(() => parseLines('{"a":1}\nbroken\n', "journal", warnings), /linha 2/);
  assert.throws(() => parseLines('broken\n{"a":2}', "journal", warnings), /linha 1/);
});

test("rejects unauthorized traversal, missing required files, malformed JSON and denied permissions", async () => {
  const fixture = directoryFixture(), reader = new DirectoryReader(fixture.root);
  await assert.rejects(reader.text("../private/file"), /fora da pasta/);
  await assert.rejects(reader.text("C:\\private\\file"), /fora da pasta/);
  await assert.rejects(reader.text("missing"), /Nao foi possivel/);
  assert.equal(await reader.text("missing", true), null);
  fixture.set("bad.json", "{");
  await assert.rejects(reader.json("bad.json"), /JSON invalido/);
  const denied = new DirectoryReader({ async getDirectoryHandle() {
    throw Object.assign(new Error("permission denied"), { name:"NotAllowedError" });
  } });
  await assert.rejects(denied.directory("private", true), /permission denied/);
});

test("reads gate events, tails and unknown-liveness orphan logs directly", async () => {
  const fixture = projectFixture();
  const log = "research/project/runs/exp/key/stdout.log";
  fixture.set("research/project/runs/gate-events.jsonl", jsonl([
    { gateRun:"gate", event:"gate-start", at:"2026-11-03T13:00:00Z", pid:123 },
    { gateRun:"gate", step:"step", event:"step-start", log, name:"experiment", kind:"experiment", at:"2026-11-03T13:00:01Z" }
  ]));
  fixture.set(log, "old\n" + "line\n".repeat(1500));
  fixture.set("research/project/runs/registry.jsonl", jsonl([{ experiment:"exp", key:"key" }]));
  fixture.set("research/project/runs/orphan/key/stdout.log", "working\n");
  const data = await new ReportSource(fixture.root).read();
  assert.equal(data.activity.events.length, 2);
  assert.ok(data.activity.rest.tails[log].startsWith("..."));
  assert.equal(data.activity.rest.orphans.length, 1);
  assert.equal(data.activity.rest.orphans[0].writing, null);
  assert.deepEqual(data.activity.rest.alive, {});
});

test("optional session folder enriches only corresponding engine executions", async () => {
  const project = projectFixture(), sessions = directoryFixture("session-state");
  sessions.set("session/workspace.yaml", "cwd: D:\\repo\\project\\.spec-engine\\runtime\\exec\n");
  sessions.set("unrelated/workspace.yaml", "cwd: D:\\repo\\other\\.spec-engine\\runtime\\other\n");
  sessions.set("session/events.jsonl", jsonl([
    { type:"session.start", timestamp:"2026-11-03T13:00:00Z", data:{ selectedModel:"model" } },
    { type:"tool.execution_start", timestamp:"2026-11-03T13:00:01Z",
      data:{ toolCallId:"tool", toolName:"engine_call", arguments:{ name:"files.read", arguments:'{"path":"file.cs"}' } } },
    { type:"tool.execution_complete", timestamp:"2026-11-03T13:00:02Z",
      data:{ toolCallId:"tool", success:true, result:{ content:"contents" } } }
  ]));
  const source = new ReportSource(project.root, sessions.root);
  const data = await source.read();
  assert.equal(data.sessions.length, 1);
  assert.equal(data.sessions[0].info.executionId, "exec");
  assert.equal(data.sessions[0].tools[0].name, "engine_call:files.read");
  assert.equal(data.sessions[0].tools[0].result, "contents");
  assert.equal((await source.read()).sessions[0], data.sessions[0]);
});

test("session summary preserves terminal commands, LLM usage, turns and shutdown", () => {
  const events = [
    { type:"assistant.turn_start", timestamp:"start", data:{ turnId:1 } },
    { type:"tool.execution_start", timestamp:"start", data:{
      toolName:"powershell", toolCallId:"tool", arguments:{ command:"dotnet test" } } },
    { type:"assistant.message", timestamp:"message", data:{
      content:"done", apiCallId:"api", reasoningText:"summary", toolRequests:[{ name:"powershell" }] } },
    { type:"session.usage_record", timestamp:"usage", data:{ usage:{ apiCallId:"api", duration:2000, inputTokens:50, outputTokens:10 } } },
    { type:"assistant.turn_end", timestamp:"end", data:{ turnId:1 } },
    { type:"session.shutdown", timestamp:"end", data:{ accountingSnapshot:{ totalApiDurationMs:2000 } } }
  ];
  const summary = summarizeSession(events, "session", "exec");
  assert.equal(summary.tools[0].body, "dotnet test");
  assert.equal(summary.tools[0].lines, 1);
  assert.equal(summary.llm[0].thought, "summary");
  assert.deepEqual(summary.llm[0].produced, ["powershell"]);
  assert.equal(summary.turns[0].end, "end");
  assert.equal(summary.info.end, "end");
});

test("malformed historical tool arguments remain visible instead of blocking the report", () => {
  const summary = summarizeSession([{
    type:"tool.execution_start", timestamp:"start", data:{
      toolName:"engine_call", toolCallId:"bad", arguments:{ name:"files.read", arguments:'{"path":"file"} trailing' }
    }
  }], "session", "exec");
  assert.equal(summary.tools[0].args, '{"path":"file"} trailing');
  assert.equal(summary.other[0].type, "tool.arguments.invalid");
});

function reportPage(picker) {
  const fs = require("node:fs"), vm = require("node:vm");
  const html = fs.readFileSync(require("node:path").join(__dirname, "index.html"), "utf8");
  const elements = new Map();
  const element = selector => {
    if (!elements.has(selector)) elements.set(selector, { hidden:false, textContent:"", disabled:false, click() { this.clicks = (this.clicks ?? 0) + 1; } });
    return elements.get(selector);
  };
  const context = vm.createContext({
    document:{ querySelector:element }, localStorage:{ getItem:() => null, setItem() {} },
    console:{ error() {} }, setTimeout, clearTimeout, showDirectoryPicker:picker, SpecReportFiles:{},
    URLSearchParams
  });
  context.window = context;
  for (const match of html.matchAll(/<script>([\s\S]*?)<\/script>/g)) vm.runInContext(match[1], context);
  return { context, element, run:code => vm.runInContext(code, context) };
}

test("traditional selector opens file input without invoking showDirectoryPicker", () => {
  const page = reportPage(() => { throw new Error("native picker must not be used"); });
  page.run('chooseDirectory("workspace")');
  assert.equal(page.element("#workspaceFiles").clicks, 1);
  assert.equal(page.element("#workspaceFiles").value, "");
  assert.match(page.element("#sourceStatus").textContent, /sem atualização automática/);
  page.element("#workspaceFiles").oncancel();
  assert.match(page.element("#sourceStatus").textContent, /mantidos/);
  page.run('chooseDirectory("sessions")');
  assert.equal(page.element("#sessionFiles").clicks, 1);
});

test("traditional selector reports conversion errors and handles empty selection", async () => {
  const page = reportPage();
  page.context.SpecReportFiles.directoryFromFiles = () => { throw new Error("invalid selection"); };
  await page.run('loadFiles("workspace", [1])');
  assert.equal(page.element("#readError").hidden, false);
  assert.match(page.element("#readError").textContent, /invalid selection/);
  await page.run('loadFiles("workspace", [])');
  assert.match(page.element("#sourceStatus").textContent, /mantidos/);
});

test("traditional files load a complete report and new selection captures new data", async () => {
  const fixture = projectFixture();
  const files = () => [...fixture.files].map(([path, entry]) => {
    const blob = new Blob([entry.text]);
    Object.defineProperties(blob, { webkitRelativePath:{ value:`project/${path}` }, lastModified:{ value:entry.modified } });
    return blob;
  });
  const handle = directoryFromFiles(files());
  assert.equal(handle.snapshot, true);
  const before = await new ReportSource(handle).read();
  assert.equal(before.specs.length, 1);
  fixture.set(".spec-engine/journal.jsonl", jsonl([{ kind:"AgentCompleted", data:{ verdict:"Pass" } }]));
  const after = await new ReportSource(directoryFromFiles(files())).read();
  assert.equal(after.journal[0].data.verdict, "Pass");
  assert.throws(() => directoryFromFiles([]), /vazia/);
  assert.throws(() => directoryFromFiles([{ webkitRelativePath:"project/../secret" }]), /pasta inteira/);
});

test("snapshot mode disables polling and refresh requests a new selection", () => {
  const page = reportPage();
  page.run("workspaceHandle = {snapshot:true}; source = {}; auto.checked = true; scheduleRefresh()");
  assert.equal(page.run("timer"), null);
  page.element("#refresh").onclick();
  assert.equal(page.element("#workspaceFiles").clicks, 1);
});

test("server source fetches current files with token and rejects HTTP failures", async () => {
  const project = projectFixture();
  let callCount = 0;
  const source = new ServerReportSource({ token:"secret" }, async (url, options) => {
    assert.equal(url, "/api/snapshot");
    assert.equal(options.headers["X-Report-Token"], "secret");
    assert.equal(options.cache, "no-store");
    callCount++;
    return { ok:true, async json() { return {
      workspace:[...project.files].map(([path, value]) => ({ path, text:value.text, lastModified:value.modified })), sessions:[]
    }; } };
  });
  assert.equal((await source.read()).specs[0].id, "SPEC");
  project.set(".spec-engine/journal.jsonl", jsonl([{ kind:"AgentCompleted" }]));
  assert.equal((await source.read()).journal[0].kind, "AgentCompleted");
  assert.equal(callCount, 2);
  const failed = new ServerReportSource({ token:"secret" }, async () => ({ ok:false, status:403 }));
  await assert.rejects(failed.read(), /HTTP 403/);
});

test("dragging a folder uses a live directory handle without invoking the native picker", async () => {
  const page = reportPage(() => { throw new Error("picker must not be used"); });
  page.run("useDirectory = async (handle, kind) => { window.received = {name:handle.name, kind}; }");
  let prevented = false;
  await page.element("#folderDrop").ondrop({
    preventDefault() { prevented = true; },
    dataTransfer:{ items:[{ kind:"file", getAsFileSystemHandle:async () => ({ kind:"directory", name:"project" }) }] }
  });
  assert.equal(prevented, true);
  assert.equal(page.context.received.name, "project");
  assert.equal(page.context.received.kind, "workspace");
  await page.element("#folderDrop").ondrop({
    preventDefault() {},
    dataTransfer:{ items:[{ kind:"file", getAsFileSystemHandle:async () => ({ kind:"directory", name:"session-state" }) }] }
  });
  assert.equal(page.context.received.kind, "sessions");
});
