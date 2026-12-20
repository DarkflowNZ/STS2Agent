using Godot;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Game;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Ui;

/// <summary>Non-interactive game-screen intent layer. Updated only on the game thread.</summary>
internal sealed partial class AgentHud : Control
{
    private static readonly Color HudTextColor = new(0.97f, 0.97f, 0.98f, 1f);
    private static readonly Color HudShadowColor = new(0f, 0f, 0f, 0.92f);
    private static readonly Color HudBackdropColor = new(0.06f, 0.07f, 0.10f, 0.62f);

    private readonly Label _banner = UiFactory.Wrapped("", UiFactory.FontBody);
    private readonly Label _reason = UiFactory.Wrapped("", UiFactory.FontBody);
    private Rect2? _card;
    private Vector2? _target;
    private Color _accent;
    private Rect2? _drawnCard;
    private Vector2? _drawnTarget;
    private Color _drawnAccent;
    private ulong _lastTick;
    private LiveIntent? _lastIntent;
    private bool _lastInDwell;
    private string? _lastBannerText;
    private string? _lastReasonText;
    private string? _lastStatus;
    private string? _lastPreview;
    private string? _lastHeaderKey;

    public AgentHud()
    {
        Name = "STS2AgentHud";
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        StyleHudLabel(_banner, HorizontalAlignment.Center);
        StyleHudLabel(_reason, HorizontalAlignment.Left);
        AddChild(_banner);
        AddChild(_reason);
    }

    private static void StyleHudLabel(Label label, HorizontalAlignment alignment)
    {
        label.MouseFilter = MouseFilterEnum.Ignore;
        label.HorizontalAlignment = alignment;
        label.AddThemeColorOverride("font_color", HudTextColor);
        label.AddThemeColorOverride("font_shadow_color", HudShadowColor);
        label.AddThemeConstantOverride("shadow_offset_x", 2);
        label.AddThemeConstantOverride("shadow_offset_y", 2);
        label.AddThemeStyleboxOverride("normal", new StyleBoxFlat
        {
            BgColor = HudBackdropColor,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        });
    }

    /// <summary>Re-asserts fixed high-contrast colors after any theme repaint walk.</summary>
    public void EnsureHudContrast()
    {
        _banner.AddThemeColorOverride("font_color", HudTextColor);
        _reason.AddThemeColorOverride("font_color", HudTextColor);
    }

    public void Refresh(AgentRuntime runtime, bool captureHidden)
    {
        var settings = runtime.Settings;
        // Compute visibility BEFORE the 100 ms throttle so HideForCapture / RestoreAfterCapture /
        // pause / HudOff transitions take effect on the very next frame with no flicker.
        var shouldShow = !captureHidden && settings.HudMode != AgentSettings.HudOff && runtime.PlayRunning;
        var visibilityChanged = Visible != shouldShow;
        Visible = shouldShow;
        if (!shouldShow)
        {
            if (visibilityChanged && (_drawnCard != null || _drawnTarget != null))
            {
                _card = null;
                _target = null;
                SyncRedraw();
            }
            return;
        }

        var tick = Time.GetTicksMsec();
        var intent = runtime.CurrentIntent;
        var intentChanged = !ReferenceEquals(_lastIntent, intent);
        var dwellChanged = _lastInDwell != runtime.InSpectatorDwell;
        if (!visibilityChanged && tick - _lastTick < 100 && !intentChanged && !dwellChanged) return;
        _lastIntent = intent;
        _lastInDwell = runtime.InSpectatorDwell;
        _lastTick = tick;

        var viewport = GetViewportRect().Size;
        if (viewport.X < 32 || viewport.Y < 32) return;

        var width = viewport.X;
        _accent = UiFactory.ToGodot(UiFactory.Palette.Accent);
        // Below the game's own top bar and relic row: at y=14 the banner sat on the floor counter and
        // potion slots (observed live 2026-10-29).
        _banner.Position = new Vector2(Math.Max(12, (width - 680) / 2), Math.Max(110, viewport.Y * 0.16f));
        _banner.Size = new Vector2(Math.Min(680, width - 24), 86);

        var status = runtime.StatusWithElapsed;
        var preview = runtime.PlayRunning ? runtime.IntentPlanPreview : string.Empty;
        var inDwell = runtime.InSpectatorDwell && intent != null;
        var headerKey = $"{settings.TurboMode}|{settings.PauseHotkey}|{settings.Hotkey}|{settings.HudMode}|{inDwell}|{Loc.Current}";
        var textDirty = visibilityChanged || intentChanged || dwellChanged
            || !string.Equals(_lastStatus, status, StringComparison.Ordinal)
            || !string.Equals(_lastPreview, preview, StringComparison.Ordinal)
            || !string.Equals(_lastHeaderKey, headerKey, StringComparison.Ordinal);

        _card = null;
        _target = null;
        var showIntent = false;
        (Rect2? Card, Vector2? Target, Vector2? Player) anchors = default;
        if (settings.HudMode == AgentSettings.HudFull)
        {
            string screen;
            try { screen = GameStateService.CurrentScreenName(); }
            catch (Exception) { screen = "UNKNOWN"; }
            if (HudModel.ShowIntent(intent, screen, runtime.PlayRunning, DateTimeOffset.UtcNow))
            {
                anchors = HudAnchors.Read(intent!);
                _card = anchors.Card;
                _target = anchors.Target;
                showIntent = true;
            }
        }

        if (textDirty || showIntent != _reason.Visible)
        {
            _lastStatus = status;
            _lastPreview = preview;
            _lastHeaderKey = headerKey;
            var speed = settings.TurboMode switch
            {
                AgentSettings.TurboInstant => Loc.T("极速"), AgentSettings.TurboFast => Loc.T("快速"), _ => Loc.T("关闭")
            };
            var headerLine = inDwell
                ? (string.IsNullOrWhiteSpace(settings.PauseHotkey)
                    ? Loc.T("即将出牌 · 点面板「拦截并暂停」可接管 · {0} 打开面板", settings.Hotkey)
                    : Loc.T("即将出牌 · 按 {0} 拦截并接管 · {1} 打开面板", settings.PauseHotkey, settings.Hotkey))
                : (string.IsNullOrWhiteSpace(settings.PauseHotkey)
                    ? Loc.T("AI 正在游玩 · {0} · {1} 打开面板", speed, settings.Hotkey)
                    : Loc.T("AI 正在游玩 · {0} · {1} 暂停 · {2} 打开面板", speed, settings.PauseHotkey, settings.Hotkey));
            var bannerText = headerLine + "\n" + status;
            if (showIntent)
            {
                bannerText += "\n" + HudModel.IntentText(intent!);
            }
            if (preview.Length > 0)
            {
                bannerText += "\n" + preview;
            }
            if (!string.Equals(_lastBannerText, bannerText, StringComparison.Ordinal))
            {
                _lastBannerText = bannerText;
                _banner.Text = bannerText;
            }
        }

        if (showIntent)
        {
            var reasonText = intent!.Reason ?? "";
            if (!string.Equals(_lastReasonText, reasonText, StringComparison.Ordinal))
            {
                _lastReasonText = reasonText;
                _reason.Text = reasonText;
            }
            _reason.Visible = reasonText.Length > 0;
            var point = anchors.Player ?? new Vector2(width / 2, 160);
            _reason.Position = new Vector2(Math.Clamp(point.X - 180, 12, Math.Max(12, width - 372)), Math.Max(110, point.Y - 90));
            _reason.Size = new Vector2(Math.Min(360, width - 24), 80);
            _reason.Modulate = new Color(1, 1, 1, (float)Math.Clamp(1 - (DateTimeOffset.UtcNow - intent.UpdatedAt).TotalSeconds / 4, 0, 1));
        }
        else
        {
            _reason.Visible = false;
        }

        SyncRedraw();
    }

    private void SyncRedraw()
    {
        if (_card == _drawnCard && _target == _drawnTarget && _accent == _drawnAccent)
        {
            return;
        }

        _drawnCard = _card;
        _drawnTarget = _target;
        _drawnAccent = _accent;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_card is not Rect2 card) return;
        DrawRect(card.Grow(5), _accent, filled: false, width: 3, antialiased: true);
        if (_target is not Vector2 target) return;
        var from = card.GetCenter();
        DrawLine(from, target, _accent, 3, antialiased: true);
        DrawCircle(target, 9, _accent, filled: false, width: 3, antialiased: true);
    }
}
