namespace TeamsCaptionsSaver.Desktop.Models;

/// <summary>What to do about the meeting's caption language.</summary>
public abstract record LanguageDecision;

/// <summary>Everyone is known and shares this language: set it.</summary>
public sealed record UseLanguage(string Language) : LanguageDecision;

/// <summary>
/// Ask which language the meeting is in: someone is new (<see cref="Unknown"/>), or the people here
/// share no language. <see cref="Suggested"/> is the best guess to preselect, if any.
/// </summary>
public sealed record AskLanguage(IReadOnlyList<string> Unknown, string? Suggested) : LanguageDecision;

/// <summary>
/// Picks the caption language from the languages each participant has been in meetings with
/// (<see cref="AppSettings.ParticipantLanguages"/>): the one everybody shares, preferring
/// <c>preferred</c> when several fit. Language names are compared ignoring case.
/// </summary>
public static class LanguageChooser
{
    /// <returns>Null when there is nobody to go by.</returns>
    public static LanguageDecision? Choose(IReadOnlyCollection<string> participants,
        IReadOnlyDictionary<string, List<string>> known, string preferred)
    {
        if (participants.Count == 0) return null;
        preferred = preferred.Trim();

        var unknown = participants.Where(p => !known.TryGetValue(p, out var langs) || langs.Count == 0).ToList();
        var knownPeople = participants.Except(unknown, StringComparer.OrdinalIgnoreCase).ToList();

        string? best;
        if (knownPeople.Count == 0)
        {
            best = preferred.Length > 0 ? preferred : null;
        }
        else
        {
            var common = knownPeople
                .Select(p => (IEnumerable<string>)known[p])
                .Aggregate((a, b) => a.Intersect(b, StringComparer.OrdinalIgnoreCase))
                .ToList();
            best = Pick(common, preferred);
        }

        if (unknown.Count > 0 || best == null)
            return new AskLanguage(unknown, best ?? (preferred.Length > 0 ? preferred : null));
        return new UseLanguage(best);
    }

    /// <summary>The preferred language if it's among the candidates, else the first alphabetically.</summary>
    public static string? Pick(IReadOnlyCollection<string> candidates, string preferred) =>
        candidates.FirstOrDefault(c => c.Equals(preferred, StringComparison.OrdinalIgnoreCase))
        ?? candidates.Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();

    /// <summary>Records that everyone in <paramref name="participants"/> knows <paramref name="language"/>.</summary>
    /// <returns>True if anything new was learned.</returns>
    public static bool Record(IDictionary<string, List<string>> known, IEnumerable<string> participants, string language)
    {
        language = language.Trim();
        if (language.Length == 0) return false;
        bool changed = false;
        foreach (var person in participants)
        {
            if (!known.TryGetValue(person, out var langs)) known[person] = langs = [];
            if (langs.Contains(language, StringComparer.OrdinalIgnoreCase)) continue;
            langs.Add(language);
            changed = true;
        }
        return changed;
    }
}
