# H2-003: Composição Hierárquica, Subgrafos Modulares e Entidade de Objetivos

**Feature ID:** H2-003-composicao-hierarquica-subgrafos

## Goal

Permitir composição modular e hierárquica no manifesto: um grande objetivo (`objectives[]`) coordena um lote/DAG de specs, e qualquer nó do tipo `Subgraph` em um grafo pode invocar outro grafo (local ou importado de um módulo reutilizável) com contexto, orçamento e estado isolados.

## Scope

- Estender o manifesto para suportar:
  - `imports[]`: inclusão declarativa de bibliotecas reutilizáveis de `roleSets`, `graphs` e `middleware` (ex.: `templates/orchestrator/modules/*.json`), com validação contra ciclos de importação e colisão de nomes.
  - `objectives[]`: entidade de macro-nível contendo `id`, `goal`, `graph` (grafo do objetivo), `specs[]` (ou referência a lote), `creditBudget` agregado, `maxWallSeconds`, e política pós-objetivo (`postObjectiveGraph`, consumida em `H2-006`).
  - Nó `Subgraph` no `GraphExecutor`: recebe `targetGraph`, `inputBindings`, `budgetShare` (teto de créditos/chamadas herdado ou sobrescrito) e `outputBindings`, gravando estado em subdiretório hierárquico `.spec-engine/objectives/<objId>/<specId>/<nodePath>/`.
- Desacoplar o encadeamento rígido atual (`Engine.cs` exige que toda spec dependa da spec imediatamente anterior no array): permitir dependências explícitas em grafo acíclico dirigido (`dependencies[]` arbitrárias válidas).
- Implementar **Guarda Anti-Fragmentação de Diagnóstico** (`maxConsecutiveDiagnosticIterations` no manifesto/objetivo): quando o loop propõe iterações consecutivas somente diagnósticas sem avanço de código ou hipótese (como a cadeia `I15`–`I22`), o orquestrador bloqueia a abertura de novas specs burocráticas e redireciona para um subgrafo rápido de diagnóstico consolidado (`Diagnostic` com `engine_script`) ou pausa para decisão humana.
- Garantir isolamento de prova (`ContractHash`) por nível hierárquico e por camada (`code` vs. `experiments`): alterar uma spec de um objetivo ou um teste unitário não invalida conclusões de specs independentes ou checkpoints de experimentos cuja lógica executável não mudou.

## Out of scope

- Execução simultânea (multi-thread/multi-processo) de nós ou specs (`H2-004`).
- Auto-atualização do harness após o objetivo (`H2-006`).

## Tasks

- Implementar resolução de `imports[]` com detecção de ciclo e resolução de caminhos relativos seguros (`Paths.Inside`).
- Implementar execução recursiva de nós `Subgraph` no `GraphExecutor` com limite máximo de profundidade (`maxDepth`) e propagação estrita de orçamento de créditos e cancelamento.
- Remover a restrição de cadeia estritamente linear em `Engine.Validate`, substituindo por validação topológica de DAG (detecção de ciclos em `dependencies[]`).
- Criar testes em `SpecEngine.Tests` demonstrando: (a) um objetivo com 2 specs independentes + 1 spec de agregação; (b) invocação de subgrafo reutilizável importado; (c) rejeição de ciclo em `Subgraph` ou `dependencies`.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Manifestos podem importar `roleSets`/`graphs` externos e compor hierarquicamente `Objective -> Spec -> Subgraph`.
- O `ContractHash` de cada spec e objetivo permanece estável quando specs irmãs ou independentes são adicionadas.
