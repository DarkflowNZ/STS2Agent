using Godot;
using STS2AIAgent.Config;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Ui;

/// <summary>
/// The small form helpers every page uses: labelled rows, drop-down selection by text or metadata,
/// the model drop-down, and the records that tie the settings editors back to their items.
/// </summary>
/// <remarks>
/// Gathered here from the pages, the settings form and the chat card, which each kept a few of them
/// at the bottom of a file that was already past its size budget.
/// </remarks>
internal sealed partial class AgentOverlayHost
{
    /// <summary>
    /// The item an editor built at <paramref name="index"/> belongs to: the one still at that index if
    /// its id agrees (which also keeps a hand-edited file with duplicate ids working), otherwise the
    /// first with that id, otherwise none -- an item deleted elsewhere is not resurrected.
    /// </summary>
    private static T? MatchById<T>(IReadOnlyList<T> items, int index, string id, Func<T, string> idOf)
        where T : class
    {
        if (index < items.Count && string.Equals(idOf(items[index]), id, StringComparison.Ordinal))
        {
            return items[index];
        }

        return items.FirstOrDefault(item => string.Equals(idOf(item), id, StringComparison.Ordinal));
    }

    /// <summary>
    /// Drops every Godot node reference held by the host after <see cref="TearDown"/> frees the
    /// overlay layer, preventing post-teardown ticks, callbacks, or deferred actions from touching
    /// disposed controls.
    /// </summary>
    private void ClearControlReferences()
    {
        _layer = null;
        _host = null;
        _panel = null;
        _dragHandle = null;
        _edgeTab = null;
        _tree = null;
        _placement = null;
        _hudLayer = null;
        _hud = null;
        _tabRow = null;
        _pageHost = null;
        _contentColumn = null;
        _settingsBody = null;
        _settingsScroll = null;
        _themePicker = null;

        _chatLog = null;
        _chatLogView = null;
        _chatEmpty = null;
        _chatInput = null;
        _attachState = null;
        _attachShot = null;
        _showThinking = null;
        _chatReplyLanguageCombo = null;
        _chatThinkingIntensityCombo = null;

        _headerStatus = null;
        _headerStatusPill = null;
        _headerStatusTone = null;
        _hideButton = null;

        _playModeSwitch = null;
        _soloSection = null;
        _coopSection = null;
        _playStatus = null;
        _playSummary = null;
        _playUsage = null;
        _playToggle = null;
        _interceptButton = null;
        _stepButton = null;
        _sendButton = null;
        _soloNext = null;
        _soloResetButton = null;
        _readinessBanner = null;
        _readinessText = null;
        _dualLayerSoloCheck = null;
        _nonCombatOnlyCheck = null;
        _dualLayerCoopCheck = null;
        _jevPanel = null;
        _jevStatus = null;
        _jevLastChoice = null;
        _jevProbabilities = null;
        _jevDanger = null;
        _jevLatency = null;
        _jevFallbackRate = null;

        _dualStatus = null;
        _teammateLive = null;
        _teammateLivePill = null;
        _teammateLiveTone = null;
        _sessionHeadline = null;
        _sessionDetail = null;
        _sessionNext = null;
        _sessionConfigNotice = null;
        _sessionToolsStatus = null;
        _dualLaunchButton = null;
        _dualContinueButton = null;
        _companionChoiceToggle = null;
        _companionMode = null;
        _dualHint = null;
        _teamControlRow = null;
        _teamChat = null;
        _teamChatView = null;
        _teamInput = null;
        _teamSend = null;
        _teamStatus = null;
        _teamControlStatus = null;
        _teamPause = null;
        _teamResume = null;
        _externalAgentBox = null;
        _externalAgentInfo = null;
        _modeSwitchStatus = null;
        _companionSettingsStatus = null;

        _runSummaryCard = null;
        _runSummaryLines = null;
        _runSummaryStatus = null;

        _decisionLog = null;
        _decisionLogView = null;
        _decisionUsage = null;
        _decisionRunSpend = null;
        _decisionUsageTile = null;
        _decisionLogToggle = null;

        _mcpToggle = null;
        _mcpStatus = null;
        _mcpUrlLabel = null;
        _apiAddressLabel = null;
        _mcpClientCard = null;
        _mcpConfigEdit = null;
        _mcpInfoBox = null;

        _maxTokensEdit = null;
        _maxRequestsEdit = null;
        _maxOutputTokensEdit = null;
        _proactiveChatToggle = null;
        _proactiveToneCombo = null;
        _conversationCombo = null;
        _visionCombo = null;
        _hotkeyEdit = null;
        _llmTimeoutEdit = null;
        _minDecisionIntervalEdit = null;
        _saveStatus = null;
        _conversationTest = null;
        _playTest = null;
        _visionTest = null;
        _deleteWarning = null;
        _showAdvanced = null;
        _budgetHint = null;
        _settingsLoadNotice = null;
        _resetStatsButton = null;
        _settingsResetStatsButton = null;
        _budgetInputError = null;

        _experienceCard = null;
        _playerPreferencesEdit = null;
        _playerPreferencesCounter = null;
        _economyPresetButton = null;
        _balancedPresetButton = null;
        _pushPresetButton = null;

        _spireNetEnabledCheck = null;
        _spireNetSidecarUrlEdit = null;
        _spireNetAdapterPathEdit = null;
        _spireNetTemperatureEdit = null;
        _jevThresholdEdit = null;
        _spireNetTestButton = null;
        _spireNetTestStatus = null;
        _expandThinking = null;

        _quickProvider = null;
        _quickKey = null;
        _quickModel = null;
        _quickUrl = null;
        _quickBudget = null;
        _quickModelPicker = null;
        _quickKeyLink = null;
        _quickTestBadge = null;
        _footerModelTest = null;
        _goPlayButton = null;
        _addEndpointButton = null;
        _addModelButton = null;

        _pages.Clear();
        _teamQuickButtons.Clear();
        _modelTestButtons.Clear();
        _modelTestBadges.Clear();
        _endpointEditors.Clear();
        _modelEditors.Clear();
        _settingsAnchors.Clear();
        _settingsJumpButtons.Clear();
        InvalidateLogCaches();
    }

    private static void FireAndForget(Task task, string context)
    {
        _ = task.ContinueWith(
            t =>
            {
                if (t.Exception != null)
                {
                    WarnOnce(context + " failed", t.Exception.GetBaseException());
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private void ReportOverflowIfReady()
    {
        if (_panel != null && GodotObject.IsInstanceValid(_panel)
            && _contentColumn != null && GodotObject.IsInstanceValid(_contentColumn))
        {
            _overflow.Report(_panel, _contentColumn, _tab);
        }
    }

    private static Control Labeled(string label, Control child)
    {
        var row = new HBoxContainer();
        var text = UiFactory.Wrapped(label, 13);
        text.CustomMinimumSize = new Vector2(160, 0);
        text.SizeFlagsHorizontal = Control.SizeFlags.Fill;
        if (child is OptionButton combo) BoundRowCombo(combo);
        child.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(text);
        row.AddChild(child);
        return row;
    }

    /// <summary>Keep a dropdown in a shared row inside the panel; its popup still shows full names.</summary>
    private static void BoundRowCombo(OptionButton combo)
    {
        combo.ClipText = true;
        combo.FitToLongestItem = false;
        combo.CustomMinimumSize = new Vector2(80, 0);
    }

    private static OptionButton FillModelCombo(AgentSettings settings, string? selectedId, bool includeEmpty)
    {
        var combo = UiFactory.Combo();
        var selectedIndex = -1;
        if (includeEmpty)
        {
            combo.AddItem(Loc.T("(默认/无)"));
            combo.SetItemMetadata(0, "");
            if (string.IsNullOrWhiteSpace(selectedId))
            {
                selectedIndex = 0;
            }
        }

        var start = includeEmpty ? 1 : 0;
        if (!includeEmpty && string.IsNullOrWhiteSpace(selectedId))
        {
            combo.AddItem(Loc.T("(未选择)"));
            combo.SetItemMetadata(0, "");
            selectedIndex = 0;
            start = 1;
        }

        for (var i = 0; i < settings.Models.Count; i++)
        {
            var model = settings.Models[i];
            combo.AddItem(model.Label);
            combo.SetItemMetadata(start + i, model.Id);
            if (string.Equals(model.Id, selectedId, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = start + i;
            }
        }

        if (selectedIndex < 0 && !string.IsNullOrWhiteSpace(selectedId))
        {
            combo.AddItem(Loc.T("(绑定不可用：{0})", selectedId));
            combo.SetItemMetadata(combo.ItemCount - 1, selectedId);
            selectedIndex = combo.ItemCount - 1;
        }

        combo.Selected = selectedIndex;
        return combo;
    }

    private static string SelectedText(OptionButton? combo)
    {
        if (combo == null || combo.Selected < 0)
        {
            return string.Empty;
        }

        return combo.GetItemText(combo.Selected);
    }

    private static string SelectedMetadata(OptionButton? combo)
    {
        if (combo == null || combo.Selected < 0)
        {
            return string.Empty;
        }

        return combo.GetItemMetadata(combo.Selected).AsString();
    }

    private static void SelectComboByMetadata(OptionButton combo, string? id)
    {
        for (var i = 0; i < combo.ItemCount; i++)
        {
            if (string.Equals(combo.GetItemMetadata(i).AsString(), id, StringComparison.OrdinalIgnoreCase))
            {
                combo.Selected = i;
                return;
            }
        }

        combo.Selected = 0;
    }

    /// <summary>
    /// A drop-down that shows readable labels and stores ids: each item carries its id as metadata, so
    /// <see cref="SelectedMetadata"/> reads back the stored value whatever language the label is in.
    /// </summary>
    /// <remarks>
    /// An id the list does not know stays visible as its own item, for the same reason
    /// <see cref="SelectByText"/> keeps one: falling back to the first item would rewrite the setting
    /// on the next save without the player having touched it.
    /// </remarks>
    private static OptionButton ChoiceCombo(IReadOnlyList<(string Id, string Label)> choices, string? selectedId)
    {
        var combo = UiFactory.Combo();
        foreach (var (id, label) in choices)
        {
            combo.AddItem(label);
            combo.SetItemMetadata(combo.ItemCount - 1, id);
        }

        for (var i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i].Id, selectedId, StringComparison.OrdinalIgnoreCase))
            {
                combo.Selected = i;
                return combo;
            }
        }

        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            combo.AddItem(selectedId);
            combo.SetItemMetadata(combo.ItemCount - 1, selectedId);
            combo.Selected = combo.ItemCount - 1;
            return combo;
        }

        combo.Selected = choices.Count > 0 ? 0 : -1;
        return combo;
    }

    private static void SelectByText(OptionButton combo, string? value)
    {
        for (var i = 0; i < combo.ItemCount; i++)
        {
            if (string.Equals(combo.GetItemText(i), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.Selected = i;
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            // Preserve an unknown value visibly until the user chooses a supported option.
            // Falling back to item 0 would silently rewrite the model configuration on save.
            combo.AddItem(value);
            combo.Selected = combo.ItemCount - 1;
            return;
        }

        combo.Selected = combo.ItemCount > 0 ? 0 : -1;
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string Trim(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "-";
        }

        text = text.Replace("\n", " ");
        return text.Length <= max ? text : text[..max] + "…";
    }

    private sealed record EndpointEditors(string Id, LineEdit Name, LineEdit Url, LineEdit Key, CheckBox Enabled, OptionButton Protocol);

    private sealed record ModelEditors(
        string Id,
        LineEdit Display,
        LineEdit ModelName,
        OptionButton Endpoint,
        CheckBox Vision,
        OptionButton ThinkingMode,
        OptionButton ThinkingIntensity,
        LineEdit ContextWindow);
}
