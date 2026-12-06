using System.Text.Json;

namespace Kashira.Core.Games;

/// <summary>
/// Persists last-browsed folder paths across sessions in %AppData%\Kashira\browse_history.json
/// so file/folder pickers in Kashira and KashiraEditor reopen where the user left off.
/// </summary>
public static class BrowseHistory
{
    public static string ConfigPath => Path.Combine(GameLibrary.ConfigDir, "browse_history.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string? Get(string key, string? fallback = null)
    {
        var map = Load();
        if (map.TryGetValue(key, out var saved) && ResolveExistingDir(saved) is { } ok1)
            return ok1;
        if (map.TryGetValue("default", out var def) && ResolveExistingDir(def) is { } ok2)
            return ok2;
        return ResolveExistingDir(fallback);
    }

    public static void Remember(string key, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string? dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        var map = Load();
        map[key] = dir;
        map["default"] = dir;
        Save(map);
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ConfigPath));
            return raw is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void Save(Dictionary<string, string> map)
    {
        try
        {
            Directory.CreateDirectory(GameLibrary.ConfigDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(map, Options));
        }
        catch { /* non-critical */ }
    }

    private static string? ResolveExistingDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string? cur = File.Exists(path) ? Path.GetDirectoryName(path) : path;
        while (!string.IsNullOrWhiteSpace(cur))
        {
            if (Directory.Exists(cur)) return cur;
            string? parent = Path.GetDirectoryName(cur);
            if (string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
            cur = parent;
        }
        return null;
    }
}
