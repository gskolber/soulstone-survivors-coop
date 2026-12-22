using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using SoulstoneCoop.Net;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace SoulstoneCoop.Loot;

/// <summary>
/// Phase 4B: XP and loot for the client. Every enemy dies on the host, so LootUtil.ProcessLoot only runs there.
/// The host sends each ProcessLoot call's arguments (LootDrop = 16) and the client runs the same call locally:
/// XP orbs, prestige, soulstones, item rolls and power-ups appear in its own world, with its own runes/stats
/// multipliers, and its player collects them (XpDropper and the collectables use PlayerEntities[0] = local).
/// ProcessLoot already hands items/prestige/minor soulstones to every Players-team entity, so "each player gets
/// their own" is the game's native N-player behaviour. See docs/fase4b-investigacao.md.
/// XP is the exception (team XP): each drop's orbs exist in ONE world - the nearest living player's - and every
/// AddExperience of the local player is shared with the partner (XpShare = 17). See docs/fase4b-notas.md.
/// Items (weapon materials, issue #11) are replayed in a call of their own, with our own award when the game's call
/// can't be used for a drop. See docs/materiais-notas.md.
/// </summary>
public static class LootSync
{
    private const float TelemetryInterval = 5f;
    private const int MaxReplaysPerFrame = 32;

    /// <summary>Client: set while we run a ProcessLoot received from the host.</summary>
    internal static bool ReplayingNetworkLoot;

    /// <summary>Host: set during SoulstoneItem.OnCollect. Its RunBreakdown step 0 runs synchronously inside and
    /// spawns minerals from the COLLECTOR's rune - personal loot, the client gets its own from its own copy.</summary>
    internal static bool InPersonalLoot;

    private struct ItemMsg { public int Id; public float Chance; public int Min, Max; }
    private struct PowerUpMsg { public int Level; public int Source; public bool Lock, Banish; }

    private sealed class LootMsg
    {
        public ushort NetId;
        public Vector3 Pos;
        public int Xp;
        public float Prestige;
        public bool Instant;
        public int Interval;
        public int[]? Currencies; // minor, corrupted, vile, wicked, hateful, rogue
        public readonly List<ItemMsg> Items = new();
        public readonly List<PowerUpMsg> PowerUps = new();
    }

    private static readonly List<LootMsg> Pending = new();
    private static bool _itemListBroken;

    // Issue #11, client: this run's item drops (logged and reset at the game's InventoryComponent.SaveToProfile).
    private static int _runItemDrops, _runBuiltItems, _runNativeDrops, _runNativeMissed, _runFallbackDrops, _runUnknownItems, _runAwardErrors;
    private static readonly Dictionary<int, float> RunAwarded = new();
    private static int _nativeMissedLogged;
    // Telemetry window
    private static float _telemetryTimer;
    private static int _sent, _sentBytes, _sentItems, _sentPowerUps, _skippedPersonal, _captureErrors;
    private static long _sentXp;
    private static int _recv, _replayed, _replayErrors, _builtItems, _itemFallbacks, _dropped;
    private static long _recvXp;
    private static int _blockedPuppetLoot, _blockedPortal;

    // ---------------- host: capture ----------------

    /// <summary>ProcessLoot prefix on the host. Layout: type u8 | netId u16 | pos 3*f32 | xpOwner u8 (phase 9) | xp i32 | prestige f32 |
    /// flags u8 (1 instant, 2 currencies) | interval i32 | [6 * i32] | nItems u8 * (id i32, chance f32, min i32,
    /// max i32) | nPowerUps u8 * (level i32, source i32, flags u8).</summary>
    internal static void CaptureOnHost(ref int experience, float prestige, PlayerProfileCurrencies? currencies,
        Il2CppList.List<ItemDropRuntimeData>? possibleItems, Il2CppList.List<PowerUpRequest>? powerUps,
        Vector3 sourcePosition, bool instant, int experienceInterval)
    {
        if (!NetworkManager.HasPeer) return;
        if (InPersonalLoot) { _skippedPersonal++; return; }

        // Team XP: each orb exists in ONE world only - the nearest living player's - and whoever collects it
        // shares the amount (XpShare). Client's: the host drops nothing and sends the XP; host's: sends 0.
        int sendXp = 0;
        byte xpOwner = Net.Players.HostSlot;
        if (experience > 0)
        {
            xpOwner = OwnerOfXp(sourcePosition);
            if (xpOwner != Net.Players.HostSlot)
            {
                sendXp = experience;
                experience = 0;
                _xpToClient += sendXp;
                _dropsToClient++;
            }
            else { _xpKeptHost += experience; _dropsKept++; }
        }

        int[]? cur = null;
        if (currencies != null)
        {
            cur = new[]
            {
                currencies.MinorSoulstones, currencies.CorruptedSoulstones, currencies.VileSoulstones,
                currencies.WickedSoulstones, currencies.HatefulSoulstones, currencies.RogueSoulstones,
            };
            bool any = false;
            foreach (int c in cur) if (c > 0) { any = true; break; }
            if (!any) cur = null;
        }

        var items = new List<ItemMsg>();
        if (possibleItems != null)
        {
            try
            {
                int n = Math.Min(possibleItems.Count, 255);
                for (int i = 0; i < n; i++)
                {
                    var d = possibleItems[i];
                    var def = d.ItemDefinition;
                    if (def == null) continue;
                    items.Add(new ItemMsg { Id = (int)def.ItemId, Chance = d.Chance, Min = d.QuantityMin, Max = d.QuantityMax });
                }
            }
            catch (Exception ex)
            {
                if (_captureErrors++ == 0) Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] Reading possibleItems: {ex.Message}");
                items.Clear();
            }
        }

        var pus = new List<PowerUpMsg>();
        if (powerUps != null)
        {
            int n = Math.Min(powerUps.Count, 255);
            for (int i = 0; i < n; i++)
            {
                var r = powerUps[i];
                pus.Add(new PowerUpMsg { Level = r.PlayerLevel, Source = (int)r.SpecialSource, Lock = r.CanBeLocked, Banish = r.CanBeBanished });
            }
        }

        if (sendXp <= 0 && prestige <= 0f && cur == null && items.Count == 0 && pus.Count == 0) return;

        ushort netId = Enemies.HostEnemySync.FindKilledAt(sourcePosition);

        var w = new NetDataWriter();
        w.Put((byte)PacketType.LootDrop);
        w.Put(netId);
        w.Put(sourcePosition.x); w.Put(sourcePosition.y); w.Put(sourcePosition.z);
        w.Put(xpOwner); // phase 9: only that client drops the XP orb (team XP: whoever collects it shares it)
        w.Put(sendXp);
        w.Put(prestige);
        w.Put((byte)((instant ? 1 : 0) | (cur != null ? 2 : 0)));
        w.Put(experienceInterval);
        if (cur != null) foreach (int c in cur) w.Put(c);
        w.Put((byte)items.Count);
        foreach (var it in items) { w.Put(it.Id); w.Put(it.Chance); w.Put(it.Min); w.Put(it.Max); }
        w.Put((byte)pus.Count);
        foreach (var p in pus) { w.Put(p.Level); w.Put(p.Source); w.Put((byte)((p.Lock ? 1 : 0) | (p.Banish ? 2 : 0))); }

        // Same channel as EnemyDied: ProcessLoot runs inside the death, Died is sent later by the polling tick,
        // so the loot of an enemy always arrives before its death.
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
        _sent++;
        _sentBytes += w.Length;
        _sentXp += sendXp;
        _sentItems += items.Count;
        _sentPowerUps += pus.Count;
    }

    /// <summary>Nearest living player owns the orb (phase 9: the host or any living client). Nobody alive = the host's.</summary>
    private static byte OwnerOfXp(Vector3 pos)
    {
        byte best = Net.Players.HostSlot;
        float bestD = float.MaxValue;
        var host = GameState.LocalPlayerEntity;
        bool hostUp = host != null && !(host._health != null && host._health.HasBeenKilled) && !Life.CoopLife.LocalDowned;
        if (hostUp) bestD = (host!.transform.position - pos).sqrMagnitude;
        foreach (var slot in Net.Players.Others)
        {
            if (!Enemies.RemoteProxy.IsAlive(slot) || !Enemies.RemoteProxy.TryGetPosition(slot, out var p, out _)) continue;
            float d = (p - pos).sqrMagnitude;
            if (d < bestD) { bestD = d; best = slot; }
        }
        return best;
    }

    // ---------------- both: shared XP ----------------

    private const float ShareFlushInterval = 0.1f;

    /// <summary>Set while we add the partner's collected XP, so it isn't echoed back.</summary>
    internal static bool ApplyingSharedXp;

    private static float _shareOut, _shareIn, _shareFlushTimer;
    private static int _sharePackets, _shareRecvPackets;
    private static double _shareSentSum, _shareRecvSum;
    private static long _xpToClient, _xpKeptHost;
    private static int _dropsToClient, _dropsKept;
    private static double _shareAppliedSum, _shareDiscardedSum;

    /// <summary>ExperienceComponent.AddExperience prefix (the single funnel of XP collection: orbs in both XpDropper
    /// modes, ExperienceProjectile). Raw amount, before the collector's XP stat: the partner applies its own.
    /// Returns false (skip the original) for XP our own DOWNED player picks up (phase 4A): it still goes to the
    /// partner, and is held for us like the partner's shared XP (applied on revive, no echo).
    /// 1.11.0: the amount the game multiplies by our own XP multiplier is scaled so that we gain raw x the TEAM's
    /// multiplier instead (the average of every player's: TeamXpScale), the partner's shared XP included.</summary>
    internal static bool OnLocalAddExperience(ExperienceComponent comp, ref float amount)
    {
        _measuring = IntPtr.Zero;
        if (amount <= 0f || !NetworkManager.HasPeer) return true;
        var local = GameState.LocalPlayerEntity;
        if (local == null || comp.Entity == null || comp.Entity.Pointer != local.Pointer) return true;
        if (!ApplyingSharedXp)
        {
            _shareOut += amount;
            if (Life.CoopLife.LocalDowned)
            {
                _shareIn += amount;
                _ownHeldWhileDown += amount;
                return false;
            }
        }
        float k = TeamXpScale(comp);
        if (k > 0f && Mathf.Abs(k - 1f) > 0.0001f)
        {
            amount *= k;
            _scaledCalls++;
        }
        _measuring = comp.Pointer;
        _measuredAmount = amount;
        _toAddBefore = comp._experienceToAdd;
        return true;
    }

    // ---------------- both: 1.11.0 team XP bonus ----------------

    /// <summary>[Coop] SharedXpBonus (the host's value counts).</summary>
    internal static BepInEx.Configuration.ConfigEntry<bool> SharedXpBonus = null!;

    internal static void Bind(BepInEx.Configuration.ConfigFile cfg)
    {
        SharedXpBonus = cfg.Bind("Coop", "SharedXpBonus", true,
            "Team XP: every player gains the same XP from every orb anyone picks up. The XP upgrades of all the players in the " +
            "run are shared out: each player's XP multiplier counts for 1/players, so everyone gains with the average of them. " +
            "The host's value counts. Off = each player gains with their own XP upgrades (1.10).");
    }

    private static readonly float[] TeamMult = new float[Players.MaxSlots]; // each partner's multiplier, 0 = unknown
    private static float _runeFactor = 1f;     // measured: what the stats don't tell (the XP-for-damage rune)
    private static IntPtr _measuring;
    private static float _measuredAmount, _toAddBefore;
    private static bool? _hostShared;          // client: the host's SharedXpBonus
    private static float _bonusTimer, _bonusSent = -1f, _bonusSentAt;
    private static int _scaledCalls;
    private static int _teamLogged;

    private static bool SharedBonusOn =>
        NetworkManager.Role == NetRole.Client && _hostShared.HasValue ? _hostShared.Value : SharedXpBonus == null || SharedXpBonus.Value;

    /// <summary>The game's own multiplier of AddExperience (0x6CDEB0): Stats.ExperienceModifier x
    /// MultiplicativeStats.ExperienceModifier x HiddenExperienceMultiplier (x the XP-for-damage rune, measured).</summary>
    private static float StatsXpMultiplier(ExperienceComponent comp)
    {
        var sref = comp.Stats;
        if (sref == null || !sref.HasReference) return 0f;
        var sc = sref.Reference;
        if (sc == null) return 0f;
        float a = sc.Stats != null ? sc.Stats.ExperienceModifier : 1f;
        float b = sc.MultiplicativeStats != null ? sc.MultiplicativeStats.ExperienceModifier : 1f;
        return a * b * comp.HiddenExperienceMultiplier;
    }

    private static float MyXpMultiplier(ExperienceComponent comp) => StatsXpMultiplier(comp) * _runeFactor;

    /// <summary>What our AddExperience amount is multiplied by so that we gain raw x the team's multiplier: the average
    /// of ours and every partner's in the run (their XpBonus), divided by ours. 1 = nothing to change.</summary>
    private static float TeamXpScale(ExperienceComponent comp)
    {
        if (!SharedBonusOn) return 1f;
        float mine = MyXpMultiplier(comp);
        if (mine <= 0.0001f || !float.IsFinite(mine)) return 1f;
        float sum = mine;
        int n = 1;
        foreach (var s in Players.Others)
        {
            if (!Lobby.CoopSession.InRun(s)) continue;
            float m = TeamMult[s];
            if (m <= 0f) continue;
            sum += m;
            n++;
        }
        if (n == 1) return 1f;
        float team = sum / n;
        int sig = Mathf.RoundToInt(team * 1000f) * 7919 + Mathf.RoundToInt(mine * 1000f) * 31 + n;
        if (sig != _teamLogged)
        {
            _teamLogged = sig;
            var parts = string.Join(", ", Players.Others.Where(s => Lobby.CoopSession.InRun(s) && TeamMult[s] > 0f)
                .Select(s => $"{Lobby.CoopSession.NameOf(s)} x{TeamMult[s]:F2}"));
            Plugin.StaticLog.LogInfo($"[SoulstoneCoop][loot] Team XP bonus: me x{mine:F2}, {parts} -> x{team:F2} for everyone (sum / {n} players).");
        }
        return team / mine;
    }

    /// <summary>1.11.0, the XP multiplier HUD (Ui.TeamXpHud): the multiplier everyone gains with now (the average of
    /// ours and every partner's in the run), ours, and how many players it counts. False = no shared multiplier now
    /// (no partner in the run, the host's SharedXpBonus off, or our multiplier not known yet).</summary>
    internal static bool TryGetTeamXp(out float team, out float mine, out int players)
    {
        team = mine = 0f;
        players = 0;
        if (!NetworkManager.HasPeer || !SharedBonusOn) return false;
        var local = GameState.LocalPlayerEntity;
        var xp = local != null ? local._experience : null;
        if (xp == null) return false;
        mine = MyXpMultiplier(xp);
        if (mine <= 0.0001f || !float.IsFinite(mine)) return false;
        float sum = mine;
        players = 1;
        foreach (var s in Players.Others)
        {
            if (!Lobby.CoopSession.InRun(s)) continue;
            float m = TeamMult[s];
            if (m <= 0f) continue;
            sum += m;
            players++;
        }
        if (players < 2) return false;
        team = sum / players;
        return true;
    }

    /// <summary>AddExperience postfix: what the game really added for the amount we passed (the rune part).</summary>
    internal static void AfterAddExperience(ExperienceComponent comp)
    {
        if (_measuring == IntPtr.Zero || comp == null || comp.Pointer != _measuring) return;
        _measuring = IntPtr.Zero;
        float added = comp._experienceToAdd - _toAddBefore;
        float stats = StatsXpMultiplier(comp);
        if (_measuredAmount <= 0f || added <= 0f || stats <= 0f) return;
        float rune = Mathf.Clamp(added / _measuredAmount / stats, 0.01f, 10f);
        if (Mathf.Abs(rune - _runeFactor) > 0.001f)
        {
            Plugin.StaticLog.LogInfo($"[SoulstoneCoop][loot] Our XP multiplier: stats x{stats:F3}, other factors x{rune:F3} (was x{_runeFactor:F3}).");
            _runeFactor = rune;
        }
    }

    /// <summary>Our multiplier to the others, on change (2 Hz check) and every 5 s in a run.</summary>
    private static void BonusTick(float dt)
    {
        _bonusTimer += dt;
        if (_bonusTimer < 0.5f) return;
        _bonusTimer = 0f;
        if (!NetworkManager.HasPeer || !Lobby.CoopSession.LocalInRun) { _bonusSent = -1f; return; }
        var local = GameState.LocalPlayerEntity;
        var xp = local != null ? local._experience : null;
        if (xp == null) return;
        float mine = MyXpMultiplier(xp);
        if (mine <= 0f || !float.IsFinite(mine)) return;
        if (Mathf.Abs(mine - _bonusSent) < 0.002f && Time.unscaledTime - _bonusSentAt < 5f) return;
        _bonusSent = mine;
        _bonusSentAt = Time.unscaledTime;
        var w = new NetDataWriter();
        w.Put((byte)PacketType.XpBonus);
        w.Put(mine);
        w.Put((byte)(SharedXpBonus == null || SharedXpBonus.Value ? 1 : 0));
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>A partner's XP multiplier above this is taken as this (a bad or hostile packet would otherwise
    /// multiply everyone's XP through the team average).</summary>
    private const float MaxPartnerXpMultiplier = 10f;

    /// <summary>Layout: type u8 | multiplier f32 | flags u8 (1 = the sender's SharedXpBonus on).</summary>
    public static void OnXpBonus(NetDataReader r)
    {
        float m = r.GetFloat();
        byte flags = r.GetByte();
        byte from = PacketRouter.From;
        if (from >= Players.MaxSlots || !float.IsFinite(m) || m < 0f) return;
        TeamMult[from] = Math.Min(m, MaxPartnerXpMultiplier);
        if (from == Players.HostSlot && NetworkManager.Role == NetRole.Client)
        {
            bool on = (flags & 1) != 0;
            if (_hostShared != on) Plugin.StaticLog.LogInfo($"[SoulstoneCoop][loot] The host's shared XP bonus is {(on ? "on" : "off")}.");
            _hostShared = on;
        }
    }

    private static double _ownHeldWhileDown;

    private static void FlushShare(float unscaledDeltaTime)
    {
        _shareFlushTimer += unscaledDeltaTime;
        if (_shareFlushTimer < ShareFlushInterval) return;
        _shareFlushTimer = 0f;
        if (_shareOut <= 0f) return;
        if (!NetworkManager.HasPeer) { _shareOut = 0f; return; }
        var w = new NetDataWriter();
        w.Put((byte)PacketType.XpShare);
        w.Put(_shareOut);
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
        _sharePackets++;
        _shareSentSum += _shareOut;
        _shareOut = 0f;
    }

    /// <summary>Layout: type u8 | amount f32 (raw XP the partner collected since the last packet).</summary>
    public static void OnXpShare(NetDataReader r)
    {
        float amount = r.GetFloat();
        if (amount <= 0f) return;
        _shareRecvPackets++;
        _shareRecvSum += amount;
        _shareIn += amount;
        ApplyShareIn();
    }

    private static void ApplyShareIn()
    {
        if (_shareIn <= 0f) return;
        if (!GameManagerUtil.HasGameManager) { _shareDiscardedSum += _shareIn; _shareIn = 0f; return; } // run over
        var local = GameState.LocalPlayerEntity;
        var xp = local != null ? local._experience : null;
        if (xp == null) return; // keep it until our player is up
        // Never on a dead (or, later, downed) player: AddExperience can open the level-up popup, which pins
        // LevelUpTime at 0 and freezes both games through the synchronized pause. Held until it revives.
        if ((local!._health != null && local._health.HasBeenKilled) || Life.CoopLife.LocalDowned) return;
        float amount = _shareIn;
        _shareIn = 0f;
        try
        {
            ApplyingSharedXp = true;
            xp.AddExperience(amount);
            _shareAppliedSum += amount;
        }
        catch (Exception ex)
        {
            Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] Applying shared XP {amount:F0}: {ex.Message}");
        }
        finally
        {
            ApplyingSharedXp = false;
        }
    }

    // ---------------- client: replay ----------------

    public static void OnLootDrop(NetDataReader r)
    {
        var m = new LootMsg
        {
            NetId = r.GetUShort(),
            Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
        };
        byte xpOwner = r.GetByte();
        int xp = r.GetInt();
        m.Xp = xpOwner == Net.Players.MySlot ? xp : 0; // phase 9: the orb exists in its owner's world only
        m.Prestige = r.GetFloat();
        byte flags = r.GetByte();
        m.Instant = (flags & 1) != 0;
        m.Interval = r.GetInt();
        if ((flags & 2) != 0)
        {
            m.Currencies = new int[6];
            for (int i = 0; i < 6; i++) m.Currencies[i] = r.GetInt();
        }
        int ni = r.GetByte();
        for (int i = 0; i < ni; i++)
            m.Items.Add(new ItemMsg { Id = r.GetInt(), Chance = r.GetFloat(), Min = r.GetInt(), Max = r.GetInt() });
        int np = r.GetByte();
        for (int i = 0; i < np; i++)
        {
            int level = r.GetInt(), src = r.GetInt();
            byte pf = r.GetByte();
            m.PowerUps.Add(new PowerUpMsg { Level = level, Source = src, Lock = (pf & 1) != 0, Banish = (pf & 2) != 0 });
        }
        if (!CoopRole.IsClientSide) return;

        _recv++;
        _recvXp += Math.Max(0, m.Xp);
        // Replay right away when possible (the puppet's Died comes next).
        if (Ready()) Replay(m);
        else Pending.Add(m);
    }

    private static bool Ready() =>
        GameManagerUtil.HasGameManager && Enemies.ClientPuppets.MatchStarted && GameState.LocalPlayerEntity != null;

    /// <summary>Client: the host's old scene is gone (Lobby.PortalSync, Endless/BossRush portal or Restart): loot
    /// still waiting from it would be replayed in the next scene.</summary>
    internal static void DropPendingFromOldScene()
    {
        if (Pending.Count == 0) return;
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][loot] Dropping {Pending.Count} pending loot replays from the host's old scene.");
        _dropped += Pending.Count;
        Pending.Clear();
    }

    public static void Tick(float unscaledDeltaTime)
    {
        if (CoopRole.IsClientSide && Pending.Count > 0)
        {
            if (!GameManagerUtil.HasGameManager) { _dropped += Pending.Count; Pending.Clear(); }
            else if (Ready())
            {
                int n = 0;
                while (Pending.Count > 0 && n++ < MaxReplaysPerFrame)
                {
                    var m = Pending[0];
                    Pending.RemoveAt(0);
                    Replay(m);
                }
            }
        }

        FlushShare(unscaledDeltaTime);
        ApplyShareIn();
        BonusTick(unscaledDeltaTime); // 1.11.0: team XP bonus

        _telemetryTimer += unscaledDeltaTime;
        if (_telemetryTimer < TelemetryInterval) return;
        _telemetryTimer = 0f;
        LogTelemetry();
    }

    private static void Replay(LootMsg m)
    {
        try
        {
            PlayerProfileCurrencies? cur = null;
            if (m.Currencies != null)
            {
                cur = new PlayerProfileCurrencies
                {
                    MinorSoulstones = m.Currencies[0],
                    CorruptedSoulstones = m.Currencies[1],
                    VileSoulstones = m.Currencies[2],
                    WickedSoulstones = m.Currencies[3],
                    HatefulSoulstones = m.Currencies[4],
                    RogueSoulstones = m.Currencies[5],
                };
            }

            Il2CppList.List<PowerUpRequest>? pus = null;
            if (m.PowerUps.Count > 0)
            {
                pus = new Il2CppList.List<PowerUpRequest>();
                foreach (var p in m.PowerUps)
                    pus.Add(new PowerUpRequest(p.Level, (PowerUpSpecialSource)p.Source, p.Lock, p.Banish));
            }

            // Issue #11: the items go through a call of their own (below), so a failure on either side can't take
            // the other with it.
            if (m.Xp > 0 || m.Prestige > 0f || cur != null || pus != null)
            {
                ReplayingNetworkLoot = true;
                LootUtil.ProcessLoot(m.Xp, m.Prestige, cur!, null!, pus!, m.Pos, m.Instant, m.Interval);
            }
            _replayed++;
        }
        catch (Exception ex)
        {
            if (_replayErrors++ < 5) Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] Replay (netId {m.NetId}, xp {m.Xp}): {ex}");
        }
        finally
        {
            ReplayingNetworkLoot = false;
        }

        if (m.Items.Count > 0) ReplayItems(m);
    }

    // ---------------- client: items (issue #11, weapon materials) ----------------

    /// <summary>The host's item rolls of one drop, for our own player. Normally the game's own ProcessLoot with the
    /// host's list (it rolls and hands the items to every Players-team entity here: ours, with our own runes/stats).
    /// When that list can't be built (ItemDropRuntimeData is a non-blittable struct in the interop) or the game's call
    /// didn't reach our player, we roll and award them ourselves (AwardItemsLocally) INSTEAD - never both for a drop.</summary>
    private static void ReplayItems(LootMsg m)
    {
        _runItemDrops++;
        var items = BuildItems(m);
        if (items == null)
        {
            AwardItemsLocally(m, _itemListBroken ? "list broken" : "no list");
            return;
        }

        bool reached;
        Il2CppList.List<Entity>? q = null;
        try
        {
            // The game clears this scratch list and fills it with the Players team once an item passes its roll. A
            // lone null put in first tells afterwards whether that happened, and the list then says who got the items.
            q = LootUtil._queryList;
            if (q != null) { q.Clear(); q.Add(null!); }
            ReplayingNetworkLoot = true;
            LootUtil.ProcessLoot(0, 0f, null!, items, null!, m.Pos, m.Instant, m.Interval);
            _runNativeDrops++;
            reached = NativeReachedLocalPlayer(q, out string seen);
            if (!reached && _nativeMissedLogged++ < 3)
                Plugin.StaticLog.LogWarning($"[SoulstoneCoop][loot] The game's ProcessLoot handed this drop's items to [{seen}], not to our player: awarding them ourselves.");
        }
        catch (Exception ex)
        {
            // Possibly part-way through the items: nothing more for this drop (no double award), the next ones go
            // through our own award.
            _itemListBroken = true;
            _runAwardErrors++;
            Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] ProcessLoot with the host's item list (netId {m.NetId}) failed; our own award from now on: {ex}");
            return;
        }
        finally
        {
            ReplayingNetworkLoot = false;
            try { if (q != null && q.Count == 1 && q[0] == null) q.Clear(); } catch { /* scratch list, cleared by its next user anyway */ }
        }
        if (!reached)
        {
            _runNativeMissed++;
            AwardItemsLocally(m, "game's call missed our player");
        }
    }

    /// <summary>After an items-only ProcessLoot: false = an item passed its roll but our player wasn't among the
    /// entities the game handed it to (nothing of it reached us).</summary>
    private static bool NativeReachedLocalPlayer(Il2CppList.List<Entity>? q, out string seen)
    {
        seen = "nobody";
        if (q == null || (q.Count == 1 && q[0] == null)) return true; // no item passed its roll: nothing for anyone
        var local = GameState.LocalPlayerEntity;
        var names = new List<string>();
        for (int i = 0; i < q.Count; i++)
        {
            var e = q[i];
            if (e == null) continue;
            if (local != null && e.Pointer == local.Pointer) return true;
            names.Add(e.gameObject.name);
        }
        if (names.Count > 0) seen = string.Join(", ", names);
        return false;
    }

    /// <summary>Items by ItemId (same build, same ItemCollectionSO). ItemDropRuntimeData is a non-blittable struct
    /// in the interop: the list is read back (what the game will read) before use; if building or reading it back
    /// fails once, every later drop goes through our own award. Null = no usable list for this drop.</summary>
    private static Il2CppList.List<ItemDropRuntimeData>? BuildItems(LootMsg m)
    {
        if (_itemListBroken) { _itemFallbacks++; return null; }
        try
        {
            var collection = Global.ItemCollection;
            var list = new Il2CppList.List<ItemDropRuntimeData>();
            var expected = new List<ItemMsg>();
            foreach (var it in m.Items)
            {
                var def = collection != null ? collection.GetItemDefinitionById((ItemId)it.Id) : null;
                if (def == null) continue;
                var d = new ItemDropRuntimeData
                {
                    ItemDefinition = def,
                    Chance = it.Chance,
                    QuantityMin = it.Min,
                    QuantityMax = it.Max,
                };
                list.Add(d);
                expected.Add(it);
            }
            if (list.Count != expected.Count) throw new InvalidOperationException($"list has {list.Count} entries, {expected.Count} added");
            for (int i = 0; i < expected.Count; i++)
            {
                var back = list[i];
                var def = back.ItemDefinition;
                var want = expected[i];
                if (def == null || (int)def.ItemId != want.Id || back.QuantityMin != want.Min || back.QuantityMax != want.Max
                    || Mathf.Abs(back.Chance - want.Chance) > 1e-6f)
                    throw new InvalidOperationException($"entry {i} reads back as ({(def != null ? def.ItemId.ToString() : "null")}, {back.Chance}, {back.QuantityMin}-{back.QuantityMax}), " +
                                                        $"written ({(ItemId)want.Id}, {want.Chance}, {want.Min}-{want.Max})");
            }
            if (list.Count == 0) { _itemFallbacks++; return null; } // unknown ids: our award skips them too
            _builtItems += list.Count;
            _runBuiltItems += list.Count;
            return list;
        }
        catch (Exception ex)
        {
            _itemListBroken = true;
            _itemFallbacks++;
            Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] Building List<ItemDropRuntimeData> failed; awarding items ourselves from now on: {ex}");
            return null;
        }
    }

    /// <summary>LootUtil.ProcessLoot's item part (0x6FA180) for our own player only: each item rolled as the game
    /// does (Chance against RandomUtils.Range(0, 1), quantity RandomUtils.Range(min, max) with max exclusive), times
    /// the affix mineral bonus and our own (1 + Runes.ExtraMaterialsPercentage) x (1 + Mineral/LootModifier), then
    /// handed over the game's own way: one ItemProjectile per unit (non-instant drops, collected by
    /// ItemProjectile.DoOnReachedTarget) or LootUtil.AddItemToEntity. Never writes the profile: the game's
    /// InventoryComponent.SaveToProfile does that at the end of the run.</summary>
    private static void AwardItemsLocally(LootMsg m, string why)
    {
        _runFallbackDrops++;
        var local = GameState.LocalPlayerEntity;
        if (local == null) { _runAwardErrors++; return; }
        var collection = Global.ItemCollection;
        foreach (var it in m.Items)
        {
            try
            {
                var def = collection != null ? collection.GetItemDefinitionById((ItemId)it.Id) : null;
                if (def == null) { _runUnknownItems++; continue; }
                if (it.Chance < RandomUtils.Range(0f, 1f)) continue;
                int qty = Math.Min(RandomUtils.Range(it.Min, it.Max), 500);
                if (qty <= 0) continue;
                float per = MaterialMultiplier(local, def);
                var id = def.ItemId;
                if (m.Instant) LootUtil.AddItemToEntity(local, id, qty * per);
                else
                {
                    int fired = 0;
                    try
                    {
                        for (; fired < qty; fired++) ItemProjectile.FireProjectile(m.Pos, local, id, per);
                    }
                    catch (Exception ex)
                    {
                        if (_runAwardErrors++ < 3) Plugin.StaticLog.LogWarning($"[SoulstoneCoop][loot] ItemProjectile for {id}: {ex.Message}; adding the rest directly.");
                        LootUtil.AddItemToEntity(local, id, (qty - fired) * per);
                    }
                }
                RunAwarded.TryGetValue(it.Id, out float sum);
                RunAwarded[it.Id] = sum + qty * per;
            }
            catch (Exception ex)
            {
                if (_runAwardErrors++ < 3) Plugin.StaticLog.LogError($"[SoulstoneCoop][loot] Awarding item {(ItemId)it.Id} ({why}): {ex}");
            }
        }
    }

    /// <summary>What ProcessLoot multiplies an item by for one player: affix bonus (minerals, by rarity: BonusData +
    /// HiddenBonusData) x (1 + Runes.ExtraMaterialsPercentage) x (1 + Stats.MineralModifier, or LootModifier for
    /// other item types).</summary>
    private static float MaterialMultiplier(Entity player, ItemDefinition def)
    {
        bool mineral = def.ItemType == ItemType.Mineral;
        float affix = 1f;
        if (mineral)
        {
            var a = GameManagerUtil.AffixGameplayData;
            float? b = RarityBonus(a != null ? a.BonusData : null, def.Rarity);
            if (b.HasValue) affix = 1f + b.Value + (RarityBonus(a != null ? a.HiddenBonusData : null, def.Rarity) ?? 0f);
        }
        float mult = 1f;
        var runes = player.Runes;
        if (runes.HasReference && runes.Reference != null) mult = runes.Reference.ExtraMaterialsPercentage + 1f;
        var stats = player.Stats;
        if (stats.HasReference && stats.Reference != null && stats.Reference.Stats != null)
            mult *= (mineral ? stats.Reference.Stats.MineralModifier : stats.Reference.Stats.LootModifier) + 1f;
        float r = mult * affix;
        return float.IsFinite(r) && r > 0f ? r : 1f;
    }

    /// <summary>Null = a rarity without a mineral bonus (the game multiplies by 1 then).</summary>
    private static float? RarityBonus(AffixBonusData? b, Rarity rarity) => rarity switch
    {
        Rarity.Common => b?.BonusCommonMinerals ?? 0f,
        Rarity.Uncommon => b?.BonusUncommonMinerals ?? 0f,
        Rarity.Rare => b?.BonusRareMinerals ?? 0f,
        Rarity.Epic => b?.BonusEpicMinerals ?? 0f,
        Rarity.Legendary => b?.BonusLegendaryMinerals ?? 0f,
        _ => null,
    };

    /// <summary>The local player's InventoryData.Items by ItemId (what SaveToProfile will save). Empty = none / no player.</summary>
    internal static Dictionary<int, float> LocalItems()
    {
        var r = new Dictionary<int, float>();
        var local = GameState.LocalPlayerEntity;
        var inv = local != null && local._inventory != null ? local._inventory.InventoryData : null;
        var items = inv != null ? inv.Items : null;
        for (int i = 0; items != null && i < items.Count; i++)
        {
            var it = items[i];
            if (it == null) continue;
            r.TryGetValue((int)it.ItemId, out float q);
            r[(int)it.ItemId] = q + it.Quantity;
        }
        return r;
    }

    private static string DescribeItems(Dictionary<int, float> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.OrderBy(kv => kv.Key).Select(kv => $"{(ItemId)kv.Key} x{kv.Value:0.##}"));

    /// <summary>This run's item drops on this client, for the log and the autotest.</summary>
    internal static string RunItemSummary() =>
        $"itemDrops={_runItemDrops} builtItems={_runBuiltItems} gameCalls={_runNativeDrops} gameMissedUs={_runNativeMissed} " +
        $"ownAward={_runFallbackDrops} listBroken={_itemListBroken} unknownItems={_runUnknownItems} errors={_runAwardErrors} awarded=[{DescribeItems(RunAwarded)}]";

    internal static int RunItemDrops => _runItemDrops;

    /// <summary>Prefix of InventoryComponent.SaveToProfile (the game's own end of run: EndGamePanelManager.ShowEndingScreen).
    /// Logs the run's item summary and what is being saved, then starts a new run's counters.</summary>
    internal static void OnSaveToProfile(InventoryComponent inv)
    {
        var local = GameState.LocalPlayerEntity;
        bool mine = local != null && local._inventory != null && local._inventory.Pointer == inv.Pointer;
        if (!CoopRole.IsClientSide && !CoopRole.IsHostSide && _runItemDrops == 0) return;
        var items = mine ? LocalItems() : new Dictionary<int, float>();
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][loot] Run summary at SaveToProfile ({(CoopRole.IsClientSide ? "client" : "host")}, " +
                                 $"{(mine ? "our player" : "not our player's inventory")}, alreadySaved={inv.SavedToProfile}): {RunItemSummary()}; saving items [{DescribeItems(items)}].");
        _runItemDrops = _runBuiltItems = _runNativeDrops = _runNativeMissed = _runFallbackDrops = _runUnknownItems = _runAwardErrors = 0;
        RunAwarded.Clear();
    }

    private static void LogTelemetry()
    {
        bool host = CoopRole.IsHostSide, client = CoopRole.IsClientSide;
        if (host && (_sent > 0 || _sharePackets > 0 || _shareRecvPackets > 0 || _skippedPersonal > 0 || _captureErrors > 0))
        {
            Plugin.StaticLog.LogInfo(
                $"[SoulstoneCoop][loot] Host: sent={_sent} bytes={_sentBytes} xp={_sentXp} items={_sentItems} powerUps={_sentPowerUps} " +
                $"skippedPersonal={_skippedPersonal} captureErrors={_captureErrors} xpDropsToClient={_dropsToClient} ({_xpToClient}xp) xpDropsToHost={_dropsKept} ({_xpKeptHost}xp) {ShareStats()} {LocalProgress()}");
        }
        else if (client && (_recv > 0 || _sharePackets > 0 || _shareRecvPackets > 0 || _blockedPuppetLoot > 0 || Pending.Count > 0 || _replayErrors > 0))
        {
            Plugin.StaticLog.LogInfo(
                $"[SoulstoneCoop][loot] Client: recv={_recv} replayed={_replayed} pending={Pending.Count} dropped={_dropped} xp={_recvXp} " +
                $"builtItems={_builtItems} itemFallbacks={_itemFallbacks} errors={_replayErrors} blockedPuppetLoot={_blockedPuppetLoot} " +
                $"blockedPortal={_blockedPortal} {ShareStats()} {LocalProgress()} | run items: {RunItemSummary()}");
        }
        _sent = _sentBytes = _sentItems = _sentPowerUps = _skippedPersonal = 0;
        _sentXp = 0;
        _recv = _replayed = _builtItems = _itemFallbacks = _dropped = 0;
        _recvXp = 0;
        _blockedPuppetLoot = _blockedPortal = 0;
        _xpToClient = _xpKeptHost = 0;
        _dropsToClient = _dropsKept = 0;
        _shareAppliedSum = _shareDiscardedSum = 0;
        _sharePackets = _shareRecvPackets = 0;
        _shareSentSum = _shareRecvSum = 0;
    }

    private static string ShareStats() =>
        $"xpShareSent={_shareSentSum:F0}/{_sharePackets}p xpShareRecv={_shareRecvSum:F0}/{_shareRecvPackets}p xpShareApplied={_shareAppliedSum:F0} xpShareHeld={_shareIn:F0} xpShareDiscarded={_shareDiscardedSum:F0} ownXpHeldWhileDown={_ownHeldWhileDown:F0} teamBonusScaled={_scaledCalls}";

    private static string LocalProgress()
    {
        try
        {
            var p = GameState.LocalPlayerEntity;
            string lvl = "-", kills = "-", runeKills = "-";
            var xp = p != null ? p._experience : null;
            if (xp != null) lvl = $"{xp.Level} ({xp._experience:F0}+{xp._experienceToAdd:F0})";
            var runes = p != null ? p._runes : null;
            if (runes != null) runeKills = runes.KillCount.ToString();
            var stats = GameManagerUtil.HasGameManager ? GameManagerUtil.GameStats : null;
            if (stats != null) kills = $"{stats.EnemiesKilled}/{stats.ElitesKilled}/{stats.BossesKilled}";
            return $"level={lvl} kills={kills} runeKillCount={runeKills}";
        }
        catch (Exception ex)
        {
            return $"progress=<{ex.Message}>";
        }
    }

    internal static void CountBlockedPuppetLoot() => _blockedPuppetLoot++;
    internal static void CountBlockedPortal() => _blockedPortal++;
}

// ---------------- Harmony patches ----------------

/// <summary>Host: send every ProcessLoot to the client. Client: block the puppet's own loot while we play the
/// host's death (yieldLoot=true is only there for the on-kill procs); the host's LootDrop brings it instead.</summary>
[HarmonyPatch(typeof(LootUtil), nameof(LootUtil.ProcessLoot))]
public static class LootSyncProcessLootPatch
{
    [HarmonyPrefix]
    public static bool Prefix(ref int experience, float prestige, PlayerProfileCurrencies currencies,
        Il2CppList.List<ItemDropRuntimeData> possibleItems, Il2CppList.List<PowerUpRequest> powerUps,
        Vector3 sourcePosition, bool instant, int experienceInterval)
    {
        try
        {
            if (CoopRole.IsHostSide)
            {
                LootSync.CaptureOnHost(ref experience, prestige, currencies, possibleItems, powerUps, sourcePosition, instant, experienceInterval);
            }
            else if (CoopRole.IsClientSide && Enemies.ClientPuppets.ApplyingNetworkDeath && !LootSync.ReplayingNetworkLoot)
            {
                LootSync.CountBlockedPuppetLoot();
                return false;
            }
        }
        catch (Exception ex)
        {
            Plugin.StaticLog.LogError($"[SoulstoneCoop] LootSyncProcessLootPatch: {ex}");
        }
        return true;
    }
}

/// <summary>Issue #11: the game's own save of the run's inventory (EndGamePanelManager.ShowEndingScreen, every end of
/// run). Log only: the run's item summary and what is being saved.</summary>
[HarmonyPatch(typeof(InventoryComponent), nameof(InventoryComponent.SaveToProfile))]
public static class LootSyncSaveToProfilePatch
{
    [HarmonyPrefix]
    public static void Prefix(InventoryComponent __instance)
    {
        try { LootSync.OnSaveToProfile(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] LootSyncSaveToProfilePatch: {ex.Message}"); }
    }
}

/// <summary>Host: mark the soulstone pickup's synchronous breakdown step as personal loot (not replicated).</summary>
[HarmonyPatch(typeof(SoulstoneItem), nameof(SoulstoneItem.OnCollect))]
public static class LootSyncSoulstoneCollectPatch
{
    [HarmonyPrefix]
    public static void Prefix() => LootSync.InPersonalLoot = true;

    [HarmonyFinalizer]
    public static void Finalizer() => LootSync.InPersonalLoot = false;
}

/// <summary>Client: every LootDropperByHealthPercent here belongs to a puppet (bosses), whose HP comes from the
/// host's snapshots. Running it would drop XP locally on top of the host's replicated drops.</summary>
[HarmonyPatch(typeof(LootDropperByHealthPercentComponent), nameof(LootDropperByHealthPercentComponent.UpdateAll))]
public static class LootSyncBossDropperPatch
{
    [HarmonyPrefix]
    public static bool Prefix()
    {
        return !CoopRole.IsClientSide;
    }
}

/// <summary>Client: the boss power-up (CollectableSurvivorsBossPowerUp) opens the portal through this. The portal
/// belongs to the host; the power-up choice itself is already queued by the base DoOnReachedTarget.</summary>
[HarmonyPatch(typeof(SurvivorsGameManager), nameof(SurvivorsGameManager.OnPowerUpCollected))]
public static class LootSyncBossPortalPatch
{
    [HarmonyPrefix]
    public static bool Prefix()
    {
        if (!CoopRole.IsClientSide) return true;
        LootSync.CountBlockedPortal();
        Plugin.StaticLog.LogInfo("[SoulstoneCoop][loot] Client picked a boss power-up: OpenPortalAndObjective skipped (portal is the host's).");
        return false;
    }
}

/// <summary>Both sides: team XP - whatever the local player collects is shared with the partner (XpShare).</summary>
[HarmonyPatch(typeof(ExperienceComponent), nameof(ExperienceComponent.AddExperience))]
public static class LootSyncAddExperiencePatch
{
    [HarmonyPrefix]
    public static bool Prefix(ExperienceComponent __instance, ref float experienceAmount)
    {
        try { return LootSync.OnLocalAddExperience(__instance, ref experienceAmount); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] LootSyncAddExperiencePatch: {ex.Message}"); return true; }
    }

    [HarmonyPostfix]
    public static void Postfix(ExperienceComponent __instance)
    {
        try { LootSync.AfterAddExperience(__instance); } // 1.11.0: measures our XP multiplier
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] LootSyncAddExperiencePatch.Postfix: {ex.Message}"); }
    }
}
