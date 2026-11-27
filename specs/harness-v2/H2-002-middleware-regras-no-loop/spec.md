# H2-002: Middleware Determinístico e Regras no Loop Agêntico (Mínimo em Instruções)

**Feature ID:** H2-002-middleware-regras-no-loop

## Goal

Transferir invariantes, validações e otimizações operacionais dos arquivos de instrução em Markdown para um pipeline composável de middleware determinístico dentro do loop do SpecEngine, reduzindo o tamanho do prompt de sistema ao contrato mínimo do nó ativo (alinhado a *Harness Engineering* e *Harness²*).

## Scope

- Criar a abstração `ILoopMiddleware` em `SpecEngine` com ganchos explícitos: `OnBeforeNodeAsync`, `OnToolCallAsync`, `OnAfterNodeAsync`, `OnBeforeCommitAsync`.
- Implementar middlewares determinísticos configuráveis por manifesto/grafo (`middleware[]`):
  1. **CreditFloorGuardMiddleware**: verifica saldo restante antes de abrir sessão do SDK (piso configurável, padrão `30` créditos). Se o saldo estiver abaixo do piso, interrompe preventivamente com estado tipado `InsufficientCredits` (sem abrir sessão nem disparar `IOException`).
  2. **MinimalPromptAssemblerMiddleware**: monta o prompt do agente exclusivamente a partir do contrato do nó ativo (papel, schema de saída, critérios abertos, `allowlist` de ferramentas e orçamento), eliminando repetição de regras operacionais estáticas no texto.
  3. **ToolOutputCompactionMiddleware**: compacta/descarrega automaticamente saídas grandes de ferramentas para arquivos temporários com resumo estruturado, reduzindo consumo de contexto sem exigir que o agente "lembre" de filtrar logs.
  4. **InvariantVerifierMiddleware**: valida deterministicamente o payload de saída do agente antes de aceitar transição (critérios cobertos válidos, limites de tamanho de handoff, **existência de caminhos, correspondência de SHA-256 e JSON Pointers citados em `runs/`**), devolvendo erro estruturado imediato sem gastar um ciclo completo de `Reviewer` conferindo hashes em texto.
  5. **CooperativeDeadlineMiddleware & GateHeartbeatMonitor**: interpreta `exitCode == 3` de gates de longa duração como pausa cooperativa (`PausedByDeadline`), preservando checkpoints sem contabilizar como falha de código nem acionar `Repairer`; monitora `progress.json` / linhas `[PROGRESSO] n/m` / heartbeat para distinguir execução ativa de travamento real.
  6. **CleanWorktreePreCommitMiddleware**: executa **pré-checagem antes do início do nó de escrita** (avisando/bloqueando cedo se arquivos-alvo já estiverem sujos no Git antes de gastar créditos) e, no commit final, reconcilia automaticamente `owned-writes.json` quando o conteúdo já tiver sido commitado identicamente fora da engine.
- Suportar **verificação em estágios (Staged Gates)** no grafo padrão: permitir declarar gates rápidos (`fast`: build + testes unitários) executados **antes** da revisão de código, e gates pesados (`heavy`: experimentos de longa duração) executados **somente após** aprovação do código/testes pelo `Reviewer`, evitando invalidar horas de execução por um ajuste tardio de revisão.
- Permitir ativar/ordenar/parametrizar middlewares e `hashIgnore` (`README.md`, `*.Tests`) no `manifest.json` sem editar código-fonte do motor.

## Out of scope

- Auto-modificação automática dos parâmetros do middleware (`H2-006`).
- Execução concorrente de múltiplos ramos (`H2-004`).

## Tasks

- Definir `ILoopMiddleware`, `LoopContext` e o encadeamento ordenado no `GraphExecutor`.
- Implementar os 6 middlewares base listados no escopo com parâmetros configuráveis via manifesto.
- Medir em teste a redução de caracteres do prompt gerado frente ao prompt monolítico atual, garantindo que nenhum invariante de segurança seja perdido.
- Cobrir cada middleware com testes unitários isolados (incluindo piso de 30 créditos, `exitCode == 3` sem abrir `Repairer`, e rejeição determinística de evidência com caminho inexistente).

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Regras operacionais críticas (piso de créditos, pausa por prazo `exitCode 3`, validação de caminhos/evidências, compactação de saída de ferramenta) são aplicadas deterministicamente pelo pipeline de middleware e registradas no journal.
- O prompt de sistema do nó ativo contém apenas o contrato mínimo da execução, sem duplicar regras já garantidas pelo middleware.
