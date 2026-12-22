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
/// the game's own value. Closing a pause menu only touches the Esc pauses. A player who leaves the session, or the
/// run, stops counting at once.
/// Nobody holds the match forever: a selection stops holding it ("released") when
///   - the host presses F4: every selection open right now is released, for everyone, until that player's next
///     upgrade opens (a pick that opens the next queued one counts as a new upgrade);
///   - it has held the match for [Coop] UpgradePauseMaxSeconds (the host's, default 60 s, 0 = no limit), counted
///     again from each pick;
///   - that player is down or dead (the host's view or their own): nobody can revive anyone in a frozen match.
/// A released player's popup stays open and works as with the upgrade pause off: no pause for them either (the compact
/// panel), and the others play on. The host decides, and sends who is released in the mask packet with the number of
/// the selection it released (each player numbers its own selections: a new popup, or a pick, is a new number), so a
/// late packet never releases the next selection.
/// Queued requests only count while the game would open the popup by itself: not under the pause menu, the Crusade map
/// choice or a tutorial hint (the popup doesn't open there; one already on screen still counts).
/// Stale state: every report and every mask carries the (run id, stage) of the run it belongs to (RunSync.LocalMatch)
/// and a sequence number; a report of another run / stage never counts, and an older sequence is dropped.
/// </summary>
public static class UpgradePause
{
    internal static ConfigEntry<bool> Enabled = null!;
    internal static ConfigEntry<float> MaxSeconds = null!;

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
        MaxSeconds = cfg.Bind("Coop", "UpgradePauseMaxSeconds", 60f, new ConfigDescription(
            "Host, with UpgradeSelectionPause on: the longest one player's upgrade choice holds the match (seconds, counted again " +
            "from each pick). After that the others play on while that player still picks, without a pause (as with " +
            "UpgradeSelectionPause off). The host's F4 also lets the match go on at once. 0 = no limit.",
            new AcceptableValueRange<float>(0f, 600f)));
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

    /// <summary>Our pending selection counts for the match: pending, and we're neither down nor dead.</summary>
    public static bool LocalCounts { get; private set; }

    /// <summary>Number of our current selection (a new popup, or a pick that opens the next queued one, is a new one):
    /// the host releases a selection by this number.</summary>
    private static byte _localHoldId;

    /// <summary>Our current selection no longer holds the match: released by the host (F4, the time limit, down).</summary>
    public static bool LocalReleased
    {
        get
        {
            byte me = Players.MySlot;
            if (me >= Players.MaxSlots || !LocalCounts) return false;
            if (NetworkManager.Role == NetRole.Host)
            {
                var h = Holds[me];
                return h.Active && h.Id == _localHoldId && h.Reason != ReleaseNone;
            }
            if (NetworkManager.Role != NetRole.Client || !NetworkManager.HasPeer) return false;
            return (_hostReleased & (1 << me)) != 0 && _hostReleasedId[me] == _localHoldId;
        }
    }

    /// <summary>LevelUpPolicy: our popup doesn't hold the match (released, or we're down / dead), so it works as with the
    /// upgrade pause off (no pause, the compact panel).</summary>
    public static bool LocalLetGo => LocalReleased || LocalOut();

    private static bool LocalOut()
    {
        try { return Life.CoopLife.LocalOut; }
        catch { return false; }
    }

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
            if (!ModeOn || !CoopSession.LocalInRun || Players.MySlot >= Players.MaxSlots) return 0;
            int mine = 1 << Players.MySlot;
            int mask = LocalCounts && !LocalReleased ? mine : 0;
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
    public static bool FreezesUs => NetworkManager.HasPeer && Players.MySlot < Players.MaxSlots && (GlobalMask & ~(1 << Players.MySlot)) != 0;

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
            SetLocal(pending, queued, pending && !LocalOut());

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
        // Queued requests only count while the game would open the popup by itself now (one already up counts anyway).
        pending = visible || (queued > 0 && autoOpen && !PanelOnTop(ui));
    }

    /// <summary>A screen over the gameplay that the popup doesn't open under: the pause menu, the Crusade map choice, a
    /// tutorial hint (GameplayUIManager.UpdateAll doesn't run the popup's update under the last two).</summary>
    private static bool PanelOnTop(GameplayUIManager ui)
    {
        try
        {
            var pause = ui.PausePanel;
            if (pause != null && pause.IsPaused) return true;
            var crusade = ui.CrusadeMapSelection;
            if (crusade != null && crusade.IsOpen) return true;
            var tutorial = ui.TutorialHintPanel;
            return tutorial != null && tutorial.IsOpen;
        }
        catch { return false; }
    }

    private static void SetLocal(bool pending, int queued, bool counts)
    {
        if (pending == LocalPending && queued == LocalQueued && counts == LocalCounts) return;
        bool was = LocalPending;
        // A new selection: one that starts counting, or a pick (the queue went down) with the next one coming up.
        if (counts && (!LocalCounts || queued < LocalQueued)) _localHoldId++;
        if (counts != LocalCounts && NetworkManager.Role != NetRole.None && pending && was)
            Plugin.StaticLog.LogInfo($"{Tag} Our selection {(counts ? "counts for the match again (back up)" : "no longer counts for the match (down / dead)")}.");
        LocalPending = pending;
        LocalQueued = queued;
        LocalCounts = counts;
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
        _hostReleased = 0;
        _hostMaskSeqKnown = false;
        _reportDirty = true;
        _barrierDirty = true;
        for (int s = 0; s < Players.MaxSlots; s++) Holds[s] = new HoldState();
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
        if (_hostMaskRun != 0 && !SameRun(_hostMaskRun, _hostMaskStage)) { _hostMask = 0; _hostReleased = 0; }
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
        w.Put((byte)(LocalCounts ? 1 : 0)); // pending, and neither down nor dead
        w.Put((byte)Mathf.Clamp(LocalQueued, 0, 255));
        w.Put(_localHoldId);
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
        public byte HoldId;
    }

    private const byte ReleaseNone = 0, ReleaseLift = 1, ReleaseCap = 2, ReleaseDown = 3;

    /// <summary>Host: one player's current selection, as far as holding the match goes.</summary>
    private sealed class HoldState
    {
        public bool Active;     // counted at the last recompute
        public byte Id;         // that player's number for it
        public float Since;     // when it started holding (again after each pick, or after getting back up)
        public byte Released;   // ReleaseLift / ReleaseCap: until that player's next selection
        public byte Reason;     // what releases it right now (Released, or ReleaseDown while down)
    }

    private static readonly HoldState[] Holds = CreateHolds();
    private static HoldState[] CreateHolds()
    {
        var a = new HoldState[Players.MaxSlots];
        for (int i = 0; i < a.Length; i++) a[i] = new HoldState();
        return a;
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
        byte holdId = r.AvailableBytes >= 1 ? r.GetByte() : (byte)0;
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
        st.Known = true; st.Seq = seq; st.Pending = pending; st.Queued = queued; st.Run = run; st.Stage = stage; st.HoldId = holdId;
        if (changed && (pending || queued > 0))
            Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) reports: pending={pending}, queued requests={queued}.");
        HostRecompute();
    }

    private static void HostRecompute()
    {
        int mask = 0, released = 0;
        float now = Time.unscaledTime;
        float cap = MaxSeconds?.Value ?? 60f;
        if (!(cap > 0f)) cap = 0f; // 0 = no limit
        bool mode = Enabled?.Value ?? true;
        bool inRun = CoopSession.LocalInRun;
        for (byte s = 0; s < Players.MaxSlots; s++)
        {
            bool counts = false, down = false;
            byte id = 0;
            if (inRun && mode)
            {
                if (s == Players.MySlot) { counts = LocalCounts; id = _localHoldId; }
                else if (Players.IsPresent(s))
                {
                    var st = Slots[s];
                    counts = st.Known && st.Pending && CoopSession.InRun(s) && SameRun(st.Run, st.Stage);
                    id = st.HoldId;
                    if (counts) down = RemoteDown(s);
                }
            }
            if (!UpdateHold(s, counts, id, down, now, cap)) continue;
            if (Holds[s].Reason == ReleaseNone) mask |= 1 << s;
            else released |= 1 << s;
        }
        _hostComputed = mask;
        if (!NetworkManager.HasPeer) return;
        bool periodic = now >= _barrierAt && (CoopSession.LocalInRun || CoopSession.AnyRemoteInRun);
        if (!_barrierDirty && !periodic && mask == _hostSent && mode == _hostSentMode && released == _hostSentReleased) return;
        _barrierDirty = false;
        _barrierAt = now + BarrierRefreshSeconds;
        _hostSent = mask;
        _hostSentMode = mode;
        _hostSentReleased = released;
        NetworkManager.Send(BarrierPacket(mask, mode, released), DeliveryMethod.ReliableOrdered);
    }

    private static int _hostSentReleased;

    private static bool RemoteDown(byte slot)
    {
        try { return Life.CoopLife.IsRemoteDown(slot); }
        catch { return false; }
    }

    /// <summary>Host: one player's selection at this recompute. True when it counts (pending, in our run); its Reason
    /// then says whether it holds the match (ReleaseNone) or not.</summary>
    private static bool UpdateHold(byte slot, bool counts, byte id, bool down, float now, float cap)
    {
        var h = Holds[slot];
        if (!counts)
        {
            h.Active = false;
            h.Released = h.Reason = ReleaseNone;
            return false;
        }
        if (!h.Active || h.Id != id)
        {
            // A new selection of that player (or the first one we see): it holds the match, with a fresh clock.
            if (h.Active && h.Reason != ReleaseNone) _barrierDirty = true;
            h.Active = true;
            h.Id = id;
            h.Since = now;
            h.Released = h.Reason = ReleaseNone;
        }
        if (down) h.Since = now; // the clock starts again once they're back up
        else if (h.Released == ReleaseNone && cap > 0f && now - h.Since >= cap)
        {
            h.Released = ReleaseCap;
            Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) has held the match for {cap:F0} s with one choice " +
                "(UpgradePauseMaxSeconds): the others play on, that player keeps choosing without a pause.");
        }
        byte reason = h.Released != ReleaseNone ? h.Released : down ? ReleaseDown : ReleaseNone;
        if (reason != h.Reason)
        {
            if (reason == ReleaseDown) Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) is down with a choice open: it doesn't hold the match.");
            else if (reason == ReleaseNone) Plugin.StaticLog.LogInfo($"{Tag} Player {slot} ({CoopSession.NameOf(slot)}) is back up with a choice open: it holds the match again.");
            h.Reason = reason;
            _barrierDirty = true;
        }
        return true;
    }

    /// <summary>F4 on the host: every selection open right now stops holding the match, for everyone, until that
    /// player's next one. True if any was released.</summary>
    internal static bool HostLift()
    {
        if (NetworkManager.Role != NetRole.Host || !(Enabled?.Value ?? true)) return false;
        HostRecompute(); // this frame's selections
        var who = new List<string>();
        for (byte s = 0; s < Players.MaxSlots; s++)
        {
            var h = Holds[s];
            if (!h.Active || h.Released != ReleaseNone) continue;
            h.Released = ReleaseLift;
            who.Add($"{s} ({CoopSession.NameOf(s)})");
        }
        if (who.Count == 0) return false;
        Plugin.StaticLog.LogInfo($"{Tag} Host pressed F4: the choices of [{string.Join(", ", who)}] no longer hold the match (until their next upgrade).");
        _barrierDirty = true;
        HostRecompute();
        return true;
    }

    private static NetDataWriter BarrierPacket(int mask, bool mode, int released)
    {
        var w = new NetDataWriter();
        w.Put((byte)PacketType.UpgradeBarrier);
        w.Put(_tagRun);
        w.Put(_tagStage);
        w.Put(++_barrierSeq);
        w.Put((ushort)mask);
        w.Put((byte)(mode ? 1 : 0));
        // Released selections: bit per slot, then for each one, in slot order, its number and why.
        w.Put((ushort)released);
        for (int s = 0; s < Players.MaxSlots; s++)
            if ((released & (1 << s)) != 0) { w.Put(Holds[s].Id); w.Put(Holds[s].Reason); }
        return w;
    }

    private static void OnPeerConnected(byte slot)
    {
        if (NetworkManager.Role == NetRole.Host)
        {
            if (slot < Players.MaxSlots) { Slots[slot] = new SlotState(); Holds[slot] = new HoldState(); } // a new connection numbers its reports from scratch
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
        Holds[slot] = new HoldState();
        _hostMask &= ~(1 << slot);
        _hostReleased &= ~(1 << slot);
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
        for (int s = 0; s < Players.MaxSlots; s++) { Slots[s] = new SlotState(); Holds[s] = new HoldState(); }
        _hostMask = 0;
        _hostReleased = 0;
        _hostComputed = LocalCounts && Players.MySlot < Players.MaxSlots ? 1 << Players.MySlot : 0;
        _hostSent = -1;
        _hostMaskSeqKnown = false;
        _hostModeKnown = false;
    }

    // =====================================================================================
    // Client: the host's mask
    // =====================================================================================

    private static int _hostMask, _hostMaskRun, _hostMaskStage, _hostReleased;
    private static readonly byte[] _hostReleasedId = new byte[Players.MaxSlots];
    private static readonly byte[] _hostReleasedWhy = new byte[Players.MaxSlots];
    private static bool _hostModeKnown, _hostModeOn, _hostMaskSeqKnown;
    private static ushort _hostMaskSeq;
    private static bool _staleLogged;

    /// <summary>UpgradeBarrier from the host (client only).</summary>
    public static void OnUpgradeBarrier(NetDataReader r)
    {
        int run = r.GetInt(), stage = r.GetInt();
        ushort seq = r.GetUShort();
        int mask = r.GetUShort() & AllSlots;
        byte flags = r.GetByte();
        int released = 0;
        Span<byte> ids = stackalloc byte[Players.MaxSlots];
        Span<byte> why = stackalloc byte[Players.MaxSlots];
        if (r.AvailableBytes >= 2)
        {
            released = r.GetUShort() & AllSlots;
            for (int s = 0; s < Players.MaxSlots; s++)
            {
                if ((released & (1 << s)) == 0) continue;
                if (r.AvailableBytes < 2) { released &= (1 << s) - 1; break; } // cut short: only the ones read
                ids[s] = r.GetByte();
                why[s] = r.GetByte();
            }
        }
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
            _hostReleased = 0;
            return;
        }
        _staleLogged = false;
        bool wasReleased = LocalReleased;
        _hostMask = mask;
        _hostMaskRun = run;
        _hostMaskStage = stage;
        _hostReleased = released;
        for (int s = 0; s < Players.MaxSlots; s++) { _hostReleasedId[s] = ids[s]; _hostReleasedWhy[s] = why[s]; }
        if (LocalReleased && !wasReleased)
        {
            byte reason = _hostReleasedWhy[Players.MySlot];
            Plugin.StaticLog.LogInfo($"{Tag} The host released our choice #{_localHoldId} ({ReasonName(reason)}): the others play on, we keep choosing without a pause.");
            if (reason == ReleaseLift) CoopSession.Notice(Ui.Loc.Msg("nt.host_unpaused"), 5f);
        }
    }

    private const int AllSlots = (1 << Players.MaxSlots) - 1;

    private static string ReasonName(byte reason) => reason switch
    {
        ReleaseLift => "host's F4",
        ReleaseCap => "time limit",
        ReleaseDown => "down",
        _ => "?",
    };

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
    internal static string Summary() =>
        $"upgradePause={(ModeOn ? "on" : "off")} pending=[{Describe(GlobalMask)}] released=[{Describe(ReleasedMask())}] freezesUs={FreezesUs}";

    /// <summary>Choices still open that no longer hold the match, as this machine knows them.</summary>
    private static int ReleasedMask()
    {
        if (NetworkManager.Role == NetRole.Host)
        {
            int m = 0;
            for (int s = 0; s < Players.MaxSlots; s++) if (Holds[s].Active && Holds[s].Reason != ReleaseNone) m |= 1 << s;
            return m;
        }
        return NetworkManager.Role == NetRole.Client ? _hostReleased : 0;
    }
}
