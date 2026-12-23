using System.Reflection;
using Microsoft.Win32;

namespace PocketHub.Pc.Windows;

/// <summary>Finds Playnite on this PC and gives it the add-on this program carries.</summary>
internal static class PlayniteSetup
{
    private const string Prefix = "PocketHub.Playnite.";

    /// <summary>Playnite's extensions folder, or null when Playnite isn't installed for this Windows user.</summary>
    public static string? ExtensionsFolder()
    {
        // Playnite registers its playnite:// links each time it runs, installed or portable.
        using var key = Registry.ClassesRoot.OpenSubKey(@"Playnite\shell\open\command");
        var program = PlayniteAddon.ProgramFolder(key?.GetValue(null) as string);
        return program is not null && Directory.Exists(program)
            ? PlayniteAddon.ExtensionsFolder(program, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
            : null;
    }

    /// <summary>The version of the add-on in this program.</summary>
    public static string? CarriedVersion { get; } =
        Files().TryGetValue(PlayniteAddon.Manifest, out var manifest) ? PlayniteAddon.VersionOf(System.Text.Encoding.UTF8.GetString(manifest)) : null;

    public static Dictionary<string, byte[]> Files()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var files = new Dictionary<string, byte[]>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files[name[Prefix.Length..]] = copy.ToArray();
        }
        return files;
    }
}
