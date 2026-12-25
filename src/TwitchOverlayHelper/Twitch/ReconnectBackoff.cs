namespace TwitchOverlayHelper.Twitch;

/// <summary>
/// How long to wait before the next connection attempt: longer for every failure in a row, short
/// again once a connection has held.
/// </summary>
internal sealed class ReconnectBackoff(int stepSeconds, int maxSeconds)
{
    // Well above what a failing attempt takes, so running into timeouts does not count as holding.
    private static readonly TimeSpan Held = TimeSpan.FromMinutes(1);

    private int _failures;

    /// <summary>Registers that an attempt ended after <paramref name="lasted"/> and returns the wait before the next.</summary>
    public TimeSpan AfterFailure(TimeSpan lasted)
    {
        _failures = lasted >= Held ? 1 : _failures + 1;
        return TimeSpan.FromSeconds(Math.Min(maxSeconds, stepSeconds * _failures));
    }
}
