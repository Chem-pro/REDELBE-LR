using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedelbeLrSync;

public static class Program
{
    private const string ExtendedVersion = "redelbe-lr-sync-ext-v4";
    private const string EmbeddedBaseResourceName = "REDELBE_LR_Sync_Base.exe";
    private const string EmbeddedBaseSha256 = "E27E09161A038B750960C26FEC678121446D2EC2E1A752866974C09B427AC239";
    private const string ObsoleteNov25BaseSha256 = "61EE42B8E37315419918A9AC1E497A61B605BE6025EEA65EAEB8BD8787C72D00";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Main(string[] args)
    {
        if (args.Length >= 2 && string.Equals(args[0], "sync", StringComparison.OrdinalIgnoreCase))
        {
            var gameDir = Path.GetFullPath(args[1].Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return RunSync(gameDir);
        }

        if (args.Length >= 2 && string.Equals(args[0], "verify", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var summary = RedelbeSetVerifier.Verify(args[1]);
                Console.WriteLine(RedelbeSetVerifier.ToJson(summary).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Verification failed: {ex.Message}");
                return 1;
            }
        }

        string? fallbackGameDir = null;
        if (args.Length >= 2 && Directory.Exists(args[1]))
            fallbackGameDir = args[1];

        var baseExe = ResolveBaseExe(fallbackGameDir);
        if (baseExe is null)
        {
            Console.Error.WriteLine("REDELBE_LR_Sync_Base.exe not found.");
            return 1;
        }
        return ForwardProcess(baseExe, args);
    }

    public static int RunSync(string gameDir)
    {
        var redelbeDir = Path.Combine(gameDir, "REDELBE_LR");
        var errorPath = Path.Combine(redelbeDir, "bridge_last_error.txt");

        try
        {
            if (!File.Exists(Path.Combine(gameDir, "DOA6LR.exe")))
                throw new FileNotFoundException($"DOA6LR.exe missing from selected folder: {gameDir}");

            var baseExe = ResolveBaseExe(gameDir)
                          ?? throw new FileNotFoundException("REDELBE_LR_Sync_Base.exe not found next to REDELBE_LR_Sync.exe or game folder.");

            Directory.CreateDirectory(redelbeDir);
            CleanupStaleWorkDirs(redelbeDir);

            var (mods, _, _, singletons) = Layer2Scanner.Scan(gameDir);
            var extendedMods = mods.Where(m => m.NeedsExtendedSupport).ToList();
            var extStatePath = Path.Combine(redelbeDir, "extended_bridge_state.json");
            var baseStatePath = Path.Combine(redelbeDir, "bridge_state.json");

            if (extendedMods.Count == 0)
            {
                if (File.Exists(extStatePath))
                {
                    File.Delete(extStatePath);
                    if (File.Exists(baseStatePath)) File.Delete(baseStatePath);
                }
                return ForwardProcess(baseExe, new[] { "sync", gameDir });
            }

            string extFp = ComputeExtendedFingerprint(gameDir, mods);
            if (TryVerifyUpToDate(gameDir, baseExe, redelbeDir, extStatePath, baseStatePath, extFp, out var unchangedJson))
            {
                if (File.Exists(errorPath)) File.WriteAllText(errorPath, string.Empty);
                Console.WriteLine(unchangedJson);
                return 0;
            }

            using var liveReader = LiveFdataReader.Open(gameDir)
                                   ?? throw new InvalidDataException("fdata_package indexes could not be opened.");

            foreach (var m in extendedMods)
                Console.WriteLine($"Extended Layer2 support: {m.ModName} ({m.Slot}) [{m.ExtendedReason}]");

            string baseExeDir = Path.GetDirectoryName(baseExe)!;
            string shadowRoot = ShadowWorkspace.Create(gameDir, baseExeDir, mods, singletons, liveReader);
            try
            {
                var baseRes = RunCaptured(baseExe, new[] { "sync", shadowRoot });
                if (!string.IsNullOrWhiteSpace(baseRes.Stdout))
                    Console.Write(baseRes.Stdout);
                if (!string.IsNullOrWhiteSpace(baseRes.Stderr))
                    Console.Error.Write(baseRes.Stderr);

                if (baseRes.ExitCode != 0)
                {
                    var shadowErr = Path.Combine(shadowRoot, "REDELBE_LR", "bridge_last_error.txt");
                    string msg = File.Exists(shadowErr)
                        ? File.ReadAllText(shadowErr)
                        : (!string.IsNullOrWhiteSpace(baseRes.Stderr) ? baseRes.Stderr : "Base synchronizer failed.");
                    File.WriteAllText(errorPath, msg, Utf8NoBom);
                    return baseRes.ExitCode;
                }

                var shadowRedelbe = Path.Combine(shadowRoot, "REDELBE_LR");
                var activeRel = File.ReadAllText(Path.Combine(shadowRedelbe, "active_package.txt")).Trim();
                var shadowSetDir = Path.Combine(shadowRedelbe, activeRel.Replace('/', Path.DirectorySeparatorChar));

                RedelbeSetEditor.ApplyExtendedMods(gameDir, shadowSetDir, mods, liveReader);

                var verifySummary = RedelbeSetVerifier.Verify(shadowSetDir);
                var verifyJson = RedelbeSetVerifier.ToJson(verifySummary);

                // Promote set directory and state files into game/REDELBE_LR
                var targetSetDir = Path.Combine(redelbeDir, activeRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(targetSetDir)!);
                if (Directory.Exists(targetSetDir))
                    ShadowWorkspace.TryDeleteDirectory(targetSetDir);
                Directory.Move(shadowSetDir, targetSetDir);

                foreach (var copyFile in new[] { "bridge_sources.json", "kashira_prepare.log" })
                {
                    var sf = Path.Combine(shadowRedelbe, copyFile);
                    if (File.Exists(sf))
                        File.Copy(sf, Path.Combine(redelbeDir, copyFile), overwrite: true);
                }

                var stateObj = JsonNode.Parse(File.ReadAllText(Path.Combine(shadowRedelbe, "bridge_state.json")))!.AsObject();
                stateObj["verification"] = verifyJson.DeepClone();
                File.WriteAllText(
                    baseStatePath,
                    stateObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    Utf8NoBom);

                File.WriteAllText(Path.Combine(redelbeDir, "active_package.txt"), activeRel + Environment.NewLine, Utf8NoBom);

                var extState = new JsonObject
                {
                    ["version"] = ExtendedVersion,
                    ["fingerprint"] = extFp,
                    ["generation"] = activeRel,
                    ["extended_mods"] = extendedMods.Count,
                };
                File.WriteAllText(extStatePath, extState.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
                File.WriteAllText(errorPath, string.Empty, Utf8NoBom);

                var summary = new JsonObject
                {
                    ["status"] = "synchronized",
                    ["generation"] = activeRel,
                    ["extended_mods"] = extendedMods.Count,
                    ["verified_mods"] = verifyJson["verified_mods"]?.DeepClone(),
                    ["verified_mod_assets"] = verifyJson["verified_mod_assets"]?.DeepClone(),
                    ["verified_vanilla_assets"] = verifyJson["verified_vanilla_assets"]?.DeepClone(),
                    ["default"] = verifyJson["default"]?.DeepClone(),
                };
                Console.WriteLine(summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            finally
            {
                ShadowWorkspace.TryDeleteDirectory(shadowRoot);
            }
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(redelbeDir);
                File.WriteAllText(errorPath, $"REDELBE extended sync failed: {ex.Message}", Utf8NoBom);
            }
            catch
            {
                // ignore logging error
            }
            Console.Error.WriteLine($"REDELBE extended sync failed: {ex.Message}");
            return 1;
        }
    }

    private static bool TryVerifyUpToDate(
        string gameDir,
        string baseExe,
        string redelbeDir,
        string extStatePath,
        string baseStatePath,
        string extFp,
        out string unchangedJson)
    {
        unchangedJson = "";
        var activeFile = Path.Combine(redelbeDir, "active_package.txt");
        if (!File.Exists(extStatePath) || !File.Exists(baseStatePath) || !File.Exists(activeFile))
            return false;

        try
        {
            var extNode = JsonNode.Parse(File.ReadAllText(extStatePath))!.AsObject();
            if (!string.Equals(extNode["fingerprint"]?.GetValue<string>(), extFp, StringComparison.Ordinal))
                return false;

            string activeGen = File.ReadAllText(activeFile).Trim();
            var baseNode = JsonNode.Parse(File.ReadAllText(baseStatePath))!.AsObject();
            if (!string.Equals(baseNode["generation"]?.GetValue<string>(), activeGen, StringComparison.Ordinal))
                return false;

            var setDir = Path.Combine(redelbeDir, activeGen.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(Path.Combine(setDir, "manifest.json")))
                return false;

            var verifySummary = RedelbeSetVerifier.Verify(setDir);
            var verifyObj = RedelbeSetVerifier.ToJson(verifySummary);
            var result = new JsonObject
            {
                ["status"] = "unchanged",
                ["generation"] = activeGen,
                ["verified_mods"] = verifyObj["verified_mods"]?.DeepClone(),
                ["verified_mod_assets"] = verifyObj["verified_mod_assets"]?.DeepClone(),
                ["verified_vanilla_assets"] = verifyObj["verified_vanilla_assets"]?.DeepClone(),
                ["default"] = verifyObj["default"]?.DeepClone(),
            };
            unchangedJson = result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeExtendedFingerprint(string gameDir, IReadOnlyList<DiscoveredLayer2Mod> mods)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void AddStr(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            sha.AppendData(BitConverter.GetBytes(b.Length));
            sha.AppendData(b);
        }
        void AddFile(string label, string path)
        {
            AddStr(label);
            if (!File.Exists(path)) { AddStr("<missing>"); return; }
            var fi = new FileInfo(path);
            AddStr(fi.Length.ToString());
            sha.AppendData(SHA256.HashData(File.ReadAllBytes(path)));
        }

        AddStr(ExtendedVersion);
        foreach (var part in new[] { "root.rdb", "root.rdx", "system.rdb", "system.rdx" })
            AddFile($"fdata/{part}", Path.Combine(gameDir, "fdata_package", part));

        AddFile("kashira/profiles", Path.Combine(gameDir, "_Kashira", "profiles.json"));
        var modsDir = Path.Combine(gameDir, "_Kashira", "Mods");
        if (Directory.Exists(modsDir))
        {
            foreach (var kt in Directory.EnumerateFiles(modsDir, "*.ktmod").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var fi = new FileInfo(kt);
                AddStr($"ktmod/{Path.GetFileName(kt)}/{fi.Length}/{fi.LastWriteTimeUtc.Ticks}");
            }
        }

        foreach (var cfg in new[] { "bridge.json" })
            AddFile($"redelbe/{cfg}", Path.Combine(gameDir, "REDELBE_LR", cfg));

        var hairDir = Path.Combine(gameDir, "REDELBE_LR", "HairColorSupport");
        foreach (var hc in new[] { "hair_colors.tsv", "records.json", "cache.json" })
            AddFile($"hair/{hc}", Path.Combine(hairDir, hc));

        foreach (var m in mods)
        {
            AddStr($"mod/{m.RelativeFolder}/{m.Slot}/{m.ModName}/{m.NeedsExtendedSupport}");
            var ini = Layer2Scanner.FindFileCaseInsensitive(m.FolderPath, "mod.ini");
            if (ini is not null) AddFile("mod.ini", ini);
            foreach (var f in m.Files)
                AddFile($"asset/{f.RelativePath}", f.FullPath);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static string? ResolveBaseExe(string? gameDir)
    {
        var besideExe = Path.Combine(AppContext.BaseDirectory, "REDELBE_LR_Sync_Base.exe");
        if (IsUsableExternalBaseExe(besideExe)) return besideExe;
        if (!string.IsNullOrEmpty(gameDir))
        {
            var inGame = Path.Combine(gameDir, "REDELBE_LR_Sync_Base.exe");
            if (IsUsableExternalBaseExe(inGame)) return inGame;
        }
        return ExtractEmbeddedBaseExe();
    }

    private static bool IsUsableExternalBaseExe(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            string sha = ComputeFileSha256(path);
            return !sha.Equals(ObsoleteNov25BaseSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? ExtractEmbeddedBaseExe()
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        using var resourceStream = asm.GetManifestResourceStream(EmbeddedBaseResourceName);
        if (resourceStream is null)
            return null;

        var candidateDirs = new List<string>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidateDirs.Add(Path.Combine(localAppData, "REDELBE_LR_Sync_Extended", "base_e27e0916"));
        candidateDirs.Add(Path.Combine(Path.GetTempPath(), "REDELBE_LR_Sync_Extended", "base_e27e0916"));

        foreach (string dir in candidateDirs)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string targetPath = Path.Combine(dir, "REDELBE_LR_Sync_Base.exe");
                if (File.Exists(targetPath) &&
                    ComputeFileSha256(targetPath).Equals(EmbeddedBaseSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return targetPath;
                }

                string tmpPath = Path.Combine(dir, $"REDELBE_LR_Sync_Base.{Guid.NewGuid():N}.tmp");
                try
                {
                    resourceStream.Position = 0;
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        resourceStream.CopyTo(fs);
                    }

                    string sha = ComputeFileSha256(tmpPath);
                    if (!sha.Equals(EmbeddedBaseSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(tmpPath);
                        return null;
                    }

                    try
                    {
                        File.Move(tmpPath, targetPath, overwrite: true);
                        return targetPath;
                    }
                    catch (IOException) when (File.Exists(targetPath) &&
                        ComputeFileSha256(targetPath).Equals(EmbeddedBaseSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(tmpPath);
                        return targetPath;
                    }
                }
                catch
                {
                    TryDeleteFile(tmpPath);
                    throw;
                }
            }
            catch
            {
                // Try fallback cache directory if LocalAppData is not writable.
            }
        }

        return null;
    }

    private static string ComputeFileSha256(string path)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static void CleanupStaleWorkDirs(string redelbeDir)
    {
        if (!Directory.Exists(redelbeDir)) return;
        foreach (var dir in Directory.EnumerateDirectories(redelbeDir, "_ext_sync_work_*"))
            ShadowWorkspace.TryDeleteDirectory(dir);
    }

    private static int ForwardProcess(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        proc.WaitForExit();
        return proc.ExitCode;
    }

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    private static ProcessResult RunCaptured(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        Task.WaitAll(outTask, errTask);
        return new ProcessResult(proc.ExitCode, outTask.Result, errTask.Result);
    }
}
