namespace RadioPit.Core.Playback;

/// <summary>
/// When to try a dropped stream again. Same idea as the Android app (2, 4, 8, 15, then every 20 s) and the web
/// player, and like the Cast receiver it gives up after ten minutes so a station that is really gone ends in an error.
/// </summary>
public static class ReconnectPolicy
{
    static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(20)];
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);
    /// <summary>Playing this long counts as recovered: the next drop starts again at the short delay.</summary>
    public static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(30);
    /// <summary>Taps on "Retry now" closer together than this are ignored (each one re-opens the stream).</summary>
    public static readonly TimeSpan RetryNowMinGap = TimeSpan.FromSeconds(2);

    /// <summary>Delay before attempt number <paramref name="attempt"/> (0-based).</summary>
    public static TimeSpan DelayFor(int attempt) => Delays[Math.Clamp(attempt, 0, Delays.Length - 1)];

    public static bool ShouldGiveUp(DateTime outageStartUtc, DateTime nowUtc) => nowUtc - outageStartUtc >= GiveUpAfter;
}
