using TeamsCaptionsSaver.Desktop.Models;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class MeetingLanguageTrackerTests
{
    private const string Fi = "Finnish (Finland)";
    private const string En = "English (US)";

    private static readonly DateTime T0 = new(2026, 12, 9, 10, 0, 0);
    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    private readonly MeetingLanguageTracker _tracker = new();
    private readonly Dictionary<string, List<string>> _known = new(StringComparer.OrdinalIgnoreCase);

    private void Know(string person, params string[] langs) => _known[person] = langs.ToList();

    private LanguageDecision? See(double seconds, string[] tiles, string[]? speakers = null, string preferred = Fi)
    {
        _tracker.Observe(tiles, speakers ?? [], At(seconds));
        return _tracker.Next(At(seconds), _known, preferred);
    }

    /// <summary>Starts a meeting whose language is settled as <paramref name="language"/>.</summary>
    private void Settled(string language, params string[] tiles)
    {
        foreach (var t in tiles) if (!_known.ContainsKey(t)) Know(t, language);
        Assert.Equal(new UseLanguage(language), See(0, tiles) ?? See(11, tiles));
        _tracker.SetCurrent(language);
    }

    [Fact]
    public void Nothing_is_decided_before_the_tiles_have_settled()
    {
        Know("Jori", Fi);
        Assert.Null(See(0, ["Jori"]));
        Assert.Null(See(9, ["Jori"]));
        Assert.Equal(new UseLanguage(Fi), See(10, ["Jori"]));
    }

    [Fact]
    public void Unknown_people_at_the_start_are_asked_about_once()
    {
        See(0, ["Jori", "Toni"]);
        var ask = Assert.IsType<AskLanguage>(See(11, ["Jori", "Toni"]));
        Assert.Equal(["Jori", "Toni"], ask.Unknown);

        Assert.True(_tracker.Answered(_tracker.Present(At(11)), Fi, _known));
        Assert.True(_tracker.SetCurrent(Fi));
        Assert.Equal([Fi], _known["Jori"]);
        Assert.Null(See(12, ["Jori", "Toni"]));
    }

    [Fact]
    public void A_newcomer_mid_meeting_is_asked_about_with_the_current_language_suggested()
    {
        Settled(En, "Jori");
        var ask = Assert.IsType<AskLanguage>(See(60, ["Jori", "Anna"], preferred: Fi));
        Assert.Equal(["Anna"], ask.Unknown);
        Assert.Equal(En, ask.Suggested);
    }

    [Fact]
    public void Answering_a_different_language_for_a_newcomer_switches()
    {
        Settled(En, "Jori");
        See(60, ["Jori", "Anna"]);
        _tracker.Answered(_tracker.Present(At(60)), Fi, _known);
        Assert.True(_tracker.SetCurrent(Fi)); // different: Teams gets told
        Assert.Equal([En, Fi], _known["Jori"]); // everyone present learns it
        Assert.Equal([Fi], _known["Anna"]);
    }

    [Fact]
    public void Answering_the_current_language_for_a_newcomer_changes_nothing_in_Teams()
    {
        Settled(En, "Jori");
        See(60, ["Jori", "Anna"]);
        _tracker.Answered(_tracker.Present(At(60)), En, _known);
        Assert.False(_tracker.SetCurrent(En));
    }

    [Fact]
    public void A_known_newcomer_who_knows_the_current_language_keeps_it_even_if_another_is_preferred()
    {
        Settled(En, "Jori");
        Know("Jori", En, Fi);
        Know("Anna", Fi, En);
        Assert.Null(See(60, ["Jori", "Anna"], preferred: Fi));
        Assert.Equal(En, _tracker.Current);
    }

    [Fact]
    public void A_known_newcomer_who_lacks_the_current_language_switches_to_a_shared_one()
    {
        Settled(Fi, "Jori");
        Know("Jori", Fi, En);
        Know("Anna", En);
        Assert.Equal(new UseLanguage(En), See(60, ["Jori", "Anna"]));
    }

    [Fact]
    public void A_known_newcomer_sharing_no_language_is_asked_about()
    {
        Settled(Fi, "Jori");
        Know("Anna", En);
        var ask = Assert.IsType<AskLanguage>(See(60, ["Jori", "Anna"]));
        Assert.Empty(ask.Unknown);
    }

    [Fact]
    public void People_who_left_stop_counting()
    {
        Know("Jori", Fi, En);
        Know("Toni", Fi);
        Settled(Fi, "Jori", "Toni");

        // Toni leaves (tile gone, never spoke), Anna joins: Finnish no longer has to cover Toni.
        Know("Anna", En);
        Assert.Equal(new UseLanguage(En), See(60, ["Jori", "Anna"]));
    }

    [Fact]
    public void Speakers_count_until_they_have_been_quiet_for_a_while()
    {
        Know("Jori", Fi);
        See(0, ["Jori"], ["Sam"]);
        Assert.Contains("Sam", _tracker.Present(At(5)));
        Assert.Contains("Sam", _tracker.Present(At(MeetingLanguageTracker.SpeakerMemory.TotalSeconds)));
        Assert.DoesNotContain("Sam", _tracker.Present(At(1 + MeetingLanguageTracker.SpeakerMemory.TotalSeconds)));
    }

    [Fact]
    public void Not_now_stops_all_questions_this_meeting_and_remembers_nothing()
    {
        See(0, ["Jori"]);
        Assert.IsType<AskLanguage>(See(11, ["Jori"]));
        Assert.False(_tracker.Answered(["Jori"], null, _known));
        Assert.Null(See(12, ["Jori"]));
        Assert.Null(See(30, ["Jori", "Anna"])); // a newcomer doesn't bring the question back
        Assert.False(_tracker.EndMeeting(_known));
        Assert.Empty(_known);
    }

    [Fact]
    public void After_an_answer_newcomers_neither_ask_nor_switch_and_are_recorded_at_the_end()
    {
        See(0, ["Jori"]);
        Assert.IsType<AskLanguage>(See(11, ["Jori"]));
        _tracker.Answered(["Jori"], Fi, _known);
        _tracker.SetCurrent(Fi);

        Know("Bea", En); // known, but doesn't know Finnish: would normally switch
        for (int i = 0; i < 100; i++) Assert.Null(See(20 + i, ["Jori", "Bea", $"Guest {i}"]));
        Assert.Equal(Fi, _tracker.Current);

        Assert.True(_tracker.EndMeeting(_known));
        Assert.Equal([Fi], _known["Guest 0"]);
        Assert.Equal([Fi], _known["Guest 99"]);
        Assert.Equal([En, Fi], _known["Bea"]);
    }

    [Fact]
    public void An_answer_covers_everyone_present_when_answering()
    {
        See(0, ["Jori"]);
        Assert.IsType<AskLanguage>(See(11, ["Jori"]));
        See(15, ["Jori", "Anna"]); // joined while the question was open
        Assert.Equal(["Anna", "Jori"], _tracker.Unknown(At(15), _known));
        _tracker.Answered(_tracker.Present(At(15)), Fi, _known);
        Assert.Equal([Fi], _known["Anna"]);
    }

    [Fact]
    public void An_automatic_choice_records_nothing_at_the_end()
    {
        Settled(Fi, "Jori");
        Assert.False(_tracker.EndMeeting(_known));
    }

    [Fact]
    public void Overriding_records_the_language_and_stops_questions()
    {
        Know("Jori", Fi);
        Settled(Fi, "Jori");
        See(30, ["Jori", "Anna"]); // Anna is unknown: a question would be due...
        Assert.True(_tracker.Overridden(_tracker.Present(At(30)), En, _known));
        Assert.True(_tracker.SetCurrent(En));
        Assert.Equal([Fi, En], _known["Jori"]);
        Assert.Equal([En], _known["Anna"]);
        Assert.Null(See(31, ["Jori", "Anna", "Cleo"])); // ...but not after you set the language

        Assert.True(_tracker.EndMeeting(_known));
        Assert.Equal([En], _known["Cleo"]);
    }

    [Fact]
    public void Captions_turning_off_restarts_the_settle_time()
    {
        Know("Jori", Fi);
        See(0, ["Jori"]);
        _tracker.CaptionsHidden();
        Assert.Null(See(20, ["Jori"]));
        Assert.Equal(new UseLanguage(Fi), See(31, ["Jori"]));
    }

    [Fact]
    public void Edited_languages_are_looked_at_again()
    {
        Settled(Fi, "Jori");
        Know("Jori", En); // corrected in the participant languages window
        Assert.Null(See(60, ["Jori"])); // already handled...
        _tracker.ForgetHandled();
        Assert.Equal(new UseLanguage(En), See(61, ["Jori"])); // ...until the edit is applied
    }

    [Theory]
    [InlineData("jori", true)]
    [InlineData("LAINE", true)]
    [InlineData("finnish", true)]
    [InlineData("jori english", true)]
    [InlineData("jori swedish", false)]
    [InlineData("anna", false)]
    public void Participant_languages_search_matches_names_and_languages(string search, bool expected)
    {
        var row = new TeamsCaptionsSaver.Desktop.ParticipantLanguagesWindow.Row
        {
            Person = "Jori Laine",
            Languages = "Finnish (Finland); English (US)",
        };
        Assert.Equal(expected, TeamsCaptionsSaver.Desktop.ParticipantLanguagesWindow.Matches(row, search));
    }

    [Fact]
    public void Reset_starts_a_new_meeting()
    {
        Settled(Fi, "Jori");
        _tracker.Reset();
        Assert.Null(_tracker.Current);
        Assert.Empty(_tracker.Present(At(1)));
    }
}
