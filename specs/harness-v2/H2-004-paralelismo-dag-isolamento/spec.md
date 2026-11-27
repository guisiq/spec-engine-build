# H2-004: Paralelismo em DAG, Fan-Out/Fan-In e Isolamento de Workspace

**Feature ID:** H2-004-paralelismo-dag-isolamento

## Goal

Habilitar execução paralela segura de specs independentes e de ramos dentro de um grafo (incluindo o padrão *Propose-Probe-Compose* paralelo de *Harness²*), eliminando o gargalo do lock único de processo e garantindo isolamento de escritas por escopo disjunto ou `git worktree`.

## Scope

- Implementar `DagScheduler` configurável no manifesto (`parallelism`: `maxConcurrency`, `isolationMode: DisjointRoots | GitWorktree`, `failFast`).
- Suportar nós `FanOut` e `FanIn` no `GraphExecutor`:
  - `FanOut`: dispara $k$ subgrafos ou papéis em paralelo (ex.: $k$ propostas contrastivas para o mesmo problema ou $N$ specs independentes de um objetivo), respeitando `maxConcurrency` e cotas de crédito por ramo.
  - `FanIn`: aguarda conclusão dos ramos (`All`, `Quorum`, `FirstPass`) e aplica uma estratégia determinística ou um nó compositor (`Compose`) para selecionar/combinar saídas.
- Isolamento de escrita:
  - Modo `DisjointRoots`: valida estaticamente antes de disparar em paralelo que os `writableRoots` efetivos de ramos concorrentes não se sobrepõem; se houver interseção, serializa automaticamente os ramos conflitantes.
  - Modo `GitWorktree`: cria um `git worktree` temporário por ramo paralelo, executa o subgrafo/gates isoladamente e aplica merge/cherry-pick controlado no `FanIn` (falhando de forma limpa em caso de conflito, sem sujar o branch principal).
- Tornar o `Store` e o `Journal` seguros para concorrência (locks granulares por spec/ramo em vez de lock global único para todo `.spec-engine`).

## Out of scope

- Agendamento distribuído em múltiplas máquinas (escopo é paralelismo local multi-ramo/worktree).
- Seleção evolutiva do harness na fronteira de Pareto (`H2-005` / `H2-006`).

## Tasks

- Refatorar `Store.Lock()` para suportar locks granulares por escopo (`objective/spec/branch`) e gravação concorrente segura no journal.
- Implementar `DagScheduler` com semáforo de `maxConcurrency`, validação de disjunção de `writableRoots` e fallback automático para serialização quando dois ramos competem pelo mesmo arquivo.
- Implementar o provedor de isolamento `GitWorktree` com limpeza garantida (`finally`) de worktrees temporários e validação de merge no `FanIn`.
- Adicionar testes em `SpecEngine.Tests` verificando: (a) 3 specs independentes executadas em paralelo com redução de tempo de parede; (b) `FanOut` ($k=3$) + `FanIn` compositor; (c) bloqueio/serialização automática quando há sobreposição de `writableRoots`; (d) isolamento real via `git worktree` em repositório temporário de teste.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Um objetivo com specs independentes executa concorrentemente até `maxConcurrency` sem corrupção de journal ou `owned-writes.json`.
- Ramos paralelos com escrita em `GitWorktree` isolam alterações e integram o ramo vencedor no `FanIn` de forma determinística.
