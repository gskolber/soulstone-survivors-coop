using BepInEx.Configuration;
using HarmonyLib;
using SoulstoneCoop.Net;
using UnityEngine;

namespace SoulstoneCoop.Modes;

/// <summary>
/// 1.11.0: the bosses of a "kill the void shadows" map task (MapKillBossesInAreaTask) come out next to whoever started
/// the task, not anywhere around it.
///
/// How the game places them (GameAssembly 1.5.3.2): DoOnTrigger (0x459F60) calls SpawnBosses(task position, ...)
/// (0x45A340; the task's transform is its marker's spot, StartTaskAtPosition 0x45CDA0), which asks
/// GameManagerUtil.GetRandomSpawnPointOutsideOfView(position, ExtraDistanceMultiplier) (0x6ED660) for each boss: a
/// random point on the edge of a rectangle around the marker, half-sizes 24 x 18 units times (ExtraDistanceMultiplier
/// + 1) - just off screen solo - snapped to the navmesh, and at least 6 units from the other bosses' points. Each boss's
/// statue then rises there (SpawnBossRoutine). In co-op the task's ring holds nobody (CrusadeSync), so those statues
/// stood off screen in every direction and their bosses went for whoever was nearest.
///
/// Host, in co-op: for the DoOnTrigger call only, ExtraDistanceMultiplier is lowered so the rectangle is
/// [Coop] TaskBossSpawnDistance of the game's (0.4: about 10 x 7 units around the marker the player stands on, on
/// screen). The rectangle never gets so small that the bosses' 6-unit spacing can't fit (the game draws again until
/// it does). Patched by hand: DoOnTrigger takes no argument.
/// </summary>
public static class CrusadeTaskBosses
{
    internal static ConfigEntry<float> SpawnDistance = null!;

    internal static void Bind(ConfigFile cfg)
    {
        SpawnDistance = cfg.Bind("Coop", "TaskBossSpawnDistance", 0.4f, new ConfigDescription(
            "Host, Crusade map tasks that summon bosses (\"kill the void shadows\"): how far from the task's marker (where the " +
            "player who started it stands) the bosses come out, as a fraction of the game's own distance (1 = the game's: " +
            "just off screen, all around; 0.4 = on screen, next to that player).",
            new AcceptableValueRange<float>(0.2f, 1f)));
    }

    private static float? _saved;
    private static int _adjusted;

    internal static void Prefix(MapKillBossesInAreaTask __instance)
    {
        _saved = null;
        if (__instance == null || NetworkManager.Role != NetRole.Host || !Lobby.CoopSession.Connected) return;
        float scale = SpawnDistance != null ? SpawnDistance.Value : 1f;
        if (scale >= 0.999f) return;
        float orig = __instance.ExtraDistanceMultiplier;
        // Rectangle perimeter = 4 * (24 + 18) * (m + 1) = 168 (m + 1); keep about 14 units of it per boss for the
        // game's 6-unit spacing (its retry loop has no limit).
        int bosses = Mathf.Max(1, __instance.BossQuantity);
        float factor = Mathf.Max(scale * (orig + 1f), bosses / 12f, 0.2f);
        float m = factor - 1f;
        if (m >= orig) return;
        _saved = orig;
        __instance.ExtraDistanceMultiplier = m;
        _adjusted++;
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][crusade] Host: task {Enemies.EnemyPrefabKeys.StripClone(__instance.gameObject.name)} summons " +
                                 $"{bosses} boss(es) at {factor:F2} of the game's distance (about {24f * factor:F0} x {18f * factor:F0} u around " +
                                 $"its marker at {__instance.transform.position}).");
    }

    internal static void Postfix(MapKillBossesInAreaTask __instance)
    {
        if (_saved == null || __instance == null) return;
        try { __instance.ExtraDistanceMultiplier = _saved.Value; }
        catch { }
        _saved = null;
    }

    internal static void ApplyPatch(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(MapKillBossesInAreaTask), nameof(MapKillBossesInAreaTask.DoOnTrigger)),
                prefix: new HarmonyMethod(typeof(CrusadeTaskBossesPatch), nameof(CrusadeTaskBossesPatch.Prefix)),
                postfix: new HarmonyMethod(typeof(CrusadeTaskBossesPatch), nameof(CrusadeTaskBossesPatch.Postfix)));
        }
        catch (Exception ex)
        {
            Plugin.StaticLog.LogError($"[SoulstoneCoop][crusade] Could not patch MapKillBossesInAreaTask.DoOnTrigger (task bosses spawn as solo): {ex.Message}");
        }
    }
}

public static class CrusadeTaskBossesPatch
{
    public static void Prefix(MapKillBossesInAreaTask __instance)
    {
        try { CrusadeTaskBosses.Prefix(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrusadeTaskBossesPatch.Prefix: {ex.Message}"); }
    }

    public static void Postfix(MapKillBossesInAreaTask __instance)
    {
        try { CrusadeTaskBosses.Postfix(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrusadeTaskBossesPatch.Postfix: {ex.Message}"); }
    }
}
