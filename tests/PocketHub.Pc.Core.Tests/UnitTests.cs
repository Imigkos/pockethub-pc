using System.Net;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

public class NetworkPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.10.1")]
    [InlineData("100.64.0.1")]
    [InlineData("100.96.25.125")]
    [InlineData("100.127.255.255")]
    [InlineData("::1")]
    [InlineData("fd7a:115c:a1e0::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.1.20")]
    public void Allows_private_and_tailscale(string address) =>
        Assert.True(NetworkPolicy.IsAllowed(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("100.63.255.255")]
    [InlineData("192.169.0.1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    public void Refuses_public(string address) =>
        Assert.False(NetworkPolicy.IsAllowed(IPAddress.Parse(address)));

    [Fact]
    public void Refuses_unknown() => Assert.False(NetworkPolicy.IsAllowed(null));
}

public class ServerInfoTests
{
    [Fact]
    public void Parses_apollo_answer()
    {
        var info = ServerInfo.Parse("""
            <?xml version="1.0" encoding="utf-8"?>
            <root status_code="200"><hostname>GAMING-PC</hostname><appversion>7.1.431.-1</appversion>
            <uniqueid>ABC-123</uniqueid><state>SUNSHINE_SERVER_FREE</state></root>
            """);
        Assert.Equal(new ServerInfo("GAMING-PC", "7.1.431.-1", "ABC-123"), info);
    }

    [Theory]
    [InlineData("<root status_code=\"401\"><appversion>1</appversion><uniqueid>x</uniqueid></root>")]
    [InlineData("<root status_code=\"200\"><uniqueid>x</uniqueid></root>")]
    [InlineData("<root status_code=\"200\"><appversion>1</appversion></root>")]
    [InlineData("<html>nope</html>")]
    [InlineData("not xml")]
    public void Rejects_anything_else(string xml) => Assert.Null(ServerInfo.Parse(xml));
}

public class PairingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;

    public PairingTests()
    {
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _pairing = new Pairing(_settings, _time);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Pairs_with_the_shown_code_and_stores_only_a_hash()
    {
        var code = _pairing.StartCode();
        var result = _pairing.TryPair(code, "Pocket Max");

        Assert.Equal(PairOutcome.Paired, result.Outcome);
        Assert.Equal(64, result.Token!.Length);
        var stored = Assert.Single(_settings.Current.Devices);
        Assert.Equal("Pocket Max", stored.Name);
        Assert.DoesNotContain(result.Token, File.ReadAllText(_settings.Path));
        Assert.Equal(stored, _pairing.Authenticate(result.Token));
        Assert.Null(_pairing.Authenticate("wrong"));
    }

    [Fact]
    public void Code_works_once()
    {
        var code = _pairing.StartCode();
        Assert.Equal(PairOutcome.Paired, _pairing.TryPair(code, "a").Outcome);
        Assert.Equal(PairOutcome.NotOpen, _pairing.TryPair(code, "b").Outcome);
    }

    [Fact]
    public void Code_expires()
    {
        var code = _pairing.StartCode();
        _time.Advance(Pairing.CodeLifetime);
        Assert.Equal(PairOutcome.NotOpen, _pairing.TryPair(code, "a").Outcome);
    }

    [Fact]
    public void Too_many_wrong_codes_close_the_window()
    {
        var code = _pairing.StartCode();
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < Pairing.MaxAttempts; i++)
            Assert.Equal(PairOutcome.WrongCode, _pairing.TryPair(wrong, "a").Outcome);
        Assert.Equal(PairOutcome.NotOpen, _pairing.TryPair(code, "a").Outcome);
    }

    [Fact]
    public void Revoked_device_is_refused()
    {
        var result = _pairing.TryPair(_pairing.StartCode(), "a");
        _pairing.Revoke(result.Device!.Id);
        Assert.Null(_pairing.Authenticate(result.Token));
    }

    [Fact]
    public void Settings_survive_a_restart_and_get_secrets()
    {
        _pairing.TryPair(_pairing.StartCode(), "a");
        var reloaded = new SettingsStore(_settings.Path);
        Assert.Single(reloaded.Current.Devices);
        Assert.Equal(_settings.Current.HookSecret, reloaded.Current.HookSecret);
        Assert.Equal(64, reloaded.Current.HookSecret.Length);
        Assert.Equal(32, reloaded.Current.SolCompat.Password.Length);
    }

    [Fact]
    public void Broken_settings_file_is_kept_aside()
    {
        File.WriteAllText(_settings.Path, "{ not json");
        File.Delete(_settings.Path + ".bak");
        var reloaded = new SettingsStore(_settings.Path);
        Assert.Empty(reloaded.Current.Devices);
        Assert.True(File.Exists(_settings.Path + ".broken"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0")]
    [InlineData("{ \"port\": 47880, ")]
    public void A_power_cut_during_a_save_keeps_pairings_and_secrets(string leftBehind)
    {
        var paired = _pairing.TryPair(_pairing.StartCode(), "Pocket Max");
        File.WriteAllText(_settings.Path, leftBehind);

        var reloaded = new SettingsStore(_settings.Path);
        Assert.Equal(paired.Device!.Id, Assert.Single(reloaded.Current.Devices).Id);
        Assert.Equal(_settings.Current.HookSecret, reloaded.Current.HookSecret);
        Assert.True(File.Exists(_settings.Path + ".broken"));
        // The good copy is in place again, so the next start doesn't depend on the backup.
        File.Delete(_settings.Path + ".bak");
        Assert.Single(new SettingsStore(_settings.Path).Current.Devices);
    }

    [Fact]
    public void Says_why_the_pairing_code_closed()
    {
        Assert.Equal(PairingWindow.Closed, _pairing.Window);
        var code = _pairing.StartCode();
        Assert.Equal(PairingWindow.Open, _pairing.Window);
        for (var i = 0; i < Pairing.MaxAttempts; i++) _pairing.TryPair(code == "000000" ? "111111" : "000000", null);
        Assert.Equal(PairingWindow.TooManyWrongCodes, _pairing.Window);

        _pairing.StartCode();
        _time.Advance(Pairing.CodeLifetime);
        Assert.Equal(PairingWindow.Expired, _pairing.Window);

        _pairing.TryPair(_pairing.StartCode(), null);
        Assert.Equal(PairingWindow.Closed, _pairing.Window);
    }
}

public class StreamTrackerTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));

    [Fact]
    public void Follows_start_pause_resume_stop()
    {
        var tracker = new StreamTracker(_time);
        var game = new StreamGame("UUID-1", "Hades");

        tracker.Apply(ApolloEvent.Start, game, "Pocket Max");
        var started = tracker.Snapshot;
        Assert.True(started.Active);
        Assert.Equal(game, started.Game);
        Assert.Equal(_time.GetUtcNow(), started.Since);

        _time.Advance(TimeSpan.FromMinutes(5));
        tracker.Apply(ApolloEvent.Pause, game, null);
        Assert.False(tracker.Snapshot.Active);
        Assert.Equal(game, tracker.Snapshot.Game);
        Assert.Equal(_time.GetUtcNow(), tracker.Snapshot.LastEndedAt);

        tracker.Apply(ApolloEvent.Resume, game, null);
        Assert.True(tracker.Snapshot.Active);
        Assert.Equal("Pocket Max", tracker.Snapshot.Client);

        tracker.Apply(ApolloEvent.Stop, game, null);
        Assert.False(tracker.Snapshot.Active);
        Assert.Null(tracker.Snapshot.Game);
        Assert.NotNull(tracker.Snapshot.LastEndedAt);
    }

    [Theory]
    [InlineData("start", true)]
    [InlineData("STOP", true)]
    [InlineData("explode", false)]
    [InlineData("7", false)]
    [InlineData(null, false)]
    public void Parses_event_names(string? value, bool ok) => Assert.Equal(ok, StreamTracker.TryParseEvent(value, out _));
}

public class IdleSleepPolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-15T10:00:00Z");
    private static readonly AutoSleepSettings On = new() { Enabled = true, IdleMinutes = 20 };

    private static StreamSnapshot EndedAgo(TimeSpan ago) => new(false, null, null, null, Now - ago);

    [Fact]
    public void Sleeps_when_stream_ended_and_nobody_touched_the_pc()
    {
        var result = IdleSleepPolicy.Evaluate(On, EndedAgo(TimeSpan.FromMinutes(20)), TimeSpan.FromMinutes(25), Now);
        Assert.Equal(IdleSleepDecision.Sleep, result.Decision);
    }

    [Fact]
    public void Warns_in_the_last_minute()
    {
        var result = IdleSleepPolicy.Evaluate(On, EndedAgo(TimeSpan.FromMinutes(19.5)), TimeSpan.FromMinutes(25), Now);
        Assert.Equal(IdleSleepDecision.Warn, result.Decision);
        Assert.Equal(Now + TimeSpan.FromSeconds(30), result.SleepAt);
    }

    [Fact]
    public void Local_input_after_the_stream_pushes_sleep_back()
    {
        var result = IdleSleepPolicy.Evaluate(On, EndedAgo(TimeSpan.FromMinutes(30)), TimeSpan.FromMinutes(5), Now);
        Assert.Equal(IdleSleepDecision.None, result.Decision);
        Assert.Equal(Now + TimeSpan.FromMinutes(15), result.SleepAt);
    }

    [Fact]
    public void Never_sleeps_without_a_stream_having_ended()
    {
        var never = new StreamSnapshot(false, null, null, null, null);
        Assert.Equal(IdleSleepDecision.None, IdleSleepPolicy.Evaluate(On, never, TimeSpan.FromHours(5), Now).Decision);
    }

    [Fact]
    public void Never_sleeps_while_streaming()
    {
        var active = new StreamSnapshot(true, null, null, Now, Now - TimeSpan.FromHours(1));
        Assert.Equal(IdleSleepDecision.None, IdleSleepPolicy.Evaluate(On, active, TimeSpan.FromHours(5), Now).Decision);
    }

    [Fact]
    public void Respects_disabled()
    {
        var off = On with { Enabled = false };
        Assert.Equal(IdleSleepDecision.None, IdleSleepPolicy.Evaluate(off, EndedAgo(TimeSpan.FromHours(1)), TimeSpan.FromHours(1), Now).Decision);
    }
}

public class ApolloWatchdogTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
    private static readonly ServerInfo Ok = new("PC", "7.1", "ID");

    private ApolloWatchdog PastGrace()
    {
        var watchdog = new ApolloWatchdog(_time);
        _time.Advance(ApolloWatchdog.Grace);
        return watchdog;
    }

    [Fact]
    public void Does_nothing_while_apollo_answers()
    {
        var watchdog = PastGrace();
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Running, Ok));
        Assert.Equal(WatchdogHealth.Ok, watchdog.Status.Health);
        Assert.True(watchdog.Status.ApolloReady);
    }

    [Fact]
    public void Restarts_after_three_failures()
    {
        var watchdog = PastGrace();
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Running, null));
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Running, null));
        Assert.Equal(WatchdogAction.RestartService, watchdog.Observe(true, ServiceState.Running, null));
        Assert.Equal(WatchdogHealth.Recovering, watchdog.Status.Health);
    }

    [Fact]
    public void Starts_a_stopped_service_at_once()
    {
        var watchdog = PastGrace();
        Assert.Equal(WatchdogAction.StartService, watchdog.Observe(true, ServiceState.Stopped, null));
    }

    [Fact]
    public void Waits_during_grace_after_start_and_after_resume()
    {
        var watchdog = new ApolloWatchdog(_time);
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Stopped, null));

        _time.Advance(ApolloWatchdog.Grace);
        watchdog.NoteResume();
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Stopped, null));
    }

    [Fact]
    public void Gives_up_after_three_attempts_an_hour()
    {
        var watchdog = PastGrace();
        for (var i = 0; i < ApolloWatchdog.MaxActionsPerHour; i++)
        {
            Assert.Equal(WatchdogAction.StartService, watchdog.Observe(true, ServiceState.Stopped, null));
            _time.Advance(ApolloWatchdog.Grace);
        }
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Stopped, null));
        Assert.Equal(WatchdogHealth.GaveUp, watchdog.Status.Health);

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(WatchdogAction.StartService, watchdog.Observe(true, ServiceState.Stopped, null));
    }

    [Fact]
    public void Leaves_a_missing_or_disabled_apollo_alone()
    {
        var watchdog = PastGrace();
        Assert.Equal(WatchdogAction.None, watchdog.Observe(true, ServiceState.Missing, null));
        Assert.Equal(WatchdogHealth.Missing, watchdog.Status.Health);
        Assert.Equal(WatchdogAction.None, watchdog.Observe(false, ServiceState.Stopped, null));
        Assert.Equal(WatchdogHealth.Disabled, watchdog.Status.Health);
    }
}

public class SettingsBackupTests
{
    [Fact]
    public void Export_then_restore_round_trips()
    {
        var dir = Directory.CreateTempSubdirectory();
        var store = new PocketHub.Pc.SettingsStore(Path.Combine(dir.FullName, "a.json"));
        store.Update(s => s with { Port = 47999, Update = new PocketHub.Pc.UpdateSettings { BridgeUrl = "http://10.0.0.2:8092", ReadToken = "t" } });
        var json = store.Export();

        var other = new PocketHub.Pc.SettingsStore(Path.Combine(dir.FullName, "b.json"));
        other.Restore(PocketHub.Pc.SettingsStore.ParseBackup(json));

        Assert.Equal(47999, other.Current.Port);
        Assert.Equal("http://10.0.0.2:8092", other.Current.Update.BridgeUrl);
        Assert.Equal(store.Current.HookSecret, other.Current.HookSecret);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    [InlineData("{\"schema\":99}")]
    [InlineData("{\"schema\":1,\"port\":0}")]
    public void Rejects_files_that_are_not_backups(string json) =>
        Assert.Throws<InvalidDataException>(() => PocketHub.Pc.SettingsStore.ParseBackup(json));
}

public class ApolloProblemTests
{
    [Theory]
    [InlineData(WatchdogHealth.Waiting, ServiceState.Running, "Apollo isn't answering yet", false)]
    [InlineData(WatchdogHealth.Waiting, ServiceState.Starting, "Apollo is starting", true)]
    [InlineData(WatchdogHealth.Waiting, ServiceState.Stopped, "Apollo is stopped", false)]
    [InlineData(WatchdogHealth.Disabled, ServiceState.Stopped, "Apollo is stopped", false)]
    [InlineData(WatchdogHealth.Disabled, ServiceState.Running, "Apollo isn't answering", false)]
    [InlineData(WatchdogHealth.Recovering, ServiceState.Starting, "Apollo is restarting", true)]
    [InlineData(WatchdogHealth.GaveUp, ServiceState.Running, "Apollo keeps failing", false)]
    [InlineData(WatchdogHealth.Missing, ServiceState.Missing, "Apollo isn't installed", false)]
    public void Says_what_is_wrong_with_apollo(WatchdogHealth health, ServiceState service, string headline, bool passing)
    {
        var problem = ApolloProblem.Of(new WatchdogStatus(health, false, null, service, null, 0));
        Assert.Equal((headline, passing), (problem.Headline, problem.Passing));
        // The tray adds its own name in front, and Windows cuts a tip at 63 characters.
        Assert.True(("PocketHub PC: " + problem.Headline).Length <= 63);
    }

    [Fact]
    public void Does_not_promise_a_restart_when_restarting_is_off()
    {
        foreach (var service in new[] { ServiceState.Stopped, ServiceState.Running, ServiceState.Other })
            Assert.DoesNotContain("PocketHub restarts it", ApolloProblem.Of(new WatchdogStatus(WatchdogHealth.Disabled, false, null, service, null, 0)).Detail);
    }
}
