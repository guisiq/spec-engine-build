# Funcionamento Base do Orquestrador (`templates/orchestrator`)

Esta pasta reúne o kit de funcionamento base do **SpecEngine** para configurar, validar e operar loops autônomos de especificações e experimentos.

## 1. Estrutura desta pasta

| Arquivo | Papel |
|---|---|
| `manifest.base.json` | Manifesto de referência com governança de papéis, escalonamento, `specProfiles`, servidores MCP e configuração do loop autônomo já atualizados para a geração **MAI Code 2** (`mai-code-2`, `mai-code-2-flash`) e **Gemini 4** (`gemini-4-argon`, `gemini-4-carbon`, `gemini-4-hydrogen`, `gemini-4-neon`). |
| `protocolo.base.md` | Protocolo operacional base definindo raízes permitidas/protegidas, uso de `engine_script`, contrato de experimentos (`experiment.json` / `result.json`), observabilidade (`progress.json`, `checkpoint.json`, `gate-events.jsonl`) e tratamento de prazos do gate. |
| `analysis-template.md` | Template parametrizado (`{{ITERATION}}`, `{{SPEC_ID}}`, `{{NEXT_ITERATION}}`, `{{PROPOSAL_FILE}}`) utilizado pelo `LoopPlanner` ao criar automaticamente a spec `<PREFIX><NN>z-analise` de cada iteração. |
| `gates/dotnet-solution.cs` | Gate base para restaurar (`--locked-mode`), compilar em `Release` e testar a solução principal de código. Grava `gate-events.jsonl` em `SPEC_GATE_EVENTS_DIR` (ex.: `research/<projeto>/runs`) ou em `<cwd>/runs/` se existir; caso contrário o registro fica desativado. |
| `gates/research-experiments.cs` | Esqueleto de gate com controle de prazo global (`RESEARCH_GATE_BUDGET_SECONDS`), margem de segurança, eventos JSONL (`<SPEC_RESEARCH_ROOT>/runs/gate-events.jsonl`, com `stdout.log`/`stderr.log` por execução) e retorno com código `3` para pausa cooperativa sem perda de checkpoint. Contém a implementação de referência `GateEvents`/`GateStep`. |
| `sandbox/Dockerfile` | Dockerfile base para a imagem imutável do `engine_script` (execução de scripts diagnósticos C# em contêiner sem rede e raiz somente leitura). |

---

## 2. Catálogo e Política de Modelos (MAI Code 2 + Gemini 4)

Os modelos configurados no `manifest.base.json` e no manifesto ativo seguem a divisão abaixo:

### Papéis padrão (`roles`)

| Papel | Modelo inicial | Escalonamento (`escalation`) | Racional |
|---|---|---|---|
| **Implementer** / **Repairer** | `mai-code-2` | `afterCalls: 4` → `gemini-4-hydrogen`<br>`afterCalls: 8` → `gemini-4-neon` | `mai-code-2` foca em geração e reparo rápido de código/testes; se a spec exigir múltiplas tentativas, escala para modelos Gemini 4 de raciocínio mais pesado. (O `Repairer` herda o contador e os degraus do `Implementer`.) |
| **Reviewer** | `mai-code-2-flash` | `afterCalls: 2` → `gemini-4-argon` | Revisão rápida inicial com `mai-code-2-flash` e auditoria detalhada com `gemini-4-argon` a partir da 3ª revisão da mesma spec. |
| **Architect** | `gemini-4-carbon` | `afterCalls: 2` → `gemini-4-neon` | Desenho arquitetural e arbitragem estrutural com janela ampla. |
| **Analyst** | `gemini-4-carbon` | `afterCalls: 2` → `gemini-4-neon` | Investigação de falhas repetidas (nó `analyst` do grafo) com dados reais de `runs.*`. |

### Perfis por Spec (`specProfiles`)

1. **`contexto-grande`** (`contextChars: 960000`, `maxToolCalls: 800`, `creditBudget: 1200`):
   - Voltado a specs `*z-analise` que inspecionam múltiplos `result.json` e `registry.jsonl`.
   - Usa `gemini-4-carbon` (com escalonamento para `gemini-4-neon` no Implementer/Analyst) e `gemini-4-argon` no Reviewer.
2. **`contexto-grande-economico`** (`contextChars: 480000`, `maxToolCalls: 800`, `creditBudget: 2400`):
   - Voltado a specs longas de implementação/execução experimental.
   - Usa `mai-code-2-flash` → `mai-code-2` → `gemini-4-hydrogen` na implementação, `mai-code-2-flash` → `gemini-4-argon` na revisão e `gemini-4-carbon` na análise.
3. **`replanejamento`** (`contextChars: 480000`, `maxToolCalls: 800`, `creditBudget: 1900`):
   - Voltado a replanejamentos e revisões globais, com mais créditos e modelos de raciocínio. Arquivos de autoridade continuam somente leitura para agentes (`authorityWrites` não é suportado).
   - Usa `gemini-4-neon` em Implementer, Reviewer e Analyst.

---

## 3. Ciclo de Vida de uma Spec no SpecEngine

```text
implement (Implementer) ──► verify (gates; fast_verify/heavy_verify se houver estágios)
      ▲                         │
      │  Falha do gate / Repair │ gates OK
      └─────────────────────────┤
                                ▼
                       review (Reviewer independente, somente leitura)
                                │ Pass
                                ▼
                  final_verify (reexecução dos gates) ──► addenda ──► done
                                │ falha                     │ falha
                                └──────────────► implement ◄┘
```

Existe um único fluxo de execução, o **grafo**. Sem `roleSets`/`graphs`/`objectives`, o motor deriva o `default-flow` acima; um manifesto com grafos próprios (reparo, `gate_audit`, `analyst`, subgrafos, fan-out) usa a mesma máquina. O nó `Addendum` executa somente os adendos registrados para a spec atual; seu resultado tem `gateOk` como um gate e falhas seguem a aresta de reparo. Coloque-o depois das escritas e antes do terminal `done`. O laço de reparo é limitado por `maxVisits`/`maxCalls`/`creditBudget` (regra 4). Achados de qualquer papel entram no **ledger** único da spec (`ledger.json`) e voltam ao próximo agente como "ACHADOS ABERTOS"; as escritas do motor são registradas em `owned-writes.json` e só elas entram no commit automático.

### Regras críticas de operação para evitar bloqueios

1. **Separação entre código compartilhado e execução longa:**
   - Qualquer alteração em diretórios listados em `dependsOn` altera o `DIST_RUN_KEY` dos experimentos e invalida checkpoints anteriores.
   - Estabilize mudanças em bibliotecas compartilhadas (`lib/dotnet`) em uma spec própria antes de rodar specs com experimentos de várias horas.
2. **Proteção de escrita (`owned-writes.json`):**
   - Com `autoCommit: true`, o SpecEngine só commita arquivos que estavam limpos no Git antes da primeira escrita do agente naquela spec (`InitiallyClean == true`).
   - Se precisar editar manualmente um arquivo que uma spec em andamento vai tocar, faça commit da sua edição manual **antes** de iniciar/retomar o `SpecEngine.Cli`.
3. **Pausa cooperativa por prazo do gate (Exit Code `3`):**
   - Quando o tempo restante do gate chega a `RESEARCH_GATE_MARGIN_SECONDS` (padrão 600 s), o experimento salva `checkpoint.json` + `progress.json` e encerra como `interrupted` (`stoppedBy: gate-deadline`).
   - Não edite o código do experimento quando o gate parar por prazo: basta rodar novamente a verificação para retomar da mesma chave.
4. **⚠️ Limites de nós em ciclos de reparo (`maxCalls` / `maxVisits`):**
   - `maxCalls` de um nó `Agent` é contado por execução do grafo, **antes** de invocar o agente. Ao estourar, o executor lança `InvalidOperationException: No '<id>' excedeu maxCalls.` e a execução termina como `RunFailed`: não segue para `blocked` e não há veredito, mas os créditos já foram gastos. O mesmo vale para `maxVisits` (`excedeu maxVisits`).
   - Todo nó que fica **dentro** do ciclo `repair → gate → … → repair` é revisitado a cada reparo. Isso vale para `review`, `analyst`, `gate` e `final_gate`. Com `review.maxCalls: 1`, qualquer veredito `Repair` do revisor derruba a execução na revisão seguinte.
   - Regra ao elaborar o manifesto: para cada nó `Agent` do ciclo, use `maxCalls >= repair.maxCalls + 1`. Use também `graph.maxVisits` (ou `node.maxVisits`) maior ou igual ao maior desses valores, porque `maxVisits` limita as visitas **por nó**.
   - Exemplo coerente: `repair.maxCalls: 6`, `review.maxCalls: 7`, `analyst.maxCalls: 7` (se estiver no ciclo), `maxVisits: 7`. Confira também se `creditBudget` comporta o número de voltas permitido.
   - Nós fora do ciclo (por exemplo `architect` e `implement` na entrada) podem manter `maxCalls: 1`.
   - `maxCalls`/`maxVisits` recomeçam a cada execução. Para um teto **persistente por papel e spec** (que sobrevive a retomadas e vale para qualquer papel de `roleSets`), use `execution.maxRoleRuns`, `specProfiles.*.maxRoleRuns` ou `--max-role-runs <papel>=<N>`; ao esgotar, falha com `Limite de execuções do papel '<papel>' esgotado` (README raiz, "Limites de execução").

---

## 4. Contrato de observabilidade do gate

Todo gate grava `research/<projeto>/runs/gate-events.jsonl` (uma linha JSON por evento, somente acréscimo, UTF-8 sem BOM, liberada a cada linha) para o painel `spec-engine-build/report`. Cada linha tem `gateRun` (`yyyyMMddTHHmmssZ-<pid>-<modo>`), `event` e `at` (ISO-8601 UTC); eventos de passo têm `step`.

- `gate-start` (`pid`, `mode`, `args`) → para cada passo `step-start` (`kind`, `name`, `experiment?`, `key?`, `workload?`, `experimentKind?`, `timeoutSeconds?`, `command?`, `log?` relativo ao workspace, `source?` `cache|run`) → `step-progress` (`[PROGRESSO] d/t`, ≤ 1 a cada 5 s) / `step-heartbeat` (a cada 30 s, `lines`, `childPid`) → `step-end` (`status` `ok|falhou|cache|timeout|pausado`, `seconds`, `exitCode?`, `errors?`, `summary?`) → `gate-end` (`status` `ok|falhou|pausado`, `exitCode`, `seconds`).
- Cache gera `step-start`/`step-end` com `cache`; todo caminho de falha ou pausa fecha passos e grava `gate-end`; erros ao registrar nunca alteram o exit code.
- **Arquivos de saída padronizados:** cada execução cria `runs/gates/<gateRun>/` (mantidas as 60 mais recentes) com `gate.log` (cópia integral de stdout/stderr do gate; linhas de stderr prefixadas `[stderr] `), `<NNN>-<etapa>.log` por passo (cabeçalho `# id kind — nome`, `# início`, campos; rodapé `# fim … status= exit= segundos=`, `# resumo`, `# erro`) e `summary.json` (`gateRun`, `mode`, `status`, `exitCode`, `seconds`, `errors`, `steps[]` com `log`/`stepLog`/`status`/`summary`/`errors`). `gate-start` traz `logDir` e `log`; `step-start`/`step-end` trazem `stepLog`; `gate-end` traz `log` e `summary`. Caminhos relativos à raiz do repositório. Experimentos continuam com `runs/<exp>/<key>/stdout.log` (o passo aponta para ele em `log`). O relatório mostra esses logs em "Gates e experimentos" (botão "ver log do gate", clique numa etapa) e no modal do nó Gate dos passos, com "Expandir / ver tudo".
- **Retomada:** ao entrar em cada nó, o executor grava `resume.json` no diretório de estado do grafo (`.spec-engine/graphs/<spec>/…` ou `.spec-engine/objectives/<objetivo>/<spec>/…`) com o nó, o estado de entrada (summary, handoff, gateOk) e o último resultado de agente. Os achados **não** ficam nesse estado: vivem só no ledger da spec. Se a execução não chegar a um nó terminal (processo encerrado, `maxCalls`/`maxVisits` excedido, falha), a próxima execução do mesmo grafo recomeça nesse nó (evento `GraphResumed`) em vez de voltar ao nó de entrada; os contadores de chamadas recomeçam. O arquivo é removido ao chegar a um nó terminal, e uma spec alterada (critérios, inputs, dependências) descarta a retomada.
- Detalhes em `protocolo.base.md`; implementação de referência `GateEvents`/`GateStep` em `gates/research-experiments.cs`; verificação: `node spec-engine-build/report/check-gate-events.js research/<projeto>/runs/gate-events.jsonl`.

### Papel `GateAuditor` no fluxo

O contrato é fiscalizado dentro do grafo por um papel customizado, executado **antes** de cada nó `gate` (`implement|repair → gate_audit → gate → review|analyst`): é uma revisão prévia do gate que confere se os gatilhos (build/testes da lib, experimentos ativos, checks) são relevantes para a spec atual, se cache/timeouts fazem sentido e se a observabilidade está completa (contrato de eventos, `runs/gates/<gateRun>/`, artefatos de experimento), usando a execução anterior como evidência. Assim um gate caro não roda sem ter sido auditado.

```json
{"id": "GateAuditor", "baseRole": "Reviewer", "promptTemplateRef": "orchestrator/roles/gate-auditor.md",
 "capabilities": ["Read", "Verify"], "allowedTools": ["files.list", "files.read", "traces.search"],
 "outputSchemaId": "agent-result-v3", "model": "mai-code-2-flash", "maxAiCredits": 20}
```

- `baseRole` (um papel embutido) define ferramentas e o formato de submissão; `promptTemplateRef` (relativo ao `workspace`) vira o topo do prompt como `INSTRUÇÕES DO PAPEL <id>` e substitui as regras do papel base (o cabeçalho é `Papel: <id>`, não o do papel base). As `allowedTools` usadas são as do próprio papel. Ambos são validados por `validate`; papéis com id fora dos embutidos sem `baseRole` exigem `IGraphAgentRunner`.
- Arestas: `Pass` → `gate`; `Blocked` → `blocked` (problema no próprio gate, que é somente leitura para agentes); demais → `repair` (problema no código do experimento). Por estar no ciclo de reparo, use `gate_audit.maxCalls = repair.maxCalls + 1` (regra 4).
- Exemplo de instruções: `research/destilacao-transformer-cgp-v2/orchestrator/roles/gate-auditor.md`.
- Em vez de `promptTemplateRef`, o papel pode trazer as instruções inline em `prompt` (string ou lista de linhas); os dois juntos são erro. `prompt` também vale para papéis embutidos (`Implementer`, `Reviewer`…), substituindo as regras padrão daquele papel.

### Ferramenta `scripts.run` (scripts no host)

`scripts.run` (nome externo `scripts_run`) executa um script Python ou C# file-based (`dotnet run`) com o `workspace` como diretório de trabalho: `purpose` (obrigatório), `language` `python|csharp`, `source` (inline) **ou** `path` (arquivo do workspace), `args`, `timeoutSeconds` (5–900), `maxChars` (1000–32000). Disponível só para `Analyst` (estatísticas, contas, análises sistemáticas dos `runs/`) e `Implementer`/`Repairer`/`Reviewer` (diagnósticos rápidos e scripts auxiliares: reproduzir um erro, inspecionar dados, conferir uma conta), e apenas se listada em `allowedTools` do papel. Cada chamada grava fonte, `output.log` e `receipt.json` em `.spec-engine/scripts/<spec>/<execução>/<id>/`; a variável `SCRIPT_OUT` aponta para essa pasta (use-a para arquivos gerados). O resultado traz `exitCode`, `timedOut`, `output` (início + fim se truncado) e `changedFiles` (arquivos alterados no Git durante o script; papéis somente leitura recebem aviso se alterarem algo fora de `SCRIPT_OUT`). Diferente de `engine_script`, **não** há sandbox Docker: o script roda com as permissões do orquestrador.

### Ferramenta `diagnostics.run` (build, sintaxe e dependências)

`diagnostics.run` (nome externo `diagnostics_run`) roda um diagnóstico com **comando fixo escolhido pela engine** (o agente não monta a linha de comando): `kind` `build|syntax|deps`, `path` (arquivo ou pasta; padrão raiz do workspace), `timeoutSeconds` (10–900, padrão 300), `maxChars`.

| Alvo | `build` | `syntax` | `deps` |
| --- | --- | --- | --- |
| `.slnx`/`.sln`/`.csproj`, pasta com um deles, `.cs` (projeto mais próximo acima ou file-based) | `dotnet build -v:q -clp:ErrorsOnly` | idem `build` | `dotnet list package --include-transitive` |
| `.py` ou pasta Python | compilação em memória (sem `__pycache__`) | idem | `python -m pip check` |
| `.json` | — | parser interno | — |
| `.ps1`/`.psm1`/`.psd1` | — | parser do PowerShell | — |

Disponível para `Implementer`, `Repairer`, `Reviewer` (e papéis com esse `baseRole`, como o `GateAuditor`) e `Analyst`, se listada em `allowedTools`. Retorna `ok`, `exitCode`, `errors` (linhas de erro), `output` e `outputDir` (`.spec-engine/diagnostics/<spec>/<execução>/<id>/` com `output.log` e `receipt.json`). Não roda testes nem o gate: o gate continua sendo a verificação oficial depois do `engine_submit` com `Pass`.

### Passagem entre etapas (`ENTRADA DESTA ETAPA`)

No grafo, o resultado de cada nó vira a primeira seção do prompt do próximo agente. O evento `StepInputBuilt` no **journal** registra só o hash e o tamanho da seção; o texto entregue fica no **trace** (evento `StepInput`), e o `NodeEntered` existe só no journal, com valores longos compactados. O executor guarda no estado do grafo (também persistido em `resume.json`):

- do último agente, o resultado tipado do `engine_submit`:
  - `summary`, `handoff`, `agentNode`, `agentRole` e `agentVerdict`;
  - `writerHandoff`: o handoff do último papel com `Write`, que é o usado na conclusão da spec (o revisor, somente leitura, não o substitui);
  - `coveredCriteria`, mostrado junto com os critérios da spec que ainda não foram cobertos;
  - de `progress`: `stopReason`, `nextAction` e `discardedHypotheses`;
  - `memories` (tipo, afirmação, fontes, condição e ação), `verifyAddenda` (nome, fonte e motivo) e `split` (justificativa e ids das subspecs);
  - campos ausentes no envio mais recente são removidos, para não repassar dados de um agente anterior;
- achados: **não** são guardados no estado. A seção "ACHADOS ABERTOS" é montada a partir do ledger da spec (`TaskLedger`, chave `F-<hash12>` derivada de critério + descrição normalizada), e continua visível até algum papel resolvê-los (o agente reenvia o id emitido para reaproveitar a entrada ou usa `alsoResolve`);
- do gate: `gateFailures` (id, exit code, timeout e as últimas 40 linhas/3000 caracteres, redigidas, de cada comando com falha) e `gatePassed`; removidos quando o gate passa.

A seção é montada pelos templates `stepInput` (placeholders `node`, `visit`, `from`, `gate`, `findings`, `previous`, `task`) e `stepTask.<Papel>`, a tarefa do papel. Há padrões para `Implementer`, `Repairer` (reparo pontual por id de comando/achado, sem reimplementar a spec, Blocked para falha de ambiente/engine), `Reviewer` (conferir primeiro os achados anteriores por id e reutilizar ids) e `Analyst`. Papéis customizados usam `stepTask.<id>` do manifesto ou o fallback `stepTask`; não herdam a tarefa do `baseRole`. O prompt termina com o "CONTRATO DO HANDOFF" (limite de bytes e `handoffHeadings`); o middleware `invariant-verifier` só exige os títulos de papéis com `Write`.

### Templates de prompt no manifesto (`prompts`)

Todo texto que a engine envia aos agentes é um template com placeholders `{{nome}}`, e o manifesto sobrescreve qualquer um em `prompts` (valor string ou lista de linhas unidas por `\n`). Chaves e placeholders desconhecidos falham em `validate`.

| Chave | Uso | Placeholders próprios |
| --- | --- | --- |
| `agent` | prompt completo | `roleIntro`, `autoCommit`, `schema`, `passRule`, `web`, `context`, `criteria`, `submitHint` |
| `roleIntro` / `customRoleIntro` | abertura do papel embutido / customizado | `rules` / `baseRole`, `instructions` |
| `rules` (`rules.Reviewer`, `rules.Analyst`, `rules.Implementer`, `rules.Repairer`) | regras por papel (`Repairer` tem regras de reparo próprias) | — |
| `stepInput`, `stepTask` (`stepTask.Implementer`, `stepTask.Repairer`, `stepTask.Reviewer`, `stepTask.Analyst`, `stepTask.<id customizado>`) | passagem entre etapas e tarefa da etapa | `stepInput`: `node`, `visit`, `from`, `gate`, `findings`, `previous`, `task`; `stepTask`: `node`, `visit`, `from` |
| `autoCommit`, `passRule`, `passRule.planning`, `web.enabled`, `web.disabled` | trechos do prompt | `web.enabled`: `mcp`, `mcpServers` |
| `submitHint`, `reserve`, `recovery` | dica de envio, aviso de orçamento reservado, cobrança sem `engine_submit` | `criteria` (+ `submitHint` em `reserve`/`recovery`) |

`{{role}}`, `{{roleId}}` e `{{spec}}` valem em todos. Qualquer chave aceita o sufixo `.<Papel>` (id do manifesto ou papel embutido) para valer só naquele papel. Precedência: manifesto `chave.<id>` → `chave.<PapelBase>` → `chave`; depois os padrões na mesma ordem.

```json
"prompts": {
  "passRule": "Pass exige cobertura de todos os critérios e evidência de cada um.",
  "rules.Reviewer": ["Revise só o que mudou nesta spec.", "Proponha verifyAddenda quando os gates não cobrirem o critério. "],
  "reserve.GateAuditor": "Pare e envie agora. {{submitHint}}"
}
```

### Manifesto em vários arquivos

O manifesto pode ser dividido em arquivos semânticos na mesma pasta do principal, usando o nome base como prefixo (`manifest.roles.json`) ou sufixo (`roles.manifest.json`). `validate`, `run` e o relatório carregam todos, em ordem ordinal após o principal, com estas regras:

- objetos mesclam por chave (recursivo); listas concatenam e `id`/`name` repetido é erro; valor escalar definido em dois arquivos é erro;
- chaves iniciadas por `$` (ex.: `$comment`) são ignoradas nos fragmentos;
- reescritas da engine (divisão de spec, loop, emendas) vão para o arquivo que já contém a chave/item; itens novos ficam junto ao vizinho na lista;
- o hash do manifesto passa a cobrir todos os arquivos (com um só arquivo, permanece igual ao anterior).

Divisão sugerida: `manifest.json` (workspace, autoridade, execução, limites), `manifest.specs.json`, `manifest.verification.json`, `manifest.roles.json` (`roleSets`), `manifest.graphs.json`, `manifest.prompts.json`.

---

## 5. Comandos Principais

```powershell
# 1. Validar manifesto e regras de governança
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll validate <caminho\manifest.json>

# 2. Listar modelos disponíveis na CLI do Copilot e testar servidores MCP
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll probe-mcp <caminho\manifest.json>

# 3. Consultar status das specs e do loop
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll status <caminho\manifest.json>
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll loop-status <caminho\manifest.json>

# 4. Executar uma única spec ou o loop autônomo inteiro
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll run <caminho\manifest.json> <SPEC-ID> <SCOPE>
dotnet spec-engine-build\src\SpecEngine.Cli\bin\Release\net10.0\SpecEngine.Cli.dll loop <caminho\manifest.json>
```
