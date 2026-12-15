using System.Text.Json;
using System.Text.Json.Nodes;

namespace PocketHub.Pc;

/// <summary>
/// Adds the PocketHub hook to Apollo's sunshine.conf as global prep and state commands, so Apollo tells
/// the tray app when a stream starts, pauses, resumes and stops. Other commands in those lists are kept.
/// </summary>
public static class ApolloHooks
{
    public const string HookArgument = "--apollo-hook";
    private const string PrepKey = "global_prep_cmd";
    private const string StateKey = "global_state_cmd";

    public static string Command(string exePath, ApolloEvent ev) =>
        $"\"{exePath}\" {HookArgument} {ev.ToString().ToLowerInvariant()}";

    /// <summary>True when both lists already hold this exact hook.</summary>
    public static bool IsInstalled(string config, string exePath)
    {
        var values = Read(config);
        return Contains(values.GetValueOrDefault(PrepKey), Command(exePath, ApolloEvent.Start), Command(exePath, ApolloEvent.Stop))
            && Contains(values.GetValueOrDefault(StateKey), Command(exePath, ApolloEvent.Resume), Command(exePath, ApolloEvent.Pause));
    }

    /// <summary>Returns the config with the hook added (or updated to a new exe path). Throws if a list isn't valid JSON.</summary>
    public static string Install(string config, string exePath)
    {
        var values = Read(config);
        var prep = WithHook(values.GetValueOrDefault(PrepKey), Command(exePath, ApolloEvent.Start), Command(exePath, ApolloEvent.Stop));
        var state = WithHook(values.GetValueOrDefault(StateKey), Command(exePath, ApolloEvent.Resume), Command(exePath, ApolloEvent.Pause));
        return SetValues(config, new() { [PrepKey] = prep, [StateKey] = state });
    }

    /// <summary>Returns the config without any PocketHub hook.</summary>
    public static string Uninstall(string config)
    {
        var values = Read(config);
        var changes = new Dictionary<string, string>();
        foreach (var key in new[] { PrepKey, StateKey })
            if (values.TryGetValue(key, out var value))
                changes[key] = Serialize(Parse(value).Where(n => !IsOurs(n)));
        return SetValues(config, changes);
    }

    /// <summary>Reads key = value lines the way Apollo does: the first occurrence of a key wins.</summary>
    internal static Dictionary<string, string> Read(string config)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in config.Split('\n'))
        {
            if (TrySplit(raw.TrimEnd('\r'), out var key, out var value)) values.TryAdd(key, value);
        }
        return values;
    }

    private static bool TrySplit(string line, out string key, out string value)
    {
        key = value = "";
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith('#')) return false;
        var eq = line.IndexOf('=');
        if (eq <= 0) return false;
        key = line[..eq].Trim();
        value = line[(eq + 1)..].Trim();
        return key.Length > 0;
    }

    private static string SetValues(string config, Dictionary<string, string> changes)
    {
        var newline = config.Contains("\r\n") ? "\r\n" : "\n";
        var lines = config.Length == 0 ? new List<string>() : config.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var done = new HashSet<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (TrySplit(lines[i], out var key, out _) && changes.TryGetValue(key, out var value) && done.Add(key))
                lines[i] = $"{key} = {value}";
        }
        // Keep a trailing newline at the end of the file, then append keys that weren't there.
        var trailing = lines.Count > 0 && lines[^1].Length == 0;
        if (trailing) lines.RemoveAt(lines.Count - 1);
        foreach (var (key, value) in changes)
            if (!done.Contains(key)) lines.Add($"{key} = {value}");
        return string.Join(newline, lines) + newline;
    }

    private static string WithHook(string? existing, string doCommand, string undoCommand)
    {
        var kept = Parse(existing).Where(n => !IsOurs(n)).ToList();
        kept.Add(new JsonObject { ["do"] = doCommand, ["undo"] = undoCommand, ["elevated"] = false });
        return Serialize(kept);
    }

    private static bool Contains(string? existing, string doCommand, string undoCommand) =>
        Parse(existing).Any(n => n is JsonObject o
            && (string?)o["do"] == doCommand
            && (string?)o["undo"] == undoCommand);

    private static bool IsOurs(JsonNode? node) =>
        node is JsonObject o && new[] { (string?)o["do"], (string?)o["undo"] }.Any(c => c?.Contains(HookArgument) == true);

    private static List<JsonNode?> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var array = JsonNode.Parse(value) as JsonArray
            ?? throw new FormatException("Expected a JSON list of commands.");
        return array.Select(n => n?.DeepClone()).ToList();
    }

    private static string Serialize(IEnumerable<JsonNode?> nodes) =>
        new JsonArray(nodes.ToArray()).ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}
