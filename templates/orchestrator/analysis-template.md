# Análise e decisão: iteração {{ITERATION}}

**Feature ID:** {{SPEC_ID}}

## Goal

Analisar os resultados das specs desta iteração, decidir o próximo passo do
loop e escrever a proposta da iteração {{NEXT_ITERATION}} em
`{{PROPOSAL_FILE}}`.

Specs da iteração:

{{ITERATION_SPECS}}

## Scope

- Ler `runs/registry.jsonl` e os `result.json` dos experimentos da iteração,
  além dos handoffs das specs acima.
- Quando os números exigirem agregação adicional, escrever um experimento
  diagnóstico ou usar `engine_script` (perfil `Diagnostic`) sobre os resultados
  registrados.
- Pesquisar a literatura (web e servidores MCP configurados) quando a decisão
  depender de evidência externa, registrando as fichas em `literatura.md`.

## Out of scope

- Implementar o próximo experimento: isso fica para as specs da iteração
  seguinte.
- Alterar arquivos de autoridade (`plano.md`, `orchestrator/` ou `specs/`).

## Tasks

- Escrever `analysis/iter-{{ITERATION}}.md` com:
  - o que foi testado;
  - tabela de resultados citando a chave e o SHA-256 do `result.json` no registro;
  - comparação com baselines e estado das hipóteses;
  - limitações e bugs encontrados.
- Aplicar as regras de decisão do plano: `Deepen`, `ScaleUp`, `Pivot`,
  `RefuteBranch` ou `Stop`.
- Atualizar `carry-forward.md` com:
  - configurações vencedoras ou observações consolidadas;
  - hipóteses descartadas, com o motivo;
  - bugs corrigidos;
  - perguntas abertas e próxima ação.
- Escrever `{{PROPOSAL_FILE}}` com `iteration` = {{NEXT_ITERATION}}, conforme
  o `protocolo.md`. Cada spec proposta deve ser autocontida e executável em uma
  sessão (evitar misturar refatoração de biblioteca compartilhada com
  experimentos de longa duração na mesma spec).
- Arquivar (`archived: true`) os experimentos concluídos que não devam rodar
  de novo.

## Acceptance

- `analysis/iter-{{ITERATION}}.md` existe, e todo número citado tem
  referência verificável a `runs/`.
- `carry-forward.md` foi atualizado com a decisão da iteração
  {{ITERATION}}.
- `{{PROPOSAL_FILE}}` tem `iteration` {{NEXT_ITERATION}}, uma decisão
  justificada por evidências e passa no gate `research`.
