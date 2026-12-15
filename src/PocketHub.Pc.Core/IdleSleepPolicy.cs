namespace PocketHub.Pc;

public enum IdleSleepDecision
{
    /// <summary>Nothing to do: disabled, streaming, no stream ended yet, or someone is using the PC.</summary>
    None,
    /// <summary>Sleep is coming within a minute; the tray tells the user so they can cancel.</summary>
    Warn,
    Sleep,
}

public sealed record IdleSleepState(IdleSleepDecision Decision, DateTimeOffset? SleepAt);

/// <summary>
/// Sleeps the PC after a stream ends and it then sits idle. It never sleeps a PC that has not been
/// streamed from since it woke, so a PC used at the desk is left alone.
/// </summary>
public static class IdleSleepPolicy
{
    public static readonly TimeSpan WarnBefore = TimeSpan.FromSeconds(60);

    public static IdleSleepState Evaluate(
        AutoSleepSettings settings,
        StreamSnapshot stream,
        TimeSpan userIdle,
        DateTimeOffset now)
    {
        if (!settings.Enabled || settings.IdleMinutes <= 0) return new(IdleSleepDecision.None, null);
        if (stream.Active || stream.LastEndedAt is not { } endedAt) return new(IdleSleepDecision.None, null);

        var idleLimit = TimeSpan.FromMinutes(settings.IdleMinutes);

        // Both clocks must run out: time since the stream ended and time since anyone touched the PC.
        // Local input after the stream pushes the deadline back.
        var lastInput = now - userIdle;
        var since = lastInput > endedAt ? lastInput : endedAt;
        var sleepAt = since + idleLimit;

        if (now >= sleepAt) return new(IdleSleepDecision.Sleep, sleepAt);
        if (sleepAt - now <= WarnBefore) return new(IdleSleepDecision.Warn, sleepAt);
        return new(IdleSleepDecision.None, sleepAt);
    }
}
