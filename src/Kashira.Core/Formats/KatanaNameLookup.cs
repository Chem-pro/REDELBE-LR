using System.Collections.Concurrent;
using System.Globalization;

namespace Kashira.Core.Formats;

/// <summary>
/// Lazy read-only lookup from FileKtid -> known human-readable asset filename (e.g. DOA6LR.csv).
/// Searches common deployment paths next to Kashira / KashiraEditor / KissakiViewer without failing if absent.
/// </summary>
public static class KatanaNameLookup
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<uint, string>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> CustomCsvPaths =
        new(StringComparer.OrdinalIgnoreCase);

    public static void RegisterCsvPath(string targetGame, string csvPath)
    {
        if (string.IsNullOrWhiteSpace(targetGame) || string.IsNullOrWhiteSpace(csvPath)) return;
        string key = targetGame.Trim().ToUpperInvariant();
        CustomCsvPaths[key] = csvPath;
        Cache.TryRemove(key, out _);
    }

    public static string? Resolve(uint fileKtid, string? targetGame = "DOA6LR")
    {
        if (fileKtid == 0) return null;
        var map = GetMap(targetGame);
        return map.TryGetValue(fileKtid, out var name) ? name : null;
    }

    public static int Count(string? targetGame = "DOA6LR") => GetMap(targetGame).Count;

    private static IReadOnlyDictionary<uint, string> GetMap(string? targetGame)
    {
        string key = string.IsNullOrWhiteSpace(targetGame)
            ? "DOA6LR"
            : targetGame.Trim().ToUpperInvariant();
        return Cache.GetOrAdd(key, LoadMapForTarget);
    }

    private static IReadOnlyDictionary<uint, string> LoadMapForTarget(string targetKey)
    {
        string? csvPath = FindCsvPath(targetKey);
        if (csvPath is null || !File.Exists(csvPath))
            return new Dictionary<uint, string>();

        var map = new Dictionary<uint, string>(140_000);
        try
        {
            using var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.Length < 4) continue;
                int comma = line.IndexOf(',');
                if (comma <= 0 || comma + 1 >= line.Length) continue;

                ReadOnlySpan<char> hexSpan = line.AsSpan(0, comma).Trim();
                if (hexSpan.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    hexSpan = hexSpan[2..];

                if (!uint.TryParse(hexSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint ktid))
                    continue;

                string name = line[(comma + 1)..].Trim();
                if (name.Length > 0 && !map.ContainsKey(ktid))
                    map[ktid] = name;
            }
        }
        catch
        {
            return new Dictionary<uint, string>();
        }
        return map;
    }

    private static string? FindCsvPath(string targetKey)
    {
        if (CustomCsvPaths.TryGetValue(targetKey, out var custom) && File.Exists(custom))
            return custom;

        string fileName = $"{targetKey}.csv";
        string lowerTarget = targetKey.ToLowerInvariant();
        string baseDir = AppContext.BaseDirectory;

        string[] directCandidates =
        [
            Path.Combine(baseDir, "res", "dict_rdb_names", fileName),
            Path.Combine(baseDir, "res", lowerTarget, fileName),
            Path.Combine(baseDir, "KissakiViewer", "res", "dict_rdb_names", fileName),
            Path.Combine(baseDir, "FileList", fileName),
        ];

        foreach (string c in directCandidates)
            if (File.Exists(c)) return c;

        DirectoryInfo? dir = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            string[] walked =
            [
                Path.Combine(dir.FullName, "KissakiViewer", "res", "dict_rdb_names", fileName),
                Path.Combine(dir.FullName, "Kissaki-main", "KissakiViewerApp", "res", "dict_rdb_names", fileName),
                Path.Combine(dir.FullName, "SourceCode", "Update00", "Kissaki-main", "KissakiViewerApp", "res", "dict_rdb_names", fileName),
                Path.Combine(dir.FullName, "FileList", fileName),
                Path.Combine(dir.FullName, "res", "dict_rdb_names", fileName),
            ];
            foreach (string c in walked)
                if (File.Exists(c)) return c;
        }
        return null;
    }
}
