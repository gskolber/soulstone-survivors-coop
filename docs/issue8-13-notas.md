# Issues #13 e #8: pausa de upgrade para todos e o autocast que parava (1.10.0)

## Issue #13: pausa global enquanto alguém escolhe upgrade

**Regra:** `PAUSA = algum jogador na run tem escolha de upgrade pendente`. O jogo só volta quando todos escolheram tudo o que tinham na fila.

### Estado pendente de um jogador (`Net/UpgradePause.ReadLocalPanel`)

- Pendente = popup do `LevelUpPanelManager` visível ou fechando (`TimeUtil.LevelUpTime == 0`, `PowerUpAnimation.CurrentTime/TargetVisibility > 0`, ou a troca de skill `ReplaceSkillsAnimation`) **ou** pedidos na fila (`PowerUpRequests.Count > 0`) com `GamePreferences.AutoLevelUpEnabled` ligado.
  - A fila cobre o intervalo entre dois popups seguidos (o próximo pedido está na fila enquanto o anterior fecha): não há frame "falso".
  - Com o auto level-up desligado o jogo não abre o popup sozinho; os pontos ficam no contador e só o popup aberto conta (não dá pra obrigar alguém a abrir).
- Popup segurado por cutscene de chefe ou troca de mapa da Cruzada (`CrusadeLevelUpTransitionPatch` → `UpgradePause.NotePopupHeld`) **não** conta: ele fica escondido e congelado, e a cutscene precisa rodar. Sem isso: pausa esperando o popup, popup esperando a cutscene.
- Fim de jogo (`EndGamePanel` visível): não pendente (o jogo limpa a fila).

### Quem pausa o quê

- **Local, na hora:** com o modo ligado, `LevelUpPolicy.Decide` não tira mais o fator `LevelUpTime` do `timeScale` (só tira com o popup segurado). O popup é o painel cheio do próprio jogo, o mesmo do solo, que já funciona com `timeScale = 0` (mouse, teclas, controle, reroll / banish / lock / skip, troca de skill). O overlay compacto só vale com o modo desligado.
- **Rede, autoridade do host:**
  - `UpgradeState = 105` (cliente → host, ReliableOrdered, não repassado): `run i32 | stage i32 | seq u16 | pending u8 | queued u8`, na mudança e a cada 2 s na run.
  - O host faz o OR do próprio estado com os relatos (só jogadores presentes, na run, do mesmo `run/stage`) e manda `UpgradeBarrier = 106` (host → clientes, ReliableOrdered): `run i32 | stage i32 | seq u16 | mask u16 | flags u8 (1 = modo ligado)`, na mudança, a cada 2 s e pra quem conecta.
  - Cada máquina congela (`PauseSync`, `timeScale = 0`) quando a máscara tem **outro** jogador. O próprio bit vem do estado local (sem ida e volta).
  - Pacotes novos; nenhum layout antigo mudou. Versões diferentes já não conectam.
- **Pacotes velhos:** todo relato e toda máscara levam o `RunSync.LocalMatch` (id da run, estágio). De outra run/estágio não contam; `seq` mais antigo é descartado; conexão nova começa a sequência do zero.
- **Saídas:** `Players.Left` limpa o estado do slot na hora (host e clientes); quem sai da run (`InRun` falso) deixa de contar; sem ninguém conectado, nada remoto segura. Quem reconecta manda o estado de novo e, com o popup ainda aberto, pausa todo mundo outra vez.
- **Reset:** `PauseSync.ResetForRun` (início, restart, portal, mapa da Cruzada) e mudança de `run/stage`.

### Junto com as outras pausas

`PauseSync.OnLocalTimeComputed`: `timeScale = 0` se **qualquer** fonte segura (Esc de outro jogador, carregamento do outro, seleção de upgrade de outro); senão fica o valor do jogo. F4 e fechar o menu só mexem nas pausas de Esc (`_overrideMask`); a de upgrade só termina quando a última escolha acaba. O estado de Esc enviado (`PauseState`) não muda com o upgrade (`Choosing` só no modo desligado com o painel cheio de debug). `CoopLife` espera a escolha local terminar antes de encerrar a run de um cliente sem host.

### Config, textos, logs

- `[Coop] UpgradeSelectionPause = true` (chave nova; o valor do host vale pra todos).
- Faixa: `bn.upgrade_wait` ("Paused: {names} choosing an upgrade"), 8 idiomas (es/fr/de/ru/zh/ja por MT).
- `[upgrade-pause]`: seleção aberta / concluída com a fila, relatos no host, `GLOBAL PAUSE: pending players=[0,2]`, `Player 0 completed selection; pending=[2]`, `GLOBAL RESUME`, saída com seleção pendente, `Match held by the others' selections`.

## Issue #8: Legionnaire / Demon Hunter, os outros param de atacar

### O que se sabe da causa

`GameLoop.Update` roda ~150 `UpdateAll` em série (fase0, seção 7); uma exceção em qualquer um aborta o resto do frame, a cada frame que ela se repete. O relato (anda, pega XP, sobe de nível, nunca mais ataca até o mapa acabar) bate com um laço falhando a cada frame antes do que esses jogadores precisam pra atacar. É a causa provável que o filtro de invocações da 1.3.0 atacou (`docs/invocacoes-ascensao-notas.md`): a cópia de uma skill de invocação no `RemoteCaster` criava uma unidade de verdade com o Dummy como dono.

O que foi visto de fato:

- **Log real da 1.9.0** (cliente, fim da run): depois de `Remote caster 0 recycled`, `SpawnAreaEffectByDistanceOverDurationEffect.OnUpdate` → NRE em `SkillEffect.UpdateAll` a cada frame até a cena acabar. Um efeito duradouro de uma cópia de skill do parceiro sobreviveu à cópia e ao caster.
- **Teste com 3 janelas, 1.10.0 e 1.9.0 sem mudança** (`-Heroes`): Legionário (ascensão invocando 16 `SummonRagedLegionnaires-Summon`), Caçador de Demônios (3 capturas, `SummonDemonicCreature-Summon`) e Bárbaro, 3 rodadas. Nas duas versões os outros continuaram atacando, sem exceção nos laços. As duas skills de invocação vêm sem a etiqueta Summon (`type=None`) e são reconhecidas pelos `SummonEntity*Effect`: não são enviadas; os outros veem só os clones visuais. **O #8 não se reproduz nesse cenário desde a 1.3.0.** O resgate do centurião caído em si (`SiegeExpertComponent.OnRescue`) não rodou: nenhum caído apareceu no mapa a tempo.
- **Teste sem a proteção** (`-NoLoopGuard`): o mesmo `SpawnAreaEffectByDistanceOverDurationEffect` lançando NRE a cada frame em `SkillEffect.UpdateAll` (712 vezes em 8 s) **não** parou o autocast local (16 lançamentos contra 14 antes): o `PlayerSkillAutoCastComponent.UpdateAll` roda antes do `SkillEffect.UpdateAll` ou à parte dele. Mas o resto do frame depois do `SkillEffect.UpdateAll` foi abortado a cada frame.

Ou seja: a proteção abaixo é contenção e diagnóstico pros laços onde as réplicas vivem, não a cura comprovada de um laço específico.

### Correção

1. **`Skills/UpdateLoopGuard`**: finalizer Harmony no `UpdateAll` de 27 laços (skill, efeito, projétil, área, autocast, caster, passivas, status, follow/followers, companion, fome, FallenLegionnaire, SiegeExpert, DemonicBinding(Stone), SoulHarvest, IA, CharacterAnimator). Em co-op (no solo nada muda): loga a 1ª exceção de cada tipo com a pilha do jogo, conta (resumo a cada 10 s), **engole** (o frame continua: o autocast de todos roda) e varre a lista daquele laço:
   - réplica de outro jogador cujo caster/cópia sumiu (efeito, projétil, área, skill): desligada (`OnDisable` tira da `ComponentList`);
   - cópia viva que quebra o laço: sai do caster e não é mais repetida na partida (`RemoteCaster.OnReplicaBroken`; só o visual daquela skill do parceiro);
   - autocast que não é o do jogador local e nunca foi configurado (`_casterEntity` nulo) ou é de entidade inativa / substituto: desligado;
   - objetos do jogador local e dos inimigos: nunca desligados, só reportados.
2. **`RemoteCaster.StopInFlight`**: antes de destruir cópias ou reciclar o caster (jogador saiu da run, desconectou, always-on parou, caster inativo), desliga os `SkillEffect` das cópias e recicla projéteis / áreas que apontam pra elas. Caster que ficou só inativo (no pool) também perde as cópias, que senão acordariam com o próximo uso do Dummy.
3. **`CastSync.Summons`**: além da etiqueta e dos `SummonEntity*Effect`, conta `Skill.ActiveSummonsByEffect` (unidades no mundo agora); um "não" é revisto a cada 15 s e o cache confere o nome do objeto (ponteiro reaproveitado).
4. **Vigia** (fallback): olha o próprio autocast. `ForceStopAutoCasting` que o estado de caído do mod deixou ligado 3 s depois de levantar → desligado (`RECOVERY`); o que o jogo ligou ou componente desligado → só reportado. O relatório lista os laços que lançaram exceção.

### Testes (feitos num PC, janelas da mesma instalação, conexão por 127.0.0.1)

- `tools\test-local.ps1 -Players 3 -AutoTest` (`AutoTest/CoopAutoTest.cs`), depois `python tools\autotest-report.py dist\test-local\<data-hora>`. Roteiro: só o host escolhe; um cliente com 3 na fila; host e cliente juntos (host escolhe primeiro e continua pausado); F4 do host durante a pausa; o terceiro cai com o popup aberto (os outros seguem), volta com ele aberto (todos pausam de novo) e escolhe; e um `SkillEffect` que lança exceção a cada frame. Última rodada: 51 verificações, 0 falhas.
- `-Players 2 -AutoTest -NoLoopGuard`: o mesmo roteiro com 2 janelas e sem a proteção (27 verificações, 0 falhas; medição da exceção acima).
- `-Players 3 -AutoTest -Heroes`: Legionário + Caçador de Demônios + Bárbaro (acima), também na 1.9.0 sem mudança (com stubs só pro script).
- Não testado: o resgate do centurião caído em si; jogo por Steam / internet de verdade (latência); controle físico (gamepad) no painel do jogo durante a pausa.

## Depois do primeiro teste do usuário (1.10.0)

- **Minimapa sumindo depois do upgrade** (`Ui/MinimapFix.cs`). Visto no jogo (`-AutoTest -Misc`, linhas `[minimap]`): quando o painel fecha, o jogo chama `MinimapManager.ShowOnPreferedPosition` e o próprio `MinimapManager.OnUpdate` esconde o minimapa de novo uns frames depois (sem passar por `Hide`, que fica dentro do `OnUpdate`). A tecla do minimapa (Tab: Corner → Center → None → Corner) termina no mesmo `ShowOnPreferedPosition`, e depois dele nada esconde: por isso três Tabs traziam de volta. Correção: se o minimapa estava na tela antes do painel abrir e está escondido 0,4 s depois de fechar, sem outro painel por cima e com a preferência diferente de None, chama `ShowOnPreferedPosition` uma vez. Testado sozinho e em dupla, 1 escolha e 2 na fila.
- **Minérios e cristais de cura para os convidados** (`HostEnemySync.IsNeutralSpecial`). `CommonCopper-Ore` e `Heal-Crystal` são `Entity` sem `TeamComponent` (team none) e fora do `EntityRegistry`; a checagem antiga exigia time, então o host nunca mandava, e o convidado não tem os próprios (spawners desligados). Agora entram como os outros especiais (marionetes, dano do convidado vai pro host, morte e loot vêm do host). Testado com 2 janelas: mesma lista e posições nas duas, o convidado quebrou os dele e o host perdeu os reais.
- **Baús**: no Survivors o baú do host aparece e abre para o convidado (testado). Nas runs de Mastery do log de 06/12 o host não registrou nenhum baú: não foi investigado.
- **Inimigos por jogador** (`EnemyScalePerPlayer`): com 2 jogadores, média de 35,8 vivos com 0 e 57,7 com 0,5 (60 s, mesmo mapa). Funciona; o valor do usuário ficou 0,5 (o padrão do mod continua 0).
