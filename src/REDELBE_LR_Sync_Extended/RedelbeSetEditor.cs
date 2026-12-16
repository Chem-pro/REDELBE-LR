using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kashira.Core.Doa6;
using Kashira.Core.Formats;

namespace RedelbeLrSync;

public static class RedelbeSetEditor
{
    private const uint P_Dm_Swg = 0xB4840ACA;
    private const uint P_Dm_Rigbin = 0x1B4FF321;
    private const uint P_Dm_Mud = 0x2B6EB4F6;
    private const uint PropRsDefaultMis = 0x5EDA237Eu;
    private const uint ExternalOverlayFlags = 0x00020000u;
    private const ushort ExternalExtFlag = 3073; // 0x0C01

    private sealed class SetContext
    {
        public required string GameDir { get; init; }
        public required string SetDir { get; init; }
        public required LiveFdataReader LiveReader { get; init; }
        public required RdbFile OverlayRdb { get; init; }
        public required Dictionary<uint, SingletonDb> Doks { get; init; }
        public required HashSet<uint> DirtyDoks { get; init; }
        public required Dictionary<string, string> VanillaTsv { get; init; } // key: fdata_package/data/0x...file -> val: vanilla/data/0x...file
        public required JsonObject Manifest { get; init; }
        public required Dictionary<uint, string> DepSha { get; init; } // fk -> sha256(unwrapped)
        public required Dictionary<uint, (byte[] Bytes, string Sha256)> RegisteredModPayloads { get; init; }
        public required List<(uint Ktid, byte[] Blob)> PendingNewRdbEntries { get; init; }
        public required HashSet<uint> PendingNewRdbIds { get; init; }
        public uint NextFk = 0x0FA90000;
        public uint NextOid = 0x0FB80000;
    }

    public static void ApplyExtendedMods(
        string gameDir,
        string setDir,
        IReadOnlyList<DiscoveredLayer2Mod> allMods,
        LiveFdataReader liveReader)
    {
        var overlayRdbPath = Path.Combine(setDir, "overlay", "root.rdb");
        var overlayRdb = RdbFile.Load(overlayRdbPath);

        var doks = new Dictionary<uint, SingletonDb>();
        foreach (var dbFk in new[] { Doa6SingletonSet.ScnDbFk, Doa6SingletonSet.CeFk, Doa6SingletonSet.Ce1CommonFk, Doa6SingletonSet.MatEditorFk })
        {
            var rawPayload = ReadUnwrappedSetFile(Path.Combine(setDir, "vanilla", "data", $"0x{dbFk:x8}.file"));
            doks[dbFk] = SingletonDb.Parse(rawPayload);
        }

        var vanillaTsv = ReadTsvOrdered(Path.Combine(setDir, "vanilla.tsv"));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(setDir, "manifest.json")))!.AsObject();
        var depSha = new Dictionary<uint, string>();
        foreach (var dep in manifest["dependencies"]!.AsArray())
        {
            uint id = ParseHexU32(dep!["id"]!.GetValue<string>());
            depSha[id] = dep["sha256"]!.GetValue<string>();
        }

        uint nextFk = 0x0FA90000;
        while (overlayRdb.Find(nextFk) is not null) nextFk++;
        uint nextOid = 0x0FB80000;
        foreach (var db in doks.Values)
        {
            foreach (var r in db.Records)
            {
                if (r.Oid >= nextOid && r.Oid < 0x10000000)
                    nextOid = r.Oid + 1;
            }
        }

        var ctx = new SetContext
        {
            GameDir = gameDir,
            SetDir = setDir,
            LiveReader = liveReader,
            OverlayRdb = overlayRdb,
            Doks = doks,
            DirtyDoks = new HashSet<uint>(),
            VanillaTsv = vanillaTsv,
            Manifest = manifest,
            DepSha = depSha,
            RegisteredModPayloads = new Dictionary<uint, (byte[] Bytes, string Sha256)>(),
            PendingNewRdbEntries = new List<(uint, byte[])>(),
            PendingNewRdbIds = new HashSet<uint>(),
            NextFk = nextFk,
            NextOid = nextOid,
        };

        // Map layer2.tsv rows to mods by (slot, modName) occurrence order
        var layer2Rows = ReadLayer2Catalog(Path.Combine(setDir, "layer2.tsv"));
        var privateModels = ReadPrivateModels(Path.Combine(setDir, "private_models.json"));
        var modQueues = new Dictionary<(string Slot, string Name), Queue<DiscoveredLayer2Mod>>();
        var folderQueues = new Dictionary<(string Slot, string Folder), Queue<DiscoveredLayer2Mod>>();
        var consumedMods = new HashSet<DiscoveredLayer2Mod>();
        foreach (var m in allMods)
        {
            var key = (m.Slot.ToUpperInvariant(), m.ModName);
            if (!modQueues.TryGetValue(key, out var q))
            {
                q = new Queue<DiscoveredLayer2Mod>();
                modQueues[key] = q;
            }
            q.Enqueue(m);

            string folderName = Path.GetFileName(m.FolderPath);
            var fKey = (m.Slot.ToUpperInvariant(), folderName);
            if (!folderQueues.TryGetValue(fKey, out var fq))
            {
                fq = new Queue<DiscoveredLayer2Mod>();
                folderQueues[fKey] = fq;
            }
            fq.Enqueue(m);
        }

        foreach (var row in layer2Rows)
        {
            string modRelDir = Path.GetDirectoryName(row.RelRedirectsPath.Replace('/', Path.DirectorySeparatorChar))!;
            string genModDir = Path.Combine(setDir, modRelDir);
            string genModIniPath = Path.Combine(genModDir, "mod.ini");
            var genIni = File.Exists(genModIniPath)
                ? Layer2Scanner.ParseIni(genModIniPath)
                : new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            string genType = (Layer2Scanner.GetIniValue(genIni, "General", "type") ?? "costume").Trim().Trim('"', '\'');
            string[] genSections = genType.ToLowerInvariant() switch
            {
                "hair" => new[] { "Hair", "Costume", "Face" },
                "face" => new[] { "Face", "Costume", "Hair" },
                _ => new[] { "Costume", "Hair", "Face" },
            };

            string genSlot = "";
            foreach (var sec in genSections)
            {
                var v = Layer2Scanner.GetIniValue(genIni, sec, "slot");
                if (!string.IsNullOrWhiteSpace(v))
                {
                    genSlot = v.Trim().Trim('"', '\'').ToUpperInvariant();
                    break;
                }
            }

            DiscoveredLayer2Mod? mod = null;
            if (modQueues.TryGetValue((genSlot, row.ModName), out var queue))
            {
                while (queue.Count > 0 && mod is null)
                {
                    var cand = queue.Dequeue();
                    if (consumedMods.Add(cand))
                        mod = cand;
                }
            }

            if (mod is null && folderQueues.TryGetValue((genSlot, row.ModName), out var fQueue))
            {
                while (fQueue.Count > 0 && mod is null)
                {
                    var cand = fQueue.Dequeue();
                    if (consumedMods.Add(cand))
                        mod = cand;
                }
            }

            if (mod is null || !mod.NeedsExtendedSupport)
                continue;

            privateModels.TryGetValue(row.ModNumber, out var pmInfo);
            var slotTargets = ResolveModSlotTargets(mod, genSlot, pmInfo);
            if (slotTargets.Count == 0 && !string.IsNullOrEmpty(genSlot))
            {
                bool isolated = pmInfo is not null &&
                                string.Equals(pmInfo.Status, "isolated", StringComparison.OrdinalIgnoreCase) &&
                                pmInfo.Models.TryGetValue(genSlot, out var fallbackWork) &&
                                !string.IsNullOrWhiteSpace(fallbackWork);
                string target = isolated ? pmInfo!.Models[genSlot] : genSlot;
                slotTargets.Add((genSlot, target, isolated));
            }

            ApplySingleExtendedMod(ctx, mod, row.ModNumber, genModDir, row.RelRedirectsPath, genSlot, slotTargets);
        }

        // Write modified singleton DBs into vanilla/data and overlay/root.rdb
        foreach (var dbFk in ctx.DirtyDoks)
        {
            var bytes = ctx.Doks[dbFk].Serialize();
            UpdateVanillaOverlayAsset(ctx, dbFk, "kidsobjdb", bytes);
        }

        // Insert new entries into overlay/root.rdb sorted ascending
        if (ctx.PendingNewRdbEntries.Count > 0)
            ctx.OverlayRdb.InsertEntriesSorted(ctx.PendingNewRdbEntries);
        ctx.OverlayRdb.Save(overlayRdbPath);

        // Save vanilla.tsv
        WriteTsv(Path.Combine(setDir, "vanilla.tsv"), ctx.VanillaTsv);

        // Rebuild manifest["dependencies"] from ctx.DepSha cleanly
        var depsArray = new JsonArray();
        foreach (var kv in ctx.DepSha)
        {
            depsArray.Add(new JsonObject
            {
                ["id"] = $"0x{kv.Key:x}",
                ["sha256"] = kv.Value,
            });
        }
        ctx.Manifest["dependencies"] = depsArray;

        File.WriteAllText(
            Path.Combine(setDir, "manifest.json"),
            ctx.Manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            Utf8NoBom);
    }

    private static List<(string BaseSlot, string TargetSlotName, bool IsIsolated)> ResolveModSlotTargets(
        DiscoveredLayer2Mod mod,
        string primarySlot,
        PrivateModelRow? pmInfo)
    {
        var baseSlots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddBase(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            string norm = s.Trim().ToUpperInvariant();
            if (seen.Add(norm))
                baseSlots.Add(norm);
        }

        AddBase(primarySlot);
        foreach (var s in mod.TargetSlots)
            AddBase(s);
        if (pmInfo is not null)
        {
            foreach (var s in pmInfo.Models.Keys)
                AddBase(s);
        }

        bool pmIsolated = pmInfo is not null &&
                          string.Equals(pmInfo.Status, "isolated", StringComparison.OrdinalIgnoreCase);
        var result = new List<(string, string, bool)>(baseSlots.Count);
        foreach (var b in baseSlots)
        {
            if (pmIsolated && pmInfo!.Models.TryGetValue(b, out var work) && !string.IsNullOrWhiteSpace(work))
                result.Add((b, work.Trim().ToUpperInvariant(), true));
            else
                result.Add((b, b, false));
        }
        return result;
    }

    private static void ApplySingleExtendedMod(
        SetContext ctx,
        DiscoveredLayer2Mod mod,
        int modNumber,
        string genModDir,
        string relRedirectsPath,
        string primaryBaseSlot,
        IReadOnlyList<(string BaseSlot, string TargetSlotName, bool IsIsolated)> slotTargets)
    {
        var ce1 = ctx.Doks[Doa6SingletonSet.Ce1CommonFk];
        var ce = ctx.Doks[Doa6SingletonSet.CeFk];
        var mat = ctx.Doks[Doa6SingletonSet.MatEditorFk];

        var modRedirectsPath = Path.Combine(ctx.SetDir, relRedirectsPath.Replace('/', Path.DirectorySeparatorChar));
        var modRedirects = File.Exists(modRedirectsPath)
            ? ReadTsvOrdered(modRedirectsPath)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        string modRedirectRelBase = (Path.GetDirectoryName(relRedirectsPath) ?? "").Replace('\\', '/').TrimEnd('/');

        bool anyIsolated = slotTargets.Any(t => t.IsIsolated);
        string labelSlot = !string.IsNullOrEmpty(primaryBaseSlot)
            ? primaryBaseSlot
            : (slotTargets.Count > 0 ? slotTargets[0].BaseSlot : mod.Slot);

        // 1. Register standalone/material .g1t, Material/*.ktid, and 0x... custom resources first.
        // Partition companion files per target baseSlot vs material/loose assets.
        var companionsByBaseSlot = new Dictionary<string, Dictionary<string, ModFileEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (baseSlot, _, _) in slotTargets)
        {
            if (!companionsByBaseSlot.ContainsKey(baseSlot))
                companionsByBaseSlot[baseSlot] = new Dictionary<string, ModFileEntry>(StringComparer.OrdinalIgnoreCase);
        }

        var extraKtidFiles = new List<ModFileEntry>();
        var extraG1tFiles = new List<ModFileEntry>();
        var otherCustomFiles = new List<ModFileEntry>();

        foreach (var f in mod.Files)
        {
            if (f.ExtensionLower == ".dokpatch.json") continue;
            string normName = KatanaHash.NormalizeRawDbFileName(f.FileName);
            string normExt = Path.GetExtension(normName).ToLowerInvariant();
            string stem = Path.GetFileNameWithoutExtension(normName);

            string? matchedBaseSlot = null;
            if (normExt is ".g1m" or ".grp" or ".mtl" or ".oidex" or ".ktid" or ".swg" or ".oid" or ".rigbin" or ".mud")
            {
                foreach (var (baseSlot, _, _) in slotTargets)
                {
                    if (IsSlotCompanion(stem, baseSlot))
                    {
                        matchedBaseSlot = baseSlot;
                        break;
                    }
                }
            }

            if (matchedBaseSlot is not null)
            {
                companionsByBaseSlot[matchedBaseSlot][normExt] = f;
                continue;
            }
            if (f.ExtensionLower == ".ktid")
                extraKtidFiles.Add(f);
            else if (f.ExtensionLower == ".g1t")
                extraG1tFiles.Add(f);
            else if (f.ExplicitHexId.HasValue)
                otherCustomFiles.Add(f);
        }

        var fkRemap = new Dictionary<uint, uint>(); // origFk -> assignedFk (when collision/reallocation happened)
        var modRawByOrigFk = new Dictionary<uint, byte[]>();

        // Index explicit declarations from dokpatches so any name resolution works seamlessly
        var dokExplicitG1tMap = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in mod.DokPatches)
        {
            foreach (var tb in dp.CeTextures.Concat(dp.MatTextures))
            {
                if (!string.IsNullOrWhiteSpace(tb.Name))
                    dokExplicitG1tMap[tb.Name] = tb.G1tFileKtid;
            }
        }

        // Collect OIDs referenced in Material/*.ktid and <SLOT>.ktid so custom non-DokPatch textures
        // referenced by .ktid files also receive valid (collision-isolated) T_TexCtx records.
        var referencedMatKtidOids = new HashSet<uint>();
        foreach (var kt in extraKtidFiles)
        {
            foreach (var (_, oid) in ParseKtidPairs(File.ReadAllBytes(kt.FullPath)))
                referencedMatKtidOids.Add(oid);
        }
        var referencedSlotKtidOids = new HashSet<uint>();
        foreach (var slotDict in companionsByBaseSlot.Values)
        {
            if (slotDict.TryGetValue(".ktid", out var slotKt))
            {
                foreach (var (_, oid) in ParseKtidPairs(File.ReadAllBytes(slotKt.FullPath)))
                    referencedSlotKtidOids.Add(oid);
            }
        }

        var registeredG1ts = new List<(ModFileEntry Entry, uint AssignedFk)>();
        foreach (var g1t in extraG1tFiles)
        {
            var bytes = File.ReadAllBytes(g1t.FullPath);
            uint? origFk = g1t.ComputedFileKtid;
            if (!origFk.HasValue && dokExplicitG1tMap.TryGetValue(Path.GetFileNameWithoutExtension(g1t.FileName), out var dfk))
                origFk = dfk;
            if (!origFk.HasValue) continue;
            modRawByOrigFk[origFk.Value] = bytes;

            uint assignedFk = origFk.Value;
            if (anyIsolated)
            {
                assignedFk = RegisterOverlayOrReuse(ctx, origFk.Value, "g1t", bytes);
                if (assignedFk != origFk.Value)
                    fkRemap[origFk.Value] = assignedFk;
            }
            else
            {
                WriteClassicRedirect(ctx, modNumber, labelSlot, origFk.Value, "g1t", bytes, modRedirects, modRedirectRelBase);
            }
            registeredG1ts.Add((g1t, assignedFk));
        }

        // Handle CeTextures & MatTextures before writing Material/*.ktid and SLOT.ktid so OID collisions remap cleanly
        var ceOidRemap = new Dictionary<uint, uint>();
        var matOidRemap = new Dictionary<uint, uint>();
        var handledCeTexOids = new HashSet<uint>();
        var handledMatTexOids = new HashSet<uint>();

        foreach (var dp in mod.DokPatches)
        {
            foreach (var tb in dp.CeTextures)
            {
                uint g1tFk = fkRemap.GetValueOrDefault(tb.G1tFileKtid, tb.G1tFileKtid);
                EnsureTexContext(ctx, ce, tb.Oid, g1tFk, anyIsolated, ceOidRemap, Doa6SingletonSet.CeFk);
                handledCeTexOids.Add(tb.Oid);
            }
            foreach (var tb in dp.MatTextures)
            {
                uint g1tFk = fkRemap.GetValueOrDefault(tb.G1tFileKtid, tb.G1tFileKtid);
                EnsureTexContext(ctx, mat, tb.Oid, g1tFk, anyIsolated, matOidRemap, Doa6SingletonSet.MatEditorFk);
                handledMatTexOids.Add(tb.Oid);
            }
        }

        // Synthesize T_TexCtx entries for custom named .g1t files referenced by .ktid files without DokPatch entries
        foreach (var (g1t, assignedFk) in registeredG1ts)
        {
            if (g1t.ExplicitHexId.HasValue)
                continue;
            string stem = Path.GetFileNameWithoutExtension(g1t.FileName);
            if (string.IsNullOrWhiteSpace(stem))
                continue;

            var candidateOids = new HashSet<uint>
            {
                KatanaHash.HashRaw($"CE1ResourceStaticTexture\uFF3B{stem}\uFF3D"),
            };
            foreach (var (baseSlot, _, _) in slotTargets)
            {
                if (!stem.StartsWith(baseSlot + "_", StringComparison.OrdinalIgnoreCase))
                    candidateOids.Add(KatanaHash.HashRaw($"CE1ResourceStaticTexture\uFF3B{baseSlot}_{stem}\uFF3D"));
            }

            foreach (uint candOid in candidateOids)
            {
                if (referencedSlotKtidOids.Contains(candOid) && handledCeTexOids.Add(candOid))
                    EnsureTexContext(ctx, ce, candOid, assignedFk, anyIsolated, ceOidRemap, Doa6SingletonSet.CeFk);
                if (referencedMatKtidOids.Contains(candOid) && handledMatTexOids.Add(candOid))
                    EnsureTexContext(ctx, mat, candOid, assignedFk, anyIsolated, matOidRemap, Doa6SingletonSet.MatEditorFk);
            }
        }

        foreach (var kt in extraKtidFiles)
        {
            var bytes = File.ReadAllBytes(kt.FullPath);
            if (matOidRemap.Count > 0)
                bytes = RemapKtidBytes(bytes, matOidRemap);

            uint? origFk = kt.ComputedFileKtid;
            if (!origFk.HasValue)
            {
                // Also match against DokPatch NewMaterial.Name -> R_KTID［name］
                foreach (var dp in mod.DokPatches)
                {
                    foreach (var nm in dp.NewMaterials)
                    {
                        if (Path.GetFileNameWithoutExtension(kt.FileName).Equals(nm.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            origFk = nm.KtidFileKtid;
                            break;
                        }
                    }
                }
            }
            if (!origFk.HasValue) continue;
            modRawByOrigFk[origFk.Value] = bytes;

            if (anyIsolated)
            {
                uint assignedFk = RegisterOverlayOrReuse(ctx, origFk.Value, "ktid", bytes);
                if (assignedFk != origFk.Value)
                    fkRemap[origFk.Value] = assignedFk;
            }
            else
            {
                WriteClassicRedirect(ctx, modNumber, labelSlot, origFk.Value, "ktid", bytes, modRedirects, modRedirectRelBase);
            }
        }

        foreach (var oth in otherCustomFiles)
        {
            if (!oth.ExplicitHexId.HasValue) continue;
            var extNoDot = oth.ExtensionLower.TrimStart('.');
            if (!AssetTypes.TryGetTypeKtid(extNoDot, out _)) continue;
            var bytes = File.ReadAllBytes(oth.FullPath);
            if (anyIsolated)
            {
                uint assignedFk = RegisterOverlayOrReuse(ctx, oth.ExplicitHexId.Value, extNoDot, bytes);
                if (assignedFk != oth.ExplicitHexId.Value)
                    fkRemap[oth.ExplicitHexId.Value] = assignedFk;
            }
            else
            {
                WriteClassicRedirect(ctx, modNumber, labelSlot, oth.ExplicitHexId.Value, extNoDot, bytes, modRedirects, modRedirectRelBase);
            }
        }

        // 2 & 3. Apply per-slot DokPatch NewMaterials, fallback .mtl new materials, and companion files.
        for (int slotIdx = 0; slotIdx < slotTargets.Count; slotIdx++)
        {
            var (baseSlot, targetSlotName, isIsolated) = slotTargets[slotIdx];
            uint targetCosOid = FindCostumeOid(ctx.Doks[Doa6SingletonSet.ScnDbFk], targetSlotName);
            var cs = ce1.Find(targetCosOid) ?? throw new InvalidDataException($"Missing CS 0x{targetCosOid:X8} for {targetSlotName}");
            uint mcOid = cs.ReadU32(Doa6SingletonSet.P_Cs_Motor);
            var mc = ce1.Find(mcOid) ?? throw new InvalidDataException($"Missing MC 0x{mcOid:X8}");
            uint dmOid = mc.ReadU32(Doa6SingletonSet.P_Mc_Dm);
            var dm = ce.Find(dmOid) ?? throw new InvalidDataException($"Missing DM 0x{dmOid:X8}");

            uint dmTbcOid = dm.ReadU32(Doa6SingletonSet.P_Dm_TbcObj);
            var dmTbc = dmTbcOid != 0 ? ce.Find(dmTbcOid) : null;
            uint dmBaseKtidFk = dmTbc?.ReadU32(Doa6SingletonSet.P_Tbc_Ktid) ?? 0;

            var slotCompanions = companionsByBaseSlot[baseSlot];
            var appliedMatHashes = new HashSet<uint>();
            foreach (var dp in mod.DokPatches)
            {
                bool matchesThisSlot = !string.IsNullOrWhiteSpace(dp.SlotName)
                    ? dp.SlotName.Trim().Equals(baseSlot, StringComparison.OrdinalIgnoreCase)
                    : (slotIdx == 0 || baseSlot.Equals(labelSlot, StringComparison.OrdinalIgnoreCase));
                if (!matchesThisSlot)
                    continue;

                foreach (var nm in dp.NewMaterials)
                {
                    uint resolvedKtidFk = fkRemap.GetValueOrDefault(nm.KtidFileKtid, nm.KtidFileKtid);
                    string? tplSlotName = !string.IsNullOrWhiteSpace(nm.TemplateSlotName) ? nm.TemplateSlotName : dp.TemplateSlotName;
                    int tplSlot = nm.TemplateMaterialSlot ?? dp.TemplateMaterialSlot;
                    uint tplMiOid = nm.TemplateMiOid != 0 ? nm.TemplateMiOid : dp.TemplateMiOid;

                    ApplyNewMaterial(ctx, cs, mc, baseSlot, nm.NameHash, resolvedKtidFk, tplSlotName, tplSlot, tplMiOid, isIsolated);
                    appliedMatHashes.Add(nm.NameHash);
                }
            }

            // Fallback for mods modifying <SLOT>.mtl + adding Material/<name>.ktid WITHOUT a dokpatch.json
            if (slotCompanions.TryGetValue(".mtl", out var mtlFileEntry))
            {
                var mtlBytes = File.ReadAllBytes(mtlFileEntry.FullPath);
                var mtl = MtlFile.Parse(mtlBytes);
                var curNames = new HashSet<uint>(mc.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr));
                foreach (var (nameHash, _) in mtl.Names)
                {
                    if (curNames.Contains(nameHash) || appliedMatHashes.Contains(nameHash))
                        continue;

                    // Try matching one of extraKtidFiles by KatanaHash.HashRaw(stem) == nameHash
                    uint matchedKtidFk = 0;
                    foreach (var kt in extraKtidFiles)
                    {
                        string stem = Path.GetFileNameWithoutExtension(kt.FileName);
                        if (KatanaHash.HashRaw(stem) == nameHash && kt.ComputedFileKtid.HasValue)
                        {
                            matchedKtidFk = fkRemap.GetValueOrDefault(kt.ComputedFileKtid.Value, kt.ComputedFileKtid.Value);
                            break;
                        }
                    }
                    if (matchedKtidFk != 0)
                    {
                        ApplyNewMaterial(ctx, cs, mc, baseSlot, nameHash, matchedKtidFk, null, 0, 0, isIsolated);
                        appliedMatHashes.Add(nameHash);
                    }
                }
            }

            // Apply Slot companion files (.g1m, .grp, .mtl, .oidex, .ktid, .swg, .rigbin, .mud, .oid)
            foreach (var (ext, entry) in slotCompanions)
            {
                var bytes = File.ReadAllBytes(entry.FullPath);
                if (isIsolated)
                {
                    switch (ext)
                    {
                        case ".g1m":
                            UpdatePrivateOrRedirectedSlotAsset(ctx, modNumber, baseSlot, dm.ReadU32(Doa6SingletonSet.P_Dm_G1m), "g1m", bytes, modRedirects, modRedirectRelBase);
                            break;
                        case ".grp":
                            UpdatePrivateOrRedirectedSlotAsset(ctx, modNumber, baseSlot, dm.ReadU32(Doa6SingletonSet.P_Dm_Grp), "grp", bytes, modRedirects, modRedirectRelBase);
                            break;
                        case ".mtl":
                            UpdatePrivateOrRedirectedSlotAsset(ctx, modNumber, baseSlot, dm.ReadU32(Doa6SingletonSet.P_Dm_Mtl), "mtl", bytes, modRedirects, modRedirectRelBase);
                            break;
                        case ".oidex":
                            UpdatePrivateOrRedirectedSlotAsset(ctx, modNumber, baseSlot, dm.ReadU32(Doa6SingletonSet.P_Dm_Oidex), "oidex", bytes, modRedirects, modRedirectRelBase);
                            break;
                        case ".ktid":
                            if (dmBaseKtidFk != 0)
                            {
                                var mergedKtid = MergeBaseSlotKtid(ctx, baseSlot, dmBaseKtidFk, bytes, ceOidRemap);
                                UpdatePrivateOrRedirectedSlotAsset(ctx, modNumber, baseSlot, dmBaseKtidFk, "ktid", mergedKtid, modRedirects, modRedirectRelBase);
                            }
                            break;
                        case ".swg":
                        case ".rigbin":
                        case ".mud":
                        {
                            uint propKtid = ext switch
                            {
                                ".swg" => P_Dm_Swg,
                                ".rigbin" => P_Dm_Rigbin,
                                _ => P_Dm_Mud,
                            };
                            uint curFk = dm.ReadU32(propKtid);
                            uint newFk = AllocFk(ctx);
                            RegisterNewVanillaOverlayAsset(ctx, newFk, ext.TrimStart('.'), bytes, curFk != 0 ? curFk : null);
                            dm.SetOrAddU32(propKtid, 5u, newFk);
                            ctx.DirtyDoks.Add(Doa6SingletonSet.CeFk);
                            break;
                        }
                        case ".oid":
                            if (KatanaHash.TryResolveFileKtid($"{baseSlot}.oid", out uint oidFk, out _, out _) &&
                                ctx.OverlayRdb.Find(oidFk) is not null)
                            {
                                WriteClassicRedirect(ctx, modNumber, baseSlot, oidFk, "oid", bytes, modRedirects, modRedirectRelBase);
                            }
                            break;
                    }
                }
                else
                {
                    uint canonicalFk = ext switch
                    {
                        ".g1m" => dm.ReadU32(Doa6SingletonSet.P_Dm_G1m),
                        ".grp" => dm.ReadU32(Doa6SingletonSet.P_Dm_Grp),
                        ".mtl" => dm.ReadU32(Doa6SingletonSet.P_Dm_Mtl),
                        ".oidex" => dm.ReadU32(Doa6SingletonSet.P_Dm_Oidex),
                        ".ktid" => dmBaseKtidFk != 0 ? dmBaseKtidFk : (KatanaHash.TryResolveFileKtid($"{baseSlot}.ktid", out var kf, out _, out _) ? kf : 0),
                        ".swg" => dm.ReadU32(P_Dm_Swg) is uint sw && sw != 0 ? sw : (KatanaHash.TryResolveFileKtid($"{baseSlot}.swg", out var sf, out _, out _) ? sf : 0),
                        ".rigbin" => dm.ReadU32(P_Dm_Rigbin) is uint rb && rb != 0 ? rb : (KatanaHash.TryResolveFileKtid($"{baseSlot}.rigbin", out var rbf, out _, out _) ? rbf : 0),
                        ".mud" => dm.ReadU32(P_Dm_Mud) is uint md && md != 0 ? md : (KatanaHash.TryResolveFileKtid($"{baseSlot}.mud", out var mdf, out _, out _) ? mdf : 0),
                        ".oid" => KatanaHash.TryResolveFileKtid($"{baseSlot}.oid", out var ofk, out _, out _) ? ofk : 0,
                        _ => 0,
                    };
                    if (canonicalFk != 0)
                    {
                        if (ext == ".ktid" && ceOidRemap.Count > 0)
                            bytes = RemapKtidBytes(bytes, ceOidRemap);
                        WriteClassicRedirect(ctx, modNumber, baseSlot, canonicalFk, ext.TrimStart('.'), bytes, modRedirects, modRedirectRelBase);
                    }
                }
            }
        }

        WriteTsv(modRedirectsPath, modRedirects);
        UpdateGeneratedModIni(genModDir, mod);
    }

    private static void EnsureTexContext(
        SetContext ctx,
        SingletonDb db,
        uint desiredOid,
        uint g1tFk,
        bool isIsolated,
        Dictionary<uint, uint> oidRemap,
        uint dokFk)
    {
        var existing = db.Find(desiredOid);
        if (existing is null)
        {
            var tpl = FindAnyTexContext(db)
                      ?? throw new InvalidDataException($"No T_TexCtx template found in DB 0x{dokFk:X8}");
            var clone = tpl.Clone(desiredOid);
            clone.SetU32(Doa6SingletonSet.P_Tex_G1t, g1tFk);
            db.Insert(clone);
            ctx.DirtyDoks.Add(dokFk);
            return;
        }

        uint currentG1t = existing.ReadU32(Doa6SingletonSet.P_Tex_G1t);
        if (currentG1t == g1tFk)
            return;

        if (isIsolated)
        {
            uint newOid = AllocGlobalOid(ctx);
            var clone = existing.Clone(newOid);
            clone.SetU32(Doa6SingletonSet.P_Tex_G1t, g1tFk);
            db.Insert(clone);
            oidRemap[desiredOid] = newOid;
            ctx.DirtyDoks.Add(dokFk);
        }
        else
        {
            existing.SetU32(Doa6SingletonSet.P_Tex_G1t, g1tFk);
            ctx.DirtyDoks.Add(dokFk);
        }
    }

    private static IdokRecord? TryResolveCrossSlotMbe(
        SetContext ctx,
        string? tplSlotName,
        int matSlotIdx)
    {
        if (string.IsNullOrWhiteSpace(tplSlotName) || matSlotIdx < 0)
            return null;
        try
        {
            var scn = ctx.Doks[Doa6SingletonSet.ScnDbFk];
            var ce1 = ctx.Doks[Doa6SingletonSet.Ce1CommonFk];
            var mat = ctx.Doks[Doa6SingletonSet.MatEditorFk];
            uint tplCosOid = FindCostumeOid(scn, tplSlotName);
            var tplCs = ce1.Find(tplCosOid);
            if (tplCs is null) return null;

            uint tplRsOid = tplCs.ReadU32(Doa6SingletonSet.P_Cs_Motor);
            if (tplRsOid != 0 && ce1.Find(tplRsOid) is { } tplRs)
            {
                var defMis = tplRs.ReadU32Array(PropRsDefaultMis);
                if (matSlotIdx < defMis.Length && mat.Find(defMis[matSlotIdx]) is { IsIdok: true } m1)
                    return m1;
                var mrnh = tplRs.ReadU32Array(Doa6SingletonSet.P_Mc_Mrnh);
                if (matSlotIdx * 2 + 1 < mrnh.Length && mat.Find(mrnh[matSlotIdx * 2 + 1]) is { IsIdok: true } m2)
                    return m2;
            }
            var csMi = tplCs.ReadU32Array(Doa6SingletonSet.P_Cs_Mi);
            if (matSlotIdx < csMi.Length && mat.Find(csMi[matSlotIdx]) is { IsIdok: true } m3)
                return m3;
        }
        catch { /* fall through */ }
        return null;
    }

    private static void ApplyNewMaterial(
        SetContext ctx,
        IdokRecord cs,
        IdokRecord mc,
        string targetSlotName,
        uint nameHash,
        uint ktidFk,
        string? templateSlotName,
        int templateMaterialSlot,
        uint fallbackTemplateMiOid,
        bool isIsolated)
    {
        var mat = ctx.Doks[Doa6SingletonSet.MatEditorFk];
        var nameArr = mc.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr);
        var mrnh = mc.ReadU32Array(Doa6SingletonSet.P_Mc_Mrnh);
        int cvn = (int)cs.ReadU32(Doa6SingletonSet.P_Cs_Cvn);
        var mi = cs.ReadU32Array(Doa6SingletonSet.P_Cs_Mi);

        int existingSlot = Array.IndexOf(nameArr, nameHash);
        if (existingSlot >= 0)
        {
            // Material name already exists (e.g. live root.rdb already patched by Kashira before isolation)
            uint existingMbe = 0;
            for (int i = 0; i + 1 < mrnh.Length; i += 2)
            {
                if (mrnh[i] == nameHash)
                {
                    existingMbe = mrnh[i + 1];
                    break;
                }
            }
            if (existingMbe == 0 && existingSlot < mi.Length)
                existingMbe = mi[existingSlot];

            var mbe = existingMbe != 0 ? mat.Find(existingMbe) : null;
            if (mbe is not null)
            {
                uint tbcOid = mbe.ReadU32(Doa6SingletonSet.P_Dm_TbcObj);
                var tbc = tbcOid != 0 ? mat.Find(tbcOid) : null;
                if (tbc is not null && tbc.ReadU32(Doa6SingletonSet.P_Tbc_Ktid) != ktidFk)
                {
                    tbc.SetU32(Doa6SingletonSet.P_Tbc_Ktid, ktidFk);
                    ctx.DirtyDoks.Add(Doa6SingletonSet.MatEditorFk);
                }
            }
            return;
        }

        int oldSlots = nameArr.Length;
        if (cvn <= 0 && oldSlots > 0)
            cvn = Math.Max(1, mi.Length / oldSlots);

        IdokRecord? tplMbeRec = null;
        if (!string.IsNullOrWhiteSpace(templateSlotName) &&
            !string.Equals(templateSlotName, targetSlotName, StringComparison.OrdinalIgnoreCase))
        {
            tplMbeRec = TryResolveCrossSlotMbe(ctx, templateSlotName, templateMaterialSlot);
        }
        if (tplMbeRec is null && templateMaterialSlot >= 0 && templateMaterialSlot < oldSlots && templateMaterialSlot < mi.Length)
            tplMbeRec = mat.Find(mi[templateMaterialSlot]);
        if (tplMbeRec is null && fallbackTemplateMiOid != 0)
            tplMbeRec = mat.Find(fallbackTemplateMiOid);
        if (tplMbeRec is null && mi.Length > 0)
        {
            uint anyMi = mi.FirstOrDefault(x => x != 0);
            if (anyMi != 0) tplMbeRec = mat.Find(anyMi);
        }
        if (tplMbeRec is null && !string.IsNullOrWhiteSpace(templateSlotName))
            tplMbeRec = TryResolveCrossSlotMbe(ctx, templateSlotName, templateMaterialSlot);
        if (tplMbeRec is null)
            tplMbeRec = mat.Records.FirstOrDefault(r => r.IsIdok && r.Type == Doa6SingletonSet.T_Mbe && r.Prop(Doa6SingletonSet.P_Dm_TbcObj) is not null);

        var tplMbe = tplMbeRec
                     ?? throw new InvalidDataException($"Template MBE missing in MaterialEditor (tplSlot={templateSlotName}[{templateMaterialSlot}])");
        uint tplTbcOid = tplMbe.ReadU32(Doa6SingletonSet.P_Dm_TbcObj);
        var tplTbc = mat.Find(tplTbcOid)
                     ?? throw new InvalidDataException($"Template TBC 0x{tplTbcOid:X8} missing in MaterialEditor");

        uint newTbcOid = AllocGlobalOid(ctx);
        var newTbc = tplTbc.Clone(newTbcOid);
        newTbc.SetU32(Doa6SingletonSet.P_Tbc_Ktid, ktidFk);
        mat.Insert(newTbc);

        uint newMbeOid = AllocGlobalOid(ctx);
        var newMbe = tplMbe.Clone(newMbeOid);
        newMbe.SetU32(Doa6SingletonSet.P_Dm_TbcObj, newTbcOid);
        mat.Insert(newMbe);

        var newNameArr = new uint[oldSlots + 1];
        Array.Copy(nameArr, newNameArr, oldSlots);
        newNameArr[oldSlots] = nameHash;
        mc.SetU32Array(Doa6SingletonSet.P_Mc_NameArr, newNameArr);

        var newMrnh = new uint[mrnh.Length + 2];
        Array.Copy(mrnh, newMrnh, mrnh.Length);
        newMrnh[mrnh.Length] = nameHash;
        newMrnh[mrnh.Length + 1] = newMbeOid;
        mc.SetU32Array(Doa6SingletonSet.P_Mc_Mrnh, newMrnh);

        int newSlots = oldSlots + 1;
        var newMi = new uint[Math.Max(1, cvn) * newSlots];
        for (int v = 0; v < Math.Max(1, cvn); v++)
        {
            for (int s = 0; s < oldSlots; s++)
            {
                int oldIdx = v * oldSlots + s;
                if (oldIdx < mi.Length)
                    newMi[v * newSlots + s] = mi[oldIdx];
            }
            newMi[v * newSlots + oldSlots] = v == 0 ? newMbeOid : 0u;
        }
        cs.SetU32Array(Doa6SingletonSet.P_Cs_Mi, newMi);

        ctx.DirtyDoks.Add(Doa6SingletonSet.MatEditorFk);
        ctx.DirtyDoks.Add(Doa6SingletonSet.Ce1CommonFk);
    }

    private static byte[] MergeBaseSlotKtid(
        SetContext ctx,
        string baseSlot,
        uint isolatedBaseKtidFk,
        byte[] modKtidBytes,
        Dictionary<uint, uint> ceOidRemap)
    {
        var modPairs = ParseKtidPairs(modKtidBytes);
        var curIsolatedFile = Path.Combine(ctx.SetDir, "vanilla", "data", $"0x{isolatedBaseKtidFk:x8}.file");
        if (!File.Exists(curIsolatedFile))
            return RemapKtidBytes(modKtidBytes, ceOidRemap);

        var curPairs = ParseKtidPairs(ReadUnwrappedSetFile(curIsolatedFile)).ToDictionary(p => p.Index, p => p.Oid);

        Dictionary<uint, uint> vanPairs = new();
        if (KatanaHash.TryResolveFileKtid($"{baseSlot}.ktid", out uint canonicalKtidFk, out _, out _))
        {
            var vanRaw = ctx.LiveReader.ExtractFromBackupOrLive(ctx.GameDir, canonicalKtidFk);
            if (vanRaw is not null)
                vanPairs = ParseKtidPairs(vanRaw).ToDictionary(p => p.Index, p => p.Oid);
        }

        var merged = new SortedDictionary<uint, uint>();
        foreach (var (idx, oid) in modPairs)
        {
            uint remapped = ceOidRemap.GetValueOrDefault(oid, oid);
            if (curPairs.TryGetValue(idx, out uint isolatedOid) &&
                vanPairs.TryGetValue(idx, out uint vanOid) &&
                remapped == vanOid)
            {
                merged[idx] = isolatedOid;
            }
            else
            {
                merged[idx] = remapped;
            }
        }

        var outBytes = new byte[merged.Count * 8];
        int p = 0;
        foreach (var (idx, oid) in merged)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(p), idx);
            BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(p + 4), oid);
            p += 8;
        }
        return outBytes;
    }

    private static uint RegisterOverlayOrReuse(SetContext ctx, uint preferredFk, string extNoDot, byte[] rawPayload)
    {
        string sha = Sha256Hex(rawPayload);
        if (ctx.RegisteredModPayloads.TryGetValue(preferredFk, out var existing))
        {
            if (existing.Sha256 == sha)
                return preferredFk;
            uint newFk = AllocFk(ctx);
            RegisterNewVanillaOverlayAsset(ctx, newFk, extNoDot, rawPayload, null);
            return newFk;
        }

        // If preferredFk isn't yet in overlay/root.rdb -> register under exact preferredFk
        if (ctx.OverlayRdb.Find(preferredFk) is null && !ctx.PendingNewRdbIds.Contains(preferredFk))
        {
            RegisterNewVanillaOverlayAsset(ctx, preferredFk, extNoDot, rawPayload, null);
            return preferredFk;
        }

        // If already in vanilla/data/, compare payload bytes
        var vanillaFilePath = Path.Combine(ctx.SetDir, "vanilla", "data", $"0x{preferredFk:x8}.file");
        if (File.Exists(vanillaFilePath))
        {
            if (Sha256Hex(ReadUnwrappedSetFile(vanillaFilePath)) == sha)
            {
                ctx.RegisteredModPayloads[preferredFk] = (rawPayload, sha);
                return preferredFk;
            }
            uint newFk = AllocFk(ctx);
            RegisterNewVanillaOverlayAsset(ctx, newFk, extNoDot, rawPayload, null);
            return newFk;
        }

        // Check live root.rdb payload (e.g. Kashira already added this FK to live root.rdb)
        var liveRaw = ctx.LiveReader.Extract(preferredFk);
        if (liveRaw is not null && Sha256Hex(liveRaw) == sha)
        {
            // Materialize into vanilla/data too so generated set stays self-contained even if Kashira is toggled off later
            UpdateVanillaOverlayAsset(ctx, preferredFk, extNoDot, rawPayload);
            ctx.RegisteredModPayloads[preferredFk] = (rawPayload, sha);
            return preferredFk;
        }

        uint alloc = AllocFk(ctx);
        RegisterNewVanillaOverlayAsset(ctx, alloc, extNoDot, rawPayload, null);
        return alloc;
    }

    private static void RegisterNewVanillaOverlayAsset(
        SetContext ctx,
        uint fk,
        string extNoDot,
        byte[] rawPayload,
        uint? prefixTemplateFk)
    {
        if (!AssetTypes.TryGetTypeKtid(extNoDot, out uint typeKtid))
            throw new InvalidOperationException($"Unsupported extension '{extNoDot}' for 0x{fk:X8}");

        var templateEntry = ctx.OverlayRdb.FindByType(typeKtid)
                            ?? throw new InvalidDataException($"No RDB template entry for type 0x{typeKtid:X8} ({extNoDot})");
        var metaEntry = (prefixTemplateFk.HasValue ? ctx.OverlayRdb.Find(prefixTemplateFk.Value) : null) ?? templateEntry;

        byte[] prefix = SliceTemplatePrefixFromRdb(ctx.OverlayRdb, metaEntry);

        var container = BuildUncompressedContainer(rawPayload, prefix, fk);
        var relVanilla = $"vanilla/data/0x{fk:x8}.file";
        var fullVanilla = Path.Combine(ctx.SetDir, relVanilla.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullVanilla)!);
        File.WriteAllBytes(fullVanilla, container);

        var rdbBlob = ctx.OverlayRdb.BuildClonedEntry(
            metaEntry, fk, metaEntry.FdataId, metaEntry.FdataOffset, container.Length, rawPayload.Length);
        int metaStart = (int)(metaEntry.EntrySize - metaEntry.DataSize);
        BinaryPrimitives.WriteUInt16LittleEndian(rdbBlob.AsSpan(metaStart), ExternalExtFlag);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbBlob.AsSpan(0x2C), (metaEntry.Flags & ~(0x3Fu << 20)) | ExternalOverlayFlags);

        if (ctx.PendingNewRdbIds.Add(fk))
            ctx.PendingNewRdbEntries.Add((fk, rdbBlob));

        string sha = Sha256Hex(rawPayload);
        ctx.VanillaTsv[$"fdata_package/data/0x{fk:x8}.file"] = relVanilla;
        ctx.DepSha[fk] = sha;
        ctx.RegisteredModPayloads[fk] = (rawPayload, sha);
    }

    private static void UpdatePrivateOrRedirectedSlotAsset(
        SetContext ctx,
        int modNumber,
        string baseSlot,
        uint fk,
        string extNoDot,
        byte[] rawPayload,
        Dictionary<string, string> modRedirects,
        string modRedirectRelBase)
    {
        if (fk == 0) return;

        // If this FK exists in manifest.assets for this mod (e.g. anchor redirect 0x0fa9000e), keep redirects consistent too
        UpdateVanillaOverlayAsset(ctx, fk, extNoDot, rawPayload);

        string key = $"fdata_package/data/0x{fk:x8}.file";
        if (modRedirects.TryGetValue(key, out var targetRel) &&
            !targetRel.StartsWith("vanilla/", StringComparison.OrdinalIgnoreCase))
        {
            WriteClassicRedirect(ctx, modNumber, baseSlot, fk, extNoDot, rawPayload, modRedirects, modRedirectRelBase);
        }
        else
        {
            string idHex = $"0x{fk:x}";
            string sha = Sha256Hex(rawPayload);
            foreach (var node in ctx.Manifest["assets"]!.AsArray())
            {
                if (node!["mod"]!.GetValue<int>() == modNumber &&
                    string.Equals(node["id"]!.GetValue<string>(), idHex, StringComparison.OrdinalIgnoreCase))
                {
                    node["payload_sha256"] = sha;
                    node["vanilla_sha256"] = sha;
                }
            }
        }
    }

    private static void UpdateVanillaOverlayAsset(SetContext ctx, uint fk, string extNoDot, byte[] rawPayload)
    {
        string relVanilla = $"vanilla/data/0x{fk:x8}.file";
        string fullVanilla = Path.Combine(ctx.SetDir, relVanilla.Replace('/', Path.DirectorySeparatorChar));
        var existingEntry = ctx.OverlayRdb.Find(fk);
        if (!File.Exists(fullVanilla) && existingEntry is null)
        {
            RegisterNewVanillaOverlayAsset(ctx, fk, extNoDot, rawPayload, null);
            return;
        }

        byte[] prefix = ResolveContainerPrefix(ctx, fk, fullVanilla, existingEntry);

        var container = BuildUncompressedContainer(rawPayload, prefix, fk);
        Directory.CreateDirectory(Path.GetDirectoryName(fullVanilla)!);
        File.WriteAllBytes(fullVanilla, container);

        var e = existingEntry ?? ctx.OverlayRdb.Find(fk);
        if (e is not null)
        {
            UpdateExistingOverlayRdbEntry(ctx.OverlayRdb, e, container.Length, rawPayload.Length);
        }
        else if (!ctx.PendingNewRdbIds.Contains(fk))
        {
            RegisterNewVanillaOverlayAsset(ctx, fk, extNoDot, rawPayload, null);
            return;
        }

        string sha = Sha256Hex(rawPayload);
        ctx.VanillaTsv[$"fdata_package/data/0x{fk:x8}.file"] = relVanilla;
        ctx.DepSha[fk] = sha;
    }

    private static void WriteClassicRedirect(
        SetContext ctx,
        int modNumber,
        string baseSlot,
        uint fk,
        string extNoDot,
        byte[] modPayload,
        Dictionary<string, string> modRedirects,
        string modRedirectRelBase)
    {
        // Ensure vanilla anchor exists in vanilla/data/, vanilla.tsv, and manifest.dependencies
        string key = $"fdata_package/data/0x{fk:x8}.file";
        string relVanilla = $"vanilla/data/0x{fk:x8}.file";
        string fullVanilla = Path.Combine(ctx.SetDir, relVanilla.Replace('/', Path.DirectorySeparatorChar));

        byte[]? vanPayload = null;
        if (File.Exists(fullVanilla))
        {
            vanPayload = ReadUnwrappedSetFile(fullVanilla);
        }
        else if (ctx.OverlayRdb.Find(fk) is not null)
        {
            vanPayload = ctx.LiveReader.Extract(fk);
            if (vanPayload is not null)
                UpdateVanillaOverlayAsset(ctx, fk, extNoDot, vanPayload);
        }
        else
        {
            // Unregistered asset used in classic mode: anchor vanilla slot to modPayload or empty fallback in overlay/root.rdb
            vanPayload = modPayload;
            RegisterNewVanillaOverlayAsset(ctx, fk, extNoDot, vanPayload, null);
        }

        vanPayload ??= modPayload;
        byte[] prefix = ResolveContainerPrefix(ctx, fk, fullVanilla, ctx.OverlayRdb.Find(fk));

        var modContainer = BuildUncompressedContainer(modPayload, prefix, fk);
        string relModFile = $"{modRedirectRelBase}/data/0x{fk:x8}.file";
        string fullModFile = Path.Combine(ctx.SetDir, relModFile.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullModFile)!);
        File.WriteAllBytes(fullModFile, modContainer);

        modRedirects[key] = relModFile;

        string idHex = $"0x{fk:x}";
        string modSha = Sha256Hex(modPayload);
        string vanSha = ctx.DepSha.GetValueOrDefault(fk, Sha256Hex(vanPayload));
        var assets = ctx.Manifest["assets"]!.AsArray();
        bool updated = false;
        foreach (var node in assets)
        {
            if (node!["mod"]!.GetValue<int>() == modNumber &&
                string.Equals(node["id"]!.GetValue<string>(), idHex, StringComparison.OrdinalIgnoreCase))
            {
                node["payload_sha256"] = modSha;
                node["vanilla_sha256"] = vanSha;
                updated = true;
            }
        }
        if (!updated)
        {
            assets.Add(new JsonObject
            {
                ["mod"] = modNumber,
                ["id"] = idHex,
                ["slot"] = baseSlot,
                ["payload_sha256"] = modSha,
                ["vanilla_sha256"] = vanSha,
            });
        }
    }

    private static void UpdateExistingOverlayRdbEntry(RdbFile rdb, RdbEntry e, int containerSize, int payloadSize)
    {
        if (e.DataSize == 0x0D)
        {
            rdb.Redirect(e, e.FdataId, e.FdataOffset, containerSize, payloadSize);
            BinaryPrimitives.WriteUInt16LittleEndian(rdb.Data.AsSpan(e.MetaStart), ExternalExtFlag);
            BinaryPrimitives.WriteUInt32LittleEndian(rdb.Data.AsSpan(e.Pos + 0x2C), (e.Flags & ~(0x3Fu << 20)) | ExternalOverlayFlags);
        }
        else if (e.DataSize == 0x11)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(rdb.Data.AsSpan(e.Pos + 0x18), (ulong)payloadSize);
            BinaryPrimitives.WriteUInt16LittleEndian(rdb.Data.AsSpan(e.MetaStart), ExternalExtFlag);
            BinaryPrimitives.WriteUInt32LittleEndian(rdb.Data.AsSpan(e.MetaStart + 0x0A), (uint)containerSize);
            BinaryPrimitives.WriteUInt32LittleEndian(rdb.Data.AsSpan(e.Pos + 0x2C), (e.Flags & ~(0x3Fu << 20)) | ExternalOverlayFlags);
            e.FileSize = payloadSize;
            e.SizeInCont = containerSize;
        }
    }

    private static byte[] BuildUncompressedContainer(byte[] payload, byte[] templatePrefix, uint fk)
    {
        var container = IdrkBlock.Build(payload, templatePrefix, compress: false, fileKtid: fk);
        if (container.Length >= 0x30)
            BinaryPrimitives.WriteUInt32LittleEndian(container.AsSpan(0x2C), 0u);
        return container;
    }

    private static byte[] ReadExistingContainerPrefix(byte[] containerBytes)
    {
        long total = (long)BinaryPrimitives.ReadUInt64LittleEndian(containerBytes.AsSpan(0x08));
        long comp = (long)BinaryPrimitives.ReadUInt64LittleEndian(containerBytes.AsSpan(0x10));
        int hdrLen = (int)(total - comp);
        if (hdrLen < 0x30 || hdrLen > containerBytes.Length)
            return Array.Empty<byte>();
        var prefix = containerBytes.AsSpan(0, hdrLen).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(0x2C), 0u);
        return prefix;
    }

    private static byte[] ResolveContainerPrefix(SetContext ctx, uint fk, string fullVanilla, RdbEntry? rdbEntry)
    {
        if (File.Exists(fullVanilla))
        {
            var prefix = ReadExistingContainerPrefix(File.ReadAllBytes(fullVanilla));
            if (rdbEntry is null || prefix.Length == (int)(rdbEntry.EntrySize - rdbEntry.DataSize))
                return prefix;
        }
        if (rdbEntry is not null)
            return SliceTemplatePrefixFromRdb(ctx.OverlayRdb, rdbEntry);

        var fallback = new byte[0x38];
        "IDRK0000"u8.CopyTo(fallback);
        BinaryPrimitives.WriteUInt32LittleEndian(fallback.AsSpan(0x24), fk);
        return fallback;
    }

    private static byte[] SliceTemplatePrefixFromRdb(RdbFile rdb, RdbEntry entry)
    {
        int hdrLen = (int)(entry.EntrySize - entry.DataSize);
        // RDB/IDRK entries use 0x38 (56 bytes) for ktid/oid/swg/mtl and larger headers for g1t (88) / g1m (136);
        // never pad 56-byte headers to IdrkBlock.HeaderSize (88), or container/RDB header lengths diverge.
        if (hdrLen < 0x30)
        {
            var def = new byte[0x38];
            int avail = Math.Min(0x38, hdrLen);
            if (avail > 0) Array.Copy(rdb.Data, entry.Pos, def, 0, avail);
            "IDRK0000"u8.CopyTo(def);
            BinaryPrimitives.WriteUInt32LittleEndian(def.AsSpan(0x28), entry.TypeInfoKtid);
            BinaryPrimitives.WriteUInt32LittleEndian(def.AsSpan(0x2C), 0u);
            return def;
        }
        var prefix = new byte[hdrLen];
        Array.Copy(rdb.Data, entry.Pos, prefix, 0, hdrLen);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(0x2C), 0u);
        return prefix;
    }

    private static byte[] ReadUnwrappedSetFile(string path)
    {
        var raw = File.ReadAllBytes(path);
        long comp = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0x10));
        long uncomp = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0x18));
        if (comp == uncomp)
            return raw.AsSpan(raw.Length - (int)uncomp, (int)uncomp).ToArray();
        return IdrkBlock.Extract(raw, 0);
    }

    private static IdokRecord? FindAnyTexContext(SingletonDb db) =>
        db.Records.FirstOrDefault(r => r.IsIdok && r.Type == Doa6SingletonSet.T_TexCtx);

    private static uint FindCostumeOid(SingletonDb scn, string slotName)
    {
        foreach (var root in scn.Records)
        {
            if (!root.IsIdok || root.Type != Doa6SingletonSet.T_ScnRoot) continue;
            var blob = root.Prop(Doa6SingletonSet.P_Names)?.Value ?? Array.Empty<byte>();
            var names = SplitAsciiZ(blob);
            var oids = root.ReadU32Array(Doa6SingletonSet.P_CosOids);
            int idx = names.FindIndex(n => string.Equals(n, slotName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx < oids.Length)
                return oids[idx];
        }
        throw new KeyNotFoundException($"Slot '{slotName}' not found in scndb");
    }

    private static List<string> SplitAsciiZ(ReadOnlySpan<byte> blob)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < blob.Length; i++)
        {
            if (blob[i] != 0) continue;
            if (i > start)
                list.Add(System.Text.Encoding.ASCII.GetString(blob.Slice(start, i - start)));
            start = i + 1;
        }
        if (start < blob.Length)
            list.Add(System.Text.Encoding.ASCII.GetString(blob.Slice(start)));
        return list;
    }

    private static uint AllocFk(SetContext ctx)
    {
        while (ctx.OverlayRdb.Find(ctx.NextFk) is not null || ctx.PendingNewRdbIds.Contains(ctx.NextFk))
            ctx.NextFk++;
        return ctx.NextFk++;
    }

    private static uint AllocGlobalOid(SetContext ctx)
    {
        while (ctx.Doks.Values.Any(d => d.Contains(ctx.NextOid)))
            ctx.NextOid++;
        return ctx.NextOid++;
    }

    private static List<(uint Index, uint Oid)> ParseKtidPairs(byte[] bytes)
    {
        var list = new List<(uint, uint)>(bytes.Length / 8);
        for (int i = 0; i + 8 <= bytes.Length; i += 8)
        {
            list.Add((
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 4))));
        }
        return list;
    }

    private static byte[] RemapKtidBytes(byte[] bytes, Dictionary<uint, uint> oidRemap)
    {
        var outBuf = (byte[])bytes.Clone();
        for (int i = 0; i + 8 <= outBuf.Length; i += 8)
        {
            uint oid = BinaryPrimitives.ReadUInt32LittleEndian(outBuf.AsSpan(i + 4));
            if (oidRemap.TryGetValue(oid, out uint newOid))
                BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(i + 4), newOid);
        }
        return outBuf;
    }

    private static void UpdateGeneratedModIni(string genModDir, DiscoveredLayer2Mod mod)
    {
        if (mod.IniData is null) return;

        string genModIniPath = Path.Combine(genModDir, "mod.ini");
        if (!File.Exists(genModIniPath)) return;

        var sections = ParseOrderedIni(genModIniPath);
        bool changed = false;

        string? pmEnabled = GetOrderedIniValue(sections, "PrivateModel", "enabled");
        bool hasPrivateModel = string.Equals(pmEnabled?.Trim().Trim('"', '\''), "1", StringComparison.Ordinal);

        foreach (var secName in new[] { "Face", "Hair" })
        {
            if (mod.ModType.Equals(secName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!mod.IniData.TryGetValue(secName, out var srcSec) || srcSec.Count == 0)
                continue;

            bool hasWork = srcSec.TryGetValue("work", out var rawW) && !string.IsNullOrWhiteSpace(rawW);
            bool hasExtraKeys = srcSec.Keys.Any(k => !k.Equals("slot", StringComparison.OrdinalIgnoreCase));
            if (!hasWork && !hasExtraKeys)
                continue;

            var targetSec = GetOrAddOrderedSection(sections, secName);
            foreach (var kv in srcSec)
            {
                if (!targetSec.TryGetValue(kv.Key, out var curVal) || !string.Equals(curVal, kv.Value, StringComparison.Ordinal))
                {
                    targetSec[kv.Key] = kv.Value;
                    changed = true;
                }
            }

            if (hasPrivateModel &&
                srcSec.TryGetValue("slot", out var rawSlot) &&
                srcSec.TryGetValue("work", out var rawWork))
            {
                string trimmedSlot = rawSlot.Trim().Trim('"', '\'').Trim();
                string trimmedWork = rawWork.Trim().Trim('"', '\'').Trim();
                if (!string.IsNullOrEmpty(trimmedSlot) && !string.IsNullOrEmpty(trimmedWork))
                {
                    string keySuffix = secName.ToLowerInvariant();
                    string srcKey = $"source_{keySuffix}";
                    string wrkKey = $"work_{keySuffix}";
                    string srcHex = $"0x{ResolveSlotOidHash(trimmedSlot):x8}";
                    string wrkHex = $"0x{ResolveSlotOidHash(trimmedWork):x8}";

                    var pmSec = GetOrAddOrderedSection(sections, "PrivateModel");
                    if (!pmSec.TryGetValue(srcKey, out var curSrc) || !string.Equals(curSrc, srcHex, StringComparison.OrdinalIgnoreCase))
                    {
                        pmSec[srcKey] = srcHex;
                        changed = true;
                    }
                    if (!pmSec.TryGetValue(wrkKey, out var curWrk) || !string.Equals(curWrk, wrkHex, StringComparison.OrdinalIgnoreCase))
                    {
                        pmSec[wrkKey] = wrkHex;
                        changed = true;
                    }
                }
            }
        }

        if (mod.IniData.TryGetValue("Aura", out var auraSec) && auraSec.Count > 0)
        {
            var targetAura = GetOrAddOrderedSection(sections, "Aura");
            foreach (var kv in auraSec)
            {
                if (!targetAura.TryGetValue(kv.Key, out var curVal) || !string.Equals(curVal, kv.Value, StringComparison.Ordinal))
                {
                    targetAura[kv.Key] = kv.Value;
                    changed = true;
                }
            }
        }

        if (changed)
            WriteOrderedIni(genModIniPath, sections);
    }

    private static uint ResolveSlotOidHash(string slotOrHex)
    {
        if (KatanaHash.TryParseHexKtid(slotOrHex, out uint parsed))
            return parsed;
        return KatanaHash.HashRaw(slotOrHex);
    }

    private static List<(string Name, Dictionary<string, string> Keys)> ParseOrderedIni(string path)
    {
        var sections = new List<(string Name, Dictionary<string, string> Keys)>();
        Dictionary<string, string>? curKeys = null;
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string secName = line[1..^1].Trim();
                curKeys = sections.FirstOrDefault(s => s.Name.Equals(secName, StringComparison.OrdinalIgnoreCase)).Keys;
                if (curKeys is null)
                {
                    curKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections.Add((secName, curKeys));
                }
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0 || curKeys is null) continue;
            curKeys[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return sections;
    }

    private static Dictionary<string, string> GetOrAddOrderedSection(
        List<(string Name, Dictionary<string, string> Keys)> sections,
        string sectionName)
    {
        foreach (var s in sections)
        {
            if (s.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase))
                return s.Keys;
        }
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        sections.Add((sectionName, dict));
        return dict;
    }

    private static string? GetOrderedIniValue(
        List<(string Name, Dictionary<string, string> Keys)> sections,
        string sectionName,
        string key)
    {
        foreach (var s in sections)
        {
            if (s.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase))
                return s.Keys.TryGetValue(key, out var val) ? val : null;
        }
        return null;
    }

    private static void WriteOrderedIni(string path, List<(string Name, Dictionary<string, string> Keys)> sections)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < sections.Count; i++)
        {
            var (name, keys) = sections[i];
            if (i > 0) sb.AppendLine();
            sb.Append('[').Append(name).AppendLine("]");
            foreach (var kv in keys)
                sb.Append(kv.Key).Append(" = ").AppendLine(kv.Value);
        }
        File.WriteAllText(path, sb.ToString(), Utf8NoBom);
    }

    private static bool IsSlotCompanion(string stem, string slot)
    {
        if (string.IsNullOrEmpty(slot)) return false;
        return stem.Equals(slot, StringComparison.OrdinalIgnoreCase);
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static uint ParseHexU32(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber)
            : uint.Parse(s, System.Globalization.NumberStyles.HexNumber);

    private static Dictionary<string, string> ReadTsvOrdered(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            dict[line[..tab]] = line[(tab + 1)..];
        }
        return dict;
    }

    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static void WriteTsv(string path, Dictionary<string, string> entries)
    {
        var content = entries.Count > 0
            ? string.Join(Environment.NewLine, entries.Select(kv => $"{kv.Key}\t{kv.Value}")) + Environment.NewLine
            : string.Empty;
        File.WriteAllText(path, content, Utf8NoBom);
    }

    private sealed record Layer2Row(int ModNumber, string SlotHashHex, string ModName, string RelRedirectsPath);

    private static List<Layer2Row> ReadLayer2Catalog(string path)
    {
        var list = new List<Layer2Row>();
        int num = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            num++;
            list.Add(new Layer2Row(num, parts[0], parts[1], parts[2]));
        }
        return list;
    }

    private sealed record PrivateModelRow(int Mod, string Slot, string Status, Dictionary<string, string> Models);

    private static Dictionary<int, PrivateModelRow> ReadPrivateModels(string path)
    {
        var dict = new Dictionary<int, PrivateModelRow>();
        if (!File.Exists(path)) return dict;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            int modNum = item.GetProperty("mod").GetInt32();
            string slot = item.GetProperty("slot").GetString() ?? "";
            string status = item.GetProperty("status").GetString() ?? "";
            var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("models", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mObj.EnumerateObject())
                    models[prop.Name] = prop.Value.GetString() ?? "";
            }
            dict[modNum] = new PrivateModelRow(modNum, slot, status, models);
        }
        return dict;
    }
}
