using System.Text.RegularExpressions;

namespace PocketHub.Pc;

/// <summary>Puts the PocketHub add-on into Playnite's Extensions folder, where Playnite loads it the next time it starts.</summary>
public static class PlayniteAddon
{
    public const string FolderName = "PocketHub_PC";
    public const string Manifest = "extension.yaml";

    /// <summary>
    /// Playnite's extensions folder. An installed Playnite keeps its data in %APPDATA%\Playnite; a portable one, which
    /// has no uninstaller, next to the program.
    /// </summary>
    public static string ExtensionsFolder(string programFolder, string appData) =>
        Path.Combine(File.Exists(Path.Combine(programFolder, "unins000.exe")) ? Path.Combine(appData, "Playnite") : programFolder, "Extensions");

    /// <summary>The program in the command Windows runs for playnite:// links, or null when it isn't Playnite's.</summary>
    public static string? ProgramFolder(string? linkCommand)
    {
        var match = Regex.Match(linkCommand ?? "", @"^\s*(?:""(?<exe>[^""]+\.exe)""|(?<exe>.+?\.exe))", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var exe = match.Groups["exe"].Value;
        var cut = exe.LastIndexOfAny(['\\', '/']);
        return cut > 0 && exe[(cut + 1)..].StartsWith("Playnite", StringComparison.OrdinalIgnoreCase) ? exe[..cut] : null;
    }

    /// <summary>The version in an extension.yaml, or null.</summary>
    public static string? VersionOf(string manifest) =>
        Regex.Match(manifest, @"^Version:\s*['""]?([0-9.]+)", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The version of the add-on in [extensionsFolder], or null when it isn't there.</summary>
    public static string? InstalledVersion(string extensionsFolder)
    {
        try
        {
            var file = Path.Combine(extensionsFolder, FolderName, Manifest);
            return File.Exists(file) ? VersionOf(File.ReadAllText(file)) ?? "0" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the add-on's files. A running Playnite holds the old program file open: it can't be overwritten then, but
    /// it can be renamed, so the old one is moved aside and removed the next time.
    /// </summary>
    public static void Install(string extensionsFolder, IReadOnlyDictionary<string, byte[]> files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(extensionsFolder, FolderName)).FullName;
        foreach (var old in Directory.GetFiles(folder, "*.old"))
        {
            try
            {
                File.Delete(old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Still in use by the Playnite that is open now.
            }
        }
        // The manifest goes last: its version says the rest is in place.
        foreach (var (name, bytes) in files.OrderBy(f => f.Key == Manifest))
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) File.Move(path, $"{path}.{Guid.NewGuid():N}.old");
            File.WriteAllBytes(path, bytes);
        }
    }
}
