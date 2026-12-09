using TeamsCaptionsSaver.Desktop.Capture;
using TeamsCaptionsSaver.Desktop.Models;
using Xunit;
using Node = TeamsCaptionsSaver.Desktop.Capture.TeamsCaptionReader.SourceNode;

namespace TeamsCaptionsSaver.Tests;

public class CaptionLanguageTests
{
    private const string Fi = "Finnish (Finland)";
    private const string En = "English (US)";
    private const string Sv = "Swedish (Sweden)";

    private static Dictionary<string, List<string>> Known(params (string Person, string[] Langs)[] people) =>
        people.ToDictionary(p => p.Person, p => p.Langs.ToList(), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Everyone_known_with_one_shared_language_uses_it()
    {
        var known = Known(("Anna", [Fi, En]), ("Ben", [En]));
        Assert.Equal(new UseLanguage(En), LanguageChooser.Choose(["Anna", "Ben"], known, Fi));
    }

    [Fact]
    public void Several_shared_languages_use_the_preferred_one()
    {
        var known = Known(("Anna", [En, Fi]), ("Ben", [Fi, En]));
        Assert.Equal(new UseLanguage(Fi), LanguageChooser.Choose(["Anna", "Ben"], known, Fi));
        Assert.Equal(new UseLanguage(En), LanguageChooser.Choose(["Anna", "Ben"], known, En));
    }

    [Fact]
    public void Several_shared_languages_without_the_preferred_one_pick_alphabetically()
    {
        var known = Known(("Anna", [Sv, En]), ("Ben", [Sv, En]));
        Assert.Equal(new UseLanguage(En), LanguageChooser.Choose(["Anna", "Ben"], known, Fi));
    }

    [Fact]
    public void A_new_participant_asks_and_suggests_what_the_others_share()
    {
        var known = Known(("Anna", [En]), ("Ben", [En, Fi]));
        var decision = Assert.IsType<AskLanguage>(LanguageChooser.Choose(["Anna", "Ben", "Cleo"], known, Fi));
        Assert.Equal(["Cleo"], decision.Unknown);
        Assert.Equal(En, decision.Suggested);
    }

    [Fact]
    public void Nobody_known_asks_and_suggests_the_preferred_language()
    {
        var decision = Assert.IsType<AskLanguage>(LanguageChooser.Choose(["Anna", "Ben"], Known(), Fi));
        Assert.Equal(["Anna", "Ben"], decision.Unknown);
        Assert.Equal(Fi, decision.Suggested);
    }

    [Fact]
    public void No_shared_language_asks()
    {
        var known = Known(("Anna", [Fi]), ("Ben", [En]));
        var decision = Assert.IsType<AskLanguage>(LanguageChooser.Choose(["Anna", "Ben"], known, Sv));
        Assert.Empty(decision.Unknown);
        Assert.Equal(Sv, decision.Suggested);
    }

    [Fact]
    public void Nobody_there_decides_nothing() =>
        Assert.Null(LanguageChooser.Choose([], Known(("Anna", [Fi])), Fi));

    [Fact]
    public void Names_and_languages_ignore_case()
    {
        var known = Known(("anna", ["english (us)"]), ("BEN", [En]));
        Assert.Equal(new UseLanguage("english (us)"), LanguageChooser.Choose(["Anna", "Ben"], known, ""));
    }

    [Fact]
    public void Record_adds_the_language_to_everyone_once()
    {
        var known = Known(("Anna", [Fi]));
        Assert.True(LanguageChooser.Record(known, ["Anna", "Ben"], En));
        Assert.Equal([Fi, En], known["Anna"]);
        Assert.Equal([En], known["Ben"]);
        Assert.False(LanguageChooser.Record(known, ["anna", "ben"], "english (us)"));
    }

    [Fact]
    public void After_recording_an_answer_the_next_meeting_needs_no_question()
    {
        var known = Known();
        Assert.IsType<AskLanguage>(LanguageChooser.Choose(["Anna", "Ben"], known, ""));
        LanguageChooser.Record(known, ["Anna", "Ben"], Fi);
        Assert.Equal(new UseLanguage(Fi), LanguageChooser.Choose(["Ben", "Anna"], known, En));
    }

    [Theory]
    [InlineData("Finnish (Finland)", "Finnish (Finland)", true)]
    [InlineData("Finnish (Finland)", "finnish (finland)", true)]
    [InlineData("Finnish (Finland)", "Finnish", true)]
    [InlineData("English (US)", "English (United Kingdom)", false)]
    [InlineData("Finnish (Finland)", "Finn", false)]
    [InlineData("Finnish (Finland)", "", false)]
    public void Spoken_language_names_match(string shown, string wanted, bool expected) =>
        Assert.Equal(expected, SpokenLanguage.Matches(shown, wanted));

    [Fact]
    public void Spoken_language_pick_needs_a_region_when_ambiguous()
    {
        string[] list = ["English (US)", "English (United Kingdom)", "Finnish (Finland)"];
        Assert.Equal("English (US)", SpokenLanguage.Pick(list, s => s, "english (us)"));
        Assert.Equal("Finnish (Finland)", SpokenLanguage.Pick(list, s => s, "Finnish"));
        Assert.Null(SpokenLanguage.Pick(list, s => s, "English"));
        Assert.Null(SpokenLanguage.Pick(list, s => s, "Klingon"));
    }

    [Fact]
    public void Current_language_is_read_from_the_menu_item_name()
    {
        Assert.Equal("English (US)", SpokenLanguage.CurrentFromMenuItem("Meeting spoken language English (US)"));
        Assert.Equal("", SpokenLanguage.CurrentFromMenuItem("Caption styles"));
    }

    [Fact]
    public void Participants_come_from_the_video_tiles()
    {
        var tree = new Node
        {
            ControlType = "Pane",
            Children =
            [
                new Node { ControlType = "MenuItem", Name = "Jori Laine, Has control of production tools, muted, Context menu is available" },
                new Node { ControlType = "MenuItem", Name = "Anna Virtanen, Context menu is available" },
                new Node { ControlType = "MenuItem", Name = "jori laine, Context menu is available" },
                new Node { ControlType = "MenuItem", Name = "Caption styles" },
                new Node { ControlType = "Button", Name = "Someone, Context menu is available" },
            ],
        };
        Assert.Equal(["Jori Laine", "Anna Virtanen"], TeamsCaptionReader.FindParticipants(tree));
    }
}
