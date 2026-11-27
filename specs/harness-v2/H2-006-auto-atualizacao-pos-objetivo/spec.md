# H2-006: Auto-atualização Limitada Pós-Objetivo e Reexecução do Último Lote

**Feature ID:** H2-006-auto-atualizacao-pos-objetivo

## Goal

Implementar a recursão de nível de harness de *Harness²* (*arXiv:2610.14224*) e *HyperAgents* (*arXiv:2603.19461*): após a execução de um grande objetivo, acionar um subgrafo de melhoria fixo que analisa os traços brutos, propõe atualizações estritamente dentro dos limites configurados (`metaPolicy`) e, quando necessário, reexecuta o último lote de specs em sandbox/worktree para validar ganhos antes de promover ou reverter.

## Scope

- Definir `MetaUpdatePolicy` (`metaPolicy`) no manifesto:
  - `enabled`: booleano explícito (padrão `false`).
  - `trigger`: `AfterObjective` | `OnObjectiveStall` | `Always`.
  - `mutableSurfaces[]`: lista explícita do que o loop de melhoria pode alterar (ex.: `roles.*.escalation`, `middleware.*`, `graphs.<id>.edges`, `contextChars`, `maxToolCalls`, `parallelism.maxConcurrency`).
  - `immutableSurfaces[]`: superfícies estritamente bloqueadas contra auto-modificação (sempre inclui `verification` / gates obrigatórios, `authorityFiles`, `creditBudget` teto máximo, `sandboxImage`, `metaPolicy` e limites de segurança).
  - `maxDeltaCreditBudget`: teto absoluto de créditos para o ciclo de auto-atualização.
  - `rerunLastBatchPolicy`: `Never` | `OnRegressionOrStall` | `Always`, com suporte a subconjunto de replay ou lote completo do último objetivo.
  - `requireHumanApprovalFor[]`: lista de alterações que pausam para aprovação explícita (ex.: mudança em código C# do harness, criação de novo papel com `Write` ou proposta de emenda em `authorityFiles`).
- Suportar **Detecção de Inviabilidade Estrutural e Proposta de Emenda de Autoridade**: quando o `TraceStore` registrar falhas recorrentes causadas por restrições externas de hardware/protocolo (ex.: orçamento incompatível com throughput medido no dispositivo obrigatório), o subgrafo de melhoria emite uma `AuthorityAmendmentProposal` tipada e pausa aguardando aprovação humana explícita, em vez de gastar créditos ciclando indefinidamente contra uma restrição impossível.
- Implementar o ciclo **Propose → Validate → Probe (Replay do último lote) → Promote / Rollback**:
  1. **Propose:** Subgrafo de melhoria (que permanece **fixo** durante a execução do objetivo) lê os traços brutos (`traces.*`) e o `HarnessArchive`, e propõe um patch estruturado no harness candidato.
  2. **Validate:** `MetaPolicyGuard` rejeita deterministicamente qualquer patch que toque superfícies imutáveis, enfraqueça critérios/gates ou falhe em `Engine.Validate` / testes unitários.
  3. **Probe (Reexecução controlada):** Se configurado ou se o último lote teve falhas/bloqueios/alto retrabalho, reexecuta o último lote de specs em `git worktree` isolado usando o harness candidato, medindo o vetor de métricas completo.
  4. **Promote / Rollback:** Compara o candidato com a fronteira de Pareto em `HarnessArchive`; promove somente se não houver regressão de segurança/taxa de aprovação e houver ganho mensurável (ou recuperação de specs bloqueadas). Caso contrário, descarta o candidato e mantém a versão anterior intacta, registrando a lição no arquivo.

## Out of scope

- Alteração irrestrita de código-fonte do motor fora de `mutableSurfaces` ou auto-modificação da própria `metaPolicy` (explicitamente proibido por segurança).
- Visualização de histórico de promoções no painel web (`H2-007`).

## Tasks

- Implementar `MetaUpdatePolicy`, `MetaPolicyGuard` e validação estrita de superfícies mutáveis vs. imutáveis no manifesto.
- Implementar `PostObjectiveImprovementRunner` orquestrando o subgrafo de melhoria, validação estática, replay isolado do último lote de specs e decisão de promoção/rollback no `HarnessArchive`.
- Criar testes de segurança e regressão em `SpecEngine.Tests` provando que:
  - tentativas de alterar `verification`, `metaPolicy` ou elevar `creditBudget` acima do teto são bloqueadas deterministicamente;
  - uma atualização válida que corrige falha do último lote (ex.: ajuste de escalonamento, middleware ou guarda de grafo) passa no replay e é promovida;
  - uma atualização que piora métricas ou falha no replay sofre rollback automático sem corromper o estado do objetivo.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- O ciclo pós-objetivo atualiza o harness somente dentro de `mutableSurfaces`, reexecuta o último lote quando acionado pela política e executa promoção ou rollback de forma 100% auditável no `HarnessArchive`.
- Nenhuma tentativa de modificar superfícies imutáveis consegue passar pelo `MetaPolicyGuard`.
