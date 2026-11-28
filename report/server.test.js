"use strict";
const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs/promises");
const path = require("node:path");
const os = require("node:os");
const { spawn } = require("node:child_process");
const { once } = require("node:events");
const { ServerReportSource } = require("./report-data.js");

async function startServer(control = false) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), "spec-report-server-"));
  const workspace = path.join(root, "project"), sessions = path.join(root, "sessions");
  const write = async (relative, text) => { const full = path.join(root, relative); await fs.mkdir(path.dirname(full), { recursive:true }); await fs.writeFile(full, text); };
  await write("project/.spec-engine/journal.jsonl", '{"kind":"ToolIntent"}\n');
  await write("project/.spec-engine/specs/TEST/state.json", '{"phase":"Implementing"}');
  await write("project/.spec-engine/specs/TEST/runs/exec/envelope.json", '{"executionId":"exec","role":"Repairer"}');
  await fs.mkdir(path.join(workspace, ".spec-engine", "specs", "PENDING"), { recursive:true });
  await write("project/.spec-engine/traces/objective/run.jsonl", '{"kind":"NodeEntered","data":{"node":"implement"}}\n');
  await write("project/private.txt", "not telemetry");
  await write("project/manifest.json", "{}");
  await write("sessions/session/workspace.yaml", `cwd: ${workspace}\\.spec-engine\\runtime\\exec\n`);
  await write("sessions/session/events.jsonl", '{"type":"session.start","data":{"selectedModel":"test"}}\n');
  await fs.mkdir(path.join(workspace, ".spec-engine", "runtime", "graphrun"), { recursive:true });
  await write("sessions/graph/workspace.yaml", `cwd: ${workspace}\\.spec-engine\\runtime\\graphrun\n`);
  await write("sessions/graph/events.jsonl", '{"type":"session.start","data":{"selectedModel":"graph"}}\n');
  await fs.mkdir(path.join(workspace, ".spec-engine", "runtime", "probe-mcp"), { recursive:true });
  await write("sessions/probe/workspace.yaml", `cwd: ${workspace}\\.spec-engine\\runtime\\probe-mcp\n`);
  await write("sessions/probe/events.jsonl", '{"type":"session.start","data":{"selectedModel":"probe"}}\n');
  await write("sessions/unrelated/workspace.yaml", "cwd: C:\\other\\.spec-engine\\runtime\\unknown\n");
  await write("sessions/unrelated/events.jsonl", '{"private":"unrelated session"}\n');
  const dll = path.join(__dirname, "server", "bin", "Debug", "net10.0", "ReportServer.dll");
  const args = [dll, "--workspace", workspace, "--sessions", sessions, "--port", "0"];
  if (control) args.push("--enable-control", "true", "--cli", dll, "--manifest", path.join(workspace, "manifest.json"));
  const child = spawn("dotnet", args, { stdio:["ignore", "pipe", "pipe"] }); let output = "";
  const url = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Server startup timed out: " + output)), 15000);
    const consume = chunk => { output += chunk; const match = output.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/); if (match) { clearTimeout(timer); resolve(match[1]); } };
    child.stdout.on("data", consume); child.stderr.on("data", consume); child.once("exit", code => { clearTimeout(timer); reject(new Error(`Server exited ${code}: ${output}`)); });
  }).catch(async error => { child.kill(); await fs.rm(root, { recursive:true, force:true }); throw error; });
  return { root, workspace, child, url, write };
}
async function stop(server) { const exited = once(server.child, "exit"); server.child.kill(); await exited; await fs.rm(server.root, { recursive:true, force:true }); }

test("local .NET server serves incremental SSE, rejects control and stays read-only", { timeout:60000 }, async () => {
  const server = await startServer();
  try {
    const html = await (await fetch(server.url)).text(); const config = JSON.parse(html.match(/window\.SPEC_REPORT_SERVER=(.*?);<\/script>/)[1]);
    assert.equal(config.workspace, server.workspace); assert.equal(config.controlEnabled, false); assert.equal((await fetch(server.url + "/control-panel.js")).status, 200);
    assert.equal((await fetch(server.url + "/openapi/v1.json")).status, 200); assert.equal((await fetch(server.url + "/api/snapshot")).status, 403);
    const headers = { "X-Report-Token":config.token };
    const wrongHost = await new Promise((resolve, reject) => require("node:http").get(server.url + "/api/snapshot", { headers:{ ...headers, Host:"evil.example" } }, response => { response.resume(); resolve(response.statusCode); }).on("error", reject));
    assert.equal(wrongHost, 403); assert.equal((await fetch(server.url + "/api/snapshot", { headers:{ ...headers, "Sec-Fetch-Site":"cross-site" } })).status, 403);
    for (const endpoint of ["run", "stop", "approve-loop", "split", "reconcile-writes", "authority-amendment", "harness-rollback"]) assert.equal((await fetch(server.url + "/api/control/" + endpoint, { method:"POST", headers:{ ...headers, "Content-Type":"application/json", "X-Control-Confirm":"true" }, body:"{}" })).status, 403);
    const response = await fetch(server.url + "/api/snapshot", { headers }); const snapshot = await response.json(); assert.equal(response.headers.get("cache-control"), "no-store"); assert.equal(snapshot.sessions.length, 4); assert.ok(snapshot.sessions.some(file => file.path === "graph/events.jsonl")); assert.ok(!snapshot.sessions.some(file => file.path.startsWith("probe/"))); assert.ok(!JSON.stringify(snapshot).includes("unrelated session")); assert.ok(snapshot.workspace.some(file => file.path === ".spec-engine/traces/objective/run.jsonl"));
    const source = new ServerReportSource(config, (relative, options) => fetch(server.url + relative, options)); const report = await source.read(); assert.equal(report.journal[0].kind, "ToolIntent"); assert.equal(report.specs.find(spec => spec.id === "PENDING").state, null);
    const events = [{ type:"session.start", data:{ selectedModel:"test" } }, { type:"tool.execution_start", data:{ toolCallId:"c", toolName:"engine_call", arguments:{ name:"files.read", arguments:{ path:"example.cs" } } } }, { type:"tool.execution_complete", data:{ toolCallId:"c", success:true, result:{ content:JSON.stringify(JSON.stringify({ content:"primeira\nsegunda\\n literal\n" + "linha\n".repeat(800) })) } } }];
    await server.write("sessions/session/events.jsonl", events.map(event => JSON.stringify(event)).join("\n") + "\n");
    const result = (await source.read()).sessions.find(session => session.info.executionId === "exec").tools[0].resultPreview;
    assert.ok(result.startsWith("primeira\nsegunda\\n literal\n")); assert.match(result, /\[\+\d+ chars\]$/);
    const stream = await fetch(server.url + "/api/events", { headers }); assert.equal(stream.headers.get("content-type").split(";")[0], "text/event-stream"); const reader = stream.body.getReader(); const first = new TextDecoder().decode((await reader.read()).value); assert.match(first, /event: snapshot/); assert.match(first, /ToolIntent/); await reader.cancel();
    await server.write("project/.spec-engine/journal.jsonl", '{"kind":"AgentCompleted","data":{"verdict":"Pass"}}\n'); assert.equal((await source.read()).journal[0].data.verdict, "Pass"); assert.equal(await fs.readFile(path.join(server.workspace, "private.txt"), "utf8"), "not telemetry");
  } finally { await stop(server); }
});

test("enabled control strictly validates identifiers, requires confirmation and audits CLI exits", { timeout:60000 }, async () => {
  const server = await startServer(true);
  try {
    const html = await (await fetch(server.url)).text(); const config = JSON.parse(html.match(/window\.SPEC_REPORT_SERVER=(.*?);<\/script>/)[1]); const headers = { "X-Report-Token":config.token, "Content-Type":"application/json" };
    assert.equal(config.controlEnabled, true);
    assert.equal((await fetch(server.url + "/api/control/approve-loop", { method:"POST", headers, body:"{}" })).status, 403);
    const injected = await fetch(server.url + "/api/control/reconcile-writes", { method:"POST", headers:{ ...headers, "X-Control-Confirm":"true" }, body:JSON.stringify({ specId:"TEST;dotnet evil" }) }); assert.equal(injected.status, 400);
    const result = await fetch(server.url + "/api/control/approve-loop", { method:"POST", headers:{ ...headers, "X-Control-Confirm":"true" }, body:"{}" }); assert.equal(result.status, 200); assert.equal(typeof (await result.json()).exitCode, "number");
    const audit = (await fs.readFile(path.join(server.workspace, ".spec-engine", "control-audit.jsonl"), "utf8")).trim().split("\n").map(JSON.parse);
    assert.ok(audit.some(row => row.action === "reconcile-writes" && row.exitCode === 400)); assert.ok(audit.some(row => row.action === "approve-loop" && typeof row.exitCode === "number"));
  } finally { await stop(server); }
});
