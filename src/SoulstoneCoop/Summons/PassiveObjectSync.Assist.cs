using HarmonyLib;
using Il2CppInterop.Runtime;
using LiteNetLib;
using LiteNetLib.Utils;
using SoulstoneCoop.Lobby;
using SoulstoneCoop.Net;
using UnityEngine;

namespace SoulstoneCoop.Summons;

/// <summary>
/// 1.11.0: a partner can mine another player's Machine Spirit crystal (the big crystal of the Machine Spirit ascension:
/// "the guest sees the big crystal but can't activate it").
///
/// The crystal (MachineSpiritMineral) is the owner's mechanic: it only exists on the owner's machine (the others see the
/// visual-only copy of PassiveObjectSync) and the game only counts its own target. OnTriggerStay (0x46A560): the collider
/// must be on _targetEntity's own transform (the owner's root collider) and the mechanic must still have mining stages
/// left; then _currentTimer += Time.deltaTime, the progress ring (_Fill) follows it, and a full cycle fires a mineral
/// to the owner (its ascension). OnTriggerExit (0x46A430) of the target: _currentTimer = 0 and the ring hides;
/// OnTriggerEnter (0x46A340): _currentTimer = 0 unless the ascension is running.
///
/// Partner: standing on the copy (within the owner's measured area, PassiveObjectSync's Radius) is sent to the owner
/// (PassiveAssist, relayed by the host to the owner's machine). Owner: while a partner is on its crystal and the owner
/// isn't (the crystal's own OnTriggerEnter / Exit with the owner's collider, patched by hand), the crystal's
/// OnTriggerStay runs every frame with the owner's root collider, as if the owner stood there: the ring fills on every
/// screen, and the minerals fly to the owner as usual. When the last partner leaves, its OnTriggerExit runs once (the
/// progress drops to 0, as when the owner steps off solo).
/// </summary>
public static partial class PassiveObjectSync
{
    // Looked up on first use: static initializers of the partial files run in no set order (Types may not be up yet).
    private static int _mineralType = -2;
    private static int MineralType => _mineralType != -2 ? _mineralType : (_mineralType = Array.IndexOf(Types, typeof(MachineSpiritMineral)));
    private const float AssistRadiusDefault = 2.5f;   // the copy's area when the owner couldn't measure it
    private const float AssistPlayerRadius = 0.6f;    // our capsule
    private const float AssistRefresh = 1f;
    private const float AssistStale = 2.5f;

    // Partner: what we told each owner (mirror key -> on, when).
    private static readonly Dictionary<int, (bool On, float At)> AssistSent = new();
    // Owner: our crystal id -> helper slot -> last heard.
    private static readonly Dictionary<ushort, Dictionary<byte, float>> Helpers = new();
    private static readonly HashSet<IntPtr> OwnerOnCrystal = new(); // the crystal's own trigger: we stand on it
    private static readonly Dictionary<IntPtr, MachineSpiritMineral> Assisting = new();
    private static readonly Dictionary<IntPtr, Collider?> RootColliders = new();
    private static bool _syntheticExit;
    private static int _assistFrames, _assistSent, _assistRecv;

    private static bool IsCrystalMirror(Mirror m) =>
        (MineralType >= 0 && m.Type == MineralType)
        || (m.Type == PowersType && m.Name.IndexOf("MachineSpirit", StringComparison.OrdinalIgnoreCase) >= 0
            && m.Name.IndexOf("Mineral", StringComparison.OrdinalIgnoreCase) >= 0);

    // ---------------- partner ----------------

    private static void AssistPartnerTick()
    {
        var local = GameState.LocalPlayerEntity;
        bool able = local != null && CoopSession.LocalInRun && !Life.CoopLife.LocalDowned
                    && !(local._health != null && local._health.HasBeenKilled);
        Vector3 me = able ? local!.transform.position : default;
        foreach (var kv in Remote)
        {
            var m = kv.Value;
            if (!IsCrystalMirror(m)) continue;
            bool on = false;
            if (able)
            {
                var at = m.Go != null ? m.Go.transform.position : m.Target;
                float r = (m.Radius > 0.3f ? m.Radius : AssistRadiusDefault) + AssistPlayerRadius;
                float dx = me.x - at.x, dz = me.z - at.z;
                on = dx * dx + dz * dz <= r * r;
            }
            AssistSent.TryGetValue(kv.Key, out var sent);
            if (on == sent.On && (!on || Time.unscaledTime - sent.At < AssistRefresh)) continue;
            SendAssist(m.Slot, m.Id, on);
            if (on != sent.On)
                Plugin.StaticLog.LogInfo($"[SoulstoneCoop][passives] We {(on ? "stand on" : "left")} {CoopSession.NameOf(m.Slot)}'s Machine Spirit crystal #{m.Id}.");
            AssistSent[kv.Key] = (on, Time.unscaledTime);
        }
        // Copies gone while we stood on them.
        if (AssistSent.Count == 0) return;
        foreach (var key in AssistSent.Keys.ToList())
        {
            if (Remote.ContainsKey(key)) continue;
            var s = AssistSent[key];
            AssistSent.Remove(key);
            if (s.On) SendAssist((byte)(key >> 16), (ushort)(key & 0xFFFF), false);
        }
    }

    private static void SendAssist(byte owner, ushort id, bool on)
    {
        if (!NetworkManager.HasPeer) return;
        var w = new NetDataWriter();
        w.Put((byte)PacketType.PassiveAssist);
        w.Put(owner);
        w.Put(id);
        w.Put(on);
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
        _assistSent++;
    }

    // ---------------- owner ----------------

    public static void OnAssist(NetDataReader r)
    {
        byte owner = r.GetByte();
        ushort id = r.GetUShort();
        bool on = r.GetBool();
        _assistRecv++;
        if (owner != Players.MySlot) return; // another player's crystal (relayed to everyone)
        byte from = PacketRouter.From;
        if (from >= Players.MaxSlots || from == Players.MySlot || !Players.IsPresent(from)) return;
        if (!Helpers.TryGetValue(id, out var set))
        {
            // Only ids of crystals we really own make an entry (any id off the wire used to): at most one per object of ours.
            if (!on || !OwnsCrystal(id) || Helpers.Count >= MaxOwned) return;
            Helpers[id] = set = new Dictionary<byte, float>();
        }
        bool had = set.ContainsKey(from);
        if (on) set[from] = Time.unscaledTime; else set.Remove(from);
        if (had != on)
            Plugin.StaticLog.LogInfo($"[SoulstoneCoop][passives] {CoopSession.NameOf(from)} {(on ? "stands on" : "left")} our Machine Spirit crystal #{id}.");
    }

    private static bool OwnsCrystal(ushort id)
    {
        foreach (var o in Own.Values)
        {
            if (o.Id != id) continue;
            try { return CrystalOf(o) != null; }
            catch { return false; }
        }
        return false;
    }

    private static float _helpersPruneAt;

    /// <summary>Entries of crystals we no longer own (mined out, gone with the stage) go.</summary>
    private static void PruneHelpers(float now)
    {
        if (Helpers.Count == 0 || now < _helpersPruneAt) return;
        _helpersPruneAt = now + 5f;
        foreach (var id in Helpers.Keys.ToList())
        {
            bool owned = false;
            foreach (var o in Own.Values) if (o.Id == id) { owned = true; break; }
            if (!owned) Helpers.Remove(id);
        }
    }

    private static MachineSpiritMineral? CrystalOf(Owned o)
    {
        var c = o.Comp;
        if (c == null) return null;
        var m = c.TryCast<MachineSpiritMineral>();
        if (m == null) { try { m = c.GetComponent<MachineSpiritMineral>(); } catch { m = null; } }
        return m != null ? m : null;
    }

    /// <summary>The collider the crystal's trigger sees for this entity: on its own transform, with a rigidbody.</summary>
    private static Collider? RootCollider(Entity e)
    {
        if (RootColliders.TryGetValue(e.Pointer, out var cached) && cached != null) return cached;
        Collider? best = null;
        try
        {
            var all = e.gameObject.GetComponents(Il2CppType.Of<Collider>());
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i]?.TryCast<Collider>();
                if (c == null || c.attachedRigidbody == null) continue;
                if (best == null || (!c.isTrigger && best.isTrigger)) best = c;
            }
        }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][passives] Our player's collider: {ex.Message}"); }
        RootColliders[e.Pointer] = best;
        if (best == null) Plugin.StaticLog.LogWarning("[SoulstoneCoop][passives] No collider with a rigidbody on our player's root: partners can't mine our crystal.");
        return best;
    }

    private static readonly List<IntPtr> AssistScratch = new();

    private static void AssistOwnerTick()
    {
        float now = Time.unscaledTime;
        PruneHelpers(now);
        // Who is helping right now, per crystal.
        foreach (var o in Own.Values)
        {
            if (!Helpers.TryGetValue(o.Id, out var set) || set.Count == 0) continue;
            bool fresh = false;
            foreach (var t in set.Values) if (now - t < AssistStale) { fresh = true; break; }
            if (!fresh) continue;
            var crystal = CrystalOf(o);
            if (crystal == null || !crystal.gameObject.activeInHierarchy || crystal.IsFullyDepleted) continue;
            var target = crystal._targetEntity;
            if (target == null) continue;
            var ptr = crystal.Pointer;
            if (OwnerOnCrystal.Contains(ptr)) { Assisting.Remove(ptr); continue; } // the game's own trigger runs it
            var col = RootCollider(target);
            if (col == null) continue;
            if (!Assisting.ContainsKey(ptr))
            {
                Assisting[ptr] = crystal;
                Plugin.StaticLog.LogInfo($"[SoulstoneCoop][passives] Our Machine Spirit crystal #{o.Id} is mined by {string.Join(", ", set.Keys.Select(CoopSession.NameOf))}.");
            }
            crystal.OnTriggerStay(col);
            _assistFrames++;
            AssistScratch.Add(ptr);
        }
        // Crystals nobody helps with any more: stepped off (progress back to 0, ring hidden), unless we're on it.
        foreach (var kv in Assisting.ToList())
        {
            if (AssistScratch.Contains(kv.Key)) continue;
            Assisting.Remove(kv.Key);
            var crystal = kv.Value;
            try
            {
                if (crystal == null || OwnerOnCrystal.Contains(kv.Key)) continue;
                var target = crystal._targetEntity;
                var col = target != null ? RootCollider(target) : null;
                if (col == null) continue;
                _syntheticExit = true;
                crystal.OnTriggerExit(col);
            }
            catch { /* destroyed with the scene */ }
            finally { _syntheticExit = false; }
            Plugin.StaticLog.LogInfo("[SoulstoneCoop][passives] Nobody mines our Machine Spirit crystal any more.");
        }
        AssistScratch.Clear();
    }

    /// <summary>Postfix of MachineSpiritMineral.OnTriggerEnter / OnTriggerExit: our own player on / off our crystal.</summary>
    internal static void OnCrystalContact(MachineSpiritMineral crystal, Collider other, bool enter)
    {
        if (_syntheticExit || crystal == null || other == null) return;
        var target = crystal._targetEntity;
        if (target == null || other.transform.Pointer != target.transform.Pointer) return;
        if (enter) OwnerOnCrystal.Add(crystal.Pointer); else OwnerOnCrystal.Remove(crystal.Pointer);
    }

    private static void AssistTick()
    {
        if (NetworkManager.Role == NetRole.None)
        {
            if (Helpers.Count + AssistSent.Count + Assisting.Count > 0) { Helpers.Clear(); AssistSent.Clear(); Assisting.Clear(); }
            return;
        }
        if (!CoopSession.LocalInRun)
        {
            Helpers.Clear();
            AssistSent.Clear();
            Assisting.Clear();
            OwnerOnCrystal.Clear();
            RootColliders.Clear();
            return;
        }
        if (Remote.Count > 0 || AssistSent.Count > 0) AssistPartnerTick();
        if (Helpers.Count > 0 || Assisting.Count > 0) AssistOwnerTick();
    }

    private static string AssistTelemetry()
    {
        if (_assistSent + _assistRecv + _assistFrames == 0) return "";
        string s = $" | crystal assist sent={_assistSent} recv={_assistRecv} frames={_assistFrames}";
        _assistSent = _assistRecv = _assistFrames = 0;
        return s;
    }

    private static void ApplyAssistPatches(Harmony harmony)
    {
        try
        {
            harmony.Patch(AccessTools.Method(typeof(MachineSpiritMineral), nameof(MachineSpiritMineral.OnTriggerEnter)),
                postfix: new HarmonyMethod(typeof(CrystalContactPatch), nameof(CrystalContactPatch.Enter)));
            harmony.Patch(AccessTools.Method(typeof(MachineSpiritMineral), nameof(MachineSpiritMineral.OnTriggerExit)),
                postfix: new HarmonyMethod(typeof(CrystalContactPatch), nameof(CrystalContactPatch.Exit)));
        }
        catch (Exception ex)
        {
            Plugin.StaticLog.LogError($"[SoulstoneCoop][passives] Could not patch the Machine Spirit crystal's trigger (with us and a partner on it, it fills twice as fast): {ex.Message}");
        }
    }
}

public static class CrystalContactPatch
{
    public static void Enter(MachineSpiritMineral __instance, Collider other)
    {
        try { PassiveObjectSync.OnCrystalContact(__instance, other, true); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrystalContactPatch.Enter: {ex.Message}"); }
    }

    public static void Exit(MachineSpiritMineral __instance, Collider other)
    {
        try { PassiveObjectSync.OnCrystalContact(__instance, other, false); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrystalContactPatch.Exit: {ex.Message}"); }
    }
}
