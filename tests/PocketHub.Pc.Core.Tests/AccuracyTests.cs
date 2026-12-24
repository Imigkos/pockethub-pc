using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

internal sealed class FakeApolloProcesses : IApolloProcesses
{
    public List<ApolloProcess> List = [new(100, null)];
    public bool Fails;
    public IReadOnlyList<ApolloProcess> Running() => Fails ? throw new InvalidOperationException() : List.ToList();
}

/// <summary>The stream survives a restart of the app, and ends when the Apollo that ran it is gone.</summary>
public sealed class StreamMemoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly FakeApolloProcesses _apollo = new();
    private static readonly StreamGame Hades = new("UUID-1", "Hades");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private StreamTracker Start() => new(_time, _apollo, new StreamStateFile(_dir));

    [Fact]
    public void Remembers_the_running_game_after_a_restart()
    {
        var before = Start();
        before.Apply(ApolloEvent.Start, Hades, "Pocket Max");
        _time.Advance(TimeSpan.FromMinutes(10));

        var after = Start();
        Assert.False(after.CatchUp());
        Assert.Equal(before.Snapshot, after.Snapshot);
        Assert.True(after.Snapshot.Active);
    }

    [Fact]
    public void An_ended_stream_counts_down_again_after_a_restart()
    {
        Start().Apply(ApolloEvent.Pause, Hades, null);
        _time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(_time.GetUtcNow(), Start().Snapshot.LastEndedAt);
    }

    [Fact]
    public void Keep_awake_survives_a_restart()
    {
        var tracker = Start();
        tracker.Apply(ApolloEvent.Stop, Hades, null);
        tracker.ClearLastEnded();
        Assert.Null(Start().Snapshot.LastEndedAt);
    }

    [Fact]
    public void Ends_the_stream_when_apollo_crashed()
    {
        var tracker = Start();
        tracker.Apply(ApolloEvent.Start, Hades, "Pocket Max");
        StreamSnapshot? told = null;
        tracker.Changed += s => told = s;

        _apollo.List = [new(200, null)]; // Apollo's service started a new one
        Assert.True(tracker.CatchUp());
        Assert.False(tracker.Snapshot.Active);
        Assert.Null(tracker.Snapshot.Game);
        Assert.Equal(_time.GetUtcNow(), tracker.Snapshot.LastEndedAt);
        Assert.Equal(tracker.Snapshot, told);
        Assert.False(tracker.CatchUp());
    }

    [Fact]
    public void A_reused_process_id_is_not_the_same_apollo()
    {
        _apollo.List = [new(100, _time.GetUtcNow())];
        Start().Apply(ApolloEvent.Start, Hades, null);
        _apollo.List = [new(100, _time.GetUtcNow().AddHours(1))];
        Assert.True(Start().CatchUp());
    }

    [Fact]
    public void Keeps_the_stream_when_windows_cannot_say()
    {
        var tracker = Start();
        tracker.Apply(ApolloEvent.Start, Hades, null);
        _apollo.Fails = true;
        Assert.False(tracker.CatchUp());
        Assert.True(tracker.Snapshot.Active);
    }

    [Fact]
    public void Reads_events_apollo_sent_while_the_app_was_closed()
    {
        Start().Apply(ApolloEvent.Start, Hades, "Pocket Max");
        var started = _time.GetUtcNow();
        var file = new StreamStateFile(_dir);
        var after = Start();

        // Older than what the app already knows: ignored.
        file.AddMissed(new MissedEvent(ApolloEvent.Stop, Hades, null, started.AddSeconds(-1), [new(100, null)]));
        after.CatchUp();
        Assert.True(after.Snapshot.Active);

        file.AddMissed(new MissedEvent(ApolloEvent.Stop, Hades, null, started.AddSeconds(30), [new(100, null)]));
        after.CatchUp();
        Assert.False(after.Snapshot.Active);
        Assert.Null(after.Snapshot.Game);
        Assert.Empty(file.TakeMissed());
    }

    [Fact]
    public async Task The_hook_keeps_what_it_could_not_deliver()
    {
        var env = new Dictionary<string, string?> { ["APOLLO_APP_UUID"] = "UUID-1", ["APOLLO_APP_NAME"] = "Hades", ["APOLLO_CLIENT_NAME"] = "Pocket Max" };
        await HookClient.SendAsync(new PcSettings { HookSecret = "x", Port = 1 }, "start", k => env.GetValueOrDefault(k),
            missed: new StreamStateFile(_dir), processes: _apollo);
        var tracker = new StreamTracker(TimeProvider.System, _apollo, new StreamStateFile(_dir));
        tracker.CatchUp();
        Assert.Equal((true, Hades, "Pocket Max"), (tracker.Snapshot.Active, tracker.Snapshot.Game, tracker.Snapshot.Client));
    }

    [Fact]
    public void A_missed_event_without_a_known_apollo_is_dropped()
    {
        new StreamStateFile(_dir).AddMissed(new MissedEvent(ApolloEvent.Start, Hades, null, _time.GetUtcNow(), []));
        var tracker = Start();
        tracker.CatchUp();
        Assert.False(tracker.Snapshot.Active);
    }

    [Fact]
    public void Broken_files_are_ignored()
    {
        File.WriteAllText(Path.Combine(_dir, "stream-state.json"), "{ nope");
        File.WriteAllText(Path.Combine(_dir, "missed-apollo-events.jsonl"), "nope\n{}\n");
        var tracker = Start();
        Assert.False(tracker.CatchUp());
        Assert.Null(tracker.Snapshot.Game);
    }
}

/// <summary>Idle sleep after an unused wake, and waiting for downloads, through the supervisor's own checks.</summary>
public sealed class IdleSleepTests : IDisposable
{
    private sealed class SleepyPower : IPowerControl
    {
        public int Sleeps;
        public bool Refuses;
        public TimeSpan Total;

        public void Sleep()
        {
            Sleeps++;
            if (Refuses) throw new InvalidOperationException("A driver said no");
        }

        public TimeSpan? TotalSleep => Total;
    }

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
    private readonly SleepyPower _power = new();
    private readonly FakeActivity _activity = new() { IdleTime = TimeSpan.FromHours(1) };
    private readonly StreamTracker _stream;
    private readonly PcSupervisor _supervisor;
    private long _received;
    private long _perSecond;

    public IdleSleepTests()
    {
        var apollo = new FakeApollo();
        _stream = new StreamTracker(_time);
        _supervisor = new PcSupervisor(new SettingsStore(Path.Combine(_dir, "settings.json")), _stream, new ApolloWatchdog(_time),
            apollo, apollo, _power, _activity, _time, NullLogger<PcSupervisor>.Instance,
            new DownloadMonitor(_time, () => new Dictionary<string, long> { ["lan"] = _received, ["vpn"] = _received / 2 }));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Time passes with nobody at the PC, checked every 20 seconds.</summary>
    private async Task PassAsync(TimeSpan time)
    {
        for (var left = time; left > TimeSpan.Zero; left -= PcSupervisor.TickInterval)
        {
            _activity.IdleTime += PcSupervisor.TickInterval;
            _received += _perSecond * (long)PcSupervisor.TickInterval.TotalSeconds;
            _time.Advance(PcSupervisor.TickInterval);
            await _supervisor.TickAsync(default);
        }
    }

    private async Task SleepAndWakeAsync()
    {
        await _supervisor.TickAsync(default);
        var night = TimeSpan.FromHours(8);
        _power.Total += night;
        _activity.IdleTime += night + PcSupervisor.TickInterval;
        _time.Advance(night + PcSupervisor.TickInterval);
        await _supervisor.TickAsync(default);
    }

    [Fact]
    public async Task Sleeps_again_when_nobody_used_the_wake()
    {
        var warnings = 0;
        _supervisor.IdleSleepWarning += _ => warnings++;
        await SleepAndWakeAsync();
        Assert.NotNull(_supervisor.IdleSleep.SleepAt);
        await PassAsync(TimeSpan.FromMinutes(18));
        Assert.Equal(0, _power.Sleeps);
        await PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(1, _power.Sleeps);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public async Task A_pc_used_at_the_desk_after_waking_stays_on()
    {
        await SleepAndWakeAsync();
        await PassAsync(TimeSpan.FromMinutes(5));
        _activity.IdleTime = TimeSpan.Zero;
        await PassAsync(TimeSpan.FromHours(2));
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task Waking_it_with_the_keyboard_counts_as_using_it()
    {
        await _supervisor.TickAsync(default);
        _power.Total += TimeSpan.FromHours(8);
        _time.Advance(TimeSpan.FromHours(8) + TimeSpan.FromSeconds(10));
        _activity.IdleTime = TimeSpan.FromSeconds(9);
        await PassAsync(TimeSpan.FromHours(1));
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task Never_sleeps_a_pc_that_did_not_wake_or_stream()
    {
        await PassAsync(TimeSpan.FromHours(2));
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task A_stream_after_the_wake_takes_over_and_keep_awake_works()
    {
        await SleepAndWakeAsync();
        _stream.Apply(ApolloEvent.Start, null, "Pocket Max");
        await PassAsync(TimeSpan.FromHours(1));
        Assert.Equal(0, _power.Sleeps);

        await SleepAndWakeAsync();
        _stream.Apply(ApolloEvent.Stop, null, null);
        Assert.True(_supervisor.CancelIdleSleep());
        await PassAsync(TimeSpan.FromHours(1));
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task Keep_awake_stops_the_sleep_after_an_unused_wake()
    {
        await SleepAndWakeAsync();
        Assert.True(_supervisor.CancelIdleSleep());
        await PassAsync(TimeSpan.FromHours(1));
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task Waits_for_a_download_then_warns_and_sleeps()
    {
        var warnings = 0;
        _supervisor.IdleSleepWarning += _ => warnings++;
        _stream.Apply(ApolloEvent.Stop, null, null);
        _perSecond = 5_000_000;
        await PassAsync(TimeSpan.FromHours(2));
        Assert.Equal(0, _power.Sleeps);
        Assert.Equal(0, warnings);
        Assert.True(_supervisor.IdleSleep.WaitingForDownload);
        Assert.Null(_supervisor.IdleSleep.SleepAt);

        _perSecond = 0;
        await PassAsync(TimeSpan.FromMinutes(4));
        Assert.Equal(0, _power.Sleeps);
        await PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(1, warnings);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Background_traffic_and_one_burst_do_not_hold_sleep()
    {
        _stream.Apply(ApolloEvent.Stop, null, null);
        _perSecond = 100_000;
        await PassAsync(TimeSpan.FromMinutes(18));
        _received += 50_000_000;
        await PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Sleep_asked_for_by_a_person_does_not_wait_for_downloads()
    {
        _perSecond = 5_000_000;
        await PassAsync(TimeSpan.FromMinutes(2));
        _supervisor.RequestSleep(SleepReason.Handheld);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Warns_once_although_windows_reports_idle_time_in_coarse_steps()
    {
        var warnings = 0;
        _supervisor.IdleSleepWarning += _ => warnings++;
        _stream.Apply(ApolloEvent.Stop, null, null);
        // Someone touched the PC after the stream, so the countdown follows the input clock, which only moves every ~15 ms.
        _activity.IdleTime = TimeSpan.Zero;
        for (var i = 0; i < 59; i++)
        {
            await PassAsync(PcSupervisor.TickInterval);
            _activity.IdleTime += TimeSpan.FromMilliseconds(i % 2 == 0 ? 15 : -15);
        }
        Assert.Equal(IdleSleepDecision.Warn, _supervisor.IdleSleep.Decision);
        Assert.Equal(1, warnings);

        // Touched again: a new countdown gets its own warning.
        _activity.IdleTime = TimeSpan.Zero;
        await PassAsync(TimeSpan.FromMinutes(19.7));
        Assert.Equal(2, warnings);
    }

    [Fact]
    public async Task Says_so_and_tries_again_later_when_windows_refuses_to_sleep()
    {
        SleepReason? failed = null;
        _supervisor.SleepFailed += reason => failed = reason;
        _power.Refuses = true;
        _stream.Apply(ApolloEvent.Stop, null, null);
        await PassAsync(TimeSpan.FromMinutes(21));
        Assert.Equal(1, _power.Sleeps);
        Assert.Equal(SleepReason.Idle, failed);

        _power.Refuses = false;
        await PassAsync(TimeSpan.FromMinutes(21));
        Assert.Equal(2, _power.Sleeps);
    }

    [Fact]
    public async Task A_refused_sleep_someone_asked_for_is_not_repeated()
    {
        SleepReason? failed = null;
        _supervisor.SleepFailed += reason => failed = reason;
        _power.Refuses = true;
        _supervisor.RequestSleep(SleepReason.Handheld);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(SleepReason.Handheld, failed);
        await PassAsync(TimeSpan.FromHours(1));
        Assert.Equal(1, _power.Sleeps);
    }
}
