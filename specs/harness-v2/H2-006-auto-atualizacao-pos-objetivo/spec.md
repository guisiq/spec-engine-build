# H2-006: Perfil Reutilizável de Otimização de Harness em Grafos

**Feature ID:** H2-006-auto-atualizacao-pos-objetivo

## Goal

Fornecer templates testados de papéis e grafos para otimização adaptativa do harness, usando somente os contratos declarativos e as capacidades genéricas do SpecEngine (`roleSets`, `graphs`, `Agent`, `Decision`, `Gate`, `Subgraph`, imports, traços, arquivo de harnesses e isolamento). O otimizador deve ser um papel opcional dentro de um grafo, selecionado quando a cadeia de tarefas longas e semelhantes tornar provável que o benefício de reuso compense o custo e o risco de otimizar.

Esta spec **não** adiciona ao código do orquestrador um auto-updater, `MetaPolicy`, `MetaPolicyGuard`, runner pós-objetivo, gatilho semântico ou regra embutida de promoção. O motor executa grafos declarados; a elegibilidade, proposta, validação, seleção e promoção são representadas e testadas como composição desses grafos e papéis. Um ponto de composição pós-objetivo já suportado por objetivos é apenas uma referência genérica a grafo, sem semântica especial de autoatualização.

## Scope

- Criar templates importáveis e versionados em `templates/orchestrator/roles/` e `templates/orchestrator/graphs/`:
  - Role `HarnessOptimizer`: lê traços e arquivo por ferramentas somente-leitura, resume causas recorrentes, estima benefício/reuso, e emite uma proposta estruturada para uma superfície explicitamente autorizada. Não recebe permissão para alterar código do motor, gates, avaliadores ou autoridade.
  - Grafo `harness-optimization`: compõe etapas comuns de consulta de evidências, decisão de elegibilidade, proposta, validação, probe isolado e decisão de arquivo/seleção. Pode ser chamado por `Subgraph` dentro de um grafo de objetivo; não é iniciado por um serviço especial no motor.
  - Os templates devem usar apenas contratos de role, schema de saída, ferramentas, nós, guardas e arestas suportados pelo manifesto. Limites e thresholds são dados/parâmetros do template/grafo, não novos tipos de política codificados no orquestrador.
- No grafo de exemplo, usar um nó `Decision` determinístico e de baixo custo antes de invocar o role de otimização:
  - Considerar o tamanho/custo das execuções, evidências de tarefas passadas do mesmo `workloadProfile`/família, similaridade declarada ou validada e número esperado de execuções futuras semelhantes.
  - Estimar o benefício agregado esperado do reuso e compará-lo com créditos/tempo de análise, probe e revisão, incluindo uma margem configurável para incerteza e risco de regressão.
  - Se a elegibilidade não for satisfeita, seguir diretamente o fluxo normal sem chamar o role otimizador nem executar probes. Não basta uma condição `AfterObjective` ou `Always` para iniciar a otimização.
- O papel de otimização deve ter acesso de leitura a `traces.*` e ao `HarnessArchive`, e produzir saída tipada contendo evidências, escopo de workload, estimativa de reuso, custo previsto, benefício esperado, proposta e justificativa de elegibilidade. Um `Decision`/`Gate` genérico decide os próximos ramos; o LLM não pode forçar a execução ou promoção.
- Validar candidatos em isolamento por meio dos mecanismos genéricos de graph/worktree e dos gates declarados. Comparar qualidade, confiabilidade, custo e tempo com o snapshot-base; rejeitar qualquer regressão de gates obrigatórios ou critérios imutáveis. Arquivar candidato aprovado associado ao perfil de workload correspondente, sem substituir globalmente configurações para tarefas não relacionadas.
- Restrições de autoridade, caminhos graváveis, orçamento, sandbox e gates continuam sendo governadas pelas capacidades genéricas já existentes. Se uma proposta exigir mudança nessas restrições, o grafo encaminha um pedido tipado à revisão humana; o motor não implementa uma exceção de autoatualização.
- Testar os templates como artefatos executáveis: importação, validação estática e execução de ponta a ponta com `FakeRunner`/fixtures, cobrindo caminho de otimização ignorado, elegível, candidato aprovado, candidato rejeitado e falha de probe.

## Out of scope

- Implementar auto-otimização específica, gatilhos pós-objetivo, cálculo de ROI, promoção ou rollback como serviços/classes/callbacks especiais do motor.
- Auto-modificação do próprio orquestrador, dos gates, avaliadores, arquivos de autoridade, limites de segurança ou orçamentos máximos.
- Tornar o perfil `HarnessOptimizer` obrigatório para todas as execuções.
- Visualização do histórico de perfis/candidatos no painel web (`H2-007`/`H2-008`).

## Tasks

- Criar o template de role `HarnessOptimizer` com capabilities mínimas (`Read`, `Propose`/`Meta` e `Write` somente se necessário para um workspace de candidato isolado), `allowedTools` somente-leitura para traços/arquivo e `outputSchemaId` estrito.
- Criar um grafo importável de otimização que use nós genéricos e tenha caminhos explícitos `skip`, `probe`, `accept` e `reject`; o candidato nunca escreve diretamente no harness ativo.
- Fornecer fixture de grafo de objetivo longo com várias tarefas da mesma família e fixture de objetivo curto/único, incluindo custos e métricas observadas no `TraceStore`/`HarnessArchive`.
- Adicionar testes em `SpecEngine.Tests` que provem:
  - os templates importam e passam em `Engine.Validate`/`GraphValidator`, enquanto templates inválidos (role/tool/schema inexistente, ciclo sem limite ou superfície gravável fora do escopo de candidato) são rejeitados;
  - um objetivo curto ou sem reuso semelhante toma o caminho `skip` e não invoca `HarnessOptimizer`, probe ou consumo de orçamento de otimização;
  - uma cadeia longa com reuso provável suficiente invoca o role, mas a decisão de elegibilidade é reproduzível e sujeita aos limites do grafo;
  - candidato sem ganho, com regressão ou com probe falho é rejeitado sem alterar o perfil ativo;
  - candidato aprovado é arquivado e associado somente ao `workloadProfile` correspondente, preservando o snapshot anterior e a trilha de auditoria;
  - nenhuma classe/serviço especial de autoatualização, cálculo de ROI ou promoção é introduzida no motor; o comportamento demonstrado decorre do grafo e dos papéis declarados.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- Templates de role e grafo são importáveis, validados e executáveis por mecanismos genéricos do SpecEngine, sem branch/callback/serviço de autoatualização hardcoded no motor.
- O grafo demonstra que otimização é ignorada quando o benefício esperado não compensa custo/risco e favorecida quando há cadeia longa e reuso provável de tarefas semelhantes.
- Candidatos só são selecionados após probe isolado e decisão baseada em evidências; a seleção permanece vinculada ao perfil de workload e é auditável no arquivo.
- Nenhum caminho permite que o papel modifique o motor, os gates obrigatórios, os avaliadores, os arquivos de autoridade ou os limites de segurança/orçamento.
