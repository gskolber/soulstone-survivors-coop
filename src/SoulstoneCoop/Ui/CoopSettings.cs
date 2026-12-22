using BepInEx.Configuration;
using SoulstoneCoop.Lobby;
using SoulstoneCoop.Net;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Style = SoulstoneCoop.Ui.GameLook.Style;

namespace SoulstoneCoop.Ui;

/// <summary>
/// 1.12.0: the "Settings" view of the Co-op panel (CoopUi): the player-facing [Coop], [Gameplay] and [Updates] options
/// of BepInEx/config/com.kolber.soulstonecoop.cfg, so nobody has to edit the file (docs/menu-config-notas.md).
/// - Two columns: "For everyone (host)", the options whose host value decides for the whole session, and "Only for
///   you". A guest doesn't get the first column (its own values there don't count): a note says the host's apply.
/// - Every control writes the same ConfigEntry the mod reads (entry.Value, which clamps to its AcceptableValueRange,
///   then ConfigFile.Save()), and the file is read again each time the view opens, so editing it by hand still works.
/// - They're all read where they're used, so a change applies at once, except CheckForUpdates (read at startup: "next
///   launch") and MaxPlayers / LobbyType (the session and the Steam lobby are made with them: "next time you host",
///   locked while connected).
/// - Controls: a checkbox for on/off, "&lt; value &gt;" for lists and stepped numbers (a value typed by hand between
///   two steps is shown as is; the arrows go to the next step). Mouse: hover a row for its description, click the row
///   (toggle / next value) or the arrows. Keyboard and gamepad: up/down (arrows, D-pad, left stick) pick a row,
///   left/right change it, Enter / Space / A toggles, Esc / B goes back to the lobby view (CoopUi.BeforeQuitPanelOpen).
///   The picked row is also the EventSystem's selection, so a submit can't reach a game button under the panel.
/// Nothing here runs in a match: the panel only exists in the main menu.
/// </summary>
internal static class CoopSettings
{
    private const string Gold = "#FFC700", Muted = "#BEB4A5";
    private const float RowH = 48f, RowStep = 52f, RowsY = 122f;
    private const float L = 50f, LW = 520f, R = 620f, RW = 530f; // CoopUi's two columns
    private const float CtrlW = 186f;                             // value + arrows, right side of a row

    private sealed class Opt
    {
        public string Key = "";
        public bool Host;                       // the host's value counts: hidden for a guest
        public Func<bool>? Check;               // on/off: a checkbox
        public Func<string>? Text;              // lists and numbers: the value as shown
        public Action<int> Step = _ => { };     // +1 / -1 (on/off toggles either way)
        public Func<bool>? Needs;               // false: dimmed, can't change (the option it belongs to is off)
        public string? Hint;                    // sub line ("next launch")
        public bool SessionLocked;              // can't change while connected
        // widgets
        public RectTransform Rt = null!;
        public Image Bg = null!, Pointer = null!, Box = null!;
        public TextMeshProUGUI Name = null!, Sub = null!, Value = null!;
        public CanvasGroup Ctrl = null!;
        public float TextW;
        public string State = "";
    }

    private static readonly List<Opt> _opts = new();
    private static readonly List<(TextMeshProUGUI Text, string Key)> _labels = new();
    private static RectTransform? _view, _main;
    private static Button? _toggle;
    private static TextMeshProUGUI? _toggleLabel, _desc, _guestNote, _hostHeader;
    private static RectTransform? _guestBox;
    private static bool _shown, _failed;
    private static int _focus = -1, _locVersion = -1, _activatedFrame = -1, _heldDir;
    private static float _refreshTimer, _repeatAt;
    private static Vector2 _lastMouse;
    private static CanvasGroup? _optionsGroup;
    private static string _lastDesc = "";

    /// <summary>The settings view is up (in place of the lobby view).</summary>
    internal static bool Shown => _shown;

    // ---------------- debug hooks (UiShot) ----------------
    internal static void DebugShow(bool on) { if (_shown != on) Show(on); }
    internal static void DebugFocus(int i) { if (_shown) SetFocus(i, select: true); }
    /// <summary>As the row's arrow: this writes the .cfg (UiShot steps it back right after).</summary>
    internal static void DebugStep(int i, int d) { if (_shown && i >= 0 && i < _opts.Count) Change(_opts[i], d); }

    // ---------------- build ----------------

    /// <summary>Called by CoopUi.BuildPanel: the view over the window and the Settings / Back button, bottom right in
    /// both views. <paramref name="main"/> is the lobby view it takes turns with.</summary>
    internal static void Build(RectTransform win, RectTransform main)
    {
        _opts.Clear();
        _labels.Clear();
        _shown = false;
        _focus = -1;
        _main = main;
        try
        {
            _view = GameLook.Rect(win, "Settings");
            GameLook.Stretch(_view, 0f, 0f, 0f, 0f);

            _hostHeader = Header(_view, "Header-Host", "set.sec_host", L, 66f, LW);
            Header(_view, "Header-You", "set.sec_you", R, 66f, RW);

            // For everyone: the host's value counts.
            Add(Bool("upgrade_pause", true, UpgradePause.Enabled));
            Add(Number("upgrade_max", true, UpgradePause.MaxSeconds, new[] { 0f, 15f, 30f, 45f, 60f, 90f, 120f, 180f, 300f },
                v => v <= 0f ? Loc.T("set.no_limit") : Seconds(v)), () => UpgradePause.Enabled.Value);
            Add(Bool("shared_xp", true, Loot.LootSync.SharedXpBonus));
            Add(Bool("map_vote", true, Modes.CrusadeSync.MapVote));
            Add(Number("vote_time", true, Modes.CrusadeSync.MapVoteSeconds, new[] { 10f, 15f, 20f, 30f, 45f, 60f, 90f, 120f }, Seconds),
                () => Modes.CrusadeSync.MapVote.Value);
            Add(Bool("rejoin", true, Plugin.AllowRejoin));
            var max = Add(Count("max_players", true, Plugin.MaxPlayers));
            var lobby = Add(Choice("lobby", true, Plugin.LobbyType,
                new[] { Plugin.SteamLobbyType.FriendsOnly, Plugin.SteamLobbyType.Public, Plugin.SteamLobbyType.Private },
                t => Loc.T(t switch
                {
                    Plugin.SteamLobbyType.Public => "set.lobby_public",
                    Plugin.SteamLobbyType.Private => "set.lobby_private",
                    _ => "set.lobby_friends",
                })));
            foreach (var o in new[] { max, lobby }) if (o != null) { o.Hint = "set.next_host"; o.SessionLocked = true; }
            Add(Number("enemy_scale", true, Plugin.EnemyScalePerPlayer, new[] { 0f, 0.1f, 0.25f, 0.5f, 0.75f, 1f, 1.5f, 2f }, Percent));
            Add(Number("chest_speed", true, Plugin.ChestOpenBonusPerPlayer, new[] { 0f, 0.25f, 0.5f, 0.75f, 1f, 1.5f, 2f }, Percent));

            // Only for you.
            Add(Bool("party_hud", false, PartyHud.Enabled));
            Add(Bool("team_xp", false, TeamXpHud.Enabled));
            Add(Bool("hold_dash", false, DashRepeat.Enabled));
            Add(Choice("levelup_pos", false, LevelUpOverlay.Position,
                new[] { LevelUpOverlayPosition.Top, LevelUpOverlayPosition.Bottom, LevelUpOverlayPosition.BottomLeft, LevelUpOverlayPosition.BottomRight },
                p => Loc.T(p switch
                {
                    LevelUpOverlayPosition.Bottom => "set.pos_bottom",
                    LevelUpOverlayPosition.BottomLeft => "set.pos_bottom_left",
                    LevelUpOverlayPosition.BottomRight => "set.pos_bottom_right",
                    _ => "set.pos_top",
                })));
            Add(Bool("end_run", false, Plugin.EndRunWhenHostLeaves));
            Add(Number("fx_range", false, Plugin.ReplicaCastRadius, new[] { 0f, 30f, 45f, 60f, 90f, 120f, 200f },
                v => v <= 0f ? Loc.T("set.no_limit") : v.ToString("0")));
            var upd = Add(Bool("updates", false, UpdateCheck.Enabled));
            if (upd != null) upd.Hint = "set.next_launch";

            int host = 0, you = 0;
            foreach (var o in _opts)
            {
                if (o.Host) MakeRow(o, L, RowsY + host++ * RowStep, LW);
                else MakeRow(o, R, RowsY + you++ * RowStep, RW);
            }

            // A guest: what the host decides isn't theirs to see or change.
            _guestBox = GameLook.Img(_view, "Guest-Note", "Menu_Frame_Transparent", null, new Color(0f, 0f, 0f, 0.35f)).rectTransform;
            GameLook.TopLeft(_guestBox, L, RowsY, LW, 120f);
            _guestNote = GameLook.Text(_guestBox, "Text", "", 25f, TextAlignmentOptions.Center);
            _guestNote.enableWordWrapping = true;
            GameLook.AutoSize(_guestNote, 25f, 0.65f);
            GameLook.Stretch(_guestNote.rectTransform, 24f, 14f, 24f, 14f);
            _guestBox.gameObject.SetActive(false);

            // The picked row's description, under the "only for you" column.
            var descBox = GameLook.Img(_view, "Description", "Menu_Frame_Transparent", null, new Color(0f, 0f, 0f, 0.35f)).rectTransform;
            float descY = RowsY + you * RowStep + 12f;
            GameLook.TopLeft(descBox, R, descY, RW, 654f - descY);
            _desc = GameLook.Text(descBox, "Text", "", 24f, TextAlignmentOptions.TopLeft);
            _desc.enableWordWrapping = true;
            GameLook.AutoSize(_desc, 24f, 0.65f);
            GameLook.Stretch(_desc.rectTransform, 22f, 14f, 22f, 14f);

            _toggle = GameLook.Button(win, "Settings-Button", Style.Secondary, Loc.T("set.button"), OnToggle, 26f);
            _toggleLabel = _toggle.GetComponentInChildren<TextMeshProUGUI>(true);
            var trt = _toggle.GetComponent<RectTransform>();
            trt.anchorMin = trt.anchorMax = trt.pivot = new Vector2(1f, 0f);
            trt.anchoredPosition = new Vector2(-46f, 26f);
            trt.sizeDelta = new Vector2(220f, 52f);

            _view.gameObject.SetActive(false);
            _locVersion = -1;
        }
        catch (Exception ex)
        {
            _failed = true;
            if (_view != null) _view.gameObject.SetActive(false);
            if (_toggle != null) _toggle.gameObject.SetActive(false);
            Plugin.StaticLog.LogError($"[SoulstoneCoop][settings] Settings view not built: {ex}");
        }
    }

    private static Opt? Add(Opt? o, Func<bool>? needs = null)
    {
        if (o == null) return null; // an entry that didn't bind: no row
        o.Needs = needs;
        _opts.Add(o);
        return o;
    }

    private static Opt? Bool(string key, bool host, ConfigEntry<bool>? e) => e == null ? null : new Opt
    {
        Key = key, Host = host,
        Check = () => e.Value,
        Step = _ => Set(e, !e.Value),
    };

    /// <summary>Whole number, one by one inside its AcceptableValueRange, round to the other end.</summary>
    private static Opt? Count(string key, bool host, ConfigEntry<int>? e)
    {
        if (e is not { Description.AcceptableValues: AcceptableValueRange<int> range }) return null;
        int min = range.MinValue, max = range.MaxValue;
        return new Opt
        {
            Key = key, Host = host,
            Text = () => e.Value.ToString(),
            Step = d => Set(e, e.Value + d > max ? min : e.Value + d < min ? max : e.Value + d),
        };
    }

    private static Opt? Choice<T>(string key, bool host, ConfigEntry<T>? e, T[] values, Func<T, string> show) where T : struct, Enum => e == null ? null : new Opt
    {
        Key = key, Host = host,
        Text = () => show(e.Value),
        Step = d =>
        {
            int i = Array.IndexOf(values, e.Value);
            Set(e, values[i < 0 ? (d > 0 ? 0 : values.Length - 1) : (i + d + values.Length) % values.Length]);
        },
    };

    /// <summary>Stepped number: the next step above (below) the value, round to the other end. Only the steps inside
    /// the entry's AcceptableValueRange, if it has one.</summary>
    private static Opt? Number(string key, bool host, ConfigEntry<float>? e, float[] steps, Func<float, string> show)
    {
        if (e == null) return null;
        if (e.Description.AcceptableValues is AcceptableValueRange<float> range)
            steps = Array.FindAll(steps, s => s >= range.MinValue && s <= range.MaxValue);
        if (steps.Length == 0) return null;
        return new Opt
        {
            Key = key, Host = host,
            Text = () => show(e.Value),
            Step = d =>
            {
                float v = e.Value, to = d > 0 ? steps[0] : steps[steps.Length - 1];
                if (d > 0) { foreach (var s in steps) if (s > v + 0.001f) { to = s; break; } }
                else for (int i = steps.Length - 1; i >= 0; i--) if (steps[i] < v - 0.001f) { to = steps[i]; break; }
                Set(e, to);
            },
        };
    }

    private static string Seconds(float v) => Loc.T("set.seconds", ("n", v.ToString("0")));
    private static string Percent(float v) => v <= 0f ? Loc.T("set.off") : $"+{Mathf.RoundToInt(v * 100f)}%";

    private static void Set<T>(ConfigEntry<T> e, T value)
    {
        if (EqualityComparer<T>.Default.Equals(e.Value, value)) return;
        e.Value = value; // clamped to its AcceptableValueRange; saved (SaveOnConfigSet) and saved again below
        try { e.ConfigFile.Save(); }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][settings] Saving the config: {ex.Message}"); }
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][settings] [{e.Definition.Section}] {e.Definition.Key} = {e.Value}");
    }

    /// <summary>Section title on the game's list-title band (as CoopUi.Header).</summary>
    private static TextMeshProUGUI Header(RectTransform parent, string name, string key, float x, float y, float w)
    {
        var band = GameLook.Img(parent, name, "UI_Frame_Title_list", Image.Type.Simple, new Color(0f, 0f, 0f, 0.4f)).rectTransform;
        GameLook.TopLeft(band, x - 10f, y, w + 20f, 46f);
        var t = GameLook.Text(band, "Label", Loc.T(key), 32f, TextAlignmentOptions.MidlineLeft);
        GameLook.AutoSize(t, 32f);
        GameLook.Stretch(t.rectTransform, 22f, 2f, 22f, 2f);
        _labels.Add((t, key));
        return t;
    }

    /// <summary>A row like the lobby's player rows: the name (and a hint under it) on the left, the checkbox or
    /// "&lt; value &gt;" on the right, the game's objective marker in front of the picked one.</summary>
    private static void MakeRow(Opt o, float x, float y, float w)
    {
        o.Bg = GameLook.Img(_view!, $"Option-{o.Key}", "Craft_Background_List_Frame", Image.Type.Simple, new Color(0f, 0f, 0f, 0.5f));
        o.Bg.raycastTarget = true;
        o.Rt = o.Bg.rectTransform;
        GameLook.TopLeft(o.Rt, x, y, w, RowH);
        var row = o.Rt.gameObject.AddComponent<Button>();
        row.transition = Selectable.Transition.None;
        row.navigation = new Navigation { mode = Navigation.Mode.None };
        row.onClick.AddListener((UnityEngine.Events.UnityAction)new Action(() => Guard(() => Activate(o), o.Key)));

        o.Pointer = GameLook.Img(o.Rt, "Pointer", "UI_Objective_Check", Image.Type.Simple, new Color(1f, 0.78f, 0.25f, 1f));
        o.Pointer.preserveAspect = true;
        GameLook.TopLeft(o.Pointer.rectTransform, 12f, (RowH - 22f) / 2f, 22f, 22f);
        o.Pointer.enabled = false;

        o.TextW = w - 40f - CtrlW - 16f;
        o.Name = GameLook.Text(o.Rt, "Name", "", 24f, TextAlignmentOptions.MidlineLeft);
        GameLook.AutoSize(o.Name, 24f, 0.6f);
        o.Sub = GameLook.Text(o.Rt, "Hint", "", 18f, TextAlignmentOptions.TopLeft);
        GameLook.AutoSize(o.Sub, 18f, 0.75f);
        GameLook.TopLeft(o.Sub.rectTransform, 40f, 25f, o.TextW, 22f);
        Layout(o, false);

        var ctrl = GameLook.Rect(o.Rt, "Control");
        GameLook.TopLeft(ctrl, w - CtrlW - 14f, 0f, CtrlW, RowH);
        o.Ctrl = ctrl.gameObject.AddComponent<CanvasGroup>();
        o.Ctrl.blocksRaycasts = true;
        if (o.Check != null)
        {
            o.Box = GameLook.Img(ctrl, "Checkbox", "Check_Options", Image.Type.Simple, new Color(0f, 0f, 0f, 0.6f));
            o.Box.preserveAspect = true;
            GameLook.TopLeft(o.Box.rectTransform, (CtrlW - 36f) / 2f, (RowH - 36f) / 2f, 36f, 36f);
        }
        else
        {
            Arrow(ctrl, o, -1, 0f);
            Arrow(ctrl, o, +1, CtrlW - 26f);
            o.Value = GameLook.Text(ctrl, "Value", "", 23f, TextAlignmentOptions.Center);
            GameLook.AutoSize(o.Value, 23f, 0.6f);
            GameLook.TopLeft(o.Value.rectTransform, 28f, 4f, CtrlW - 56f, RowH - 8f);
        }
        _labels.Add((o.Name, $"opt.{o.Key}"));
    }

    /// <summary>The name centered in the row, or above its hint.</summary>
    private static void Layout(Opt o, bool hint)
    {
        if (hint) GameLook.TopLeft(o.Name.rectTransform, 40f, 1f, o.TextW, 26f);
        else GameLook.TopLeft(o.Name.rectTransform, 40f, 4f, o.TextW, RowH - 8f);
        o.Sub.gameObject.SetActive(hint);
    }

    /// <summary>The game's mode-selection chevron (flipped for "previous"), a plain button that brightens on hover.</summary>
    private static void Arrow(RectTransform parent, Opt o, int dir, float x)
    {
        var rt = GameLook.Rect(parent, dir < 0 ? "Prev" : "Next");
        GameLook.TopLeft(rt, x, (RowH - 32f) / 2f, 26f, 32f);
        var img = rt.gameObject.AddComponent<Image>();
        var sp = GameLook.Sprite("GameMode_Arrow");
        if (sp != null) { img.sprite = sp; img.preserveAspect = true; }
        else img.color = new Color(1f, 0.78f, 0.25f, 1f);
        if (dir < 0) rt.localScale = new Vector3(-1f, 1f, 1f);
        var b = rt.gameObject.AddComponent<Button>();
        b.targetGraphic = img;
        b.navigation = new Navigation { mode = Navigation.Mode.None };
        var cb = b.colors;
        cb.normalColor = new Color(0.82f, 0.82f, 0.82f, 1f);
        cb.highlightedColor = Color.white;
        cb.selectedColor = cb.normalColor;
        cb.pressedColor = new Color(1f, 0.9f, 0.6f, 1f);
        b.colors = cb;
        // The row takes the selection back from the arrow: Enter then goes to the row, once (Activate).
        b.onClick.AddListener((UnityEngine.Events.UnityAction)new Action(() => Guard(() =>
        {
            SetFocus(_opts.IndexOf(o), select: true);
            Change(o, dir);
        }, o.Key)));
    }

    private static void Guard(Action a, string what)
    {
        try { a(); }
        catch (Exception ex) { Plugin.StaticLog.LogError($"[SoulstoneCoop][settings] {what}: {ex}"); }
    }

    // ---------------- views ----------------

    private static void OnToggle() => Show(!_shown);

    private static void Show(bool on)
    {
        if (_view == null || _main == null || _failed) return;
        _shown = on;
        if (on)
        {
            // Hand edits made while the game runs show up too.
            try { Plugin.MaxPlayers.ConfigFile.Reload(); }
            catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][settings] Reading the config again: {ex.Message}"); }
            _focus = -1;
            _lastMouse = MousePos();
            try { _optionsGroup = UnityEngine.Object.FindObjectOfType<MenuManager>()?.OptionsScreenPanel?.GetComponent<CanvasGroup>(); }
            catch { _optionsGroup = null; }
        }
        Deselect();
        _main.gameObject.SetActive(!on);
        _view.gameObject.SetActive(on);
        if (_toggleLabel != null) _toggleLabel.text = Loc.T(on ? "set.back" : "set.button");
        _refreshTimer = 0f;
        foreach (var o in _opts) o.State = "";
        _lastDesc = "";
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][settings] {(on ? "Settings shown" : "Back to the lobby view")}.");
    }

    /// <summary>Esc / B with the settings up: back to the lobby view (true), instead of closing the panel.</summary>
    internal static bool Back()
    {
        if (!_shown) return false;
        Show(false);
        return true;
    }

    // ---------------- per frame ----------------

    /// <summary>CoopUi.Tick, every frame once the UI is built. <paramref name="open"/>: the panel is open in the menu.</summary>
    internal static void Tick(bool open)
    {
        if (_failed || _view == null) return;
        try
        {
            if (!open)
            {
                if (_shown) Show(false); // the panel opens on the lobby view again
                return;
            }
            if (_locVersion != Loc.Version)
            {
                _locVersion = Loc.Version;
                foreach (var (t, key) in _labels) if (t != null) t.text = Loc.T(key);
                if (_toggleLabel != null) _toggleLabel.text = Loc.T(_shown ? "set.back" : "set.button");
                foreach (var o in _opts) o.State = "";
                _lastDesc = "";
            }
            if (!_shown) return;
            Input();
            _refreshTimer -= Time.unscaledDeltaTime;
            if (_refreshTimer <= 0f)
            {
                _refreshTimer = 0.1f;
                Refresh();
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            try { if (_main != null) _main.gameObject.SetActive(true); if (_view != null) _view.gameObject.SetActive(false); }
            catch { }
            if (_toggle != null) _toggle.gameObject.SetActive(false);
            Plugin.StaticLog.LogError($"[SoulstoneCoop][settings] Settings view disabled: {ex}");
        }
    }

    private enum Who { Alone, Host, Guest }

    private static Who Role()
    {
        switch (CoopUi.DebugFake) // UiShot
        {
            case CoopUi.FakeState.Client: return Who.Guest;
            case CoopUi.FakeState.Hosting:
            case CoopUi.FakeState.Connected:
            case CoopUi.FakeState.Full: return Who.Host;
        }
        var lobby = Steam.SteamLobby.State;
        if (NetworkManager.Role == NetRole.Client || lobby == Steam.SteamLobby.LobbyState.Joining) return Who.Guest;
        if (NetworkManager.Role == NetRole.Host || lobby == Steam.SteamLobby.LobbyState.Creating) return Who.Host;
        return Who.Alone;
    }

    private static void Refresh()
    {
        var who = Role();
        bool guest = who == Who.Guest;
        if (_guestBox!.gameObject.activeSelf != guest) _guestBox.gameObject.SetActive(guest);
        if (guest)
        {
            string name = CoopSession.Host?.Name is { Length: > 0 } n ? n : Loc.T("name.host");
            if (CoopUi.DebugFake == CoopUi.FakeState.Client) name = "Anfitrião";
            string note = Loc.T("set.guest_note", ("name", $"<color={Gold}>{name}</color>")) + $"\n<color={Muted}>{Loc.T("set.guest_yours")}</color>";
            if (_guestNote!.text != note) _guestNote.text = note;
        }
        for (int i = 0; i < _opts.Count; i++)
        {
            var o = _opts[i];
            bool visible = !(o.Host && guest);
            if (o.Rt.gameObject.activeSelf != visible) o.Rt.gameObject.SetActive(visible);
            if (!visible) continue;
            bool locked = o.SessionLocked && who != Who.Alone;
            bool usable = !locked && (o.Needs == null || o.Needs());
            bool focused = i == _focus;
            string hint = locked ? "set.locked" : o.Hint ?? "";
            string value = o.Check != null ? (o.Check() ? "1" : "0") : o.Text!();
            string state = $"{value}|{usable}|{focused}|{hint}";
            if (state == o.State) continue;
            o.State = state;

            o.Bg.color = focused ? new Color(1f, 0.9f, 0.62f, 1f) : Color.white;
            o.Pointer.enabled = focused;
            o.Ctrl.alpha = usable ? 1f : 0.4f;
            o.Ctrl.interactable = usable;
            o.Name.color = usable ? Color.white : new Color(1f, 1f, 1f, 0.6f);
            Layout(o, hint.Length > 0);
            if (hint.Length > 0) o.Sub.text = $"<color={Muted}>{Loc.T(hint)}</color>";
            if (o.Check != null)
            {
                var sp = GameLook.Sprite(value == "1" ? "Check_Options_Select" : "Check_Options");
                if (sp != null) o.Box.sprite = sp;
                else o.Box.color = value == "1" ? new Color(0.55f, 0.9f, 0.35f, 1f) : new Color(0f, 0f, 0f, 0.6f);
            }
            else o.Value.text = focused ? $"<color={Gold}>{value}</color>" : value;
        }
        if (_focus >= 0 && !_opts[_focus].Rt.gameObject.activeSelf) _focus = -1;

        string desc = _focus >= 0
            ? $"<color={Gold}>{Loc.T($"opt.{_opts[_focus].Key}")}</color>\n{Loc.T($"opt.{_opts[_focus].Key}.desc")}"
            : $"<color={Muted}>{Loc.T("set.intro")}</color>";
        if (desc != _lastDesc)
        {
            _lastDesc = desc;
            _desc!.text = desc;
        }
    }

    // ---------------- input ----------------

    private static void Input()
    {
        // The game's Options pop-up (over this panel, opened from the top bar) has the keys.
        if (_optionsGroup != null && _optionsGroup.blocksRaycasts) { _heldDir = 0; return; }
        // Mouse: the row under the pointer, once it moves (so it doesn't fight the keys).
        var mouse = MousePos();
        if ((mouse - _lastMouse).sqrMagnitude > 1f)
        {
            _lastMouse = mouse;
            for (int i = 0; i < _opts.Count; i++)
            {
                var rt = _opts[i].Rt;
                if (rt.gameObject.activeSelf && RectTransformUtility.RectangleContainsScreenPoint(rt, mouse, null))
                {
                    if (i != _focus) SetFocus(i, select: false);
                    break;
                }
            }
        }

        var kb = Keyboard.current;
        var pad = Gamepad.current;
        bool up = (kb != null && kb.upArrowKey.isPressed) || (pad != null && (pad.dpad.up.isPressed || pad.leftStick.up.isPressed));
        bool down = (kb != null && kb.downArrowKey.isPressed) || (pad != null && (pad.dpad.down.isPressed || pad.leftStick.down.isPressed));
        bool left = (kb != null && kb.leftArrowKey.isPressed) || (pad != null && (pad.dpad.left.isPressed || pad.leftStick.left.isPressed));
        bool right = (kb != null && kb.rightArrowKey.isPressed) || (pad != null && (pad.dpad.right.isPressed || pad.leftStick.right.isPressed));
        int dir = Repeat(up ? 1 : down ? 2 : left ? 3 : right ? 4 : 0);
        if (dir == 1 || dir == 2) MoveFocus(dir == 1 ? -1 : +1);
        else if ((dir == 3 || dir == 4) && _focus >= 0) Change(_opts[_focus], dir == 3 ? -1 : +1);

        bool submit = (kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || kb.spaceKey.wasPressedThisFrame))
                      || (pad != null && pad.buttonSouth.wasPressedThisFrame);
        if (submit)
        {
            if (_focus < 0) MoveFocus(+1);
            else Activate(_opts[_focus]);
        }
    }

    /// <summary>A direction held: once at once, then again after 0.4 s every 0.12 s.</summary>
    private static int Repeat(int dir)
    {
        if (dir == 0) { _heldDir = 0; return 0; }
        float now = Time.unscaledTime;
        if (dir != _heldDir) { _heldDir = dir; _repeatAt = now + 0.4f; return dir; }
        if (now < _repeatAt) return 0;
        _repeatAt = now + 0.12f;
        return dir;
    }

    private static Vector2 MousePos()
    {
        try { var m = Mouse.current; return m != null ? m.position.ReadValue() : Vector2.zero; }
        catch { return Vector2.zero; }
    }

    /// <summary>Next shown row, the host's column first, round at the ends.</summary>
    private static void MoveFocus(int d)
    {
        int n = _opts.Count, i = _focus < 0 ? (d > 0 ? -1 : 0) : _focus;
        for (int k = 0; k < n; k++)
        {
            i = (i + d + n) % n;
            if (_opts[i].Rt.gameObject.activeSelf) { SetFocus(i, select: true); return; }
        }
    }

    private static void SetFocus(int i, bool select)
    {
        _focus = i;
        _refreshTimer = 0f;
        if (select && i >= 0) Select(_opts[i].Rt.gameObject);
    }

    /// <summary>Keys / pad: the picked row is the EventSystem's selection, so Submit (A, Enter) goes to it and not to a
    /// game button under the panel.</summary>
    private static void Select(GameObject go)
    {
        try
        {
            var es = EventSystem.current;
            if (es != null && es.currentSelectedGameObject != go) es.SetSelectedGameObject(go);
        }
        catch (Exception ex) { Plugin.StaticLog.LogWarning($"[SoulstoneCoop][settings] Selecting a row: {ex.Message}"); }
    }

    /// <summary>A row, or the Settings / Back button just clicked (the panel keeps the selection, CoopUi.KeepSelection):
    /// let go, or the next Enter would press it again.</summary>
    private static void Deselect()
    {
        try
        {
            var es = EventSystem.current;
            var sel = es != null ? es.currentSelectedGameObject : null;
            if (sel == null) return;
            if ((_view != null && sel.transform.IsChildOf(_view)) || (_toggle != null && sel == _toggle.gameObject))
                es!.SetSelectedGameObject(null);
        }
        catch { }
    }

    /// <summary>Click on the row, Enter / Space / A: toggle, or the next value. Once per frame (the EventSystem's
    /// submit on the selected row and the key read here are the same press).</summary>
    private static void Activate(Opt o)
    {
        SetFocus(_opts.IndexOf(o), select: false);
        if (_activatedFrame == Time.frameCount) return;
        _activatedFrame = Time.frameCount;
        Change(o, +1);
    }

    private static void Change(Opt o, int d)
    {
        bool usable = !(o.SessionLocked && Role() != Who.Alone) && (o.Needs == null || o.Needs()) && !(o.Host && Role() == Who.Guest);
        if (!usable) return;
        o.Step(d);
        _refreshTimer = 0f;
        try { AudioUtil.PostEventFireAndForget("UICheckbox", o.Rt.gameObject); } catch { }
    }
}
