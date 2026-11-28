# Otimização reutilizável de harness

Importe `graphs/harness-optimization.json` como módulo autocontido. Ele incorpora o snapshot versionado do role set; `roles/harness-optimizer.json` mantém a mesma definição como artefato reutilizável em grafos consumidores. Não importe ambos no mesmo manifesto, pois identificadores de módulos não podem colidir.

O manifesto consumidor declara os gates `harness-eligibility`, `harness-proposal-policy`, `harness-probe` e `harness-archive-selection`, além da raiz gravável `candidate-workspace`. Esses gates tornam elegibilidade, política da proposta, probe e seleção auditáveis sem colocar ROI, promoção ou autoatualização no motor.

O gate `harness-eligibility` usa parâmetros declarativos de `graph.parameters` e deve considerar execuções passadas, similaridade, reutilizações futuras e custo de análise, probe e revisão. O desfecho negativo segue para `skip`, sem invocar `HarnessOptimizer`, criar probe ou consumir créditos do papel.

O ramo positivo invoca o papel somente-leitura, valida a proposta, executa um único subgrafo de probe em `GitWorktree` e rejeita regressão, falha ou política inviável. `harness-archive-selection` arquiva somente um snapshot append-only do mesmo `workloadProfile` e `taskFamily`, preservando o snapshot pai. Mudanças de autoridade, gates, avaliadores ou orçamentos nunca são automáticas: exigem aprovação humana estruturada.

As fixtures `../fixtures/objective-long.json` e `../fixtures/objective-short.json` representam, respectivamente, reuso provável suficiente e um objetivo curto sem benefício agregado.

> ⚠️ **Ao compor grafos com ciclo de reparo:** todo nó `Agent` revisitado pelo ciclo (`review`, `analyst`…) precisa de `maxCalls >= repair.maxCalls + 1`, e `maxVisits` precisa ser pelo menos esse valor. Caso contrário, a execução falha com `No '<id>' excedeu maxCalls.` / `excedeu maxVisits.` em vez de ir para `blocked`. Veja a regra 4 em [`../README.md`](../README.md).
