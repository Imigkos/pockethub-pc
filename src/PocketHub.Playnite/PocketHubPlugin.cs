using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PocketHub.Pc;

namespace PocketHub.Playnite
{
    /// <summary>
    /// Tells PocketHub PC, on this computer, which games run, start and install, and sends it the library's playtime,
    /// genres and installed state. It never blocks Playnite: reports go out from a background timer, and when PocketHub PC
    /// isn't running they are simply dropped.
    /// </summary>
    public sealed class PocketHubPlugin : GenericPlugin
    {
        private static readonly ILogger Log = LogManager.GetLogger();
        private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(30);
        /// <summary>Playnite changes games in bursts (a library update, a metadata download): wait for a quiet moment.</summary>
        private static readonly TimeSpan LibraryQuiet = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan LaunchingAtMost = TimeSpan.FromMinutes(5);

        private readonly HttpClient _http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        private readonly string _session = Guid.NewGuid().ToString("N");
        private readonly object _gate = new object();
        private readonly Dictionary<Guid, PlayniteRunningGame> _running = new Dictionary<Guid, PlayniteRunningGame>();
        private readonly Dictionary<Guid, DateTime> _launching = new Dictionary<Guid, DateTime>();
        private readonly SemaphoreSlim _sending = new SemaphoreSlim(1, 1);
        private Timer? _timer;
        private int _libraryVersion;
        private bool _reached;

        public PocketHubPlugin(IPlayniteAPI api) : base(api)
        {
            Properties = new GenericPluginProperties { HasSettings = false };
        }

        public override Guid Id { get; } = Guid.Parse("7c1f0a52-6b0e-4d0b-9a35-2f7f6f1d9e47");

        private static string AddonVersion => typeof(PocketHubPlugin).Assembly.GetName().Version.ToString(2);

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            PlayniteApi.Database.Games.ItemUpdated += (_, __) => LibraryChanged();
            PlayniteApi.Database.Games.ItemCollectionChanged += (_, __) => LibraryChanged();
            _timer = new Timer(_ => _ = SendAsync(false), null, TimeSpan.Zero, Heartbeat);
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            _timer?.Dispose();
            _timer = null;
            // The one report worth a moment's wait; without it PocketHub notices the silence a minute and a half later.
            Task.Run(() => SendAsync(true)).Wait(TimeSpan.FromSeconds(1.5));
        }

        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            lock (_gate) _launching[args.Game.Id] = DateTime.UtcNow;
            SendSoon(TimeSpan.Zero);
        }

        public override void OnGameStartupCancelled(OnGameStartupCancelledEventArgs args)
        {
            lock (_gate) _launching.Remove(args.Game.Id);
            SendSoon(TimeSpan.Zero);
        }

        public override void OnGameStarted(OnGameStartedEventArgs args)
        {
            var game = args.Game;
            lock (_gate)
            {
                _launching.Remove(game.Id);
                _running[game.Id] = new PlayniteRunningGame
                {
                    Id = game.Id.ToString(),
                    Name = game.Name,
                    ProcessId = args.StartedProcessId,
                    InstallDirectory = InstallDirectory(game),
                    StartedAt = Utc(DateTime.UtcNow),
                };
            }
            SendSoon(TimeSpan.Zero);
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            lock (_gate)
            {
                _launching.Remove(args.Game.Id);
                _running.Remove(args.Game.Id);
            }
            SendSoon(TimeSpan.Zero);
        }

        public override void OnGameInstalled(OnGameInstalledEventArgs args) => LibraryChanged();

        public override void OnGameUninstalled(OnGameUninstalledEventArgs args) => LibraryChanged();

        public override void OnLibraryUpdated(OnLibraryUpdatedEventArgs args) => LibraryChanged();

        private void LibraryChanged()
        {
            Interlocked.Increment(ref _libraryVersion);
            SendSoon(LibraryQuiet);
        }

        /// <summary>Moves the next report forward; the heartbeat goes on from there.</summary>
        private void SendSoon(TimeSpan delay)
        {
            try
            {
                _timer?.Change(delay, Heartbeat);
            }
            catch (ObjectDisposedException)
            {
                // Playnite is closing.
            }
        }

        private async Task SendAsync(bool closing)
        {
            await _sending.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReadTarget() is not { } target) return;
                var stamp = $"{_session}-{Volatile.Read(ref _libraryVersion)}";
                var answer = await PostAsync(target, "activity", Activity(stamp, closing)).ConfigureAwait(false);
                if (!_reached) Log.Info("Reporting to PocketHub PC");
                _reached = true;
                if (closing || !Serialization.FromJson<PlayniteActivityReply>(answer).SendLibrary) return;
                await PostAsync(target, "library", Library(stamp)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // PocketHub PC isn't running, or is older than this add-on. Said once, not every 30 seconds.
                if (_reached) Log.Info($"PocketHub PC doesn't answer: {e.Message}");
                _reached = false;
            }
            finally
            {
                _sending.Release();
            }
        }

        private PlayniteActivity Activity(string stamp, bool closing)
        {
            var installing = PlayniteApi.Database.Games.Where(g => g.IsInstalling).Select(g => g.Id.ToString()).ToList();
            lock (_gate)
            {
                foreach (var old in _launching.Where(l => DateTime.UtcNow - l.Value > LaunchingAtMost).Select(l => l.Key).ToList())
                    _launching.Remove(old);
                return new PlayniteActivity
                {
                    AddonVersion = AddonVersion,
                    LibraryStamp = stamp,
                    Closing = closing,
                    Running = _running.Values.ToList(),
                    Launching = _launching.Keys.Select(id => id.ToString()).ToList(),
                    Installing = installing,
                };
            }
        }

        private PlayniteLibrary Library(string stamp) => new PlayniteLibrary
        {
            Stamp = stamp,
            Games = PlayniteApi.Database.Games.Select(g => new PlayniteLibraryGame
            {
                Id = g.Id.ToString(),
                Installed = g.IsInstalled,
                Playtime = (long)Math.Min(g.Playtime, long.MaxValue),
                PlayCount = (long)Math.Min(g.PlayCount, long.MaxValue),
                LastPlayed = g.LastActivity is { } played ? Utc(played) : null,
                Genres = g.Genres?.Select(genre => genre.Name).ToList(),
                Source = g.Source?.Name,
            }).ToList(),
        };

        private string? InstallDirectory(Game game)
        {
            try
            {
                return string.IsNullOrWhiteSpace(game.InstallDirectory) ? null : PlayniteApi.ExpandGameVariables(game, game.InstallDirectory);
            }
            catch (Exception)
            {
                return game.InstallDirectory;
            }
        }

        private static string Utc(DateTime time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        // ---------- PocketHub PC ----------

        /// <summary>The two values the add-on needs from PocketHub PC's settings file.</summary>
        private sealed class Target
        {
            public int Port { get; set; }
            public string? HookSecret { get; set; }
        }

        /// <summary>
        /// Where to report, from the settings PocketHub PC keeps for this Windows user; null when it was never run. Read
        /// each time, so a changed port or restored backup needs no Playnite restart.
        /// </summary>
        private static Target? ReadTarget()
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PocketHub", "PC", "settings.json");
            if (!File.Exists(file)) return null;
            var target = Serialization.FromJson<Target>(File.ReadAllText(file));
            return target is { Port: > 0 and < 65536, HookSecret.Length: > 0 } ? target : null;
        }

        private async Task<string> PostAsync(Target target, string route, object body)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{target.Port}/local/playnite/{route}"))
            {
                request.Headers.Add("X-PocketHub-Hook", target.HookSecret);
                request.Content = new StringContent(Serialization.ToJson(body), Encoding.UTF8, "application/json");
                using (var response = await _http.SendAsync(request).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
