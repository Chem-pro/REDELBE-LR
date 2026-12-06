using System.Buffers.Binary;
using Kashira.Core.Formats;
using Kashira.Core.Patching;

namespace Kashira.Core.Mods;

/// <summary>
/// Editor 워크스페이스용: 프로젝트의 Content/ · Content_Legacy/ 를 나열하고 에셋 메타데이터를 뽑는다.
/// - Content_Legacy: 사용자가 직접 놓는 raw 파일(0x{ktid}.{ext}) 목록.
/// - Content: 파일 관리자처럼 트리 탐색 + 선택 에셋 메타 미리보기.
/// </summary>
public static class ProjectContent
{
    public sealed record LegacyFile(string FileName, string Ext, uint? Ktid, long Size);
    public sealed record ContentNode(string Name, string FullPath, bool IsDirectory, List<ContentNode> Children);
    public sealed record MetaLine(string Key, string Value);

    /// <summary>Content_Legacy 의 raw 파일 목록(파일명에서 ktid 파싱).</summary>
    public static List<LegacyFile> ListLegacy(KtmodProject project)
    {
        var list = new List<LegacyFile>();
        var dir = project.ContentLegacyDir;
        if (!Directory.Exists(dir)) return list;
        foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            uint? ktid = KatanaHash.TryResolveFileKtid(name, out var k, out _, out _) ? k : null;
            list.Add(new LegacyFile(name, ext, ktid, new FileInfo(path).Length));
        }
        return list.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Content/ 를 루트로 한 파일 트리(폴더 먼저, 이름순).</summary>
    public static ContentNode ContentRoot(KtmodProject project)
        => BuildNode("Content", project.ContentDir);

    /// <summary>Content_Legacy/ 를 루트로 한 파일 트리(통합 브라우저용).</summary>
    public static ContentNode LegacyRoot(KtmodProject project)
        => BuildNode("Content_Legacy", project.ContentLegacyDir);

    /// <summary>언리얼식 Content Browser 좌측: 폴더"만" 트리(파일 제외). 루트 = Content/(+Content_Legacy/).</summary>
    public static List<ContentNode> FolderRoots(KtmodProject project, bool content, bool legacy)
    {
        var roots = new List<ContentNode>();
        if (content) roots.Add(FolderOnlyNode("Content", project.ContentDir));
        if (legacy) roots.Add(FolderOnlyNode("Content_Legacy", project.ContentLegacyDir));
        return roots;
    }

    private static ContentNode FolderOnlyNode(string name, string dir)
    {
        var children = new List<ContentNode>();
        if (Directory.Exists(dir))
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                children.Add(FolderOnlyNode(Path.GetFileName(sub), sub));
        return new ContentNode(name, dir, true, children);
    }

    /// <summary>언리얼식 Content Browser 우측: 한 폴더의 직속 항목(하위폴더 + 파일, 재귀 X).</summary>
    public static List<ContentNode> FolderItems(string dir)
    {
        var items = new List<ContentNode>();
        if (!Directory.Exists(dir)) return items;
        foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            items.Add(new ContentNode(Path.GetFileName(sub), sub, true, new()));
        foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            items.Add(new ContentNode(Path.GetFileName(file), file, false, new()));
        return items;
    }

    private static ContentNode BuildNode(string name, string dir)
    {
        var children = new List<ContentNode>();
        if (Directory.Exists(dir))
        {
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                children.Add(BuildNode(Path.GetFileName(sub), sub));
            foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                children.Add(new ContentNode(Path.GetFileName(file), file, false, new()));
        }
        return new ContentNode(name, dir, true, children);
    }

    /// <summary>에셋 파일 메타데이터(포맷 인지). 파싱 실패 시 최소 정보만.</summary>
    public static List<MetaLine> Inspect(string filePath, string? targetGame = "DOA6LR")
    {
        var lines = new List<MetaLine>();
        var fi = new FileInfo(filePath);
        var fileName = Path.GetFileName(filePath);
        var rawExt = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        string resolvedExt = rawExt;
        lines.Add(new("File", fileName));

        if (KatanaHash.TryResolveFileKtid(fileName, out uint resolvedKtid, out string rExt, out bool isNamed))
        {
            resolvedExt = rExt;
            lines.Add(new("FileKtid", $"0x{resolvedKtid:x8} ({(isNamed ? "from name" : "from hash")})"));
            if (KatanaNameLookup.Resolve(resolvedKtid, targetGame) is string knownName
                && (!isNamed || !string.Equals(knownName, fileName, StringComparison.OrdinalIgnoreCase)))
            {
                lines.Add(new("KnownName", knownName));
            }
        }

        string effectiveExt = resolvedExt.Length > 0 ? resolvedExt : rawExt;
        lines.Add(new("Type", effectiveExt.Length == 0 ? "(none)" : effectiveExt));
        if (AssetTypes.TryGetTypeKtid(effectiveExt, out uint typeKtid))
            lines.Add(new("TypeKtid", $"0x{typeKtid:x8}"));
        lines.Add(new("Size", HumanSize(fi.Exists ? fi.Length : 0)));

        try
        {
            switch (effectiveExt)
            {
                case "json": InspectJson(filePath, targetGame, lines); break;
                case "mtl": InspectMtl(filePath, lines); break;
                case "g1t": InspectG1t(filePath, lines); break;
                case "kidsobjdb":
                case "kidsscndb":
                case "kidssingletondb":
                case "mud":
                    InspectDok(filePath, targetGame, lines); break;
                case "ktid": InspectKtid(filePath, targetGame, lines); break;
                case "texinfo": InspectTexInfo(filePath, lines); break;
                case "name":
                case "ndb":
                    InspectNameDb(filePath, lines); break;
                case "kscl": InspectKscl(filePath, lines); break;
                case "g1co":
                case "g1cox":
                case "g1mx":
                case "g1p":
                case "g1m":
                    InspectMagic(filePath, lines); break;
                case "g1e":
                case "g1em":
                    InspectG1e(filePath, lines); break;
                case "g1a": InspectG1a(filePath, lines); break;
                case "g1s": InspectG1s(filePath, lines); break;
                case "rigbin": InspectRigbin(filePath, lines); break;
                case "swg": InspectSwg(filePath, lines); break;
                case "kts": InspectKts(filePath, lines); break;
                case "oid":
                case "oidex":
                case "oidsq":
                    InspectOid(filePath, lines); break;
            }
        }
        catch { lines.Add(new("Note", "메타 파싱 실패(형식 확인 필요)")); }

        return lines;
    }

    private static void InspectJson(string path, string? targetGame, List<MetaLine> lines)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".mtl.json", StringComparison.OrdinalIgnoreCase))
        {
            var d = MtlDoc.FromJson(File.ReadAllText(path));
            lines.Add(new("Kind", "mtl (JSON)"));
            lines.Add(new("Materials(names)", d.Names.Count.ToString()));
            lines.Add(new("g1m palette(num_mat)", d.NumMat.ToString()));
            return;
        }
        if (name.EndsWith(".grp.json", StringComparison.OrdinalIgnoreCase))
        {
            var d = GrpDoc.FromJson(File.ReadAllText(path));
            lines.Add(new("Kind", "grp (JSON)"));
            lines.Add(new("Parts", d.Entries.Count.ToString()));
            return;
        }
        if (DokPatch.TryParse(File.ReadAllText(path), name) is { } dp)
        {
            lines.Add(new("Kind", "DOK DB Patch (JSON)"));
            lines.Add(new("Slot", string.IsNullOrEmpty(dp.SlotKind) ? dp.SlotName : $"{dp.SlotName} ({dp.SlotKind})"));
            if (!string.IsNullOrEmpty(dp.TemplateSlotName) && dp.TemplateMaterialSlot >= 0)
                lines.Add(new("Template", $"{dp.TemplateSlotName} [slot {dp.TemplateMaterialSlot}]"));
            lines.Add(new("CE Textures", dp.CeTextures.Count.ToString()));
            foreach (var ce in dp.CeTextures.Take(8))
            {
                string g1tLabel = KatanaNameLookup.Resolve(ce.G1tFileKtid, targetGame) ?? $"0x{ce.G1tFileKtid:x8}";
                string ceTitle = string.IsNullOrEmpty(ce.Name) ? $"0x{ce.Oid:x8}" : ce.Name;
                lines.Add(new("  CE Tex", $"{ceTitle} -> {g1tLabel}"));
            }
            lines.Add(new("MAT Textures", dp.MatTextures.Count.ToString()));
            lines.Add(new("New Materials", dp.NewMaterials.Count.ToString()));
            foreach (var m in dp.NewMaterials)
            {
                string tplNote = !string.IsNullOrEmpty(m.TemplateSlotName) && m.TemplateMaterialSlot is int ts
                    ? $" · tpl {m.TemplateSlotName}[{ts}]"
                    : "";
                string ktidName = KatanaNameLookup.Resolve(m.KtidFileKtid, targetGame) is string kn ? $" {kn}" : "";
                lines.Add(new("  Material", $"{m.Name} (ktid 0x{m.KtidFileKtid:x8}{ktidName}{tplNote})"));
            }
            return;
        }
        var cm = CostumeManifest.Parse(File.ReadAllText(path));
        if (cm is null) { lines.Add(new("Manifest", "코스튬 매니페스트 아님")); return; }
        lines.Add(new("ModType", cm.ModType));
        lines.Add(new("TargetCostume", cm.TargetCostume));
        lines.Add(new("Mode", cm.IsAuthored ? "Authored" : cm.IsSwap ? "Swap" : "(unset)"));
        if (cm.IsSwap) lines.Add(new("SourceCostume", cm.SourceCostume ?? ""));
        if (cm.IsAuthored)
        {
            lines.Add(new("VariationCount", cm.VariationCount.ToString()));
            lines.Add(new("Materials", cm.Materials.Count.ToString()));
            if (cm.Mesh is { } m) lines.Add(new("Mesh", $"g1m={m.G1m} grp={m.Grp} mtl={m.Mtl}"));
        }
    }

    private static void InspectMtl(string path, List<MetaLine> lines)
    {
        var mtl = MtlFile.Parse(File.ReadAllBytes(path));
        lines.Add(new("Materials(names)", mtl.NumNames.ToString()));
        lines.Add(new("g1m palette(num_mat)", mtl.NumMat.ToString()));
        lines.Add(new("Cloths", mtl.NumCloths.ToString()));
        lines.Add(new("Ponytails", mtl.NumPonytails.ToString()));
    }

    private static void InspectG1t(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x14 || d[0] != (byte)'G' || d[1] != (byte)'T') { lines.Add(new("g1t", "헤더 아님")); return; }
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
        int tableOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x0C));
        int numTex = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x10));
        lines.Add(new("Textures", numTex.ToString()));
        if (tableOff > 0 && tableOff + 4 <= d.Length)
        {
            int firstOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(tableOff));
            int th = tableOff + firstOff;
            if (th + 2 <= d.Length) lines.Add(new("Format(tex0)", $"0x{d[th + 1]:X2} {FormatName(d[th + 1])}"));
        }
    }

    private static void InspectDok(string path, string? targetGame, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x1C || !d.AsSpan(0, 8).SequenceEqual("_DOK0000"u8))
        {
            InspectMagic(path, lines);
            return;
        }
        uint elementsCount = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x10));
        uint rootName = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x14));
        lines.Add(new("Magic", "_DOK0000"));
        lines.Add(new("Elements", elementsCount.ToString()));
        if (rootName != 0)
        {
            string? rn = KatanaNameLookup.Resolve(rootName, targetGame);
            lines.Add(new("RootName", rn is null ? $"0x{rootName:x8}" : $"0x{rootName:x8} ({rn})"));
        }

        int idok = 0, rdok = 0, texPackCount = 0;
        string? detectedKind = null;
        var refs = new List<MetaLine>();
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int pos = 0x1C;
        while (pos + 0x18 <= d.Length)
        {
            bool isIdok = d.AsSpan(pos, 8).SequenceEqual("IDOK0000"u8);
            bool isRdok = !isIdok && d.AsSpan(pos, 8).SequenceEqual("RDOK0000"u8);
            if (!isIdok && !isRdok) break;

            uint recSizeU = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 0x08));
            int recSize = recSizeU >= 0x18 && recSizeU <= int.MaxValue ? (int)recSizeU : 0;
            if (recSize == 0 || pos + recSize > d.Length) break;

            if (isIdok)
            {
                idok++;
                uint typeHash = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 0x10));
                int numProps = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 0x14));
                detectedKind ??= typeHash switch
                {
                    0x79991E79u => "UI TexturePack DB (SLETexturePackBind)",
                    0xD186CEEBu or 0xC4B9B28Du or 0xD40B3C8Fu => "Character / Displayset DB",
                    0xA8F14404u or 0x3059B9C3u => "MaterialEditor Bind DB",
                    0x7A06039Fu => "RtRig Singleton DB",
                    _ => null,
                };
                if (typeHash == 0x79991E79u) texPackCount++;

                int metaStart = pos + 0x18;
                int valStart = metaStart + numProps * 12;
                if (numProps >= 0 && numProps <= 512 && valStart <= pos + recSize)
                {
                    int valPos = valStart;
                    for (int i = 0; i < numProps; i++)
                    {
                        int doff = metaStart + i * 12;
                        uint tNum = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(doff));
                        int arrLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(doff + 4));
                        uint propHash = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(doff + 8));
                        int unitSize = DokUnitSize(tNum);
                        if (unitSize <= 0 || arrLen <= 0) continue;
                        long byteLen = (long)arrLen * unitSize;
                        if (valPos + byteLen > pos + recSize) break;

                        if (tNum == 5 && refs.Count < 16)
                        {
                            for (int j = 0; j < arrLen && refs.Count < 16; j++)
                            {
                                uint fk = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(valPos + j * 4));
                                if (fk >= 0x1000 && KatanaNameLookup.Resolve(fk, targetGame) is string resolved)
                                {
                                    string label = propHash switch
                                    {
                                        0xC8BB66DAu => "G1T",
                                        0x2276FC56u => "TexInfo",
                                        0x6C7321D2u => "CE Tex G1T",
                                        0x0A3D837Bu => "MBE KTS",
                                        0x7A1E1EF8u => "MPR KTID",
                                        0x8AB68B3Fu => "G1M",
                                        0x3BBFD9A5u => "GRP",
                                        0x8DFD0584u => "OIDEX",
                                        0x1B4FF321u => "RIGBIN",
                                        0x07AAF542u => "SID",
                                        _ => $"0x{propHash:X8}",
                                    };
                                    string val = $"{resolved} (0x{fk:x8})";
                                    if (seenRefs.Add($"{label}:{val}"))
                                        refs.Add(new($"  Ref {label}", val));
                                }
                            }
                        }
                        valPos += (int)byteLen;
                    }
                }
            }
            else
            {
                rdok++;
            }
            pos += recSize;
        }

        if (!string.IsNullOrEmpty(detectedKind))
            lines.Add(new("Kind", detectedKind));
        if (texPackCount > 0)
            lines.Add(new("TexPack Binds", texPackCount.ToString()));
        lines.Add(new("Records", $"{idok} IDOK, {rdok} RDOK"));
        lines.AddRange(refs);
    }

    private static int DokUnitSize(uint typeNum) => typeNum switch
    {
        0 or 1 => 1,
        2 or 3 => 2,
        4 or 5 or 8 => 4,
        10 => 16,
        12 => 8,
        13 => 12,
        _ => 0,
    };

    private static void InspectKtid(string path, string? targetGame, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        int count = d.Length / 8;
        lines.Add(new("Kind", "KTID Slot Reference Table"));
        lines.Add(new("Entries", count.ToString()));
        for (int i = 0; i < Math.Min(count, 12); i++)
        {
            uint slot = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i * 8));
            uint objId = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i * 8 + 4));
            string? resolved = KatanaNameLookup.Resolve(objId, targetGame);
            lines.Add(new($"  Slot {slot}", resolved is null ? $"0x{objId:x8}" : $"0x{objId:x8} ({resolved})"));
        }
        if (count > 12) lines.Add(new("  ...", $"+{count - 12} more slot(s)"));
    }

    private static void InspectTexInfo(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 4) return;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0));
        lines.Add(new("Kind", "UI Texture Slice Table (.texinfo)"));
        lines.Add(new("Slices", count.ToString()));
        const int entrySize = 104;
        const int nameSize = 64;
        int shown = 0;
        for (int i = 0; i < (int)count && 4 + i * entrySize + nameSize <= d.Length && shown < 12; i++)
        {
            int off = 4 + i * entrySize;
            int end = Array.IndexOf(d, (byte)0, off, nameSize);
            int len = end < 0 ? nameSize : end - off;
            string name = System.Text.Encoding.UTF8.GetString(d, off, len);
            if (!string.IsNullOrWhiteSpace(name))
            {
                uint id = off + 68 <= d.Length ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(off + 64)) : 0;
                lines.Add(new($"  Slice[{i}]", $"{name} (id {id})"));
                shown++;
            }
        }
        if (count > shown) lines.Add(new("  ...", $"+{count - shown} more slice(s)"));
    }

    private static void InspectNameDb(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 20 || !d.AsSpan(0, 4).SequenceEqual("_RNK"u8))
        {
            InspectMagic(path, lines);
            return;
        }
        lines.Add(new("Kind", "Name Database (_RNK)"));
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
        lines.Add(new("Entries", BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x10)).ToString()));
    }

    private static void InspectKscl(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x10) { InspectMagic(path, lines); return; }
        lines.Add(new("Kind", "UI/Scene Culling (.kscl / LCSK)"));
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, Math.Min(8, d.Length))));
        if (d.Length >= 0x10)
            lines.Add(new("Entries/Flags", $"0x{BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x0C)):x8}"));
    }

    private static void InspectG1e(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x10) { InspectMagic(path, lines); return; }
        lines.Add(new("Kind", "VFX Effect (g1e/g1em)"));
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, Math.Min(8, d.Length))));
        if (d.Length >= 0x18)
            lines.Add(new("Items", BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x14)).ToString()));
    }

    private static void InspectG1a(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x14) { InspectMagic(path, lines); return; }
        lines.Add(new("Kind", "Skeletal Animation (.g1a)"));
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
        float fps = BitConverter.ToSingle(d, 0x0C);
        if (fps is > 0.1f and <= 1000f)
            lines.Add(new("FPS", fps.ToString("0.##")));
    }

    private static void InspectG1s(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        if (d.Length < 0x20) { InspectMagic(path, lines); return; }
        lines.Add(new("Kind", "Shader Binary (.g1s)"));
        lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
        // Scan first 512 bytes for printable shader symbol name
        for (int i = 0x20; i < Math.Min(d.Length - 4, 0x200); i++)
        {
            if (d[i] >= 0x41 && d[i] <= 0x7A)
            {
                int end = i;
                while (end < Math.Min(d.Length, i + 96) && d[end] >= 0x20 && d[end] <= 0x7E) end++;
                if (end - i >= 6)
                {
                    lines.Add(new("Symbol", System.Text.Encoding.ASCII.GetString(d, i, end - i)));
                    break;
                }
                i = end;
            }
        }
    }

    private static void InspectRigbin(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        lines.Add(new("Kind", "Rig Config (.rigbin)"));
        if (d.Length >= 0x10)
        {
            lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
            lines.Add(new("ValidatorHash", $"0x{BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x0C)):x8}"));
        }
    }

    private static void InspectSwg(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        lines.Add(new("Kind", "Swing Physics (.swg)"));
        if (d.Length >= 0x10)
        {
            lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
            lines.Add(new("Chains", BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x0C)).ToString()));
        }
    }

    private static void InspectKts(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        lines.Add(new("Kind", "Cloth/Material Schema (.kts)"));
        if (d.Length >= 0x10)
        {
            lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
            lines.Add(new("Entries", BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x0C)).ToString()));
        }
    }

    private static void InspectOid(string path, List<MetaLine> lines)
    {
        var d = File.ReadAllBytes(path);
        lines.Add(new("Kind", "OID Bind Table"));
        if (d.Length >= 0x10)
        {
            lines.Add(new("Magic", System.Text.Encoding.ASCII.GetString(d, 0, 8)));
            lines.Add(new("Entries", BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x08)).ToString()));
        }
    }

    private static void InspectMagic(string path, List<MetaLine> lines)
    {
        using var fs = File.OpenRead(path);
        Span<byte> head = stackalloc byte[8];
        int n = fs.Read(head);
        var ascii = new string(System.Text.Encoding.ASCII.GetString(head[..n]).Select(c => char.IsControl(c) ? '.' : c).ToArray());
        lines.Add(new("Magic", ascii));
    }

    private static string FormatName(byte fmt) => Formats.G1tFile.FormatName(fmt);

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB",
    };
}
