using HarmonyLib;
using UnityEngine;

namespace SoulstoneCoop.Ui;

/// <summary>
/// 1.10.0: the minimap after an upgrade choice. With the game's own level-up panel (the upgrade pause, and solo), the
/// minimap at the top right could stay hidden once the choice was made, and only came back after three presses of the
/// game's minimap key (Tab: Corner -> Center -> None -> Corner).
///
/// What was seen in the game (AutoTest -Misc, [minimap] lines): while the popup is up the minimap is hidden; when it
/// closes, the game calls MinimapManager.ShowOnPreferedPosition, and its own MinimapManager.OnUpdate can hide it again a
/// few frames later (MinimapManager.Hide is never called on that path: it's done inside OnUpdate). The minimap key ends
/// in ShowOnPreferedPosition too, and after that nothing hides it: that's why three presses brought it back.
///
/// So: the state is sampled every frame while no popup is up; when a popup closes, if the minimap was showing just
/// before it opened, is hidden 0.4 s after it closed, nothing else covers the screen (pause menu, end screen) and the
/// player's own setting isn't "hidden", the same ShowOnPreferedPosition the key ends in is called once. The player's
/// choice of position (Corner / Center / None) is never changed. Only in a co-op session: without one, nothing here runs.
/// </summary>
public static class MinimapFix
{
    private const float RestoreDelay = 0.4f, RestoreWindow = 5f;

    private static bool _popupOpen, _shownBeforePopup, _lastShownClosed;
    private static float _closedAt = -1f;
    private static int _restored;

    /// <summary>The minimap is on screen: its panel is active, one of its holders is on and it isn't faded out.</summary>
    private static bool IsShown()
    {
        var p = MinimapManager._activeMinimap;
        if (p == null || !p.gameObject.activeInHierarchy) return false;
        bool holder = (p.CornerHolder != null && p.CornerHolder.gameObject.activeSelf) || (p.CenterHolder != null && p.CenterHolder.gameObject.activeSelf);
        return holder && (p.CanvasGroup == null || p.CanvasGroup.alpha > 0.01f);
    }

    private static MinimapScreenPosition Preference()
    {
        try { var gp = Global.GamePreferences; return gp != null ? gp.MinimapScreenPosition : MinimapScreenPosition.Corner; }
        catch { return MinimapScreenPosition.Corner; }
    }

    /// <summary>Every frame (CoopBehaviour.Update); does something only in a co-op session (single player stays the
    /// game's own).</summary>
    internal static void Tick()
    {
        try
        {
            bool coop = CoopRole.IsHostSide || CoopRole.IsClientSide;
            if (!coop || !GameManagerUtil.HasGameManager) { _popupOpen = false; _closedAt = -1f; _lastShownClosed = false; return; }
            var ui = GameManagerUtil.GameplayUIManager;
            var anim = ui != null && ui.LevelUpPanel != null ? ui.LevelUpPanel.PowerUpAnimation : null;
            bool open = anim != null && (anim.CurrentTime > 0f || anim.TargetVisibility > 0f);
            float now = Time.unscaledTime;
            if (open && !_popupOpen)
            {
                _shownBeforePopup = _lastShownClosed;
                _closedAt = -1f;
                if (Diagnostics) Note($"popup opened (minimap shown before: {_shownBeforePopup})");
            }
            else if (!open && _popupOpen) _closedAt = now;
            _popupOpen = open;
            if (!open) _lastShownClosed = IsShown();

            if (_closedAt > 0f && !open && now - _closedAt >= RestoreDelay)
            {
                if (now - _closedAt > RestoreWindow || !_shownBeforePopup || IsShown()) { _closedAt = -1f; }
                else if (Preference() != MinimapScreenPosition.None && ui != null && !ui.HasOverlayPanel())
                {
                    _closedAt = -1f;
                    MinimapManager.ShowOnPreferedPosition();
                    _lastShownClosed = IsShown();
                    if (_restored++ < 20)
                        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][minimap] Hidden after the upgrade choice: shown again at its own position ({Preference()}): {State()}.");
                }
            }
            if (Diagnostics) DiagnosticTick();
        }
        catch (System.Exception ex)
        {
            if (_errors++ < 3) Plugin.StaticLog.LogWarning($"[SoulstoneCoop][minimap] {ex.Message}");
        }
    }

    private static int _errors;

    // =====================================================================================
    // Diagnostics (autotest or test keys only)
    // =====================================================================================

    private static bool Diagnostics => AutoTest.CoopAutoTest.Active || Plugin.TestKeysOn;

    /// <summary>For the autotest: force the minimap on (what the minimap key ends in).</summary>
    internal static void DebugShow() => MinimapManager.ShowOnPreferedPosition();

    /// <summary>"pref=Corner wasVisible=True alpha=1 corner=on center=off panel=on".</summary>
    internal static string State()
    {
        try
        {
            string pref = Preference().ToString();
            bool was = false;
            try { was = MinimapManager._wasVisibleLastFrame; } catch { }
            var p = MinimapManager._activeMinimap;
            if (p == null) return $"pref={pref} wasVisible={was} panel=none";
            float alpha = p.CanvasGroup != null ? p.CanvasGroup.alpha : -1f;
            string corner = p.CornerHolder != null ? (p.CornerHolder.gameObject.activeSelf ? "on" : "off") : "?";
            string center = p.CenterHolder != null ? (p.CenterHolder.gameObject.activeSelf ? "on" : "off") : "?";
            return $"pref={pref} wasVisible={was} alpha={alpha:0.##} corner={corner} center={center} panel={(p.gameObject.activeInHierarchy ? "on" : "off")}";
        }
        catch (System.Exception ex) { return "? " + ex.Message; }
    }

    internal static bool ShownNow()
    {
        try { return IsShown(); } catch { return false; }
    }

    private static float _diagAt;
    private static string _lastState = "";
    private static int _changes, _logged;

    private static void DiagnosticTick()
    {
        float now = Time.unscaledTime;
        if (now < _diagAt) return;
        _diagAt = now + 0.25f;
        string s = State();
        if (s == _lastState || _changes >= 300) return;
        _lastState = s;
        _changes++;
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][minimap] {System.DateTime.Now:HH:mm:ss.fff} {s} | popup={_popupOpen} timeScale={Time.timeScale}.");
    }

    internal static void Note(string call)
    {
        if (!Diagnostics || _logged >= 200) return;
        _logged++;
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][minimap] {System.DateTime.Now:HH:mm:ss.fff} {call} (frame {Time.frameCount}, timeScale={Time.timeScale}): {State()}.");
    }
}

/// <summary>Diagnostics only (autotest / test keys): who shows and hides the minimap.</summary>
[HarmonyPatch(typeof(MinimapManager), nameof(MinimapManager.Hide))]
public static class MinimapHideProbePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        try { MinimapFix.Note("Hide"); } catch { }
    }
}

[HarmonyPatch(typeof(MinimapManager), nameof(MinimapManager.ShowOnPreferedPosition))]
public static class MinimapShowProbePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        try { MinimapFix.Note("ShowOnPreferedPosition"); } catch { }
    }
}
