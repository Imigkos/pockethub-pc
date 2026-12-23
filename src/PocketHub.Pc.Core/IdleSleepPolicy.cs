namespace PocketHub.Pc;

public enum IdleSleepDecision
{
    /// <summary>Nothing to do: disabled, streaming, nothing armed it yet, a download runs, or someone is using the PC.</summary>
    None,
    /// <summary>Sleep is coming within a minute; the tray tells the user so they can cancel.</summary>
    Warn,
    Sleep,
}

public sealed record IdleSleepState(IdleSleepDecision Decision, DateTimeOffset? SleepAt, bool WaitingForDownload = false);

/// <summary>
/// Sleeps the PC when it sits idle after a stream ended, or after it woke and nobody used it at all (woken from the
/// handheld, then never streamed). A PC used at the desk since it woke is left alone. A download holds sleep off.
/// </summary>
public static class IdleSleepPolicy
{
    public static readonly TimeSpan WarnBefore = TimeSpan.FromSeconds(60);

    /// <summary>How long after the last download activity sleep still waits: an install often unpacks between downloads.</summary>
    public static readonly TimeSpan DownloadHold = TimeSpan.FromMinutes(5);

    public static IdleSleepState Evaluate(
        AutoSleepSettings settings,
        StreamSnapshot stream,
        TimeSpan userIdle,
        DateTimeOffset now,
        DateTimeOffset? unusedSince = null,
        DateTimeOffset? lastDownload = null)
    {
        if (!settings.Enabled || settings.IdleMinutes <= 0) return new(IdleSleepDecision.None, null);
        if (stream.Active || (stream.LastEndedAt ?? unusedSince) is not { } endedAt) return new(IdleSleepDecision.None, null);

        var idleLimit = TimeSpan.FromMinutes(settings.IdleMinutes);

        // Both clocks must run out: time since the stream ended (or the PC woke) and time since anyone touched the PC.
        // Local input after the stream pushes the deadline back.
        var lastInput = now - userIdle;
        var since = lastInput > endedAt ? lastInput : endedAt;
        var sleepAt = since + idleLimit;

        // After a download there is always a full warning before sleep.
        if (lastDownload + DownloadHold is { } holdUntil && holdUntil + WarnBefore > sleepAt)
        {
            if (now < holdUntil) return new(IdleSleepDecision.None, null, WaitingForDownload: true);
            sleepAt = holdUntil + WarnBefore;
        }

        if (now >= sleepAt) return new(IdleSleepDecision.Sleep, sleepAt);
        if (sleepAt - now <= WarnBefore) return new(IdleSleepDecision.Warn, sleepAt);
        return new(IdleSleepDecision.None, sleepAt);
    }
}
