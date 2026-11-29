"use strict";
// Verifica um runs/gate-events.jsonl contra o "Contrato de observabilidade do gate" (templates/orchestrator/protocolo.base.md).
// Uso: node check-gate-events.js <caminho/gate-events.jsonl> [--strict]   (--strict trata gates sem gate-end como erro)

const EVENTS = new Set(["gate-start", "step-start", "step-progress", "step-heartbeat", "step-end", "gate-end"]);
const KINDS = new Set(["validation", "experiment", "build", "test", "command"]);
const STEP_STATUS = new Set(["ok", "falhou", "cache", "timeout", "pausado"]);
const GATE_STATUS = new Set(["ok", "falhou", "pausado"]);
const ISO = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/;

function checkGateEvents(text, { strict = false } = {}) {
  const errors = [], warnings = [], runs = new Map();
  const isInt = value => Number.isInteger(value), isStr = value => typeof value === "string" && value.length > 0;
  const optional = (row, name, ok, where) => { if (row[name] !== undefined && !ok(row[name])) errors.push(`${where}: campo '${name}' com tipo invalido`); };
  String(text ?? "").split("\n").forEach((raw, index) => {
    const where = `linha ${index + 1}`; if (!raw.trim()) return;
    let row; try { row = JSON.parse(raw); } catch (error) { errors.push(`${where}: JSON invalido (${error.message})`); return; }
    if (!row || typeof row !== "object" || Array.isArray(row)) { errors.push(`${where}: esperado objeto JSON`); return; }
    if (!isStr(row.gateRun)) { errors.push(`${where}: 'gateRun' ausente`); return; }
    if (!EVENTS.has(row.event)) { errors.push(`${where}: 'event' desconhecido (${row.event})`); return; }
    if (!isStr(row.at) || !ISO.test(row.at) || Number.isNaN(Date.parse(row.at))) errors.push(`${where}: 'at' deve ser ISO-8601 UTC`);
    let run = runs.get(row.gateRun);
    if (row.event === "gate-start") {
      if (run) { errors.push(`${where}: gate-start repetido para ${row.gateRun}`); return; }
      runs.set(row.gateRun, run = { steps:new Map(), ended:false });
      if (!isInt(row.pid) || !isStr(row.mode) || !Array.isArray(row.args) || row.args.some(arg => typeof arg !== "string"))
        errors.push(`${where}: gate-start exige pid inteiro, mode e args (array de strings)`);
      return;
    }
    if (!run) { errors.push(`${where}: evento '${row.event}' antes de gate-start em ${row.gateRun}`); return; }
    if (run.ended) { errors.push(`${where}: evento '${row.event}' depois de gate-end em ${row.gateRun}`); return; }
    if (row.event === "gate-end") {
      run.ended = true;
      if (!GATE_STATUS.has(row.status) || !isInt(row.exitCode) || typeof row.seconds !== "number" || row.seconds < 0)
        errors.push(`${where}: gate-end exige status (ok|falhou|pausado), exitCode inteiro e seconds`);
      else if (row.status !== (row.exitCode === 0 ? "ok" : row.exitCode === 3 ? "pausado" : "falhou"))
        errors.push(`${where}: gate-end status '${row.status}' incoerente com exitCode ${row.exitCode}`);
      optional(row, "errors", value => Array.isArray(value) && value.every(item => typeof item === "string"), where);
      for (const [id, step] of run.steps) if (!step.ended) errors.push(`${where}: passo ${id} sem step-end antes de gate-end`);
      return;
    }
    if (!isStr(row.step)) { errors.push(`${where}: '${row.event}' exige 'step'`); return; }
    const step = run.steps.get(row.step);
    if (row.event === "step-start") {
      if (step) { errors.push(`${where}: step-start repetido para ${row.step}`); return; }
      run.steps.set(row.step, { ended:false });
      if (!KINDS.has(row.kind) || !isStr(row.name)) errors.push(`${where}: step-start exige kind valido e name`);
      for (const name of ["experiment", "key", "workload", "experimentKind", "command", "log"]) optional(row, name, value => typeof value === "string", where);
      optional(row, "timeoutSeconds", value => typeof value === "number", where);
      optional(row, "source", value => value === "cache" || value === "run", where);
      if (row.log !== undefined && (/^[A-Za-z]:|^[\\/]/.test(row.log) || row.log.includes("\\"))) errors.push(`${where}: 'log' deve ser caminho relativo ao workspace com '/'`);
      return;
    }
    if (!step) { errors.push(`${where}: '${row.event}' para passo ${row.step} sem step-start`); return; }
    if (step.ended) { errors.push(`${where}: '${row.event}' depois de step-end em ${row.step}`); return; }
    if (row.event === "step-end") {
      step.ended = true;
      if (!STEP_STATUS.has(row.status) || typeof row.seconds !== "number" || row.seconds < 0) errors.push(`${where}: step-end exige status valido e seconds`);
      optional(row, "exitCode", isInt, where);
      optional(row, "errors", value => Array.isArray(value) && value.every(item => typeof item === "string"), where);
      optional(row, "summary", value => typeof value === "string", where);
      return;
    }
    if (!isInt(row.lines) || row.lines < 0) errors.push(`${where}: '${row.event}' exige lines inteiro`);
    optional(row, "line", value => typeof value === "string", where);
    if (row.event === "step-heartbeat" && !isInt(row.childPid)) errors.push(`${where}: step-heartbeat exige childPid`);
    if (row.event === "step-progress") { optional(row, "done", Number.isFinite, where); optional(row, "total", Number.isFinite, where); }
  });
  for (const [id, run] of runs) if (!run.ended) (strict ? errors : warnings).push(`gate ${id} sem gate-end (em execucao ou interrompido)`);
  return { ok:errors.length === 0, errors, warnings, gateRuns:runs.size };
}

module.exports = { checkGateEvents };

if (require.main === module) {
  const file = process.argv[2];
  if (!file) { console.error("Uso: node check-gate-events.js <gate-events.jsonl> [--strict]"); process.exit(2); }
  const result = checkGateEvents(require("node:fs").readFileSync(file, "utf8"), { strict:process.argv.includes("--strict") });
  for (const warning of result.warnings) console.log(`[AVISO] ${warning}`);
  for (const error of result.errors) console.error(`[ERRO] ${error}`);
  console.log(`${result.ok ? "OK" : "FALHOU"}: ${result.gateRuns} gate(s), ${result.errors.length} erro(s), ${result.warnings.length} aviso(s).`);
  process.exit(result.ok ? 0 : 1);
}
