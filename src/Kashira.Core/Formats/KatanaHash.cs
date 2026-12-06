using System.Globalization;
using System.Text;

namespace Kashira.Core.Formats;

/// <summary>
/// KatanaEngine forward filename / raw string hash and unified Name-or-Hash FileKtid resolver.
/// Matches KissakiViewer.Core.Formats.KatanaHasher (polynomial hash with Key = 0x1F).
///
/// Supported asset filenames in Content_Legacy/ and DebugMods/:
///   1. Hash-named files:  0xf7b2615d.g1m, f7b2615d.g1m
///   2. Named files:       MAR_HAIR_001.g1m, MAR_HAIR_001.mtl, MPR_..._kidsalb.g1t, Character.sid, ...
///   3. Known engine DBs:  CE1CommonResource.motor.kidsobjdb, CharacterEditor.kidssingletondb.kidsobjdb, ...
/// </summary>
public static class KatanaHash
{
    private const int Key = 0x1F;
    private static readonly byte[] Prefix = [0xEF, 0xBC, 0xBB]; // ［
    private static readonly byte[] Suffix = [0xEF, 0xBC, 0xBD]; // ］

    /// <summary>Known engine/singleton filenames whose FileKtid does not use the standard R_&lt;EXT&gt;［name］ wrapper.</summary>
    private static readonly Dictionary<string, (uint Ktid, string Ext)> KnownEngineFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CE1CommonResource.motor.kidsobjdb"]                 = (0x2082AD97u, "kidsobjdb"),
        ["CE1CommonResource.motor.kidssingletondb"]           = (0x285CB0C3u, "kidssingletondb"),
        ["CE1CommonResource.motor.kidssingletondb.kidsobjdb"] = (0x285CB0C3u, "kidsobjdb"),
        ["CharacterEditor.kidssingletondb"]                   = (0xB290631Cu, "kidssingletondb"),
        ["CharacterEditor.kidssingletondb.kidsobjdb"]         = (0xB290631Cu, "kidsobjdb"),
        ["CharacterEditor.kidsscndb"]                         = (0x19693329u, "kidsscndb"),
        ["CharacterEditor.kidsscndb.kidsobjdb"]               = (0x19693329u, "kidsobjdb"),
        ["CharacterEditor.rtrig.kidssingletondb"]             = (0x50CF853Cu, "kidssingletondb"),
        ["CharacterEditor.rtrig.kidssingletondb.kidsobjdb"]   = (0x50CF853Cu, "kidsobjdb"),
        ["MaterialEditor.kidssingletondb"]                    = (0xD956E4A2u, "kidssingletondb"),
        ["MaterialEditor.kidssingletondb.kidsobjdb"]          = (0xD956E4A2u, "kidsobjdb"),
        ["ProjectCommonResource.motor.kidsscndb"]             = (0x6D011726u, "kidsscndb"),
        ["ProjectCommonResource.motor.kidsscndb.kidsobjdb"]   = (0x6D011726u, "kidsscndb"),
        ["SLECommonResource.motor.kidsobjdb"]                 = (0x9FA10CD8u, "kidsobjdb"),
        ["EventMaker3TimelineProject"]                        = (0x0564770Fu, "kidsobjdb"),
        ["EventMaker3TimelineProject.kidsobjdb"]              = (0x0564770Fu, "kidsobjdb"),
        ["EventMaker3ScriptProject"]                          = (0x08D6A6C5u, "kidsobjdb"),
        ["EventMaker3ScriptProject.kidsobjdb"]                = (0x08D6A6C5u, "kidsobjdb"),
        ["Character.sid"]                                     = (CharacterSid.FileKtid, "sid"),
    };

    private static readonly HashSet<string> RawHashedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "kidsobjdb", "kidsscndb", "kidssingletondb", "mud", "name", "ndb", "kidsrender", "kidstask",
    };

    private static readonly HashSet<string> NonAssetExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "txt", "ini", "csv", "png", "jpg", "jpeg", "bmp", "webp",
        "dds", "tga", "md", "bak", "ktproj", "ktmod", "zip", "exe", "dll", "pdb",
    };

    public static bool IsRawHashedExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && RawHashedExts.Contains(ext.TrimStart('.'));

    /// <summary>
    /// Strips legacy double suffixes exported by older RDB extractors:
    ///   - *.kidsscndb.kidsobjdb -> *.kidsscndb
    ///   - *.kidssingletondb.kidsobjdb -> *.kidssingletondb
    ///   - *.mud.ndb.name -> *.mud.ndb
    ///   - *.mud.kidsobjdb -> *.mud
    /// </summary>
    public static string NormalizeRawDbFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
        string leaf = Path.GetFileName(fileName.Trim());
        if (leaf.EndsWith(".kidsscndb.kidsobjdb", StringComparison.OrdinalIgnoreCase))
            return leaf[..^".kidsobjdb".Length];
        if (leaf.EndsWith(".kidssingletondb.kidsobjdb", StringComparison.OrdinalIgnoreCase))
            return leaf[..^".kidsobjdb".Length];
        if (leaf.EndsWith(".mud.ndb.name", StringComparison.OrdinalIgnoreCase))
            return leaf[..^".name".Length];
        if (leaf.EndsWith(".mud.kidsobjdb", StringComparison.OrdinalIgnoreCase))
            return leaf[..^".kidsobjdb".Length];
        return leaf;
    }

    /// <summary>Hash a filename using KatanaEngine's R_&lt;EXT&gt;［&lt;stem&gt;］ or raw DB convention.</summary>
    public static uint HashFileName(string nameWithExt)
    {
        if (string.IsNullOrWhiteSpace(nameWithExt)) return 0;
        string fileName = Path.GetFileName(nameWithExt.Trim());
        if (KnownEngineFiles.TryGetValue(fileName, out var known))
            return known.Ktid;

        string normalized = NormalizeRawDbFileName(fileName);
        string stem = Path.GetFileNameWithoutExtension(normalized);
        string ext = Path.GetExtension(normalized).TrimStart('.');
        if (string.IsNullOrEmpty(stem) || string.IsNullOrEmpty(ext)) return 0;

        if (IsRawHashedExtension(ext))
            return HashRaw(normalized);

        byte[] extBytes = Encoding.UTF8.GetBytes("R_" + ext.ToUpperInvariant());
        byte[] nameBytes = Encoding.UTF8.GetBytes(stem);

        byte[] data = new byte[extBytes.Length + Prefix.Length + nameBytes.Length + Suffix.Length];
        int p = 0;
        Array.Copy(extBytes, 0, data, p, extBytes.Length); p += extBytes.Length;
        Array.Copy(Prefix, 0, data, p, Prefix.Length); p += Prefix.Length;
        Array.Copy(nameBytes, 0, data, p, nameBytes.Length); p += nameBytes.Length;
        Array.Copy(Suffix, 0, data, p, Suffix.Length);
        return HashBytes(data);
    }

    /// <summary>Raw Katana polynomial hash without the "R_&lt;EXT&gt;［...］" wrapper (OIDs, material names, DB records).</summary>
    public static uint HashRaw(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return HashBytes(Encoding.UTF8.GetBytes(text));
    }

    public static uint HashBytes(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        unchecked
        {
            int iv = (sbyte)data[0] * Key;
            int key = Key;
            for (int i = 1; i < data.Length; i++)
            {
                int state = key;
                key *= Key;
                iv += Key * state * (sbyte)data[i];
            }
            return (uint)iv;
        }
    }

    /// <summary>
    /// Parses a hex FileKtid stem: accepts "0x..." (1–8 hex digits) or exact 8 hex digits ("f7b2615d").
    /// Short non-prefixed English words like "face" or "a01" return false so they are hashed as names instead.
    /// </summary>
    public static bool TryParseHexKtid(string stem, out uint ktid)
    {
        ktid = 0;
        if (string.IsNullOrWhiteSpace(stem)) return false;
        var trimmed = stem.AsSpan().Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = trimmed[2..];
            return hex.Length is >= 1 and <= 8 &&
                   uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ktid);
        }
        return trimmed.Length == 8 &&
               uint.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ktid);
    }

    /// <summary>
    /// Resolves either a hash-named file ("0xf7b2615d.g1m") or a human-readable named asset file
    /// ("MAR_HAIR_001.g1m", "MPR_..._kidsalb.g1t", "Character.sid") to its FileKtid and lowercase extension.
    /// Non-asset metadata files (.json, .txt, .png, .ini, .csv, etc.) return false.
    /// </summary>
    public static bool TryResolveFileKtid(string fileName, out uint ktid, out string ext, out bool isNamed)
    {
        ktid = 0;
        ext = string.Empty;
        isNamed = false;

        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string leaf = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrEmpty(leaf)) return false;

        if (KnownEngineFiles.TryGetValue(leaf, out var known))
        {
            ktid = known.Ktid;
            ext = known.Ext;
            isNamed = true;
            return true;
        }

        string rawExt = Path.GetExtension(leaf).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(rawExt) || NonAssetExts.Contains(rawExt))
            return false;

        string normalized = NormalizeRawDbFileName(leaf);
        ext = Path.GetExtension(normalized).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !AssetTypes.TryGetTypeKtid(ext, out _))
            return false;

        string stem = Path.GetFileNameWithoutExtension(leaf);
        if (string.IsNullOrEmpty(stem)) return false;

        if (TryParseHexKtid(stem, out ktid))
        {
            isNamed = false;
            return true;
        }

        int firstDot = leaf.IndexOf('.');
        if (firstDot > 0 && TryParseHexKtid(leaf[..firstDot], out ktid))
        {
            isNamed = false;
            return true;
        }

        ktid = HashFileName(normalized);
        isNamed = true;
        return ktid != 0;
    }
}
