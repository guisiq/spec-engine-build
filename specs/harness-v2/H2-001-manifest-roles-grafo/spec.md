# H2-001: Manifesto Declarativo, Conjuntos de Papéis e Grafos de Transição

**Feature ID:** H2-001-manifest-roles-grafo

## Goal

Substituir o enum fixo de 5 papéis (`Implementer`, `Repairer`, `Reviewer`, `Architect`, `Analyst`) e a máquina de estados rígida em `Engine.cs` por definições declarativas no `manifest.json`: conjuntos personalizados de papéis (`roleSets`) e grafos dirigidos de transição (`graphs`) validados estaticamente antes da execução.

## Scope

- Definir contratos em `SpecEngine/Contracts.cs` (ou novo `GraphContracts.cs`) para:
  - `RoleDefinition`: `id`, `capabilities` (`Read`, `Write`, `Verify`, `Propose`, `Meta`), `allowedTools`, `outputSchemaId`, `model`, `escalation[]`, `maxAiCredits`, `experimental`, `promptTemplateRef` (opcional e mínimo).
  - `RoleSetDefinition`: agrupamento nomeado e reutilizável de `RoleDefinition[]` com herança opcional (`extends`).
  - `GraphDefinition`: `id`, `roleSet`, `entryNode`, `terminalNodes[]`, `nodes[]` e `edges[]`.
  - `GraphNode`: tipos `Agent` (executa um papel do `roleSet`), `Gate` (executa lista de `verifyIds`), `Decision` (avalia predicado determinístico), `Subgraph` (reservado para `H2-003`), `FanOut` / `FanIn` (reservado para `H2-004`).
  - `GraphEdge`: `from`, `to`, `priority`, `guard` tipado (`verdict == Pass|Repair|Blocked`, `gateOk == true|false`, `exitCode == 3`, `nodeVisits < N`, `remainingCredits >= X`, `openFindings == 0`, etc.).
- Implementar `GraphValidator` acionado por `Engine.Validate(manifest)`:
  - Rejeitar nós inalcançáveis a partir de `entryNode`, referências a papéis/ferramentas/gates inexistentes, prioridades ambíguas sem fallback e ciclos sem guarda de teto (`maxVisits` ou `creditBudget`).
- Implementar `GraphExecutor` básico (execução sequencial determinística nó a nó) registrando cada transição no journal (`NodeEntered`, `EdgeTaken`, `NodeCompleted`).

## Out of scope

- Execução paralela de ramos (`H2-004`).
- Subgrafos aninhados e objetivos hierárquicos (`H2-003`).
- Remoção imediata dos contratos v1 (retrocompatibilidade completa em `H2-007`).

## Tasks

- Criar os modelos declarativos de `RoleSetDefinition`, `GraphDefinition`, `GraphNode`, `GraphEdge` e `EdgeGuard` com serialização JSON estrita (`UnmappedMemberHandling.Disallow`).
- Implementar `GraphValidator` com diagnóstico claro indicando nó/aresta inválido.
- Implementar `GraphExecutor` executando o grafo padrão equivalente ao fluxo atual (`implement -> verify -> review -> final_verify -> done`) e um grafo customizado (ex.: `plan -> implement -> verify -> audit -> done`).
- Adicionar testes unitários em `SpecEngine.Tests` cobrindo validação de ciclos sem teto, nós inalcançáveis, papéis customizados e execução de transições com guardas.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Um manifesto com `roleSets` customizados e `graphs` com guardas tipadas passa em `SpecEngine.Cli validate` e executa as transições esperadas em testes determinísticos com `FakeRunner`.
- Grafos com ciclo não limitado, nó inalcançável ou papel inexistente falham em `Engine.Validate` com mensagem específica.
