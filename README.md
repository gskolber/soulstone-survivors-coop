# Soulstone Coop

Online co-op for [Soulstone Survivors](https://store.steampowered.com/app/2066020/Soulstone_Survivors/): up to 8 players in the same run, invited through Steam.

An unofficial fan mod, not affiliated with or endorsed by the game's developers. Built on [BepInEx 6](https://github.com/BepInEx/BepInEx) (IL2CPP).

<p align="center"><img src="docs/media/coop-ui-demo.gif" alt="The Co-op tab: inviting through Steam, direct IP and a lobby of 5 players" width="720"></p>
<p align="center"><sub><a href="docs/media/coop-ui-demo.mp4">Video (mp4)</a></sub></p>

- **Every game mode:** Survivors (with Endless and Boss Rush), Mastery and Crusade.
- **The host's world for everyone:** same enemies, bosses, chests, ore, map tasks, curses and objectives.
- **Played together:** team XP, shared debuffs on enemies, upgrade choices that pause everyone, revives, a party panel.
- **Your partners as they really are:** their hero, skin, skills, summons, ascensions and mini-game objects.
- **Easy to join:** Steam invite (no port forwarding), invite code or direct IP; reconnects by itself if your connection drops.

> **Current version: 1.12.** See [What works](#what-works) and [Known limitations](#known-limitations).

## Install

> **Only download the mod from this repository's [Releases](../../releases).** Copies, re-uploads and ports hosted anywhere else are not made or checked by the author and could contain anything. Each release lists the zip's SHA-256: check it with `Get-FileHash .\SoulstoneCoop-<version>.zip` in PowerShell. See [SECURITY.md](SECURITY.md).

1. Download the latest `SoulstoneCoop-<version>.zip` from [Releases](../../releases).
2. Close the game. In Steam: right-click **Soulstone Survivors → Manage → Browse local files**.
3. Extract the zip into that folder. `winhttp.dll` and the `BepInEx` folder must end up **next to** `Soulstone Survivors.exe`, not inside a subfolder.
4. Launch the game from Steam. A black BepInEx console opens too; don't close it. **The first launch takes a few minutes** while BepInEx sets up; later launches are fast.
5. A **Co-op** tab in the main menu means the mod is loaded.

Requirements: Windows, the game on version **1.5.3.2**, and **everyone on the same mod version** (different versions refuse to connect). The mod tells you in the main menu when a new version is out.

To update, extract the new zip over the old one. To uninstall, delete `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, the `dotnet` folder and the `BepInEx` folder from the game folder.

Not compatible with MelonLoader mods: only one mod loader can run at a time (see [#14](https://github.com/gskolber/soulstone-survivors-coop/issues/14)).

## How to play

1. Everyone launches the game from Steam and stays in the main menu.
2. **Host:** Co-op tab → **Invite friend**, and pick the friend in the Steam overlay. Without the overlay, use the Steam friends list → right-click the friend → *Invite to game*.
3. **Guests:** accept the invite in Steam chat. The Co-op panel shows *Connected with <name> (Steam, x ms)*. If the invite doesn't arrive, the host clicks **Copy code** and the guest pastes it into the panel and clicks **Join**.
4. Each player picks their own character; the **host** picks the mode and map and presses Fight, and everyone's run starts on the same map. In Crusade, everyone votes for the next map.

In a run:

- **Upgrade choices pause the whole match** until every player has picked, on the game's own panel (mouse, keys or gamepad, as in single player). You see who you're waiting for.
- **F4** (host) lets the match go on at once: it lifts everyone's pause and stops open upgrade choices from holding the match.
- A downed player is revived by any ally standing next to them. The run is lost only when everyone is down.
- A dropped connection reconnects by itself for 45 s. A player who went back to the menu presses **Fight** to rejoin the host's run.

Direct IP is also available (**Host by IP** / type the host's IP → **Join**, UDP port 7777). Over the internet it needs a gaming VPN (Tailscale, ZeroTier, Radmin) or a forwarded port.

## What works

| Area | Status |
|---|---|
| Connection | Steam invite (P2P through Steam's relay, no port forwarding), invite code, direct IP; mod version check; automatic reconnect for 45 s |
| Players | Up to 8 (1 host + 7 guests); the host relays each player to the others |
| Game modes | Survivors with its Endless and Boss Rush portals; Mastery (the main boss and its cutscenes, the rune, cycles, pillars); Crusade (lobby, voted map changes, map tasks, the boss room) |
| Lobby | Co-op tab in the menu with in-game settings; the host starts the run and everyone follows on the same map, mode, difficulty and curses |
| Partners | Their own character, skin and weapon, Steam name, health bar and minimap marker; smooth movement, dash and animations; their summons, rotating shields, ascended look and mini-game objects (fallen legionnaires, demonic stones, the ghost ship, the ritual pyre...) with their progress bars. Only their owner uses those objects, except the Machine Spirit crystal, which partners can help mine |
| Enemies | The host owns the world: everyone sees the same enemies, bosses, void hunters and specials, with their attack animations and boss area warnings |
| Combat | Everyone damages the same enemies; enemies chase whoever is closest; debuffs (burn, bleed, poison, doom, slow...) stack across players and everyone sees them |
| Skills | Each player sees the others' skills, with channelled beams following their aim (visual only; damage is synced separately) |
| Progression | Team XP: everyone gains the XP of every orb anyone picks up, with the team's XP upgrades shared out; each player keeps their own level, upgrades and loot |
| Chests, ore and tasks | Appear for everyone and anyone can open or start them, faster with more players on them; guests get their own materials, saved to their profile |
| Pause | Anyone's pause freezes everyone; upgrade choices pause the match until everyone has picked (at most 60 s per pick); the host can unpause for all |
| Death | Downed state with a revive ring and a line to the nearest ally; the revive bar only drains slowly if you step away; XP picked up while down is added when you get up; a party panel shows every partner's health, level, XP, revives left and state |
| End of run | Victory, Home portal, Endless and challenge portals and Restart happen for everyone; the host surrendering or leaving ends the run for all; a guest leaving lets the others continue |
| Language | The mod's texts follow the game's language: English and Portuguese written by hand; Spanish, French, German, Russian, Chinese and Japanese machine-translated |

## Known limitations

- A player who surrenders and rejoins with **Fight**, or who reconnects after the host changed stage, comes back as a new character (level 1, no upgrades).
- Crusade: after a map's boss dies, the titan blood and exit portals are still the host's; the goblin cave's chests and the final boss aren't shared yet, and Restart isn't followed.
- Mastery: the rune goes off on the host's side, a moment after it fills on a guest's screen; in the main boss's arena, each player only sees their own channeling effect on the boss.
- With auto level-up switched off in the game's options, a player's queued points don't pause anyone until they open the upgrade panel themselves.
- A guest's "on dash dodge" upgrades don't trigger yet.
- A partner's mod skin only shows if you have the same mod installed. Another hero's ascension effects need that hero's assets in your game; the Machinist's rotating crystals don't show on partners yet.

Found something else? [Open an issue](../../issues) and attach `BepInEx/LogOutput.log` from every player.

## Roadmap

Next, in order (details in [`docs/roadmap.md`](docs/roadmap.md)):

1. Keeping your build when you come back with Fight, or after the host changed stage while you were away.
2. The rest of Crusade: titan blood and exit portals for everyone, the goblin cave's chests, the final boss.
3. Partners' channeling effect in the Mastery boss arena.
4. Guests' "on dash dodge" upgrades.

## Settings

Most options are in the game: main menu → **Co-op** tab → **Settings**. Options in the host's column decide for everyone; the others are just for you.

They're saved in `BepInEx/config/com.kolber.soulstonecoop.cfg` (created on first launch), which you can also edit by hand:

| Setting | Default | Meaning |
|---|---|---|
| `[Coop] UpgradeSelectionPause` | `true` | Host: upgrade choices pause the match until everyone has picked. `false` = no pause; choices open as a compact panel you keep playing under (**1-4** to pick, **Tab** hides it) |
| `[Coop] UpgradePauseMaxSeconds` | `60` | Host: the longest one player's upgrade choice holds the match (counted again from each pick); a downed player never holds it. `0` = no limit |
| `[Coop] SharedXpBonus` | `true` | Host: everyone gains the same XP, with the average of everyone's XP multipliers. `false` = each player with their own upgrades |
| `[Coop] AllowRejoin` | `true` | Host: players can join a run in progress, and a dropped connection reconnects for 45 s. `false` = they wait in the menu. Configs from before 1.6 keep `false` |
| `[Coop] MaxPlayers` | `8` | Host: lobby size (2-8) |
| `[Coop] LobbyType` | `FriendsOnly` | Host: who can join your Steam lobby. `Public` if friends of guests can't join |
| `[Coop] EnemyScalePerPlayer` | `0` | Host: extra enemies per additional player (`0.5` = x1.5 with 2 players, x2 with 3) |
| `[Coop] ChestOpenBonusPerPlayer` | `0.5` | Host: extra opening speed for chests, ore and tasks per extra player on them (at most x3). `0` = same as alone |
| `[Coop] CrusadeMapVote` | `true` | Host: the next Crusade map is voted (a tie goes to the host's vote). `false` = only the host chooses |
| `[Coop] CrusadeMapVoteSeconds` | `30` | Host: how long the vote lasts if not everyone voted |
| `[Coop] TaskAreaEmptySeconds` | `5` | Host, Crusade: seconds a running task's area may stay empty before the task resets (refilled after 3 s with someone back inside) |
| `[Coop] TaskBossSpawnDistance` | `0.4` | Host, Crusade: how far from the task's marker its bosses come out (`1` = the game's distance) |
| `[Coop] PartyHud` | `true` | The party panel at the top left |
| `[Coop] TeamXpHud` | `true` | The team's XP multiplier just above the XP bar |
| `[Coop] LevelUpPanelPosition` | `Top` | Where the compact upgrade panel sits: `Top`, `Bottom`, `BottomLeft` or `BottomRight` |
| `[Coop] LevelUpOverlayScale` | `0.6` | Size of the compact upgrade panel (`1` = the game's size) |
| `[Coop] LevelUpOverlayOpacity` | `0.8` | Opacity of the compact upgrade panel while the mouse isn't over it |
| `[Coop] EndRunWhenHostLeaves` | `true` | Guest: end your run when the host disconnects |
| `[Coop] ReplicaCastRadius` | `60` | Don't draw partners' skills farther than this |
| `[Coop] Language` | `Auto` | The mod's texts: `Auto` follows the game; or `en`, `pt-BR`, `es`, `fr`, `de`, `ru`, `zh`, `ja` |
| `[Coop] SenderClock` | `false` | Experimental: smoother remote movement on jittery connections |
| `[Gameplay] HoldToDash` | `true` | In co-op, hold the dash key to keep dashing whenever a charge is back |
| `[Gameplay] HoldToDashDelay` | `0.25` | Seconds the key must be held before the repeat starts |
| `[Updates] CheckForUpdates` | `true` | Check GitHub at startup and say in the main menu when a newer version is out (never downloads anything). `false` = no request at all |
| `[Updates] SkippedVersion` | `""` | Set by "Don't remind me for this version" |
| `[Debug] LevelUpFullPanel` | `false` | With `UpgradeSelectionPause = false`: the game's full-screen upgrade panel instead of the compact one |
| `[Debug] TestKeys` | `false` | Turn on the [test keys](#test-keys) |
| `[Debug] SimulateLatencyMs`, `SimulateJitterMs`, `SimulatePacketLossPercent` | `0` | Simulate a bad network for testing |
| `[Debug] AutoHost` | `false` | Start hosting by IP as soon as the main menu opens |
| `[Debug] PowersProbe` | `false` | Log only: what your hero spawns for its mini-game |

### Test keys

For testing the mod; off unless `[Debug] TestKeys` is `true` (or the game is started with `--coop-test-keys`, which `tools/test-local` does). F4 and Tab always work.

| Key | Window | What it does |
|---|---|---|
| F1 | guest | Drops the connection (tests the 45 s reconnect) |
| F2 | anyone, in a run | Gives your hero its mini-game mechanic for this run |
| F3 | host | Spawns a chest or ore next to you |
| F5 / Shift+F5 | host | Takes the Endless / Boss Rush portal |
| F6 / Shift+F6 | anyone, in a run | +1 / +5 levels for you |
| F7 | host | Spawns a void presence, void hunters, a mineral and a pillar; Mastery: jumps to the main boss fight; Crusade: opens the map selection |
| F8 | host | Completes the kill objective so the boss comes; Mastery: victory; Crusade: gives the key fragments and takes everyone to the boss room door |
| F9 | anyone, in a run | Lethal hit on yourself |
| F10 | host | Victory |
| F11 | host | Revives everyone |
| Insert / Delete | anywhere | Host by IP / connect to 127.0.0.1 |
| PageDown | anywhere | Spawns a test copy of your character |

## Building from source

The plugin compiles against the interop assemblies BepInEx generates from the installed game, so a build needs the game installed with BepInEx 6 be.789 (IL2CPP) launched at least once. Those generated assemblies and anything else derived from the game are never committed.

```bash
dotnet build src/SoulstoneCoop
```

The build copies the plugin into the game's `BepInEx/plugins/SoulstoneCoop` (skip it with `-p:SkipDeploy=true`). If the game is installed elsewhere, pass `-p:GameDir=<path>`.

- `tools/test-local.cmd` (or `tools/test-local.ps1`) builds, installs and opens two game windows on this PC that connect by IP (A hosts, B joins), then collects their logs into `dist/test-local/`. `-AutoTest` runs a scripted session that checks itself (`-Objects` for chests, ore and materials). It adds `steam_appid.txt` to the game folder for the session and removes it at the end; while that file is there, Steam invites don't work.
- `tools/package.ps1` builds the install zip into `dist/`.
- `tools/release.ps1` publishes a GitHub release: it checks the tree, makes a Release build, packages it, tags `v<version>` and uploads the zip. Bump `PluginVersion` in `src/SoulstoneCoop/Plugin.cs` and put the notes in `docs/releases/<version>.md` first. `-DryRun` runs everything except the tag and the upload; `-Draft` creates the release as a draft.

Design notes (in Portuguese) are in [`docs/`](docs/), starting with [`docs/roadmap.md`](docs/roadmap.md). Pull requests are welcome.

## Credits

- [@gskolber](https://github.com/gskolber): author.
- [@AndrinoC](https://github.com/AndrinoC): chests, ore and map tasks for everyone, partners' heroes, reconnect, Mastery and Crusade.
- [@themax64tm-oss](https://github.com/themax64tm-oss): the upgrade pause, shared debuffs, team XP and the Crusade map vote.
- [BepInEx](https://github.com/BepInEx/BepInEx) and [Il2CppInterop](https://github.com/BepInEx/Il2CppInterop): mod loader and IL2CPP interop, bundled in the release zip.
- [HarmonyX](https://github.com/BepInEx/HarmonyX): runtime patching.
- [LiteNetLib](https://github.com/RevenantX/LiteNetLib): direct-IP transport.

## License

Soulstone Coop is released under the [MIT License](LICENSE): you can use, modify, port and redistribute it, as long as the copyright notice stays with it. A credit and a link back to this repository are appreciated.

The release zip bundles third-party software under its own licenses (BepInEx and Il2CppInterop are LGPL); see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Nothing from the game itself is included.
