# Status negativos dos inimigos compartilhados entre jogadores (1.10.0)

Código: `src/SoulstoneCoop/Enemies/EnemyStatusSync.cs`.

## Problema

Cada jogador tinha os status só na **própria** cópia do inimigo (host: o inimigo real; convidado: o fantoche). O dano dos DoTs somava (o convidado mandava os ticks como `ClientDamage`), mas:

- os acúmulos não se juntavam: o Doom só estoura antes do fim quando o dano guardado mata, e o Brittle soma dano extra aos DoTs, cada um contando só os acúmulos de um jogador;
- cada jogador via só os próprios status na barra de vida (queimadura, sangramento, veneno, Doom, lentidão...);
- Fragility / Exposed / Condemned de um não aumentavam o dano do outro;
- a lentidão do convidado não fazia nada: quem move o inimigo é o host.

## Desenho: o inimigo do host guarda os acúmulos de todos

- **Captura (os dois lados):** `AbnormalStatusComponent.ApplyEffects` (0x4F1E40, a mesma entrada dos bloqueios 4C/4D e da captura do proxy) num inimigo nosso (host: rastreado e vivo; convidado: fantoche vivo). Prefixo (prioridade `Last`) lê as coleções direto da memória; o finalizer lê de novo e a **diferença** (o que a chamada adicionou, já com sinergias, feridas e sorteios decididos pelo jogo) vai para um acumulador por (origem, netId). Chamada aninhada no mesmo inimigo não conta duas vezes (a de fora já tem a diferença).
- **Offsets:** `NativeFieldInfoPtr_*` + `il2cpp_field_get_offset`, resolvidos uma vez. Falhou qualquer um: recurso desligado (`Shared enemy statuses OFF`), comportamento antigo.
- **Convidado → host** (`ClientEnemyStatus = 73`, 10 Hz, ReliableUnordered): o host soma direto nas coleções do inimigo real, **sem** `ApplyEffects` (nada de atacante registrado, procs ou dano instantâneo de novo: o convidado já fez isso), e repassa para os outros convidados.
- **Host → convidados** (`EnemyStatus = 72`): tudo que os inimigos do host ganharam de outra origem (host, invocações, veneno espalhado na morte, Doom espalhado...), só inimigos a até 80 m daquele convidado; nunca ecoa para quem aplicou.
- **Ticks:** o host dá todos os ticks. No convidado, os ticks dos fantoches (`AbnormalStatusComponent.UpdateAll`, flag `InStatusTick`) ficam só visuais: `ClientPuppetHealthClampPatch` não chama mais `RecordDamage` para eles (o clamp de HP ≥ 1 continua).
- **Bloqueios no convidado:** status aplicados nos fantoches durante o `UpdateAll` (estouro do Doom espalhando...) e o veneno espalhado na morte de rede do fantoche (`ApplyEffects` com `ignoreWounds` e `ignoreSynergies` durante `ClientPuppets.ApplyingNetworkDeath`): o host faz e manda.

### Aplicação direta (receptor)

Os danos guardados têm o sinal do jogo: DoT, Doom e Brittle são variações de vida **negativas** (5 acúmulos de sangramento: `TotalDamagePerTick` 0 → -33, multiplicador 0,1). A diferença vai com o sinal e o receptor soma do mesmo jeito (a 1ª versão cortava em `max(0, …)` e os acúmulos do outro chegavam sem dano).

| Status | Chamada | Observação |
|---|---|---|
| Burn | `BurnCollection.AddCount(n, src, abn, None, dano/(mult·n), false, chance, 0)` | `TotalDamagePerTick += dano·mult·n`: o dano por acúmulo é dividido pelo `_damagePerTickMultiplier` do receptor |
| Bleed | `BleedCollection.AddCount(n, src, abn, None, dano/(mult·n), false)` | idem |
| Poison | `PoisonCollection.AddCount(n, aplicador, src, abn, None, dano/(mult·n), false, chance, extra)` | aplicador no host: o proxy (`RemoteProxy`) do convidado, para o espalhamento na morte achar uma entidade |
| Doom | `DoomList.Add(new DoomStatus(n, aplicador, src, abn, None, dano/n, false, mods))` + `RemainingDoomDuration` | os campos do struct são readonly: o construtor do jogo monta id e bits |
| Brittle | `AddCountAndDamage(n, dano/n)` | `Damage += n·dano` |
| Wound | `EndTime = max(atual, Global.ScaledTime + restante)` | vai o tempo restante (relógios diferentes) |
| Contagem (12) | `AbnormalCountCollection.AddCount(n)` | Shattered, Slow, Fragility, Weakness, Dazed, Disoriented, Distracted, Exposed, Debilitated, Crippled, Disarray, Condemned |
| Timers | `Effective{Burn,Bleed,Poison}DamageTimer` | só convidado → host (o jogo usa o do último aplicador) |

`src` = 0 e `abn` = uma entrada nossa no `AbnormalRegistry` (`AddAbnormal("SoulstoneCoop.PartnerStatus", 0x5C0F57A7)`, registrada de novo se o registro foi limpo), `logStats` desligado.

- **Por que não um índice "fora" (0x1F0+, a 1ª versão):** os dois índices do `AbnormalStatusId` são posições em `Skill.IndexToName/IndexToHash` e `AbnormalRegistry.IndexToName/IndexToHash`. O log de overkill na morte (`LogBleedOverkillDamage` 0x4F6CC0, `LogBurnOverkillDamage` 0x4F7200, chamados por `UnitUtil.ChangeEntityHealth`) faz `GameStats.AddDamageDoneBySkill(IndexToName[src], IndexToHash[src], ...)` e, com `abn != 0`, `AddDamageDoneByAbnormal(...)` **sem olhar `logStats`**: índice além do fim → `ArgumentOutOfRangeException` dentro do `ChangeEntityHealth`, a morte fica pela metade (visto no autoteste: 164 exceções). O índice 0 de skill sempre existe depois da 1ª skill configurada (sem nenhuma, os DoTs não são aplicados: `noIndex`).
- **Por que uma entrada própria de abnormal:** a entrada por fonte (per-source) é achada pelo id (`src | abn << 9`), e o `logStats` dela é um OU dos acúmulos. Com (0, 0) os acúmulos do outro podiam cair na entrada de uma skill do próprio jogador e contar nas estatísticas dele. Com a nossa entrada isso não acontece.
- **Overkill:** os dois logs de overkill são pulados (prefixo, `EnemyStatusBurnOverkillPatch` / `EnemyStatusBleedOverkillPatch`) nos inimigos que receberam queimadura/sangramento de outro jogador (`ForeignDots`, por ponteiro do componente; esquecido no Tick seguinte e entre runs). Só a estatística de overkill desse inimigo se perde.

### Pacote

Depois do byte de tipo: `count u16 | count × (netId u16 | mask u32 | campos na ordem da máscara)`. bit0 burn (n u16, dano f32, chance f32) · bit1 bleed (n, dano) · bit2 poison (n, dano, chance f32, extra u8) · bit3 doom (n, dano, 5 × mod f32, timer f32) · bit4 brittle (n, dano) · bit5 wound (restante f32) · bit6 timers (3 × f32, só convidado → host) · bits 8–19 contagens (u16 cada). Até 120 entradas por pacote. Acumulação: soma de acúmulos e dano; chances, mods e ferida pelo máximo; timer do Doom e timers de tick o último.

## Limitações

- Os acúmulos de outro jogador não somam no dano extra de "queimadura na morte" (`burnDamageOnDeathMultiplier` = 0); só a chance vai.
- Atordoamento não é status de acúmulo: fora disto.
- Inimigo a mais de 80 m de um convidado: ele não recebe os status que outros puseram ali.

## Logs

`[SoulstoneCoop][statuses]`: offsets na inicialização; registro da entrada de abnormal; as 8 primeiras entradas aplicadas de cada run (`#netId got from slot N: burn 3 (12,0/tick), slow 2`); a cada 5 s `captured / sentEntries / packets / kB / recv / applied / unknown (netId que não existe mais) / dead (inimigo já morrendo: o golpe que pôs o status matou) / farSkipped / spreadSkipped / visualTicks / tickSkipped / overkillSkipped / noIndex / errors / depthLeaks`.
