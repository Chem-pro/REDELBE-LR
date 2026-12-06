using System.Buffers.Binary;
using System.Text;
using Kashira.Core.Formats;

namespace Kashira.Core.Doa6;

/// <summary>
/// Merges one or more <see cref="DokPatch"/> JSON deltas into a pristine <see cref="Doa6SingletonSet"/>
/// (extracted from the current/updated game files).
///
/// Order: pass patches from lowest priority to highest priority so higher-priority mods override
/// lower-priority mods on identical texture OIDs or material name hashes, while independent mods
/// merge cleanly into the same CharacterEditor, MaterialEditor, and CE1CommonResource databases.
/// </summary>
public static class DokPatchApplier
{
    private const uint PropRsDefaultMis = 0x5EDA237Eu;
    private const uint PropTbcFlag      = 0x8D16812Du;
    private const uint PropTexFlag      = 0x00200571u;

    public static void ApplyAll(Doa6SingletonSet set, IReadOnlyList<DokPatch> patchesLowestFirst)
    {
        foreach (var patch in patchesLowestFirst)
            ApplyOne(set, patch);
    }

    public static void ApplyOne(Doa6SingletonSet set, DokPatch patch)
    {
        // 1. CharacterEditor (0xB290631C) static texture records
        foreach (var tex in patch.CeTextures)
        {
            if (UpsertStaticTexture(set.Ce, tex.Oid, tex.G1tFileKtid))
                set.MarkDirty(Doa6SingletonSet.CeFk);
        }

        // 2. MaterialEditor (0xD956E4A2) static texture records
        foreach (var tex in patch.MatTextures)
        {
            if (UpsertStaticTexture(set.MatEditor, tex.Oid, tex.G1tFileKtid))
                set.MarkDirty(Doa6SingletonSet.MatEditorFk);
        }

        // 3. New materials -> MaterialEditor (TBC + MBE) + CE1CommonResource (RenderSetting + CharacterSetting)
        if (patch.NewMaterials.Count == 0)
            return;

        uint cosOid = ResolveCostumeOid(set, patch);
        var csRec = set.Ce1Common.Find(cosOid)
            ?? throw new KeyNotFoundException($"CharacterSetting 0x{cosOid:X8} ('{patch.SlotName}') not found in CE1CommonResource.");

        uint rsOid = csRec.ReadU32(Doa6SingletonSet.P_Cs_Motor);
        if (rsOid == 0) rsOid = patch.RenderSettingOid;
        var rsRec = set.Ce1Common.Find(rsOid)
            ?? throw new KeyNotFoundException($"RenderSetting 0x{rsOid:X8} ('{patch.SlotName}') not found in CE1CommonResource.");

        uint[] curNameHashes = rsRec.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr);
        uint[] curDefaultMis = rsRec.ReadU32Array(PropRsDefaultMis);
        uint[] curPairs      = rsRec.ReadU32Array(Doa6SingletonSet.P_Mc_Mrnh);
        uint[] curCsMi       = csRec.ReadU32Array(Doa6SingletonSet.P_Cs_Mi);
        int    curPalCount   = (int)csRec.ReadU32(Doa6SingletonSet.P_Cs_Cvn);

        int oldSlotCount = curNameHashes.Length > 0 ? curNameHashes.Length
                         : curDefaultMis.Length > 0 ? curDefaultMis.Length
                         : curPairs.Length >= 2 ? curPairs.Length / 2
                         : 0;

        var addedPairs = new List<(uint NameHash, uint MiOid)>();
        foreach (var mat in patch.NewMaterials)
        {
            // If this material nameHash is already present on this slot (e.g., from a lower-priority mod
            // or a game update), update its TBC ktid in place instead of appending a duplicate slot.
            uint existingMi = FindExistingMiForNameHash(curNameHashes, curDefaultMis, curPairs, mat.NameHash);
            if (existingMi != 0 && TryUpdateExistingMaterialKtid(set.MatEditor, existingMi, mat.KtidFileKtid))
            {
                set.MarkDirty(Doa6SingletonSet.MatEditorFk);
                continue;
            }

            var templateMbe = ResolveTemplateMbe(set, patch, mat, curDefaultMis, curCsMi);

            uint tbcOid = AllocateHashedOid(set.MatEditor, $"TBC:{mat.Name}:0x{mat.KtidFileKtid:x8}");
            var tbcProps = new List<IdokProp>
            {
                new(5, Doa6SingletonSet.P_Tbc_Ktid, 1, PackU32(mat.KtidFileKtid)),
                new(5, PropTbcFlag, 1, PackU32(0)),
            };
            set.MatEditor.Insert(new IdokRecord(tbcOid, Doa6SingletonSet.T_Tbc, tbcProps));

            uint miOid = AllocateHashedOid(set.MatEditor, $"MI:{mat.Name}:0x{tbcOid:x8}");
            var clonedMbe = templateMbe.Clone(miOid);
            clonedMbe.SetOrAddU32(Doa6SingletonSet.P_Dm_TbcObj, 5, tbcOid);
            set.MatEditor.Insert(clonedMbe);
            set.MarkDirty(Doa6SingletonSet.MatEditorFk);

            addedPairs.Add((mat.NameHash, miOid));
        }

        if (addedPairs.Count == 0)
            return;

        // Patch RenderSetting (CE1MotorCharacter)
        if (rsRec.Prop(Doa6SingletonSet.P_Mc_Mrnh) is not null)
        {
            var nextPairs = new uint[curPairs.Length + addedPairs.Count * 2];
            curPairs.CopyTo(nextPairs, 0);
            int off = curPairs.Length;
            foreach (var (nameHash, miOid) in addedPairs)
            {
                nextPairs[off++] = nameHash;
                nextPairs[off++] = miOid;
            }
            rsRec.SetU32Array(Doa6SingletonSet.P_Mc_Mrnh, nextPairs);
        }

        if (rsRec.Prop(Doa6SingletonSet.P_Mc_NameArr) is not null)
        {
            var nextHashes = new uint[curNameHashes.Length + addedPairs.Count];
            curNameHashes.CopyTo(nextHashes, 0);
            for (int i = 0; i < addedPairs.Count; i++)
                nextHashes[curNameHashes.Length + i] = addedPairs[i].NameHash;
            rsRec.SetU32Array(Doa6SingletonSet.P_Mc_NameArr, nextHashes);
        }

        if (rsRec.Prop(PropRsDefaultMis) is not null)
        {
            var nextDefaultMis = new uint[curDefaultMis.Length + addedPairs.Count];
            curDefaultMis.CopyTo(nextDefaultMis, 0);
            for (int i = 0; i < addedPairs.Count; i++)
                nextDefaultMis[curDefaultMis.Length + i] = addedPairs[i].MiOid;
            rsRec.SetU32Array(PropRsDefaultMis, nextDefaultMis);
        }

        // Patch CharacterSetting (ColorVariationNum + widened MI[] array)
        if (curPalCount == 0)
            csRec.SetU32(Doa6SingletonSet.P_Cs_Cvn, 1u);

        if (csRec.Prop(Doa6SingletonSet.P_Cs_Mi) is not null)
        {
            int newSlotCount = oldSlotCount + addedPairs.Count;
            int palBase = Math.Max(1, curPalCount);
            int actualPals = oldSlotCount > 0 && curCsMi.Length > 0
                ? Math.Max(palBase, curCsMi.Length / oldSlotCount)
                : palBase;

            var widened = new uint[actualPals * newSlotCount];
            for (int pal = 0; pal < actualPals; pal++)
            {
                int srcOff = pal * oldSlotCount;
                int dstOff = pal * newSlotCount;
                int copyCount = oldSlotCount > 0
                    ? Math.Min(oldSlotCount, Math.Max(0, curCsMi.Length - srcOff))
                    : 0;
                if (copyCount > 0)
                    Array.Copy(curCsMi, srcOff, widened, dstOff, copyCount);

                if (pal == 0)
                {
                    for (int k = 0; k < addedPairs.Count; k++)
                        widened[dstOff + oldSlotCount + k] = addedPairs[k].MiOid;
                }
                // Palettes 1..N-1 leave new slots as 0 to inherit palette 0
            }
            csRec.SetU32Array(Doa6SingletonSet.P_Cs_Mi, widened);
        }

        set.MarkDirty(Doa6SingletonSet.Ce1CommonFk);
    }

    private static uint ResolveCostumeOid(Doa6SingletonSet set, DokPatch patch)
    {
        if (!string.IsNullOrWhiteSpace(patch.SlotName))
        {
            try { return set.CostumeOid(patch.SlotName); }
            catch { /* fallback to stored CosOid */ }
        }
        return patch.CosOid;
    }

    private static IdokRecord ResolveTemplateMbe(
        Doa6SingletonSet set,
        DokPatch patch,
        DokPatch.NewMaterial mat,
        uint[] targetDefaultMis,
        uint[] targetCsMi)
    {
        var matEditor = set.MatEditor;
        string? tplSlotName = mat.TemplateSlotName ?? patch.TemplateSlotName;
        int tplSlotIdx      = mat.TemplateMaterialSlot ?? patch.TemplateMaterialSlot;
        uint tplMiOid       = mat.TemplateMiOid != 0 ? mat.TemplateMiOid : patch.TemplateMiOid;

        // 1. If a different template slot (e.g. a Costume .g1m while targeting a Hair .g1m) is specified,
        //    dynamically resolve its material slot from the current/updated game's scndb + CE1CommonResource.
        if (!string.IsNullOrWhiteSpace(tplSlotName) &&
            !string.Equals(tplSlotName, patch.SlotName, StringComparison.OrdinalIgnoreCase))
        {
            if (TryResolveSlotMbe(set, tplSlotName, tplSlotIdx) is { } crossSlotMbe)
                return crossSlotMbe;
        }
        else if (tplSlotIdx >= 0)
        {
            if (tplSlotIdx < targetDefaultMis.Length &&
                matEditor.Find(targetDefaultMis[tplSlotIdx]) is { IsIdok: true } m1)
                return m1;

            if (tplSlotIdx < targetCsMi.Length &&
                matEditor.Find(targetCsMi[tplSlotIdx]) is { IsIdok: true } m2)
                return m2;
        }

        // 2. Fallback to stored TemplateMiOid
        if (tplMiOid != 0 && matEditor.Find(tplMiOid) is { IsIdok: true } m3)
            return m3;

        // 3. Fallback to first MBE with a TBC reference in MaterialEditor
        foreach (var r in matEditor.Records)
        {
            if (r.IsIdok && r.Type == Doa6SingletonSet.T_Mbe && r.Prop(Doa6SingletonSet.P_Dm_TbcObj) is not null)
                return r;
        }

        throw new InvalidOperationException("No fallback MaterialBindEntry (MBE) template found in MaterialEditor.");
    }

    private static IdokRecord? TryResolveSlotMbe(Doa6SingletonSet set, string slotName, int matSlotIdx)
    {
        if (matSlotIdx < 0) return null;
        try
        {
            uint tplCosOid = set.CostumeOid(slotName);
            var tplCs = set.Ce1Common.Find(tplCosOid);
            if (tplCs is null) return null;

            uint tplRsOid = tplCs.ReadU32(Doa6SingletonSet.P_Cs_Motor);
            if (tplRsOid != 0 && set.Ce1Common.Find(tplRsOid) is { } tplRs)
            {
                var defMis = tplRs.ReadU32Array(PropRsDefaultMis);
                if (matSlotIdx < defMis.Length && set.MatEditor.Find(defMis[matSlotIdx]) is { IsIdok: true } m1)
                    return m1;
            }

            var csMi = tplCs.ReadU32Array(Doa6SingletonSet.P_Cs_Mi);
            if (matSlotIdx < csMi.Length && set.MatEditor.Find(csMi[matSlotIdx]) is { IsIdok: true } m2)
                return m2;
        }
        catch { /* fall through to TemplateMiOid / global fallback */ }
        return null;
    }

    private static uint FindExistingMiForNameHash(uint[] nameHashes, uint[] defaultMis, uint[] pairs, uint nameHash)
    {
        for (int i = 0; i < nameHashes.Length; i++)
        {
            if (nameHashes[i] == nameHash && i < defaultMis.Length && defaultMis[i] != 0)
                return defaultMis[i];
        }
        for (int i = 0; i + 1 < pairs.Length; i += 2)
        {
            if (pairs[i] == nameHash && pairs[i + 1] != 0)
                return pairs[i + 1];
        }
        return 0;
    }

    private static bool TryUpdateExistingMaterialKtid(SingletonDb matEditor, uint miOid, uint newKtidFk)
    {
        var miRec = matEditor.Find(miOid);
        if (miRec is not { IsIdok: true }) return false;
        uint tbcOid = miRec.ReadU32(Doa6SingletonSet.P_Dm_TbcObj);
        if (tbcOid == 0) return false;
        var tbcRec = matEditor.Find(tbcOid);
        if (tbcRec is not { IsIdok: true }) return false;
        tbcRec.SetOrAddU32(Doa6SingletonSet.P_Tbc_Ktid, 5, newKtidFk);
        return true;
    }

    private static bool UpsertStaticTexture(SingletonDb dok, uint oid, uint g1tFk)
    {
        var existing = dok.Find(oid);
        if (existing is null)
        {
            var props = new List<IdokProp>
            {
                new(5, Doa6SingletonSet.P_Tex_G1t, 1, PackU32(g1tFk)),
                new(4, PropTexFlag, 1, PackU32(0)),
            };
            dok.Insert(new IdokRecord(oid, Doa6SingletonSet.T_TexCtx, props));
            return true;
        }

        if (!existing.IsIdok) return false;
        if (existing.ReadU32(Doa6SingletonSet.P_Tex_G1t) == g1tFk)
            return false;

        existing.SetOrAddU32(Doa6SingletonSet.P_Tex_G1t, 5, g1tFk);
        return true;
    }

    private static uint AllocateHashedOid(SingletonDb dok, string seed)
    {
        for (int n = 0; n < 10000; n++)
        {
            string s = n == 0 ? seed : $"{seed}#{n}";
            uint oid = KatanaHash.HashRaw(s);
            if (oid != 0 && !dok.Contains(oid))
                return oid;
        }
        return dok.AllocOid();
    }

    private static byte[] PackU32(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        return b;
    }
}
