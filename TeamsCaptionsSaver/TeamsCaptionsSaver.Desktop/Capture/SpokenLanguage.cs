namespace TeamsCaptionsSaver.Desktop.Capture;

/// <summary>
/// Finds entries in Teams' "Meeting spoken language" menu (Live Captions > Caption settings) by the
/// names Teams shows, e.g. "Finnish (Finland)". Teams exposes no language codes there, so names are
/// all there is - and they're in the language of the Teams UI.
/// </summary>
public static class SpokenLanguage
{
    /// <summary>Start of the menu item's name, which ends with the current language.</summary>
    public const string MenuItemPrefix = "Meeting spoken language";

    /// <summary>Choices offered in the settings (Teams' English names); any other name Teams shows can be typed.</summary>
    public static readonly string[] Choices =
    [
        "Finnish (Finland)",
        "English (US)",
        "English (United Kingdom)",
        "Swedish (Sweden)",
        "Estonian (Estonia)",
        "German (Germany)",
        "French (France)",
        "Spanish (Spain)",
    ];

    public static bool IsMenuItem(string name) =>
        name.StartsWith(MenuItemPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Meeting spoken language English (US)" -> "English (US)"; "" for any other name.</summary>
    public static string CurrentFromMenuItem(string name) =>
        IsMenuItem(name) ? name[MenuItemPrefix.Length..].Trim() : "";

    /// <summary>
    /// True when a language name Teams shows is the wanted one: the same name, or - when the wanted
    /// name has no region in parentheses ("Finnish") - that language in any region.
    /// </summary>
    public static bool Matches(string shown, string wanted)
    {
        shown = shown.Trim();
        wanted = wanted.Trim();
        if (wanted.Length == 0) return false;
        if (shown.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
        return !wanted.Contains('(') && shown.StartsWith(wanted + " (", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The entry for the wanted language: an exact name match, otherwise the only entry that matches
    /// (so "English" is ambiguous when Teams lists several kinds of English). Null if none or ambiguous.
    /// </summary>
    public static T? Pick<T>(IEnumerable<T> items, Func<T, string> name, string wanted) where T : class
    {
        var matching = items.Where(i => Matches(name(i), wanted)).ToList();
        return matching.FirstOrDefault(i => name(i).Trim().Equals(wanted.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? (matching.Count == 1 ? matching[0] : null);
    }
}
