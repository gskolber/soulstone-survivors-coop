using BepInEx.Configuration;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SoulstoneCoop.Lobby;
using TMPro;
using UnityEngine;

namespace SoulstoneCoop.Ui;

/// <summary>
/// 1.11.0: the team's XP multiplier next to the game's XP bar ("Team XP x1.15 (you x1.30)"). With [Coop] SharedXpBonus
/// (Loot.LootSync) every player gains raw XP x the average of everyone's XP multiplier; this shows that average, and
/// our own multiplier for comparison. Only in a run with at least one partner whose multiplier is known, and only while
/// the host's shared bonus is on.
///
/// The label is a child of the game's own XP panel (GameplayUIManager.GameplayPanel.ExperiencePanel), just above the
/// bar and to the right of the level badge: it moves, scales and fades with the game's HUD, and hides with it in
/// cutscenes. Rebuilt when the run scene (and its HUD) changes. Config: [Coop] TeamXpHud.
/// </summary>
internal static class TeamXpHud
{
    internal static ConfigEntry<bool> Enabled = null!;

    internal static void Bind(ConfigFile cfg)
    {
        Enabled = cfg.Bind("Coop", "TeamXpHud", true,
            "In a co-op run with the shared XP bonus on, show the team's XP multiplier (and yours) just above the XP bar.");
    }

    private const float Refresh = 0.25f;
    private const float FontSize = 22f;
    private const float Height = 28f;
    private const float Width = 420f;
    private const string Gold = "#FFC700", Muted = "#BEB4A5";

    private static TextMeshProUGUI? _label;
    private static IntPtr _panel;
    private static float _timer;
    private static string _key = "";
    private static int _fontVersion = -1;
    private static bool _failed, _shownLogged;
    private static readonly Il2CppStructArray<Vector3> Corners = new(4);

    internal static void Tick(float dt)
    {
        if (_failed) return;
        _timer -= dt;
        if (_timer > 0f) return;
        _timer = Refresh;
        try
        {
            ExperiencePanelReferences? panel = null;
            GameplayPanelManager? hud = null;
            bool show = Enabled.Value && CoopSession.LocalInRun && !CoopSession.StageTransition && GameManagerUtil.HasGameManager;
            float team = 0f, mine = 0f;
            int players = 0;
            if (show)
            {
                var ui = GameManagerUtil.GameplayUIManager;
                hud = ui != null ? ui.GameplayPanel : null;
                panel = hud != null ? hud.ExperiencePanel : null;
                show = panel != null && !ui!.ForceHideGameplayElements && !Cutscene.Running
                       && Loot.LootSync.TryGetTeamXp(out team, out mine, out players);
            }
            if (!show)
            {
                if (_label != null && _label.gameObject.activeSelf) _label.gameObject.SetActive(false);
                return;
            }
            if (_label == null || panel!.Pointer != _panel) Build(panel!, hud!);
            if (_label == null) return;
            if (!_label.gameObject.activeSelf) _label.gameObject.SetActive(true);
            if (_fontVersion != Loc.Version) ApplyFont();

            string key = $"{team:F2}|{mine:F2}|{players}|{Loc.Version}";
            if (key == _key) return;
            _key = key;
            string text = $"<color={Gold}>{Loc.T("xp.team", ("mult", team.ToString("0.00")))}</color>";
            if (Mathf.Abs(mine - team) >= 0.005f)
                text += $" <size=80%><color={Muted}>{Loc.T("xp.team_mine", ("mult", mine.ToString("0.00")))}</color></size>";
            _label.text = text;
            if (!_shownLogged)
            {
                _shownLogged = true;
                Plugin.StaticLog.LogInfo($"[SoulstoneCoop][xp-hud] Team XP multiplier shown above the XP bar: x{team:F2} (ours x{mine:F2}, {players} players).");
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Plugin.StaticLog.LogError($"[SoulstoneCoop][xp-hud] Team XP label disabled: {ex}");
            if (_label != null) _label.gameObject.SetActive(false);
        }
    }

    private static void Build(ExperiencePanelReferences panel, GameplayPanelManager hud)
    {
        if (_label != null) UnityEngine.Object.Destroy(_label.gameObject);
        _label = null;
        _panel = panel.Pointer;
        _key = "";
        var prt = panel.transform.TryCast<RectTransform>();
        if (prt == null) return;

        var t = GameLook.Text(prt, "SoulstoneCoop_TeamXp", "", FontSize, TextAlignmentOptions.BottomLeft);
        GameLook.AutoSize(t, FontSize, 0.6f);
        try
        {
            t.outlineWidth = 0.25f;
            t.outlineColor = new Color32(0, 0, 0, 255);
        }
        catch { /* plain text is fine */ }
        var rt = t.rectTransform;
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 0f);
        rt.sizeDelta = new Vector2(Width, Height);
        float x = LeftClear(prt, hud);
        rt.anchoredPosition = new Vector2(x, 2f);
        _label = t;
        _fontVersion = -1;
        ApplyFont();
        Plugin.StaticLog.LogInfo($"[SoulstoneCoop][xp-hud] Team XP label built on the XP panel ({prt.rect.width:F0}x{prt.rect.height:F0}, x={x:F0}).");
    }

    /// <summary>How far right of the XP panel's left edge the label starts: past the level badge when it overlaps the bar.</summary>
    private static float LeftClear(RectTransform prt, GameplayPanelManager hud)
    {
        float x = 8f;
        try
        {
            var lvl = hud.LevelPanel;
            var lrt = lvl != null ? lvl.transform.TryCast<RectTransform>() : null;
            if (lrt == null || !lrt.gameObject.activeInHierarchy) return x;
            lrt.GetWorldCorners(Corners);
            float right = float.MinValue;
            for (int i = 0; i < 4; i++) right = Mathf.Max(right, prt.InverseTransformPoint(Corners[i]).x);
            float left = prt.rect.xMin;
            if (right > left && right - left < prt.rect.width * 0.5f) x = right - left + 6f;
        }
        catch { /* the default */ }
        return x;
    }

    /// <summary>The game's font for the current language (Cyrillic, CJK), as the Co-op UI uses.</summary>
    private static void ApplyFont()
    {
        _fontVersion = Loc.Version;
        if (_label == null) return;
        var font = GameLook.Font ?? Loc.GameFont(FontType.Regular);
        if (font != null && (_label.font == null || _label.font.Pointer != font.Pointer)) _label.font = font;
        _key = "";
    }
}
