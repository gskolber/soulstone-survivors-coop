using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using LiteNetLib;
using LiteNetLib.Utils;
using SoulstoneCoop.Net;
using UnityEngine;

namespace SoulstoneCoop.Enemies;

/// <summary>
/// 1.10.0: shared enemy statuses (docs/status-inimigos-notas.md). Before, each player's statuses lived on its own copy
/// of an enemy (the host's real enemy, a guest's puppet): the DoT damage of both sides added up, but nothing read the
/// other side's stacks. Each player saw only their own burn / bleed / poison / doom / slow... on the health bars, Doom's
/// early burst (when its stored damage is lethal) and Brittle's extra DoT damage only counted one player's stacks,
/// a guest's Fragility / Exposed / Condemned didn't raise the host's damage (nor the other way round), and a guest's
/// slow only slowed its puppet, whose movement the host drives.
///
/// Now the host's enemy holds everyone's statuses and deals every DoT tick:
///   - guest: AbnormalStatusComponent.ApplyEffects on a puppet runs as before (instant damage, kill credit, on-apply
///     procs, its own stacks shown). What the call added to the puppet (the difference of its status collections around
///     the call, so synergies, wounds and random rolls are what the game decided) is sent to the host 10 times a second
///     (ClientEnemyStatus). The puppet's own DoT ticks become visual only: ClientPuppetHealthClampPatch no longer sends
///     them as ClientDamage (InStatusTick), the host deals them.
///   - host: adds those stacks straight to the real enemy's collections (no ApplyEffects: no attacker registered, no
///     procs and no instant damage a second time), with the guest's per-tick damage, and relays them to the other
///     guests. Everything added to its own enemies by ApplyEffects (any applier: players, summons, poison spreading on
///     death...) goes to every guest the same way (EnemyStatus), so each puppet shows everyone's stacks too.
///   - stacks from another player use source skill index 0, an abnormal entry of our own (AbnormalRegistry) and
///     logStats off: they never share a per-source entry with the receiver's own stacks, so its end-of-run damage stats
///     don't count them (the overkill log on death, which ignores logStats, is skipped on those enemies). Their poison / doom applier is the
///     guest's stand-in (RemoteProxy) on the host, so poison spreading on death finds an entity (EntityRegistry.TryGetEntity),
///     and the puppet itself on guests.
///   - on a guest, the poison spreading from a puppet's network death (ApplyEffects with ignoreWounds and
///     ignoreSynergies during ClientPuppets.KillPuppet) and statuses put on puppets by status ticks (UpdateAll: Doom
///     bursts...) are skipped: the host, whose enemies hold everyone's stacks, does them and sends what they added.
/// The snapshot runs for every status applied to an enemy: field offsets are resolved once through Il2CppInterop
/// (il2cpp_field_get_offset) and the collections are read straight from memory, no wrappers. If anything can't be
/// resolved the feature stays off and the old behaviour (each side's own statuses) is kept.
/// Layout of both packets (after the type byte): count u16 | count x entry, entry = netId u16 | mask u32 | then, in mask
/// order: burn (stacks u16, dmg/tick f32, chance f32) | bleed (stacks u16, dmg f32) | poison (stacks u16, dmg f32,
/// spread chance f32, extra spread u8) | doom (count u16, dmg f32, 5 x modifier f32, timer f32) | brittle (stacks u16,
/// dmg f32) | wound (seconds left f32) | tick timers (burn, bleed, poison f32; client -> host only) | count statuses
/// (u16 each, bits 8-19). ReliableUnordered.
/// </summary>
public static class EnemyStatusSync
{
    private const float FlushInterval = 0.1f;
    private const float TelemetryInterval = 5f;
    private const int MaxEntriesPerPacket = 120;
    private const int MaxDepth = 8;
    private const float SendRadius = 80f; // u: host -> guest, only enemies near that guest (not on its screen otherwise)
    // Another player's stacks: AbnormalStatusId (9-bit source skill index | 7-bit abnormal index). Both index the game's
    // registries (Skill.IndexToName / IndexToHash, AbnormalRegistry.IndexToName / IndexToHash) when stats are logged,
    // and the overkill log on death (LogBleedOverkillDamage / LogBurnOverkillDamage) does it even with logStats off: an
    // index past their end throws inside UnitUtil.ChangeEntityHealth and cuts the death short. So: skill index 0 (always
    // there once a skill is set up) and an abnormal entry of our own, so those stacks never share a per-source entry
    // with the receiver's own (whose logStats would then count them in its end-of-run stats).
    private const ushort ForeignSkillIndex = 0;
    private const string ForeignAbnormalName = "SoulstoneCoop.PartnerStatus";
    private const int ForeignAbnormalHash = 0x5C0F57A7; // no game status uses it

    private const uint MBurn = 1, MBleed = 2, MPoison = 4, MDoom = 8, MBrittle = 16, MWound = 32, MTimers = 64;
    private const int CountShift = 8;

    /// <summary>AbnormalCountCollection fields of AbnormalStatusComponent, in wire order (keep stable).</summary>
    private static readonly string[] CountFields =
    {
        "Shattered", "Slow", "Fragility", "Weakness", "Dazed", "Disoriented", "Distracted", "Exposed",
        "Debilitated", "Crippled", "Disarray", "Condemned",
    };
    private const int CountKinds = 12;

    /// <summary>Client: AbnormalStatusComponent.UpdateAll is running (DoT ticks, Doom bursts).</summary>
    internal static bool InStatusTick;

    /// <summary>Client: a DoT tick on a puppet is only drawn here; the host deals it.</summary>
    internal static bool SuppressPuppetTickDamage => _ok && InStatusTick && CoopRole.IsClientSide;

    // ---------------- field offsets ----------------

    private static bool _resolveTried, _ok;
    private static int _oSetUp, _oEntity, _oBurn, _oBleed, _oPoison, _oDooms, _oBrittle, _oWound, _oDoomLeft;
    private static int _oEffBurn, _oEffBleed, _oEffPoison;
    private static readonly int[] OCounts = new int[CountKinds];
    private static int _oBurnN, _oBurnD, _oBurnChance, _oBleedN, _oBleedD, _oPoisonN, _oPoisonD, _oPoisonChance, _oPoisonExtra;
    private static int _oDoomN, _oDoomD, _oDoomMods, _oCountN, _oBrittleN, _oBrittleD, _oWoundEnd;

    private static int Off(Type t, string field)
    {
        var f = t.GetField("NativeFieldInfoPtr_" + field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
                ?? throw new Exception($"{t.Name}.{field}: no NativeFieldInfoPtr");
        var ptr = (IntPtr)f.GetValue(null)!;
        if (ptr == IntPtr.Zero) throw new Exception($"{t.Name}.{field}: null field info");
        int off = (int)IL2CPP.il2cpp_field_get_offset(ptr);
        if (off <= 0 || off > 0x1000) throw new Exception($"{t.Name}.{field}: odd offset 0x{off:X}");
        return off;
    }

    private static void Resolve()
    {
        _resolveTried = true;
        try
        {
            var a = typeof(AbnormalStatusComponent);
            _oSetUp = Off(a, "_setUp");
            _oEntity = Off(a, "_entity");
            _oBurn = Off(a, "Burn");
            _oBleed = Off(a, "Bleed");
            _oPoison = Off(a, "Poison");
            _oDooms = Off(a, "Dooms");
            _oBrittle = Off(a, "Brittle");
            _oWound = Off(a, "Wound");
            _oDoomLeft = Off(a, "RemainingDoomDuration");
            _oEffBurn = Off(a, "EffectiveBurnDamageTimer");
            _oEffBleed = Off(a, "EffectiveBleedDamageTimer");
            _oEffPoison = Off(a, "EffectivePoisonDamageTimer");
            for (int k = 0; k < CountKinds; k++) OCounts[k] = Off(a, CountFields[k]);
            _oBurnN = Off(typeof(BurnCollection), "Count");
            _oBurnD = Off(typeof(BurnCollection), "TotalDamagePerTick");
            _oBurnChance = Off(typeof(BurnCollection), "MaxChanceExtraBurnDamageOnDeathModifier");
            _oBleedN = Off(typeof(BleedCollection), "Count");
            _oBleedD = Off(typeof(BleedCollection), "TotalDamagePerTick");
            _oPoisonN = Off(typeof(PoisonCollection), "Count");
            _oPoisonD = Off(typeof(PoisonCollection), "TotalDamagePerTick");
            _oPoisonChance = Off(typeof(PoisonCollection), "MaxExtraPoisonSpreadChanceModifier");
            _oPoisonExtra = Off(typeof(PoisonCollection), "MaxExtraPoisonAdditionalEntitySpread");
            _oDoomN = Off(typeof(DoomList), "DoomsCount");
            _oDoomD = Off(typeof(DoomList), "TotalDamage");
            _oDoomMods = Off(typeof(DoomList), "MaxModifiers");
            _oCountN = Off(typeof(AbnormalCountCollection), "Count");
            _oBrittleN = Off(typeof(AbnormalCountAndDamageCollection), "Count");
            _oBrittleD = Off(typeof(AbnormalCountAndDamageCollection), "Damage");
            // A field of a value type: il2cpp_field_get_offset counts the boxed object's header.
            _oWoundEnd = Off(typeof(WoundStatus), "EndTime") - 2 * IntPtr.Size;
            if (_oWoundEnd < 0) throw new Exception($"WoundStatus.EndTime: odd offset {_oWoundEnd}");
            _ok = true;
            Plugin.StaticLog.LogInfo(
                $"[SoulstoneCoop][statuses] Shared enemy statuses on: burn 0x{_oBurn:X} bleed 0x{_oBleed:X} poison 0x{_oPoison:X} " +
                $"dooms 0x{_oDooms:X} brittle 0x{_oBrittle:X} wound 0x{_oWound:X}+{_oWoundEnd} slow 0x{OCounts[1]:X} entity 0x{_oEntity:X}.");
        }
        catch (Exception ex)
        {
            _ok = false;
            Plugin.StaticLog.LogError($"[SoulstoneCoop][statuses] Shared enemy statuses OFF (each player keeps their own on enemies): {ex.Message}");
        }
    }

    private static unsafe IntPtr P(IntPtr b, int o) => *(IntPtr*)((byte*)b + o);
    private static unsafe int I(IntPtr b, int o) => *(int*)((byte*)b + o);
    private static unsafe float F(IntPtr b, int o) => *(float*)((byte*)b + o);
    private static unsafe byte B(IntPtr b, int o) => *((byte*)b + o);

    // ---------------- capture (ApplyEffects on an enemy of ours) ----------------

    private sealed class Snap
    {
        public IntPtr Abn;
        public ushort NetId;
        public int BurnN, BleedN, PoisonN, DoomN, BrittleN;
        public float BurnD, BleedD, PoisonD, DoomD, BrittleD, WoundEnd;
        public readonly int[] Counts = new int[CountKinds];
    }

    private static readonly Snap[] Stack = Enumerable.Range(0, MaxDepth).Select(_ => new Snap()).ToArray();
    private static readonly Snap Now = new();
    private static int _depth;

    private static void Read(IntPtr abn, Snap s)
    {
        IntPtr c = P(abn, _oBurn);
        s.BurnN = c != IntPtr.Zero ? I(c, _oBurnN) : 0;
        s.BurnD = c != IntPtr.Zero ? F(c, _oBurnD) : 0f;
        c = P(abn, _oBleed);
        s.BleedN = c != IntPtr.Zero ? I(c, _oBleedN) : 0;
        s.BleedD = c != IntPtr.Zero ? F(c, _oBleedD) : 0f;
        c = P(abn, _oPoison);
        s.PoisonN = c != IntPtr.Zero ? I(c, _oPoisonN) : 0;
        s.PoisonD = c != IntPtr.Zero ? F(c, _oPoisonD) : 0f;
        c = P(abn, _oDooms);
        s.DoomN = c != IntPtr.Zero ? I(c, _oDoomN) : 0;
        s.DoomD = c != IntPtr.Zero ? F(c, _oDoomD) : 0f;
        c = P(abn, _oBrittle);
        s.BrittleN = c != IntPtr.Zero ? I(c, _oBrittleN) : 0;
        s.BrittleD = c != IntPtr.Zero ? F(c, _oBrittleD) : 0f;
        for (int k = 0; k < CountKinds; k++)
        {
            c = P(abn, OCounts[k]);
            s.Counts[k] = c != IntPtr.Zero ? I(c, _oCountN) : 0;
        }
        s.WoundEnd = F(abn, _oWound + _oWoundEnd);
    }

    /// <summary>ApplyEffects prefix. <paramref name="state"/> = stack depth + 1 when a snapshot was taken (0: none).
    /// Returns false only for a guest's local poison spread from a puppet's network death (the host spreads it).</summary>
    internal static bool BeforeApply(AbnormalStatusComponent inst, bool ignoreWounds, bool ignoreSynergies, ref int state)
    {
        state = 0;
        if (!_ok || inst == null || !NetworkManager.HasPeer) return true;
        IntPtr abn = inst.Pointer;
        if (abn == IntPtr.Zero || B(abn, _oSetUp) == 0) return true;
        IntPtr ent = P(abn, _oEntity);
        if (ent == IntPtr.Zero) return true;
        ushort netId;
        if (CoopRole.IsHostSide)
        {
            if (!HostEnemySync.TryGetTracked(ent, out var t) || t.DiedSent) return true;
            netId = t.NetId;
        }
        else if (CoopRole.IsClientSide)
        {
            if (!ClientPuppets.TryGetNetIdByPtr(ent, out netId)) return true;
            if (InStatusTick)
            {
                // Statuses that status ticks put on enemies (Doom bursts spreading Doom...): the host's enemies hold
                // everyone's stacks, so its own tick does it, and sends what it added. Applied here too, it would count twice.
                _tickSkipped++;
                return false;
            }
            if (ClientPuppets.ApplyingNetworkDeath)
            {
                // The game's poison spread on death (UnitUtil.ChangeEntityHealth) is the one ApplyEffects with both flags.
                if (ignoreWounds && ignoreSynergies) { _spreadSkipped++; return false; }
                return true; // anything else during the network death stays local, as its damage does
            }
        }
        else return true;
        for (int i = 0; i < _depth; i++)
            if (Stack[i].Abn == abn) return true; // nested on the same enemy: the outer call's difference has it
        if (_depth >= MaxDepth) return true;
        var s = Stack[_depth];
        s.Abn = abn;
        s.NetId = netId;
        Read(abn, s);
        state = ++_depth;
        return true;
    }

    /// <summary>ApplyEffects finalizer: what the call added, into the outgoing batch.</summary>
    internal static void AfterApply(int state)
    {
        if (state <= 0) return;
        int idx = state - 1;
        try
        {
            if (idx < _depth) Emit(Stack[idx]);
        }
        finally
        {
            if (idx < _depth) _depth = idx;
        }
    }

    private static readonly Entry Delta = new();

    // Damage values keep the game's sign: DoT, Doom and Brittle damage are stored as negative health changes
    // (TotalDamagePerTick goes 0 -> -33 when 5 bleed stacks land), and the receiver adds them back the same way.

    private static unsafe void Emit(Snap before)
    {
        IntPtr abn = before.Abn;
        if (B(abn, _oSetUp) == 0) return;
        Read(abn, Now);
        var d = Delta;
        d.Clear();
        int n;
        if ((n = Now.BurnN - before.BurnN) > 0)
        {
            d.Mask |= MBurn;
            d.BurnN = n;
            d.BurnD = Now.BurnD - before.BurnD;
            d.BurnChance = F(P(abn, _oBurn), _oBurnChance);
        }
        if ((n = Now.BleedN - before.BleedN) > 0)
        {
            d.Mask |= MBleed;
            d.BleedN = n;
            d.BleedD = Now.BleedD - before.BleedD;
        }
        if ((n = Now.PoisonN - before.PoisonN) > 0)
        {
            d.Mask |= MPoison;
            d.PoisonN = n;
            d.PoisonD = Now.PoisonD - before.PoisonD;
            IntPtr pc = P(abn, _oPoison);
            d.PoisonChance = F(pc, _oPoisonChance);
            d.PoisonExtra = B(pc, _oPoisonExtra);
        }
        if ((n = Now.DoomN - before.DoomN) > 0)
        {
            d.Mask |= MDoom;
            d.DoomN = n;
            d.DoomD = Now.DoomD - before.DoomD;
            d.DoomMods = *(DoomModifiers*)((byte*)P(abn, _oDooms) + _oDoomMods);
            d.DoomLeft = F(abn, _oDoomLeft);
        }
        if ((n = Now.BrittleN - before.BrittleN) > 0)
        {
            d.Mask |= MBrittle;
            d.BrittleN = n;
            d.BrittleD = Now.BrittleD - before.BrittleD;
        }
        if (Now.WoundEnd > before.WoundEnd)
        {
            float left = Now.WoundEnd - Global.ScaledTime;
            if (left > 0f) { d.Mask |= MWound; d.WoundLeft = left; }
        }
        for (int k = 0; k < CountKinds; k++)
        {
            if ((n = Now.Counts[k] - before.Counts[k]) <= 0) continue;
            d.Mask |= 1u << (CountShift + k);
            d.Counts[k] = n;
        }
        if (d.Mask == 0) return;
        if (CoopRole.IsClientSide && (d.Mask & (MBurn | MBleed | MPoison)) != 0)
        {
            // The game takes the tick interval from the last applier's perks (ApplyEffects resets them each time).
            d.Mask |= MTimers;
            d.TBurn = F(abn, _oEffBurn);
            d.TBleed = F(abn, _oEffBleed);
            d.TPoison = F(abn, _oEffPoison);
        }
        d.NetId = before.NetId;
        Accumulate(Players.MySlot, d);
        _captured++;
    }

    // ---------------- batching ----------------

    private sealed class Entry
    {
        public byte Origin;
        public ushort NetId;
        public uint Mask;
        public int BurnN, BleedN, PoisonN, DoomN, BrittleN;
        public float BurnD, BurnChance, BleedD, PoisonD, PoisonChance, DoomD, DoomLeft, BrittleD, WoundLeft;
        public float TBurn, TBleed, TPoison;
        public byte PoisonExtra;
        public DoomModifiers DoomMods;
        public readonly int[] Counts = new int[CountKinds];

        public void Clear()
        {
            Origin = 0; NetId = 0; Mask = 0;
            BurnN = BleedN = PoisonN = DoomN = BrittleN = 0;
            BurnD = BurnChance = BleedD = PoisonD = PoisonChance = DoomD = DoomLeft = BrittleD = WoundLeft = 0f;
            TBurn = TBleed = TPoison = 0f;
            PoisonExtra = 0;
            DoomMods = default;
            Array.Clear(Counts, 0, CountKinds);
        }

        /// <summary>Sums the stacks and damage; chances, modifiers and the wound keep the highest, timers the latest.</summary>
        public void Merge(Entry d)
        {
            if ((d.Mask & MBurn) != 0) { BurnN += d.BurnN; BurnD += d.BurnD; BurnChance = Mathf.Max(BurnChance, d.BurnChance); }
            if ((d.Mask & MBleed) != 0) { BleedN += d.BleedN; BleedD += d.BleedD; }
            if ((d.Mask & MPoison) != 0)
            {
                PoisonN += d.PoisonN; PoisonD += d.PoisonD;
                PoisonChance = Mathf.Max(PoisonChance, d.PoisonChance);
                if (d.PoisonExtra > PoisonExtra) PoisonExtra = d.PoisonExtra;
            }
            if ((d.Mask & MDoom) != 0)
            {
                DoomN += d.DoomN; DoomD += d.DoomD; DoomLeft = d.DoomLeft;
                DoomMods.AreaDamageIncreasePercent = Mathf.Max(DoomMods.AreaDamageIncreasePercent, d.DoomMods.AreaDamageIncreasePercent);
                DoomMods.IncreaseAreaDamageSizePercent = Mathf.Max(DoomMods.IncreaseAreaDamageSizePercent, d.DoomMods.IncreaseAreaDamageSizePercent);
                DoomMods.TargetsToApplyDoomOnHit = Mathf.Max(DoomMods.TargetsToApplyDoomOnHit, d.DoomMods.TargetsToApplyDoomOnHit);
                DoomMods.ChanceToDealInstantlyDamage = Mathf.Max(DoomMods.ChanceToDealInstantlyDamage, d.DoomMods.ChanceToDealInstantlyDamage);
                DoomMods.InstantlyDamagePercent = Mathf.Max(DoomMods.InstantlyDamagePercent, d.DoomMods.InstantlyDamagePercent);
            }
            if ((d.Mask & MBrittle) != 0) { BrittleN += d.BrittleN; BrittleD += d.BrittleD; }
            if ((d.Mask & MWound) != 0) WoundLeft = Mathf.Max(WoundLeft, d.WoundLeft);
            if ((d.Mask & MTimers) != 0) { TBurn = d.TBurn; TBleed = d.TBleed; TPoison = d.TPoison; }
            for (int k = 0; k < CountKinds; k++) Counts[k] += d.Counts[k];
            Mask |= d.Mask;
        }
    }

    private static readonly Dictionary<int, Entry> Pending = new();
    private static readonly Stack<Entry> Pool = new();
    private static readonly List<Entry> SendScratch = new();
    private static readonly Dictionary<ushort, Vector3> EnemyPos = new();

    private static Entry Rent()
    {
        var e = Pool.Count > 0 ? Pool.Pop() : new Entry();
        e.Clear();
        return e;
    }

    private static void Accumulate(byte origin, Entry d)
    {
        int key = (origin << 16) | d.NetId;
        if (!Pending.TryGetValue(key, out var acc))
        {
            acc = Rent();
            acc.Origin = origin;
            acc.NetId = d.NetId;
            Pending[key] = acc;
        }
        acc.Merge(d);
    }

    private static void ClearPending()
    {
        foreach (var e in Pending.Values) Pool.Push(e);
        Pending.Clear();
    }

    private static ushort U16(int v) => (ushort)Mathf.Clamp(v, 0, ushort.MaxValue);

    private static void WriteEntry(NetDataWriter w, Entry e, uint mask)
    {
        w.Put(e.NetId);
        w.Put(mask);
        if ((mask & MBurn) != 0) { w.Put(U16(e.BurnN)); w.Put(e.BurnD); w.Put(e.BurnChance); }
        if ((mask & MBleed) != 0) { w.Put(U16(e.BleedN)); w.Put(e.BleedD); }
        if ((mask & MPoison) != 0) { w.Put(U16(e.PoisonN)); w.Put(e.PoisonD); w.Put(e.PoisonChance); w.Put(e.PoisonExtra); }
        if ((mask & MDoom) != 0)
        {
            w.Put(U16(e.DoomN)); w.Put(e.DoomD);
            w.Put(e.DoomMods.AreaDamageIncreasePercent); w.Put(e.DoomMods.IncreaseAreaDamageSizePercent);
            w.Put(e.DoomMods.TargetsToApplyDoomOnHit); w.Put(e.DoomMods.ChanceToDealInstantlyDamage);
            w.Put(e.DoomMods.InstantlyDamagePercent);
            w.Put(e.DoomLeft);
        }
        if ((mask & MBrittle) != 0) { w.Put(U16(e.BrittleN)); w.Put(e.BrittleD); }
        if ((mask & MWound) != 0) w.Put(e.WoundLeft);
        if ((mask & MTimers) != 0) { w.Put(e.TBurn); w.Put(e.TBleed); w.Put(e.TPoison); }
        for (int k = 0; k < CountKinds; k++)
            if ((mask & (1u << (CountShift + k))) != 0) w.Put(U16(e.Counts[k]));
    }

    private static void ReadEntry(NetDataReader r, Entry e)
    {
        e.NetId = r.GetUShort();
        uint mask = e.Mask = r.GetUInt();
        if ((mask & MBurn) != 0) { e.BurnN = r.GetUShort(); e.BurnD = r.GetFloat(); e.BurnChance = r.GetFloat(); }
        if ((mask & MBleed) != 0) { e.BleedN = r.GetUShort(); e.BleedD = r.GetFloat(); }
        if ((mask & MPoison) != 0) { e.PoisonN = r.GetUShort(); e.PoisonD = r.GetFloat(); e.PoisonChance = r.GetFloat(); e.PoisonExtra = r.GetByte(); }
        if ((mask & MDoom) != 0)
        {
            e.DoomN = r.GetUShort(); e.DoomD = r.GetFloat();
            e.DoomMods.AreaDamageIncreasePercent = r.GetFloat(); e.DoomMods.IncreaseAreaDamageSizePercent = r.GetFloat();
            e.DoomMods.TargetsToApplyDoomOnHit = r.GetFloat(); e.DoomMods.ChanceToDealInstantlyDamage = r.GetFloat();
            e.DoomMods.InstantlyDamagePercent = r.GetFloat();
            e.DoomLeft = r.GetFloat();
        }
        if ((mask & MBrittle) != 0) { e.BrittleN = r.GetUShort(); e.BrittleD = r.GetFloat(); }
        if ((mask & MWound) != 0) e.WoundLeft = r.GetFloat();
        if ((mask & MTimers) != 0) { e.TBurn = r.GetFloat(); e.TBleed = r.GetFloat(); e.TPoison = r.GetFloat(); }
        for (int k = 0; k < CountKinds; k++)
            if ((mask & (1u << (CountShift + k))) != 0) e.Counts[k] = r.GetUShort();
    }

    private static void SendBatch(PacketType type, List<Entry> entries, byte toSlot, bool withTimers)
    {
        for (int start = 0; start < entries.Count; start += MaxEntriesPerPacket)
        {
            int count = Math.Min(MaxEntriesPerPacket, entries.Count - start);
            var w = new NetDataWriter();
            w.Put((byte)type);
            w.Put((ushort)count);
            for (int i = 0; i < count; i++)
            {
                var e = entries[start + i];
                WriteEntry(w, e, withTimers ? e.Mask : e.Mask & ~MTimers);
            }
            if (toSlot == Players.NoSlot) NetworkManager.Send(w, DeliveryMethod.ReliableUnordered);
            else NetworkManager.SendTo(toSlot, w, DeliveryMethod.ReliableUnordered);
            _packets++;
            _sentEntries += count;
            _sentBytes += w.Length;
        }
    }

    private static void Flush()
    {
        if (Pending.Count == 0) return;
        if (!NetworkManager.HasPeer) { ClearPending(); return; }
        if (CoopRole.IsHostSide)
        {
            EnemyPos.Clear();
            foreach (var e in Pending.Values)
                if (!EnemyPos.ContainsKey(e.NetId) && HostEnemySync.TryGet(e.NetId, out var ent) && ent != null)
                    EnemyPos[e.NetId] = ent.transform.position;
            foreach (var slot in Players.Others)
            {
                // Only guests in the run (their ghost has a position), and only enemies near them.
                if (!RemoteProxy.TryGetPosition(slot, out var at, out _)) continue;
                SendScratch.Clear();
                foreach (var e in Pending.Values)
                {
                    if (e.Origin == slot || !EnemyPos.TryGetValue(e.NetId, out var pos)) continue;
                    var dpos = pos - at;
                    dpos.y = 0f;
                    if (dpos.sqrMagnitude > SendRadius * SendRadius) { _farSkipped++; continue; }
                    SendScratch.Add(e);
                }
                if (SendScratch.Count > 0) SendBatch(PacketType.EnemyStatus, SendScratch, slot, withTimers: false);
            }
        }
        else if (CoopRole.IsClientSide)
        {
            SendScratch.Clear();
            SendScratch.AddRange(Pending.Values);
            SendBatch(PacketType.ClientEnemyStatus, SendScratch, Players.NoSlot, withTimers: true);
        }
        SendScratch.Clear();
        ClearPending();
    }

    // ---------------- receive ----------------

    private static readonly Entry Incoming = new();

    // Bounds of what comes off the wire (one entry = what one player added to one enemy in 0.1 s). Generous next to
    // the game's numbers; they only keep a bad or hostile packet from healing enemies, overflowing their health or
    // making a DoT tick every frame. An entry with a non-finite number is dropped whole.
    private const int MaxStacksPerEntry = 1000;      // burn / bleed / poison / doom / brittle stacks and count statuses
    private const float MaxDamagePerTick = 1e9f;     // |DoT / brittle damage| per tick of one entry's stacks
    private const float MaxDoomDamage = 1e10f;       // |doom damage| stored by one entry
    private const float MaxStatusSeconds = 60f;      // wound left, doom timer
    private const float MinTickTimer = 0.05f, MaxTickTimer = 10f; // DoT tick intervals
    private const float MaxDoomPercent = 1000f, MaxDoomTargets = 50f;
    private const byte MaxPoisonExtraSpread = 10;

    private static float Damage(float v, float max) => Mathf.Clamp(v, -max, 0f); // the game's sign: damage is negative
    private static int Stacks(int n) => Mathf.Clamp(n, 0, MaxStacksPerEntry);
    private static float Timer(float t) => t > 0f ? Mathf.Clamp(t, MinTickTimer, MaxTickTimer) : 0f; // 0: not applied
    private static float Seconds(float t) => t > 0f ? Mathf.Min(t, MaxStatusSeconds) : 0f;              // 0: not applied

    /// <summary>Clamps a received entry in place. False: a number in it isn't finite, drop it.</summary>
    private static bool Sanitize(Entry e)
    {
        uint m = e.Mask;
        if ((m & MBurn) != 0)
        {
            if (!float.IsFinite(e.BurnD) || !float.IsFinite(e.BurnChance)) return false;
            e.BurnN = Stacks(e.BurnN);
            e.BurnD = Damage(e.BurnD, MaxDamagePerTick);
            e.BurnChance = Mathf.Clamp01(e.BurnChance);
        }
        if ((m & MBleed) != 0)
        {
            if (!float.IsFinite(e.BleedD)) return false;
            e.BleedN = Stacks(e.BleedN);
            e.BleedD = Damage(e.BleedD, MaxDamagePerTick);
        }
        if ((m & MPoison) != 0)
        {
            if (!float.IsFinite(e.PoisonD) || !float.IsFinite(e.PoisonChance)) return false;
            e.PoisonN = Stacks(e.PoisonN);
            e.PoisonD = Damage(e.PoisonD, MaxDamagePerTick);
            e.PoisonChance = Mathf.Clamp01(e.PoisonChance);
            if (e.PoisonExtra > MaxPoisonExtraSpread) e.PoisonExtra = MaxPoisonExtraSpread;
        }
        if ((m & MDoom) != 0)
        {
            var mods = e.DoomMods;
            if (!float.IsFinite(e.DoomD) || !float.IsFinite(e.DoomLeft) || !float.IsFinite(mods.AreaDamageIncreasePercent)
                || !float.IsFinite(mods.IncreaseAreaDamageSizePercent) || !float.IsFinite(mods.TargetsToApplyDoomOnHit)
                || !float.IsFinite(mods.ChanceToDealInstantlyDamage) || !float.IsFinite(mods.InstantlyDamagePercent)) return false;
            e.DoomN = Stacks(e.DoomN);
            e.DoomD = Damage(e.DoomD, MaxDoomDamage);
            e.DoomLeft = Seconds(e.DoomLeft);
            mods.AreaDamageIncreasePercent = Mathf.Clamp(mods.AreaDamageIncreasePercent, 0f, MaxDoomPercent);
            mods.IncreaseAreaDamageSizePercent = Mathf.Clamp(mods.IncreaseAreaDamageSizePercent, 0f, MaxDoomPercent);
            mods.TargetsToApplyDoomOnHit = Mathf.Clamp(mods.TargetsToApplyDoomOnHit, 0f, MaxDoomTargets);
            mods.ChanceToDealInstantlyDamage = Mathf.Clamp01(mods.ChanceToDealInstantlyDamage);
            mods.InstantlyDamagePercent = Mathf.Clamp(mods.InstantlyDamagePercent, 0f, MaxDoomPercent);
            e.DoomMods = mods;
        }
        if ((m & MBrittle) != 0)
        {
            if (!float.IsFinite(e.BrittleD)) return false;
            e.BrittleN = Stacks(e.BrittleN);
            e.BrittleD = Damage(e.BrittleD, MaxDamagePerTick);
        }
        if ((m & MWound) != 0)
        {
            if (!float.IsFinite(e.WoundLeft)) return false;
            e.WoundLeft = Seconds(e.WoundLeft);
        }
        if ((m & MTimers) != 0)
        {
            if (!float.IsFinite(e.TBurn) || !float.IsFinite(e.TBleed) || !float.IsFinite(e.TPoison)) return false;
            e.TBurn = Timer(e.TBurn);
            e.TBleed = Timer(e.TBleed);
            e.TPoison = Timer(e.TPoison);
        }
        for (int k = 0; k < CountKinds; k++) e.Counts[k] = Stacks(e.Counts[k]);
        return true;
    }

    /// <summary>Host: statuses a guest added to its puppets. Applied to our enemies and relayed to the other guests.</summary>
    public static void OnClientEnemyStatus(NetDataReader r)
    {
        int count = Math.Min((int)r.GetUShort(), MaxEntriesPerPacket); // senders never put more in one packet
        byte from = PacketRouter.From;
        if (!CoopRole.IsHostSide || from >= Players.MaxSlots || from == Players.MySlot || !Players.IsPresent(from)) return;
        for (int i = 0; i < count; i++)
        {
            var e = Incoming;
            e.Clear();
            ReadEntry(r, e);
            if (!_ok) continue;
            _recvEntries++;
            if (!Sanitize(e)) { _rejected++; continue; }
            if (!HostEnemySync.TryGet(e.NetId, out var ent) || ent == null) { _unknown++; continue; }
            if (!Apply(ent, e, from, authoritative: true)) continue; // already dying: the hit that put it there killed it
            e.Mask &= ~MTimers;
            Accumulate(from, e);
        }
    }

    /// <summary>Client: statuses the host's enemies got from anyone else, shown on our puppets.</summary>
    public static void OnEnemyStatus(NetDataReader r)
    {
        int count = Math.Min((int)r.GetUShort(), MaxEntriesPerPacket); // senders never put more in one packet
        if (NetworkManager.Role != NetRole.Client || PacketRouter.From != Players.HostSlot) return; // host only
        for (int i = 0; i < count; i++)
        {
            var e = Incoming;
            e.Clear();
            ReadEntry(r, e);
            if (!_ok) continue;
            _recvEntries++;
            if (!Sanitize(e)) { _rejected++; continue; }
            var puppet = ClientPuppets.TryGetLivePuppet(e.NetId);
            if (puppet == null) { _unknown++; continue; } // died (or out of view) before this arrived
            Apply(puppet, e, Players.HostSlot, authoritative: false);
        }
    }

    private static float PerStack(float damagePerTick, int stacks, float multiplier)
    {
        if (stacks <= 0 || !(multiplier > 1e-6f)) return 0f;
        float v = damagePerTick / (stacks * multiplier);
        return float.IsFinite(v) ? Damage(v, MaxDamagePerTick) : 0f;
    }

    /// <summary>The stacks of another player, straight into the collections (what ApplyEffects would add, without its
    /// attacker, procs and instant damage, which the applying side already had).</summary>
    private static bool Apply(Entity ent, Entry e, byte origin, bool authoritative)
    {
        try
        {
            var health = ent._health;
            var abn = ent._abnormalStatus;
            if (health == null || health.HasBeenKilled || abn == null || !abn._setUp) { _dead++; return false; }
            if (!TryForeignIndices(out ushort src, out ushort abnIdx)) { _noIndex++; return false; }
            Entity applier = ent;
            if (authoritative)
            {
                var proxy = RemoteProxy.ProxyOf(origin);
                if (proxy != null) applier = proxy;
            }
            ushort applierId = applier.Id;
            if ((e.Mask & (MBurn | MBleed)) != 0) ForeignDots.Add(abn.Pointer);
            if ((e.Mask & MBurn) != 0 && e.BurnN > 0)
            {
                var c = abn.Burn;
                c?.AddCount(e.BurnN, src, abnIdx, SkillTreeId.None, PerStack(e.BurnD, e.BurnN, c._damagePerTickMultiplier),
                    false, e.BurnChance, 0f);
            }
            if ((e.Mask & MBleed) != 0 && e.BleedN > 0)
            {
                var c = abn.Bleed;
                c?.AddCount(e.BleedN, src, abnIdx, SkillTreeId.None, PerStack(e.BleedD, e.BleedN, c._damagePerTickMultiplier), false);
            }
            if ((e.Mask & MPoison) != 0 && e.PoisonN > 0)
            {
                var c = abn.Poison;
                c?.AddCount(e.PoisonN, applierId, src, abnIdx, SkillTreeId.None,
                    PerStack(e.PoisonD, e.PoisonN, c._damagePerTickMultiplier), false, e.PoisonChance, e.PoisonExtra);
            }
            if ((e.Mask & MDoom) != 0 && e.DoomN > 0)
            {
                var list = abn.Dooms;
                if (list != null)
                {
                    int n = Math.Min(e.DoomN, ushort.MaxValue);
                    // The game's own constructor (its fields are readonly): applier id, AbnormalStatusId and extra-info bits.
                    list.Add(new DoomStatus((ushort)n, applier, src, abnIdx, SkillTreeId.None, e.DoomD / n, false, e.DoomMods));
                    if (e.DoomLeft > 0f) abn.RemainingDoomDuration = e.DoomLeft; // a new doom restarts the timer
                }
            }
            if ((e.Mask & MBrittle) != 0 && e.BrittleN > 0)
                abn.Brittle?.AddCountAndDamage(e.BrittleN, e.BrittleD / e.BrittleN);
            if ((e.Mask & MWound) != 0 && e.WoundLeft > 0f)
            {
                var wound = abn.Wound;
                float end = Global.ScaledTime + e.WoundLeft;
                if (end > wound.EndTime) { wound.EndTime = end; abn.Wound = wound; }
            }
            for (int k = 0; k < CountKinds; k++)
            {
                if ((e.Mask & (1u << (CountShift + k))) == 0 || e.Counts[k] <= 0) continue;
                CountCollection(abn, k)?.AddCount(e.Counts[k]);
            }
            if (authoritative && (e.Mask & MTimers) != 0)
            {
                if ((e.Mask & MBurn) != 0 && e.TBurn > 0f) abn.EffectiveBurnDamageTimer = e.TBurn;
                if ((e.Mask & MBleed) != 0 && e.TBleed > 0f) abn.EffectiveBleedDamageTimer = e.TBleed;
                if ((e.Mask & MPoison) != 0 && e.TPoison > 0f) abn.EffectivePoisonDamageTimer = e.TPoison;
            }
            _applied++;
            if (_described < 8) { _described++; Plugin.StaticLog.LogInfo($"[SoulstoneCoop][statuses] #{e.NetId} got from slot {origin}: {Describe(e)}."); }
            return true;
        }
        catch (Exception ex)
        {
            _errors++;
            if (_errors <= 5) Plugin.StaticLog.LogError($"[SoulstoneCoop][statuses] Applying statuses to #{e.NetId}: {ex}");
            return false;
        }
    }

    private static int _abnIdx = -1;

    /// <summary>Indices for another player's stacks (see ForeignSkillIndex). The abnormal entry is registered with the
    /// game's own AbnormalRegistry.AddAbnormal, and again if the registry was cleared since.</summary>
    private static bool TryForeignIndices(out ushort src, out ushort abnIdx)
    {
        src = ForeignSkillIndex;
        abnIdx = 0;
        var skills = Skill.IndexToName;
        if (skills == null || skills.Count <= ForeignSkillIndex) return false; // no skill set up yet: index 0 isn't there
        var hashes = AbnormalRegistry.IndexToHash;
        if (hashes == null) return false;
        if (_abnIdx < 0 || _abnIdx >= hashes.Count || hashes[_abnIdx] != ForeignAbnormalHash)
        {
            _abnIdx = -1;
            for (int i = 0; i < hashes.Count; i++)
                if (hashes[i] == ForeignAbnormalHash) { _abnIdx = i; break; }
            if (_abnIdx < 0)
            {
                _abnIdx = AbnormalRegistry.AddAbnormal(ForeignAbnormalName, ForeignAbnormalHash);
                Plugin.StaticLog.LogInfo($"[SoulstoneCoop][statuses] Registered the partner-status entry: abnormal index {_abnIdx} of {hashes.Count}.");
            }
        }
        // 7 bits in AbnormalStatusId; past that (never seen) fall back to 0, which no stats lookup follows.
        abnIdx = _abnIdx is > 0 and <= 0x7F ? (ushort)_abnIdx : (ushort)0;
        return true;
    }

    /// <summary>Components that got another player's burn or bleed (their overkill log on death is skipped).</summary>
    private static readonly HashSet<IntPtr> ForeignDots = new();
    private static readonly List<IntPtr> OverkillSeen = new();

    /// <summary>LogBleedOverkillDamage / LogBurnOverkillDamage prefix: skip them on an enemy that holds another player's
    /// burn or bleed. They log, per source, the damage the DoTs still had left when the enemy died into the local
    /// player's end-of-run stats, without checking logStats: another player's stacks would count as ours. Only that
    /// overkill stat of that enemy is lost.</summary>
    internal static bool SkipOverkillLog(AbnormalStatusComponent c)
    {
        if (c == null || ForeignDots.Count == 0 || !ForeignDots.Contains(c.Pointer)) return false;
        OverkillSeen.Add(c.Pointer); // both logs run in the same ChangeEntityHealth: forgotten at the next Tick
        _overkillSkipped++;
        return true;
    }

    /// <summary>The first few entries of each session, for the log: which statuses travel and how much.</summary>
    private static string Describe(Entry e)
    {
        var sb = new System.Text.StringBuilder();
        void Part(string s) { if (sb.Length > 0) sb.Append(", "); sb.Append(s); }
        if ((e.Mask & MBurn) != 0) Part($"burn {e.BurnN} ({e.BurnD:F1}/tick)");
        if ((e.Mask & MBleed) != 0) Part($"bleed {e.BleedN} ({e.BleedD:F1}/tick)");
        if ((e.Mask & MPoison) != 0) Part($"poison {e.PoisonN} ({e.PoisonD:F1}/tick)");
        if ((e.Mask & MDoom) != 0) Part($"doom {e.DoomN} ({e.DoomD:F0}, {e.DoomLeft:F1} s)");
        if ((e.Mask & MBrittle) != 0) Part($"brittle {e.BrittleN} (+{e.BrittleD:F1})");
        if ((e.Mask & MWound) != 0) Part($"wound {e.WoundLeft:F1} s");
        for (int k = 0; k < CountKinds; k++)
            if ((e.Mask & (1u << (CountShift + k))) != 0) Part($"{CountFields[k].ToLowerInvariant()} {e.Counts[k]}");
        return sb.Length > 0 ? sb.ToString() : "nothing";
    }

    private static AbnormalCountCollection? CountCollection(AbnormalStatusComponent abn, int k) => k switch
    {
        0 => abn.Shattered,
        1 => abn.Slow,
        2 => abn.Fragility,
        3 => abn.Weakness,
        4 => abn.Dazed,
        5 => abn.Disoriented,
        6 => abn.Distracted,
        7 => abn.Exposed,
        8 => abn.Debilitated,
        9 => abn.Crippled,
        10 => abn.Disarray,
        11 => abn.Condemned,
        _ => null,
    };

    // ---------------- tick / telemetry ----------------

    private static float _flushTimer, _telemetryTimer;
    private static int _captured, _sentEntries, _packets, _sentBytes, _recvEntries, _applied, _unknown, _dead, _spreadSkipped;
    private static int _farSkipped, _visualTicks, _tickSkipped, _errors, _depthLeaks, _described, _noIndex, _overkillSkipped;
    private static int _rejected; // received entries with a non-finite number

    internal static void CountVisualTick() => _visualTicks++;

    internal static void CountError(Exception ex, string where)
    {
        _errors++;
        if (_errors <= 5) Plugin.StaticLog.LogError($"[SoulstoneCoop][statuses] {where}: {ex}");
    }

    public static void Tick(float unscaledDeltaTime)
    {
        if (_depth != 0)
        {
            // Never inside ApplyEffects here (the mod's Update): a snapshot left over means a missed finalizer.
            _depthLeaks++;
            _depth = 0;
        }
        if (OverkillSeen.Count > 0)
        {
            foreach (var p in OverkillSeen) ForeignDots.Remove(p);
            OverkillSeen.Clear();
        }
        if (NetworkManager.Role == NetRole.None)
        {
            if (Pending.Count > 0) ClearPending();
            ForeignDots.Clear();
            return;
        }
        if (!_resolveTried) Resolve();
        if (!_ok) return;
        try
        {
            if (!GameManagerUtil.HasGameManager)
            {
                ClearPending(); // between runs: those enemies are gone
                ForeignDots.Clear();
                _described = 0;
            }
            _flushTimer += unscaledDeltaTime;
            if (_flushTimer >= FlushInterval)
            {
                _flushTimer = 0f;
                Flush();
            }
        }
        catch (Exception ex)
        {
            ClearPending();
            CountError(ex, "Tick");
        }

        _telemetryTimer += unscaledDeltaTime;
        if (_telemetryTimer < TelemetryInterval) return;
        _telemetryTimer = 0f;
        if (_captured + _sentEntries + _recvEntries + _spreadSkipped + _visualTicks + _tickSkipped + _errors + _depthLeaks + _noIndex + _overkillSkipped > 0)
            Plugin.StaticLog.LogInfo(
                $"[SoulstoneCoop][statuses] {NetworkManager.Role}: captured={_captured} sentEntries={_sentEntries} packets={_packets} " +
                $"kB={_sentBytes / 1024f:F1} recv={_recvEntries} applied={_applied} unknown={_unknown} dead={_dead} farSkipped={_farSkipped} " +
                $"spreadSkipped={_spreadSkipped} visualTicks={_visualTicks} tickSkipped={_tickSkipped} overkillSkipped={_overkillSkipped} " +
                $"noIndex={_noIndex} rejected={_rejected} errors={_errors} depthLeaks={_depthLeaks}");
        _captured = _sentEntries = _packets = _sentBytes = _recvEntries = _applied = _unknown = _dead = _spreadSkipped = 0;
        _farSkipped = _visualTicks = _tickSkipped = _depthLeaks = _noIndex = _overkillSkipped = _rejected = 0;
    }
}

// ---------------- Harmony patches ----------------

/// <summary>Both sides: what each status application on an enemy of ours adds (EnemyStatusSync). Same trampoline-safe
/// entry point as the 4C/4D blocks and the proxy status capture. Runs last, so a block that skips the original is seen
/// first (the difference is then 0); the finalizer always pops the snapshot.</summary>
[HarmonyPatch(typeof(AbnormalStatusComponent), nameof(AbnormalStatusComponent.ApplyEffects))]
public static class EnemyStatusCapturePatch
{
    [HarmonyPrefix]
    [HarmonyPriority(Priority.Last)]
    public static bool Prefix(AbnormalStatusComponent __instance, bool ignoreWounds, bool ignoreSynergies, out int __state)
    {
        __state = 0;
        try { return EnemyStatusSync.BeforeApply(__instance, ignoreWounds, ignoreSynergies, ref __state); }
        catch (Exception ex)
        {
            EnemyStatusSync.CountError(ex, "capture");
            return true;
        }
    }

    [HarmonyFinalizer]
    public static void Finalizer(int __state)
    {
        try { EnemyStatusSync.AfterApply(__state); }
        catch (Exception ex) { EnemyStatusSync.CountError(ex, "emit"); }
    }
}

/// <summary>Both sides: the overkill stats log on death, skipped on an enemy holding another player's burn
/// (EnemyStatusSync.SkipOverkillLog). Instance, no arguments: trampoline-safe.</summary>
[HarmonyPatch(typeof(AbnormalStatusComponent), nameof(AbnormalStatusComponent.LogBurnOverkillDamage))]
public static class EnemyStatusBurnOverkillPatch
{
    [HarmonyPrefix]
    public static bool Prefix(AbnormalStatusComponent __instance)
    {
        try { return !EnemyStatusSync.SkipOverkillLog(__instance); }
        catch (Exception ex)
        {
            EnemyStatusSync.CountError(ex, "burn overkill");
            return true;
        }
    }
}

/// <summary>Same for bleed (LogBleedOverkillDamage).</summary>
[HarmonyPatch(typeof(AbnormalStatusComponent), nameof(AbnormalStatusComponent.LogBleedOverkillDamage))]
public static class EnemyStatusBleedOverkillPatch
{
    [HarmonyPrefix]
    public static bool Prefix(AbnormalStatusComponent __instance)
    {
        try { return !EnemyStatusSync.SkipOverkillLog(__instance); }
        catch (Exception ex)
        {
            EnemyStatusSync.CountError(ex, "bleed overkill");
            return true;
        }
    }
}

/// <summary>Client: flags the DoT ticks (and Doom bursts) of AbnormalStatusComponent.UpdateAll, so the ones on puppets
/// stay visual (the host deals them). Static, parameterless: trampoline-safe.</summary>
[HarmonyPatch(typeof(AbnormalStatusComponent), nameof(AbnormalStatusComponent.UpdateAll))]
public static class EnemyStatusTickFlagPatch
{
    [HarmonyPrefix]
    public static void Prefix() => EnemyStatusSync.InStatusTick = true;

    [HarmonyFinalizer]
    public static void Finalizer() => EnemyStatusSync.InStatusTick = false;
}
