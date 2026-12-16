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
            settings.MinutesInstructions), docs);
        ClaudeReply reply;
        string? shortMinutes = null;
        int shortRead = 0, shortWritten = 0;
        try
        {
            reply = await claude.SendAsync(
                SummaryPrompt.FinalTurn(captions, lookupsAllowed: docs != null),
                AnswerTimeout);
            if (!reply.IsError)
            {
                // The short version, from the same conversation: it has read the meeting already.
                try
                {
                    var shortReply = await claude.SendAsync(SummaryPrompt.ShortMinutesTurn(), AnswerTimeout);
                    var parsedShort = SummaryReply.Parse(shortReply.Text);
                    if (!shortReply.IsError) shortMinutes = parsedShort.Overall ?? parsedShort.Recent;
                    (shortRead, shortWritten) = (shortReply.TotalInput, shortReply.OutputTokens);
                }
                catch (Exception ex)
                {
                    Log.Write($"Short minutes weren't written: {ex.Message}");
                }
            }
        }
        finally
        {
            _ = Task.Run(claude.Dispose); // ending the process waits a moment; not on the UI thread
        }
        if (reply.IsError) throw new InvalidOperationException(MeetingSummarizer.Friendly(reply.Text));
        var parsed = SummaryReply.Parse(reply.Text);
        var overall = parsed.Overall ?? parsed.Recent // an answer without the marker line
                      ?? throw new InvalidOperationException("Claude's answer had no summary in it. Try again.");
        var known = UnclearTerms.Known(settings, project);
        overall = Minutes.DropTrailingRemarks(UnclearTerms.Apply(overall, known));
        if (shortMinutes != null) shortMinutes = Minutes.DropTrailingRemarks(UnclearTerms.Apply(shortMinutes, known));
        var participants = meeting.Participants.Count > 0
            ? meeting.Participants
            : entries.Select(e => e.Speaker).Where(s => s.Trim().Length > 0).Distinct().ToList();

        var note = $"Written by Claude ({model}) from the saved transcript{(docs != null ? " and the project's documentation" : "")}; may contain mistakes.";
        var detailed = Minutes.SummaryFile(meeting.Title, meeting.StartedAt, project?.Name, overall, recent: null, note, participants);
        var text = shortMinutes != null
            ? Minutes.SummaryFile(meeting.Title, meeting.StartedAt, project?.Name, shortMinutes, recent: null, note, participants)
            : detailed;
        await File.WriteAllTextAsync(meeting.SummaryPath, text);
        if (shortMinutes != null) await File.WriteAllTextAsync(meeting.DetailedPath, detailed);
        else if (File.Exists(meeting.DetailedPath)) File.Delete(meeting.DetailedPath); // from an earlier summary
        Log.Write($"Meeting summary saved: {Path.GetFileName(meeting.SummaryPath)}{(shortMinutes != null ? " (short and detailed)" : "")} " +
                  $"({reply.TotalInput + shortRead:N0} tokens read, {reply.OutputTokens + shortWritten:N0} written)");
        return text;
    }
}
