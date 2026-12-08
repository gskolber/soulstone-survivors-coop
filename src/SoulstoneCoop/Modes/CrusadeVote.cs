using BepInEx.Configuration;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using SoulstoneCoop.Lobby;
using SoulstoneCoop.Net;
using TMPro;
using UnityEngine;

namespace SoulstoneCoop.Modes;

/// <summary>
/// 1.11.0: the next Crusade map is chosen by vote ([Coop] CrusadeMapVote, the host's value counts).
///
/// The map selection (CrusadeMapSelectionPanel) opens on the host as before (its portal, or a guest's portal request).
/// Its options (the active Items' MapId, in order) go to the guests (CrusadeVoteOptions, again after a reroll), and each
/// guest's game opens its own panel (the scene manager's ShowMapSelectionUI coroutine, as the host's F7) showing the
/// host's maps: the guest's own FillOptions draws its maps, then each Item is set up again with the guest's bucket entry
/// (_mapOptionsBucket, the full list of Crusade maps: same art, bosses and loot as on the host) of the host's map.
///
/// A pick on the panel is a vote, on every machine: a click (CrusadeMapSelectionItem.OnPressed, refused and turned into
/// the vote) or the panel's own keys (OnUpdate sets the Item's Pressed itself and selects it in the same call: the
/// postfix sees RequestedSceneLoadForMapId set and undoes the selection, 0x5EF3E0: map id back to empty, IsOpen back on,
/// the panel shown again). The host counts the votes (CrusadeVoteState to everyone after each change) and decides when
/// every player in the run voted, or when [Coop] CrusadeMapVoteSeconds ran out with at least one vote, or when the host
/// picks the map it already voted for. Most votes wins; a tie goes to the host's vote if it's among the tied maps,
/// otherwise to a random one of them. The host's panel then selects the winner itself (its Item's Pressed: the game's
/// own selection, sound and mineral pool), and everything after is 1.9.0's map change: the host's LoadNextScene goes to
/// the guests (CrusadeTransition), whose open panel takes the host's map.
/// The primordial teleport stays the host's decision (it ends the vote); a guest's is refused, as before.
/// Packets:
///   CrusadeVoteOptions (182, host -> clients, ReliableOrdered): session u8 | seconds u8 | count u8 | count * map id str.
///   CrusadeVote (183, guest -> host, ReliableOrdered): session u8 | map id str.
///   CrusadeVoteState (184, host -> clients, ReliableOrdered): session u8 | decided u8 | winner str | count u8 |
///     count * (slot u8 | map id str).
/// </summary>
public static partial class CrusadeSync
{
    internal static ConfigEntry<bool> MapVote = null!;
    internal static ConfigEntry<float> MapVoteSeconds = null!;

    internal static void BindVote(ConfigFile cfg)
    {
        MapVote = cfg.Bind("Coop", "CrusadeMapVote", true,
            "Crusade: the next map is chosen by vote. Every player gets the map selection and clicks a map; most votes " +
            "wins (a tie goes to the host's vote). The host's value counts. Off = only the host chooses, as in 1.9.");
        MapVoteSeconds = cfg.Bind("Coop", "CrusadeMapVoteSeconds", 30f, new ConfigDescription(
            "Crusade map vote (host): after this many seconds the map with the most votes wins, even if not everyone voted " +
            "(with no vote at all, it waits for one). The host can also click its own vote again to decide right away.",
            new AcceptableValueRange<float>(5f, 120f)));
    }

    private const string LabelName = "SoulstoneCoop_Votes";

    // Both sides (the guest's copy of the host's).
    private static bool _vActive;                                    // a vote is running here
    private static byte _vSession;
    private static readonly List<string> VoteOptions = new();        // the ballot, in the host panel's order
    private static readonly Dictionary<byte, string> Votes = new();  // slot -> map id
    private static string? _vWinner;                                 // decided
    private static float _vDeadline;                                 // unscaled time
    // Host.
    private static string _vOptionsKey = "";
    private static float _vNextStatus;
    private static readonly System.Random TieBreak = new();
    // Guest.
    private static bool _gPanelRequested;
    private static string _gPanelKey = "";                           // our panel's maps right after we set them
    // Panel OnUpdate prefix -> postfix.
    private static string _reqBefore = "";
    private static string _labelsKey = "";

    private static bool IsHost => NetworkManager.Role == NetRole.Host;

    /// <summary>A vote is running on this machine's panel.</summary>
    private static bool Voting => _vActive && IsCrusade && CoopSession.Connected;

    private static void ResetVote()
    {
        _vActive = false;
        VoteOptions.Clear();
        Votes.Clear();
        _vWinner = null;
        _vOptionsKey = "";
        _gPanelRequested = false;
        _gPanelKey = "";
        _reqBefore = "";
        _labelsKey = "";
    }

    // =====================================================================================
    // Host
    // =====================================================================================

    /// <summary>Host, the map selection just opened: a vote if there is anyone in the run to vote with.</summary>
    private static bool StartVote()
    {
        if (MapVote == null || !MapVote.Value || !IsHost || !CoopSession.Connected) return false;
        bool anyone = false;
        foreach (var s in Players.Others) if (CoopSession.InRun(s)) { anyone = true; break; }
        if (!anyone) return false;
        ResetVote();
        _vActive = true;
        _vSession++;
        _vDeadline = Time.unscaledTime + MapVoteSeconds.Value;
        Log($"Host: map vote #{_vSession} started ({Where()}, {MapVoteSeconds.Value:F0} s).");
        return true;
    }

    private static List<string> PanelOptions(CrusadeMapSelectionPanel panel)
    {
        var list = new List<string>();
        var items = panel.Items;
        if (items == null) return list;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null || !it.gameObject.activeSelf) continue;
            string id = it.MapId ?? "";
            if (id.Length > 0) list.Add(id);
        }
        return list;
    }

    /// <summary>Who votes: us and every partner whose run is up next to ours.</summary>
    private static List<byte> Voters()
    {
        var list = new List<byte> { Players.MySlot };
        foreach (var s in Players.Others) if (CoopSession.InRun(s)) list.Add(s);
        return list;
    }

    private static void HostVoteTick()
    {
        if (!_vActive) return;
        var panel = Panel;
        if (panel == null || !panel.IsOpen)
        {
            EndVote(panel != null && !string.IsNullOrEmpty(panel.RequestedSceneLoadForMapId) ? $"map selected ({panel.RequestedSceneLoadForMapId})" : "map selection closed");
            return;
        }
        if (!CoopSession.Connected) { EndVote("everyone left"); return; }

        var opts = PanelOptions(panel);
        string key = string.Join("|", opts);
        if (opts.Count > 0 && key != _vOptionsKey)
        {
            bool reroll = _vOptionsKey.Length > 0;
            _vOptionsKey = key;
            VoteOptions.Clear();
            VoteOptions.AddRange(opts);
            Votes.Clear();
            _vWinner = null;
            _vDeadline = Time.unscaledTime + MapVoteSeconds.Value;
            SendOptions();
            SendVoteState();
            Log($"Host: vote #{_vSession} {(reroll ? "options after a reroll" : "options")}: {key}.");
        }
        if (VoteOptions.Count == 0) return;
        UpdateLabels(panel);

        if (_vWinner != null)
        {
            PressWinner(panel);
            return;
        }

        var voters = Voters();
        foreach (var slot in Votes.Keys.ToList()) if (!voters.Contains(slot)) Votes.Remove(slot); // left the run
        bool all = voters.All(Votes.ContainsKey);
        if (all) Decide("everyone voted");
        else if (Time.unscaledTime >= _vDeadline && Votes.Count > 0) Decide("time is up");
        if (Time.unscaledTime >= _vNextStatus)
        {
            _vNextStatus = Time.unscaledTime + 1f;
            ShowStatus();
        }
    }

    private static void Decide(string why)
    {
        var counts = new Dictionary<string, int>();
        foreach (var v in Votes.Values) counts[v] = counts.TryGetValue(v, out int n) ? n + 1 : 1;
        if (counts.Count == 0) return;
        int best = counts.Values.Max();
        var tied = VoteOptions.Where(o => counts.TryGetValue(o, out int n) && n == best).ToList();
        string winner = Votes.TryGetValue(Players.MySlot, out var mine) && tied.Contains(mine) ? mine
            : tied[TieBreak.Next(tied.Count)]; // not UnityEngine.Random: the game's own draws stay as they were
        _vWinner = winner;
        SendVoteState();
        ShowStatus();
        Log($"Host: vote #{_vSession} decided ({why}): {winner} with {best} vote(s) [{Tally()}].");
    }

    /// <summary>The winner goes through the game's own selection (Item.Pressed, consumed by the panel's OnUpdate; set
    /// again until it takes: the panel ignores a press while it's still appearing).</summary>
    private static void PressWinner(CrusadeMapSelectionPanel panel)
    {
        if (!string.IsNullOrEmpty(panel.RequestedSceneLoadForMapId)) return;
        var items = panel.Items;
        if (items == null) return;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null || !it.gameObject.activeSelf || it.MapId != _vWinner) continue;
            it.Pressed = true;
            return;
        }
        Log($"Host: the vote's winner {_vWinner} is no longer on the panel - voting again.");
        _vWinner = null;
        Votes.Clear();
        _vOptionsKey = "";
    }

    private static void EndVote(string why)
    {
        if (!_vActive) return;
        Log($"Vote #{_vSession} over: {why} [{Tally()}].");
        _vActive = false;
        _labelsKey = "";
        var panel = Panel;
        if (panel != null) HideLabels(panel);
    }

    private static string Tally() => string.Join(", ", Votes.Select(kv => $"{SlotName(kv.Key)}={kv.Value}"));

    private static void SendOptions()
    {
        var w = new NetDataWriter();
        w.Put((byte)PacketType.CrusadeVoteOptions);
        w.Put(_vSession);
        w.Put((byte)Mathf.Clamp(Mathf.CeilToInt(_vDeadline - Time.unscaledTime), 0, 255));
        w.Put((byte)Math.Min(VoteOptions.Count, 255));
        for (int i = 0; i < VoteOptions.Count && i < 255; i++) w.Put(VoteOptions[i]);
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
    }

    private static void SendVoteState()
    {
        if (!CoopSession.Connected) return;
        var w = new NetDataWriter();
        w.Put((byte)PacketType.CrusadeVoteState);
        w.Put(_vSession);
        w.Put(_vWinner != null);
        w.Put(_vWinner ?? "");
        w.Put((byte)Math.Min(Votes.Count, 255));
        foreach (var kv in Votes) { w.Put(kv.Key); w.Put(kv.Value); }
        NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>Host: a guest's vote.</summary>
    public static void OnVote(NetDataReader r)
    {
        byte session = r.GetByte();
        string map = r.GetString();
        if (!IsHost || !_vActive || session != _vSession || _vWinner != null) return;
        byte from = PacketRouter.From;
        if (!VoteOptions.Contains(map) || !CoopSession.InRun(from)) return;
        Votes[from] = map;
        SendVoteState();
        Log($"Host: {CoopSession.NameOf(from)} votes for {map} [{Tally()}].");
        _vNextStatus = 0f;
    }

    // =====================================================================================
    // Guest
    // =====================================================================================

    public static void OnVoteOptions(NetDataReader r)
    {
        byte session = r.GetByte();
        int seconds = r.GetByte();
        int n = r.GetByte();
        var opts = new List<string>();
        for (int i = 0; i < n; i++) opts.Add(r.GetString());
        if (NetworkManager.Role != NetRole.Client || !IsCrusade || !CoopSession.LocalInRun || CoopSession.StageTransition) return;
        bool sameSession = _vActive && session == _vSession;
        if (!sameSession) ResetVote();
        _vActive = true;
        _vSession = session;
        VoteOptions.Clear();
        VoteOptions.AddRange(opts);
        Votes.Clear();
        _vWinner = null;
        _vDeadline = Time.unscaledTime + seconds;
        _labelsKey = "";
        Log($"Guest: map vote #{session}: {string.Join("|", opts)} ({seconds} s).");
        var panel = Panel;
        if (panel != null && panel.IsOpen) ApplyHostOptions(panel);
        else OpenGuestPanel();
        ShowStatus();
    }

    public static void OnVoteState(NetDataReader r)
    {
        byte session = r.GetByte();
        bool decided = r.GetBool();
        string winner = r.GetString();
        int n = r.GetByte();
        var votes = new Dictionary<byte, string>();
        for (int i = 0; i < n; i++) { byte s = r.GetByte(); votes[s] = r.GetString(); }
        if (NetworkManager.Role != NetRole.Client || !_vActive || session != _vSession) return;
        Votes.Clear();
        foreach (var kv in votes) Votes[kv.Key] = kv.Value;
        bool was = _vWinner != null;
        _vWinner = decided ? winner : null;
        if (decided && !was) Log($"Guest: vote #{session} decided by the host: {winner} [{Tally()}].");
        _vNextStatus = 0f;
        ShowStatus();
    }

    /// <summary>Guest: our own map selection, opened by the scene's own coroutine (as the host's F7). It waits for a
    /// map like the host's does; the host's map comes with CrusadeTransition (OnTransition hands it to the open panel).</summary>
    private static void OpenGuestPanel()
    {
        if (_gPanelRequested || CoopSession.StageTransition) return;
        _gPanelRequested = true;
        try
        {
            var map = Map;
            if (map != null) { map.StartCoroutine(map.ShowMapSelectionUI()); Log("Guest: our map selection opened for the vote (Crusade map)."); return; }
            var cave = Cave;
            if (cave != null) { cave.StartCoroutine(cave.ShowMapSelectionUI()); Log("Guest: our map selection opened for the vote (goblin cave)."); return; }
            var lobby = LobbyGm;
            if (lobby != null) { lobby.StartCoroutine(lobby.ShowMapSelectionUI()); Log("Guest: our map selection opened for the vote (lobby)."); return; }
            Plugin.StaticLog.LogWarning("[SoulstoneCoop][crusade] Guest: no Crusade scene manager here - can't show the map vote.");
        }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop][crusade] Guest: opening the map vote: {ex}"); }
    }

    /// <summary>Guest: our panel's Items show the host's maps (our own draw is replaced), in the host's order.</summary>
    private static void ApplyHostOptions(CrusadeMapSelectionPanel panel)
    {
        var items = panel.Items;
        if (items == null || VoteOptions.Count == 0) return;
        var bucket = panel._mapOptionsBucket;
        int missing = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == null) continue;
            if (i >= VoteOptions.Count)
            {
                if (it.gameObject.activeSelf) it.gameObject.SetActive(false);
                continue;
            }
            string want = VoteOptions[i];
            if (it.MapId != want)
            {
                MapOption? opt = null;
                if (bucket != null)
                    for (int k = 0; k < bucket.Count && opt == null; k++)
                    {
                        var o = bucket[k];
                        if (o != null && o.MapId == want) opt = o;
                    }
                if (opt != null) it.Setup(opt);
                else { it.MapId = want; missing++; }
            }
            it.Pressed = false;
            if (!it.gameObject.activeSelf) it.gameObject.SetActive(true);
        }
        _gPanelKey = string.Join("|", PanelOptions(panel));
        _labelsKey = "";
        Log($"Guest: our map selection shows the host's maps {string.Join("|", VoteOptions)}" +
            $"{(missing > 0 ? $" ({missing} not in our map list: shown with our own art)" : "")}.");
    }

    /// <summary>Postfix of CrusadeMapSelectionPanel.FillOptions: on a voting guest, the host's maps instead of ours.</summary>
    internal static void AfterFillOptions(CrusadeMapSelectionPanel panel)
    {
        if (NetworkManager.Role != NetRole.Client || !Voting || panel == null) return;
        ApplyHostOptions(panel);
    }

    private static void GuestVoteTick()
    {
        if (!_vActive) return;
        if (!CoopSession.Connected || !IsCrusade) { ResetVote(); return; }
        var panel = Panel;
        if (panel != null && panel.IsOpen)
        {
            // Our panel drew its own maps after the options came (a late FillOptions): the host's again.
            if (VoteOptions.Count > 0 && string.Join("|", PanelOptions(panel)) != _gPanelKey) ApplyHostOptions(panel);
            UpdateLabels(panel);
        }
        if (Time.unscaledTime >= _vNextStatus)
        {
            _vNextStatus = Time.unscaledTime + 1f;
            ShowStatus();
        }
    }

    // =====================================================================================
    // Both: votes from the panel, labels, status line
    // =====================================================================================

    /// <summary>Our player picked a map on the panel (click or keys).</summary>
    private static void CastLocalVote(string map, string how)
    {
        if (!VoteOptions.Contains(map) || _vWinner != null) return;
        if (IsHost)
        {
            if (Votes.TryGetValue(Players.MySlot, out var had) && had == map)
            {
                Log($"Host: picked {map} again ({how}) - deciding now.");
                Decide("the host decided");
                return;
            }
            Votes[Players.MySlot] = map;
            SendVoteState();
            Log($"Host: our vote is {map} ({how}) [{Tally()}].");
        }
        else
        {
            Votes[Players.MySlot] = map; // shown here until the host's tally comes back
            var w = new NetDataWriter();
            w.Put((byte)PacketType.CrusadeVote);
            w.Put(_vSession);
            w.Put(map);
            NetworkManager.Send(w, DeliveryMethod.ReliableOrdered);
            Log($"Guest: our vote is {map} ({how}).");
        }
        _labelsKey = "";
        _vNextStatus = 0f;
        ShowStatus();
    }

    /// <summary>Prefix of CrusadeMapSelectionItem.OnPressed (a click). False = not selected (it was a vote, or a guest
    /// pick outside a vote).</summary>
    internal static bool OnItemPressed(CrusadeMapSelectionItem item)
    {
        if (item == null || !IsCrusade) return true;
        if (Voting)
        {
            if (_vWinner != null) return false; // decided: the host's panel is selecting the winner by itself
            CastLocalVote(item.MapId ?? "", "click");
            return false;
        }
        return AllowPanelButton("a map");
    }

    /// <summary>Prefix of CrusadeMapSelectionPanel.OnUpdate.</summary>
    internal static void BeforePanelUpdate(CrusadeMapSelectionPanel panel)
    {
        _reqBefore = panel != null ? panel.RequestedSceneLoadForMapId ?? "" : "";
    }

    /// <summary>Postfix of CrusadeMapSelectionPanel.OnUpdate: the panel selected a map in this call (its keys set an
    /// Item's Pressed and selected it right away). In a vote that's our vote: the selection is undone.</summary>
    internal static void AfterPanelUpdate(CrusadeMapSelectionPanel panel)
    {
        if (panel == null || _reqBefore.Length > 0 || !Voting) return;
        string now = panel.RequestedSceneLoadForMapId ?? "";
        if (now.Length == 0) return;
        if (IsHost)
        {
            if (_vWinner != null && now == _vWinner) { EndVote($"{now} selected"); return; }
            if (!VoteOptions.Contains(now)) { EndVote($"the host took {now} (primordial teleport)"); return; }
        }
        if (_vWinner == null && VoteOptions.Contains(now)) CastLocalVote(now, "keys");
        // Undo what the selection did (0x5EF3E0): the panel stays up and its coroutine keeps waiting.
        panel.RequestedSceneLoadForMapId = "";
        panel.IsOpen = true;
        try { if (panel.MyAnimationGroup != null) panel.MyAnimationGroup.SetTargetVisibility(1f); }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][crusade] Map vote: showing the panel again: {ex.Message}"); }
    }

    private static string SlotName(byte slot) => slot == Players.MySlot ? Ui.Loc.T("ui.you") : CoopSession.NameOf(slot);

    /// <summary>A map's name as our panel shows it (its title label), else its id.</summary>
    private static string MapName(string map)
    {
        try
        {
            var panel = Panel;
            var items = panel != null ? panel.Items : null;
            if (items != null)
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (it == null || it.MapId != map) continue;
                    var t = it.MapTitleLabel != null && it.MapTitleLabel.Label != null ? it.MapTitleLabel.Label.Text : null;
                    string s = t != null ? t.text ?? "" : "";
                    if (s.Trim().Length > 0) return s.Trim();
                }
        }
        catch { }
        return map;
    }

    private static void ShowStatus()
    {
        if (!_vActive) return;
        if (_vWinner != null)
        {
            int n = Votes.Values.Count(v => v == _vWinner);
            CoopSession.Notice(Ui.Loc.Msg("nt.vote_decided", ("map", MapName(_vWinner)), ("n", n)), 5f);
            return;
        }
        int voters = IsHost ? Voters().Count : Math.Max(Votes.Count, 1 + Players.Others.Count(s => CoopSession.InRun(s)));
        int left = Mathf.Max(0, Mathf.CeilToInt(_vDeadline - Time.unscaledTime));
        string text = Ui.Loc.Msg("nt.vote_status", ("n", Votes.Count), ("total", voters), ("s", left));
        if (Votes.TryGetValue(Players.MySlot, out var mine)) text += " | " + Ui.Loc.Msg("nt.vote_mine", ("map", MapName(mine)));
        if (IsHost && Votes.ContainsKey(Players.MySlot)) text += " | " + Ui.Loc.Msg("nt.vote_host_hint");
        else if (IsHost && left == 0) text += " | " + Ui.Loc.Msg("nt.vote_waiting_host");
        CoopSession.Notice(text, 1.6f);
    }

    /// <summary>Over each map of the panel: how many voted for it, and who.</summary>
    private static void UpdateLabels(CrusadeMapSelectionPanel panel)
    {
        string key = $"{_vWinner}|{Tally()}|{string.Join("|", VoteOptions)}";
        if (key == _labelsKey) return;
        _labelsKey = key;
        try
        {
            var items = panel.Items;
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it == null || !it.gameObject.activeSelf) continue;
                string map = it.MapId ?? "";
                var names = Votes.Where(kv => kv.Value == map).Select(kv => SlotName(kv.Key)).ToList();
                var label = LabelOf(it);
                if (label == null) continue;
                bool win = _vWinner != null && _vWinner == map; // the game's font may lack symbols: the winner is green
                label.text = names.Count == 0 ? ""
                    : $"<color={(win ? "#7CFC00" : "#FFC700")}>{Ui.Loc.Msg("vote.count", ("n", names.Count))}</color>\n<size=75%>{string.Join(", ", names)}</size>";
                if (!label.gameObject.activeSelf) label.gameObject.SetActive(true);
            }
        }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][crusade] Map vote labels: {ex.Message}"); }
    }

    private static TextMeshProUGUI? LabelOf(CrusadeMapSelectionItem item)
    {
        var t = item.transform.Find(LabelName);
        if (t != null) return t.GetComponent<TextMeshProUGUI>();
        var rt = item.transform.TryCast<RectTransform>();
        if (rt == null) return null;
        var label = Ui.GameLook.Text(rt, LabelName, "", 30f, TextAlignmentOptions.Bottom);
        var lrt = label.rectTransform;
        lrt.anchorMin = new Vector2(0f, 1f);
        lrt.anchorMax = new Vector2(1f, 1f);
        lrt.pivot = new Vector2(0.5f, 0f);
        lrt.anchoredPosition = new Vector2(0f, 10f);
        lrt.sizeDelta = new Vector2(0f, 80f);
        try { label.outlineWidth = 0.25f; label.outlineColor = new Color32(0, 0, 0, 255); } catch { }
        return label;
    }

    private static void HideLabels(CrusadeMapSelectionPanel panel)
    {
        try
        {
            var items = panel.Items;
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var t = items[i] != null ? items[i].transform.Find(LabelName) : null;
                if (t != null && t.gameObject.activeSelf) t.gameObject.SetActive(false);
            }
        }
        catch { }
    }

    private static void VoteTick()
    {
        try
        {
            if (IsHost) HostVoteTick();
            else if (NetworkManager.Role == NetRole.Client) GuestVoteTick();
        }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop][crusade] Map vote: {ex}"); }
    }

    /// <summary>Guest, the host's map came while our panel is open: the mineral pool the panel would have set for it
    /// (0x5EF496: GameManagerUtil.CrusadeMineralPool = the picked Item's loot).</summary>
    private static void TakeMineralPoolOf(CrusadeMapSelectionPanel panel, string map)
    {
        try
        {
            var items = panel.Items;
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it == null || it.MapId != map) continue;
                GameManagerUtil.CrusadeMineralPool = new CrusadeMineralPool { AvailableLoot = it.AvaiableLoot };
                return;
            }
        }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][crusade] Guest: mineral pool of {map}: {ex.Message}"); }
    }

    /// <summary>Patched by hand (Plugin.Load): a failure only turns the vote off.</summary>
    internal static void ApplyVotePatches(Harmony harmony)
    {
        int ok = 0;
        try
        {
            harmony.Patch(AccessTools.Method(typeof(CrusadeMapSelectionPanel), nameof(CrusadeMapSelectionPanel.OnUpdate)),
                prefix: new HarmonyMethod(typeof(CrusadeVotePanelUpdatePatch), nameof(CrusadeVotePanelUpdatePatch.Prefix)),
                postfix: new HarmonyMethod(typeof(CrusadeVotePanelUpdatePatch), nameof(CrusadeVotePanelUpdatePatch.Postfix)));
            ok++;
        }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop][crusade] Map vote: could not patch the panel's OnUpdate (its keys select right away): {ex.Message}"); }
        try
        {
            harmony.Patch(AccessTools.Method(typeof(CrusadeMapSelectionPanel), nameof(CrusadeMapSelectionPanel.FillOptions)),
                postfix: new HarmonyMethod(typeof(CrusadeVoteFillOptionsPatch), nameof(CrusadeVoteFillOptionsPatch.Postfix)));
            ok++;
        }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop][crusade] Map vote: could not patch FillOptions (guests see their own maps): {ex.Message}"); }
        Log($"Map vote patches: {ok}/2.");
    }
}

public static class CrusadeVotePanelUpdatePatch
{
    public static void Prefix(CrusadeMapSelectionPanel __instance)
    {
        try { CrusadeSync.BeforePanelUpdate(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrusadeVotePanelUpdatePatch.Prefix: {ex.Message}"); }
    }

    public static void Postfix(CrusadeMapSelectionPanel __instance)
    {
        try { CrusadeSync.AfterPanelUpdate(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrusadeVotePanelUpdatePatch.Postfix: {ex.Message}"); }
    }
}

public static class CrusadeVoteFillOptionsPatch
{
    public static void Postfix(CrusadeMapSelectionPanel __instance)
    {
        try { CrusadeSync.AfterFillOptions(__instance); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop] CrusadeVoteFillOptionsPatch: {ex.Message}"); }
    }
}
