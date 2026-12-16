using System.IO;
using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Summary;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class MeetingHistoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tcs-history-" + Guid.NewGuid().ToString("N"));

    public MeetingHistoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Transcript(string relative, string title, string start, int turns)
    {
        var path = Path.GetFullPath(Path.Combine(_dir, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var t = string.Join(",", Enumerable.Range(0, turns).Select(i =>
            $$"""{"speaker":"S{{i}}","start":"{{start}}","end":"{{start}}","text":"hello {{i}}"}"""));
        File.WriteAllText(path, $$"""
            {"title":"{{title}}","startedAt":"{{start}}","endedAt":"2026-12-03T16:08:00+02:00","speakers":["A","B"],"turns":[{{t}}]}
            """);
        return path;
    }

    [Fact]
    public void Find_ListsTranscriptsNewestFirst_SkipsEmptyFilteredAndOtherJson()
    {
        Transcript("a/2026-12-01_10-00_Old.json", "Old", "2026-12-01T10:00:00+02:00", 2);
        var newest = Transcript("b/c/2026-12-03_15-55_New.json", "New", "2026-12-03T15:55:00+02:00", 3);
        Transcript("2026-12-02_Empty.json", "Empty", "2026-12-02T10:00:00+02:00", 0);
        Transcript("2026-12-04_X_filtered.json", "Filtered", "2026-12-04T10:00:00+02:00", 1);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"OutputFolder":"x"}""");
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(_dir, "2026-11-30_Unfinished.json"),
            """{"title":"Unfinished","startedAt":"2026-11-30T10:00:00+02:00","endedAt":null,"speakers":null,"turns":[{"speaker":null,"start":"2026-11-30T10:00:01+02:00","end":null,"text":"hi"}]}""");

        var found = MeetingHistory.Find(_dir);

        Assert.Equal(["New", "Old", "Unfinished"], found.Select(m => m.Title));
        Assert.Null(found[2].EndedAt);
        Assert.Equal("hi", MeetingHistory.LoadCaptions(found[2].TranscriptPath).Single().Text);
        Assert.Equal(newest, found[0].TranscriptPath);
        Assert.Equal(3, found[0].Turns);
        Assert.Equal(2, found[0].Speakers);
        Assert.False(found[0].HasSummary);
        Assert.EndsWith("2026-12-03_15-55_New summary.md", found[0].SummaryPath);
    }

    [Fact]
    public void LoadCaptions_ReadsTurns()
    {
        var path = Transcript("t.json", "T", "2026-12-03T15:55:00+02:00", 2);
        var captions = MeetingHistory.LoadCaptions(path);
        Assert.Equal(["hello 0", "hello 1"], captions.Select(c => c.Text));
        Assert.Equal("S1", captions[1].Speaker);
    }

    [Fact]
    public void ParseSummaryFile_RoundTripsWhatTheAppWrites()
    {
        var file = Minutes.SummaryFile("ESPS daily", new DateTime(2026, 12, 3, 9, 30, 0), "ESPS",
            "### Topics\n- A", "- **Jori** said B", "Written by Claude (sonnet) from the live captions; may contain mistakes.");
        var parsed = MeetingHistory.ParseSummaryFile(file);
        Assert.Equal("### Topics\n- A", parsed.Body);
        Assert.Equal("ESPS", parsed.Project);
        Assert.Equal("Written by Claude (sonnet) from the live captions; may contain mistakes.", parsed.Note);
    }

    [Fact]
    public void ParseSummaryFile_ReadsTheOlderLayout()
    {
        var parsed = MeetingHistory.ParseSummaryFile(
            "# Summary: X\r\n\r\nProject: ESPS\r\n\r\n## The meeting\r\n\r\n### Topics\r\n- A\r\n\r\n## The last minutes\r\n\r\n- B\r\n\r\n_Written by Claude_\r\n");
        Assert.Equal("### Topics\n- A", parsed.Body);
        Assert.Equal("ESPS", parsed.Project);
        Assert.Equal("Written by Claude", parsed.Note);
    }

    [Fact]
    public void GroupOf_RelativeDaysThenMonths()
    {
        var today = new DateTime(2026, 12, 9);
        Assert.Equal("Today", MeetingRow.GroupOf(today, today));
        Assert.Equal("Yesterday", MeetingRow.GroupOf(today.AddDays(-1), today));
        Assert.Equal("This week", MeetingRow.GroupOf(today.AddDays(-6), today));
        Assert.Equal("December 2026", MeetingRow.GroupOf(today.AddDays(-7), today));
        Assert.Equal("November 2026", MeetingRow.GroupOf(new DateTime(2026, 11, 17), today));
    }

    [Fact]
    public void Search_MatchesEveryWordInTitleDateOrSummary()
    {
        var path = Transcript("2026-12-03_15-55_ESPS daily.json", "ESPS daily", "2026-12-03T15:55:00+02:00", 1);
        File.WriteAllText(MeetingHistory.SummaryPathFor(path), "# ESPS daily\n\n### Decisions\n- Use bubblewrap\n");
        var row = new MeetingRow(MeetingHistory.Read(path)!, new DateTime(2026, 12, 9));
        Assert.True(row.HasSummary);
        Assert.True(MeetingsWindow.Matches(row, "esps BUBBLEWRAP"));
        Assert.True(MeetingsWindow.Matches(row, "2026-12-03"));
        Assert.True(MeetingsWindow.Matches(row, ""));
        Assert.False(MeetingsWindow.Matches(row, "esps kubernetes"));
    }

    [Fact]
    public void ProjectFor_ChosenNoneOrFromTheTitle()
    {
        var path = Transcript("2026-12-08_08-16_ESPS clarification.json", "ESPS clarification", "2026-12-08T08:16:00+02:00", 1);
        var meeting = MeetingHistory.Read(path)!;
        var esps = new Project { Name = "ESPS", Keywords = ["ESPS"] };
        var other = new Project { Name = "Other" };
        var settings = new AppSettings { Projects = [esps, other] };

        Assert.Same(esps, MeetingHistory.ProjectFor(meeting, settings, out bool chosen));
        Assert.False(chosen);

        settings.MeetingProjects[meeting.Key] = "Other";
        Assert.Same(other, MeetingHistory.ProjectFor(meeting, settings, out chosen));
        Assert.True(chosen);

        settings.MeetingProjects[meeting.Key] = "";
        Assert.Null(MeetingHistory.ProjectFor(meeting, settings, out chosen));
        Assert.True(chosen);

        settings.MeetingProjects[meeting.Key] = "Removed since";
        Assert.Same(esps, MeetingHistory.ProjectFor(meeting, settings, out chosen));
        Assert.False(chosen);
    }

    [Fact]
    public void SummaryFile_KeepsTheParticipants()
    {
        var file = Minutes.SummaryFile("T", new DateTime(2026, 12, 8, 8, 16, 0), "ESPS", "## Purpose\nX", null, "Written by Claude", ["Dexter", "Sakari"]);
        Assert.Contains("Participants: Dexter, Sakari\n", file);
        var parsed = MeetingHistory.ParseSummaryFile(file);
        Assert.Equal("## Purpose\nX", parsed.Body);
        Assert.Equal("Dexter, Sakari", parsed.Participants);
        Assert.Equal("ESPS", parsed.Project);
    }

    [Fact]
    public void Read_KeepsTheSpeakerNames()
    {
        var path = Transcript("t.json", "T", "2026-12-03T15:55:00+02:00", 1);
        Assert.Equal(["A", "B"], MeetingHistory.Read(path)!.Participants);
    }
}
