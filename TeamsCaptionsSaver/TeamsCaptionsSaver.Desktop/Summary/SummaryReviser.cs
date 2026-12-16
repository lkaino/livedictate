using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>A correction to a saved summary in the user's words, applied by the local Claude Code.</summary>
public sealed record SummaryNote(string Quote, string Note);

/// <summary>Rewrites a saved summary with the user's correction, with one question to Claude.</summary>
internal static class SummaryReviser
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(3);

    /// <returns>The corrected summary (the same markdown shape).</returns>
    public static async Task<string> ReviseAsync(AppSettings settings, string summary, SummaryNote note)
    {
        var path = ClaudeCli.Find(settings.ClaudePath)
                   ?? throw new InvalidOperationException("Claude Code wasn't found. Install it (claude.ai/code) or set its path in the settings.");
        var model = settings.SummaryModel.Trim().Length > 0 ? settings.SummaryModel.Trim() : "sonnet";
        var claude = ClaudeSession.Start(path, model, SummaryPrompt.ReviseSystem());
        ClaudeReply reply;
        try
        {
            reply = await claude.SendAsync(SummaryPrompt.ReviseTurn(summary, note), AnswerTimeout);
        }
        finally
        {
            _ = Task.Run(claude.Dispose); // ending the process waits a moment; not on the UI thread
        }
        if (reply.IsError) throw new InvalidOperationException(MeetingSummarizer.Friendly(reply.Text));
        var revised = reply.Text.Trim();
        // Some answers wrap the markdown in a code fence.
        if (revised.StartsWith("```"))
        {
            int firstLine = revised.IndexOf('\n');
            int fence = revised.LastIndexOf("```", StringComparison.Ordinal);
            if (firstLine > 0 && fence > firstLine) revised = revised[(firstLine + 1)..fence].Trim();
        }
        if (revised.Length < summary.Length / 3) throw new InvalidOperationException("Claude's answer looked incomplete, so the summary wasn't changed. Try again.");
        Log.Write($"Summary corrected ({reply.TotalInput:N0} tokens read, {reply.OutputTokens:N0} written).");
        return revised;
    }
}
