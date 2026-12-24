using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc;

public enum LaunchPhase
{
    /// <summary>Apollo started the app; PocketHub waits for the game's window.</summary>
    Starting,
    /// <summary>The game's window is up (or the wait ran out): the stream can open.</summary>
    Ready,
    Failed,
}

/// <summary>What the stream shows of the running game, so the handheld knows when to lift its loading screen.</summary>
public enum GameScreen
{
    /// <summary>No game is running, or it is Desktop.</summary>
    None,
    /// <summary>The game was started, but the screen still shows Windows, a launcher or a splash window.</summary>
    Starting,
    /// <summary>The game fills the screen, or it is time to show whatever is there. Stays until another game starts.</summary>
    Ready,
}

/// <summary>The last launch the handheld asked for. Status shows it for a couple of minutes.</summary>
public sealed record LaunchState(LaunchPhase State, string Uuid, string? Name, string? Message, DateTimeOffset Since);

public enum LaunchOutcome { Started, AlreadyRunning, OtherGameRunning, NotAvailable, SignInNeeded, ApolloLoginMissing, ApolloLoginRejected, ApolloRefused, ApolloUnreachable }

public sealed record LaunchResult(LaunchOutcome Outcome, string? Message = null, StreamGame? Running = null);

public enum KillOutcome { Killed, ClosedByApollo, NothingRunning, Failed }

public sealed record KillResult(KillOutcome Outcome, GameProcess? Process, bool ApolloClosed, string? Message = null);

/// <summary>
/// One-tap launch and force close. Launch asks Apollo itself to start the app, at the handheld's stream size on a
/// virtual display, so the stream that follows resumes the running game instead of starting it. While a game runs,
/// a quick check remembers its process, which is the one force close ends: the one Playnite reports when its add-on is
/// installed, else the process that owns the foreground window.
/// </summary>
public sealed class GameControl : BackgroundService
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(2);
    /// <summary>The check runs this often while a game is starting, so the handheld's loading screen lifts promptly.</summary>
    public static readonly TimeSpan StartingTickInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>A window covering this much of its monitor counts as the game on screen.</summary>
    public const double FullCoverage = 0.9;
    /// <summary>How long the game must fill the screen first: some games flash a window before switching display mode.</summary>
    public static readonly TimeSpan FullFor = TimeSpan.FromMilliseconds(1500);
    /// <summary>A smaller window that stays this long is shown too: a windowed game, or a launcher that wants an answer.</summary>
    public static readonly TimeSpan WindowedFor = TimeSpan.FromSeconds(10);
    /// <summary>How long a launch waits for the game's window before saying the stream can open anyway.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
    /// <summary>How long status keeps showing a finished launch.</summary>
    public static readonly TimeSpan ShowFinishedFor = TimeSpan.FromMinutes(2);
    /// <summary>A game process must have started after its game did, give or take this much.</summary>
    public static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Never a game: Windows' shell and system windows, launchers and stores, Apollo, Playnite and PocketHub itself.
    /// Lower case, without ".exe".
    /// </summary>
    public static readonly IReadOnlySet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "csrss", "winlogon", "logonui", "lockapp", "sihost", "ctfmon", "conhost", "taskmgr",
        "applicationframehost", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp",
        "textinputhost", "systemsettings", "werfault", "cmd", "powershell", "pwsh", "windowsterminal", "openconsole",
        "sunshine", "apollo", "sunshinesvc", "pockethubpc", "playnite.desktopapp", "playnite.fullscreenapp",
        "steam", "steamwebhelper", "epicgameslauncher", "epicwebhelper", "galaxyclient", "eadesktop", "eabackgroundservice",
        "origin", "battle.net", "upc", "ubisoftconnect", "uplaywebcore", "rockstarlauncher", "xboxpcapp", "gamebar",
        "nvidia overlay", "nvcontainer", "radeonsoftware", "discord", "obs64",
    };

    private readonly StreamTracker _stream;
    private readonly IApolloControl? _apollo;
    private readonly IGameProcesses? _processes;
    private readonly PlayniteStore? _playnite;
    private readonly AppLibrary? _library;
    private readonly TimeProvider _time;
    private readonly ILogger<GameControl> _log;
    private readonly object _gate = new();
    private LaunchState? _launch;
    private GameProcess? _game;
    private bool _ended;
    private GameScreen _screen;
    /// <summary>The game <see cref="_screen"/> is about, and since when it has had a window and filled the screen.</summary>
    private (string Key, DateTimeOffset Since)? _screenOf;
    private DateTimeOffset? _windowSince;
    private DateTimeOffset? _fullSince;

    public GameControl(StreamTracker stream, TimeProvider time, ILogger<GameControl> log, IApolloControl? apollo = null, IGameProcesses? processes = null,
        PlayniteStore? playnite = null, AppLibrary? library = null, bool signedIn = true)
    {
        SignedIn = signedIn;
        _stream = stream;
        _time = time;
        _log = log;
        _apollo = apollo;
        _processes = processes;
        _playnite = playnite;
        _library = library;
    }

    /// <summary>False while the PC is still at the Windows sign-in screen after a boot. Apollo can't start games there.</summary>
    public bool SignedIn { get; }

    public bool CanLaunch => _apollo is not null;

    /// <summary>The launch status shows: the current one, or one that finished in the last couple of minutes.</summary>
    public LaunchState? Launch
    {
        get
        {
            lock (_gate)
            {
                if (_launch is { State: not LaunchPhase.Starting } done && _time.GetUtcNow() - done.Since > ShowFinishedFor) _launch = null;
                return _launch;
            }
        }
    }

    /// <summary>The process force close would end, or null when none is known.</summary>
    public GameProcess? GameProcess
    {
        get { lock (_gate) return _game; }
    }

    /// <summary>
    /// True when Playnite saw the game stop that Apollo still calls running. Apollo's apps only start Playnite's link, so
    /// Apollo doesn't notice when the game itself is quit.
    /// </summary>
    public bool GameEnded
    {
        get
        {
            var stream = _stream.Snapshot;
            if (stream.Game is not { } game || IsDesktop(game) || PlayniteId(game) is not { } id) return false;
            if (_playnite!.StoppedAt(id) is not { } stopped || stopped < (stream.GameSince ?? DateTimeOffset.MaxValue)) return false;
            // A launcher can hand over to the real game and exit: while a game process lives, the game isn't over.
            return GameProcess is null && _time.GetUtcNow() - stopped >= StartSlack;
        }
    }

    /// <summary>Raised when <see cref="GameEnded"/> changed.</summary>
    public event Action? GameEndedChanged;

    /// <summary>Whether the running game is on screen yet.</summary>
    public GameScreen Screen
    {
        get
        {
            var key = ScreenKey(_stream.Snapshot);
            // A game that started since the last check has nothing on screen yet.
            lock (_gate) return key is null ? GameScreen.None : key == _screenOf ? _screen : GameScreen.Starting;
        }
    }

    /// <summary>Raised when a running game appeared on screen.</summary>
    public event Action? GameShown;

    private (string, DateTimeOffset)? ScreenKey(StreamSnapshot stream) =>
        stream.Game is { } game && !IsDesktop(game) && !GameEnded ? (game.Uuid ?? game.Name, stream.GameSince ?? DateTimeOffset.MinValue) : null;

    /// <summary>Follows the game onto the screen. True when it just got there.</summary>
    private bool TrackScreen(StreamSnapshot stream, bool windowUp, bool full, DateTimeOffset now)
    {
        var key = ScreenKey(stream);
        lock (_gate)
        {
            if (key != _screenOf)
            {
                _screenOf = key;
                _screen = key is null ? GameScreen.None : GameScreen.Starting;
                _windowSince = _fullSince = null;
            }
            if (_screen != GameScreen.Starting) return false;
            _windowSince = windowUp ? _windowSince ?? now : null;
            _fullSince = windowUp && full ? _fullSince ?? now : null;
            var shown = now - _fullSince >= FullFor || now - _windowSince >= WindowedFor || now - key!.Value.Item2 >= ReadyTimeout;
            if (shown) _screen = GameScreen.Ready;
            return shown;
        }
    }

    private string? PlayniteId(StreamGame? game) =>
        _playnite is null || game?.Uuid is not { } uuid ? null : _library?.Find(uuid)?.PlayniteId ?? uuid;

    public bool IsResponding(GameProcess process)
    {
        try
        {
            return _processes?.IsResponding(process) ?? true;
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "Could not ask whether {Name} responds", process.Name);
            return true;
        }
    }

    public async Task<LaunchResult> LaunchAsync(string uuid, LaunchDisplay? display, bool replace, CancellationToken cancellationToken)
    {
        if (!SignedIn) return new(LaunchOutcome.SignInNeeded, "The PC is at the Windows sign-in screen. Stream the Desktop and sign in first.");
        if (_apollo is null) return new(LaunchOutcome.NotAvailable, "This PC can't start games.");
        var running = _stream.Snapshot.Game;
        // The game was quit but Apollo still holds its app: resuming that would stream a PC without the game.
        if (running is not null && GameEnded) replace = true;
        else if (running is not null && string.Equals(running.Uuid, uuid, StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _launch = new LaunchState(LaunchPhase.Ready, uuid, running.Name, "Already running", _time.GetUtcNow());
            return new(LaunchOutcome.AlreadyRunning, Running: running);
        }
        if (running is not null)
        {
            if (!replace) return new(LaunchOutcome.OtherGameRunning, $"{running.Name} is running on the PC.", running);
            var closed = await _apollo.CloseAsync(cancellationToken);
            if (!closed.Ok) return Failed(uuid, closed);
        }

        lock (_gate) _launch = new LaunchState(LaunchPhase.Starting, uuid, null, null, _time.GetUtcNow());
        _log.LogInformation("Starting app {Uuid} for the handheld ({Mode})", uuid, display?.Query() ?? "Apollo's default mode");
        var result = await _apollo.LaunchAsync(uuid, display, cancellationToken);
        if (!result.Ok) return Failed(uuid, result);
        return new(LaunchOutcome.Started);
    }

    private LaunchResult Failed(string uuid, ApolloCallResult result)
    {
        _log.LogWarning("Launch of {Uuid} failed: {Outcome} {Message}", uuid, result.Outcome, result.Message);
        lock (_gate) _launch = new LaunchState(LaunchPhase.Failed, uuid, null, result.Message, _time.GetUtcNow());
        var outcome = result.Outcome switch
        {
            ApolloCallOutcome.NoLogin => LaunchOutcome.ApolloLoginMissing,
            ApolloCallOutcome.LoginRejected => LaunchOutcome.ApolloLoginRejected,
            ApolloCallOutcome.Unreachable => LaunchOutcome.ApolloUnreachable,
            _ => LaunchOutcome.ApolloRefused,
        };
        return new(outcome, result.Message);
    }

    /// <summary>
    /// Ends the game: the remembered game process and its children, then tells Apollo to close the app so its
    /// state is clean for the next launch. Either part alone counts.
    /// </summary>
    public async Task<KillResult> KillAsync(CancellationToken cancellationToken)
    {
        Tick();
        var game = GameProcess;
        var reported = _stream.Snapshot.Game;
        if (game is null && reported is null) return new(KillOutcome.NothingRunning, null, false, "Nothing is running on the PC.");

        var killed = false;
        string? problem = null;
        if (game is not null && _processes is not null)
        {
            try
            {
                killed = _processes.Kill(game);
                if (!killed) problem = $"Windows didn't let PocketHub end {game.Name}.";
            }
            catch (Exception e)
            {
                problem = $"Windows didn't let PocketHub end {game.Name}.";
                _log.LogWarning(e, "Could not end {Name} ({Pid})", game.Name, game.Pid);
            }
            _log.LogInformation("Force close {Name} ({Pid}): {Killed}", game.Name, game.Pid, killed);
        }

        var apolloClosed = false;
        if (reported is not null && _apollo is not null)
        {
            var closed = await _apollo.CloseAsync(cancellationToken);
            apolloClosed = closed.Ok;
            if (!closed.Ok) _log.LogInformation("Apollo close after force close: {Message}", closed.Message);
        }
        if (killed)
        {
            lock (_gate) _game = null;
            return new(KillOutcome.Killed, game, apolloClosed);
        }
        if (apolloClosed) return new(KillOutcome.ClosedByApollo, game, true, problem);
        return new(KillOutcome.Failed, game, false, problem ?? "PocketHub couldn't find the game's window. Save Apollo's web login so it can close the game through Apollo.");
    }

    /// <summary>One quick check: remember the game's process, and move a launch on once its window shows.</summary>
    public void Tick()
    {
        var now = _time.GetUtcNow();
        var stream = _stream.Snapshot;
        LaunchState? launch;
        lock (_gate) launch = _launch;
        var starting = launch is { State: LaunchPhase.Starting };
        var game = stream.Game is { } g && !IsDesktop(g) ? g : null;

        // Playnite knows the game's process and folder, so the foreground window only fills in what Playnite can't say.
        var reported = _playnite?.RunningGame(PlayniteId(stream.Game ?? (launch is null ? null : new StreamGame(launch.Uuid, ""))));
        GameProcess? seen = null;
        var windowUp = false;
        var full = false;
        if ((game is not null || starting) && _processes is not null)
        {
            var since = stream.GameSince ?? launch?.Since;
            try
            {
                var front = _processes.Foreground();
                if (front is not null && since is not null && IsGameCandidate(front, since.Value))
                {
                    windowUp = true;
                    full = _processes.ForegroundCoverage() >= FullCoverage;
                    seen = Pick(reported, front);
                }
                else if (reported is not null) seen = Pick(reported, null);
            }
            catch (Exception e)
            {
                _log.LogDebug(e, "Could not read the foreground window");
            }
        }

        lock (_gate)
        {
            if (game is null && !starting) _game = null;
            else if (seen is not null) _game = seen;
            else if (_game is not null && !SafeAlive(_game)) _game = null;

            if (_launch is { State: LaunchPhase.Starting } current)
            {
                var name = current.Name ?? (game is not null && string.Equals(game.Uuid, current.Uuid, StringComparison.OrdinalIgnoreCase) ? game.Name : null);
                if (windowUp && _game is not null && _game.StartedAt >= current.Since - StartSlack)
                    _launch = current with { State = LaunchPhase.Ready, Name = name, Since = now };
                else if (now - current.Since >= ReadyTimeout)
                    _launch = current with { State = LaunchPhase.Ready, Name = name, Message = "The game's window didn't show yet", Since = now };
                else if (name != current.Name)
                    _launch = current with { Name = name };
            }
        }

        if (TrackScreen(stream, windowUp, full, now)) GameShown?.Invoke();

        var ended = GameEnded;
        if (ended == _ended) return;
        _ended = ended;
        GameEndedChanged?.Invoke();
    }

    /// <summary>
    /// The game's process, best first: a window from the game's own folder, the process chosen before if it is from there,
    /// the process Playnite saw start, then the foreground window.
    /// </summary>
    private GameProcess? Pick(PlayniteGame? reported, GameProcess? front)
    {
        if (reported is null) return front;
        if (front is not null && IsInside(front.Path, reported.InstallDirectory)) return front;
        var current = GameProcess;
        if (current is not null && IsInside(current.Path, reported.InstallDirectory) && SafeAlive(current)) return current;
        if (reported.Process is { } process && SafeAlive(process)) return process;
        return front;
    }

    private static bool IsInside(string? path, string? folder) =>
        path is not null && folder?.TrimEnd('\\', '/') is { Length: > 3 } root
        && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    private bool SafeAlive(GameProcess process)
    {
        try
        {
            return _processes!.IsAlive(process);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsDesktop(StreamGame game) => string.Equals(game.Name, "Desktop", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether [process] can be the game: not a known non-game, not part of Windows, and started after the game did.
    /// A window that was open before the game started (a browser, a chat app) is never chosen.
    /// </summary>
    public static bool IsGameCandidate(GameProcess process, DateTimeOffset gameSince)
    {
        if (process.Pid == Environment.ProcessId || process.Pid <= 4) return false;
        var name = process.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process.Name[..^4] : process.Name;
        if (NotGames.Contains(name)) return false;
        if (process.Path is { } path && IsWindowsPath(path)) return false;
        return process.StartedAt >= gameSince - StartSlack;
    }

    private static bool IsWindowsPath(string path)
    {
        var windows = Environment.GetEnvironmentVariable("SystemRoot") ?? Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows";
        return path.StartsWith(windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    Tick();
                }
                catch (Exception e)
                {
                    _log.LogError(e, "Game check failed");
                }
                var interval = Screen == GameScreen.Starting || Launch is { State: LaunchPhase.Starting } ? StartingTickInterval : TickInterval;
                if (timer.Period != interval) timer.Period = interval;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
