# Plano Arquitetural — SpecEngine Harness v2 (Orquestrador Modular, Hierárquico e Auto-atualizável)

## 1. Fundamentação na Literatura (2025–2026)

Este conjunto de especificações sintetiza descobertas empíricas recentes de engenharia de harnesses agênticos e as traduz diretamente para a arquitetura do **SpecEngine**:

1. **Harness²: Recursive Agent Harnessing for an Open World** (*arXiv:2610.14224*, out/2026)
   - Separa o **Execution Harness** ($\mathcal{H}$, que executa tarefas/specs) do **Improvement Harness** (fixo durante a execução do objetivo, atualizado depois com a experiência acumulada).
   - Decompõe o harness em componentes modulares: *system prompt* (mínimo), *guardrails*, *memory*, *skills*, *tool guidance*, *scripts*, *subagents* e *middleware plugin*.
   - Introduz o passo contrastivo **Propose → Probe → Compose** com recursão paralela ($k$ ramos) ou sequencial.
2. **Meta-Harness: End-to-End Optimization of Model Harnesses** (*arXiv:2603.28052*, mar/2026)
   - Otimiza o **código e políticas do harness** (não apenas texto de prompt), dando ao propositor acesso via filesystem aos **traços brutos de execução**, código-fonte anterior e pontuações — evitando resumos com perda (*lossy summaries*).
   - Mantém um arquivo populacional e uma **fronteira de Pareto** de harnesses avaliados (ganhos de acurácia com até 4× menos tokens de contexto).
3. **Harness Engineering: Anatomy, Architecture, and Evolution of Coding Agents** (*arXiv:2609.00006*, 2026)
   - Estudo de código-fonte de 11 harnesses de produção + Omnigent: define agente como `Modelo + Harness` (loop, ferramentas, gestão de contexto, controles de segurança, orquestração e superfícies de extensão). Reforça mover invariantes determinísticos para o runtime em vez de depender de instruções em texto livre.
4. **Darwin Gödel Machine (DGM, *arXiv:2505.22954*) & HyperAgents (DGM-H, *arXiv:2603.19461*)**
   - Auto-modificação aberta com arquivo de variantes e **validação empírica obrigatória** antes da promoção, prevenindo regressões silenciosas e convergência prematura.

---

## 2. Princípios de Design do Harness v2

1. **Máximo no loop agêntico determinístico, mínimo em arquivos de instrução:**
   - Regras de escopo, citações verificáveis, limites de crédito (ex.: pré-checagem de piso mínimo de 30 créditos antes de abrir sessão), compactação de contexto, retentativas transitórias, pausa cooperativa por prazo (`exit code 3`) e validação de árvore limpa vivem em **middleware e guardas de transição em C#**, não em parágrafos longos de `protocolo.md` ou `spec.md`.
2. **Manifesto declarativo para loop, papéis e grafos de transição:**
   - O `manifest.json` define conjuntos reutilizáveis de **papéis customizados (`roleSets`)** e **grafos de transição (`graphs`)** com nós tipados (agente, gate determinístico, fan-out paralelo, fan-in/join, subgrafo) e arestas com guardas tipadas.
3. **Modularidade e hierarquia:**
   - Grandes objetivos (`objectives[]`) agrupam DAGs de specs; cada nó de um grafo pode invocar um subgrafo filho com orçamento e estado isolados.
4. **Paralelismo nativo e seguro:**
   - Remove o bloqueio linear obrigatório (`spec` depende apenas da anterior) e o lock global único: suporta escalonamento DAG (`maxConcurrency`), execução paralela de ramos disjuntos ou `git worktree` isolados, com merge determinístico no nó de join.
5. **Auto-atualização limitada pós-objetivo com replay opcional do último lote:**
   - Após concluir (ou estagnar em) um grande objetivo, um **Subgrafo de Melhoria** inspeciona os traços brutos, propõe ajustes apenas nas **superfícies mutáveis** declaradas em `metaPolicy` (nunca enfraquecendo gates ou tetos de segurança), valida em sandbox/worktree e, se necessário, **reexecuta o último lote de specs** para provar ganho na fronteira de Pareto antes de promover ou fazer rollback.

---

## 3. Problemas reais do Orquestrador atual resolvidos neste plano

Com base na execução real do loop `DIST` (56 specs, 5.154 créditos), o plano integra correções estruturais para todos os gargalos operacionais observados:

| Problema observado na execução atual | Onde é resolvido no Harness v2 | Mecanismo determinístico |
|---|---|---|
| **Commit final bloqueado por `InitiallyClean` / `owned-writes.json`** (ex.: `DIST-I22z-analise` travada após edição/commit humano) | `H2-002` + `H2-007` | Pré-checagem de árvore limpa **antes** do nó gastar créditos + reconciliação automática quando o arquivo já foi commitado identicamente + comando CLI `reconcile-writes` para destravar sem reexecutar a spec. |
| **Crash com `IOException` por piso de 30 créditos da CLI do Copilot** (ex.: `DIST-I06d` em 694,09/700) | `H2-002` | `CreditFloorGuardMiddleware` bloqueia preventivamente antes de abrir sessão e transiciona para estado tipado `InsufficientCredits` (sem erro de comunicação). |
| **Acoplamento entre ajuste de código e gate pesado de 4h** (ex.: `DIST-I06d` refazendo experimentos após finding do Reviewer) | `H2-001` + `H2-002` | Grafo com **verificação em estágios**: `implement -> fast-gates (build/testes) -> code-review -> heavy-gates (experimentos) -> done`, evitando rodar horas de GPU antes de o código estar aprovado. |
| **Invalidação acidental de cache/checkpoints e timeout destrutivo** | `H2-002` + `H2-003` | `hashIgnore` declarativo (`README.md`, `*.Tests`), `CooperativeDeadlineMiddleware` (`exitCode == 3` pausa sem acionar `Repairer`) e separação de cache entre código e experimentos. |
| **Falsa aparência de deadlock em gates longos** (ex.: `0/723` durante baselines) | `H2-002` + `H2-007` + `H2-008` | Protocolo padronizado de heartbeat/progresso (`progress.json` / `[PROGRESSO] n/m`), distinguindo processo ativo de travamento real na CLI e via streaming SSE no `ReportServer`. |
| **Auditoria textual cara em specs `*z-analise`** (ex.: `DIST-I06z` 767 créditos conferindo hashes SHA-256 em prosa) | `H2-002` | `InvariantVerifierMiddleware` valida deterministicamente caminhos, SHA-256 e JSON Pointers contra `runs/` no loop, tirando esse trabalho braçal do LLM Reviewer. |
| **Micro-fragmentação em diagnósticos** (ex.: 8 iterações `I15`–`I22` para depurar 1 nó `ProtectedLog`) | `H2-003` | Guarda anti-fragmentação: colapsa diagnósticos consecutivos sem progresso de hipótese em um subgrafo rápido (`Diagnostic` com `engine_script`) ou pausa para revisão humana. |
| **Loop preso contra restrição de hardware inviável em `authorityFiles`** (ex.: CUDA+FP64 obrigatório na GTX 1650) | `H2-006` | Detecção de inviabilidade recorrente nos traços gera uma **Proposta de Emenda de Autoridade** estruturada com aprovação humana explícita, em vez de ciclar indefinidamente. |

---

## 4. Mapa das Especificações (`H2-001` a `H2-008`)

| Spec | Foco | Dependências |
|---|---|---|
| `H2-001-manifest-roles-grafo` | Contrato declarativo no manifesto: `roleSets`, `graphs`, arestas com guardas e validador estático de grafo | — |
| `H2-002-middleware-regras-no-loop` | Pipeline `ILoopMiddleware`, invariantes programáticos no loop e geração mínima de prompts a partir do contrato | `H2-001` |
| `H2-003-composicao-hierarquica-subgrafos` | Composição modular de subgrafos, importação de templates e entidade `objectives[]` (lotes de specs) | `H2-001`, `H2-002` |
| `H2-004-paralelismo-dag-isolamento` | Escalonador DAG com `maxConcurrency`, fan-out/fan-in (incluindo Propose-Probe-Compose) e isolamento por escopo/`git worktree` | `H2-003` |
| `H2-005-tracos-arquivo-e-pareto` | Armazenamento de traços brutos acessíveis ao propositor, versionamento do harness e fronteira de Pareto | `H2-002`, `H2-004` |
| `H2-006-auto-atualizacao-pos-objetivo` | Loop de melhoria pós-objetivo com `metaPolicy` (limites estritos), replay do último lote de specs e promoção/rollback | `H2-005` |
| `H2-007-observabilidade-cli-migracao` | CLI (`graph-validate`, `run-objective`, `harness-archive`, `reconcile-writes`), compatibilidade v1 e template `manifest.v2.base.json` | `H2-006` |
| `H2-008-centro-controle-report-server` | Evolução do `ReportServer` como Centro de Controle independente (SSE, controle supervisionado via CLI allowlisted, caixa de aprovações e auditoria) | `H2-007` |
