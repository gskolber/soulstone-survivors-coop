# Issue #11: materiais de arma para os convidados (notas)

Relato: o convidado não ganhava materiais de arma (e na 1.7.0 nem via os minérios e os cristais de cura).

## Como os materiais chegam ao convidado

- Os minérios (`Resources/Minerals/{ItemId}-Ore`) e os cristais de cura (`Minerals/Heal-Crystal`) são do host
  (`GameManagerMineralSpawnComponent` / `GameManagerHealingCrystalSpawnComponent`). Desde a 1.10 eles são espelhados
  como marionetes (`HostEnemySync.IsNeutralSpecial`); o golpe do convidado vai pro host (`OnClientDamage`), que mata o
  real.
- No host, a morte chama `LootUtil.ProcessLoot` (0x6FA180). `LootSync.CaptureOnHost` manda os argumentos (`LootDrop`):
  para cada item `ItemId`, `Chance`, `QuantityMin`, `QuantityMax`. O convidado roda o mesmo cálculo com o **próprio**
  jogador.
- O que o jogo faz com os itens (0x6FA180, decompilado em `tools/decompiled_fase3b_named.txt`): para cada item, pula se
  `Chance < RandomUtils.Range(0, 1)`; quantidade `RandomUtils.Range(min, max)` (int, max exclusivo); bônus de afixo
  para minerais por raridade (`AffixGameplayData.BonusData` + `HiddenBonusData`: Common 0x28, Uncommon 0x2C, Rare 0x18,
  Epic 0x1C, Legendary 0x20); depois, para cada entidade do time Players, `(1 + Runes.ExtraMaterialsPercentage)` x
  `(1 + Stats.MineralModifier)` (ou `LootModifier` se não for mineral). Drop não instantâneo: um `ItemProjectile` por
  unidade (o `DoOnReachedTarget` soma em `InventoryData.Items`); instantâneo: `LootUtil.AddItemToEntity`.
- Os itens ficam em `InventoryComponent.InventoryData.Items` e o jogo grava no perfil em
  `InventoryComponent.SaveToProfile`, chamado pelo `EndGamePanelManager.ShowEndingScreen`.

## O risco que existia

O convidado montava uma `List<ItemDropRuntimeData>` (struct não-blittable no interop) para o `ProcessLoot`. Se isso
falhasse uma vez, `_itemListBroken` mandava todo drop seguinte usar a lista da própria marionete, e baús/depósitos sem
marionete ficavam sem nada, em silêncio. Nenhum log mostrou `builtItems > 0`.

## O que mudou (1.12)

- Os itens de cada drop vão num `ProcessLoot` só deles (XP 0, sem moedas/power-ups); XP, prestígio, moedas e power-ups
  vão na outra chamada. Uma falha num lado não leva o outro.
- A lista montada é **lida de volta** (o que o jogo vai ler) antes do uso: id, chance, mínimo e máximo de cada entrada.
- Antes da chamada, `LootUtil._queryList` (lista de rascunho onde o jogo põe o time Players quando um item passa no
  sorteio) recebe um `null` sozinho. Depois: ainda o `null` = nenhum item passou; senão a lista diz a quem o jogo deu.
  Se o nosso jogador não está lá, o jogo não deu nada pra ele.
- **Prêmio próprio** (`LootSync.AwardItemsLocally`) quando a lista não pôde ser montada/lida, ou quando a chamada do jogo
  não chegou no nosso jogador: o mesmo sorteio e as mesmas contas acima, só pro jogador local, pelo caminho do jogo
  (`ItemProjectile.FireProjectile` por unidade; se lançar, `AddItemToEntity` com o resto). Ele **substitui** a chamada
  do jogo naquele drop, nunca as duas. Se a chamada do jogo lançar exceção no meio, o drop fica como está (sem prêmio
  em dobro) e os seguintes usam o prêmio próprio. O perfil nunca é escrito pelo mod.
- A lista da marionete não é mais usada.
- Log: a telemetria do cliente ganhou `run items: itemDrops builtItems gameCalls gameMissedUs ownAward listBroken
  unknownItems errors awarded=[ItemId xN]`. No `SaveToProfile` (fim da run, host e convidado) sai
  `Run summary at SaveToProfile ...: ...; saving items [...]` e os contadores zeram.

## Fins de run do convidado (tarefa 2)

Todos passam pelo fluxo do jogo que chega no `ShowEndingScreen` -> `SaveToProfile`:

- **Derrota**: `CoopLife.FinalDeathLocal` mata o jogador pelo `UnitUtil.ChangeEntityHealth` (ou marca `HasBeenKilled`);
  o `DeathSequenceManager.DeathSequenceRoutine` do jogo chama o `ShowEndingScreen`.
- **Desistir** (do host, do próprio convidado sozinho, host caiu com `EndRunWhenHostLeaves`, run velha após reconexão):
  `GameManagerUtil.Surrender` do jogo (mata os jogadores -> sequência de morte).
- **Vitória / portal Home**: o objetivo é completado do lado do convidado e ele entra no portal pelo código do jogo
  (`PortalSync.EnterHomePortal` -> `OnPlayerEnterPortal` do game manager do mapa: Survivors, BossRush, Mastery,
  Cruzada; no Survivors isso leva ao `GameManagerUtil.OnEnterHomePortal`, que chama o `ShowEndingScreen`. Os outros
  managers não foram decompilados aqui: o log `Run summary at SaveToProfile` mostra se chegaram).
- **Host caiu com `EndRunWhenHostLeaves` desligado**: o aviso manda desistir pelo menu de pausa (Surrender do jogo). Sair
  do jogo sem isso não grava, igual ao jogo solo.
- **Endless / BossRush / Cruzada (troca de fase)**: não é fim de run; o código de portal do jogo (Endless) e o
  `CrusadeSync` (`SetCrusadeEndlessData` + `CopyInventoryData`) levam o inventário pra fase seguinte; grava no fim.

Nenhum patch do mod pula `DeathSequenceRoutine`, `OnEnterHomePortal`, `ShowEndingScreen` ou `SaveToProfile`; nada foi
mudado no `CoopLife`. O log `Run summary at SaveToProfile` confirma em cada teste que o fim chegou lá.

## Outras correções

- `XpBonus`: o multiplicador de XP de um parceiro é limitado a 10 (antes aceitava até 1000); não finito ou negativo é
  ignorado.
- `--coop-no-loopguard` e `--coop-autotest-enemyscale` só valem com `--coop-autotest` (sem ele, aviso no log).
  `test-local.ps1` avisa se `-NoLoopGuard`/`-Heroes`/`-Misc`/`-Objects`/`-EnemyScale` vierem sem `-AutoTest`.

## Teste automático

```
powershell -ExecutionPolicy Bypass -File tools\test-local.ps1 -AutoTest -Objects
python tools\autotest-report.py dist\test-local\<data-hora>
```

O host (A) cria 2 minérios, 2 cristais de cura e um baú. O convidado (B), em segundos depois do início do roteiro:

- 10 s: guarda `InventoryData.Items` e quebra os minérios (`-Ore`), anotando o `ItemId` de cada um pelo nome;
- 17 s: `CHECK PASS/FAIL X11 guest's InventoryData.Items grew after breaking an ore (issue #11)` (compara os materiais
  daqueles `ItemId`, ou todos os itens se o nome não deu o id; detalhe com o resumo do `LootSync`);
- 18 s: vida em 40%, mede a regeneração própria por 3 s;
- 21 s: teleporta ao lado do cristal e quebra;
- 28 s: `CHECK PASS/FAIL X11 healing crystal heals the guest` (ganho maior que a regeneração esperada + 2% da vida).

O relatório tem a seção `issue #11` com esses checks e as linhas de loot de cada janela.
