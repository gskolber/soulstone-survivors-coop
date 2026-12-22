using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SoulstoneCoop.Net;

/// <summary>
/// 1.10.0 (issue #13): with [Coop] UpgradeSelectionPause on (the default, the host's value counts) the rules below are
/// replaced by Net/UpgradePause: a choice pauses the whole match for everyone, on the game's own panel. What follows is
/// the behaviour with it off.
/// Level-ups in co-op never stop the time (issue #1, docs/levelup-notas.md): every upgrade choice opens as the
/// compact overlay (Ui/LevelUpOverlay: smaller, see-through, the player keeps moving and attacking). That covers all
/// the game's in-run choices, because they all go through the same popup (LevelUpPanelManager.PowerUpRequests):
/// level-ups (ExperienceComponent.LevelUp, queued), elite / boss / chest power-ups (CollectablePowerUpRequest), the
/// first pick at the match start (GameManagerUtil.StartMatch) and Mastery's ResetPlayer; reroll / banish / lock / skip
/// are buttons of that popup.
/// The popup (LevelUpPanelManager.OnUpdate) writes TimeUtil.LevelUpTime = 0 while it's visible, and nothing but
/// TimeUtil.SetTime reads it; so "no pause" is PauseSync recomputing timeScale without that factor. Esc and the
/// death guard factors are untouched. Solo (nobody else in the run) keeps the game's own pause.
/// The old [Coop] LevelUpPause (Always / NotWhenFullBuild / Never / Overlay) is gone: an install upgraded from 0.8
/// still had NotWhenFullBuild saved, and BepInEx never replaces a saved value. The key left in the .cfg is unused.
/// </summary>
public static class LevelUpPolicy
{
    /// <summary>Test only: the game's full-screen popup instead of the overlay (still no pause; you stand still).</summary>
    internal static ConfigEntry<bool> FullPanel = null!;

    private static bool _open, _skip, _overlay, _coop;
    private const float PeerGraceSeconds = 60f;
    private static float _lastPeerAt = -1f;
    private static float _openedAt;
    private static int _queueAtOpen;
    // Session telemetry (reset with the run).
    private static int _popups, _popupsNoPause;
    private static float _secondsPaused, _secondsNoPause;

    private static bool _prevF6;

    internal static void Bind(ConfigFile cfg)
    {
        FullPanel = cfg.Bind("Debug", "LevelUpFullPanel", false,
            "Test only: in co-op, level-ups use the game's full-screen panel (no pause either, but you stand still while " +
            "choosing) instead of the small panel.");
        Ui.LevelUpOverlay.Bind(cfg);
        UpgradePause.Bind(cfg);
    }

    /// <summary>A new run: forget the session counters.</summary>
    internal static void ResetForRun()
    {
        _open = false;
        _popups = _popupsNoPause = 0;
        _secondsPaused = _secondsNoPause = 0f;
        Ui.LevelUpOverlay.ResetForRun();
    }

    /// <summary>This frame's decision for an open popup: skip the pause (in co-op, always)? and as the overlay?</summary>
    internal static bool Decide(out bool overlay, out bool coop)
    {
        // 1.6.1: co-op rules (no pause) while any partner is connected, in the run or not (one in the menu can rejoin
        // any moment), and for PeerGraceSeconds after the last one dropped (its auto-reconnect is likely on the way).
        // Before, a partner leaving the run (surrender) or dropping switched the host to the solo pause mid-popup.
        float now = UnityEngine.Time.unscaledTime;
        if (NetworkManager.HasPeer) _lastPeerAt = now;
        bool partner = NetworkManager.HasPeer || (_lastPeerAt > 0f && now - _lastPeerAt < PeerGraceSeconds);
        coop = (partner && Lobby.CoopSession.LocalInRun) || Ui.LevelUpShot.ForceCoop; // debug screenshots (--coop-ui-shot-levelup)
        if (coop && UpgradePause.ModeOn && !Ui.LevelUpShot.ForceCoop && !UpgradePause.LocalLetGo)
        {
            // 1.10.0 (issue #13): the popup pauses, for everyone (UpgradePause), on the game's own full panel, the one the
            // game makes for a paused world. Only a popup hidden and frozen by a boss cutscene / Crusade map change
            // leaves its pause out, so the cutscene can play out (the popup shows, and pauses, once it's over).
            // A choice that no longer holds the match (the host's F4, UpgradePauseMaxSeconds, or we're down / dead)
            // goes on below, as with the upgrade pause off: the others play on, so we don't stand still either.
            overlay = false;
            return UpgradePause.PopupHeld;
        }
        overlay = coop && !FullPanel.Value;
        return coop;
    }

    /// <summary>Called every frame from the TimeUtil.SetTime postfix. True when this frame's level-up popup must
    /// NOT stop the time; <paramref name="overlay"/> = it shows as the compact overlay.</summary>
    internal static bool SkipPause(bool popupOpen, out bool overlay)
    {
        overlay = false;
        float now = Time.realtimeSinceStartup;
        if (!popupOpen)
        {
            if (_open) OnClosed(now);
            return false;
        }

        bool skip = Decide(out overlay, out bool coop);
        if (!_open)
        {
            _open = true;
            _openedAt = now;
            _queueAtOpen = QueueCount();
            _skip = skip;
            _overlay = overlay;
            _coop = coop;
            if (NetworkManager.Role != NetRole.None)
                Plugin.StaticLog.LogInfo($"[SoulstoneCoop][levelup] Popup opened: coop={coop} -> {Describe(skip, overlay, coop)} " +
                    $"(queued={_queueAtOpen}, level={LocalLevel()}).");
        }
        else if (skip != _skip || overlay != _overlay || coop != _coop)
        {
            // E.g. the others reached the run while the match-start pick was open, or everyone else left.
            Plugin.StaticLog.LogInfo($"[SoulstoneCoop][levelup] Policy changed with the popup open: coop={coop} -> {Describe(skip, overlay, coop)}.");
            _skip = skip;
            _overlay = overlay;
            _coop = coop;
        }
        return skip;
    }

    private static string Describe(bool skip, bool overlay, bool coop) =>
        !skip ? (coop && UpgradePause.ModeOn ? "PAUSE (upgrade pause: everyone waits)" : "pause (solo)")
        : overlay ? "NO PAUSE (overlay)"
        : coop && UpgradePause.ModeOn && !UpgradePause.LocalLetGo ? "NO PAUSE (held by a cutscene / map change)" : "NO PAUSE (full panel, debug)";

    private static void OnClosed(float now)
    {
        _open = false;
        float secs = now - _openedAt;
        _popups++;
        if (_skip) { _popupsNoPause++; _secondsNoPause += secs; }
        else _secondsPaused += secs;
        if (NetworkManager.Role == NetRole.None) return;
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][levelup] Popup closed after {secs:F1} s ({(_skip ? (_overlay ? "overlay" : "full panel") : _coop && UpgradePause.ModeOn ? "paused, upgrade pause" : "paused, solo")}, " +
            $"queued at open={_queueAtOpen}, level={LocalLevel()}). Run so far: {_popups} popups, " +
            $"{_popups - _popupsNoPause} paused ({_secondsPaused:F0} s), {_popupsNoPause} without pause ({_secondsNoPause:F0} s).");
    }

    private static int QueueCount()
    {
        try
        {
            var ui = GameManagerUtil.GameplayUIManager;
            var q = ui != null && ui.LevelUpPanel != null ? ui.LevelUpPanel.PowerUpRequests : null;
            return q != null ? q.Count : -1;
        }
        catch { return -1; }
    }

    private static int LocalLevel()
    {
        try
        {
            var xp = GameState.LocalPlayerEntity != null ? GameState.LocalPlayerEntity._experience : null;
            return xp != null ? xp.Level : -1;
        }
        catch { return -1; }
    }

    /// <summary>Debug hotkey (co-op only, in a match): F6 = +1 level for the local player, Shift+F6 = +5. Goes
    /// straight through ExperienceComponent.LevelUpMultipleTimes, so it is NOT shared as team XP.</summary>
    internal static void DebugHotkey()
    {
        if (!Plugin.TestKeysOn) return; // 1.6.2
        var kb = Keyboard.current;
        if (kb == null) return;
        bool f6 = kb.f6Key.isPressed;
        bool pressed = f6 && !_prevF6;
        _prevF6 = f6;
        if (!pressed || NetworkManager.Role == NetRole.None) return;
        try
        {
            var local = GameState.LocalPlayerEntity;
            var xp = local != null ? local._experience : null;
            if (xp == null || !GameManagerUtil.HasGameManager) return;
            int n = kb.shiftKey.isPressed ? 5 : 1;
            int before = xp.Level;
            xp.LevelUpMultipleTimes(n);
            Plugin.StaticLog.LogInfo($"[SoulstoneCoop][levelup] F6 (debug): +{n} level(s), {before} -> {xp.Level}.");
        }
        catch (System.Exception ex)
        {
            Plugin.StaticLog.LogError($"[SoulstoneCoop][levelup] F6: {ex.Message}");
        }
    }
}
