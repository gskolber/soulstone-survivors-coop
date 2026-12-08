using BepInEx.Configuration;
using LiteNetLib;
using LiteNetLib.Utils;
using SoulstoneCoop.Lobby;
using UnityEngine;

namespace SoulstoneCoop.Net;

/// <summary>
/// 1.10.0 (issue #13): the upgrade-selection pause. While ANY player in the run has an upgrade selection outstanding,
/// the whole match is paused for everyone, and it goes on only once every player has picked every queued choice.
///
///   GLOBAL_UPGRADE_PAUSE = any in-run player has a pending upgrade selection
///
/// A player's selection is pending while the game's own popup (LevelUpPanelManager, the one every in-run choice goes
/// through: level-ups, elite / boss / chest power-ups, the match-start pick, Mastery's reset) is visible or fading, or
/// while requests wait in its queue (PowerUpRequests) and the game opens it by itself (GamePreferences
/// .AutoLevelUpEnabled). So a player with three level-ups queued stays pending through all three, with no gap between
/// two consecutive popups (the queue holds the next one while the first fades). With auto level-up switched off the
/// game never opens the popup by itself: those points wait in the counter and only an open popup counts.
/// A popup held by a boss cutscene or a Crusade map change (CrusadeLevelUpTransitionPatch) is hidden and frozen: it
/// doesn't count until it shows again, so the cutscene can play out (otherwise the pause would wait for a popup that
/// waits for the cutscene).
///
/// Who pauses what:
/// - The player who gets a selection pauses at once, locally: the game's own LevelUpTime factor is kept in timeScale
///   (LevelUpPolicy no longer skips it in this mode) and the game's own full popup is used, the one the game makes for
///   a paused world (mouse, keys, gamepad, reroll / banish / lock / skip, skill swap), not the compact overlay.
/// - Each client reports its own state to the host (UpgradeState, on change and every 2 s while in a run).
/// - The host is the authority: it ORs its own state with the clients' reports (only players present and in the run,
///   only reports of the run / stage the host is in) and sends the mask to everyone (UpgradeBarrier, on change, every
///   2 s, and to a newcomer). Every player whose mask has someone else in it freezes (PauseSync: timeScale 0).
/// - The host's [Coop] UpgradeSelectionPause decides for everyone; false = the old behaviour (no pause, compact panel).
///
/// The pause is its own source, next to the Esc pause (PauseSync.RemotePaused, the host's F4 / menu lift) and the
/// loading hold (RunSync.HoldForPartner): PauseSync forces timeScale 0 while any of them holds, and otherwise leaves
/// the game's own value. F4 and closing a pause menu only touch the Esc pauses; this one only ends when the last
/// selection is done. A player who leaves the session, or the run, stops counting at once.
/// Stale state: every report and every mask carries the (run id, stage) of the run it belongs to (RunSync.LocalMatch)
/// and a sequence number; a report of another run / stage never counts, and an older sequence is dropped.
/// </summary>
public static class UpgradePause
{
    internal static ConfigEntry<bool> Enabled = null!;

    private const float ReportRefreshSeconds = 2f;
    private const float BarrierRefreshSeconds = 2f;
    private const string Tag = "[SoulstoneCoop][upgrade-pause]";

    internal static void Bind(ConfigFile cfg)
    {
        // A new key: an install upgraded from an older version gets the new default (BepInEx never replaces a saved value).
        Enabled = cfg.Bind("Coop", "UpgradeSelectionPause", true,
            "Host: while any player in the run has an upgrade choice open (level-up, chest, elite / boss power-up), the whole " +
            "match is paused for everyone until every player has picked every queued choice; each player picks on the game's " +
            "own panel. false = nothing pauses and the choice opens as the compact panel you keep playing under. The host's " +
            "value decides for everyone.");
    }

    private static bool _hooked;

    internal static void EnsureHooked()
    {
        if (_hooked) return;
        _hooked = true;
        NetworkManager.PeerConnected += OnPeerConnected;
        NetworkManager.PeerDisconnected += _ =>
        {
            if (NetworkManager.HasPeer) return;
            // Nobody left: nobody else can hold us. Our own popup goes on pausing our own game, as alone.
            if (_hostMask != 0 || AnyRemoteState()) Plugin.StaticLog.LogInfo($"{Tag} Everyone disconnected: remote selections forgotten.");
            ClearRemoteState();
        };
        Players.Left += OnPlayerLeft;
    }

    // =====================================================================================
    // Local player
    // =====================================================================================

    /// <summary>Our own player has an upgrade selection outstanding (open, fading, or queued to open).</summary>
    public static bool LocalPending { get; private set; }

    /// <summary>Requests in our popup's queue (the one on screen included).</summary>
    public static int LocalQueued { get; private set; }

    private static int _heldFrame = -100;

    /// <summary>CrusadeLevelUpTransitionPatch: the popup's update is held this frame (boss cutscene, Crusade map change).</summary>
    internal static void NotePopupHeld() => _heldFrame = Time.frameCount;

    /// <summary>The popup is hidden and frozen by a boss cutscene / map change right now.</summary>
    internal static bool PopupHeld => Time.frameCount - _heldFrame <= 2;

    /// <summary>Upgrade pause on for this session: the host's setting (a client follows the host's as soon as it knows it).</summary>
    public static bool ModeOn => NetworkManager.Role == NetRole.Client && _hostModeKnown ? _hostModeOn : (Enabled?.Value ?? true);

    // =====================================================================================
    // Global state
    // =====================================================================================

    /// <summary>Players with a pending selection, bit per slot (ours included), as this machine knows it now.</summary>
    public static int GlobalMask
    {
        get
        {
            if (!ModeOn || !CoopSession.LocalInRun) return 0;
            int mine = 1 << Players.MySlot;
            int mask = LocalPending ? mine : 0;
            if (NetworkManager.Role == NetRole.Host) return mask | (_hostComputed & ~mine);
            if (NetworkManager.Role != NetRole.Client || !NetworkManager.HasPeer) return mask;
            // Ours from our own state (no round trip); the others from the host, minus anyone who left meanwhile.
            int others = _hostMask & ~mine;
            for (byte s = 0; s < Players.MaxSlots; s++)
            {
                int bit = 1 << s;
                if ((others & bit) != 0 && (!Players.IsPresent(s) || !CoopSession.InRun(s))) others &= ~bit;
            }
            return mask | others;
        }
    }

    /// <summary>That player (another one, or us) has a pending selection.</summary>
    public static bool IsPending(byte slot) => slot < Players.MaxSlots && (GlobalMask & (1 << slot)) != 0;

    /// <summary>Someone else's selection holds our match right now (PauseSync forces timeScale 0). Our own popup pauses
    /// us through the game's own LevelUpTime.</summary>
    public static bool FreezesUs => NetworkManager.HasPeer && (GlobalMask & ~(1 << Players.MySlot)) != 0;

    // =====================================================================================
    // Per frame (CoopBehaviour.Update)
    // =====================================================================================

    private static int _tagRun, _tagStage;
    private static int _loggedMask;

    internal static void Tick()
    {
        try
        {
            RefreshRunTag();
            bool pending = false;
            int queued = 0;
            if (NetworkManager.Role != NetRole.None && CoopSession.LocalInRun && GameManagerUtil.HasGameManager)
                ReadLocalPanel(out pending, out queued);
            SetLocal(pending, queued);

            if (NetworkManager.Role == NetRole.Host) HostRecompute();
            else if (NetworkManager.Role == NetRole.Client) ClientReport();

            LogGlobal();
        }
        catch (Exception ex)
        {
            if (_tickErrors++ < 5) Plugin.StaticLog.LogError($"{Tag} Tick: {ex}");
        }
    }

    private static int _tickErrors;

    private static void ReadLocalPanel(out bool pending, out int queued)
    {
        pending = false;
        queued = 0;
        var ui = GameManagerUtil.GameplayUIManager;
        var panel = ui != null ? ui.LevelUpPanel : null;
        if (panel == null) return;
        // End screen: the game clears the queue and closes the popup itself.
        var end = ui!.EndGamePanel;
        if (end != null && end.AnimationGroup != null && end.AnimationGroup.TargetVisibility > 0f) return;
        var anim = panel.PowerUpAnimation;
        bool visible = TimeUtil.LevelUpTime < 0.001f || (anim != null && (anim.CurrentTime > 0f || anim.TargetVisibility > 0f));
        var swap = panel.ReplaceSkillsAnimation;
        if (swap != null && (swap.CurrentTime > 0f || swap.TargetVisibility > 0f)) visible = true; // skill swap of a pick
        var q = panel.PowerUpRequests;
        queued = q != null ? q.Count : 0;
        bool autoOpen = true;
        try { var prefs = Global.GamePreferences; if (prefs != null) autoOpen = prefs.AutoLevelUpEnabled; } catch { }
        if (PopupHeld) return; // hidden and frozen by a cutscene / map change: counts again once it shows
        pending = visible || (queued > 0 && autoOpen);
    }

    private static void SetLocal(bool pending, int queued)
    {
        if (pending == LocalPending && queued == LocalQueued) return;
        bool was = LocalPending;
        LocalPending = pending;
        LocalQueued = queued;
        _reportDirty = true;
        if (NetworkManager.Role == NetRole.None) return;
        string me = $"player {Players.MySlot} ({CoopSession.Local.Name})";
        if (pending && !was)
            Plugin.StaticLog.LogInfo($"{Tag} Upgrade selection opened for {me}: queued requests={queued}{(ModeOn ? "" : " (upgrade pause off: no pause)")}.");
        else if (!pending && was)
            Plugin.StaticLog.LogInfo($"{Tag} {me} completed all selections (queued requests={queued}).");
        else if (pending)
            Plugin.StaticLog.LogInfo($"{Tag} {me}: still selecting, queued requests={queued}.");
    }

    private static void RefreshRunTag()
    {
        int run = 0, stage = 0;
        if (CoopSession.LocalInRun) RunSync.LocalMatch(out run, out stage);
        if (run == _tagRun && stage == _tagStage) return;
        Plugin.StaticLog.LogInfo($"{Tag} Run tag {_tagRun}/{_tagStage} -> {run}/{stage}: state of other runs no longer counts.");
        _tagRun = run;
        _tagStage = stage;
        _reportDirty = true;
        _barrierDirty = true;
        DropStale();
    }

    /// <summary>A report or a mask of (run, stage) belongs to ours. Unknown (0) on either side counts as ours: better a
    /// pause too many than a player choosing while the others play.</summary>
    private static bool SameRun(int run, int stage) => run == 0 || _tagRun == 0 || (run == _tagRun && stage == _tagStage);

    /// <summary>PauseSync.ResetForRun (run start, restart, portal, Crusade map change).</summary>
    internal static void ResetForRun()
    {
        Plugin.StaticLog.LogInfo($"{Tag} Reset for a new run / stage.");
        _hostMask = 0;
        _hostMaskSeqKnown = false;
        _reportDirty = true;
        _barrierDirty = true;
        DropStale();
    }

    private static void DropStale()
    {
        for (int s = 0; s < Players.MaxSlots; s++)
        {
            var st = Slots[s];
            if (!st.Known) continue;
            if (st.Run == 0 || !SameRun(st.Run, st.Stage)) { st.Pending = false; st.Queued = 0; }
        }
        if (_hostMaskRun != 0 && !SameRun(_hostMaskRun, _hostMaskStage)) _hostMask = 0;
    }

    // =====================================================================================
    // Client -> host: our own state
    // =====================================================================================

    private static ushort _reportSeq;
    private static bool _reportDirty = true;
    private static float _reportAt;

    private static void ClientReport()
    {
        if (!NetworkManager.HasPeer) return;
        float now = Time.unscaledTime;
        bool periodic = CoopSession.LocalInRun && now >= _reportAt;
        if (!_reportDirty && !periodic) return;
        _reportDirty = false;
        _reportAt = now + ReportRefreshSeconds;
        var w = new NetDataWriter();
        w.Put((byte)PacketType.UpgradeState);
        w.Put(_tagRun);
        w.Put(_tagStage);
        w.Put(++_reportSeq);
        w.Put((byte)(LocalPending ? 1 : 0));
        w.Put((byte)Mathf.Clamp(LocalQueued, 0, 255));
        NetworkManager.SendTo(Players.HostSlot, w, DeliveryMethod.ReliableOrdered);
    }

    // =====================================================================================
    // Host: everyone's state, the mask
    // =====================================================================================

    private sealed class SlotState
    {
        public bool Known, Pending;
        public int Queued, Run, Stage;
        public ushort Seq;
    }

    private static readonly SlotState[] Slots = CreateSlots();
    private static SlotState[] CreateSlots()
    {
        var a = new SlotState[Players.MaxSlots];
        for (int i = 0; i < a.Length; i++) a[i] = new SlotState();
        return a;
    }

    private static int _hostComputed, _hostSent = -1;
    private static bool _hostSentMode;
    private static ushort _barrierSeq;
    private static bool _barrierDirty = true;
    private static float _barrierAt;

    /// <summary>UpgradeState from a client (host only).</summary>
    public static void OnUpgradeState(NetDataReader r)
    {
        int run = r.GetInt(), stage = r.GetInt();
        ushort seq = r.GetUShort();
        bool pending = r.GetByte() != 0;
        int queued = r.GetByte();
        byte slot = PacketRouter.From;
        if (NetworkManager.Role != NetRole.Host || slot >= Players.MaxSlots || slot == Players.MySlot || !Players.IsPresent(slot)) return;
        var st = Slots[slot];
        if (st.Known && (short)(seq - st.Seq) <= 0) return; // an older report of this connection
        if (!SameRun(run, stage))
        {
            if (pending) Plugin.StaticLog.LogInfo($"{Tag} Player {slot} reported a selection of run {run}/{stage} (we are in {_tagRun}/{_tagStage}): ignored.");
            st.Known = true; st.Seq = seq; st.Pending = false; st.Queued = 0; st.Run = run; st.Stage = stage;
            return;
        }
        bool changed = !st.Known || st.Pending != pending || st.Queued != queued;
        st.Known = true; st.Seq = seq; st.Pending = pending; st.Queued = queued; st.Run = run; st.Stage = stage;
        if (changed && (pending || queued > 0))
            Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) reports: pending={pending}, queued requests={queued}.");
        HostRecompute();
    }

    private static void HostRecompute()
    {
        int mask = 0;
        if (CoopSession.LocalInRun)
        {
            if (LocalPending) mask |= 1 << Players.MySlot;
            foreach (var s in Players.Others)
            {
                var st = Slots[s];
                if (st.Known && st.Pending && CoopSession.InRun(s) && SameRun(st.Run, st.Stage)) mask |= 1 << s;
            }
        }
        _hostComputed = mask;
        if (!NetworkManager.HasPeer) return;
        bool mode = Enabled?.Value ?? true;
        float now = Time.unscaledTime;
        bool periodic = now >= _barrierAt && (CoopSession.LocalInRun || CoopSession.AnyRemoteInRun);
        if (!_barrierDirty && !periodic && mask == _hostSent && mode == _hostSentMode) return;
        _barrierDirty = false;
        _barrierAt = now + BarrierRefreshSeconds;
        _hostSent = mask;
        _hostSentMode = mode;
        NetworkManager.Send(BarrierPacket(mask, mode), DeliveryMethod.ReliableOrdered);
    }

    private static NetDataWriter BarrierPacket(int mask, bool mode)
    {
        var w = new NetDataWriter();
        w.Put((byte)PacketType.UpgradeBarrier);
        w.Put(_tagRun);
        w.Put(_tagStage);
        w.Put(++_barrierSeq);
        w.Put((ushort)mask);
        w.Put((byte)(mode ? 1 : 0));
        return w;
    }

    private static void OnPeerConnected(byte slot)
    {
        if (NetworkManager.Role == NetRole.Host)
        {
            if (slot < Players.MaxSlots) Slots[slot] = new SlotState(); // a new connection numbers its reports from scratch
            _barrierDirty = true; // the newcomer gets the current mask (and the mode) right away
        }
        else
        {
            _reportDirty = true; // our state to the (re)connected host
            _hostMaskSeqKnown = false;
        }
    }

    private static void OnPlayerLeft(byte slot)
    {
        if (slot >= Players.MaxSlots) return;
        var st = Slots[slot];
        bool wasPending = (st.Known && st.Pending) || (_hostMask & (1 << slot)) != 0;
        Slots[slot] = new SlotState();
        _hostMask &= ~(1 << slot);
        if (wasPending)
            Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) left while a selection was pending: no longer waited for.");
        _barrierDirty = true;
        if (NetworkManager.Role == NetRole.Host) HostRecompute();
    }

    private static bool AnyRemoteState()
    {
        foreach (var st in Slots) if (st.Known && st.Pending) return true;
        return false;
    }

    private static void ClearRemoteState()
    {
        for (int s = 0; s < Players.MaxSlots; s++) Slots[s] = new SlotState();
        _hostMask = 0;
        _hostComputed = LocalPending ? 1 << Players.MySlot : 0;
        _hostSent = -1;
        _hostMaskSeqKnown = false;
        _hostModeKnown = false;
    }

    // =====================================================================================
    // Client: the host's mask
    // =====================================================================================

    private static int _hostMask, _hostMaskRun, _hostMaskStage;
    private static bool _hostModeKnown, _hostModeOn, _hostMaskSeqKnown;
    private static ushort _hostMaskSeq;
    private static bool _staleLogged;

    /// <summary>UpgradeBarrier from the host (client only).</summary>
    public static void OnUpgradeBarrier(NetDataReader r)
    {
        int run = r.GetInt(), stage = r.GetInt();
        ushort seq = r.GetUShort();
        int mask = r.GetUShort();
        byte flags = r.GetByte();
        if (NetworkManager.Role != NetRole.Client || PacketRouter.From != Players.HostSlot) return;
        if (_hostMaskSeqKnown && (short)(seq - _hostMaskSeq) <= 0) return; // older than what we have
        _hostMaskSeqKnown = true;
        _hostMaskSeq = seq;
        bool mode = (flags & 1) != 0;
        if (!_hostModeKnown || mode != _hostModeOn)
            Plugin.StaticLog.LogInfo($"{Tag} Host's upgrade pause: {(mode ? "ON (everyone pauses while anyone picks)" : "OFF (no pause, compact panel)")}.");
        _hostModeKnown = true;
        _hostModeOn = mode;
        if (!SameRun(run, stage))
        {
            // The host is in another run / stage than ours (one of us is changing scene): its mask isn't about us.
            if (mask != 0 && !_staleLogged) { _staleLogged = true; Plugin.StaticLog.LogInfo($"{Tag} Host mask of run {run}/{stage} ignored (we are in {_tagRun}/{_tagStage})."); }
            _hostMask = 0;
            return;
        }
        _staleLogged = false;
        _hostMask = mask;
        _hostMaskRun = run;
        _hostMaskStage = stage;
    }

    // =====================================================================================
    // Logs
    // =====================================================================================

    private static void LogGlobal()
    {
        int g = GlobalMask;
        if (g == _loggedMask) return;
        int before = _loggedMask;
        _loggedMask = g;
        if (before == 0)
        {
            Plugin.StaticLog.LogInfo($"{Tag} GLOBAL PAUSE: pending players=[{Describe(g)}].");
            return;
        }
        if (g == 0)
        {
            Plugin.StaticLog.LogInfo($"{Tag} GLOBAL RESUME: all selections completed (last: [{Describe(before)}]).");
            return;
        }
        for (byte s = 0; s < Players.MaxSlots; s++)
        {
            int bit = 1 << s;
            if ((before & bit) != 0 && (g & bit) == 0)
                Plugin.StaticLog.LogInfo($"{Tag} Player {s} completed selection; pending=[{Describe(g)}].");
            else if ((before & bit) == 0 && (g & bit) != 0)
                Plugin.StaticLog.LogInfo($"{Tag} Player {s} has a pending selection too; pending=[{Describe(g)}].");
        }
    }

    private static string Describe(int mask)
    {
        var parts = new List<string>();
        for (byte s = 0; s < Players.MaxSlots; s++)
            if ((mask & (1 << s)) != 0)
            {
                string queued = s == Players.MySlot ? $" q={LocalQueued}" : NetworkManager.Role == NetRole.Host && Slots[s].Known ? $" q={Slots[s].Queued}" : "";
                parts.Add($"{s}{queued}");
            }
        return string.Join(",", parts);
    }

    /// <summary>For other modules' logs (the cast watchdog): "pending=[0,2] freezesUs=True mode=on".</summary>
    internal static string Summary() => $"upgradePause={(ModeOn ? "on" : "off")} pending=[{Describe(GlobalMask)}] freezesUs={FreezesUs}";
}
