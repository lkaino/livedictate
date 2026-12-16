using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Summary;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class UnclearTermsTests
{
    [Fact]
    public void Find_ListsEachMarkedTermOnceInOrder()
    {
        var found = UnclearTerms.Find("- [[vatsa toki]] resets the MCU\n- [[PSI ledger]] and [[Vatsa Toki]]", null, "- [[ x ]]");
        Assert.Equal(["vatsa toki", "PSI ledger", "x"], found);
    }

    [Fact]
    public void Apply_ReplacesOnlyCorrectedTerms()
    {
        var text = "- [[vatsa toki]] resets; [[sika]] unknown";
        var fixedText = UnclearTerms.Apply(text, [new TermFix { Heard = "Vatsa Toki", Correct = "watchdog" }, new TermFix { Heard = "x", Correct = "" }]);
        Assert.Equal("- watchdog resets; [[sika]] unknown", fixedText);
    }

    [Fact]
    public void Plain_ShowsTermsWithAQuestionMark()
    {
        Assert.Equal("the vatsa toki (?) resets", UnclearTerms.Plain("the [[vatsa toki]] resets"));
    }

    [Fact]
    public void Known_PutsTheProjectFirstAndSkipsDuplicates()
    {
        var project = new Project { Name = "ESPS", Terms = [new TermFix { Heard = "vatsa toki", Correct = "watchdog" }] };
        var settings = new AppSettings
        {
            Terms = [new TermFix { Heard = "VATSA TOKI", Correct = "other" }, new TermFix { Heard = "teams", Correct = "Teams" }],
        };
        var known = UnclearTerms.Known(settings, project);
        Assert.Equal(["watchdog", "Teams"], known.Select(k => k.Correct));
        Assert.Equal(["other", "Teams"], UnclearTerms.Known(settings, null).Select(k => k.Correct));
    }

    [Fact]
    public void Remember_AddsOrUpdatesByTheHeardForm()
    {
        var list = new List<TermFix> { new() { Heard = "vatsa toki", Correct = "watch dog" } };
        UnclearTerms.Remember(list, [new TermFix { Heard = " Vatsa Toki ", Correct = "watchdog" }, new TermFix { Heard = "psi", Correct = "PSI" }, new TermFix { Heard = "empty", Correct = " " }]);
        Assert.Equal(["vatsa toki=watchdog", "psi=PSI"], list.Select(t => $"{t.Heard}={t.Correct}"));
    }

    [Fact]
    public void Spans_MarkUnclearTerms()
    {
        var spans = Markdown.Spans("**Toni**: the [[vatsa toki]] resets");
        Assert.Contains(new MdSpan("vatsa toki", Unclear: true), spans);
        Assert.Equal("Toni", spans[0].Text);
    }

    [Fact]
    public void Prompt_CarriesCorrections()
    {
        var terms = new List<TermFix> { new() { Heard = "vatsa toki", Correct = "watchdog" } };
        var system = SummaryPrompt.System("Finnish", null, terms);
        Assert.Contains("[[sika toki]]", system);
        Assert.Contains("\"vatsa toki\" -> \"watchdog\"", system);
        var turn = SummaryPrompt.Turn("[10:00:00] A: hi", new DateTime(2026, 12, 10, 10, 0, 0), 5, overall: false, corrections: terms);
        Assert.StartsWith("The user corrected these terms", turn);
        Assert.Contains("New captions:", turn);
        Assert.DoesNotContain("corrected", SummaryPrompt.Turn("x", DateTime.Now, 5, overall: false));
        Assert.Contains("\"vatsa toki\" -> \"watchdog\"", SummaryPrompt.FinalTurn("", false, terms));
    }

    [Fact]
    public void ApplyEverywhere_ReplacesWholeWordsAndMarks()
    {
        var text = "- PSI ledger is new; [[psi ledger]] again; PSI ledgers stay; the $PSI ledger";
        var result = UnclearTerms.ApplyEverywhere(text, [new TermFix { Heard = "PSI ledger", Correct = "PSA $1 ledger" }]);
        Assert.Equal("- PSA $1 ledger is new; PSA $1 ledger again; PSI ledgers stay; the $PSA $1 ledger", result);
    }

    [Theory]
    [InlineData("vatsa toki", true)]
    [InlineData("one two three four five six", true)]
    [InlineData("one two three four five six seven", false)]
    [InlineData("first line\nsecond", false)]
    [InlineData("", false)]
    public void IsTerm_ShortSelectionsOnly(string selection, bool expected) => Assert.Equal(expected, Markdown.IsTerm(selection));

    [Fact]
    public void Prompt_CarriesSummaryNotes()
    {
        var notes = new List<SummaryNote> { new("Jori proposed option 2", "It was Toni, not Jori"), new("", "We dropped option 3") };
        var turn = SummaryPrompt.Turn("[10:00:00] A: hi", new DateTime(2026, 12, 10, 10, 0, 0), 5, overall: true, notes: notes);
        Assert.StartsWith("The user, who is in the meeting, corrected the summary", turn);
        Assert.Contains("- About \"Jori proposed option 2\": It was Toni, not Jori", turn);
        Assert.Contains("\n- We dropped option 3", turn);
        Assert.Contains("It was Toni", SummaryPrompt.FinalTurn("", false, null, notes));
        Assert.DoesNotContain("corrected the summary", SummaryPrompt.Turn("x", DateTime.Now, 5, overall: false));

        var revise = SummaryPrompt.ReviseTurn("## Topic\n- Jori proposed option 2", notes[0]);
        Assert.StartsWith("Minutes:\n\n## Topic", revise);
        Assert.EndsWith("Correction (about \"Jori proposed option 2\"): It was Toni, not Jori", revise);
        Assert.Contains("full corrected minutes", SummaryPrompt.ReviseSystem());
    }

    [Fact]
    public void Prompt_MinutesLengthAndInstructions()
    {
        var shortPrompt = SummaryPrompt.System("Finnish", null);
        Assert.Contains("Length: short", shortPrompt);
        Assert.DoesNotContain("up to about 80", shortPrompt);
        Assert.DoesNotContain("own instructions", shortPrompt);
        Assert.Contains("Length: medium", SummaryPrompt.System("Finnish", null, minutesLength: "Medium"));
        var detailed = SummaryPrompt.System("Finnish", null, minutesLength: "detailed", minutesInstructions: "  List the tickets.  ");
        Assert.Contains("up to about 80", detailed);
        Assert.EndsWith("(they win over the ones above):\nList the tickets.", detailed);
    }

    [Fact]
    public void Html_ShowsUnclearTermsPlainly()
    {
        Assert.Contains("<li>the vatsa toki resets</li>", Minutes.Html("- the [[vatsa toki]] resets"));
    }
}
