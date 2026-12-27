using RadioPit.Core.Api;

namespace RadioPit.Core.Feedback;

/// <summary>GET /api/feedback/prompt: whether to ask this account what it thinks of RadioPit, and in what words.</summary>
public sealed record FeedbackPrompt(bool Show, string? Title, string? Text);

/// <summary>
/// "What do you think of RadioPit?", asked of people who have used it for a while. Who that is, how often they are
/// asked and in what words is decided by the server, the same for the web player, the Android app and this one. The
/// app's part is choosing a moment that disturbs nobody. Not thread-safe: call it from one thread (the UI's).
/// </summary>
public sealed class FeedbackPrompter(RadioPitApi api)
{
    public static readonly TimeSpan ListenTime = TimeSpan.FromMinutes(3);
    public const string SendFailed = "That did not go through. Please try again, or write to contact@radiopit.fm.";

    TimeSpan _listened;
    /// <summary>The server is asked once per start of the app, whatever it answers.</summary>
    bool _asked;

    /// <summary>
    /// <paramref name="more"/> radio has played while the app was on screen. Returns the question when it is time to
    /// show it. With <paramref name="screenFree"/> false (a dialog, a full-screen view) the question waits.
    /// </summary>
    public async Task<FeedbackPrompt?> ListenedAsync(TimeSpan more, bool screenFree, CancellationToken ct = default)
    {
        if (_asked) return null;
        _listened += more;
        if (_listened < ListenTime || !screenFree) return null;
        _asked = true;
        try
        {
            var prompt = await api.GetFeedbackPromptAsync(ct);
            if (prompt is not { Show: true, Title: not null, Text: not null }) return null;
            // Saved before the card appears: if it cannot be, the next start would ask all over again,
            // so then it is better not to ask at all.
            await api.AnswerFeedbackPromptAsync("shown", ct);
            return prompt;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Info("feedback question skipped: " + e.Message); // offline, or a server without it
            return null;
        }
    }

    /// <summary>"Don't ask again", on any device.</summary>
    public async Task NeverAsync()
    {
        try { await api.AnswerFeedbackPromptAsync("never"); }
        catch (Exception e) { Log.Warn("feedback: " + e.Message); }
    }

    /// <summary>Sends a message. Returns null when it was saved, otherwise what to tell the person who wrote it.</summary>
    public async Task<string?> SendAsync(string? text, string? email, bool fromCard, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Write a few words first.";
        try
        {
            await api.SendFeedbackAsync(text, email?.Trim(), fromCard ? "card" : "menu", ct);
            _asked = true; // they have told us, so do not ask
            return null;
        }
        // The server's own words for what can be put right: a wrong address, too many today.
        catch (RadioPitApiException e) when ((int)e.Status is 400 or 429 && e.Error is not null) { return e.Error; }
        catch (Exception e) { Log.Warn("feedback: " + e.Message); return SendFailed; }
    }

    /// <summary>Signed out: the next account starts from nothing.</summary>
    public void Reset() { _asked = false; _listened = TimeSpan.Zero; }
}
