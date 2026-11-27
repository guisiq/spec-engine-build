# H2-007: Observabilidade, CLI, Painel de Grafos/Pareto e Compatibilidade v1

**Feature ID:** H2-007-observabilidade-cli-migracao

## Goal

Integrar o Harness v2 à CLI (`SpecEngine.Cli`), ao servidor de relatórios (`report/server` + `report/index.html`) e garantir retrocompatibilidade total com manifestos v1 existentes (como o loop `DIST-*`), compilando-os automaticamente para o grafo padrão v2.

## Scope

- **Adaptador v1 → v2 (`LegacyManifestAdapter`):**
  - Qualquer manifesto sem `roleSets`/`graphs`/`objectives` é convertido em memória para o `roleSet` padrão de 5 papéis, o grafo padrão (`implement -> verify -> review -> final_verify -> done`) e os middlewares padrão equivalentes, preservando integralmente o `ContractHash` das specs v1 já concluídas.
- **Comandos CLI em `SpecEngine.Cli`:**
  - `graph-validate <manifest.json>`: valida e imprime o resumo topológico dos `roleSets`, `graphs`, `objectives` e `metaPolicy`.
  - `run-objective <manifest.json> <objective-id>`: executa um objetivo completo (DAG paralelo + ciclo pós-objetivo de auto-atualização se habilitado).
  - `harness-archive <manifest.json> [list|frontier|rollback <hash>]`: inspeciona o arquivo de harnesses, a fronteira de Pareto e permite rollback manual explícito.
  - `reconcile-writes <manifest.json> <spec-id>`: reconcilia de forma auditável `owned-writes.json` quando uma spec ficou `Blocked` apenas no commit final devido a edição/commit humano prévio, permitindo concluir sem reexecutar toda a spec.
- **Observabilidade no `report/` (`ReportServer`, `report-data.js`, `index.html`):**
  - Exibir o grafo ativo (nós, transições executadas, visitas, ramos paralelos `FanOut`/`FanIn`), rejeições de middleware, **heartbeat/fase/ETA ao vivo de gates longos** (via `progress.json` / `[PROGRESSO] n/m`) e o histórico de versões do `HarnessArchive` com métricas de Pareto.
- **Atualizar `templates/orchestrator/`:**
  - Adicionar um `manifest.v2.base.json` de referência demonstrando `roleSets` (com `mai-code-2`, `mai-code-2-flash` e família `gemini-4-*`), `graphs`, `middleware`, `objectives` e `metaPolicy`.

## Out of scope

- Migração forçada de projetos legados que ainda rodam no formato v1 (o adaptador deve manter ambos funcionando lado a lado).

## Tasks

- Implementar `LegacyManifestAdapter` e validar que todos os testes v1 existentes em `SpecEngine.Tests` e o manifesto `research/destilacao-transformer-cgp/orchestrator/manifest.json` continuam passando sem alteração.
- Adicionar os comandos `graph-validate`, `run-objective` e `harness-archive` em `SpecEngine.Cli/Program.cs`.
- Estender `report/report-data.js`, `report/index.html` e `report/report-data.test.js` para ler e exibir eventos de grafo, ramos paralelos e `HarnessArchive`.
- Criar `templates/orchestrator/manifest.v2.base.json` validado via `graph-validate`.

## Acceptance

- `SpecEngine.sln` compila em Release, todos os testes de `SpecEngine.Tests` passam e `node --test report/report-data.test.js report/server.test.js` passa sem falhas.
- Manifestos v1 existentes (incluindo `research/destilacao-transformer-cgp/orchestrator/manifest.json`) validam e executam via adaptador sem invalidar conclusões anteriores.
- `SpecEngine.Cli graph-validate` valida o novo `manifest.v2.base.json` com `exit code 0`.
