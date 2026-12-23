#nullable enable
using System.Collections.Generic;

namespace PocketHub.Pc
{
    // What the Playnite add-on sends to PocketHub PC on this computer. This file is compiled into both, so the names
    // always match; the add-on runs on .NET Framework, so keep it to plain classes. Times are ISO 8601 in UTC.

    /// <summary>
    /// POST /local/playnite/activity: what Playnite is doing right now. Sent on every change and every 30 seconds, always
    /// complete, so a missed one or a restart of either side fixes itself with the next.
    /// </summary>
    public sealed class PlayniteActivity
    {
        public string? AddonVersion { get; set; }
        /// <summary>Changes whenever the add-on's library does; PocketHub asks for the library when it holds another one.</summary>
        public string? LibraryStamp { get; set; }
        /// <summary>Playnite is shutting down; no more reports follow.</summary>
        public bool Closing { get; set; }
        public List<PlayniteRunningGame>? Running { get; set; }
        /// <summary>Playnite ids of the games being started.</summary>
        public List<string>? Launching { get; set; }
        /// <summary>Playnite ids of the games being installed.</summary>
        public List<string>? Installing { get; set; }
    }

    public sealed class PlayniteRunningGame
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        /// <summary>The process Playnite saw start, or 0 when it doesn't know one.</summary>
        public int ProcessId { get; set; }
        public string? InstallDirectory { get; set; }
        public string? StartedAt { get; set; }
    }

    /// <summary>The answer to an activity report.</summary>
    public sealed class PlayniteActivityReply
    {
        public bool SendLibrary { get; set; }
    }

    /// <summary>POST /local/playnite/library: every game in Playnite's library.</summary>
    public sealed class PlayniteLibrary
    {
        public string? Stamp { get; set; }
        public List<PlayniteLibraryGame>? Games { get; set; }
    }

    public sealed class PlayniteLibraryGame
    {
        public string? Id { get; set; }
        public bool Installed { get; set; }
        /// <summary>Seconds played, on this PC's screen or streamed: Playnite counts both.</summary>
        public long Playtime { get; set; }
        public long PlayCount { get; set; }
        public string? LastPlayed { get; set; }
        public List<string>? Genres { get; set; }
        /// <summary>The store or library it comes from, such as "Steam".</summary>
        public string? Source { get; set; }
    }
}
