# Configurações no menu (aba Co-op → Configurações)

Pedido: dar pra mudar as opções do mod dentro do jogo, sem editar `BepInEx/config/com.kolber.soulstonecoop.cfg`.

## Onde

- Botão **Configurações** no canto inferior direito do painel Co-op (`Ui/CoopUi.cs`). Ele troca a visão do lobby pela de configurações (`Ui/CoopSettings.cs`) e vira **Voltar**. Esc / B do controle com as configurações abertas volta pro lobby (não fecha o painel). Fechar o painel volta pro lobby na próxima abertura.
- Duas colunas, como o lobby:
  - **Para todos (host)**: vale o valor do host pra sessão inteira. `UpgradeSelectionPause`, `UpgradePauseMaxSeconds`, `SharedXpBonus`, `CrusadeMapVote`, `CrusadeMapVoteSeconds`, `AllowRejoin`, `MaxPlayers`, `LobbyType`, `EnemyScalePerPlayer`, `ChestOpenBonusPerPlayer`.
  - **Só para você**: `PartyHud`, `TeamXpHud`, `[Gameplay] HoldToDash`, `LevelUpPanelPosition`, `EndRunWhenHostLeaves` (é do convidado: o host não lê), `ReplicaCastRadius`, `[Updates] CheckForUpdates`.
- Nada de `[Debug]` (TestKeys, Simulate*, PowersProbe, AutoHost, LevelUpFullPanel) nem dos ajustes finos (`LevelUpOverlayScale/Opacity`, `HoldToDashDelay`, `TaskAreaEmptySeconds`, `TaskBossSpawnDistance`, `SenderClock`, `Language`): esses continuam só no .cfg.

## Como grava

- Cada controle escreve no próprio `ConfigEntry` que o mod lê (`entry.Value = ...`, que respeita o `AcceptableValueRange`) e chama `ConfigFile.Save()`. O arquivo continua sendo a fonte: abrir as configurações faz `ConfigFile.Reload()`, então uma edição à mão com o jogo aberto também aparece.
- Todas são lidas onde são usadas, então a mudança vale na hora (o painel só existe no menu, então "na hora" = na próxima partida/votação/conexão). Exceções, com aviso na própria linha:
  - `CheckForUpdates`: lido só ao abrir o jogo → "Ao reabrir o jogo".
  - `MaxPlayers` e `LobbyType`: a sessão e o lobby da Steam são criados com eles (limite de membros, tipo do lobby, `SessionMax` mandado no Welcome) → "Na próxima vez que hospedar", e ficam travados enquanto há conexão (host, convidado, lobby sendo criado/entrando).
- Convidado: a coluna do host some e aparece "{host} é o host: valem as configurações dele. As suas valem quando você hospedar." (os valores locais dele ali não contam, mostrar seria enganoso).
- `UpgradePauseMaxSeconds` e `CrusadeMapVoteSeconds` ficam apagados quando a opção de que dependem está desligada.

## Controles

- Liga/desliga: checkbox do jogo (`Check_Options` / `Check_Options_Select`). Listas e números: `< valor >` com a seta `GameMode_Arrow` do jogo. Passos: pausa 15–300 s ou sem limite; votação 10–120 s; jogadores 2–8; inimigos +10% a +200% por jogador; baús +25% a +200%; alcance de efeitos 30–200 ou sem limite. Um valor digitado à mão entre dois passos aparece como está; as setas vão pro passo seguinte.
- Mouse: passar por cima destaca a linha e mostra a descrição embaixo da coluna da direita; clicar na linha liga/desliga ou avança; clicar nas setas sobe/desce.
- Teclado e controle (lidos direto do Input System, como o `LevelUpOverlay`): cima/baixo (setas, D-pad, analógico esquerdo, com repetição ao segurar) escolhem a linha; esquerda/direita mudam; Enter / Espaço / A liga/desliga ou avança. A linha escolhida vira a seleção do `EventSystem`, pra que um "submit" não aperte um botão do jogo embaixo do painel (o lobby em si continua sem navegação por controle, como antes). Com o pop-up de Opções do jogo aberto por cima, as teclas são dele.
- Som `UICheckbox` do jogo a cada mudança.

## Textos

Chaves `set.*` e `opt.*` (nome + `.desc`) em `Ui/LocTable.cs`, nos 8 idiomas (es/fr/de/ru/zh/ja por tradução automática, como o resto).

## Screenshots (debug)

`--coop-ui-shot <pasta>` agora também abre as configurações no fim: `12-settings` (sozinho), `13-settings-focus` (linha escolhida pelo teclado), `13b-settings-changed` (um passo numa seta: grava o .cfg e desfaz logo depois), `14-settings-hosting` (Máx. de jogadores / Lobby travados), `15-settings-guest` (convidado) e `16-settings-esc` (Esc volta pro lobby). Verificado em inglês e português, 1920x1080 e 2560x1080.

Não verificado com mão humana: clique real, teclado e controle de verdade (o modo de screenshot chama as mesmas funções, sem input).
