using System.IO;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>Summarizes a saved meeting from its transcript with one question to the local Claude Code.</summary>
internal static class TranscriptSummarizer
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Writes the meeting's summary file (next to its transcript) and returns its text.
    /// Throws with a message for the user when Claude Code is missing or fails.
    /// </summary>
    public static async Task<string> SummarizeAsync(AppSettings settings, PastMeeting meeting, Project? project)
    {
        var path = ClaudeCli.Find(settings.ClaudePath)
                   ?? throw new InvalidOperationException("Claude Code wasn't found. Install it (claude.ai/code) or set its path in the settings.");
        var model = settings.SummaryModel.Trim().Length > 0 ? settings.SummaryModel.Trim() : "sonnet";
        var docs = SummaryPrompt.HasDocs(project) ? project!.DocsFolder.Trim() : null;

        var entries = await Task.Run(() => MeetingHistory.LoadCaptions(meeting.TranscriptPath));
        if (entries.Count == 0) throw new InvalidOperationException("The transcript has no captions.");
        var end = entries.Max(e => e.LastUpdated);
        var captions = new SummaryFeed().TakeNew(entries, end, includeUnsettled: true);

        // The meeting's language isn't saved: the summary is written in the captions' language.
        var claude = ClaudeSession.Start(path, model, SummaryPrompt.System(SummaryPrompt.LanguageName(null), project, UnclearTerms.Known(settings, project),
            settings.MinutesLength, settings.MinutesInstructions), docs);
        ClaudeReply reply;
        try
        {
            reply = await claude.SendAsync(
                SummaryPrompt.FinalTurn(captions, lookupsAllowed: docs != null),
                AnswerTimeout);
        }
        finally
        {
            _ = Task.Run(claude.Dispose); // ending the process waits a moment; not on the UI thread
        }
        if (reply.IsError) throw new InvalidOperationException(MeetingSummarizer.Friendly(reply.Text));
        var parsed = SummaryReply.Parse(reply.Text);
        var overall = parsed.Overall ?? parsed.Recent // an answer without the marker line
                      ?? throw new InvalidOperationException("Claude's answer had no summary in it. Try again.");
        overall = UnclearTerms.Apply(overall, UnclearTerms.Known(settings, project));
        var participants = meeting.Participants.Count > 0
            ? meeting.Participants
            : entries.Select(e => e.Speaker).Where(s => s.Trim().Length > 0).Distinct().ToList();

        var text = Minutes.SummaryFile(meeting.Title, meeting.StartedAt, project?.Name, overall, recent: null,
            $"Written by Claude ({model}) from the saved transcript{(docs != null ? " and the project's documentation" : "")}; may contain mistakes.",
            participants);
        await File.WriteAllTextAsync(meeting.SummaryPath, text);
        Log.Write($"Meeting summary saved: {Path.GetFileName(meeting.SummaryPath)} ({reply.TotalInput:N0} tokens read, {reply.OutputTokens:N0} written)");
        return text;
    }
}
