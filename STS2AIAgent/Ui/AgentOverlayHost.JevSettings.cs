using Godot;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Game;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Ui;

/// <summary>
/// The settings page's RL model (SpireNet) section: enable toggle, local loopback sidecar URL,
/// live frame adapter DLL path, sampling temperature, LLM-fallback confidence threshold, and the
/// sidecar health test. Split from the settings form so neither file outgrows its budget.
/// </summary>
internal sealed partial class AgentOverlayHost
{
    private CheckBox? _spireNetEnabledCheck;
    private LineEdit? _spireNetSidecarUrlEdit;
    private LineEdit? _spireNetAdapterPathEdit;
    private LineEdit? _spireNetTemperatureEdit;
    private LineEdit? _jevThresholdEdit;
    private Button? _spireNetTestButton;
    private Label? _spireNetTestStatus;
    private int _spireNetTestInFlight;

    /// <summary>
    /// The RL model (SpireNet) section. These settings drive the local loopback sidecar decider
    /// when the Play page's dual-layer RL toggle is enabled.
    /// </summary>
    private Control BuildJevSection(AgentSettings settings)
    {
        var column = UiFactory.Column();

        _spireNetEnabledCheck = UiFactory.Check(Loc.T("启用 SpireNet RL 模型"), settings.SpireNetEnabled);
        _spireNetSidecarUrlEdit = UiFactory.Line(settings.SpireNetSidecarUrl, AgentSettings.DefaultSpireNetSidecarUrl);
        _spireNetAdapterPathEdit = UiFactory.Line(settings.SpireNetAdapterPath, "SpireHost.LiveAdapter.dll");
        _spireNetTemperatureEdit = UiFactory.Line(SettingsInput.FormatTemperature(settings.SpireNetTemperature), "0.00");
        _jevThresholdEdit = UiFactory.Line(SettingsInput.FormatThreshold(settings.JevConfidenceThreshold), "0.35");

        WatchCheck(_spireNetEnabledCheck);
        WatchLine(_spireNetSidecarUrlEdit);
        WatchLine(_spireNetAdapterPathEdit);
        WatchLine(_spireNetTemperatureEdit);
        WatchLine(_jevThresholdEdit);

        column.AddChild(_spireNetEnabledCheck);
        column.AddChild(Labeled(Loc.T("侧车地址"), _spireNetSidecarUrlEdit));
        column.AddChild(Labeled(Loc.T("适配器 DLL 路径"), _spireNetAdapterPathEdit));
        column.AddChild(Labeled(Loc.T("采样温度（0-2）"), _spireNetTemperatureEdit));
        column.AddChild(Labeled(Loc.T("置信度阈值（0-1）"), _jevThresholdEdit));

        _spireNetTestButton = UiFactory.Button(Loc.T("测试 RL 侧车连接"), () => FireAndForget(TestSpireNetConnectionAsync(), "spirenet connection test"), UiFactory.ButtonKind.Ghost);
        _spireNetTestStatus = UiFactory.StatusLine();
        column.AddChild(UiFactory.Row(_spireNetTestButton));
        column.AddChild(_spireNetTestStatus);

        return HelpCard.Build(
            "settings.jev",
            Loc.T("RL 模型 (SpireNet)"),
            Loc.T("启用后，在游玩页勾选「使用 RL 模型出牌」即可由本地 SpireNet 强化学习模型逐步决策，LLM 负责规划与低置信度兜底。\n侧车地址仅允许本机 http:// 回环地址（默认 http://127.0.0.1:8787）。适配器 DLL 需指向本地构建的 SpireHost.LiveAdapter.dll。\n采样温度 0 表示贪心选择，数值越高越随机（范围 0-2）。置信度低于阈值时自动交由 LLM 接手。\n本地推理不计入 LLM 请求上限；连续失败 3 次会暂停 RL 侧车一段时间，期间由 LLM 接手。"),
            column);
    }

    private async Task TestSpireNetConnectionAsync()
    {
        if (Interlocked.Exchange(ref _spireNetTestInFlight, 1) != 0)
            return;

        try
        {
            SaveSettingsFromUi();
            if (!_lastSettingsSaveSucceeded)
                return;

            await GameThread.InvokeAsync(() =>
            {
                if (_spireNetTestButton != null && GodotObject.IsInstanceValid(_spireNetTestButton))
                    _spireNetTestButton.Disabled = true;
                if (_spireNetTestStatus != null && GodotObject.IsInstanceValid(_spireNetTestStatus) && _spireNetTestStatus.IsInsideTree())
                    UiFactory.SetStatusLine(_spireNetTestStatus, Loc.T("正在测试…"));
            });

            string result;
            try
            {
                result = await Task.Run(() => AgentRuntime.Instance.TestSpireNetConnectionAsync(CancellationToken.None));
            }
            catch (Exception ex)
            {
                result = DiagnosticExport.Redact(ex.Message);
            }

            await GameThread.InvokeAsync(() =>
            {
                if (_spireNetTestStatus != null && GodotObject.IsInstanceValid(_spireNetTestStatus) && _spireNetTestStatus.IsInsideTree())
                    UiFactory.SetStatusLine(_spireNetTestStatus, result);
            });
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            WarnOnce("spirenet test failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _spireNetTestInFlight, 0);
            PostToGameThread(() =>
            {
                if (_spireNetTestButton != null && GodotObject.IsInstanceValid(_spireNetTestButton))
                    _spireNetTestButton.Disabled = false;
            });
        }
    }
}
