# Protocolo Operacional Base do Orquestrador

Este documento serve como modelo de autoridade operacional (`protocolo.md`) para projetos conduzidos pelo **SpecEngine**.

## 1. Raízes e Permissões

| Caminho (relativo à raiz do workspace) | Uso | Escrita por agentes |
|---|---|---|
| `<solucao>/src`, `<solucao>/tests` | Código-fonte e testes da biblioteca/motor principal | sim (quando listado em `writableRoots`) |
| `research/<projeto>/lib/dotnet` | Código compartilhado da pesquisa e testes (`*.Tests`) | sim |
| `research/<projeto>/experiments/<exp-id>/` | Um experimento autocontido por diretório | sim |
| `research/<projeto>/analysis/` | Análises por iteração (`iter-NN.md`) e tabelas | sim |
| `research/<projeto>/literatura.md` | Fichas de literatura verificáveis | sim |
| `research/<projeto>/carry-forward.md` | Estado consolidado transportado entre iterações | sim |
| `research/<projeto>/loop/next.json` | Proposta estruturada da próxima iteração | sim |
| `research/<projeto>/runs/` | Saídas geradas exclusivamente pelos gates (`result.json`, `checkpoint.json`, `progress.json`, `registry.jsonl`, `gate-events.jsonl`) | **não** (fora do snapshot) |
| `research/<projeto>/orchestrator/`, `specs/`, `plano.md` | Infraestrutura e documentos de autoridade | **não** (exceto via perfil com `authorityWrites`) |
| `spec-engine-build/` | Código do orquestrador SpecEngine | **não** |

## 2. Execução e Gates

Os agentes **não** executam testes, o gate (`eng/verify.ps1`) ou experimentos em terminal livre; build, sintaxe, dependências e scripts de diagnóstico passam pelas ferramentas abaixo:

1. **Verificação automática pelos Gates:** Após cada `engine_submit` com `verdict: Pass`, o SpecEngine executa os comandos de `verification` definidos no `manifest.json`.
2. **Inspeção de falhas:** As falhas do gate chegam ao próximo agente na seção `ENTRADA DESTA ETAPA` do prompt (id do comando, exit code e cauda da saída), com os achados abertos e o handoff anterior. Para mais saída, use `verify_last`. Os artefatos produzidos em `runs/` podem ser lidos via `files_read`.
3. **Scripts no host (`scripts_run`):** `Analyst` (estatísticas e análises sistemáticas de `runs/`) e `Implementer`/`Repairer`/`Reviewer` (diagnósticos rápidos e scripts auxiliares) podem rodar Python ou C# file-based com o workspace como diretório de trabalho, se `scripts.run` estiver em `allowedTools`. Fonte, saída e recibo ficam em `.spec-engine/scripts/`; gere arquivos em `$SCRIPT_OUT`. Não substitui o gate: testes e experimentos oficiais continuam no gate.
4. **Build, sintaxe e dependências (`diagnostics_run`):** `kind` `build` (dotnet build do projeto/solução ou compilação dos `.py`), `syntax` (`.py`, `.json`, `.ps1`; `.cs` via build) e `deps` (`dotnet list package --include-transitive` ou `pip check`), com comando fixo escolhido pela engine, se `diagnostics.run` estiver em `allowedTools`. Saída e recibo ficam em `.spec-engine/diagnostics/`.
5. **Scripts diagnósticos isolados (`engine_script`):** Disponível para diagnósticos rápidos e composição de ferramentas (`Diagnostic` ou `ToolComposition`) em contêiner Docker sem rede, raiz somente leitura, limite de 120 s / 1 GB / 2 CPUs. Lê arquivos do workspace via protocolo `TOOL {"name":"files.read",...}` em `stdout`/`stdin` e grava `/output/result.json`.

## 3. Contrato de Experimentos, Cache e Retomada

Cada diretório `experiments/<exp-id>/` contém um `experiment.json`:

```json
{
  "id": "exp-001-exemplo",
  "spec": "PROJ-I01a-exemplo",
  "kind": "hypothesis",
  "workload": "cpu-baseline",
  "hypothesis": "Descrição falsificável da hipótese ou diagnóstico.",
  "command": ["dotnet", "run", "run.cs", "--", "--seeds", "10"],
  "timeoutSeconds": 3600,
  "dependsOn": ["research/exemplo/lib/dotnet"],
  "archived": false
}
```

### Regras de Cache e Checkpoints

- **Chave determinística (`RUN_KEY`):** Calculada a partir do hash dos arquivos do experimento e dos caminhos em `dependsOn`, **ignorando** `README.md` e projetos de teste (`*.Tests`) para evitar invalidação acidental por documentação ou novos testes.
- **Preservação de progresso:**
  - Experimentos longos gravam atomicamente `checkpoint.json` (unidades concluídas), `progress.json` (estado, porcentagem e atividades) e `progress-events.jsonl` (início, conclusão de unidades e heartbeat a cada 30 s).
  - O resultado final (`result.json`) só é aceito pelo gate e pelos consumidores quando o rastreamento (`progress.json` / `checkpoint.json`) marca a execução como concluída (`status: "completed"`).
- **Orçamento de tempo do Gate e pausa cooperativa (Exit Code `3`):**
  - O gate respeita `RESEARCH_GATE_BUDGET_SECONDS` (ou o `timeoutSeconds` da verificação no manifesto), reservando `RESEARCH_GATE_MARGIN_SECONDS` (padrão 600 s) de margem e exigindo `RESEARCH_GATE_MIN_START_SECONDS` (padrão 900 s) para iniciar um novo experimento longo.
  - Quando o prazo é atingido, o experimento recebe sinal de parada cooperativa, salva seu checkpoint e o gate registra `status: "interrupted"` (`stoppedBy: "gate-deadline"`), encerrando com código `3`. Na próxima execução com a mesma chave, o trabalho retoma de onde parou.
- **Arquivamento (`archived: true`):** Quando `lib/dotnet` precisar mudar em iterações posteriores, arquive os experimentos já concluídos de iterações passadas para que não sejam reexecutados desnecessariamente.

### Contrato de observabilidade do gate

Todo gate grava `research/<projeto>/runs/gate-events.jsonl`, lido pelo painel (`spec-engine-build/report`). Regras:

- Uma linha JSON por evento, somente acréscimo, UTF-8 sem BOM, gravada e liberada a cada linha (`FileMode.Append` + `FileShare.ReadWrite`). Falhas de E/S ao registrar são ignoradas e **nunca** mudam o resultado do gate.
- Toda linha tem `gateRun` (único por invocação: `yyyyMMddTHHmmssZ-<pid>-<modo>`), `event` e `at` (ISO-8601 UTC). Eventos de passo têm também `step` (único no `gateRun`, ex.: `003-experiment`).

| `event` | Campos (além de `gateRun`, `event`, `at`) |
|---|---|
| `gate-start` | `pid`, `mode` (`full` / `validate-only` / `calibration-only` / ...), `args`, `logDir`, `log` |
| `step-start` | `step`, `kind` (`validation`\|`experiment`\|`build`\|`test`\|`command`), `name`; opcionais `experiment`, `key`, `workload`, `experimentKind`, `timeoutSeconds`, `command`, `log` (relativo à raiz do workspace com `/`, ex.: `research/<projeto>/runs/<exp>/<key>/stdout.log`), `source` (`cache`\|`run`), `stepLog` (log padronizado da etapa) |
| `step-progress` | `step`, `line`, `lines`, `done`, `total` — ao ler `[PROGRESSO] d/t` do filho (no máximo 1 a cada 5 s, sempre no último) |
| `step-heartbeat` | `step`, `line?`, `lines`, `childPid` — a cada 30 s enquanto o processo filho roda |
| `step-end` | `step`, `status` (`ok`\|`falhou`\|`cache`\|`timeout`\|`pausado`), `seconds`; opcionais `exitCode`, `errors` (array de strings), `summary`, `lines`, `stepLog` |
| `gate-end` | `status` (`ok` se exit 0, `pausado` se exit 3, senão `falhou`), `exitCode`, `seconds`, `log`, `summary`; opcional `errors` |

- Resultado servido do cache gera `step-start` com `source: "cache"` e `step-end` com `status: "cache"`; experimento adiado por prazo ou com exit `3` termina com `status: "pausado"`.
- Todo caminho de saída (exceção, erro de validação, timeout, retorno antecipado, pausa) fecha os passos abertos e grava `gate-end`; exceções não tratadas são registradas por filtro de exceção sem alterar a propagação.
- **Saída padronizada em arquivos** (`runs/gates/<gateRun>/`, mantidas as 60 execuções mais recentes): `gate.log` recebe toda a saída do gate (stdout/stderr, stderr prefixado `[stderr] `); cada passo tem `<step>.log` com cabeçalho (`# <step> <kind> — <name>`, `# início`, campos) e rodapé (`# fim … status= exit= segundos=`, `# resumo`, `# erro`) e a saída do comando quando o passo não tem log próprio (experimentos mantêm `runs/<exp>/<key>/stdout.log` em `log`); `summary.json` resume a execução (`gateRun`, `mode`, `status`, `exitCode`, `seconds`, `errors`, `steps[]`). O painel abre esses arquivos em "Gates e experimentos" e no modal do nó Gate.
- O `GateAuditor` roda **antes** do gate e revisa este contrato e a relevância dos gatilhos; o nó em que a execução parou (inclusive o Gate) é retomado na execução seguinte (`resume.json`).
- Implementação de referência: classes `GateEvents`/`GateStep`/`TeeWriter` no fim de `gates/research-experiments.cs` (cópia idêntica nos demais gates). Conformidade: `node spec-engine-build/report/check-gate-events.js <arquivo> [--strict]`.

## 4. Governança de Modelos (MAI Code 2 e Gemini 4)

- **Implementer / Repairer:** Iniciam com `mai-code-2`, escalando para `gemini-4-hydrogen` (após 4 chamadas) e `gemini-4-neon` (após 8 chamadas). Em perfis econômicos (`contexto-grande-economico`), iniciam em `mai-code-2-flash` → `mai-code-2` → `gemini-4-hydrogen`.
- **Reviewer:** Inicia com `mai-code-2-flash` e escala após 2 chamadas para `gemini-4-argon` (ou `gemini-4-argon` → `gemini-4-carbon` em `contexto-grande`).
- **Architect / Analyst:** Iniciam com `gemini-4-carbon` e escalam após 2 chamadas para `gemini-4-neon`.
