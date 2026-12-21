using System.Text.RegularExpressions;

namespace STS2AIAgent.Game;

/// <summary>
/// Normalizes Slay the Spire 2 card rules text for agent consumption by turning Godot
/// sprite-font icon paths (e.g. <c>res://images/packed/sprite_fonts/ironclad_energy_icon.png</c>)
/// into readable text before stripping BBCode markup.
/// </summary>
internal static class CardRulesTextNormalizer
{
    private static readonly Regex EnergyIconRunRegex = new(
        @"(?:(?:\[img[^\]]*\])?res://images/packed/sprite_fonts/[a-z0-9_]*energy_icon\.png(?:\[/img\])?)+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EnergyIconSingleRegex = new(
        @"energy_icon\.png",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SpriteIconRegex = new(
        @"(?:\[img[^\]]*\])?res://images/packed/sprite_fonts/([a-z0-9_]+?)(?:_icon)?\.png(?:\[/img\])?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResPathRegex = new(
        @"(?:\[img[^\]]*\])?res://[^\s\[\]]+(?:\[/img\])?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MarkupRegex = new(@"\[(?:/?[^\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = EnergyIconRunRegex.Replace(value, match =>
        {
            var count = EnergyIconSingleRegex.Matches(match.Value).Count;
            return count <= 1 ? " Energy " : $" {count} Energy ";
        });
        normalized = SpriteIconRegex.Replace(normalized, match =>
        {
            var name = match.Groups[1].Value.Replace('_', ' ').Trim();
            return string.IsNullOrEmpty(name) ? " " : $" {name} ";
        });
        normalized = ResPathRegex.Replace(normalized, " ");
        normalized = MarkupRegex.Replace(normalized, string.Empty);
        normalized = WhitespaceRegex.Replace(normalized, " ").Trim();
        return normalized.Replace(" .", ".", StringComparison.Ordinal)
            .Replace(" ,", ",", StringComparison.Ordinal);
    }
}
