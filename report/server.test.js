"use strict";

const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs/promises");
const path = require("node:path");
const os = require("node:os");
const { spawn } = require("node:child_process");
const { once } = require("node:events");
const { ServerReportSource } = require("./report-data.js");

test("local .NET server serves live files, rejects unauthorized access and stays read-only", { timeout:60000 }, async () => {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), "spec-report-server-"));
  const workspace = path.join(root, "project"), sessions = path.join(root, "sessions");
  const write = async (relative, text) => {
    const full = path.join(root, relative);
    await fs.mkdir(path.dirname(full), { recursive:true });
    await fs.writeFile(full, text);
  };
  await write("project/.spec-engine/journal.jsonl", '{"kind":"ToolIntent"}\n');
  await write("project/.spec-engine/specs/TEST/state.json", '{"phase":"Implementing"}');
  await write("project/.spec-engine/specs/TEST/runs/exec/envelope.json", '{"executionId":"exec","role":"Repairer"}');
  await fs.mkdir(path.join(workspace, ".spec-engine", "specs", "PENDING"), { recursive:true });
  await write("project/private.txt", "not telemetry");
  await write("sessions/session/workspace.yaml", `cwd: ${workspace}\\.spec-engine\\runtime\\exec\n`);
  await write("sessions/session/events.jsonl", '{"type":"session.start","data":{"selectedModel":"test"}}\n');
  await write("sessions/unrelated/workspace.yaml", 'cwd: C:\\other\\.spec-engine\\runtime\\unknown\n');
  await write("sessions/unrelated/events.jsonl", '{"private":"unrelated session"}\n');
  const dll = path.join(__dirname, "server", "bin", "Debug", "net10.0", "ReportServer.dll");
  const process = spawn("dotnet", [dll, "--workspace", workspace, "--sessions", sessions, "--port", "0"], {
    stdio:["ignore", "pipe", "pipe"]
  });
  let output = "";
  const url = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Server startup timed out: " + output)), 15000);
    const consume = chunk => {
      output += chunk;
      const match = output.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
      if (match) { clearTimeout(timer); resolve(match[1]); }
    };
    process.stdout.on("data", consume);
    process.stderr.on("data", consume);
    process.once("exit", code => { clearTimeout(timer); reject(new Error(`Server exited ${code}: ${output}`)); });
  }).catch(async error => {
    process.kill();
    await fs.rm(root, { recursive:true, force:true });
    throw error;
  });
  try {
    const html = await (await fetch(url)).text();
    const config = JSON.parse(html.match(/window\.SPEC_REPORT_SERVER=(.*?);<\/script>/)[1]);
    assert.equal(config.workspace, workspace);
    assert.equal((await fetch(url + "/report-data.js")).status, 200);
    assert.equal((await fetch(url + "/openapi/v1.json")).status, 200);
    assert.equal((await fetch(url + "/api/snapshot")).status, 403);
    const headers = { "X-Report-Token":config.token };
    const wrongHostStatus = await new Promise((resolve, reject) => {
      require("node:http").get(url + "/api/snapshot", { headers:{ ...headers, Host:"evil.example" } }, response => {
        response.resume();
        resolve(response.statusCode);
      }).on("error", reject);
    });
    assert.equal(wrongHostStatus, 403);
    assert.equal((await fetch(url + "/api/snapshot", { headers:{ ...headers, "Sec-Fetch-Site":"cross-site" } })).status, 403);
    assert.equal((await fetch(url + "/private.txt")).status, 404);
    assert.equal((await fetch(url + "/api/file?path=../../private.txt", { headers })).status, 404);
    const response = await fetch(url + "/api/snapshot", { headers });
    assert.equal(response.headers.get("cache-control"), "no-store");
    const snapshot = await response.json();
    assert.equal(snapshot.sessions.length, 2);
    assert.ok(!JSON.stringify(snapshot).includes("unrelated session"));
    const source = new ServerReportSource(config, (relative, options) => fetch(url + relative, options));
    const report = await source.read();
    assert.equal(report.journal[0].kind, "ToolIntent");
    assert.equal(report.specs.find(spec => spec.id === "PENDING").state, null);
    await write("project/.spec-engine/journal.jsonl", '{"kind":"AgentCompleted","data":{"verdict":"Pass"}}\n');
    assert.equal((await source.read()).journal[0].data.verdict, "Pass");
    assert.equal(await fs.readFile(path.join(workspace, "private.txt"), "utf8"), "not telemetry");
  } finally {
    const exited = once(process, "exit");
    process.kill();
    await exited;
    await fs.rm(root, { recursive:true, force:true });
  }
});
