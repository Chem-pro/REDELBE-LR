using System.Text.Json;
using System.Text.Json.Serialization;
using Kashira.Core.Doa6;
using Kashira.Core.Formats;
using Kashira.Core.Games;

namespace RedelbeLrSync;

public sealed record ModFileEntry(
    string FullPath,
    string RelativePath,
    string FileName,
    string ExtensionLower,
    uint? ExplicitHexId,
    uint? ComputedFileKtid);

public sealed class DiscoveredLayer2Mod
{
    public required string FolderPath { get; init; }
    public required string RelativeFolder { get; init; }
    public required string ModName { get; init; }
    public required string Slot { get; init; }
    public IReadOnlyList<string> TargetSlots { get; init; } = Array.Empty<string>();
    public required string ModType { get; init; }
    public required IReadOnlyList<ModFileEntry> Files { get; init; }
    public required IReadOnlyList<DokPatch> DokPatches { get; init; }
    public IReadOnlyDictionary<string, Dictionary<string, string>>? IniData { get; init; }
    public bool NeedsExtendedSupport { get; set; }
    public string ExtendedReason { get; set; } = "";
}

public static class Layer2Scanner
{
    private static readonly string[] Layer2Roots = { "REDELBE_LR/Layer2", "REDELBE/Layer2" };
    private static readonly string[] IniSlotSections = { "Costume", "Hair", "Face" };

    public static (List<DiscoveredLayer2Mod> Mods, RdbFile? RootRdb, RdbFile? SysRdb, Doa6SingletonSet? Singletons)
        Scan(string gameDir)
    {
        var mods = new List<DiscoveredLayer2Mod>();
        var seenResolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var relRoot in Layer2Roots)
        {
            var root = Path.Combine(gameDir, relRoot.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(root)) continue;
            var resolvedRoot = ResolveNormalizedPath(root);

            var candidateDirs = FindModFolders(resolvedRoot);
            foreach (var dir in candidateDirs)
            {
                var resolvedDir = ResolveNormalizedPath(dir);
                if (!IsPathInside(resolvedDir, resolvedRoot))
                    throw new InvalidOperationException($"Layer2 link leaves its root: {dir}");
                if (!seenResolved.Add(resolvedDir))
                    continue;

                var mod = LoadMod(resolvedRoot, resolvedDir);
                if (mod is not null)
                    mods.Add(mod);
            }
        }

        RdbFile? rootRdb = null;
        RdbFile? sysRdb = null;
        Doa6SingletonSet? singletons = null;

        var fdataDir = Path.Combine(gameDir, "fdata_package");
        var rootRdbPath = Path.Combine(fdataDir, "root.rdb");
        if (File.Exists(rootRdbPath))
        {
            rootRdb = RdbFile.Load(rootRdbPath);
            var sysRdbPath = Path.Combine(fdataDir, "system.rdb");
            if (File.Exists(sysRdbPath))
                sysRdb = RdbFile.Load(sysRdbPath);

            singletons = TryLoadSingletons(CreateWorkspace(gameDir))
                         ?? TryLoadSingletons(CreateLiveOnlyWorkspace(fdataDir));
        }

        foreach (var mod in mods)
            EvaluateExtendedNeeds(mod, rootRdb, sysRdb, singletons);

        return (mods, rootRdb, sysRdb, singletons);
    }

    private static List<string> FindModFolders(string root)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (FindFileCaseInsensitive(cur, "mod.ini") is not null)
            {
                result.Add(cur);
            }
            foreach (var sub in Directory.EnumerateDirectories(cur).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Reverse())
            {
                stack.Push(sub);
            }
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static DiscoveredLayer2Mod? LoadMod(string root, string folder)
    {
        var iniPath = FindFileCaseInsensitive(folder, "mod.ini");
        if (iniPath is null) return null;

        var ini = ParseIni(iniPath);
        string? rawName = GetIniValue(ini, "General", "name");
        string name = string.IsNullOrWhiteSpace(rawName)
            ? Path.GetFileName(folder)
            : rawName.Trim().Trim('"', '\'');
        string modType = (GetIniValue(ini, "General", "type") ?? "costume").Trim().Trim('"', '\'');
        var orderedSections = GetOrderedSlotSections(modType);
        string slot = "";
        foreach (var sec in orderedSections)
        {
            var v = GetIniValue(ini, sec, "slot");
            if (!string.IsNullOrWhiteSpace(v))
            {
                slot = v.Trim().Trim('"', '\'').ToUpperInvariant();
                break;
            }
        }

        var files = new List<ModFileEntry>();
        var dokPatches = new List<DokPatch>();
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var resolved = ResolveNormalizedPath(path);
            if (!IsPathInside(resolved, folder))
                throw new InvalidOperationException($"Layer2 asset link leaves its folder: {path}");

            var fileName = Path.GetFileName(path);
            if (fileName.Equals("mod.ini", StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = Path.GetRelativePath(folder, path);
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (DokPatch.IsPatchFile(fileName))
            {
                var parsed = DokPatch.TryParse(File.ReadAllText(path), rel);
                if (parsed is not null)
                    dokPatches.Add(parsed);
                files.Add(new ModFileEntry(path, rel, fileName, ".dokpatch.json", null, null));
                continue;
            }

            uint? hexId = null;
            uint? computed = null;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (stem.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && stem.Length == 10 &&
                uint.TryParse(stem.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out uint parsedHex))
            {
                hexId = parsedHex;
                computed = parsedHex;
            }
            else if (KatanaHash.TryResolveFileKtid(fileName, out uint h, out _, out bool isNamed))
            {
                computed = h;
                if (!isNamed)
                    hexId = h;
            }

            files.Add(new ModFileEntry(path, rel, fileName, ext, hexId, computed));
        }

        var targetSlots = CollectTargetSlots(ini, modType, orderedSections, dokPatches, files);

        return new DiscoveredLayer2Mod
        {
            FolderPath = folder,
            RelativeFolder = Path.GetRelativePath(root, folder),
            ModName = name,
            Slot = slot,
            TargetSlots = targetSlots,
            ModType = modType,
            Files = files,
            DokPatches = dokPatches,
            IniData = ini,
        };
    }

    private static void EvaluateExtendedNeeds(
        DiscoveredLayer2Mod mod,
        RdbFile? rootRdb,
        RdbFile? sysRdb,
        Doa6SingletonSet? singletons)
    {
        var reasons = new List<string>();
        if (mod.DokPatches.Count > 0)
            reasons.Add($"dokpatch({mod.DokPatches.Count})");

        if (mod.IniData is not null)
        {
            foreach (var sec in new[] { "Face", "Hair" })
            {
                if (mod.ModType.Equals(sec, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (mod.IniData.TryGetValue(sec, out var secDict) && secDict.Count > 0)
                {
                    bool hasWork = secDict.TryGetValue("work", out var w) && !string.IsNullOrWhiteSpace(w);
                    if (hasWork)
                        reasons.Add($"ini_{sec.ToLowerInvariant()}_override");
                }
            }
        }

        foreach (var f in mod.Files)
        {
            string normExt = System.IO.Path.GetExtension(Kashira.Core.Formats.KatanaHash.NormalizeRawDbFileName(f.FileName)).ToLowerInvariant();
            if (f.ExtensionLower is ".ktid" or ".oid" or ".swg" or ".rigbin" || normExt is ".swg" or ".rigbin" or ".mud")
            {
                reasons.Add($"companion({f.FileName})");
                continue;
            }

            if (f.ExtensionLower == ".g1t" && rootRdb is not null)
            {
                uint? fk = f.ComputedFileKtid;
                bool inRdb = fk.HasValue && (rootRdb.Find(fk.Value) is not null || sysRdb?.Find(fk.Value) is not null);
                if (!inRdb && f.ExplicitHexId.HasValue)
                {
                    reasons.Add($"unregistered_g1t({f.FileName})");
                }
            }

            if (f.ExtensionLower == ".mtl" && singletons is not null)
            {
                try
                {
                    string stem = Path.GetFileNameWithoutExtension(f.FileName);
                    string targetSlot = TryParseSlotName(stem, out string parsedMtlSlot)
                        ? parsedMtlSlot
                        : mod.Slot;
                    if (string.IsNullOrEmpty(targetSlot))
                        continue;

                    uint cosOid = singletons.CostumeOid(targetSlot);
                    var info = singletons.ResolveMaterial(cosOid);
                    var mtl = MtlFile.Parse(File.ReadAllBytes(f.FullPath));
                    if (mtl.NumNames != info.NameArr.Length ||
                        !mtl.NameHashes().SequenceEqual(info.NameArr))
                    {
                        reasons.Add($"mtl_materials({mtl.NumNames} vs {info.NameArr.Length})");
                    }
                }
                catch
                {
                    // Slot unknown or parse error — don't break scan.
                }
            }
        }

        if (reasons.Count > 0)
        {
            mod.NeedsExtendedSupport = true;
            mod.ExtendedReason = string.Join(", ", reasons.Distinct().Take(5));
        }
    }

    public static GameWorkspace CreateWorkspace(string gameDir) =>
        new(new GameInstall
        {
            Id = "doa6lr",
            DisplayName = "DOA6LR",
            InstallPath = gameDir,
            Databases = new[] { "root", "system" },
            Supported = true,
        });

    private static GameWorkspace CreateLiveOnlyWorkspace(string fdataDir) =>
        new(new GameInstall
        {
            Id = "doa6lr",
            DisplayName = "DOA6LR",
            InstallPath = fdataDir,
            PackageDir = ".",
            Databases = new[] { "root", "system" },
            Supported = true,
        });

    private static Doa6SingletonSet? TryLoadSingletons(GameWorkspace ws)
    {
        try
        {
            using var ex = AssetExtractor.Open(ws);
            return Doa6SingletonSet.Load(ex);
        }
        catch
        {
            return null;
        }
    }

    public static string? FindFileCaseInsensitive(string dir, string targetName)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            if (Path.GetFileName(f).Equals(targetName, StringComparison.OrdinalIgnoreCase))
                return f;
        }
        return null;
    }

    public static string ResolveNormalizedPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            var info = Directory.Exists(full) ? new DirectoryInfo(full) : (FileSystemInfo)new FileInfo(full);
            var target = info.ResolveLinkTarget(true);
            if (target is not null)
                full = Path.GetFullPath(target.FullName);
        }
        catch
        {
            // Keep GetFullPath fallback.
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool IsPathInside(string candidate, string root)
    {
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var c = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return c.Equals(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
               || c.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    public static Dictionary<string, Dictionary<string, string>> ParseIni(string path)
    {
        var data = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (!data.ContainsKey(section))
                    data[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (!data.TryGetValue(section, out var secDict))
            {
                secDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                data[section] = secDict;
            }
            secDict[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return data;
    }

    public static string? GetIniValue(Dictionary<string, Dictionary<string, string>> ini, string section, string key) =>
        ini.TryGetValue(section, out var sec) && sec.TryGetValue(key, out var val) ? val : null;

    private static string[] GetOrderedSlotSections(string modType) =>
        modType.ToLowerInvariant() switch
        {
            "hair" => new[] { "Hair", "Costume", "Face" },
            "face" => new[] { "Face", "Costume", "Hair" },
            _ => IniSlotSections,
        };

    private static IReadOnlyList<string> CollectTargetSlots(
        Dictionary<string, Dictionary<string, string>> ini,
        string modType,
        string[] orderedSections,
        List<DokPatch> dokPatches,
        List<ModFileEntry> files)
    {
        var slots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSlot(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string norm = raw.Trim().Trim('"', '\'').ToUpperInvariant();
            if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                slots.Add(norm);
        }

        foreach (var sec in orderedSections)
        {
            if (!ini.TryGetValue(sec, out var secDict))
                continue;
            bool isSecondaryWorkOverride =
                !modType.Equals(sec, StringComparison.OrdinalIgnoreCase) &&
                secDict.TryGetValue("work", out var w) &&
                !string.IsNullOrWhiteSpace(w);
            if (isSecondaryWorkOverride)
                continue;
            if (secDict.TryGetValue("slot", out var secSlot))
                AddSlot(secSlot);
        }

        foreach (var dp in dokPatches)
            AddSlot(dp.SlotName);

        foreach (var f in files)
        {
            if (f.ExtensionLower is ".g1m" or ".grp" or ".mtl" or ".oidex")
            {
                string stem = Path.GetFileNameWithoutExtension(f.FileName);
                if (TryParseSlotName(stem, out string parsedSlot))
                    AddSlot(parsedSlot);
            }
        }

        return slots;
    }

    public static bool TryParseSlotName(string stem, out string slotName)
    {
        slotName = "";
        if (string.IsNullOrWhiteSpace(stem)) return false;
        string trimmed = stem.Trim();
        var parts = trimmed.Split('_');
        if (parts.Length != 3) return false;

        if (parts[0].Length is < 2 or > 6) return false;
        foreach (char ch in parts[0])
        {
            if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
                return false;
        }

        string kind = parts[1].ToUpperInvariant();
        if (kind is not ("COS" or "HAIR" or "FACE"))
            return false;

        if (parts[2].Length != 3) return false;
        foreach (char ch in parts[2])
        {
            if (ch < '0' || ch > '9')
                return false;
        }

        slotName = $"{parts[0].ToUpperInvariant()}_{kind}_{parts[2]}";
        return true;
    }
}
