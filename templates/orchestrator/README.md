# Funcionamento Base do Orquestrador (`templates/orchestrator`)

Esta pasta reúne o kit de funcionamento base do **SpecEngine** para configurar, validar e operar loops autônomos de especificações e experimentos.

## 1. Estrutura desta pasta

| Arquivo | Papel |
|---|---|
| `manifest.base.json` | Manifesto de referência com governança de papéis, escalonamento, `specProfiles`, servidores MCP e configuração do loop autônomo já atualizados para a geração **MAI Code 2** (`mai-code-2`, `mai-code-2-flash`) e **Gemini 4** (`gemini-4-argon`, `gemini-4-carbon`, `gemini-4-hydrogen`, `gemini-4-neon`). |
| `protocolo.base.md` | Protocolo operacional base definindo raízes permitidas/protegidas, uso de `engine_script`, contrato de experimentos (`experiment.json` / `result.json`), observabilidade (`progress.json`, `checkpoint.json`, `gate-events.jsonl`) e tratamento de prazos do gate. |
| `analysis-template.md` | Template parametrizado (`{{ITERATION}}`, `{{SPEC_ID}}`, `{{NEXT_ITERATION}}`, `{{PROPOSAL_FILE}}`) utilizado pelo `LoopPlanner` ao criar automaticamente a spec `<PREFIX><NN>z-analise` de cada iteração. |
| `gates/dotnet-solution.cs` | Gate base para restaurar (`--locked-mode`), compilar em `Release` e testar a solução principal de código. |
| `gates/research-experiments.cs` | Esqueleto de gate com controle de prazo global (`RESEARCH_GATE_BUDGET_SECONDS`), margem de segurança, eventos JSONL (`gate-events.jsonl`) e retorno com código `3` para pausa cooperativa sem perda de checkpoint. |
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
| **Analyst** | `gemini-4-carbon` | `afterCalls: 2` → `gemini-4-neon` | Investigação de falhas repetidas (`analyzeEvery: 2`) e modo `analyst-tuned` nas análises avançadas. |

### Perfis por Spec (`specProfiles`)

1. **`contexto-grande`** (`contextChars: 960000`, `maxToolCalls: 800`, `creditBudget: 1200`):
   - Voltado a specs `*z-analise` que inspecionam múltiplos `result.json` e `registry.jsonl`.
   - Usa `gemini-4-carbon` (com escalonamento para `gemini-4-neon` no Implementer/Analyst) e `gemini-4-argon` no Reviewer.
2. **`contexto-grande-economico`** (`contextChars: 480000`, `maxToolCalls: 800`, `creditBudget: 2400`):
   - Voltado a specs longas de implementação/execução experimental.
   - Usa `mai-code-2-flash` → `mai-code-2` → `gemini-4-hydrogen` na implementação, `mai-code-2-flash` → `gemini-4-argon` na revisão e `gemini-4-carbon` na análise.
3. **`replanejamento`** (`contextChars: 480000`, `maxToolCalls: 800`, `creditBudget: 1900`):
   - Voltado a revisões globais com permissão explícita em `authorityWrites`.
   - Usa `gemini-4-neon` em Implementer, Reviewer e Analyst.

---

## 3. Ciclo de Vida de uma Spec no SpecEngine

```text
Pending ──► Implementing (Implementer / Repairer)
                 │
                 ▼ (engine_submit: Pass)
            Verifying (Gates iniciais + verifyAddenda)
                 │
                 ├─► Falha nos gates ──► Implementing (próxima tentativa; Analyst a cada analyzeEvery)
                 │
                 ▼ (Gates OK)
            Reviewing (Reviewer independente)
                 │
                 ├─► Verdict: Repair ──► Implementing (findings entram no Ledger)
                 │
                 ▼ (Verdict: Pass)
        FinalVerification (Reexecução dos gates + prova de ContentHash)
                 │
                 ▼ (AutoCommit das escritas registradas em owned-writes.json)
               Done
```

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

---

## 4. Comandos Principais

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
