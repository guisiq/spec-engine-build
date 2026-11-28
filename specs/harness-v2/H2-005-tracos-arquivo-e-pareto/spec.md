# H2-005: Traços Brutos de Execução, Arquivo de Harnesses e Fronteira de Pareto

**Feature ID:** H2-005-tracos-arquivo-e-pareto

## Goal

Construir a camada de memória operacional exigida por *Meta-Harness* (*arXiv:2603.28052*) e *Darwin Gödel Machine* (*arXiv:2505.22954*): persistir traços brutos navegáveis via filesystem para cada execução de objetivo e manter um arquivo versionado de configurações de harness avaliadas em uma fronteira de Pareto multiobjetivo. A memória deve permitir que grafos e papéis reutilizáveis consultem evidências de tarefas semelhantes e comparem o custo de otimizar com o benefício provável de reutilizar um candidato, sem introduzir um fluxo de autoatualização embutido no motor.

## Scope

- Implementar `TraceStore` em `.spec-engine/traces/<objectiveId>/<runId>/`:
  - Gravar traços estruturados e brutos por nó/ramo: entradas, chamadas de ferramentas e tempos, saídas dos gates, findings abertos/resolvidos, créditos consumidos, razão de parada, rejeições de middleware e diffs aplicados.
  - Preservar metadados de workload fornecidos pelo objetivo/grafo (por exemplo, `workloadProfile`, `taskFamily` e `runId`) para que grafos possam agrupar execuções comparáveis. Não inferir nem impor uma taxonomia global de tarefas no motor.
  - Expor ferramentas de leitura somente-leitura no `ToolBroker` (`traces.list`, `traces.read`, `traces.search`) com paginação e redação de segredos, permitindo que o papel de melhoria inspecione traços brutos seletivamente (sem depender apenas de resumos com perda).
- Implementar `HarnessArchive` em `.spec-engine/harness-archive/`:
  - Versionar cada snapshot imutável do harness (`harnessHash`: grafo, `roleSets`, configuração de middlewares, políticas de loop e scripts auxiliares) junto com seu vetor de métricas empíricas por objetivo (`passRate`, `creditsSpent`, `totalRetries`, `wallSeconds`, `gateFailures`).
  - Registrar, sem acoplar semântica ao motor, o escopo/workload ao qual o snapshot se aplica, seu snapshot pai, custo de criação e validação do candidato e execuções observadas com esse perfil. Manter evidência de workload por perfil para permitir estimar reuso e benefício em execuções futuras semelhantes.
  - Implementar cálculo determinístico da **fronteira de Pareto** (`ParetoFrontier`) e detecção de dominância/regressão entre versões do harness.
- Garantir que o arquivo de harnesses seja append-only e auditável, permitindo rollback instantâneo para qualquer versão anterior da fronteira.
- O arquivo é memória e fonte de evidências para grafos/papéis declarados no manifesto; ele não seleciona, ativa ou promove automaticamente um harness por conta própria.

## Out of scope

- Geração automática de mutações do harness e reexecução de lotes (`H2-006`).
- Interface visual web da fronteira de Pareto (`H2-007`).

## Tasks

- Criar `TraceStore` integrado ao `GraphExecutor` e às ferramentas `traces.*` no `ToolBroker` com redação obrigatória de segredos.
- Implementar `HarnessSnapshot`, `HarnessMetrics`, `HarnessArchive` e o algoritmo de fronteira de Pareto com testes determinísticos (empates, dominância estrita, proteção contra regressão de `passRate`).
- Adicionar testes para persistência e consulta de metadados de workload, custos de candidatos e histórico de reuso, sem heurísticas específicas de autoatualização no `TraceStore` ou no `HarnessArchive`.
- Garantir que os traços registrem separadamente custo de LLM (créditos) e custo de gates (tempo de parede / pausas por prazo), evitando que otimizações futuras confundam lentidão de gate com erro de agente.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Ao concluir um objetivo, o `TraceStore` contém os traços brutos pesquisáveis via `traces.*` sem vazar segredos.
- O `HarnessArchive` calcula corretamente a fronteira de Pareto e identifica regressões entre versões candidatas e a versão ativa.
- Um grafo genérico consegue recuperar evidências por perfil de workload e comparar custo de otimização, reuso e resultados, enquanto a decisão de executar, promover ou reverter permanece fora do motor e é expressa no próprio grafo.
