using System.Reflection;
using ECM2.Examples.Animation.UnityCharacterAnimatorExample;
using HarmonyLib;
using SoulstoneCoop.Net;
using UnityEngine;

namespace SoulstoneCoop.Skills;

/// <summary>
/// 1.10.0 (issue #8, "the others can't attack any more after a Legionnaire / Demon Hunter summon"): one system's
/// exception must not stop the rest of the frame.
///
/// GameLoop.Update (0x6EAA00) runs ~150 static UpdateAll loops in a row (docs/fase0-mapa-mundo.md, section 7); an
/// exception in one of them aborts GameLoop.Update there, so every system after it is skipped for as long as it repeats.
/// The issue's report (others stop attacking for the rest of the map, while moving, XP and level-ups go on) matches a
/// loop failing every frame somewhere before what those players need to attack, which is the probable cause the 1.3.0
/// summon filter was written for (docs/invocacoes-ascensao-notas.md). What was actually observed:
///   - a 1.9.0 log (end of a run): a replayed skill's SpawnAreaEffectByDistanceOverDurationEffect threw in
///     SkillEffect.UpdateAll every frame after its stand-in was recycled (RemoteCaster.StopInFlight now prevents that);
///   - a scripted 1.10.0 test (AutoTest, --coop-no-loopguard): that same exception every frame did NOT stop the local
///     auto-cast (PlayerSkillAutoCastComponent.UpdateAll runs before SkillEffect.UpdateAll, or apart from it), but it
///     did abort the rest of the frame every time;
///   - Legionnaire ascension summons and Demon Hunter captures in a 3-window test: no exception in any guarded loop,
///     everyone kept casting.
/// So this is containment and diagnosis for the loops replicas live in, not a proven cure for one specific loop: a
/// loop that fails every frame no longer takes the rest of the frame down with it, and the log names it.
///
/// Single player: the finalizers are only installed when the first other player connects (NetworkManager.PeerConnected;
/// replicas only exist with someone else in the session), so a game that never joins a co-op session runs its loops
/// exactly as shipped, with no Il2CppInterop trampoline on them at all. Installing them then is safe: PeerConnected
/// fires from CoopBehaviour.Update (NetworkManager.PollEvents), never from inside GameLoop.Update. Once installed they
/// stay for the rest of that launch (no unpatching mid-run); outside a session the finalizer is inert: it hands the
/// exception back untouched, no logging, no sweep.
/// Each loop below gets a Harmony finalizer. In a co-op session an exception thrown inside it:
///   - is logged once per system and message, with the game's stack (which OnUpdate threw), then counted (one summary
///     line every 10 s while it repeats);
///   - is swallowed, so GameLoop.Update goes on with the next system: everybody's auto-cast keeps running;
///   - makes that loop's list be checked for what can't be valid: a replica of another player whose caster is gone, an
///     effect / projectile / area whose skill is gone, an auto-cast that was never set up. Those are switched off
///     (OnDisable takes them out of the loop's ComponentList) or, for a live replica copy, removed from the caster and
///     not replayed again (RemoteCaster.OnReplicaBroken). The local player's and the enemies' own objects are never
///     switched off: they're only reported.
/// </summary>
public static class UpdateLoopGuard
{
    private const string Tag = "[SoulstoneCoop][loopguard]";
    private const float SummaryInterval = 10f;

    /// <summary>The loops that can hold another player's replicas, summons, companions or ascension pieces, plus the
    /// auto-cast itself. Static, parameterless: trampoline-safe.</summary>
    private static readonly Type[] Targets =
    {
        typeof(SkillEffect), typeof(Skill), typeof(SkillProjectile), typeof(SkillAreaEffect), typeof(SpecialProjectile),
        typeof(SubProjectileEmitter), typeof(SkillSubProjectileEmitterTrait), typeof(SkillCasterComponent),
        typeof(PassiveSkillsComponent), typeof(PlayerSkillAutoCastComponent), typeof(BuffStatusComponent),
        typeof(AbnormalStatusComponent), typeof(StunnableComponent), typeof(FollowTargetComponent), typeof(FollowersComponent),
        typeof(FollowTransform), typeof(CompanionComponent), typeof(CompanionHungerComponent), typeof(FallenLegionnaireComponent),
        typeof(SiegeExpertComponent), typeof(DemonicBindingComponent), typeof(DemonicBindingStone), typeof(SoulHarvestComponent),
        typeof(SoulHarvestSummonUIComponent), typeof(BasicAIComponent), typeof(StaticAIComponent), typeof(CharacterAnimator),
    };

    private sealed class Sys
    {
        public string Name = "";
        public Type Type = null!;
        public int Total, InWindow, Switched;
        public string Last = "";
        public readonly HashSet<string> Logged = new();
        public float LastAt = -1f, SweptAt = -10f;
        public bool LastSweepFound;
    }

    private static readonly Dictionary<MethodBase, Sys> ByMethod = new();
    private static float _summaryAt;
    private static int _handlerErrors;

    private static Harmony? _harmony;
    private static bool _armed, _installed;

    /// <summary>Plugin.Load: nothing is patched yet; the guard goes in when the first other player connects.</summary>
    internal static void Arm(Harmony harmony)
    {
        _harmony = harmony;
        if (_armed) return;
        _armed = true;
        NetworkManager.PeerConnected += _ => InstallOnce();
        Plugin.StaticLog.LogInfo($"{Tag} Armed: the update loops get their guard when the first other player connects (single player: not installed).");
    }

    private static void InstallOnce()
    {
        if (_installed || _harmony == null) return;
        _installed = true;
        try { ApplyPatches(_harmony); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"{Tag} Installing the guard: {ex}"); }
    }

    private static void ApplyPatches(Harmony harmony)
    {
        int ok = 0, missing = 0, failed = 0;
        var finalizer = new HarmonyMethod(typeof(UpdateLoopGuard), nameof(Finalizer));
        foreach (var t in Targets)
        {
            try
            {
                var m = t.GetMethod("UpdateAll", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (m == null) { missing++; continue; }
                harmony.Patch(m, finalizer: finalizer);
                ByMethod[m] = new Sys { Name = t.Name + ".UpdateAll", Type = t };
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                Plugin.StaticLog.LogError($"{Tag} Could not guard {t.Name}.UpdateAll: {ex.Message}");
            }
        }
        Plugin.StaticLog.LogInfo($"{Tag} {ok} update loops guarded ({missing} missing, {failed} failed): an exception in one of them no longer stops the rest of the frame in co-op.");
    }

    /// <summary>Harmony finalizer on each guarded UpdateAll. Returning null swallows the exception.</summary>
    public static Exception? Finalizer(Exception? __exception, MethodBase __originalMethod)
    {
        if (__exception == null) return null;
        if (!CoopRole.IsHostSide && !CoopRole.IsClientSide) return __exception; // no co-op session: inert, handed back as is
        try { OnCaught(__originalMethod, __exception); }
        catch (Exception ex) { if (_handlerErrors++ < 5) Plugin.StaticLog.LogError($"{Tag} Handling an exception: {ex.Message}"); }
        return null;
    }

    /// <summary>Exceptions swallowed so far (test script).</summary>
    internal static int CaughtTotal;

    private static void OnCaught(MethodBase method, Exception ex)
    {
        CaughtTotal++;
        if (!ByMethod.TryGetValue(method, out var sys))
        {
            sys = new Sys { Name = (method.DeclaringType?.Name ?? "?") + "." + method.Name, Type = method.DeclaringType ?? typeof(object) };
            ByMethod[method] = sys;
        }
        sys.Total++;
        sys.InWindow++;
        sys.LastAt = Time.unscaledTime;
        string first = FirstLines(ex, 1);
        string where = GameFrame(ex);
        sys.Last = where.Length > 0 ? $"{first} in {where}" : first;
        if (sys.Logged.Count < 8 && sys.Logged.Add(sys.Last))
            Plugin.StaticLog.LogError($"{Tag} {sys.Name} threw ({sys.Last}); kept the rest of the frame running. {ex}");

        // The list check scans every object of that kind: at most once a second while it finds nothing to switch off
        // (an exception of the game's own that repeats every frame), right away again after it did.
        float t0 = Time.unscaledTime;
        if (t0 - sys.SweptAt >= (sys.LastSweepFound ? 0.1f : 1f))
        {
            sys.SweptAt = t0;
            int switched = Sweep(sys);
            sys.LastSweepFound = switched > 0;
            sys.Switched += switched;
        }

        float now = Time.unscaledTime;
        if (now >= _summaryAt)
        {
            _summaryAt = now + SummaryInterval;
            var parts = new List<string>();
            foreach (var s in ByMethod.Values)
                if (s.InWindow > 0) { parts.Add($"{s.Name} x{s.InWindow} ({s.Last}; {s.Switched} switched off so far)"); s.InWindow = 0; }
            if (parts.Count > 0)
                Plugin.StaticLog.LogWarning($"{Tag} Exceptions kept from stopping the frame (last {SummaryInterval:F0} s): {string.Join("; ", parts)}.");
        }
    }

    /// <summary>For the cast watchdog: the guarded loops that threw in the last <paramref name="seconds"/>.</summary>
    internal static string Recent(float seconds)
    {
        var parts = new List<string>();
        float now = Time.unscaledTime;
        foreach (var s in ByMethod.Values)
            if (s.LastAt >= 0f && now - s.LastAt <= seconds) parts.Add($"{s.Name} x{s.Total} ({s.Last})");
        return parts.Count > 0 ? string.Join("; ", parts) : "none";
    }

    // =====================================================================================
    // What can't be valid in the loop that threw
    // =====================================================================================

    private static int Sweep(Sys sys)
    {
        var t = sys.Type;
        if (t == typeof(SkillEffect)) return SweepEffects(sys);
        if (t == typeof(SkillProjectile) || t == typeof(SkillAreaEffect)) return SweepPieces(sys);
        if (t == typeof(Skill)) return SweepSkills(sys);
        if (t == typeof(PlayerSkillAutoCastComponent)) return SweepAutoCasts(sys);
        return SweepGeneric(sys);
    }

    /// <summary>Effects of a replica (by their skill, or by the skill object they sit on: a copy whose Skill field was
    /// already cleared) are switched off once their copy or caster is gone; a live copy that breaks the loop is
    /// removed. The game's own effects are left alone, even without a skill (one that's set up later must still work).</summary>
    private static int SweepEffects(Sys sys)
    {
        int n = 0;
        var at = ElementAt(sys);
        foreach (var fx in UnityEngine.Object.FindObjectsOfType<SkillEffect>())
        {
            if (fx == null || !fx.enabled) continue;
            Skill? skill = SafeSkill(() => fx.Skill);
            Skill? holder = SkillAbove(fx.transform);
            Skill? replica = skill != null && RemoteCaster.IsReplicaSkill(skill) ? skill
                           : holder != null && RemoteCaster.IsReplicaSkill(holder) ? holder : null;
            bool isAt = at != null && at.Pointer == fx.Pointer;
            if (replica == null)
            {
                if (isAt) Log(sys, fx, "the game's own effect (left on)");
                continue;
            }
            if (!RemoteCaster.IsCopy(replica))
            {
                // One of the stand-in's own built-in skills (the Dummy prefab's): only when it's the one that threw, or
                // its stand-in is gone.
                Entity? owner = null;
                try { owner = replica.CasterEntity; } catch { }
                bool gone = RemoteCaster.IsFormerCaster(owner) && (owner == null || !owner.gameObject.activeInHierarchy);
                if (!isAt && !gone) continue;
                Switch(sys, fx, isAt ? "a stand-in's own effect that throws" : "an effect of a stand-in that is gone");
                n++;
                continue;
            }
            if (RemoteCaster.IsLiveCopy(replica))
            {
                // A live copy of a partner's skill that breaks the loop here: it goes and isn't replayed again.
                if (at == null || at.Pointer == fx.Pointer) { Log(sys, fx, "a live replayed skill's effect that throws"); RemoteCaster.OnReplicaBroken(replica, sys.Name); n++; }
                continue;
            }
            Switch(sys, fx, skill == null ? "a replica's effect whose skill is gone" : "a replica's effect whose skill copy / caster is gone");
            n++;
        }
        return n;
    }

    private static Il2CppSystem.Type? _skillClass;

    /// <summary>The Skill on this object or above it (no generic GetComponentInParent: see SummonSync.FindSkillKey).</summary>
    private static Skill? SkillAbove(Transform? t)
    {
        try
        {
            _skillClass ??= Il2CppInterop.Runtime.Il2CppType.Of<Skill>();
            for (int i = 0; t != null && i < 8; i++, t = t.parent)
            {
                var c = t.GetComponent(_skillClass);
                if (c != null) return new Skill(c.Pointer);
            }
        }
        catch { }
        return null;
    }

    private static int SweepPieces(Sys sys)
    {
        int n = 0;
        var pieces = new List<(Component C, Skill? S)>();
        if (sys.Type == typeof(SkillProjectile))
            foreach (var p in UnityEngine.Object.FindObjectsOfType<SkillProjectile>()) { if (p != null) pieces.Add((p, SafeSkill(() => p.Skill))); }
        else
            foreach (var a in UnityEngine.Object.FindObjectsOfType<SkillAreaEffect>()) { if (a != null) pieces.Add((a, SafeSkill(() => a.Skill))); }
        foreach (var (c, skill) in pieces)
        {
            bool orphanReplica = skill != null && RemoteCaster.IsReplicaSkill(skill) && !RemoteCaster.IsLiveCopy(skill);
            if (!orphanReplica) continue;
            try
            {
                var proj = c.TryCast<SkillProjectile>();
                if (proj != null) proj.Recycle(); else c.TryCast<SkillAreaEffect>()?.Recycle();
            }
            catch { try { c.gameObject.SetActive(false); } catch { } }
            Log(sys, c, "a replica piece whose skill copy is gone: recycled");
            n++;
        }
        return n;
    }

    private static int SweepSkills(Sys sys)
    {
        int n = 0;
        foreach (var s in UnityEngine.Object.FindObjectsOfType<Skill>())
        {
            if (s == null || !s.enabled || !RemoteCaster.IsReplicaSkill(s)) continue;
            if (RemoteCaster.IsLiveCopy(s))
            {
                if (IsAt(sys, s)) { RemoteCaster.OnReplicaBroken(s, sys.Name); n++; }
                continue;
            }
            Switch(sys, s, "a replica whose caster is gone");
            n++;
        }
        return n;
    }

    /// <summary>Only the local player's auto-cast belongs in the list: another one whose caster was never set (or is
    /// gone) throws for every frame. The local player's is never touched.</summary>
    private static int SweepAutoCasts(Sys sys)
    {
        int n = 0;
        var local = GameState.LocalPlayerEntity;
        var mine = local != null ? local._playerSkillAutoCast : null;
        foreach (var a in UnityEngine.Object.FindObjectsOfType<PlayerSkillAutoCastComponent>())
        {
            if (a == null || !a.enabled || (mine != null && a.Pointer == mine.Pointer)) continue;
            Entity? owner = null;
            try { owner = a._casterEntity; } catch { }
            bool broken = owner == null || !owner.gameObject.activeInHierarchy || RemoteCaster.IsReplicaOwner(owner);
            if (!broken) { Log(sys, a, "another player auto-cast, set up (left on)"); continue; }
            Switch(sys, a, owner == null ? "an auto-cast that was never set up" : "an auto-cast of a stand-in / inactive entity");
            n++;
        }
        return n;
    }

    /// <summary>Any other loop: the element the iteration stopped at, when it's ours to switch off (a mod clone, or a
    /// stand-in of another player); otherwise only reported.</summary>
    private static int SweepGeneric(Sys sys)
    {
        var at = ElementAt(sys);
        if (at == null) return 0;
        bool ours = false;
        try
        {
            var go = at.gameObject;
            for (var tr = go.transform; tr != null && !ours; tr = tr.parent)
                ours = tr.gameObject.name.StartsWith("SoulstoneCoop_", StringComparison.Ordinal);
            if (!ours)
            {
                var e = go.GetComponentInParent<Entity>();
                ours = e != null && RemoteCaster.IsReplicaOwner(e);
            }
        }
        catch { }
        if (!ours) { Log(sys, at, "the game's own object (left on)"); return 0; }
        Switch(sys, at, "a co-op stand-in / clone");
        return 1;
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================

    private static Skill? SafeSkill(Func<Skill?> get)
    {
        try { return get(); } catch { return null; }
    }

    private static void Switch(Sys sys, Component c, string why)
    {
        try
        {
            var b = c.TryCast<Behaviour>();
            if (b != null) b.enabled = false; // OnDisable: out of the loop's ComponentList
            else c.gameObject.SetActive(false);
        }
        catch { try { c.gameObject.SetActive(false); } catch { } }
        Log(sys, c, why + ": switched off");
    }

    private static readonly HashSet<string> LoggedObjects = new();

    private static void Log(Sys sys, Component c, string what)
    {
        string d = Describe(c);
        if (LoggedObjects.Count < 200 && LoggedObjects.Add(sys.Name + "|" + d + "|" + what))
            Plugin.StaticLog.LogWarning($"{Tag} {sys.Name}: {d} - {what}.");
    }

    /// <summary>"SpawnAreaEffectByDistanceOverDurationEffect on 'RainOfArrows-Skill(Clone)' under 'Dummy(Clone)'
    /// (skill 'RainOfArrows-Skill(Clone)', caster 'Dummy(Clone)' replica)".</summary>
    internal static string Describe(Component c)
    {
        try
        {
            string type = c.GetIl2CppType().Name;
            var go = c.gameObject;
            string path = go.name;
            var p = go.transform.parent;
            for (int i = 0; i < 3 && p != null; i++, p = p.parent) path = p.name + "/" + path;
            string owner = "";
            Skill? skill = null;
            var fx = c.TryCast<SkillEffect>();
            if (fx != null) skill = SafeSkill(() => fx.Skill);
            else if (c.TryCast<SkillProjectile>() is { } sp) skill = SafeSkill(() => sp.Skill);
            else if (c.TryCast<SkillAreaEffect>() is { } ae) skill = SafeSkill(() => ae.Skill);
            else skill = c.TryCast<Skill>();
            if (skill != null)
            {
                Entity? caster = null;
                try { caster = skill.CasterEntity; } catch { }
                owner = $" (skill '{skill.gameObject.name}', caster '{(caster != null ? caster.gameObject.name : "none")}'{Who(caster)})";
            }
            else if (fx != null) owner = " (no skill)";
            var auto = c.TryCast<PlayerSkillAutoCastComponent>();
            if (auto != null)
            {
                Entity? o = null;
                try { o = auto._casterEntity; } catch { }
                owner = $" (caster '{(o != null ? o.gameObject.name : "never set up")}'{Who(o)})";
            }
            return $"{type} at '{path}'{owner}";
        }
        catch (Exception ex) { return $"? ({ex.Message})"; }
    }

    private static string Who(Entity? e)
    {
        if (e == null) return "";
        var local = GameState.LocalPlayerEntity;
        if (local != null && e.Pointer == local.Pointer) return " = local player";
        if (RemoteCaster.IsReplicaOwner(e)) return " = stand-in of another player";
        try { if (e._team != null && e._team.Team == Team.Monsters) return " = enemy"; } catch { }
        return "";
    }

    /// <summary>The element the loop's iteration stopped at (ComponentList.IterationIndex), when it can be read.</summary>
    private static Component? ElementAt(Sys sys)
    {
        try
        {
            var prop = sys.Type.GetProperty("Instances", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var list = prop?.GetValue(null);
            if (list == null) return null;
            var lt = list.GetType();
            int count = Convert.ToInt32(lt.GetProperty("Count")?.GetValue(list) ?? 0);
            int idx = Convert.ToInt32(lt.GetProperty("IterationIndex")?.GetValue(list) ?? -1);
            var elements = lt.GetProperty("Elements")?.GetValue(list);
            if (elements == null || idx < 0 || idx >= count) return null;
            var item = elements.GetType().GetProperty("Item");
            return item?.GetValue(elements, new object[] { idx }) as Component;
        }
        catch { return null; }
    }

    private static bool IsAt(Sys sys, Component c)
    {
        var at = ElementAt(sys);
        return at == null || at.Pointer == c.Pointer; // unknown position: the replica is the suspect
    }

    private static string FirstLines(Exception ex, int lines)
    {
        string msg = ex.Message ?? ex.GetType().Name;
        var parts = msg.Split('\n');
        return parts.Length > 0 ? parts[0].Trim() : msg;
    }

    /// <summary>The first game frame of the IL2CPP stack ("SpawnAreaEffectByDistanceOverDurationEffect.OnUpdate").</summary>
    private static string GameFrame(Exception ex)
    {
        string text = ex.ToString();
        int i = text.IndexOf("--- BEGIN IL2CPP STACK TRACE ---", StringComparison.Ordinal);
        if (i < 0) return "";
        foreach (var raw in text.Substring(i).Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("at ", StringComparison.Ordinal)) continue;
            int paren = line.IndexOf(" (", StringComparison.Ordinal);
            return paren > 3 ? line.Substring(3, paren - 3) : line.Substring(3);
        }
        return "";
    }
}
