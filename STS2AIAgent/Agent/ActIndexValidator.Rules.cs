using System.Text.Json;

namespace STS2AIAgent.Agent;

internal static partial class ActIndexValidator
{
    private const string PotionTargetPath = "run.potions[].targets";
    private const string RestTargetPath = "rest.options[].valid_target_indices";

    /// <summary>
    /// The only valid target of an indexed action (<c>use_potion</c>, <c>choose_rest_option</c>),
    /// when the selected entry has exactly one target, else null.
    /// </summary>
    public static int? ResolveUniqueTarget(string action, int optionIndex, string? compactStateJson)
    {
        using var document = TryParse(compactStateJson ?? string.Empty);
        if (document == null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var root = document.RootElement;
        if (string.Equals(action, "use_potion", StringComparison.OrdinalIgnoreCase))
        {
            if (FindIndexedItem(root, OptionPaths["use_potion"], optionIndex) is not { } potion
                || !IsUsable(action, potion))
            {
                return null;
            }

            var targets = ReadIntArray(potion, "targets");
            if (targets.Count == 0)
            {
                targets = ReadIntArray(potion, "valid_target_indices");
            }
            return targets.Count == 1 ? targets[0] : null;
        }

        if (string.Equals(action, "choose_rest_option", StringComparison.OrdinalIgnoreCase))
        {
            if (FindIndexedItem(root, OptionPaths["choose_rest_option"], optionIndex) is not { } restOption
                || ReadDisabledFlag(restOption)
                || !ReadBool(restOption, "requires_target"))
            {
                return null;
            }

            var targets = ReadIntArray(restOption, "valid_target_indices");
            return targets.Count == 1 ? targets[0] : null;
        }

        return null;
    }

    /// <summary>
    /// Explains why an action absent from <paramref name="legalActions"/> cannot be taken right now,
    /// adding a shop-state hint when the caller confused open vs. closed merchant inventory.
    /// </summary>
    public static string DescribeIllegalAction(
        string action,
        string? compactStateJson,
        IReadOnlyList<string> legalActions)
    {
        const string baseMessage = "Action is not in available_actions.";
        using var state = TryParse(compactStateJson ?? string.Empty);
        if (state == null || state.RootElement.ValueKind != JsonValueKind.Object)
        {
            return baseMessage;
        }

        if (!state.RootElement.TryGetProperty("shop", out var shop) || shop.ValueKind != JsonValueKind.Object)
        {
            return baseMessage;
        }

        bool? shopOpen = null;
        if (shop.TryGetProperty("open", out var openProp) && openProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            shopOpen = openProp.GetBoolean();
        }
        else if (shop.TryGetProperty("is_open", out var isOpenProp) && isOpenProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            shopOpen = isOpenProp.GetBoolean();
        }

        if (shopOpen == true)
        {
            if (string.Equals(action, "open_shop_inventory", StringComparison.OrdinalIgnoreCase))
            {
                return $"{baseMessage} Shop inventory is already open (shop.open=true); do not call open_shop_inventory—buy directly with option_index or call close_shop_inventory.";
            }

            if (string.Equals(action, "proceed", StringComparison.OrdinalIgnoreCase) &&
                legalActions.Contains("close_shop_inventory", StringComparer.OrdinalIgnoreCase))
            {
                return $"{baseMessage} Shop inventory is still open (shop.open=true); call close_shop_inventory before proceed.";
            }
        }
        else if (shopOpen == false &&
            (IsShopIndexedAction(action) || string.Equals(action, "remove_card_at_shop", StringComparison.OrdinalIgnoreCase)) &&
            legalActions.Contains("open_shop_inventory", StringComparer.OrdinalIgnoreCase))
        {
            return $"{baseMessage} Shop inventory is closed (shop.open=false); call open_shop_inventory first.";
        }

        return baseMessage;
    }

    private static bool IsShopIndexedAction(string action) =>
        string.Equals(action, "buy_card", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(action, "buy_relic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(action, "buy_potion", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(action, "buy_blitz_entry", StringComparison.OrdinalIgnoreCase);

    private static bool IsPotionIndexedAction(string action) =>
        string.Equals(action, "use_potion", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase);

    private static bool IsOutOfStock(JsonElement item) =>
        (item.TryGetProperty("stocked", out var stocked) && stocked.ValueKind == JsonValueKind.False) ||
        (item.TryGetProperty("is_stocked", out var isStocked) && isStocked.ValueKind == JsonValueKind.False) ||
        (item.TryGetProperty("available", out var available) && available.ValueKind == JsonValueKind.False);

    private static bool IsEmptyPotionSlot(JsonElement item) =>
        item.TryGetProperty("potion_id", out var potionId) && potionId.ValueKind != JsonValueKind.String;

    private static string? ReadPotionId(JsonElement item)
    {
        if (item.TryGetProperty("potion_id", out var potionId) && potionId.ValueKind == JsonValueKind.String)
        {
            return potionId.GetString();
        }

        if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
        {
            return id.GetString();
        }

        return null;
    }

    private static string? ReadShopItemId(string action, JsonElement item)
    {
        var prop = action.ToLowerInvariant() switch
        {
            "buy_card" => "card_id",
            "buy_relic" => "relic_id",
            "buy_potion" => "potion_id",
            "buy_blitz_entry" => "name",
            _ => null
        };
        if (prop != null && item.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    /// <summary>
    /// Reads a non-integer card identifier mistakenly supplied on an indexed action, such as
    /// <c>card_id: "BASH"</c> or a string <c>option_index</c>/<c>card_cid</c>/<c>card_index</c>.
    /// </summary>
    public static string? ReadWrongCardIdentifier(
        JsonElement args,
        int? optionIndex,
        long? cardCid,
        int? cardIndex)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (TryReadNonEmptyString(args, "card_id", out var cardId))
        {
            return cardId;
        }

        if (TryReadNonEmptyString(args, "option_id", out var optionId))
        {
            return optionId;
        }

        if (optionIndex == null && TryReadNonEmptyString(args, "option_index", out var optionText))
        {
            return optionText;
        }

        if (cardCid == null && TryReadNonEmptyString(args, "card_cid", out var cidText))
        {
            return cidText;
        }

        if (cardIndex == null && TryReadNonEmptyString(args, "card_index", out var indexText))
        {
            return indexText;
        }

        return null;
    }

    private static bool TryReadNonEmptyString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var trimmed = prop.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                value = trimmed;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static (IReadOnlyList<int> Indices, string Summary) ReadSelectionCardOptions(
        JsonElement root,
        IReadOnlyList<string[]> paths)
    {
        var indices = new List<int>();
        var labels = new List<string>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index))
                {
                    continue;
                }

                indices.Add(index);
                var cardId = item.TryGetProperty("card_id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()?.Trim()
                    : null;
                labels.Add(string.IsNullOrEmpty(cardId) ? index.ToString() : $"{index}={cardId}");
            }

            break;
        }

        return (indices, string.Join(", ", labels));
    }

    private static IReadOnlyList<int> FindMatchingCardIndices(
        JsonElement root,
        IReadOnlyList<string[]> paths,
        string? cardIdOrName)
    {
        var query = cardIdOrName?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return Array.Empty<int>();
        }

        var matches = new List<int>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index))
                {
                    continue;
                }

                if (item.TryGetProperty("card_id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    && string.Equals(idProp.GetString()?.Trim(), query, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(index);
                    continue;
                }

                if (item.TryGetProperty("line", out var lineProp) && lineProp.ValueKind == JsonValueKind.String)
                {
                    var line = lineProp.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(line))
                    {
                        var pipe = line.IndexOf('|');
                        var name = (pipe > 0 ? line[..pipe] : line).Trim();
                        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
                        {
                            matches.Add(index);
                        }
                    }
                }
            }

            break;
        }

        return matches;
    }

    private static string? ReadRewardLabel(JsonElement item)
    {
        if (item.TryGetProperty("line", out var line) && line.ValueKind == JsonValueKind.String)
        {
            var text = line.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                var colon = text.IndexOf(':');
                return colon > 0 ? text[..colon].Trim() : text;
            }
        }

        if (item.TryGetProperty("reward_type", out var rewardType) && rewardType.ValueKind == JsonValueKind.String)
        {
            return rewardType.GetString();
        }

        return null;
    }

    private static (IReadOnlyList<int> Indices, string Summary) ReadUsableShopOptions(
        string action,
        JsonElement root,
        IReadOnlyList<string[]> paths)
    {
        var indices = new List<int>();
        var labels = new List<string>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index) || !IsUsable(action, item))
                {
                    continue;
                }

                indices.Add(index);
                var itemId = ReadShopItemId(action, item);
                labels.Add(string.IsNullOrWhiteSpace(itemId) ? index.ToString() : $"{index}={itemId}");
            }

            break;
        }

        return (indices, string.Join(", ", labels));
    }

    private static (IReadOnlyList<int> Indices, string Summary) ReadUsablePotionOptions(
        string action,
        JsonElement root,
        IReadOnlyList<string[]> paths)
    {
        var indices = new List<int>();
        var labels = new List<string>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index) || !IsUsable(action, item))
                {
                    continue;
                }

                indices.Add(index);
                var potionId = ReadPotionId(item);
                labels.Add(string.IsNullOrWhiteSpace(potionId) ? index.ToString() : $"{index}={potionId}");
            }

            break;
        }

        return (indices, string.Join(", ", labels));
    }

    private static (IReadOnlyList<int> Indices, string Summary) ReadClaimableRewardOptions(
        JsonElement root,
        IReadOnlyList<string[]> paths)
    {
        var indices = new List<int>();
        var labels = new List<string>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index) || !IsUsable("claim_reward", item))
                {
                    continue;
                }

                indices.Add(index);
                var label = ReadRewardLabel(item);
                labels.Add(string.IsNullOrWhiteSpace(label) ? index.ToString() : $"{index}={label}");
            }

            break;
        }

        return (indices, string.Join(", ", labels));
    }

    private static (IReadOnlyList<int> Indices, string Summary) ReadEnabledRestOptions(JsonElement root, IReadOnlyList<string[]> paths)
    {
        var indices = new List<int>();
        var labels = new List<string>();
        foreach (var path in paths)
        {
            if (!TryGetArray(root, path, out var array))
            {
                continue;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadIndex(item, out var index) || ReadDisabledFlag(item))
                {
                    continue;
                }

                indices.Add(index);
                var optionId = ReadOptionId(item);
                labels.Add(string.IsNullOrWhiteSpace(optionId) ? index.ToString() : $"{index}={optionId}");
            }

            break;
        }

        return (indices, string.Join(", ", labels));
    }

    private static ActIndexError? ValidatePotionOption(
        string action,
        int option,
        int? targetIndex,
        JsonElement root,
        IndexList optionList)
    {
        if (FindIndexedItem(root, OptionPaths[action], option) is not { } potionItem)
        {
            return null;
        }

        if (!IsUsable(action, potionItem))
        {
            var (usableIndices, usableSummary) = ReadUsablePotionOptions(action, root, OptionPaths[action]);
            var potionId = ReadPotionId(potionItem);
            var label = string.IsNullOrWhiteSpace(potionId) ? string.Empty : $" ({potionId})";
            var modeLabel = string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase)
                ? "discardable"
                : "usable";
            var reason = IsEmptyPotionSlot(potionItem)
                ? "is an empty potion slot"
                : string.Equals(action, "discard_potion", StringComparison.OrdinalIgnoreCase)
                    ? "cannot be discarded right now"
                    : "is not usable right now";
            var message = usableSummary.Length > 0
                ? $"option_index {option}{label} {reason} ({modeLabel} run.potions[].i: [{usableSummary}])."
                : $"option_index {option}{label} {reason}.";
            return OutOfRange(message, "option_index", option, optionList.Field, usableIndices, locked: true);
        }

        if (string.Equals(action, "use_potion", StringComparison.OrdinalIgnoreCase))
        {
            var validTargets = ReadIntArray(potionItem, "targets");
            if (validTargets.Count == 0)
            {
                validTargets = ReadIntArray(potionItem, "valid_target_indices");
            }
            if (validTargets.Count > 0)
            {
                if (targetIndex is null)
                {
                    return Missing(
                        $"target_index must come from {PotionTargetPath} for potion slot {option} (valid target_index values: [{string.Join(", ", validTargets)}]).",
                        "target_index",
                        PotionTargetPath,
                        validTargets);
                }

                if (!validTargets.Contains(targetIndex.Value))
                {
                    return OutOfRange(
                        $"target_index {targetIndex.Value} is not in {PotionTargetPath} for potion slot {option} (valid target_index values: [{string.Join(", ", validTargets)}]).",
                        "target_index",
                        targetIndex,
                        PotionTargetPath,
                        validTargets);
                }
            }
        }

        return null;
    }

    private static ActIndexError? ValidateClaimRewardOption(
        int option,
        JsonElement root,
        IndexList optionList)
    {
        if (FindIndexedItem(root, OptionPaths["claim_reward"], option) is not { } rewardItem
            || IsUsable("claim_reward", rewardItem))
        {
            return null;
        }

        var (claimableIndices, claimableSummary) = ReadClaimableRewardOptions(root, OptionPaths["claim_reward"]);
        var label = ReadRewardLabel(rewardItem);
        var suffix = string.IsNullOrWhiteSpace(label) ? string.Empty : $" ({label})";
        var message = claimableSummary.Length > 0
            ? $"option_index {option}{suffix} is not claimable right now (claimable reward.rewards[].i: [{claimableSummary}])."
            : $"option_index {option}{suffix} is not claimable right now.";
        return OutOfRange(message, "option_index", option, optionList.Field, claimableIndices, locked: true);
    }
}
