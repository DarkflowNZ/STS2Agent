using System.Text.Json;
using STS2AIAgent.Server;

namespace STS2AIAgent.Agent;

/// <summary>
/// One rejected act index: which field was wrong, what was submitted, and the indices the latest
/// payload actually offers.
/// </summary>
/// <remarks>
/// The validator used to answer with a bare message string, and the envelope around it carried only
/// an echo of what the caller had just sent. A model that guessed a stale <c>card_index</c> learned
/// that it was wrong and nothing about what would have been right, while the "action is not
/// available" answer next to it already carried <c>available_actions</c>.
///
/// The indices are free here: deciding that an index is stale means the validator is already holding
/// the payload that lists the good ones. <see cref="ToApiException"/> renders this as the same error
/// object the HTTP boundary sends (<c>code</c>, <c>message</c>, <c>details</c>, <c>retryable</c>), so
/// the HTTP API, the in-game loop, and the native MCP tool all answer an index mistake with one
/// shape -- and with the human-readable message unchanged, as <c>error.message</c>.
/// </remarks>
internal sealed record ActIndexError(
    int StatusCode,
    string Code,
    string Message,
    string Field,
    int? Submitted,
    string? ValidField,
    IReadOnlyList<int> ValidIndices,
    bool Locked = false)
{
    /// <summary>
    /// The shared error envelope for this rejection, with the submitted indexes appended as the
    /// surfaces have always echoed them.
    /// </summary>
    public ApiException ToApiException(string action, IReadOnlyList<string>? availableActions = null) =>
        new(StatusCode, Code, Message, new
        {
            action,
            field = Field,
            submitted = Submitted,
            valid_field = ValidField,
            valid_indices = ValidIndices,
            locked = Locked,
            available_actions = availableActions
        });
}

internal static partial class ActIndexValidator
{
    /// <summary>Whether the action cannot be dispatched without one of the indices it reads.</summary>
    internal static bool RequiresIndex(string action) =>
        OptionPaths.ContainsKey(action) &&
        !string.Equals(action, "resolve_rewards", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where an action's option index lives in the compact state, primary path first.</summary>
    private static readonly Dictionary<string, string[][]> OptionPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["play_card"] = new[] { new[] { "combat", "hand" } },
        ["choose_map_node"] = new[] { new[] { "map", "options" }, new[] { "map", "nodes" } },
        ["choose_event_option"] = new[] { new[] { "event", "options" } },
        ["choose_reward_card"] = new[] { new[] { "reward", "cards" } },
        ["claim_reward"] = new[] { new[] { "reward", "rewards" } },
        // resolve_rewards spends its option_index on the card choice (0/1/2 pick, -1 skip), so the
        // list it is judged against is reward.cards -- the same list choose_reward_card reads.
        ["resolve_rewards"] = new[] { new[] { "reward", "cards" } },
        ["select_deck_card"] = new[] { new[] { "selection", "cards" } },
        ["select_character"] = new[] { new[] { "character_select", "characters" }, new[] { "multiplayer_lobby", "characters" } },
        ["buy_card"] = new[] { new[] { "shop", "cards" } },
        ["buy_relic"] = new[] { new[] { "shop", "relics" } },
        ["buy_potion"] = new[] { new[] { "shop", "potions" } },
        ["buy_blitz_entry"] = new[] { new[] { "shop", "blitz_entries" } },
        ["choose_rest_option"] = new[] { new[] { "rest", "options" } },
        ["choose_treasure_relic"] = new[] { new[] { "chest", "relics" }, new[] { "chest", "options" } },
        ["choose_capstone_option"] = new[] { new[] { "capstone", "options" } },
        ["choose_bundle"] = new[] { new[] { "bundles" } },
        ["choose_timeline_epoch"] = new[] { new[] { "timeline", "slots" }, new[] { "timeline", "epochs" }, new[] { "timeline", "options" } },
        ["use_potion"] = new[] { new[] { "run", "potions" } },
        ["discard_potion"] = new[] { new[] { "run", "potions" } }
    };

    private const string HandPath = "combat.hand";

    private const string HandCidPath = "combat.hand[].cid";

    /// <summary>
    /// Resolves <c>card_cid</c> to its current hand index for <c>play_card</c>, or returns an error
    /// naming <c>card_cid</c> and the valid hand IDs (with a swap hint if it matches a hand index).
    /// </summary>
    public static ActIndexError? ResolveCardCid(
        long? cardCid,
        string compactStateJson,
        out int? resolvedIndex)
    {
        resolvedIndex = null;
        if (cardCid is not { } cid)
        {
            return null;
        }

        var (validIndices, validCids, cidToIndex) = ReadHandIdentifiers(compactStateJson);
        var validCidsForError = validCids.Where(value => value <= int.MaxValue).Select(value => (int)value).ToArray();
        if (cid < 0)
        {
            return new ActIndexError(
                400,
                "invalid_request",
                $"card_cid {cid} must be >= 0 (valid card_cid values: [{string.Join(", ", validCids)}]).",
                "card_cid",
                cid >= int.MinValue ? (int)cid : null,
                HandCidPath,
                validCidsForError);
        }

        if (cid > uint.MaxValue)
        {
            return OutOfRange(
                $"card_cid {cid} is out of range (must be 0..{uint.MaxValue}; valid card_cid values: [{string.Join(", ", validCids)}]).",
                "card_cid",
                null,
                HandCidPath,
                validCidsForError);
        }

        if (cidToIndex.TryGetValue((uint)cid, out var index))
        {
            resolvedIndex = index;
            return null;
        }

        var swapHint = cid <= int.MaxValue && validIndices.Contains((int)cid)
            ? $" (it matches hand index i={cid}; pass card_index={cid} or use card_cid from combat.hand[].cid: [{string.Join(", ", validCids)}])"
            : $" (valid card_cid values: [{string.Join(", ", validCids)}])";
        return OutOfRange(
            $"card_cid {cid} is not in the latest combat.hand[].cid{swapHint}.",
            "card_cid",
            cid <= int.MaxValue ? (int)cid : null,
            HandCidPath,
            validCidsForError);
    }

    /// <summary>
    /// Option-index values that are commands rather than list positions, by action. A sentinel is
    /// never judged against the payload list: resolve_rewards' -1 means "skip the card reward", and
    /// no card list contains it.
    /// </summary>
    private static readonly Dictionary<string, HashSet<int>> IndexSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["resolve_rewards"] = new HashSet<int> { -1 }
    };

    private const string HandTargetPath = "combat.hand[].targets";

    /// <summary>
    /// The index rejection for these parameters, or null when they are usable. Every rejection names
    /// the offending field, the submitted value, and the indices the latest payload offers for it.
    /// </summary>
    public static ActIndexError? Validate(
        string action,
        int? cardIndex,
        int? targetIndex,
        int? optionIndex,
        string availableActionsJson,
        string compactStateJson,
        long? cardCid = null,
        string? wrongCardId = null)
    {
        var requiresIndex = false;
        var requiresTarget = false;
        try
        {
            using var actions = JsonDocument.Parse(string.IsNullOrWhiteSpace(availableActionsJson) ? "[]" : availableActionsJson);
            if (actions.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in actions.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                    if (!string.Equals(name, action, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    requiresIndex = ReadBool(item, "requires_index");
                    requiresTarget = ReadBool(item, "requires_target");
                    break;
                }
            }
        }
        catch (JsonException)
        {
        }

        var playCard = string.Equals(action, "play_card", StringComparison.OrdinalIgnoreCase);
        var index = playCard ? cardIndex : optionIndex;

        // The payload is read before the parameters are judged, because every answer below reports
        // the indices the caller could have used and those only exist in the payload. A payload that
        // cannot be parsed still leaves the "must come from the latest payload" answers intact, so
        // the missing-parameter checks do not depend on it.
        var state = TryParse(compactStateJson);
        try
        {
            var root = state?.RootElement ?? default;
            var optionList = playCard
                ? IndexListAt(root, OptionPaths["play_card"])
                : IndexListAt(root, OptionPaths.TryGetValue(action, out var paths) ? paths : null);
            var targetList = playCard && cardIndex is int card
                ? ReadCardTargets(root, card) ?? Array.Empty<int>()
                : Array.Empty<int>();

            if (requiresIndex && index is null)
            {
                if (playCard)
                {
                    return Missing("card_index must come from the latest combat.hand.", "card_index", HandPath, optionList.Indices);
                }

                if (string.Equals(action, "select_deck_card", StringComparison.OrdinalIgnoreCase) && optionList.Found)
                {
                    var (_, cardSummary) = ReadSelectionCardOptions(root, OptionPaths[action]);
                    var validList = cardSummary.Length > 0 ? cardSummary : string.Join(", ", optionList.Indices);
                    string message;
                    if (!string.IsNullOrWhiteSpace(wrongCardId))
                    {
                        var matches = FindMatchingCardIndices(root, OptionPaths[action], wrongCardId);
                        var matchHint = matches.Count == 1
                            ? $"\"{wrongCardId}\" is a card_id, not an integer option_index (use option_index={matches[0]})."
                            : matches.Count > 1
                                ? $"\"{wrongCardId}\" is a card_id, not an integer option_index (matching option_index values: [{string.Join(", ", matches)}])."
                                : "select_deck_card uses integer option_index from selection.cards[].i, not card_id, card_cid, or card_index.";
                        message = $"option_index must come from the latest selection.cards (selection.cards[].i: [{validList}]); {matchHint}";
                    }
                    else
                    {
                        message = cardCid != null || cardIndex != null
                            ? $"option_index must come from the latest selection.cards (valid option_index values: [{validList}]); select_deck_card uses option_index, not card_cid or card_index."
                            : $"option_index must come from the latest selection.cards (valid option_index values: [{validList}]).";
                    }

                    return Missing(message, "option_index", optionList.Field, optionList.Indices);
                }

                if (IsShopIndexedAction(action) && optionList.Found)
                {
                    var (usableIndices, usableSummary) = ReadUsableShopOptions(action, root, OptionPaths[action]);
                    var validIndices = usableIndices.Count > 0 ? usableIndices : optionList.Indices;
                    var validText = usableSummary.Length > 0
                        ? $"affordable: [{usableSummary}]"
                        : $"valid option_index values: [{string.Join(", ", validIndices)}]";
                    var wrongFieldHint = !string.IsNullOrWhiteSpace(wrongCardId)
                        ? $"; {action} uses integer option_index, not card_id, card_cid, or card_index."
                        : cardCid != null || cardIndex != null
                            ? $"; {action} uses option_index, not card_cid or card_index."
                            : ".";
                    return Missing(
                        $"option_index must come from the latest {optionList.Field} ({validText}){wrongFieldHint}",
                        "option_index",
                        optionList.Field,
                        validIndices);
                }

                if (IsPotionIndexedAction(action) && optionList.Found)
                {
                    var (usableIndices, usableSummary) = ReadUsablePotionOptions(action, root, OptionPaths[action]);
                    var validIndices = usableIndices.Count > 0 ? usableIndices : optionList.Indices;
                    var modeLabel = string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase)
                        ? "discardable"
                        : "usable";
                    var validText = usableSummary.Length > 0
                        ? $"{modeLabel}: [{usableSummary}]"
                        : $"valid option_index values: [{string.Join(", ", validIndices)}]";
                    var wrongFieldHint = !string.IsNullOrWhiteSpace(wrongCardId)
                        ? $"; {action} uses integer option_index, not card_id, option_id, card_cid, or card_index."
                        : cardCid != null || cardIndex != null
                            ? $"; {action} uses option_index, not card_cid or card_index."
                            : ".";
                    return Missing(
                        $"option_index must come from the latest {optionList.Field} ({validText}){wrongFieldHint}",
                        "option_index",
                        optionList.Field,
                        validIndices);
                }

                if (string.Equals(action, "claim_reward", StringComparison.OrdinalIgnoreCase) && optionList.Found)
                {
                    var (claimableIndices, claimableSummary) = ReadClaimableRewardOptions(root, OptionPaths[action]);
                    var validIndices = claimableIndices.Count > 0 ? claimableIndices : optionList.Indices;
                    var validText = claimableSummary.Length > 0
                        ? $"claimable: [{claimableSummary}]"
                        : $"valid option_index values: [{string.Join(", ", validIndices)}]";
                    var wrongFieldHint = !string.IsNullOrWhiteSpace(wrongCardId)
                        ? "; claim_reward uses integer option_index, not card_id, option_id, card_cid, or card_index."
                        : cardCid != null || cardIndex != null
                            ? "; claim_reward uses option_index, not card_cid or card_index."
                            : ".";
                    return Missing(
                        $"option_index must come from the latest {optionList.Field} ({validText}){wrongFieldHint}",
                        "option_index",
                        optionList.Field,
                        validIndices);
                }

                if (string.Equals(action, "choose_rest_option", StringComparison.OrdinalIgnoreCase) && optionList.Found)
                {
                    var (enabledIndices, enabledSummary) = ReadEnabledRestOptions(root, OptionPaths[action]);
                    var validIndices = enabledIndices.Count > 0 ? enabledIndices : optionList.Indices;
                    var wrongFieldHint = !string.IsNullOrWhiteSpace(wrongCardId)
                        ? " choose_rest_option uses integer option_index, not card_id, option_id, card_cid, or card_index."
                        : cardCid != null || cardIndex != null
                            ? " choose_rest_option uses option_index, not card_cid or card_index."
                            : string.Empty;
                    var message = (enabledSummary.Length > 0
                        ? $"option_index must come from the latest rest.options (enabled: [{enabledSummary}])."
                        : "option_index must come from the latest rest.options.") + wrongFieldHint;
                    return Missing(message, "option_index", optionList.Field, validIndices);
                }

                if (!string.IsNullOrWhiteSpace(wrongCardId) || cardCid != null || cardIndex != null)
                {
                    var listName = optionList.Field ?? "payload";
                    var validList = string.Join(", ", optionList.Indices);
                    var validText = optionList.Found ? $" (valid option_index values: [{validList}])" : string.Empty;
                    var fieldHint = !string.IsNullOrWhiteSpace(wrongCardId)
                        ? $"{action} uses integer option_index, not card_id, card_cid, or card_index."
                        : $"{action} uses option_index, not card_cid or card_index.";
                    return Missing(
                        $"option_index must come from the latest {listName}{validText}; {fieldHint}",
                        "option_index",
                        optionList.Field,
                        optionList.Indices);
                }

                return Missing("option_index must come from the latest payload.", "option_index", optionList.Field, optionList.Indices);
            }

            if (requiresTarget && targetIndex is null)
            {
                return Missing("target_index must come from the latest payload.", "target_index", HandTargetPath, targetList);
            }

            if (state is null)
            {
                return null;
            }

            if (playCard && cardIndex is int playedCard)
            {
                if (!optionList.Indices.Contains(playedCard))
                {
                    var message = $"card_index {playedCard} is not in the latest combat.hand.";
                    if (playedCard >= 0)
                    {
                        var (validIndices, _, cidToIndex) = ReadHandIdentifiers(compactStateJson);
                        if (cidToIndex.ContainsKey((uint)playedCard))
                        {
                            message = $"card_index {playedCard} is not in the latest combat.hand (it matches card_cid={playedCard}; pass card_cid={playedCard} or use card_index in [{string.Join(", ", validIndices)}]).";
                        }
                    }

                    return OutOfRange(message, "card_index", playedCard, HandPath, optionList.Indices);
                }

                if (targetList.Count > 0)
                {
                    if (targetIndex is null)
                    {
                        return Missing("target_index must come from the latest payload for this card.", "target_index", HandTargetPath, targetList);
                    }

                    if (!targetList.Contains(targetIndex.Value))
                    {
                        return OutOfRange($"target_index {targetIndex.Value} is not in the latest targets for card {playedCard}.", "target_index", targetIndex, HandTargetPath, targetList);
                    }
                }
            }
            else if (!playCard && index is int option && optionList.Found)
            {
                // A declared sentinel (resolve_rewards' -1 = skip) is a command, not a position, so
                // it is never judged against the list.
                var sentinel = IndexSentinels.TryGetValue(action, out var sentinels) && sentinels.Contains(option);
                if (!sentinel && !optionList.Indices.Contains(option))
                {
                    if (string.Equals(action, "select_deck_card", StringComparison.OrdinalIgnoreCase))
                    {
                        var (_, cardSummary) = ReadSelectionCardOptions(root, OptionPaths[action]);
                        var validList = cardSummary.Length > 0 ? cardSummary : string.Join(", ", optionList.Indices);
                        var message = $"option_index {option} is not in the latest payload for select_deck_card (selection.cards[].i: [{validList}]).";
                        if (option >= 0)
                        {
                            var (_, _, cidToIndex) = ReadHandIdentifiers(compactStateJson);
                            if (cidToIndex.ContainsKey((uint)option))
                            {
                                message = $"option_index {option} is not in the latest payload for select_deck_card (it matches combat.hand[].cid={option}; select_deck_card uses option_index from selection.cards[].i: [{validList}]).";
                            }
                        }

                        return OutOfRange(message, "option_index", option, optionList.Field, optionList.Indices);
                    }

                    if (IsShopIndexedAction(action))
                    {
                        var (usableIndices, usableSummary) = ReadUsableShopOptions(action, root, OptionPaths[action]);
                        var validIndices = usableIndices.Count > 0 ? usableIndices : optionList.Indices;
                        var message = usableSummary.Length > 0
                            ? $"option_index {option} is not in the latest payload for {action} (affordable {optionList.Field}[].i: [{usableSummary}])."
                            : $"option_index {option} is not in the latest payload for {action}.";
                        return OutOfRange(message, "option_index", option, optionList.Field, validIndices);
                    }

                    if (IsPotionIndexedAction(action))
                    {
                        var (usableIndices, usableSummary) = ReadUsablePotionOptions(action, root, OptionPaths[action]);
                        var validIndices = usableIndices.Count > 0 ? usableIndices : optionList.Indices;
                        var modeLabel = string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase)
                            ? "discardable"
                            : "usable";
                        var message = usableSummary.Length > 0
                            ? $"option_index {option} is not in the latest payload for {action} ({modeLabel} {optionList.Field}[].i: [{usableSummary}])."
                            : $"option_index {option} is not in the latest payload for {action}.";
                        return OutOfRange(message, "option_index", option, optionList.Field, validIndices);
                    }

                    if (string.Equals(action, "claim_reward", StringComparison.OrdinalIgnoreCase))
                    {
                        var (claimableIndices, claimableSummary) = ReadClaimableRewardOptions(root, OptionPaths[action]);
                        var validIndices = claimableIndices.Count > 0 ? claimableIndices : optionList.Indices;
                        var message = claimableSummary.Length > 0
                            ? $"option_index {option} is not in the latest payload for claim_reward (claimable {optionList.Field}[].i: [{claimableSummary}])."
                            : $"option_index {option} is not in the latest payload for claim_reward.";
                        return OutOfRange(message, "option_index", option, optionList.Field, validIndices);
                    }

                    if (string.Equals(action, "choose_rest_option", StringComparison.OrdinalIgnoreCase))
                    {
                        var (enabledIndices, enabledSummary) = ReadEnabledRestOptions(root, OptionPaths[action]);
                        var validIndices = enabledIndices.Count > 0 ? enabledIndices : optionList.Indices;
                        var message = enabledSummary.Length > 0
                            ? $"option_index {option} is not in the latest payload for choose_rest_option (enabled rest.options[].i: [{enabledSummary}])."
                            : $"option_index {option} is not in the latest payload for choose_rest_option.";
                        return OutOfRange(message, "option_index", option, optionList.Field, validIndices);
                    }

                    return OutOfRange($"option_index {option} is not in the latest payload for {action}.", "option_index", option, optionList.Field, optionList.Indices);
                }

                if (IsShopIndexedAction(action) &&
                    FindIndexedItem(root, OptionPaths[action], option) is { } shopItem &&
                    !IsUsable(action, shopItem))
                {
                    var (usableIndices, usableSummary) = ReadUsableShopOptions(action, root, OptionPaths[action]);
                    var itemId = ReadShopItemId(action, shopItem);
                    var label = string.IsNullOrEmpty(itemId) ? string.Empty : $" ({itemId})";
                    var reason = IsOutOfStock(shopItem) ? "is out of stock" : "is not affordable";
                    var message = usableSummary.Length > 0
                        ? $"option_index {option}{label} {reason} (affordable {optionList.Field}[].i: [{usableSummary}])."
                        : $"option_index {option}{label} {reason}.";
                    return OutOfRange(message, "option_index", option, optionList.Field, usableIndices, locked: true);
                }

                if (IsPotionIndexedAction(action))
                {
                    var potionError = ValidatePotionOption(action, option, targetIndex, root, optionList);
                    if (potionError != null)
                    {
                        return potionError;
                    }
                }

                if (string.Equals(action, "claim_reward", StringComparison.OrdinalIgnoreCase))
                {
                    var rewardError = ValidateClaimRewardOption(option, root, optionList);
                    if (rewardError != null)
                    {
                        return rewardError;
                    }
                }

                if (string.Equals(action, "choose_event_option", StringComparison.OrdinalIgnoreCase) &&
                    IsLockedIndex(root, OptionPaths[action], option))
                {
                    return OutOfRange($"option_index {option} is locked.", "option_index", option, optionList.Field, optionList.Indices, locked: true);
                }

                if (string.Equals(action, "choose_rest_option", StringComparison.OrdinalIgnoreCase) &&
                    FindIndexedItem(root, OptionPaths[action], option) is { } restOption)
                {
                    if (ReadDisabledFlag(restOption))
                    {
                        var (enabledIndices, enabledSummary) = ReadEnabledRestOptions(root, OptionPaths[action]);
                        var optionId = ReadOptionId(restOption);
                        var label = string.IsNullOrEmpty(optionId) ? string.Empty : $" ({optionId})";
                        var message = enabledSummary.Length > 0
                            ? $"option_index {option}{label} is disabled (enabled rest.options[].i: [{enabledSummary}])."
                            : $"option_index {option}{label} is disabled.";
                        return OutOfRange(message, "option_index", option, optionList.Field, enabledIndices, locked: true);
                    }

                    if (ReadBool(restOption, "requires_target"))
                    {
                        var validTargets = ReadIntArray(restOption, "valid_target_indices");
                        if (targetIndex is null)
                        {
                            return Missing(
                                $"target_index must come from rest.options[].valid_target_indices for option_index {option}.",
                                "target_index",
                                "rest.options[].valid_target_indices",
                                validTargets);
                        }

                        if (validTargets.Count > 0 && !validTargets.Contains(targetIndex.Value))
                        {
                            return OutOfRange(
                                $"target_index {targetIndex.Value} is not in valid_target_indices for rest option {option}.",
                                "target_index",
                                targetIndex,
                                "rest.options[].valid_target_indices",
                                validTargets);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
        finally
        {
            state?.Dispose();
        }

        return null;
    }

    /// <summary>A required parameter was not submitted, so nothing was out of range yet.</summary>
    private static ActIndexError Missing(string message, string field, string? validField, IReadOnlyList<int> validIndices) =>
        new(400, "invalid_request", message, field, null, validField, validIndices);

    /// <summary>The submitted index is not one the latest payload offers.</summary>
    private static ActIndexError OutOfRange(
        string message,
        string field,
        int? submitted,
        string? validField,
        IReadOnlyList<int> validIndices,
        bool locked = false) =>
        new(409, "invalid_target", message, field, submitted, validField, validIndices, locked);

    public static bool IsUnsettled(string? actResultJson)
    {
        if (string.IsNullOrWhiteSpace(actResultJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(actResultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String &&
                string.Equals(status.GetString(), "pending", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (root.TryGetProperty("stable", out var stable) &&
                stable.ValueKind is JsonValueKind.False)
            {
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    /// <summary>
    /// The index an act left out when the payload leaves exactly one usable choice for it, else null
    /// (W7). A gateway that truncates streamed tool arguments drops the index after the action name;
    /// when there is only one card that can be played or one option that can be taken, the act is
    /// complete without it and asking the model again would only spend a request.
    /// </summary>
    public static int? ResolveUniqueIndex(string action, string? compactStateJson)
    {
        if (!OptionPaths.TryGetValue(action, out var paths))
        {
            return null;
        }

        using var document = TryParse(compactStateJson ?? string.Empty);
        if (document == null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var usable = new SortedSet<int>();
        foreach (var path in paths)
        {
            if (!TryGetArray(document.RootElement, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && TryReadIndex(item, out var index) && IsUsable(action, item))
                {
                    usable.Add(index);
                }
            }

            // The primary list only: a fallback path is another shape of the same list.
            break;
        }

        return usable.Count == 1 ? usable.Min : null;
    }

    /// <summary>The only valid target of this card, when it has exactly one.</summary>
    public static int? ResolveUniqueTarget(int cardIndex, string? compactStateJson)
    {
        using var document = TryParse(compactStateJson ?? string.Empty);
        if (document == null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var targets = ReadCardTargets(document.RootElement, cardIndex);
        return targets is { Count: 1 } ? targets[0] : null;
    }

    /// <summary>Whether a list entry can be chosen: not unplayable, locked, disabled, empty or unclaimable.</summary>
    private static bool IsUsable(string action, JsonElement item)
    {
        static bool IsFalse(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.False;

        if (string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase))
        {
            if (IsFalse(item, "discard") || IsFalse(item, "can_discard") || ReadLockedFlag(item))
            {
                return false;
            }

            return !item.TryGetProperty("potion_id", out var discardPotion) || discardPotion.ValueKind == JsonValueKind.String;
        }

        if (IsFalse(item, "playable") || IsFalse(item, "enabled") || IsFalse(item, "usable") || IsFalse(item, "can_use") || IsFalse(item, "claimable")
            || IsFalse(item, "affordable") || IsFalse(item, "enough_gold") || IsFalse(item, "stocked") || IsFalse(item, "is_stocked")
            || IsFalse(item, "available") || IsFalse(item, "actionable") || ReadLockedFlag(item))
        {
            return false;
        }

        return !item.TryGetProperty("potion_id", out var potion) || potion.ValueKind == JsonValueKind.String;
    }

    private static JsonDocument? TryParse(string json)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ReadBool(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Every index one action's payload offers, plus the path it came from.
    /// </summary>
    /// <remarks>
    /// The union across the action's paths is what the membership check below accepts, so it is also
    /// what a rejection has to report: naming fewer indices than the validator would have taken
    /// would send the caller looking for an index that was fine all along. <see cref="Field"/> names
    /// the primary path it read, for a caller that has to re-read the payload itself.
    /// </remarks>
    private readonly record struct IndexList(string Field, IReadOnlyList<int> Indices, bool Found);

    private static IndexList IndexListAt(JsonElement root, IReadOnlyList<string[]>? paths)
    {
        if (paths == null || paths.Count == 0 || root.ValueKind != JsonValueKind.Object)
        {
            return new IndexList(string.Empty, Array.Empty<int>(), false);
        }

        var field = string.Empty;
        var found = false;
        var indices = new SortedSet<int>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            if (!found)
            {
                field = string.Join(".", path);
            }

            found = true;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && TryReadIndex(item, out var value))
                {
                    indices.Add(value);
                }
            }
        }

        return new IndexList(field, indices.ToArray(), found);
    }

    private static bool IsLockedIndex(JsonElement root, IReadOnlyList<string[]> paths, int index)
    {
        var item = FindIndexedItem(root, paths, index);
        if (item == null)
        {
            return false;
        }

        return ReadLockedFlag(item.Value);
    }

    private static JsonElement? FindIndexedItem(JsonElement root, IReadOnlyList<string[]> paths, int index)
    {
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (TryReadIndex(item, out var value) && value == index)
                {
                    return item;
                }
            }
        }

        return null;
    }

    private static bool TryReadIndex(JsonElement item, out int value)
    {
        if (item.TryGetProperty("i", out var i) && i.TryGetInt32(out value))
        {
            return true;
        }

        if (item.TryGetProperty("index", out var index) && index.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool ReadLockedFlag(JsonElement item)
    {
        if (item.TryGetProperty("locked", out var locked) && locked.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return item.TryGetProperty("is_locked", out var isLocked) && isLocked.ValueKind == JsonValueKind.True;
    }

    private static bool ReadDisabledFlag(JsonElement item)
    {
        if (item.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
        {
            return true;
        }

        return item.TryGetProperty("is_enabled", out var isEnabled) && isEnabled.ValueKind == JsonValueKind.False;
    }

    private static string? ReadOptionId(JsonElement item) =>
        item.TryGetProperty("option_id", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<int> ReadIntArray(JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<int>();
        }

        var list = new List<int>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.TryGetInt32(out var value))
            {
                list.Add(value);
            }
        }

        return list;
    }

    private static (IReadOnlyList<int> Indices, IReadOnlyList<uint> Cids, Dictionary<uint, int> CidToIndex) ReadHandIdentifiers(string? compactStateJson)
    {
        var indices = new SortedSet<int>();
        var cids = new SortedSet<uint>();
        var cidToIndex = new Dictionary<uint, int>();
        using var document = TryParse(compactStateJson ?? string.Empty);
        if (document == null || !TryGetArray(document.RootElement, new[] { "combat", "hand" }, out var hand))
        {
            return (Array.Empty<int>(), Array.Empty<uint>(), cidToIndex);
        }

        foreach (var card in hand.EnumerateArray())
        {
            if (card.ValueKind != JsonValueKind.Object || !TryReadIndex(card, out var index))
            {
                continue;
            }

            indices.Add(index);
            if ((card.TryGetProperty("cid", out var cidProp) || card.TryGetProperty("combat_card_id", out cidProp))
                && cidProp.ValueKind == JsonValueKind.Number
                && cidProp.TryGetUInt32(out var cid))
            {
                cids.Add(cid);
                cidToIndex.TryAdd(cid, index);
            }
        }

        return (indices.ToArray(), cids.ToArray(), cidToIndex);
    }

    private static IReadOnlyList<int>? ReadCardTargets(JsonElement root, int cardIndex)
    {
        if (!TryGetArray(root, new[] { "combat", "hand" }, out var hand))
        {
            return null;
        }

        foreach (var card in hand.EnumerateArray())
        {
            if (card.ValueKind != JsonValueKind.Object ||
                !TryReadIndex(card, out var value) ||
                value != cardIndex)
            {
                continue;
            }

            if ((!card.TryGetProperty("targets", out var targets) &&
                 !card.TryGetProperty("valid_target_indices", out targets)) ||
                targets.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<int>();
            }

            var list = new List<int>();
            foreach (var target in targets.EnumerateArray())
            {
                if (target.TryGetInt32(out var targetIndex))
                {
                    list.Add(targetIndex);
                }
            }

            return list;
        }

        return null;
    }

    private static bool TryGetArray(JsonElement root, IReadOnlyList<string> path, out JsonElement array)
    {
        array = default;
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return false;
            }
        }

        if (current.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        array = current;
        return true;
    }
}
