using System.Reflection;
using Il2CppInterop.Runtime;
using SoulstoneCoop.Lobby;
using SoulstoneCoop.Net;
using SoulstoneCoop.Skills;
using UnityEngine;

namespace SoulstoneCoop.AutoTest;

/// <summary>
/// Test only (1.10.0): --coop-autotest. A scripted co-op session for the upgrade pause (issue #13) and the update-loop
/// guard (issue #8), run in 2 or 3 real game windows on one PC (tools/test-local.ps1 -AutoTest). Nothing happens without
/// the launch argument.
///
/// The host starts a Survivors run as its Fight button would (ChangeScene + RunSync.AfterHostFight) once every window
/// is connected and in the menu; the others follow through the normal RunStart. In the run every window is made
/// invulnerable and levels only when the script says so (the XP requirement is held out of reach), and it picks the
/// first card of its own popup a set time after the cards are dealt (the same LevelUpPanelItem.Selected flag the
/// game's own keys set). Steps are timed from the moment every window saw no pending selection for 3 s, on the
/// unscaled clock, so all windows run the same script within a few frames. Each window checks what it sees itself
/// (frozen or running, its own pending state) and logs "[autotest] &lt;wall clock&gt; slot=N CHECK PASS/FAIL"; the wall
/// clock is the same on every window of the PC, so tools/autotest-report.py lines the logs up afterwards.
///
/// --coop-autotest-players N: windows in the session (2 or 3). --coop-autotest-map: scene (SurvivorsDesert).
/// --coop-no-loopguard (with the guard test): the update-loop guard isn't installed, to see the failure it prevents.
/// </summary>
internal static class CoopAutoTest
{
    internal static bool Active;
    internal static int ExpectedPlayers = 2;
    internal static string Map = "SurvivorsDesert";
    internal static bool NoLoopGuard;
    /// <summary>--coop-autotest-heroes: issue #8 itself. Slot 0 plays the Legionnaire and rescues fallen centurions,
    /// slot 1 the Demon Hunter and completes demon captures (each gets its mechanic as with the F2 test key); every other
    /// window counts its own casts before and after each event.</summary>
    internal static bool Heroes;
    /// <summary>--coop-autotest-misc: the minimap around an upgrade choice, then the enemy count over 90 s (with
    /// --coop-autotest-enemyscale k: [Coop] EnemyScalePerPlayer for this session only).</summary>
    internal static bool Misc;
    /// <summary>--coop-autotest-objects: the host spawns a mineral and a healing crystal (the game's own spawners) and a
    /// chest; every window lists the new objects near the host, with their type, team and whether the mod syncs them.
    /// Issue #11: each guest breaks the ores and checks its own InventoryData.Items grew (the weapon materials the end
    /// screen saves), then breaks the healing crystals with its health lowered and checks it was healed.</summary>
    internal static bool Objects;

    internal static void ParseArgs(string[] args)
    {
        bool noLoopGuard = false;
        float? enemyScale = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--coop-autotest") Active = true;
            else if (args[i] == "--coop-autotest-players" && i + 1 < args.Length && int.TryParse(args[i + 1], out var n)) ExpectedPlayers = Mathf.Clamp(n, 1, 4);
            else if (args[i] == "--coop-autotest-map" && i + 1 < args.Length) Map = args[i + 1];
            else if (args[i] == "--coop-no-loopguard") noLoopGuard = true;
            else if (args[i] == "--coop-autotest-heroes") Heroes = true;
            else if (args[i] == "--coop-autotest-misc") Misc = true;
            else if (args[i] == "--coop-autotest-objects") Objects = true;
            else if (args[i] == "--coop-autotest-enemyscale" && i + 1 < args.Length && float.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var k)) enemyScale = k;
        }
        // Test-only switches that change the game for everyone in the session: only with the scripted session itself.
        if (Active)
        {
            NoLoopGuard = noLoopGuard;
            if (enemyScale.HasValue) Enemies.EnemyScaling.TestOverride = enemyScale;
        }
        else if (noLoopGuard || enemyScale.HasValue)
            Plugin.StaticLog.LogWarning("[autotest] --coop-no-loopguard / --coop-autotest-enemyscale ignored: they only work with --coop-autotest.");
        if (Active) Plugin.StaticLog.LogInfo($"[autotest] Active: players={ExpectedPlayers} map={Map} loopGuard={(NoLoopGuard ? "OFF" : "on")} script={(Heroes ? "heroes (issue #8)" : Objects ? "map objects / materials (issue #11)" : Misc ? "minimap / enemy count" : "upgrade pause (issue #13)")}.");
    }

    private static string Wall => DateTime.Now.ToString("HH:mm:ss.fff");
    private static byte Me => Players.MySlot;
    private static void Log(string s) => Plugin.StaticLog.LogInfo($"[autotest] {Wall} slot={Me} {s}");
    private static int _pass, _fail;

    private static void Check(bool ok, string name, string detail)
    {
        if (ok) _pass++; else _fail++;
        Log($"CHECK {(ok ? "PASS" : "FAIL")} {name}: {detail}");
    }

    // ---------------- state ----------------

    private enum Phase { Menu, Loading, StartPicks, Script, Done }
    private static Phase _phase = Phase.Menu;
    private static float _menuReadyAt = -1f, _t0 = -1f, _t1 = -1f, _quietSince = -1f, _startedAt = -1f;
    private static readonly HashSet<int> DoneSteps = new();

    internal static void Tick()
    {
        if (!Active) return;
        if (_startedAt < 0f) _startedAt = Time.unscaledTime;
        try
        {
            switch (_phase)
            {
                case Phase.Menu: MenuTick(); break;
                case Phase.Loading: LoadingTick(); break;
                case Phase.StartPicks: StartPicksTick(); break;
                case Phase.Script: if (Heroes) HeroTick(); else if (Objects) ObjectsTick(); else if (Misc) MiscTick(); else ScriptTick(); break;
            }
            if (_phase is Phase.StartPicks or Phase.Script) { KeepTestConditions(); Picker(); Invariants(); }
            if (_phase == Phase.Done && Time.unscaledTime > _quitAt) Quit("script over");
            if (Time.unscaledTime - _startedAt > 600f && _phase != Phase.Done) { Log("FAIL: the script didn't finish in 10 minutes."); _fail++; Finish(); }
        }
        catch (Exception ex) { Log($"ERROR {ex}"); }
    }

    private static float _splashAt;

    private static void MenuTick()
    {
        if (CoopSession.LocalInRun) { _phase = Phase.Loading; return; }
        // Past the title screen ("Play", the save pop-up), as the screenshot modes do: the profile and the character
        // are only loaded then, and a scene change from the title screen never reaches the match.
        if (!Ui.CoopUi.MenuReady)
        {
            if (Time.unscaledTime >= _splashAt) { _splashAt = Time.unscaledTime + 3f; Ui.UiShot.PassSplash(); }
            return;
        }
        if (Heroes) ChooseHero();
        if (ExpectedPlayers == 1 && NetworkManager.Role == NetRole.None)
        {
            if (CoopSession.Local.CharacterName.Length == 0) { CoopSession.RefreshLocalInfo(); if (CoopSession.Local.CharacterName.Length == 0) return; }
            // Solo (no co-op at all): start the run the same way, alone.
            if (_menuReadyAt < 0f) { _menuReadyAt = Time.unscaledTime; Log("Solo: menu ready."); }
            if (Time.unscaledTime - _menuReadyAt < 4f) return;
            Log($"Solo run on {Map}.");
            Global.SelectedGameMode = GameModes.Survivor;
            MainUIManager.Instance!.ChangeScene(Map, 0f, LoadingScreenManager.LoadingScreenMode.Full);
            _phase = Phase.Loading;
            return;
        }
        if (NetworkManager.Role != NetRole.Host) { if (CoopSession.LocalLoading || CoopSession.LocalInRun) _phase = Phase.Loading; return; }
        bool ready = NetworkManager.HasPeer && Players.Count >= ExpectedPlayers && MainUIManager.Instance != null
                     && CoopSession.Local.CharacterName.Length > 0;
        foreach (var r in CoopSession.Remotes) ready &= r.Info.Known && r.Info.CharacterName.Length > 0 && r.Place == LobbyPlace.Menu;
        if (!ready) { _menuReadyAt = -1f; return; }
        if (_menuReadyAt < 0f) { _menuReadyAt = Time.unscaledTime; Log($"All {Players.Count} players connected and in the menu."); }
        if (Time.unscaledTime - _menuReadyAt < 4f) return;
        Log($"Host starts a Survivors run on {Map} (as Fight).");
        Global.SelectedGameMode = GameModes.Survivor;
        MainUIManager.Instance!.ChangeScene(Map, 0f, LoadingScreenManager.LoadingScreenMode.Full);
        RunSync.AfterHostFight(Map);
        _phase = Phase.Loading;
    }

    private static void LoadingTick()
    {
        // The load gave up (CoopSession's timeout): back to the menu, the host tries again.
        if (!CoopSession.LocalInRun && !CoopSession.LocalLoading && CoopSession.InMenuScene) { Log("Back in the menu without a run: waiting / trying again."); _menuReadyAt = -1f; _phase = Phase.Menu; return; }
        if (!CoopSession.LocalInRun || GameState.LocalPlayerEntity == null) return;
        foreach (var s in Players.Others) if (!CoopSession.InRun(s)) return;
        if (Players.Count < ExpectedPlayers) return;
        _t0 = Time.unscaledTime;
        Log($"Everyone ({Players.Count}) is in the run. Mode={(UpgradePause.ModeOn ? "upgrade pause" : "no pause")}. Start picks: {StartPickDelay():F1} s after the cards.");
        _pickDelay = StartPickDelay();
        _phase = Phase.StartPicks;
    }

    private static float StartPickDelay() => 1.5f + 1.5f * Me;

    private static void StartPicksTick()
    {
        float now = Time.unscaledTime;
        if (UpgradePause.LocalPending || UpgradePause.GlobalMask != 0) { _quietSince = -1f; return; }
        if (_quietSince < 0f) _quietSince = now;
        if (now - _quietSince < 3f || now - _t0 < 6f) return;
        _t1 = now;
        _pickDelay = 1.5f;
        Log($"No pending selection for 3 s: script starts (start picks seen: {_picks}).");
        _baseline = CastSync.LocalCastCount;
        _phase = Phase.Script;
    }

    // ---------------- the script (seconds after T1) ----------------

    private static bool Step(int id, float at)
    {
        if (DoneSteps.Contains(id) || Time.unscaledTime - _t1 < at) return false;
        DoneSteps.Add(id);
        return true;
    }

    private static float _gameTimeMark, _quitAt = float.MaxValue;
    private static int _baseline, _castMark;
    private static GameObject? _broken;
    private static bool _reconnectSeen, _ranWithout2;
    private static float _reconnectAt = -1f;

    private static void ScriptTick()
    {
        bool three = Players.Count >= 3 || ExpectedPlayers >= 3;

        // S1: only the host gets a level-up; it picks 3 s after its cards. Everyone pauses, everyone resumes.
        if (Step(10, 3f)) { _pickDelay = 3f; if (Me == 0) LevelUp(1, "S1"); }
        if (Step(11, 4.5f)) { CheckFrozen("S1 host selecting -> everyone frozen", wantBit: 0); _gameTimeMark = Time.time; }
        if (Step(12, 5.5f)) Check(Time.time - _gameTimeMark < 0.02f, "S1 game time stands still", $"Time.time moved {Time.time - _gameTimeMark:F3} s in 1 s");
        if (Step(13, 9f)) CheckRunning("S1 after the host's pick -> everyone running");

        // S2: slot 1 gets three level-ups at once and picks them one by one, 2 s each. Paused through all three.
        if (Step(20, 10f)) { _pickDelay = 2f; if (Me == 1) LevelUp(3, "S2"); }
        if (Step(21, 12.5f)) CheckFrozen("S2 slot 1 has 3 queued -> everyone frozen", wantBit: 1);
        if (Step(22, 14.7f)) { CheckFrozen("S2 slot 1 between queued picks -> still frozen", wantBit: 1); if (Me == 1) Check(UpgradePause.LocalQueued >= 1, "S2 slot 1 still has queued requests", $"queued={UpgradePause.LocalQueued}"); }
        if (Step(23, 21f)) CheckRunning("S2 after slot 1's last queued pick -> everyone running");

        // S3: host and slot 1 both; the host picks after 2 s, slot 1 after 6 s: the host must stay frozen meanwhile.
        if (Step(30, 22f)) { if (Me == 0) { _pickDelay = 2f; LevelUp(1, "S3"); } else if (Me == 1) { _pickDelay = 6f; LevelUp(1, "S3"); } else _pickDelay = 1.5f; }
        if (Step(31, 23.5f)) CheckFrozen("S3 host and slot 1 selecting -> everyone frozen", wantBit: 1);
        if (Step(32, 26f))
        {
            if (Me == 0) Check(!UpgradePause.LocalPending && UpgradePause.FreezesUs && Time.timeScale < 0.001f,
                "S3 host picked first -> host still frozen while slot 1 selects", $"localPending={UpgradePause.LocalPending} {UpgradePause.Summary()} timeScale={Time.timeScale}");
            else CheckFrozen("S3 after the host's pick, slot 1 still selecting -> frozen", wantBit: 1);
        }
        if (Step(33, 32f)) CheckRunning("S3 after both picks -> everyone running");

        // S4: the host's F4 lifts the Esc pauses and releases every open upgrade choice (1.12.0): slot 1 is still
        // choosing, but the match goes on; after its pick everyone keeps running.
        if (Step(40, 33f)) { _pickDelay = 5f; if (Me == 1) LevelUp(1, "S4"); }
        if (Step(41, 34.5f)) CheckFrozen("S4 slot 1 selecting -> everyone frozen", wantBit: 1);
        if (Step(42, 35f) && Me == 0) LiftEscPauses();
        if (Step(43, 36.5f)) CheckRunning("S4 after the host's F4 -> everyone running (slot 1 still choosing)");
        if (Step(44, 41f)) CheckRunning("S4 after slot 1's pick -> everyone running");

        // S5 (3 players): slot 2 selects, its connection drops (no pick): the others go on; it reconnects with the popup
        // still open: everyone pauses again; it picks 3 s after it's back: everyone runs.
        if (three)
        {
            if (Step(50, 42f)) { _pickDelay = 1000f; if (Me == 2) LevelUp(1, "S5"); }
            if (Step(51, 44f)) CheckFrozen("S5 slot 2 selecting -> everyone frozen", wantBit: 2);
            if (Step(52, 45f) && Me == 2) { Log("S5 slot 2 drops its connection (F1, simulated failure; auto-reconnect)."); NetworkManager.DebugDrop(); }
            // While slot 2 is out of the session the others must run (it may be back within a second: watched every frame).
            if (Me != 2 && DoneSteps.Contains(52) && !Players.IsPresent(2) && UpgradePause.GlobalMask == 0 && Time.timeScale > 0.001f && !_ranWithout2)
            {
                _ranWithout2 = true;
                Log($"S5 slot 2 out of the session: running (timeScale={Time.timeScale}, {UpgradePause.Summary()}).");
            }
            if (Step(53, 58f) && Me != 2) Check(_ranWithout2, "S5 slot 2 disconnected with a pending pick -> the others ran while it was gone", $"ranWithout2={_ranWithout2}");
            if (Me == 2 && !_reconnectSeen && DoneSteps.Contains(52) && NetworkManager.HasPeer) { _reconnectSeen = true; _reconnectAt = Time.unscaledTime; Log("S5 slot 2 reconnected."); }
            if (Me == 2 && _reconnectSeen && _pickDelay > 100f && Time.unscaledTime - _reconnectAt > 4f) { _pickDelay = 0.5f; Log("S5 slot 2 picks now."); }
            // Not back by then (the host's [Coop] AllowRejoin may be off): it picks anyway.
            if (Step(55, 60f) && Me == 2 && _pickDelay > 100f) { _pickDelay = 0.5f; Log($"S5 slot 2 not back in the session (connected={NetworkManager.HasPeer}): picks now."); }
            // The others: once slot 2 is back with its popup still open, everyone is held again (logged, not a pass/fail:
            // the reconnect takes a variable time); a while later everyone must be running.
            if (Me != 2 && !_reconnectSeen && DoneSteps.Contains(53) && UpgradePause.IsPending(2) && Time.timeScale < 0.001f)
            {
                _reconnectSeen = true;
                Check(true, "S5 slot 2 back with its selection pending -> everyone frozen again", UpgradePause.Summary());
            }
            if (Step(56, 66f)) CheckRunning(Me == 2 && !NetworkManager.HasPeer ? "S5 slot 2 alone after its pick -> running" : "S5 after slot 2 came back / picked -> everyone running");
        }

        // S6: the update-loop guard. A SkillEffect that throws every frame in SkillEffect.UpdateAll (the same type and
        // the same failure as in the 1.9.0 log). Casts are counted before and with it.
        float g = three ? 70f : 50f;
        if (Step(60, g)) { _castMark = CastSync.LocalCastCount; Log($"S6 baseline: counting casts for 8 s ({UpgradePause.Summary()})."); }
        if (Step(61, g + 8f))
        {
            int baseline = CastSync.LocalCastCount - _castMark;
            Log($"S6 baseline: {baseline} casts in 8 s.");
            _baseline = baseline;
            _broken = BreakSkillEffectLoop();
            _castMark = CastSync.LocalCastCount;
            _guardMark = UpdateLoopGuard.CaughtTotal;
        }
        if (Step(62, g + 16f))
        {
            int with = CastSync.LocalCastCount - _castMark;
            int caught = UpdateLoopGuard.CaughtTotal - _guardMark;
            Log($"S6 with a SkillEffect throwing every frame: {with} casts in 8 s (baseline {_baseline}); guard caught {caught} exception(s); loopGuard={(NoLoopGuard ? "OFF" : "on")}.");
            if (NoLoopGuard) Check(true, "S6 (guard off) measured", $"casts {with} vs baseline {_baseline}");
            else
            {
                Check(caught > 0, "S6 the broken effect throws and the guard catches it", $"caught={caught}");
                Check(_baseline == 0 || with > 0, "S6 the local player keeps casting while another update loop throws", $"casts {with} vs baseline {_baseline}");
            }
            if (_broken != null) { UnityEngine.Object.Destroy(_broken); _broken = null; }
        }
        if (Step(63, g + 20f)) CheckRunning("S6 after removing the broken effect -> everyone running");

        if (Step(90, g + 24f)) Finish();
    }

    private static int _guardMark;

    // ---------------- minimap and enemy count ----------------

    private static string _mapBefore = "";
    private static readonly List<int> EnemySamples = new();
    private static float _sampleAt;

    private static string MapKey() => System.Text.RegularExpressions.Regex.Replace(Ui.MinimapFix.State(), @"wasVisible=\w+ ", "");

    private static void MiscTick()
    {
        // The minimap as the player normally has it (shown at its own position), then upgrades: it must be on screen again.
        if (Step(299, 1f)) { Ui.MinimapFix.DebugShow(); Log($"M minimap forced on: {Ui.MinimapFix.State()}."); }
        if (Step(300, 2.5f)) { _mapBefore = MapKey(); Log($"M minimap before (shown={Ui.MinimapFix.ShownNow()}): {Ui.MinimapFix.State()}."); }
        if (Step(301, 3f)) { _pickDelay = 3f; if (Me == 0) LevelUp(1, "M1"); }
        if (Step(302, 4.5f)) Log($"M minimap with the host's popup open (shown={Ui.MinimapFix.ShownNow()}): {Ui.MinimapFix.State()}.");
        if (Step(303, 10f)) Check(Ui.MinimapFix.ShownNow(), "M1 minimap on screen after the host's upgrade", $"before [{_mapBefore}] after [{MapKey()}]");
        if (Step(304, 11f)) { _pickDelay = 2f; if (Me == 1 || (ExpectedPlayers == 1 && Me == 0)) LevelUp(2, "M2"); }
        if (Step(305, 13f)) Log($"M minimap with a popup open (shown={Ui.MinimapFix.ShownNow()}): {Ui.MinimapFix.State()}.");
        if (Step(306, 21f)) Check(Ui.MinimapFix.ShownNow(), "M2 minimap on screen after two queued upgrades", $"before [{_mapBefore}] after [{MapKey()}]");

        // Map objects (co-op only): the host spawns a chest / ore (F3), a mineral and a healing crystal; every window lists
        // what it has of them a few seconds later.
        if (ExpectedPlayers > 1 && Step(320, 22f))
        {
            if (Me == 0)
            {
                try { Loot.ChestDebug.DebugSpawn(); } catch (Exception ex) { Log($"O chest spawn: {ex.Message}"); }
                var comps = GameManagerUtil.GameData?.GameManagerComponents;
                int tier = Math.Max(1, GameManagerUtil.GameData?.Tier ?? 1);
                for (int i = 0; comps != null && i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c == null) continue;
                    try { var m = c.TryCast<GameManagerMineralSpawnComponent>(); if (m != null) { m.SpawnMineral(tier); Log("O host spawned a mineral."); } } catch (Exception ex) { Log($"O mineral spawn: {ex.Message}"); }
                    try { var h = c.TryCast<GameManagerHealingCrystalSpawnComponent>(); if (h != null) { h.SpawnHealingCrystal(); Log("O host spawned a healing crystal."); } } catch (Exception ex) { Log($"O healing crystal spawn: {ex.Message}"); }
                }
            }
        }
        if (ExpectedPlayers > 1 && Step(321, 26f)) Log($"O map objects here: {DescribeMapObjects()}.");

        // Enemies alive in the host's world, once a second from 25 s to 115 s; the average over the last 60 s.
        if (Me == 0 && Time.unscaledTime - _t1 >= 25f && Time.unscaledTime - _t1 <= 115f && Time.unscaledTime >= _sampleAt)
        {
            _sampleAt = Time.unscaledTime + 1f;
            int n = 0;
            var all = EntityRegistry.AllEntities;
            if (all != null)
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    if (e == null || !ClientSpawnBlock.IsEnemyTeam(e)) continue;
                    var h = e._health;
                    if (h != null && h.HasBeenKilled) continue;
                    n++;
                }
            EnemySamples.Add(n);
        }
        if (Step(310, 118f))
        {
            if (Me == 0 && EnemySamples.Count > 0)
            {
                var last = EnemySamples.Skip(Math.Max(0, EnemySamples.Count - 60)).ToList();
                Log($"M enemies alive (host, k={Enemies.EnemyScaling.TestOverride?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "cfg"}, players={Players.Count}): " +
                    $"average {last.Average():0.0} over the last {last.Count} s, peak {EnemySamples.Max()}, samples [{string.Join(",", EnemySamples)}].");
            }
            Finish();
        }
    }

    private static readonly HashSet<IntPtr> EntitiesBefore = new();

    private static void ObjectsTick()
    {
        if (Step(400, 3f))
        {
            EntitiesBefore.Clear();
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Entity>()) if (e != null) EntitiesBefore.Add(e.Pointer);
            Log($"X {EntitiesBefore.Count} entities before.");
        }
        if (Step(401, 4f) && Me == 0)
        {
            var comps = GameManagerUtil.GameData?.GameManagerComponents;
            int tier = Math.Max(1, GameManagerUtil.GameData?.Tier ?? 1);
            var kinds = new List<string>();
            for (int i = 0; comps != null && i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                kinds.Add(c.GetIl2CppType().Name);
                try { var m = c.TryCast<GameManagerMineralSpawnComponent>(); if (m != null) { m.SpawnMineral(tier); m.SpawnMineral(tier); Log($"X host: SpawnMineral x2 (active={m._isActive}, prefabs={(m._mineralPrefabReferences != null)})."); } } catch (Exception ex) { Log($"X mineral: {ex.Message}"); }
                try { var h = c.TryCast<GameManagerHealingCrystalSpawnComponent>(); if (h != null) { h.SpawnHealingCrystal(); h.SpawnHealingCrystal(); Log($"X host: SpawnHealingCrystal x2 (active={h._isActive}, prefab={(h._healingMineralPrefab != null ? h._healingMineralPrefab.name : "none")})."); } } catch (Exception ex) { Log($"X healing crystal: {ex.Message}"); }
            }
            Log($"X host game manager components: {string.Join(", ", kinds)}.");
            try { Loot.ChestDebug.DebugSpawn(); } catch (Exception ex) { Log($"X chest: {ex.Message}"); }
        }
        if (Step(406, 5.2f)) ListNewEntities("1 s");
        if (Step(402, 8f)) ListNewEntities("8 s");
        // Issue #11: the guest hits every ore it has (as its skills would: the game's own damage call, its player as the
        // attacker); the host must lose them and its loot must land in the guest's own InventoryData.Items.
        if (Step(405, 10f) && Me != 0) BreakOres();
        if (Step(407, 17f))
        {
            if (Me != 0) CheckMaterials();
            else Log($"X host items: [{DescribeItems(Loot.LootSync.LocalItems())}].");
        }
        // The healing crystal: health lowered, its own regeneration measured for 3 s, then broken next to it.
        if (Step(408, 18f) && Me != 0) LowerHealth();
        if (Step(409, 21f) && Me != 0) BreakCrystals();
        if (Step(410, 28f) && Me != 0) CheckHealed();
        if (Step(403, 29f)) ListNewEntities("29 s");
        if (Step(404, 32f)) Finish();
    }

    // ---------------- issue #11: ores and healing crystals on a guest ----------------

    private static Dictionary<int, float> _itemsBefore = new();
    private static readonly HashSet<int> OreIds = new();
    private static int _oresHit, _itemDropsBefore;

    private static List<Entity> NewObjects(Func<string, bool> nameMatches)
    {
        var r = new List<Entity>();
        foreach (var e in UnityEngine.Object.FindObjectsOfType<Entity>())
        {
            if (e == null || EntitiesBefore.Contains(e.Pointer) || !e.gameObject.activeInHierarchy) continue;
            string name = e.gameObject.name;
            if (name.StartsWith("SoulstoneCoop_", StringComparison.Ordinal)) continue;
            var h = e._health;
            if (h != null && h.HasBeenKilled) continue;
            if (nameMatches(name.ToLowerInvariant())) r.Add(e);
        }
        return r;
    }

    private static bool Hit(Entity e)
    {
        try { UnitUtil.ChangeEntityHealth(GameState.LocalPlayerEntity, e, -100000f, true, out _, out _, out _); return true; }
        catch (Exception ex) { Log($"X hit {e.gameObject.name}: {ex.Message}"); return false; }
    }

    private static void BreakOres()
    {
        _itemsBefore = Loot.LootSync.LocalItems();
        _itemDropsBefore = Loot.LootSync.RunItemDrops;
        OreIds.Clear();
        _oresHit = 0;
        var names = new List<string>();
        foreach (var e in NewObjects(l => l.Contains("-ore")))
        {
            // Minerals/{ItemId}-Ore: the ItemId it drops.
            string name = Enemies.EnemyPrefabKeys.StripClone(e.gameObject.name);
            int cut = name.IndexOf("-Ore", StringComparison.OrdinalIgnoreCase);
            if (cut > 0 && Enum.TryParse<ItemId>(name.Substring(0, cut), true, out var id)) OreIds.Add((int)id);
            if (Hit(e)) { _oresHit++; names.Add(name); }
        }
        Log($"X guest hit {_oresHit} ore(s) [{string.Join(", ", names)}]; items before: [{DescribeItems(_itemsBefore)}].");
    }

    private static void CheckMaterials()
    {
        var after = Loot.LootSync.LocalItems();
        float Sum(Dictionary<int, float> d, bool onlyOres) => d.Where(kv => !onlyOres || OreIds.Contains(kv.Key)).Sum(kv => kv.Value);
        bool byOre = OreIds.Count > 0;
        float before = Sum(_itemsBefore, byOre), now = Sum(after, byOre);
        string detail = $"{(byOre ? "ore materials [" + string.Join(", ", OreIds.Select(i => ((ItemId)i).ToString())) + "]" : "all items")} {before:0.##} -> {now:0.##}; " +
                        $"ores hit={_oresHit}, item drops replayed={Loot.LootSync.RunItemDrops - _itemDropsBefore}; items now [{DescribeItems(after)}]; loot: {Loot.LootSync.RunItemSummary()}";
        Check(_oresHit > 0 && now > before, "X11 guest's InventoryData.Items grew after breaking an ore (issue #11)", detail);
    }

    private static float _hpMarked, _hpMarkedAt, _regenRate, _hpBeforeCrystal, _crystalAt;
    private static int _crystalsHit;

    private static HealthComponent? LocalHealth() => GameState.LocalPlayerEntity != null ? GameState.LocalPlayerEntity._health : null;

    private static void LowerHealth()
    {
        var h = LocalHealth();
        var st = GameState.LocalPlayerEntity?._stats;
        if (h == null || st == null) { Log("X heal: no local health."); return; }
        float max = st.GetMaxHealth();
        h.CurrentHealth = Mathf.Max(1f, max * 0.4f);
        _hpMarked = h.CurrentHealth;
        _hpMarkedAt = Time.unscaledTime;
        Log($"X heal: health set to {h.CurrentHealth:0} / {max:0}; measuring our own regeneration for 3 s.");
    }

    private static void BreakCrystals()
    {
        var h = LocalHealth();
        var local = GameState.LocalPlayerEntity;
        if (h == null || local == null) return;
        _regenRate = (h.CurrentHealth - _hpMarked) / Mathf.Max(0.1f, Time.unscaledTime - _hpMarkedAt);
        _crystalsHit = 0;
        var crystals = NewObjects(l => l.Contains("crystal") || l.Contains("heal"));
        if (crystals.Count > 0)
        {
            // Next to it, in case its heal is something to pick up.
            try { local._character?.Teleport(crystals[0].transform.position + new Vector3(1.5f, 0f, 0f)); }
            catch (Exception ex) { Log($"X heal: teleport next to the crystal: {ex.Message}"); }
        }
        _hpBeforeCrystal = h.CurrentHealth;
        _crystalAt = Time.unscaledTime;
        foreach (var e in crystals) if (Hit(e)) _crystalsHit++;
        Log($"X guest hit {_crystalsHit} healing crystal(s); health {h.CurrentHealth:0}, own regeneration {_regenRate:0.##}/s.");
    }

    private static void CheckHealed()
    {
        var h = LocalHealth();
        var st = GameState.LocalPlayerEntity?._stats;
        if (h == null || st == null) { Check(false, "X11 healing crystal heals the guest", "no local health"); return; }
        float max = st.GetMaxHealth();
        float window = Time.unscaledTime - _crystalAt;
        float gained = h.CurrentHealth - _hpBeforeCrystal;
        float regen = Mathf.Max(0f, _regenRate) * window;
        Check(_crystalsHit > 0 && gained > regen + Mathf.Max(1f, 0.02f * max), "X11 healing crystal heals the guest",
            $"crystals hit={_crystalsHit}; health {_hpBeforeCrystal:0} -> {h.CurrentHealth:0} / {max:0} in {window:0.0} s (own regeneration alone: ~{regen:0})");
    }

    private static string DescribeItems(Dictionary<int, float> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.OrderBy(kv => kv.Key).Select(kv => $"{(ItemId)kv.Key} x{kv.Value:0.##}"));

    private static void ListNewEntities(string when)
    {
        var parts = new List<string>();
        int n = 0;
        foreach (var e in UnityEngine.Object.FindObjectsOfType<Entity>())
        {
            if (e == null || EntitiesBefore.Contains(e.Pointer) || !e.gameObject.activeInHierarchy) continue;
            string name = e.gameObject.name;
            if (name.StartsWith("SoulstoneCoop_", StringComparison.Ordinal)) continue;
            n++;
            string team = "?";
            try { team = e._team != null ? e._team.Team.ToString() : "none"; } catch { }
            bool inRegistry = false;
            try { inRegistry = EntityRegistry.TryGetEntity(e.Id, out var r) && r != null && r.Pointer == e.Pointer; } catch { }
            bool synced = false;
            try { synced = CoopRole.IsHostSide ? Enemies.HostEnemySync.TryGetNetId(e, out _) : Enemies.ClientPuppets.TryGetNetId(e, out _); } catch { }
            bool enemyTeam = ClientSpawnBlock.IsEnemyTeam(e);
            if (enemyTeam && !name.ToLowerInvariant().Contains("ore") && !name.ToLowerInvariant().Contains("mineral") && !name.ToLowerInvariant().Contains("crystal") && !name.ToLowerInvariant().Contains("heal")) continue; // ordinary enemies spawned meanwhile
            var p = e.transform.position;
            string hp = "?";
            try { var h = e._health; if (h != null) hp = $"{h.CurrentHealth:0}{(h.HasBeenKilled ? ",killed" : "")}"; } catch { }
            var me = GameState.LocalPlayerEntity;
            float dist = me != null ? Vector3.Distance(me.transform.position, p) : -1f;
            parts.Add($"{name}[team={team} enemyTeam={enemyTeam} registry={inRegistry} synced={synced} hp={hp} at ({p.x:0},{p.z:0}) {dist:0} m from me]");
        }
        Log($"X new non-enemy entities here after {when}: {parts.Count} [{string.Join("; ", parts)}]; chests tracked={Loot.ChestSync.TrackedCount} copies={Loot.ChestSync.MirrorCount}.");
    }

    /// <summary>Chests / ore (ChestSync) and every entity whose name says mineral, ore or crystal, with its team.</summary>
    private static string DescribeMapObjects()
    {
        var names = new List<string>();
        var all = EntityRegistry.AllEntities;
        for (int i = 0; all != null && i < all.Count; i++)
        {
            var e = all[i];
            if (e == null) continue;
            string n = e.gameObject.name;
            string l = n.ToLowerInvariant();
            if (!l.Contains("mineral") && !l.Contains("ore") && !l.Contains("crystal") && !l.Contains("heal")) continue;
            string team = "?";
            try { team = e._team != null ? e._team.Team.ToString() : "none"; } catch { }
            names.Add($"{n}[{team}{(e.gameObject.activeInHierarchy ? "" : ",inactive")}]");
        }
        return $"chests tracked={Loot.ChestSync.TrackedCount} copies={Loot.ChestSync.MirrorCount}; entities=[{string.Join(", ", names)}]";
    }

    // ---------------- issue #8: Legionnaire / Demon Hunter ----------------

    private static bool _heroChosen;

    /// <summary>In the menu (in memory only, never saved by us): slot 0 Legionnaire, slot 1 Demon Hunter.</summary>
    private static void ChooseHero()
    {
        if (_heroChosen || Players.MySlot > 1 || (NetworkManager.Role == NetRole.Client && !NetworkManager.HasPeer)) return;
        var want = Me == 0 ? CharactersType.Legionnaire : CharactersType.DemonHunter;
        var prof = Global.PlayerProfile;
        if (prof == null || prof.SelectedCharacter == null) return;
        bool unlocked = false;
        try { unlocked = prof.UnlockedCharacters != null && prof.UnlockedCharacters.ToString().Length > 0; } catch { }
        var before = prof.SelectedCharacter.CharacterIdAsEnum;
        prof.SelectedCharacter.CharacterIdAsEnum = want;
        _heroChosen = true;
        CoopSession.RefreshLocalInfo();
        Log($"Hero for this window: {want} (was {before}, profile has an unlock list={unlocked}).");
    }

    private static int _heroMark, _heroGuardMark, _events;
    private static string _lastEvent = "";

    private static void HeroTick()
    {
        // H1: each window gets its hero mechanic (the F2 test key).
        if (Step(100, 2f))
        {
            var m = typeof(MechanicDebug).GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static);
            try { m?.Invoke(null, null); } catch (Exception ex) { Log($"H1 mechanic: {ex.InnerException?.Message ?? ex.Message}"); }
            if (CoopSession.Local.CharacterName == "Legionnaire" && Local<SiegeExpertComponent>() == null) ApplySiegeExpert();
            Log($"H1 character {CoopSession.Local.CharacterName}: siegeExpert={Local<SiegeExpertComponent>() != null} demonicBinding={Local<DemonicBindingComponent>() != null}.");
        }
        // Baseline, then three rounds: the Legionnaire rescues, the others count; the Demon Hunter captures, the others count.
        if (Step(101, 6f)) Mark("baseline");
        if (Step(102, 14f)) Measure("baseline", require: false);
        float t = 14f;
        for (int round = 0; round < 3; round++)
        {
            int id = 110 + round * 10;
            if (Step(id, t)) { Mark($"Legionnaire rescue #{round + 1}"); if (Me == 0) Rescue(round + 1); }
            if (Step(id + 1, t + 10f)) Measure($"Legionnaire rescue #{round + 1}", require: Me != 0);
            if (Step(id + 2, t + 11f)) { Mark($"Demon Hunter capture #{round + 1}"); if (Me == 1) Capture(round + 1); }
            if (Step(id + 3, t + 21f)) Measure($"Demon Hunter capture #{round + 1}", require: Me != 1);
            t += 23f;
        }
        if (Step(190, t + 2f))
        {
            Log($"H summary: events={_events} replicaPiecesStopped={RemoteCaster.InFlightStopped} replicaSummonsRemoved={RemoteCaster.ReplicaSummonsRemoved} guardCaught={UpdateLoopGuard.CaughtTotal} ({UpdateLoopGuard.Recent(600f)}).");
            Finish();
        }
    }

    /// <summary>The Legionnaire's centurion mechanic: its skill tree node is a SkillTreeSiegeExpert*SO (the F2 key maps
    /// node names to components and misses it).</summary>
    private static void ApplySiegeExpert()
    {
        var local = GameState.LocalPlayerEntity;
        if (local == null) return;
        var all = Resources.LoadAll("skill-tree-survivors-character/legionnaire-skill-tree", Il2CppType.Of<SkillTreeItemSO>());
        var names = new List<string>();
        for (int i = 0; all != null && i < all.Length; i++)
        {
            var item = all[i]?.TryCast<SkillTreeItemSO>();
            if (item == null) continue;
            string type = item.GetIl2CppType().Name;
            if (!names.Contains(type)) names.Add(type);
            if (!type.StartsWith("SkillTreeSiegeExpert", StringComparison.Ordinal) || Local<SiegeExpertComponent>() != null) continue;
            try { item.Apply(local, 1); Log($"H1 applied '{item.name}' ({type}): siegeExpert={Local<SiegeExpertComponent>() != null}."); }
            catch (Exception ex) { Log($"H1 applying '{item.name}' ({type}): {ex.Message}"); }
        }
        if (Local<SiegeExpertComponent>() == null) Log($"H1 no SiegeExpert node applied; node types: {string.Join(", ", names)}.");
    }

    private static T? Local<T>() where T : Component
    {
        var local = GameState.LocalPlayerEntity;
        if (local == null) return null;
        try
        {
            var c = local.GetComponentInChildren(Il2CppType.Of<T>(), true);
            return c != null ? c.TryCast<T>() : null;
        }
        catch { return null; }
    }

    private static void Mark(string what)
    {
        _lastEvent = what;
        _heroMark = CastSync.LocalCastCount;
        _heroGuardMark = UpdateLoopGuard.CaughtTotal;
    }

    private static int _baselineCasts = -1;

    private static void Measure(string what, bool require)
    {
        int casts = CastSync.LocalCastCount - _heroMark;
        int caught = UpdateLoopGuard.CaughtTotal - _heroGuardMark;
        if (what == "baseline") { _baselineCasts = casts; Log($"H baseline: {casts} casts in 8 s."); return; }
        string detail = $"{casts} casts in the 10 s after it (baseline {_baselineCasts} in 8 s); update-loop exceptions caught meanwhile={caught} ({UpdateLoopGuard.Recent(12f)}); forceStop={GameState.LocalPlayerEntity?._playerSkillAutoCast?.ForceStopAutoCasting}";
        if (!require) { Log($"H {what} (this window did it): {detail}."); return; }
        Check(_baselineCasts <= 0 || casts > 0, $"H {what}: this window keeps casting", detail);
    }

    private static void Rescue(int n)
    {
        var siege = Local<SiegeExpertComponent>();
        if (siege == null) { Log($"H rescue #{n}: no SiegeExpertComponent on the local player."); return; }
        FallenLegionnaireComponent? fallen = null;
        try { var list = siege._fallenLegionnaries; if (list != null && list.Count > 0) fallen = list[0]; } catch { }
        if (fallen == null)
            foreach (var f in UnityEngine.Object.FindObjectsOfType<FallenLegionnaireComponent>()) { if (f != null) { fallen = f; break; } }
        int before = 0;
        try { before = siege.GetUnitsRescued(); } catch { }
        if (fallen != null)
        {
            siege.OnRescue(fallen);
            _events++;
            Log($"H rescue #{n}: OnRescue on a fallen centurion (rescued {before} -> {siege.GetUnitsRescued()}, spawned {siege.GetUnitsSpawned()}).");
        }
        else
        {
            // None on the map yet: the ascension brings the centurions in.
            siege.ForceAscensionToActivate();
            _events++;
            Log($"H rescue #{n}: no fallen centurion on the map; ForceAscensionToActivate (spawned {siege.GetUnitsSpawned()}).");
        }
    }

    private static void Capture(int n)
    {
        var db = Local<DemonicBindingComponent>();
        if (db == null) { Log($"H capture #{n}: no DemonicBindingComponent on the local player."); return; }
        try { if (!db.HasActiveDemonicStone) db.SpawnDemonicStone(); } catch (Exception ex) { Log($"H capture #{n}: SpawnDemonicStone: {ex.Message}"); }
        bool had = false;
        try { had = db.HasActiveSummon(); } catch { }
        db.ReceiveSoulOnCollect(100000f);
        _events++;
        bool has = false;
        try { has = db.HasActiveSummon(); } catch { }
        Log($"H capture #{n}: ReceiveSoulOnCollect(100000) - active summon {had} -> {has}, souls {db.GetSoulPercentage():P0}.");
    }

    private static void Finish()
    {
        Log($"RESULT pass={_pass} fail={_fail} picks={_picks} levelUps={_levelUps}.");
        _phase = Phase.Done;
        // The host quits last (its leaving ends the others' run): the others first.
        _quitAt = Time.unscaledTime + (Me == 0 ? 8f : 3f + Me);
    }

    private static void Quit(string why)
    {
        Log($"Quitting ({why}).");
        _quitAt = float.MaxValue;
        Application.Quit();
    }

    // ---------------- checks ----------------

    private static void CheckFrozen(string name, byte wantBit)
    {
        bool pending = UpgradePause.IsPending(wantBit);
        bool frozen = Time.timeScale < 0.001f;
        Check(pending && frozen, name, $"pending[{wantBit}]={pending} timeScale={Time.timeScale} {UpgradePause.Summary()} localPending={UpgradePause.LocalPending} q={UpgradePause.LocalQueued}");
    }

    private static void CheckRunning(string name)
    {
        bool running = Time.timeScale > 0.001f && UpgradePause.GlobalMask == 0;
        Check(running, name, $"timeScale={Time.timeScale} {UpgradePause.Summary()} localPending={UpgradePause.LocalPending}");
    }

    private static int _badFrames;
    private static bool _badLogged;

    /// <summary>Every frame: someone pending must mean frozen here (a couple of frames of network / update order
    /// allowed). Logged once per episode.</summary>
    private static void Invariants()
    {
        if (!UpgradePause.ModeOn || !CoopSession.LocalInRun) return;
        bool bad = UpgradePause.GlobalMask != 0 && Time.timeScale > 0.001f;
        _badFrames = bad ? _badFrames + 1 : 0;
        if (_badFrames >= 3 && !_badLogged)
        {
            _badLogged = true;
            Check(false, "INVARIANT pending -> frozen", $"running for {_badFrames} frames with {UpgradePause.Summary()} timeScale={Time.timeScale}");
        }
        if (_badFrames == 0) _badLogged = false;
    }

    // ---------------- actions ----------------

    private static int _levelUps;

    private static void LevelUp(int n, string why)
    {
        var xp = GameState.LocalPlayerEntity != null ? GameState.LocalPlayerEntity._experience : null;
        if (xp == null) { Log($"{why}: no experience component"); return; }
        xp.LevelUpMultipleTimes(n);
        _levelUps += n;
        Log($"{why}: +{n} level(s) -> level {xp.Level}.");
    }

    /// <summary>The host's F4 (PauseSync.LiftOthers): lifts the Esc pauses.</summary>
    private static void LiftEscPauses()
    {
        var m = typeof(PauseSync).GetMethod("LiftOthers", BindingFlags.NonPublic | BindingFlags.Static);
        m?.Invoke(null, new object[] { "F4 (autotest)", true });
        bool released = UpgradePause.HostLift();
        Log($"S4 host pressed F4 (lift the others' pauses; upgrade choices released={released}).");
    }

    private static GameObject BreakSkillEffectLoop()
    {
        var go = new GameObject("AutotestBrokenEffect");
        var c = go.AddComponent(Il2CppType.Of<SpawnAreaEffectByDistanceOverDurationEffect>());
        var fx = c != null ? c.TryCast<SpawnAreaEffectByDistanceOverDurationEffect>() : null;
        if (fx != null) { fx.Duration = 1000f; fx.RemainingDuration = 1000f; fx.MinDistanceToSpawn = 0f; }
        Log($"S6 added a SpawnAreaEffectByDistanceOverDurationEffect without a skill ({(fx != null ? "ok" : "AddComponent failed")}).");
        return go;
    }

    /// <summary>Invulnerable, and no level-up but the script's (the requirement out of reach).</summary>
    private static void KeepTestConditions()
    {
        var local = GameState.LocalPlayerEntity;
        if (local == null) return;
        try { var h = local._health; if (h != null && h.InvulnerabilityTime < 100f) h.InvulnerabilityTime = 10000f; } catch { }
        try { var xp = local._experience; if (xp != null) { xp._requiredExperience = 1e9f; xp._experienceToAdd = 0f; } } catch { }
    }

    // ---------------- picking ----------------

    private static float _pickDelay = 1.5f;
    private static float _dealt = -1f, _dealtAt, _pressedAt = -10f;
    private static int _picks;

    private static void Picker()
    {
        if (!CoopSession.LocalInRun || !GameManagerUtil.HasGameManager) return;
        var ui = GameManagerUtil.GameplayUIManager;
        var panel = ui != null ? ui.LevelUpPanel : null;
        var anim = panel != null ? panel.PowerUpAnimation : null;
        bool open = anim != null && anim.TargetVisibility >= 1f && anim.CurrentTime >= 0.99f;
        if (!open) { _dealt = -1f; return; }
        float dealt = -1f;
        try { dealt = panel!.TimeOptionsWereSetUp; } catch { }
        float now = Time.unscaledTime;
        if (dealt != _dealt)
        {
            _dealt = dealt;
            _dealtAt = now;
            int q = panel!.PowerUpRequests != null ? panel.PowerUpRequests.Count : -1;
            Log($"Cards dealt (queued={q}, pick in {_pickDelay:F1} s; {UpgradePause.Summary()} timeScale={Time.timeScale}).");
        }
        if (now - _dealtAt < _pickDelay || now - _pressedAt < 1f) return;
        _pressedAt = now;
        if (panel!.SkillToEquip != null)
        {
            var swap = panel.ReplaceableSkillItems;
            if (swap != null && swap.Count > 0 && swap[0] != null) { swap[0].Selected = true; _picks++; Log("Pick: skill swap slot 1."); }
            return;
        }
        var items = panel.Items;
        if (items != null && items.Count > 0 && items[0] != null && items[0].gameObject.activeInHierarchy)
        {
            items[0].Selected = true;
            _picks++;
            Log($"Pick: card 1 (pick #{_picks}).");
        }
    }
}
