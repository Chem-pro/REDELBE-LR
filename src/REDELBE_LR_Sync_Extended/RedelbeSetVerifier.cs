using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kashira.Core.Formats;

namespace RedelbeLrSync;

public static class RedelbeSetVerifier
{
    public sealed record VerificationSummary(
        int VerifiedMods,
        int VerifiedModAssets,
        int VerifiedVanillaAssets,
        string DefaultMode);

    public static VerificationSummary Verify(string setDir)
    {
        var resolvedRoot = Layer2Scanner.ResolveNormalizedPath(setDir);
        var manifestPath = Path.Combine(resolvedRoot, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        int modsCount = manifest["mods"]!.GetValue<int>();
        var catalogRows = ReadTsvLines(Path.Combine(resolvedRoot, "layer2.tsv"));
        if (catalogRows.Count != modsCount)
            throw new InvalidDataException($"Catalog count mismatch: layer2.tsv={catalogRows.Count}, manifest={modsCount}");

        var modTables = new List<Dictionary<string, string>>(catalogRows.Count);
        foreach (var cols in catalogRows)
        {
            if (cols.Length < 3)
                throw new InvalidDataException("Invalid row in layer2.tsv");
            var target = ResolveInsideRoot(resolvedRoot, cols[2]);
            modTables.Add(ReadTsvDict(target));
        }

        var vanilla = ReadTsvDict(ResolveInsideRoot(resolvedRoot, "vanilla.tsv"));

        // Verify overlay/root.rdb integrity and ascending FileKtid sort order first so containers match RDB headers.
        var overlayRdb = RdbFile.Load(ResolveInsideRoot(resolvedRoot, "overlay/root.rdb"));
        if (overlayRdb.FileCount != overlayRdb.Entries.Count)
            throw new InvalidDataException($"Overlay RDB entry count mismatch: header={overlayRdb.FileCount}, actual={overlayRdb.Entries.Count}");
        for (int i = 1; i < overlayRdb.Entries.Count; i++)
        {
            if (overlayRdb.Entries[i].FileKtid < overlayRdb.Entries[i - 1].FileKtid)
                throw new InvalidDataException($"Overlay RDB is not sorted ascending at index {i}");
        }

        var deps = manifest["dependencies"]!.AsArray();
        int verifiedDeps = 0;
        foreach (var dep in deps)
        {
            uint id = ParseHexU32(dep!["id"]!.GetValue<string>());
            string expected = dep["sha256"]!.GetValue<string>();
            string key = $"fdata_package/data/0x{id:x8}.file";
            if (!vanilla.TryGetValue(key, out var relPath))
                throw new InvalidDataException($"Missing dependency in vanilla.tsv: {key}");
            var full = ResolveInsideRoot(resolvedRoot, relPath);
            string actual = DigestContainer(full, id, overlayRdb.Find(id));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Restoration dependency hash mismatch for 0x{id:x8}: expected {expected}, got {actual}");
            verifiedDeps++;
        }

        var assets = manifest["assets"]!.AsArray();
        int verifiedAssets = 0;
        foreach (var asset in assets)
        {
            int modNum = asset!["mod"]!.GetValue<int>();
            uint id = ParseHexU32(asset["id"]!.GetValue<string>());
            string expectedPayload = asset["payload_sha256"]!.GetValue<string>();
            string expectedVanilla = asset["vanilla_sha256"]!.GetValue<string>();
            string key = $"fdata_package/data/0x{id:x8}.file";

            if (modNum < 1 || modNum > modTables.Count)
                throw new InvalidDataException($"Invalid mod number {modNum} for asset 0x{id:x8}");
            if (!modTables[modNum - 1].TryGetValue(key, out var modRel))
                throw new InvalidDataException($"Missing asset redirect {key} in mod {modNum}");
            if (!vanilla.TryGetValue(key, out var vanRel))
                throw new InvalidDataException($"Missing vanilla anchor {key} in vanilla.tsv");

            var rdbEntry = overlayRdb.Find(id);
            string actualPayload = DigestContainer(ResolveInsideRoot(resolvedRoot, modRel), id, rdbEntry);
            string actualVanilla = DigestContainer(ResolveInsideRoot(resolvedRoot, vanRel), id, rdbEntry);
            if (!string.Equals(actualPayload, expectedPayload, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Payload hash mismatch for 0x{id:x8} in mod {modNum}");
            if (!string.Equals(actualVanilla, expectedVanilla, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Vanilla hash mismatch for 0x{id:x8}");
            verifiedAssets++;
        }

        string defMode = manifest["default"]?.GetValue<string>() ?? "vanilla";
        return new VerificationSummary(modsCount, verifiedAssets, verifiedDeps, defMode);
    }

    public static JsonObject ToJson(VerificationSummary s) => new()
    {
        ["verified_mods"] = s.VerifiedMods,
        ["verified_mod_assets"] = s.VerifiedModAssets,
        ["verified_vanilla_assets"] = s.VerifiedVanillaAssets,
        ["default"] = s.DefaultMode,
    };

    private static string DigestContainer(string path, uint expectedId, RdbEntry? rdbEntry)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 48 || data.AsSpan(0, 8).IndexOf("IDRK0000"u8) != 0)
            throw new InvalidDataException($"Bad container: {path}");

        long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x08));
        long comp = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x10));
        long unpacked = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x18));
        uint cid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x24));

        if (size != data.Length || cid != expectedId || unpacked > comp || unpacked < 0)
            throw new InvalidDataException($"Bad container metadata: {path}");

        if (rdbEntry is not null)
        {
            long containerHeaderSize = size - comp;
            long expectedHeaderSize = (long)(rdbEntry.EntrySize - rdbEntry.DataSize);
            if (containerHeaderSize != expectedHeaderSize)
            {
                throw new InvalidDataException(
                    $"Container header size mismatch for 0x{expectedId:x8} in {path}: container={containerHeaderSize}, overlayRdb={expectedHeaderSize}");
            }
        }

        ReadOnlySpan<byte> payload = comp == unpacked
            ? data.AsSpan(data.Length - (int)unpacked, (int)unpacked)
            : IdrkBlock.Extract(data, 0);

        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private static string ResolveInsideRoot(string resolvedRoot, string rel)
    {
        var combined = Path.Combine(resolvedRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        var resolved = Layer2Scanner.ResolveNormalizedPath(combined);
        if (!Layer2Scanner.IsPathInside(resolved, resolvedRoot))
            throw new InvalidDataException($"Path leaves package: {rel}");
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"Missing package file: {rel}", resolved);
        return resolved;
    }

    private static List<string[]> ReadTsvLines(string path)
    {
        var list = new List<string[]>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            list.Add(line.Split('\t'));
        }
        return list;
    }

    private static Dictionary<string, string> ReadTsvDict(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cols in ReadTsvLines(path))
        {
            if (cols.Length >= 2)
                dict[cols[0]] = cols[1];
        }
        return dict;
    }

    private static uint ParseHexU32(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber)
            : uint.Parse(s, System.Globalization.NumberStyles.HexNumber);
}
