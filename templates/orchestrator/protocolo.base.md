# Protocolo Operacional Base do Orquestrador

Este documento serve como modelo de autoridade operacional (`protocolo.md`) para projetos conduzidos pelo **SpecEngine**.

## 1. Raízes e Permissões

| Caminho (relativo à raiz do workspace) | Uso | Escrita por agentes |
|---|---|---|
| `<solucao>/src`, `<solucao>/tests` | Código-fonte e testes da biblioteca/motor principal | sim (quando listado em `writableRoots`) |
| `research/<projeto>/lib/dotnet` | Código compartilhado da pesquisa e testes (`*.Tests`) | sim |
| `research/<projeto>/experiments/<exp-id>/` | Um experimento autocontido por diretório | sim |
| `research/<projeto>/analysis/` | Análises por iteração (`iter-NN.md`) e tabelas | sim |
| `research/<projeto>/literatura.md` | Fichas de literatura verificáveis | sim |
| `research/<projeto>/carry-forward.md` | Estado consolidado transportado entre iterações | sim |
| `research/<projeto>/loop/next.json` | Proposta estruturada da próxima iteração | sim |
| `research/<projeto>/runs/` | Saídas geradas exclusivamente pelos gates (`result.json`, `checkpoint.json`, `progress.json`, `registry.jsonl`) | **não** (fora do snapshot) |
| `research/<projeto>/orchestrator/`, `specs/`, `plano.md` | Infraestrutura e documentos de autoridade | **não** (exceto via perfil com `authorityWrites`) |
| `spec-engine-build/` | Código do orquestrador SpecEngine | **não** |

## 2. Execução e Gates

Os agentes **não** executam `dotnet build`, `dotnet test` ou experimentos diretamente em terminal livre:

1. **Verificação automática pelos Gates:** Após cada `engine_submit` com `verdict: Pass`, o SpecEngine executa os comandos de `verification` definidos no `manifest.json`.
2. **Inspeção de falhas:** A saída dos gates fica disponível via `engine_call verify.last`. Os artefatos produzidos em `runs/` podem ser lidos via `files.read`.
3. **Scripts diagnósticos isolados (`engine_script`):** Disponível para diagnósticos rápidos e composição de ferramentas (`Diagnostic` ou `ToolComposition`) em contêiner Docker sem rede, raiz somente leitura, limite de 120 s / 1 GB / 2 CPUs. Lê arquivos do workspace via protocolo `TOOL {"name":"files.read",...}` em `stdout`/`stdin` e grava `/output/result.json`.

## 3. Contrato de Experimentos, Cache e Retomada

Cada diretório `experiments/<exp-id>/` contém um `experiment.json`:

```json
{
  "id": "exp-001-exemplo",
  "spec": "PROJ-I01a-exemplo",
  "kind": "hypothesis",
  "workload": "cpu-baseline",
  "hypothesis": "Descrição falsificável da hipótese ou diagnóstico.",
  "command": ["dotnet", "run", "run.cs", "--", "--seeds", "10"],
  "timeoutSeconds": 3600,
  "dependsOn": ["research/exemplo/lib/dotnet"],
  "archived": false
}
```

### Regras de Cache e Checkpoints

- **Chave determinística (`RUN_KEY`):** Calculada a partir do hash dos arquivos do experimento e dos caminhos em `dependsOn`, **ignorando** `README.md` e projetos de teste (`*.Tests`) para evitar invalidação acidental por documentação ou novos testes.
- **Preservação de progresso:**
  - Experimentos longos gravam atomicamente `checkpoint.json` (unidades concluídas), `progress.json` (estado, porcentagem e atividades) e `progress-events.jsonl` (início, conclusão de unidades e heartbeat a cada 30 s).
  - O resultado final (`result.json`) só é aceito pelo gate e pelos consumidores quando o rastreamento (`progress.json` / `checkpoint.json`) marca a execução como concluída (`status: "completed"`).
- **Orçamento de tempo do Gate e pausa cooperativa (Exit Code `3`):**
  - O gate respeita `RESEARCH_GATE_BUDGET_SECONDS` (ou o `timeoutSeconds` da verificação no manifesto), reservando `RESEARCH_GATE_MARGIN_SECONDS` (padrão 600 s) de margem e exigindo `RESEARCH_GATE_MIN_START_SECONDS` (padrão 900 s) para iniciar um novo experimento longo.
  - Quando o prazo é atingido, o experimento recebe sinal de parada cooperativa, salva seu checkpoint e o gate registra `status: "interrupted"` (`stoppedBy: "gate-deadline"`), encerrando com código `3`. Na próxima execução com a mesma chave, o trabalho retoma de onde parou.
- **Arquivamento (`archived: true`):** Quando `lib/dotnet` precisar mudar em iterações posteriores, arquive os experimentos já concluídos de iterações passadas para que não sejam reexecutados desnecessariamente.

## 4. Governança de Modelos (MAI Code 2 e Gemini 4)

- **Implementer / Repairer:** Iniciam com `mai-code-2`, escalando para `gemini-4-hydrogen` (após 4 chamadas) e `gemini-4-neon` (após 8 chamadas). Em perfis econômicos (`contexto-grande-economico`), iniciam em `mai-code-2-flash` → `mai-code-2` → `gemini-4-hydrogen`.
- **Reviewer:** Inicia com `mai-code-2-flash` e escala após 2 chamadas para `gemini-4-argon` (ou `gemini-4-argon` → `gemini-4-carbon` em `contexto-grande`).
- **Architect / Analyst:** Iniciam com `gemini-4-carbon` e escalam após 2 chamadas para `gemini-4-neon`.
