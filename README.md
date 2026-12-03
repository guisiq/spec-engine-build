# SpecEngine — protótipo do plano de orquestração

Implementação de referência, fora da cadeia normativa, de
`analises/plano-orquestrador-contexto-memoria-slm-scripts.md`. Não substitui
`eng/orchestrator.ps1`, não escreve em `evidence/spec-status/` e não altera
`eng/spec-index.json`. O diretório `.evo-run/` é ignorado pelo Git.

## Build e testes

```powershell
dotnet restore SpecEngine.sln --locked-mode
dotnet build SpecEngine.sln --no-restore
dotnet test SpecEngine.sln --no-build --blame-hang --blame-hang-timeout 3m
```

### Raízes externas

O manifesto pode declarar `externalRoots`, por exemplo
`{"name":"EvoCore","path":"../../EvoCore","writable":true}`. O caminho é
relativo ao workspace; as ferramentas de arquivos e diagnósticos usam o alias
`@EvoCore`, por exemplo `@EvoCore/src/arquivo.cs`. A escrita exige
`writable: true` e um papel com permissão de escrita. Caminhos ocultos,
gerados, travessias e links continuam bloqueados; raízes externas não podem
se sobrepor ao workspace ou entre si. Com raízes externas habilitadas,
prefixos `@` ficam reservados aos aliases configurados. Alterações são incluídas nos hashes de
saída e no rastreamento do grafo. `autoCommit` cria commits nos respectivos
repositórios e, quando são submódulos, atualiza os gitlinks nos superprojetos;
gitlinks previamente alterados impedem o commit automático. A operação entre
repositórios não é atômica. Isolamento `GitWorktree` não é suportado com
raízes externas. Scripts executam no host, sem sandbox.

### Histórico de ferramentas

#### Servidor .NET local (recomendado)

Na raiz deste repositório, com o SDK .NET 10 instalado:

```powershell
dotnet run --project report\server\ReportServer.csproj -- --workspace D:\repo\evo-core-suite --port 5087
```

Abra **http://127.0.0.1:5087/**. O painel carrega automaticamente e consulta os
arquivos atuais a cada 30 segundos, sem seletor de pastas.
Use **Atualizar agora** para leitura imediata. Mantenha o terminal aberto;
**Ctrl+C** encerra o servidor. Não abra o HTML por `file://` neste modo.

As sessões são lidas de `%USERPROFILE%\.copilot\session-state` quando a pasta
existe. Use `--sessions C:\caminho\session-state` para outra localização ou
`--sessions none` para desabilitar. Os caminhos ficam fixos durante a execução:
para mudar de projeto, reinicie com outro `--workspace`.

O servidor escuta apenas em `127.0.0.1`, não escreve nos experimentos nem expõe
um navegador genérico de arquivos. Só disponibiliza arquivos de telemetria dos
caminhos configurados, rejeita links/reparse points, valida o Host e exige um
token aleatório por processo para a API, sem CORS. Conteúdo sensível de sessões
fica restrito ao painel local. Erros aparecem no terminal e no painel; os dados
anteriores nunca são marcados como atualizados quando a leitura falha.

#### Abertura direta do HTML (alternativa manual)

Abra `report/index.html` diretamente no **Chrome ou Edge** e clique em
**Selecionar projeto**. Escolha a pasta raiz que contém `.spec-engine` no
seletor tradicional (`input webkitdirectory`), sem usar `showDirectoryPicker`.
O navegador pode pedir confirmação para disponibilizar os arquivos à página;
eles são processados localmente, sem servidor.
Mantenha `report-data.js` ao lado do HTML.

Esse modo representa os arquivos no momento da seleção: **não atualiza
automaticamente**. Use **Selecionar novamente / atualizar** para obter uma
nova seleção do projeto e selecione novamente as sessões quando necessário.
A atualização automática fica desabilitada para não aparentar dados atuais
ao reler uma seleção antiga.

Como alternativa em Chrome/Edge, arraste a pasta raiz do projeto do Explorador
para a área indicada no painel. A pasta `session-state` também pode ser
autorizada por arrastar e soltar. Se ambas as fontes usarem handles de leitura
contínua, **Auto-atualizar** pode ser ativado para leitura a cada 30 segundos.
Cancelamentos e erros são informados explicitamente na página.

Para incluir conversa, ferramentas do SDK e métricas do LLM, clique em
**Sessões Copilot (opcional)** e autorize separadamente
`%USERPROFILE%\.copilot\session-state`. Sem essa permissão, o journal da engine
continua disponível, mas não contém todas as chamadas do SDK. Nenhum arquivo
é enviado a um servidor ou alterado pelo painel.

O cabeçalho distingue **última leitura** de **último evento**. Falhas de leitura
mantêm os dados anteriores com aviso explícito. Uma linha JSONL final ainda
incompleta é sinalizada e relida na próxima seleção/leitura; corrupção nas demais linhas
é erro. O navegador não consulta processos/PIDs nem bloqueios de arquivos:
gates sem término e sem sinal por mais de dois minutos aparecem como
**sem confirmação**, não como comprovadamente ativos ou encerrados.
O painel aceita eventos de gate planos ou com `timestamp`, `type` e `detail`,
incluindo os logs padronizados em `runs/gates/`. Quando o gate não emite
progresso ou heartbeat durante uma etapa, não é possível determinar seu avanço
ou confirmar que ela continua ativa somente pelo painel.
Os diagnósticos de arquivos e transformação podem ser executados sem dependências:
`node --test report/report-data.test.js`.
Para validar também o servidor HTTP real:

```powershell
dotnet build report\server\ReportServer.csproj
node --test report\report-data.test.js report\server.test.js
```

No relatório de execução, a aba **Scripts/terminal** filtra chamadas `engine_script`
e ferramentas de terminal registradas na sessão Copilot, mostrando comando/código,
resultado e duração da chamada. O SpecEngine disponibiliza `engine_script` em
sandbox Docker; não registra comandos de terminal externos como chamadas da sessão.
Execuções dos gates aparecem separadamente na tabela de verificações.
Nas prévias das chamadas e dos eventos, o relatório formata quebras de linha
antes de limitar o texto, preservando sequências `\n` que sejam conteúdo literal.

## Componentes (seção do plano → arquivo)

| Plano | Componente | Arquivo |
|---|---|---|
| Kit Base | Funcionamento base do orquestrador (manifesto base com modelos `mai-code-2` / `mai-code-2-flash` e família `gemini-4-argon` / `carbon` / `hydrogen` / `neon`, protocolo, template de análise, gates com prazo e sandbox) | `templates/orchestrator/` |
| §3, §6 | Executor único baseado em grafo (nós Agent/Gate/Addendum/Decision/Subgraph/FanIn), revisão independente como nó, conclusão com prova de contrato e saídas; o grafo padrão `default-flow` (implement → verify → review → final_verify → addenda → done) é derivado do manifesto | `GraphExecutor.cs`, `GraphSequence.cs`, `DefaultGraph.cs`, `Engine.cs` (validação e hash do contrato) |
| §5 Recuperação | **Journal** append-only de eventos operacionais (intenção → resultado; ids, hashes e roteamento, sem texto de prompt), cauda truncada descartada, operações não confirmadas reobservadas | `Storage.cs` |
| §5 Continuidade | **Trace** de carga de trabalho por execução (`.spec-engine/traces/`): texto do `StepInput`, uso/custo, diffs, `ContextPack`; consultável pelas ferramentas `traces.*` | `TraceStore.cs` |
| §6 | **Ledger** único requisito → achado → evidência com chave estável e deduplicação; estado, brief do próximo agente, guarda `openFindings` e conclusão leem só dele | `Ledger.cs` |
| §5 Memória | Catálogo persistente (`.spec-engine/memory.json`): agente só propõe; controlador valida hash de fonte; promoção só em DONE; lições exigem avaliação externa; `supersedes` | `Memory.cs` |
| §5 Contexto | Pacote com seções obrigatórias (nunca truncadas) e memórias opcionais dentro do orçamento | `Memory.cs` (`ContextAssembler`) |
| §10, §15 | Scripts com declaração (spec, ticket, finalidade, propriedade, perfil, capacidades), Docker sem rede, recibos, resultado em quatro estados | `Scripts.cs` |
| §15 Code Mode | Broker com catálogo descobrível (`tools.search`, `tools.describe`), efeitos Read/Compute/Write, orçamento e redação de segredos | `ToolBroker.cs` |
| §16 | Decisões tipadas (`decision.decide`, `decision.batch`: estado + perguntas nomeadas Binary/Choice/Ordinal), abstenção por pergunta, cache por identidade do modelo, métricas (macro-F1, Brier, p95, risco-cobertura), validação de split | `Decisions.cs`, `ToolBroker.cs` |
| §16 + §9 | Servidor local de decisão iniciado e supervisionado pelo motor (`localDecision` no manifesto), Job Object com orçamento < 2.000.000.000 bytes, encerrado ao estourar | `Inference.cs` (`SupervisedDecisionServer`) |
| Governança | Modelo e créditos por papel (`EscalationPolicy`), orçamento de créditos (`CreditLedger`), divisão de specs pelo Analyst (automática com `execution.autoApproveSplits`), adendos de verificação do revisor/analista, pré-requisitos externos somente leitura | `Governance.cs` |
| Extensão | Pontos de plugin sem editar o núcleo: `ToolHandlerRegistry` (handlers de ferramenta e disponibilidade por papel), `WorkspaceDiagnostics.Register` (pilhas de `diagnostics.run`), `LoopMiddlewareRegistry`, `OutputSchemaRegistry` | `ToolHandlers.cs`, `DiagnosticsProviders.cs`, `LoopMiddlewareRegistry.cs`, `GraphContracts.cs` |
| §7 | Avaliação offline de propostas de melhoria: chaves protegidas, só split de teste, regressões por caso | `Improvement.cs` |
| §9 | Supervisor de inferência com orçamento de memória comprometida (Job Object no Windows) | `Inference.cs` |
| §8 | Telemetria `ActivitySource`/`Meter` "SpecEngine" | `Telemetry.cs` |

## CLI

```text
validate <manifest.json>
status <manifest.json>
run <manifest.json> <spec-id> <scope> [--no-web] [--decisions rules|http://127.0.0.1:PORT/decide] [--no-local-decision]
run-all <manifest.json> <scope> [--from <spec-id>] [--to <spec-id>]
loop <manifest.json> [opções de run-all]
loop-approve <manifest.json>
loop-status <manifest.json>
probe-mcp <manifest.json>
probe-model <manifest.json> <modelo>
context <manifest.json> <spec-id>
files <manifest.json> <path> [depth] [--json]
journal <manifest.json> <spec-id>
credits <manifest.json> <spec-id>
addenda <manifest.json> <spec-id>
memory list|search|promote <manifest.json> <spec-id|memory-id> [query|evaluation-ref]
evaluate <rows.json>
split-check <rows.json>
compare <proposal.json> <baseline-rows.json> <candidate-rows.json> [policy.json]
probe-inference [--budget BYTES] [--timeout S] [--stdin FILE] -- <exe> [args...]
gpu
```

### Estrutura do handoff

`handoffHeadings` é uma lista opcional no manifesto com as linhas de título
obrigatórias do handoff. Não há títulos fixos no código. Por exemplo:

```json
"handoffHeadings": ["## Contratos implementados", "## API pública", "## Decisões", "## Testes e gates", "## Limitações conhecidas"]
```

Campo omitido, `null` ou `[]` permite estrutura livre. Quando configurados,
os títulos devem ser únicos, não vazios, de uma linha e sem espaços nas
extremidades. O agente deve copiá-los literalmente, sem tradução; o conteúdo
livre continua em português do Brasil. A validação distingue maiúsculas de
minúsculas e aceita quebras de linha LF ou CRLF.

O limite de 16 KiB (16.384 bytes UTF-8) vale também para estrutura livre.
Erros de tamanho informam o número de bytes; erros de estrutura listam os
títulos ausentes. A conclusão usa o handoff do implementador/reparador, não
o do revisor. `handoffHeadings` participa do hash do contrato: conclusões
anteriores à mudança de contrato precisam de nova revisão explícita.

### Compatibilidade das provas de conclusão

Não há mais formato de prova legado: a conclusão é sempre a `graph-completion.json`
da sequência (contrato, saídas, handoff do último papel com escrita e provas de
gate). Conclusões geradas por versões anteriores do motor (`done.json`,
`engine-policy-v*`) não são reaproveitadas e a spec é reexecutada.

### Escalada de modelo por papel

`roles[].escalation` recebe uma lista `[{ "afterCalls": N, "model": "...", "maxAiCredits"?: X }]`
com `afterCalls` estritamente crescente. Antes de cada invocação, a engine
conta no `credits.jsonl` da spec quantas chamadas anteriores aquele papel já
teve e usa o último degrau com `afterCalls <= chamadas`.

- O Repairer sem configuração própria compartilha o contador e os degraus do
  Implementer.
- O Analyst sem configuração própria compartilha os do Architect.
- `repairPromotionModel`, quando configurado, continua sendo aplicado depois
  da escalada.

### Perfis por spec (`specProfiles`)

`specProfiles` mapeia um nome para `{ "specs": [...], "roles"?: [...],
"contextChars"?: N, "maxToolCalls"?: N, "creditBudget"?: N, "graph"?: "id", "maxRoleRuns"?: { "Papel": N } }`. Nas specs listadas, cada entrada de
`roles` substitui a do mesmo papel no manifesto (fallbacks e escalada seguem
as regras acima) e os orçamentos informados substituem os globais. Uso típico:
um modelo de janela grande (por exemplo `hydrafusion`) para specs de análise
que precisam ler muitos resultados de uma vez. Uma spec pertence a no máximo
um perfil. A conclusão registra o grafo e as configurações efetivas do perfil.
No loop, `loop.proposalFile` aceita `specs[].profile` e
`analysisProfile`, que precisam existir em `specProfiles`; as specs criadas
entram no perfil indicado.

`creditBudget` deve ser positivo e substitui o orçamento total apenas das specs
listadas; quando omitido, mantém o valor global. O consumo já registrado continua
contando contra o novo limite. A opção CLI `--credit-budget` prevalece também
sobre os perfis durante aquela execução.

`authorityWrites` não é suportado: a validação recusa o campo, e arquivos de
autoridade e inputs de specs nunca são editáveis por agentes (nem no commit
automático). Propostas do loop também não podem usá-lo.

### Loop autônomo e MCP

`loop` executa `run-all` do `loop.scope`. Ao concluir, lê `loop.proposalFile`,
gravado pela última spec de análise, valida a iteração esperada, a decisão, as
evidências e de 1 a 4 specs, e anexa ao manifesto as specs
`<idPrefix><NN><a..d>-<slug>` mais `<idPrefix><NN>z-analise`, gerada a partir
de `loop.analysisTemplate`. Depois repete.

O manifesto escolhe o grafo padrão e as políticas de execução:

```json
"execution": { "defaultGraph": "grafo-padrao", "autoApproveSplits": true }
```

Existe um único fluxo de execução: `run`, `run-all` e `loop` executam o grafo
declarado em `specProfiles.<perfil>.graph`, ou o grafo padrão. Sem `roleSets`,
`graphs` e `objectives` no manifesto, o motor deriva o `default-flow` dos papéis
e das verificações, com o middleware padrão. O campo `execution.mode`
foi removido (o manifesto rejeita campos desconhecidos). `run-all` executa uma
sequência e `loop` controla sua repetição.
A conclusão exige terminal `done`, `invariant-verifier`, cobertura dos
critérios e gates obrigatórios após a última escrita. Adendos registrados para
a spec são executados no nó `Addendum` do grafo; falhas seguem a aresta
`gateOk: false` para reparo, e a conclusão só ocorre após uma execução bem-sucedida
posterior à última escrita. Alterações no contrato
ou nas saídas registradas invalidam a retomada. Alterações posteriores nas mesmas
saídas são aceitas quando registradas por outra spec concluída. Após uma
interrupção, escritas não confirmadas ou mudanças sem conclusão exigem revisão
antes de retomar.

Antes disso, o próprio `engine_submit` avalia as mesmas invariantes do
`invariant-verifier` (mesma função, sem estado próprio): se houver violação
(ex.: um dígito trocado ao copiar o SHA-256 de `files.read`), o envio fica
registrado, mas a ferramenta devolve ao agente a lista completa (com o hash
atual) como falha, e ele reenvia na **mesma sessão**, sem gastar `maxCalls`
nem limite de papel; vale o último envio. Se o agente não reenviar, o envio
registrado segue para o pós-nó abaixo.

Se a resposta de um agente viola o contrato (por exemplo, duas fontes com SHA-256
incorreto e um `supersedes` inexistente), o `invariant-verifier` registra todos os
achados independentes da resposta no ledger. O **mesmo nó** recebe a lista e o
envio rejeitado para reenviar `engine_submit` completo, sem rodar gates ou
publicar memórias, adendos ou divisões daquele envio. A nova chamada conta para
os limites do nó e do papel e para o orçamento. Sem `maxCalls` nem `maxVisits`
efetivos, há uma única tentativa automática de correção. Um `Repair` válido
(defeito no trabalho, não na resposta) continua pela aresta normal do grafo.
Ao esgotar as tentativas do handoff (por exemplo, nó com `maxCalls: 1`), o lote
passa a ser achado de domínio do nó (`write`/`review`) e o grafo segue a aresta
que o manifesto define para `Repair` (ex.: `implement → repair`), entregando
todos os achados de uma vez ao próximo agente; o envio rejeitado continua sem
ser publicado. Sem aresta aplicável (ou se ela levar a `done`), o nó é
interrompido com os achados disponíveis para retomada.

Uma fonte ausente é identificada pelo caminho; para hash divergente são
informados o SHA-256 citado e o atual. Fontes de memória usam a mesma política
na proposta, promoção e consulta: `hashIgnore` efetivo do grafo dispensa apenas
a comparação de hash, nunca a existência nem o confinamento no workspace.
Para registros que **só recebem novas linhas**, declare os caminhos relativos
exatos no manifesto, por exemplo `"appendOnlySources": ["runs/registry.jsonl"]`.
Aceita-se o SHA-256 do arquivo inteiro ou de um prefixo intacto terminado em
LF (incluindo os bytes originais de CRLF, se houver). Reescrever ou remover
bytes citados invalida a referência. Isso não retira os arquivos do snapshot nem
afrouxa o contrato de evidências com JSON Pointer; para estas, cite um JSON
imutável da execução.

Com `execution.autoApproveSplits: true`, uma proposta válida do `Analyst` divide
a spec atual em **2 a 5 filhas**. A divisão é sempre automática; `approve-split`
e `discard-split` foram removidos. O controlador grava a
proposta e as saídas intermediárias, insere as filhas no manifesto e recarrega
o plano. Elas herdam perfil/grafo, escopo, raízes de escrita e gates; cada uma
precisa de sua própria prova. A pai roda **depois** das filhas, ainda com todos
os critérios originais. Ao repetir o comando, inclusive `run` ou `--from` na
pai, filhas já concluídas são verificadas e não são executadas de novo.

A opção é desligada por padrão.
Não se aceita uma segunda divisão da mesma
pai, divisão de uma filha, nem propostas de ramos paralelos ou de `run-objective`.
Esse comando executa um objetivo independentemente e não registra conclusões
para a sequência.

#### Edições externas

O `clean-worktree` sempre ignora arquivos cujo conteúdo atual é igual à última
escrita `files.write` do próprio motor registrada no journal; isso vale também
com `autoCommit: false`. As demais alterações seguem `execution.externalEdits`:

- `Block` (padrão): a árvore suja, o contrato ou as saídas alterados depois da
  conclusão, o manifesto alterado antes de uma divisão e as escritas não
  confirmadas interrompem a execução, como antes.
- `Warn`: essas situações são registradas e a execução
  segue. O `clean-worktree` emite `ExternalEditDetected` com os arquivos; as
  demais travas emitem `ExternalEditAccepted` (`contract`, `output`,
  `split-contract`, `split-manifest`, `unconfirmed-tool`, `write-base`, `commit-output`,
  `commit-preexisting`) uma vez por valor e
  guardam o aceite em `.spec-engine/accepted-external-edits.json`. A conclusão
  passa a registrar o contrato atual. Specs já concluídas **não** são
  reexecutadas automaticamente quando o contrato muda; use `--from` para isso.

`execution` não entra no contrato; trocar a política não invalida conclusões.
Divergências de spec, grafo ou `verifyAddenda`, e políticas de divisão
inválidas, continuam bloqueando em qualquer modo.

#### Reserva para `engine_submit`

Perto do limite `maxAiCredits` da sessão, o runtime do Copilot faz a última
chamada **sem ferramentas**; o agente responde em texto e a execução falhava com
`Agente não enviou engine_submit`. O runner agora reserva parte do orçamento:

- `execution.submitReserve` (padrão `0.2`, intervalo `[0, 1)`) define a reserva
  como `max(limite × submitReserve, 2 × maior chamada medida)`. O custo vem de
  `assistant.usage` (nanoAIU / 1e9). `0` desliga o aviso antecipado.
- Ao atingir a reserva, o motor emite `AgentSubmitReserved`, recusa as demais
  ferramentas (inclusive web/MCP e `engine_script`) e pede, em modo
  `immediate`, um `engine_submit` com verdict honesto e pendências em
  `findings`/`handoff`.
- Se a sessão terminar sem resultado, há até duas recuperações
  (`AgentSubmitRecovery`) que só aceitam `engine_submit`; quando o limite já
  está esgotado, o runner o eleva o mínimo necessário via
  `session.options.update`. O gasto extra é medido e cobrado no ledger.
- O runtime não aceita limites de sessão abaixo de 30 créditos; abaixo disso o
  limite enviado ao SDK é 30 e a reserva continua aplicada ao limite real.
- Falhas de ferramentas (`InvalidDataException` já redigidas) voltam ao modelo
  como resultado `failure` com a mensagem, em vez do genérico
  `Tool execution failed`, para que o agente corrija um `engine_submit`
  inválido.

#### Contexto inicial, mapa do repositório e passagem entre etapas

Medição em 5 execuções da pesquisa CGP v2: 81% das 540 chamadas eram navegação,
e 149 de 328 `files.read` repetiam arquivo já lido na mesma execução. Três
mecanismos atacam isso (Agentless/repo map do Aider: esqueleto em vez de texto;
observation masking: ponteiro em vez de saída bruta; prefixo estável para cache):

- **`files_list` enriquecido** (`RepoIndex.cs`): devolve
  `{path, depth, index, outlined, omittedOutlines, truncated, tree}`. A árvore
  marca cada arquivo com papel `[contract|code|doc|data|evidence]` e tamanho e
  inclui o esqueleto dentro de `maxChars` (padrão 16000): em C#, assinaturas via
  Roslyn (só sintaxe) + primeira frase do `<summary>` XML; títulos em Markdown;
  chaves de topo em JSON; `def/class` em Python. Evidências não têm esqueleto.
  Argumentos: `path` (diretório ou arquivo), `depth` 1..6, `outline`, `maxChars`.
  Ignora ocultos, `bin`, `obj`, `node_modules`, `TestResults`.
- **Hashes via git**: o cache de esqueletos (`.spec-engine/index/outline-v1/`)
  é chaveado pelo blob SHA do índice (`git ls-files -s`); só arquivos alterados
  ou não rastreados passam por `git hash-object --stdin-paths`. Fora de um
  repositório git, usa SHA-256.
- **Deduplicação em `files_read`**: por sessão de agente, um trecho já entregue
  com o mesmo hash volta como `unchanged: true` sem conteúdo (evento
  `ReadDeduplicated`); `force: true` reenvia. `files_write` marca o conteúdo
  escrito como entregue. Não atravessa sessões.
- **Pacote de contexto** (`ContextPack.cs`): antes do prompt do nó
  entram os contratos (`spec.inputs` + `context.contracts` + `authorityFiles`)
  completos até `contractChars`; os que não cabem entram como esqueleto. Segue
  um mapa raso do workspace. Os contratos completos são pré-marcados para a
  deduplicação. Ao final, a **passagem entre etapas** é montada pelo motor a
  partir do journal (nós anteriores da execução + `handoffRuns` execuções
  anteriores da spec): arquivos escritos (com `git diff --numstat` e esqueleto),
  relidos ≥2× (esqueleto) e evidências (ponteiro + resumo: chaves do JSON, ou
  cabeçalho/contagem do CSV, ou as últimas 5 linhas redigidas). Arquivos lidos
  uma vez e contratos ficam de fora. Evento `ContextPackBuilt`.

```json
"execution": {
  "context": {
    "pack": true, "dedupReads": true,
    "contractChars": 32000, "handoffChars": 8000, "handoffRuns": 2,
    "contracts": ["orchestrator/gates/research-v2.cs"],
    "evidence": ["experiments/**/*.json", "runs/**"]
  }
}
```

Sem `execution.context`, o pacote fica desligado e a deduplicação ligada.
`evidence` soma-se ao padrão `**/*.log`, `**/*.txt`, `**/*.csv`, `**/*.jsonl`,
`**/*.trx`. Para inspecionar sem gastar créditos: `context <manifest> <spec-id>`
e `files <manifest> <path> [depth]`. O comando `files` exibe a árvore e os
esqueletos com quebras de linha; use `--json` para obter o formato JSON original
em scripts. A saída da ferramenta `files_list` para os agentes permanece em JSON.

- Decisões listadas em `approvalRequiredFor` (padrão: `ScaleUp`) pausam o
  loop até `loop-approve`.
- `Stop` encerra o loop.
- O estado fica em `.spec-engine/loop.json`.

`mcpServers` (`stdio` ou `http`) exige uma lista explícita de `tools`. Elas
entram no allowlist como `servidor/ferramenta`, e só elas são aprovadas.
`${env:NOME}` em `env`/`headers` é resolvido no início da sessão. O MCP só é
ligado quando a web está habilitada (sem `--no-web`).

### Limites de execução e Analyst

O laço de reparo é limitado pelo próprio grafo, não por contadores de tentativas:
`maxVisits` (grafo ou nó) interrompe com `No '<nó>' excedeu maxVisits.`,
`maxCalls` por nó interrompe com `excedeu maxCalls.`, e `creditBudget` (spec,
perfil, grafo ou `--credit-budget`) esgota o orçamento de créditos. Orçamento
ilimitado (`Budget.Unlimited`) não impõe teto a papéis sem `maxAiCredits`. Os
créditos de todos os papéis, inclusive o Analyst, consomem o mesmo `creditBudget`.
`maxAttempts`, `analyzeEvery`, `maxAnalystRuns`, `analystTunedAfter`,
`--unlimited-attempts`, `--max-analyst-runs` e `--analyst-tuned-after` foram
removidos; o Analyst agora é um nó do grafo, posicionado e limitado como qualquer
outro (veja `templates/orchestrator/README.md`). O substituto de
`--max-analyst-runs` é genérico: o limite por papel descrito abaixo.

#### Limite persistente de execuções por papel (`maxRoleRuns`)

`--max-role-runs <papel>=<N>[,<papel>=<N>]` (opção repetível) limita quantas vezes
um papel pode ser invocado **por spec**, para qualquer papel declarado em
`roleSets` (embutido, como `Analyst` e `Reviewer`, ou criado no manifesto).
Os mesmos limites podem ser fixos no manifesto:

```json
"execution": { "maxRoleRuns": { "Analyst": 5, "Auditor": 3 } },
"specProfiles": { "analise": { "specs": ["001"], "maxRoleRuns": { "Analyst": 8 } } }
```

- **Precedência:** `--max-role-runs` > `specProfiles.<perfil>.maxRoleRuns` >
  `execution.maxRoleRuns`, por papel (papéis sem limite em nenhuma fonte seguem
  ilimitados). Na CLI o papel não diferencia maiúsculas; no manifesto a chave
  deve ser exatamente o id do papel em `roleSets`, e o limite deve ser `>= 1`
  (a validação recusa papel inexistente, limite inválido e papel repetido na CLI).
  A CLI também recusa, com exit code 1 e antes de iniciar qualquer execução, a
  opção sem valor (por exemplo, no fim da linha), com valor vazio, com item vazio
  (`Auditor=2,`) ou na forma `--max-role-runs=...` (use argumento separado): um teto
  pedido nunca é ignorado em silêncio.
- **Persistente:** o contador é derivado dos eventos `AgentInvoked` do journal, sem
  estado extra. Sobrevive a novas execuções e retomadas, nunca é zerado por
  tentativas ou créditos e passa a contar com o novo valor ao aumentar o limite.
  Vale para todo o grafo (subgrafos e ramos paralelos), com reserva atômica.
- **Ao esgotar:** a execução falha antes de invocar o agente, com
  `Limite de execuções do papel '<papel>' esgotado (n/max) na spec '<spec>'`
  (como `maxCalls`, e não mais `Blocked`); o ponto de retomada é mantido, então
  aumentar o limite continua do mesmo nó.
- **Visibilidade:** `status`, o resumo da sequência (`run-all`) e
  `orchestrator.describe` mostram `roleRuns` (`papel`, `used`, `limit`).
- O limite não entra no hash do contrato da spec: alterá-lo não invalida
  conclusões já registradas.

Na retomada, o checkpoint preserva os resultados dos nós anteriores, inclusive
os comandos dos gates, separados das etapas executadas na nova tentativa.
Checkpoints antigos recuperam esses comprovantes do journal da cadeia de
retomadas; o estado `gatePassed` sozinho não substitui os resultados dos comandos.
A sequência mantém o checkpoint durante toda a finalização, inclusive se falharem
o commit, os adendos ou a publicação da conclusão. O contrato e o snapshot de saídas
iniciais também são preservados para conferir uma finalização retomada. O checkpoint
de uma spec concluída só é removido quando o plano avança para outra spec, depois de
persistir a prova de conclusão da anterior. O último checkpoint permanece ao terminar
o plano; executar novamente uma spec concluída não repete seus agentes.
Uma falha na validação do resultado mantém o checkpoint marcado para reiniciar
explicitamente o grafo na próxima tentativa (`GraphRestarted`): gates ausentes,
falhos ou anteriores ao último agente com escrita continuam impedindo a conclusão.

`orchestrator.describe` expõe regras efetivas, permissões, fontes protegidas,
gates e limites. `runs.history` (paginação `skip`/`limit`, até 20 execuções)
e `runs.inspect` (`executionId`) expõem apenas metadados da spec corrente
(journal, créditos, alvos e erros recorrentes de ferramentas), com redação de
segredos. Não expõem transcripts nem dão acesso irrestrito ao estado.

Achados de qualquer papel entram **somente** no ledger único da spec
(`TaskLedger`, veja abaixo). O Analyst não bloqueia por conta própria: um
`Blocked` ou qualquer terminal diferente de `done` interrompe a execução com
`InvalidOperationException`, e a spec só divide com `autoApproveSplits`.

### Responsabilidades: Journal, Trace, Ledger e memória

Cada informação tem um único dono, evitando gravar o mesmo dado em vários lugares:

| Fonte | O que guarda | Não guarda |
| --- | --- | --- |
| **Journal** (`.spec-engine/journal.jsonl`) | Fatos operacionais e de auditoria: intenção/resultado de ferramentas, `NodeEntered` (valores >200 caracteres viram `sha256:<12> (N chars)`), `StepInputBuilt` (hash e tamanho), `InvariantRejected`, roteamento, créditos | Texto de prompt, handoff completo, achados |
| **Trace** (`.spec-engine/traces/`) | Conteúdo para análise de carga: `StepInput` com o texto entregue ao agente, `AgentUsage`, `DiffApplied`, `ContextPack`, `GraphStopped` com `openFindings` | Eventos de recuperação/auditoria (`NodeEntered`) |
| **Ledger** (`TaskLedger`, `ledger.json` da spec) | Achados abertos/resolvidos por critério, chave estável `F-<hash12>` (descrição normalizada), dedup e `alsoResolve` | Estado de execução do grafo |
| **Memória** (`MemoryCatalog`) | Memória reutilizável entre execuções, promovida por `memory promote` | Achados da execução corrente |
| **Estado do grafo** | Nó atual, visitas, `handoff`, `writerHandoff`, resultado do último agente | Lista de achados (lida do ledger) |

O handoff de conclusão é o do último papel com `Write` (`writerHandoff`); o
revisor, somente leitura, só precisa respeitar o limite de bytes. O prompt de
cada agente termina com o "CONTRATO DO HANDOFF" (limite e `handoffHeadings`).

### Pontos de extensão (plugins e middleware)

Nada abaixo exige editar o núcleo do executor:

| Ponto | Registro | Uso |
| --- | --- | --- |
| Ferramentas do broker | `ToolHandlerRegistry.Register(nome, handler, available?)` | Adiciona/substitui um handler e define em quais papéis ele está disponível |
| Diagnósticos | `WorkspaceDiagnostics.Register(IDiagnosticsProvider)` | Nova pilha para `diagnostics.run` (build/teste/lint de outra linguagem) |
| Middleware de laço | `LoopMiddlewareRegistry.Register(registration)` + `middleware` no manifesto | `invariant-verifier` (obrigatório) e `credit-floor` são padrão; definir `middleware` os substitui |
| Esquema de saída | `OutputSchemaRegistry.Register(id, validator)` | Validação de saída por papel |
| Escalada de modelo | `EscalationPolicy` | Degraus `afterCalls` → modelo/créditos validados em um só lugar |

### Commit após conclusão técnica

`writableRoots` aceita diretórios (incluindo seus descendentes) e caminhos
exatos de arquivos, tanto no manifesto quanto na spec. Por exemplo, liberar
`03-cli-e-persistencia.md` não libera outros arquivos da raiz nem nomes com
o mesmo prefixo. A mesma regra vale para escrita e commit; arquivos de
autoridade e inputs continuam protegidos, mesmo quando listados.

`autoCommit: true` (ou `--auto-commit`; `--no-auto-commit` desativa) habilita
commit automático **depois** de Pass do implementador/reparador, gates iniciais,
revisão independente e gates finais. Não existe ferramenta Git livre para o
agente. O padrão da engine é desativado; o manifesto V5 habilita explicitamente.

O broker registra antes de cada `files.write` o arquivo, hash, repositório,
HEAD e se estava limpo. Somente arquivos com essas escritas registradas
podem entrar no commit. Com `externalEdits: "Block"`, o conteúdo deve permanecer
idêntico ao registrado. Com `Warn`, a divergência em arquivo existente é aceita
como `ExternalEditAccepted` (`commit-output`, hashes anterior e atual) e o
conteúdo atual passa a ser o alvo do commit, inclusive mudanças por scripts.
Esse aceite não reexecuta os gates nem a revisão. Ainda com `Warn`, um arquivo que
já tinha alterações não commitadas antes da primeira escrita do motor (ex.: editado
por script) é aceito como `commit-preexisting`, e uma nova escrita sobre arquivo
alterado entre escritas registradas é aceita como `write-base`; nesses casos o
commit do motor **inclui** as alterações anteriores do arquivo. Com `Block`, ambos
recusam. Arquivo ausente, alteração posterior ao aceite ou índice modificado no
mesmo arquivo **bloqueiam** o commit e impedem Done em qualquer política; em raízes
externas, também é rejeitado HEAD movido por outro processo. Não se limpa nem reverte
trabalho para contornar o bloqueio. Arquivos sem escrita registrada do motor não são
adotados.

Há um commit por repositório: arquivos do submódulo são commitados nele;
o gitlink é propagado em commit separado no superprojeto. `git commit --only` preserva
staging alheio; arquivos novos usam intent-to-add. Hooks são isolados em um
diretório vazio para não modificar conteúdo após os gates. Falha de identidade,
assinatura, Git ou timeout é explícita: não há commit vazio/sucesso fictício.
Nunca se executa push, amend, reset, stash ou limpeza.

Recibos ficam em `.spec-engine/specs/<spec>/commits.json`, com eventos
`CommitIntent`, `CommitCompleted`/`CommitFailed` e `CommitRecovered`. Escritas pendentes persistem
em `owned-writes.json`; um commit interrompido antes do recibo é reconciliado
pelo marcador `SpecEngine-Change` e pelo HEAD pai, sem duplicar o commit.
Se um segundo repositório falhar, o primeiro commit permanece registrado;
não há rollback entre repositórios. A mensagem inclui `Co-authored-by: Copilot`.

## Inferência local de decisões (§16)

Modelos locais **não** são papéis: implementador, revisor, reparador, arquiteto e
analista continuam no Copilot SDK. O modelo local só responde às ferramentas
`decision.decide` e `decision.batch` do broker, acessíveis a agentes e scripts
Code Mode, e suas respostas nunca autorizam gates, permissões ou conclusão.
Scores sem `calibrationVersion` são rebaixados para abstenção.

```json
"localDecision": {
  "endpoint": "http://127.0.0.1:5005/decide",
  "command": "python", "arguments": ["tools/d1_server.py", "--port", "5005"],
  "budgetBytes": 2000000000, "startupSeconds": 120,
  "model": { "modelId": "LiquidAI/d1-omni-600M", "weightsHash": "sha256:…", "quantization": "fp16", "runtime": "transformers", "template": "t1" }
}
```

Com `command`, o `run` inicia o processo no diretório do workspace dentro de um
Job Object, espera a porta aceitar conexão, monitora o pico de memória
comprometida e encerra o servidor ao exceder `budgetBytes` ou ao final da spec;
sem `command`, o endpoint loopback já precisa estar servido. Com `model`, as
respostas são cacheadas em `.spec-engine/decision-cache/` por requisição,
identidade do modelo e configuração. Servidor ausente ou encerrado resulta em
abstenção (`modelId: "fallback"`), não em falha da spec. `--decisions` sobrepõe
o manifesto e `--no-local-decision` desativa o backend. `probe-inference` mede
um processo isolado antes de adotá-lo.

## Limitações conhecidas

- Scripts exigem Docker e `sandboxImage` fixada por digest; não há fallback sem isolamento.
- Modelos foram baixados e medidos em `.evo-run/local-decisions/`: d1 GGUF F16/Q8, MiniLM ONNX int8 e Qwen GGUF Q8; resultados em `results/summary.json` desse experimento. Nenhum foi homologado ou calibrado. O d1 acertou os 36 casos curtos, mas falhou nos três stresses nativos com logs longos; isso impede tratar o smoke test como aceite do §9/§16. O protocolo `/v1/systemone` do runtime nativo ainda exige adaptação para `DecisionResult`, não basta apontar `localDecision.endpoint` para ele. As ferramentas `decision.*` só existem quando um motor é configurado e nunca autorizam gates.
- O Job Object é atribuído após `Process.Start`; descendentes criados nessa janela escapam. Fora do Windows apenas o processo raiz é amostrado. VRAM não entra na medição.
- Memórias são consultadas apenas na spec corrente; specs anteriores chegam pelo `handoff.md`.
- Referências de evidência apontam para `.spec-engine/`; acesso arbitrário continua proibido. Analyst/Architect acessam somente os metadados estruturados da spec corrente via `runs.*`.


## Modelos externos no Copilot

Para selecionar um modelo BYOK diretamente por sessão, declare um alias em
`externalModels` e use esse alias em `model` no manifesto, no papel ou na
escalada. O SDK entrega a inferência, o streaming e as chamadas de ferramenta
ao runtime da Copilot CLI. Exemplo com uma API compatível com OpenAI:

```json
{
  "model": "modelo-externo",
  "externalModels": {
    "modelo-externo": {
      "provider": "openai",
      "modelId": "id-no-provedor",
      "endpoint": "https://api.exemplo/v1",
      "wireApi": "completions",
      "apiKey": "${env:MODELO_API_KEY}"
    }
  }
}
```

O endpoint deve ser a URL base da API de inferência. O modelo precisa oferecer
streaming e chamadas de ferramenta. Use referências a variáveis de ambiente
para chaves e cabeçalhos sensíveis. Os limites de AI credits se aplicam a
créditos Copilot. Acompanhe o gasto BYOK no provedor.

Para compartilhar o catálogo com a CLI, use `providers.json` ou
`COPILOT_PROVIDERS_CONFIG` e passe o ID `provedor/modelo` no manifesto. A
disponibilidade depende do runtime em modo SDK via stdio. Na CLI `1.0.106-2`,
o teste via stdio rejeitou o ID do registro. Com essa versão, use
`externalModels` para configurar a sessão pelo SDK.

`probe-mcp` inspeciona o catálogo e as ferramentas sem enviar um prompt.
`probe-model <manifest.json> <modelo>` envia um prompt fixo para verificar
seleção, streaming e chamada de ferramenta. Essa verificação pode gerar
cobrança no provedor.
