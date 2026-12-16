using System.ComponentModel;
using System.Runtime.InteropServices;
using Kashira.Core.Doa6;

namespace RedelbeLrSync;

public static class ShadowWorkspace
{
    private static readonly HashSet<string> SkipRootRedelbeEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "sets",
        "bridge_staging",
        "bridge_state.json",
        "bridge_sources.json",
        "bridge_last_error.txt",
        "active_package.txt",
        "extended_bridge_state.json",
        "loader.log",
        "kashira_prepare.log",
    };

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public static void HardLinkOrCopy(string src, string dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        if (File.Exists(dst)) File.Delete(dst);
        if (!CreateHardLinkW(dst, src, IntPtr.Zero))
            File.Copy(src, dst, overwrite: true);
    }

    public static void CopyOrLinkTree(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.EnumerateFiles(srcDir))
        {
            var name = Path.GetFileName(file);
            HardLinkOrCopy(file, Path.Combine(dstDir, name));
        }
        foreach (var sub in Directory.EnumerateDirectories(srcDir))
        {
            var name = Path.GetFileName(sub);
            CopyOrLinkTree(sub, Path.Combine(dstDir, name));
        }
    }

    public static string Create(
        string gameDir,
        string baseSyncExeDir,
        IReadOnlyList<DiscoveredLayer2Mod> mods,
        Doa6SingletonSet? liveSingletons,
        LiveFdataReader? liveReader)
    {
        var workRoot = Path.Combine(gameDir, "REDELBE_LR", $"_ext_sync_work_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workRoot);

        try
        {
            // 1. Top-level game files required by REDELBE_LR_Sync_Base
            var doaExe = Path.Combine(gameDir, "DOA6LR.exe");
            HardLinkOrCopy(doaExe, Path.Combine(workRoot, "DOA6LR.exe"));

            var kashiraExe = Path.Combine(gameDir, "Kashira-win-x64.exe");
            if (File.Exists(kashiraExe))
                HardLinkOrCopy(kashiraExe, Path.Combine(workRoot, "Kashira-win-x64.exe"));

            // 2. fdata_package (hardlink huge .fdata containers, copy mutable .rdb/.rdx cleanly)
            var srcFdata = Path.Combine(gameDir, "fdata_package");
            var dstFdata = Path.Combine(workRoot, "fdata_package");
            Directory.CreateDirectory(dstFdata);
            foreach (var f in Directory.EnumerateFiles(srcFdata))
            {
                var name = Path.GetFileName(f);
                var dst = Path.Combine(dstFdata, name);
                if (name.EndsWith(".fdata", StringComparison.OrdinalIgnoreCase))
                    HardLinkOrCopy(f, dst);
                else
                    File.Copy(f, dst, overwrite: true);
            }

            // 3. _Kashira (if present — profiles, Mods, KashiraProjects)
            var srcKashira = Path.Combine(gameDir, "_Kashira");
            if (Directory.Exists(srcKashira))
            {
                var dstKashira = Path.Combine(workRoot, "_Kashira");
                Directory.CreateDirectory(dstKashira);
                foreach (var f in Directory.EnumerateFiles(srcKashira))
                    File.Copy(f, Path.Combine(dstKashira, Path.GetFileName(f)), overwrite: true);
                foreach (var subName in new[] { "Mods", "KashiraProjects" })
                {
                    var subSrc = Path.Combine(srcKashira, subName);
                    if (Directory.Exists(subSrc))
                        CopyOrLinkTree(subSrc, Path.Combine(dstKashira, subName));
                }
            }

            // 4. REDELBE_LR tree (skip sets/, Layer2/, transient state files & work dirs)
            var srcRedelbe = Path.Combine(gameDir, "REDELBE_LR");
            var dstRedelbe = Path.Combine(workRoot, "REDELBE_LR");
            Directory.CreateDirectory(dstRedelbe);

            foreach (var f in Directory.EnumerateFiles(srcRedelbe))
            {
                var name = Path.GetFileName(f);
                if (SkipRootRedelbeEntries.Contains(name)) continue;
                File.Copy(f, Path.Combine(dstRedelbe, name), overwrite: true);
            }

            foreach (var d in Directory.EnumerateDirectories(srcRedelbe))
            {
                var name = Path.GetFileName(d);
                if (SkipRootRedelbeEntries.Contains(name) ||
                    name.StartsWith("_ext_sync_work", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Layer2", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyOrLinkTree(d, Path.Combine(dstRedelbe, name));
            }

            // Copy bridge_tools if located alongside the sync executable
            var exeBridgeTools = Path.Combine(baseSyncExeDir, "bridge_tools");
            var dstBridgeTools = Path.Combine(dstRedelbe, "bridge_tools");
            if (Directory.Exists(exeBridgeTools) && !Directory.Exists(dstBridgeTools))
                CopyOrLinkTree(exeBridgeTools, dstBridgeTools);

            // 5. Mirror Layer2 mods (stage placeholder for extended mods so private isolation prepares cleanly)
            var layer2Roots = new[]
            {
                (Src: Layer2Scanner.ResolveNormalizedPath(Path.Combine(gameDir, "REDELBE_LR", "Layer2")),
                 Dst: Path.Combine(dstRedelbe, "Layer2")),
                (Src: Directory.Exists(Path.Combine(gameDir, "REDELBE", "Layer2"))
                     ? Layer2Scanner.ResolveNormalizedPath(Path.Combine(gameDir, "REDELBE", "Layer2"))
                     : "",
                 Dst: Path.Combine(workRoot, "REDELBE", "Layer2")),
            };

            foreach (var (srcRoot, dstRoot) in layer2Roots)
            {
                if (string.IsNullOrEmpty(srcRoot) || !Directory.Exists(srcRoot)) continue;
                Directory.CreateDirectory(dstRoot);
                // Copy loose root README etc.
                foreach (var f in Directory.EnumerateFiles(srcRoot))
                    HardLinkOrCopy(f, Path.Combine(dstRoot, Path.GetFileName(f)));
            }

            foreach (var mod in mods)
            {
                bool fromPrimary = Layer2Scanner.IsPathInside(mod.FolderPath, layer2Roots[0].Src);
                string dstBase = fromPrimary ? layer2Roots[0].Dst : layer2Roots[1].Dst;
                string dstModDir = Path.Combine(dstBase, mod.RelativeFolder);

                if (!mod.NeedsExtendedSupport)
                {
                    CopyOrLinkTree(mod.FolderPath, dstModDir);
                    continue;
                }

                Directory.CreateDirectory(dstModDir);
                var iniSrc = Layer2Scanner.FindFileCaseInsensitive(mod.FolderPath, "mod.ini");
                if (iniSrc is not null)
                    File.Copy(iniSrc, Path.Combine(dstModDir, "mod.ini"), overwrite: true);

                // Provide clean <SLOT>.g1m files so REDELBE_LR_Sync_Base allocates isolated [PrivateModel] slots cleanly.
                var targetSlots = mod.TargetSlots.Count > 0
                    ? mod.TargetSlots
                    : (!string.IsNullOrEmpty(mod.Slot) ? new[] { mod.Slot } : Array.Empty<string>());

                if (targetSlots.Count > 0 && liveSingletons is not null && liveReader is not null)
                {
                    foreach (var targetSlot in targetSlots)
                    {
                        bool stagedClean = false;
                        try
                        {
                            uint cosOid = liveSingletons.CostumeOid(targetSlot);
                            uint g1mFk = liveSingletons.ResolveAssets(cosOid).G1m;
                            byte[]? g1mBytes = liveReader.Extract(g1mFk);
                            if (g1mBytes is { Length: > 0 })
                            {
                                var charDir = Path.Combine(dstModDir, "Character");
                                Directory.CreateDirectory(charDir);
                                File.WriteAllBytes(Path.Combine(charDir, $"{targetSlot}.g1m"), g1mBytes);
                                stagedClean = true;
                            }
                        }
                        catch
                        {
                            // Slot non-standard or missing from scndb; fall back per-slot below.
                        }

                        if (!stagedClean)
                            StageSafeSubsetForSlot(mod, targetSlot, dstModDir);
                    }
                }
                else
                {
                    StageSafeSubset(mod, dstModDir);
                }

                // When an extended mod uses legacy named Material/*.g1t (e.g. _kids*) without DokPatch/.ktid
                // (for instance a mod only needing .swg or [Face] work), stage named Material/*.g1t so
                // REDELBE_LR_Sync_Base binds legacy texture donors natively.
                bool hasDokOrKtid = mod.DokPatches.Count > 0 ||
                                    mod.Files.Any(f => f.ExtensionLower.Equals(".ktid", StringComparison.OrdinalIgnoreCase));
                if (!hasDokOrKtid)
                {
                    foreach (var f in mod.Files)
                    {
                        if (f.ExtensionLower == ".g1t" && !f.ExplicitHexId.HasValue && IsInMaterialDir(f.RelativePath))
                            HardLinkOrCopy(f.FullPath, Path.Combine(dstModDir, f.RelativePath));
                    }
                }
            }

            return workRoot;
        }
        catch
        {
            TryDeleteDirectory(workRoot);
            throw;
        }
    }

    private static void StageSafeSubset(DiscoveredLayer2Mod mod, string dstModDir)
    {
        foreach (var f in mod.Files)
        {
            if (f.ExtensionLower is ".g1m" or ".grp" or ".oidex")
                HardLinkOrCopy(f.FullPath, Path.Combine(dstModDir, f.RelativePath));
        }
    }

    private static void StageSafeSubsetForSlot(DiscoveredLayer2Mod mod, string slotName, string dstModDir)
    {
        bool anyMatched = false;
        foreach (var f in mod.Files)
        {
            if (f.ExtensionLower is not (".g1m" or ".grp" or ".oidex"))
                continue;
            string stem = Path.GetFileNameWithoutExtension(f.FileName);
            if (stem.Equals(slotName, StringComparison.OrdinalIgnoreCase))
            {
                HardLinkOrCopy(f.FullPath, Path.Combine(dstModDir, f.RelativePath));
                anyMatched = true;
            }
        }

        if (!anyMatched && mod.TargetSlots.Count <= 1)
            StageSafeSubset(mod, dstModDir);
    }

    private static bool IsInMaterialDir(string relativePath) =>
        relativePath.Contains($"Material{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Contains("Material/", StringComparison.OrdinalIgnoreCase);

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            // Clear read-only attributes just in case
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
