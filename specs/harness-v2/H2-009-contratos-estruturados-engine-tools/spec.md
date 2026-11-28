# H2-009: Contratos Estruturados para as Ferramentas do Agente

**Feature ID:** H2-009-contratos-estruturados-engine-tools

## Goal

Reduzir erros de chamada e explicações repetitivas tornando os contratos de `engine_call` e `engine_submit` diretamente estruturados e legíveis pelo modelo. As ferramentas devem receber objetos JSON tipados, sem exigir que o modelo serialize JSON dentro de uma string, preservando a validação do resultado e todas as políticas de autoridade existentes.

## Scope

- Substituir o parâmetro `arguments` serializado como string em `engine_call` por argumentos JSON estruturados, validados contra o schema da ferramenta selecionada.
- Expor ao modelo os nomes exatos das ferramentas disponíveis e schemas legíveis por máquina, incluindo campos obrigatórios, opcionais e tipos. Uma ferramenta sem argumentos recebe `{}`. Não aceitar aliases não declarados ou nomes com prefixos inventados.
- Substituir o parâmetro opaco `resultJson` de `engine_submit` por um objeto de resultado tipado, com schema explícito e conciso. O contrato não deve permitir que o modelo defina dados controlados pela engine, como consumo de créditos ou identificadores de execução.
- Manter validação de `verdict`, campos obrigatórios, findings e critérios cobertos contra a spec atual. Texto livre do assistente nunca conclui a execução; `engine_submit` continua obrigatório.
- Retornar erros de validação acionáveis e seguros, sem incluir conteúdo sensível, para que o modelo possa corrigir argumentos inválidos sem perder contexto.
- Usar APIs compatíveis com as versões de Copilot SDK e Microsoft.Extensions.AI já instaladas; não pressupor suporte a uma assinatura sem verificá-la.

## Tasks

- Atualizar as declarações de ferramentas e o catálogo/prompts para que o schema exibido ao modelo corresponda exatamente às funções executáveis, com instruções curtas e exemplos de chamadas válidas.
- Implementar conversão entre o objeto tipado recebido e os contratos internos existentes, mantendo o broker como autoridade final para allowlist, permissões por papel, caminhos graváveis, redação e validação.
- Adicionar testes determinísticos de contrato e round-trip cobrindo objetos e arrays, conteúdo multilinha, aspas, barras, Unicode e JSON dentro de conteúdo. Incluir argumentos ausentes/malformados, campos desconhecidos, nome de ferramenta inválido, critério desconhecido e submissão válida.
- Provar que uma chamada estruturada de escrita chega intacta ao broker e continua sujeita às mesmas guardas; casos inválidos devem falhar explicitamente, sem sucesso-shaped fallback.
- Não exigir chamadas a modelos reais nos testes de contrato.

## Out of scope

- Aceitar texto livre como substituto de `engine_submit` ou relaxar a validação do resultado.
- Ampliar ferramentas, papéis, raízes graváveis, autoridade ou permissões.
- Alterar modelos, orçamentos, limites de tentativas, gates ou semântica de autoatualização.
- Reescrever ferramentas que não dependem dos contratos `engine_call` e `engine_submit`.

## Acceptance

- `SpecEngine.sln` compila em Release e todos os testes de `SpecEngine.Tests` passam.
- O schema enviado ao Copilot apresenta `engine_call` com argumentos estruturados e `engine_submit` com resultado estruturado; nenhum exige JSON serializado dentro de um parâmetro string.
- Testes demonstram round-trip sem corrupção de conteúdo multilinha, aspas, Unicode e objetos JSON, além de rejeição explícita de payloads inválidos.
- Uma submissão tipada válida conclui o agente; texto livre, campos inválidos e critérios desconhecidos não concluem nem contornam a validação.
- As políticas existentes de ferramentas, autorização, escopo de escrita e redação permanecem inalteradas.
