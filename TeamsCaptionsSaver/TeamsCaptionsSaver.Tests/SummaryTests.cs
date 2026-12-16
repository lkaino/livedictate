using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Summary;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class SummaryTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 10, 0, 0);

    private static CaptionEntry Entry(string key, string speaker, string text, double firstSec, double lastSec) => new()
    {
        Key = key, FirstSeen = T0.AddSeconds(firstSec), Speaker = speaker, RawSpeaker = speaker, Text = text,
        LastUpdated = T0.AddSeconds(lastSec),
    };

    [Fact]
    public void Feed_joins_a_speakers_captions_and_sends_each_only_once()
    {
        var feed = new SummaryFeed();
        var entries = new List<CaptionEntry>
        {
            Entry("1", "Jori", "Let's decide the release date.", 0, 2),
            Entry("2", "Jori", "QA found two bugs.", 3, 5),
            Entry("3", "Anna", "I can fix them by Thursday.", 6, 8),
        };
        Assert.Equal("[10:00:00] Jori: Let's decide the release date. QA found two bugs.\n[10:00:06] Anna: I can fix them by Thursday.",
            feed.TakeNew(entries, T0.AddSeconds(30)));
        Assert.Equal("", feed.TakeNew(entries, T0.AddSeconds(60)));
        Assert.True(feed.HasSentAnything);
    }

    [Fact]
    public void Feed_waits_for_captions_Teams_is_still_rewriting_unless_told_not_to()
    {
        var feed = new SummaryFeed();
        var entries = new List<CaptionEntry> { Entry("1", "Jori", "Done.", 0, 1), Entry("2", "Anna", "I'm still talk", 2, 10) };
        Assert.Equal("[10:00:00] Jori: Done.", feed.TakeNew(entries, T0.AddSeconds(11)));
        Assert.Equal("[10:00:02] Anna: I'm still talk", feed.TakeNew(entries, T0.AddSeconds(11), includeUnsettled: true));
    }

    [Fact]
    public void Feed_sends_only_what_a_caption_gained_after_it_was_sent()
    {
        var feed = new SummaryFeed();
        var anna = Entry("1", "Anna", "We should", 0, 1);
        var entries = new List<CaptionEntry> { anna };
        feed.TakeNew(entries, T0.AddSeconds(1), includeUnsettled: true);
        anna.Text = "We should ship on Tuesday.";
        anna.LastUpdated = T0.AddSeconds(5);
        Assert.Equal("[10:00:00] Anna: ship on Tuesday.", feed.TakeNew(entries, T0.AddSeconds(20)));
        anna.Text = "We would ship on Tuesday."; // rewritten in place: not sent again
        Assert.Equal("", feed.TakeNew(entries, T0.AddSeconds(40)));
    }

    [Fact]
    public void Feed_reset_sends_everything_again()
    {
        var feed = new SummaryFeed();
        var entries = new List<CaptionEntry> { Entry("1", "Jori", "Hello.", 0, 1) };
        feed.TakeNew(entries, T0.AddSeconds(10));
        feed.Reset();
        Assert.Equal("[10:00:00] Jori: Hello.", feed.TakeNew(entries, T0.AddSeconds(10)));
    }

    [Fact]
    public void Reply_is_split_into_its_sections()
    {
        var reply = SummaryReply.Parse("===RECENT===\n- Anna is fixing bugs\n\n===OVERALL===\n### Topics\n- **Release**: Tuesday\n");
        Assert.Equal("- Anna is fixing bugs", reply.Recent);
        Assert.Equal("### Topics\n- **Release**: Tuesday", reply.Overall);
    }

    [Fact]
    public void Reply_without_overall_keeps_the_old_one()
    {
        var reply = SummaryReply.Parse("RECENT:\n- Talking about lunch");
        Assert.Equal("- Talking about lunch", reply.Recent);
        Assert.Null(reply.Overall);
    }

    [Fact]
    public void Reply_without_markers_is_shown_as_recent()
    {
        Assert.Equal("Just some text", SummaryReply.Parse("Just some text").Recent);
    }

    [Fact]
    public void Turn_asks_for_overall_and_lookups_only_when_wanted()
    {
        var turn = SummaryPrompt.Turn("[10:00:00] A: hi", T0, 5, overall: false);
        Assert.Contains("RECENT (the last 5 minutes) only", turn);
        Assert.DoesNotContain("lookups", turn);
        turn = SummaryPrompt.Turn("", T0, 3, overall: true, lookupsAllowed: true);
        Assert.Contains("No new captions", turn);
        Assert.Contains("and OVERALL", turn);
        Assert.Contains("lookups are allowed", turn);
    }

    [Fact]
    public void System_prompt_mentions_the_project_and_its_notes()
    {
        var prompt = SummaryPrompt.System("English", new Project { Name = "ESPS", Notes = "Jori = product owner" });
        Assert.Contains("\"ESPS\"", prompt);
        Assert.Contains("Jori = product owner", prompt);
        Assert.Contains("Write in English.", prompt);
        Assert.DoesNotContain("Grep", prompt); // no documentation folder
    }

    [Theory]
    [InlineData("Finnish (Finland)", "Finnish")]
    [InlineData("Chinese (Simplified, China)", "Chinese")]
    [InlineData("English", "English")]
    [InlineData(null, "")]
    public void Meeting_language_drops_the_region(string? teams, string expected) =>
        Assert.Equal(expected, SummaryPrompt.LanguageName(teams));

    [Theory]
    [InlineData("ESPS daily", "ESPS")]
    [InlineData("esps virtual office", "ESPS")]
    [InlineData("CRA_n mukanaan tuomat vaatimukset ESPS projektille", "ESPS")]
    [InlineData("ESPS-projektin katselmointi", "ESPS")]
    [InlineData("ESPSX planning", null)]
    [InlineData("Data Science weekly", "Data")]
    [InlineData("China proto test SW", "China proto")]
    [InlineData("", null)]
    public void Project_is_detected_from_title_keywords(string title, string? expected)
    {
        var projects = new List<Project>
        {
            new() { Name = "ESPS", Keywords = ["ESPS"] },
            new() { Name = "Data", Keywords = ["Data Science"] },
            new() { Name = "China proto", Keywords = ["proto", "China proto test"] },
            new() { Name = "Proto", Keywords = ["proto"] },
        };
        Assert.Equal(expected, Project.Detect(title, projects)?.Name);
    }

    [Fact]
    public void Markdown_blocks_are_recognized()
    {
        var blocks = Markdown.Parse("### Topics\n- **Release**: Tuesday\n  - sub point\n- [ ] **Toni**: fix bugs\n- [x] done\n1. first\n---\nPlain text");
        Assert.Equal(
            [MdKind.Heading, MdKind.Bullet, MdKind.Bullet, MdKind.Task, MdKind.DoneTask, MdKind.Numbered, MdKind.Paragraph],
            blocks.Select(b => b.Kind));
        Assert.Equal(3, blocks[0].Level);
        Assert.Equal("Topics", blocks[0].Text);
        Assert.Equal(1, blocks[2].Level);
        Assert.Equal("**Toni**: fix bugs", blocks[3].Text);
        Assert.Equal("1.", blocks[5].Marker);
    }

    [Fact]
    public void Markdown_inline_styles_are_split()
    {
        var spans = Markdown.Spans("**Anna** fixes `export` by *Thursday*, file_name_here stays");
        Assert.Equal(new MdSpan("Anna", Bold: true), spans[0]);
        Assert.Equal(new MdSpan(" fixes "), spans[1]);
        Assert.Equal(new MdSpan("export", Code: true), spans[2]);
        Assert.Equal(new MdSpan("Thursday", Italic: true), spans[4]);
        Assert.Equal(", file_name_here stays", spans[5].Text);
    }

    [Fact]
    public void New_and_reworded_lines_are_found_but_not_headings_or_placeholders()
    {
        const string before = "### Topics\n- **Release**: Tuesday\n### Decisions\n- none yet";
        const string after = "### Topics\n- **Release** - Tuesday!\n- **Budget**: over by 10%\n### Decisions\n- Ship Tuesday\n### Actions\n- none yet";
        // 0 heading, 1 same text (formatting differs), 2 new, 3 heading, 4 new, 5 heading, 6 placeholder
        Assert.Equal([2, 4], Markdown.Changed(before, after).Order());
        Assert.Empty(Markdown.Changed("", after)); // the first summary isn't highlighted
    }

    [Fact]
    public void Claude_result_line_is_read_with_its_usage()
    {
        var reply = ClaudeSession.ParseResult(
            """{"type":"result","subtype":"success","is_error":false,"duration_ms":2300,"result":"RECENT:\n- hi","total_cost_usd":0.0012,"usage":{"input_tokens":12,"cache_creation_input_tokens":300,"cache_read_input_tokens":4000,"output_tokens":55}}""");
        Assert.NotNull(reply);
        Assert.False(reply.IsError);
        Assert.Equal("RECENT:\n- hi", reply.Text);
        Assert.Equal(312, reply.InputTokens);
        Assert.Equal(4000, reply.CachedTokens);
        Assert.Equal(4312, reply.TotalInput);
        Assert.Equal(55, reply.OutputTokens);
        Assert.Null(ClaudeSession.ParseResult("""{"type":"assistant"}"""));
        Assert.Null(ClaudeSession.ParseResult("not json"));
    }

    [Fact]
    public void Claude_error_result_is_flagged()
    {
        var reply = ClaudeSession.ParseResult("""{"type":"result","is_error":true,"result":"Not logged in · Please run /login"}""");
        Assert.True(reply!.IsError);
    }

    [Fact]
    public void FinalTurn_AsksForMinutes()
    {
        var turn = SummaryPrompt.FinalTurn("[10:00:00] A: bye", lookupsAllowed: true);
        Assert.StartsWith("New captions:\n[10:00:00] A: bye", turn);
        Assert.Contains("write MINUTES only", turn);
        Assert.Contains("lookups are allowed", turn);
        Assert.DoesNotContain("lookups", SummaryPrompt.FinalTurn("", lookupsAllowed: false));
    }

    [Fact]
    public void System_DescribesMinutesAndGarbledCaptions()
    {
        var prompt = SummaryPrompt.System("Finnish", null);
        Assert.Contains("===MINUTES===", prompt);
        Assert.Contains("## Purpose", prompt);
        Assert.Contains("[[sika toki]]", prompt);
    }

    [Fact]
    public void Parse_MinutesAreTheWholeMeetingSummary()
    {
        var reply = SummaryReply.Parse("===MINUTES===\n## Purpose\nSettle the delays.");
        Assert.Null(reply.Recent);
        Assert.Equal("## Purpose\nSettle the delays.", reply.Overall);
    }

    [Fact]
    public void Reworded_lines_are_not_new_but_new_points_are()
    {
        const string before = "### Topics\n- **PSI modules**: naming differs between modules; copying other modules hasn't helped";
        const string after = "### Topics\n- **PSI modules**: naming differs between the modules; copying other modules has not helped\n- **Guidelines**: Sakari wants unwritten conventions documented";
        Assert.Equal([2], Markdown.Changed(before, after).Order());
    }
}
