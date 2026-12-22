using BepInEx.Configuration;
using ECM2.Characters;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SoulstoneCoop;

/// <summary>
/// 1.11.0: holding the dash key dashes again as soon as a dash charge is back, until the key is let go ([Gameplay]
/// HoldToDash). Only in a co-op session (single player stays the game's own); only the local player.
///
/// The game dashes on the key's press only: PlayerCharacter.OnDash (0x7A8A30) calls Dash(false) when its action is
/// performed (unless a setting moves the dash to the mouse button), OnMouseDash calls Dash(true) when the mouse-dash
/// action starts. Dash(bool) (0x7A8450) itself refuses while UnableToDash, while already dashing or with no charge left.
/// Here, every frame: InputManager.DashInputAction / MouseDashInputAction held for [Gameplay] HoldToDashDelay, the
/// player not dashing, a charge available (GetAvailableDashCharges) and the game running -> Dash(isMouse). An action
/// only repeats once the game has dashed on one of its presses (so a dash key the game ignores, by its own setting,
/// stays ignored). Co-op sees these dashes like any other (PlayerSync reads IsDashing).
/// </summary>
internal static class DashRepeat
{
    internal static ConfigEntry<bool> Enabled = null!;
    internal static ConfigEntry<float> Delay = null!;

    internal static void Bind(ConfigFile cfg)
    {
        Enabled = cfg.Bind("Gameplay", "HoldToDash", true,
            "In co-op: hold the dash key (or the mouse-dash button) to keep dashing: each time a dash charge comes back, you dash again, until you let go. " +
            "Single player is never changed.");
        Delay = cfg.Bind("Gameplay", "HoldToDashDelay", 0.25f, new ConfigDescription(
            "How long the dash key must be held before the repeat starts (seconds), so a normal tap stays a single dash.",
            new AcceptableValueRange<float>(0.05f, 2f)));
    }

    private sealed class Key
    {
        public readonly bool Mouse;
        public bool Works;          // the game dashed on one of this action's presses
        public float PressedAt = -1f;
        public Key(bool mouse) { Mouse = mouse; }
    }

    private static readonly Key DashKey = new(false), MouseKey = new(true);
    private static bool _wasDashing;
    private static float _lastAuto = -10f;
    private static int _auto, _autoLogged;

    internal static void Tick()
    {
        if (Enabled == null || !Enabled.Value) return;
        // Co-op only: without a co-op session (hosting, connected, or a guest's run after its host dropped) the game's own
        // dash stays exactly as it is.
        if (!CoopRole.IsHostSide && !CoopRole.IsClientSide) { _wasDashing = false; return; }
        try { Run(); }
        catch (Exception ex)
        {
            if (_autoLogged++ < 3) Plugin.StaticLog.LogWarning($"[SoulstoneCoop][dash] Hold to dash: {ex.Message}");
        }
    }

    private static void Run()
    {
        if (!GameManagerUtil.HasGameManager) { _wasDashing = false; return; }
        var local = GameState.LocalPlayerEntity;
        var ch = local != null ? local._character?.TryCast<PlayerCharacter>() : null;
        var im = MainUIManager.Instance != null ? MainUIManager.Instance.InputManager : null;
        if (ch == null || im == null) { _wasDashing = false; return; }

        float now = Time.unscaledTime;
        var dash = im.DashInputAction;
        var mouse = im.MouseDashInputAction;
        bool dashHeld = Held(dash, DashKey, now), mouseHeld = Held(mouse, MouseKey, now);

        // Which keys the game itself dashes on: a dash that starts right after one of their presses.
        bool dashing = ch.IsDashing();
        if (dashing && !_wasDashing && now - _lastAuto > 0.05f)
        {
            if (dashHeld && now - DashKey.PressedAt < 0.2f && !DashKey.Works) { DashKey.Works = true; Log("the dash key dashes: holding it repeats."); }
            if (mouseHeld && now - MouseKey.PressedAt < 0.2f && !MouseKey.Works) { MouseKey.Works = true; Log("the mouse-dash button dashes: holding it repeats."); }
        }
        _wasDashing = dashing;
        if (dashing) return;

        Key? key = dashHeld && DashKey.Works ? DashKey : mouseHeld && MouseKey.Works ? MouseKey : null;
        if (key == null || now - key.PressedAt < Delay.Value) return;
        if (Time.timeScale <= 0f || Life.CoopLife.LocalDowned || Ui.CoopUi.IsTyping) return;
        if (local!._health != null && local._health.HasBeenKilled) return;
        if (ch.UnableToDash || ch.GetAvailableDashCharges() <= 0) return;
        if (ch.Dash(key.Mouse))
        {
            _lastAuto = now;
            _wasDashing = ch.IsDashing();
            if (_auto++ == 0) Log($"first repeated dash ({(key.Mouse ? "mouse-dash button" : "dash key")} held).");
        }
    }

    private static bool Held(InputAction? action, Key key, float now)
    {
        if (action == null || !action.enabled) { key.PressedAt = -1f; return false; }
        if (action.WasPressedThisFrame()) key.PressedAt = now;
        bool held = action.IsPressed();
        if (!held) key.PressedAt = -1f;
        else if (key.PressedAt < 0f) key.PressedAt = now; // pressed while the action was off (a menu): counts from now
        return held;
    }

    private static void Log(string s) => Plugin.StaticLog.LogInfo($"[SoulstoneCoop][dash] Hold to dash: {s}");
}
