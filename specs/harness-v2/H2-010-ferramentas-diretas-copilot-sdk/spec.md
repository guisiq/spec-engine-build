# H2-010: Ferramentas Diretas e Tipadas no Copilot SDK

**Feature ID:** H2-010-ferramentas-diretas-copilot-sdk

## Goal

Eliminar o envelope genérico `engine_call(name, arguments)` da interface
principal apresentada ao modelo. Registrar cada operação permitida como uma
ferramenta independente do Copilot SDK, com seu próprio nome e schema de
argumentos no nível raiz, mantendo o `ToolBroker` e o manifesto como autoridade
final para permissões, efeitos e limites.

Esta fase simplifica a forma de chamar ferramentas. Não promete que todos os
provedores implementem constrained decoding nem inclui reparo automático de
chamadas malformadas.

## Scope

- Criar uma declaração de função por ferramenta exposta ao papel atual. O schema
  enviado ao SDK deve descrever os argumentos reais da operação; não deve exigir
  `name`, `arguments` ou `parameters` como envelope adicional.
- Usar nomes externos estáveis e compatíveis com o SDK/provedores, mapeados
  explicitamente para os nomes internos existentes do broker (por exemplo,
  `files_read` para `files.read`). O mapeamento não pode ser ambíguo nem aceitar
  nomes inventados pelo modelo.
- Definir contratos, descrição, efeito e schema de cada operação em uma fonte
  comum, evitando divergências entre catálogo, schemas, enumerações de
  ferramentas e declarações do SDK. Preservar campos obrigatórios, opcionais,
  tipos, limites e valores enumerados já definidos.
- Construir a lista de funções para a sessão pela interseção do catálogo
  disponível no `ToolBroker` com as ferramentas autorizadas para o papel pelo
  grafo/manifesto. Para manifestos sem papéis de grafo, manter os filtros de papel atuais. A
  declaração de uma função nunca substitui a validação de autorização do broker.
- Encaminhar cada chamada diretamente à operação interna correspondente e
  preservar as verificações existentes de papel, `WritableRoots`,
  `AuthorityFiles`, fontes protegidas, limites de chamadas, middlewares,
  redação, journal e traces.
- Manter `engine_submit` com resultado estruturado obrigatório e a mesma
  validação de critérios, verdict, findings e handoff. Manter `engine_script`,
  web e MCP conforme as configurações e permissões existentes; não habilitar
  ferramentas nativas de shell ou edição do Copilot CLI.
- Usar as ferramentas individuais visíveis na sessão para descoberta. Não
  registrar `engine_call` nem `engine_catalog` no SDK. Chamadas diretas são a
  única interface: não criar flag de compatibilidade nem configuração no
  manifesto. Preservar a identidade dos contratos/provas existentes.
- Atualizar os prompts e templates pertinentes para remover instruções sobre o
  envelope de `engine_call` no modo direto. As chamadas diretas devem ser
  demonstradas com os nomes e argumentos reais das funções.

## Out of scope

- Remover ou enfraquecer as guardas do `ToolBroker`, manifesto, grafo ou
  middlewares.
- Habilitar ferramentas nativas de edição, terminal, shell ou acesso arbitrário
  a arquivos.
- Reparo automático/coerção de argumentos, retry de chamadas, taxonomia de
  falhas, hooks de sessão ou recuperação em runtime; são fases posteriores.
- Prometer que o schema impede erros durante a geração ou que todos os modelos
  obedecem igualmente às restrições do provedor.
- Alterar `engine_submit`, a semântica de conclusão, gates, revisão, orçamento,
  tentativas ou conteúdo de provas existentes.
- Exigir chamadas a modelos reais nos testes determinísticos.

## Tasks

- Implementar o registro de definições e o mapeamento entre nomes externos,
  contratos/schema e nomes internos do `ToolBroker`.
- Gerar as funções do SDK a partir das definições permitidas, expondo o schema
  da ferramenta selecionada diretamente, sem objeto genérico aninhado.
- Adaptar o `CopilotRunner` para registrar as operações diretamente em todas
  as sessões e remover o registro e a seleção do wrapper anterior.
- Aplicar a allowlist do papel/grafo antes da criação da sessão e manter as
  validações finais no broker. Chamadas não permitidas devem continuar sendo
  rejeitadas, mesmo que tentem contornar a lista de funções expostas.
- Atualizar instruções/templates para ensinar somente as chamadas diretas.
- Adicionar testes determinísticos que inspecionem os schemas reais das
  declarações do SDK e invoquem essas funções, provando o encaminhamento ao
  broker e as políticas preservadas.
- Testar nomes externos duplicados/desconhecidos, argumentos no nível raiz,
  campos obrigatórios e opcionais, valores fora dos limites, filtragem por
  papel/grafo, tentativa de escrita não autorizada, submissão tipada e ausência
  das ferramentas genéricas na sessão.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests`
  passam.
- Em cada sessão, o SDK recebe uma ferramenta por operação autorizada,
  com schema correspondente aos argumentos reais no nível raiz; nenhuma delas
  exige `engine_call`, `name`, `arguments` ou `parameters`.
- Uma chamada direta válida alcança a operação interna correta. Chamadas
  inválidas ou não autorizadas não produzem efeitos nem contornam as políticas
  do broker.
- A lista exposta respeita a allowlist do papel/grafo e não amplia capacidades
  declaradas no manifesto.
- `engine_submit` continua obrigatório e validado; texto livre não conclui uma
  execução. `engine_script`, web e MCP mantêm a configuração/permissões atuais.
- As declarações e a allowlist do SDK não contêm `engine_call` ou
  `engine_catalog`. A CLI não oferece opção para reativá-los. Nenhuma nova
  propriedade de manifesto ou mudança de hash de contrato é necessária.
- Testes cobrem os schemas apresentados às declarações reais `AIFunction` e o
  round-trip de chamada sem usar modelos remotos.
- A documentação não afirma constrained decoding, redução de falhas em
  produção ou ganho de custo/latência sem medição comparativa.
