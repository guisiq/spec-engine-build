# H2-008: Centro de Controle Independente no ReportServer

**Feature ID:** H2-008-centro-controle-report-server

## Goal

Evoluir o `report/server` (`ReportServer.csproj`) para um **Centro de Controle** robusto de observação e operação de execuções do SpecEngine, mantendo-o **estritamente separado e independente** do processo do motor (sem acoplamento em memória: comunicação apenas por arquivos de telemetria e subcomandos explícitos da CLI).

## Scope

- **Separação e independência arquitetural:**
  - `report/server/ReportServer.csproj` continua como processo e projeto standalone fora da biblioteca `SpecEngine.dll`, sem referenciar tipos internos do motor.
  - Queda ou reinício do `ReportServer` **nunca** derruba um loop ou experimento em andamento; inversamente, o `ReportServer` continua operando integralmente com o `SpecEngine` parado (para inspeção pós-morte, aprovações e reinício).
  - Modo padrão permanece **somente leitura**; ações operacionais só são habilitadas com flag explícita `--enable-control --cli <caminho-SpecEngine.Cli.dll> --manifest <caminho-manifest.json>`.
- **Telemetria em tempo real e streaming (SSE):**
  - Adicionar `GET /api/events` (Server-Sent Events) combinado com leitura incremental em `ReportFiles` para propagar em tempo real: transições de nós/arestas de grafos, ramos paralelos (`FanOut`/`FanIn`), rejeições de middleware, `progress.json` / `[PROGRESSO] n/m` / heartbeat e ETA de gates longos, consumo de créditos e histórico do `HarnessArchive`.
  - Manter `GET /api/snapshot` (compatível com o cliente atual) e estender `/openapi/v1.json` com todos os endpoints.
- **Comandos de controle supervisionados (allowlist estrita, sem shell arbitrário):**
  - Endpoints `POST /api/control/*` invocando exclusivamente subcomandos permitidos da `SpecEngine.Cli` com validação rígida de identificadores (`^[A-Za-z0-9._-]+$`):
    - `POST /api/control/run`: iniciar/retomar `run`, `run-all`, `run-objective` ou `loop` com rastreamento de PID e arquivo de log dedicado.
    - `POST /api/control/stop`: parada cooperativa (sinal de cancelamento gracioso para preservar checkpoints antes de encerrar apenas o PID rastreado; nunca mata processos por nome).
    - `POST /api/control/approve-loop`: executar `loop-approve` para decisões pendentes (ex.: `ScaleUp`).
    - `POST /api/control/split`: executar `approve-split` ou `discard-split` para uma spec.
    - `POST /api/control/reconcile-writes`: executar `reconcile-writes` para destravar specs bloqueadas no commit final.
    - `POST /api/control/authority-amendment`: aprovar ou rejeitar `AuthorityAmendmentProposal` pendente.
    - `POST /api/control/harness-rollback`: executar `harness-archive rollback <hash>` para reverter uma auto-atualização do harness.
  - Gravar toda ação humana em log append-only auditável (`.spec-engine/control-audit.jsonl`: timestamp, ação, parâmetros, código de saída e resumo).
- **Segurança endurecida:**
  - Manter bind estrito em `127.0.0.1`, validação de `Host`, bloqueio `Sec-Fetch-Site: cross-site`, ausência de CORS, rejeição de reparse points/symlinks e `X-Report-Token` aleatório por processo.
  - Exigir cabeçalho adicional de confirmação (`X-Control-Confirm: true`) e rejeitar com `403` qualquer chamada `POST /api/control/*` quando `--enable-control` não estiver ativo.
- **Painel web (`report/index.html` + `report/report-data.js`):**
  - **Caixa de pendências humanas:** centralizar aprovações pendentes (`ScaleUp`, splits, emendas de autoridade, specs bloqueadas em commit) com botão de ação direta quando o modo controle estiver ativo.
  - **Visão de execução ao vivo:** grafo hierárquico/DAG, ramos paralelos, barra de progresso/heartbeat/ETA de gates, alertas preventivos de piso de créditos (< 30 créditos) e comparador da fronteira de Pareto do `HarnessArchive` com ação de rollback.
  - Manter o modo estático (abertura direta do HTML sem servidor) funcionando como visualização somente leitura sem quebrar.

## Out of scope

- Acesso remoto/multi-usuário pela rede externa (permanece estritamente local em `127.0.0.1`).
- Execução de comandos arbitrários de shell/terminal a partir da interface web.
- Acoplamento in-process entre `ReportServer` e `Engine`.

## Tasks

- Estender `ReportFiles.cs` para ler incrementalmente `.spec-engine/traces/`, `.spec-engine/harness-archive/`, `.spec-engine/control-audit.jsonl` e emitir eventos de mudança para `GET /api/events` (SSE).
- Criar `ControlRunner.cs` em `report/server/` com allowlist estrita de subcomandos da `SpecEngine.Cli`, supervisão por PID exato, parada cooperativa e trilha de auditoria em `control-audit.jsonl`.
- Adicionar endpoints `POST /api/control/*` em `report/server/Program.cs` protegidos por `--enable-control`, `X-Report-Token` e `X-Control-Confirm`, atualizando `/openapi/v1.json`.
- Atualizar `report/report-data.js` e `report/index.html` com streaming SSE (fallback para polling), caixa de pendências humanas, painel de DAG/heartbeat/Pareto e controles de ciclo de vida.
- Ampliar `report/server.test.js` e `report/report-data.test.js` cobrindo: bloqueio `403` em modo somente leitura, validação de allowlist contra injeção de argumentos, SSE, auditoria em `control-audit.jsonl` e independência de processo.

## Acceptance

- `dotnet build report/server/ReportServer.csproj` compila sem erros e `node --test report/report-data.test.js report/server.test.js` passa integralmente.
- `ReportServer.csproj` mantém zero dependência de projeto em `SpecEngine.csproj` (independência estrita).
- Em modo padrão (sem `--enable-control`), todos os endpoints `POST /api/control/*` retornam `403`; em modo `--enable-control`, apenas comandos da allowlist com IDs válidos executam e ficam registrados em `control-audit.jsonl`.
- O painel recebe atualizações via SSE (`/api/events`) e exibe DAG/ramos paralelos, heartbeat/ETA de gates, fronteira de Pareto e pendências de aprovação humana.
