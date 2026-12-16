using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kashira.Core.Doa6;
using Kashira.Core.Formats;
using RedelbeLrSync;
using Xunit;

namespace RedelbeLrSync.Tests;

public sealed class ExtendedSyncTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"redelbe_lr_sync_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Scanner_DetectsExtendedModsAndLeavesStandardModsAlone()
    {
        Directory.CreateDirectory(_tempRoot);
        var stdDir = Path.Combine(_tempRoot, "REDELBE_LR", "Layer2", "StandardMod");
        Directory.CreateDirectory(stdDir);
        File.WriteAllText(Path.Combine(stdDir, "mod.ini"), "[General]\nname=Std\n[Costume]\nslot=RYU_COS_001\n");
        File.WriteAllBytes(Path.Combine(stdDir, "RYU_COS_001.g1m"), new byte[] { 1, 2, 3, 4 });

        var dokDir = Path.Combine(_tempRoot, "REDELBE_LR", "Layer2", "ExtendedMod");
        Directory.CreateDirectory(Path.Combine(dokDir, "Material"));
        File.WriteAllText(Path.Combine(dokDir, "mod.ini"), "[General]\ntype=hair\n[Hair]\nslot=\"MAR_HAIR_001\"\n");
        File.WriteAllText(Path.Combine(dokDir, "MAR_HAIR_001.dokpatch.json"), """
        {
          "format": "kashira-dok-patch",
          "schemaVersion": 1,
          "slotName": "MAR_HAIR_001",
          "cosOid": "0x883e68da",
          "renderSettingOid": "0xb56052b0",
          "templateMaterialSlot": 0,
          "templateMiOid": "0x1ec5ff69",
          "ceTextures": [],
          "matTextures": [],
          "newMaterials": []
        }
        """);
        File.WriteAllBytes(Path.Combine(dokDir, "MAR_HAIR_001.ktid"), new byte[16]);

        var (mods, _, _, _) = Layer2Scanner.Scan(_tempRoot);
        Assert.Equal(2, mods.Count);
        var std = Assert.Single(mods, m => m.ModName == "Std");
        var ext = Assert.Single(mods, m => m.ModName == "ExtendedMod");
        Assert.False(std.NeedsExtendedSupport);
        Assert.True(ext.NeedsExtendedSupport);
        Assert.Contains("dokpatch", ext.ExtendedReason);
    }

    [Fact]
    public void SetEditor_AppliesDokPatch_Collisions_SwgIsolation_AndPassesVerifier()
    {
        // Build a synthetic mini game + generated set with vanilla SLOT_001 and two isolated SLOT_901 / SLOT_902 mods
        var gameDir = Path.Combine(_tempRoot, "game");
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        var setDir = Path.Combine(gameDir, "REDELBE_LR", "sets", "test_gen");
        Directory.CreateDirectory(fdataDir);
        Directory.CreateDirectory(Path.Combine(setDir, "overlay"));
        Directory.CreateDirectory(Path.Combine(setDir, "vanilla", "data"));
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "data"));
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0002_MAR_HAIR_001", "data"));

        // Minimal synthetic DOKs with MAR_HAIR_001 (0x1000), MAR_HAIR_901 (0x9001), MAR_HAIR_902 (0x9002)
        const uint kG1m001 = 0x20000001, kMtl001 = 0x20000002, kGrp001 = 0x20000003, kOidex001 = 0x20000004, kBaseKtid001 = 0x20000005, kSwg001 = 0x20000006, kRigbin001 = 0x20000007, kMud001 = 0x20000008;
        const uint kG1m901 = 0x0FA90001, kMtl901 = 0x0FA90002, kGrp901 = 0x0FA90003, kOidex901 = 0x0FA90004, kBaseKtid901 = 0x0FA90005;
        const uint kG1m902 = 0x0FA90011, kMtl902 = 0x0FA90012, kGrp902 = 0x0FA90013, kOidex902 = 0x0FA90014, kBaseKtid902 = 0x0FA90015;
        Assert.True(KatanaHash.TryResolveFileKtid("MAR_HAIR_001.oid", out uint actualOidFk, out _, out _));

        // Build RDB with sample entries for all required asset types + MAR_HAIR_001.oid & .swg & base .ktid
        var rawDummy = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var contBuf = new MemoryStream();
        uint fdataHash = 0x12345678;
        var fdataName = RdxFile.FdataName(fdataHash);

        // Build minimal RDB entries directly
        var rdbMs = new MemoryStream();
        var rdbHdr = new byte[0x20];
        "_DRK0000"u8.CopyTo(rdbHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbHdr.AsSpan(0x08), 0x20);
        "data/\0\0\0"u8.CopyTo(rdbHdr.AsSpan(0x18));
        rdbMs.Write(rdbHdr);

        var rdbTypes = new (uint fk, uint tid, uint etype, byte[] payload)[]
        {
            (kG1m001, 0x563BDEF1, 0x14, rawDummy),
            (kMtl001, 0xB340861A, 0x00, rawDummy),
            (kGrp001, 0x56EFE45C, 0x04, rawDummy),
            (kOidex001, 0xE6A3C3BB, 0x00, rawDummy),
            (kBaseKtid001, 0x8E39AA37, 0x00, new byte[8]),
            (kSwg001, 0x5C3E543C, 0x00, rawDummy),
            (kRigbin001, 0x27BC54B7, 0x00, rawDummy),
            (kMud001, 0x20A6A0BB, 0x01, rawDummy),
            (actualOidFk, 0x1AB40AE8, 0x00, new byte[] { 9, 9, 9, 9 }),
            (0x21000001, 0xAFBEC60C, 0x08, rawDummy), // g1t template
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BB, 0x01, Array.Empty<byte>()),
            (Doa6SingletonSet.CeFk, 0x20A6A0BB, 0x01, Array.Empty<byte>()),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BB, 0x01, Array.Empty<byte>()),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BB, 0x01, Array.Empty<byte>()),
            (kG1m901, 0x563BDEF1, 0x14, rawDummy),
            (kMtl901, 0xB340861A, 0x00, rawDummy),
            (kGrp901, 0x56EFE45C, 0x04, rawDummy),
            (kOidex901, 0xE6A3C3BB, 0x00, rawDummy),
            (kBaseKtid901, 0x8E39AA37, 0x00, new byte[8]),
            (kG1m902, 0x563BDEF1, 0x14, rawDummy),
            (kMtl902, 0xB340861A, 0x00, rawDummy),
            (kGrp902, 0x56EFE45C, 0x04, rawDummy),
            (kOidex902, 0xE6A3C3BB, 0x00, rawDummy),
            (kBaseKtid902, 0x8E39AA37, 0x00, new byte[8]),
        };

        var vanillaDeps = new JsonArray();
        var vanillaTsv = new List<string>();
        var sortedDefs = rdbTypes.OrderBy(t => t.fk).ToList();
        foreach (var (fk, tid, etype, pl) in sortedDefs)
        {
            byte[] tplPrefix = new byte[0x38];
            "IDRK0000"u8.CopyTo(tplPrefix);
            BinaryPrimitives.WriteUInt32LittleEndian(tplPrefix.AsSpan(0x28), tid);
            byte[] block = IdrkBlock.Build(pl, tplPrefix, compress: false, fileKtid: fk);
            long fOff = contBuf.Position;
            contBuf.Write(block);

            // Create vanilla/data/0x...file for 901/902 + DB placeholders
            if (fk >= 0x0FA90000 && fk <= 0x0FA90020)
            {
                File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), block);
                vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
                vanillaDeps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Convert.ToHexString(SHA256.HashData(pl)).ToLowerInvariant() });
            }

            // Build RDB entry size = 0x30 + 8 extra + 13 loc = 69 -> stride 72
            var entry = new byte[72];
            "IDRK0000"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x08), 69);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), 13);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x18), (ulong)pl.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x20), etype);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x24), fk);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x28), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x2C), 0x00020000u);
            int meta = 69 - 13;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta), 3073);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 2), (uint)fOff);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 6), (uint)block.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta + 10), 0);
            rdbMs.Write(entry);
        }
        var rdbBytes = rdbMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rdbBytes.AsSpan(0x10), (uint)sortedDefs.Count);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdb"), rdbBytes);
        File.WriteAllBytes(Path.Combine(setDir, "overlay", "root.rdb"), rdbBytes);

        var rdxBuf = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(2), 0xFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(rdxBuf.AsSpan(4), fdataHash);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdx"), rdxBuf);
        File.WriteAllBytes(Path.Combine(fdataDir, fdataName), contBuf.ToArray());

        // Construct minimal valid DOK DBs
        var scnBytes = BuildDok(MakeScnRoot(0x100, new[] { "MAR_HAIR_001", "MAR_HAIR_901", "MAR_HAIR_902" }, new uint[] { 0x1000, 0x9001, 0x9002 }));
        var ce1Bytes = BuildDok(
            MakeCs(0x1000, 1, new uint[] { 0x3000 }, 0x1100),
            MakeMc(0x1100, 0x2000, new uint[] { 0x11111111 }, new uint[] { 0x11111111, 0x3000 }),
            MakeCs(0x9001, 2, new uint[] { 0x3001, 0x3001 }, 0x9101),
            MakeMc(0x9101, 0x9201, new uint[] { 0x11111111 }, new uint[] { 0x11111111, 0x3001 }),
            MakeCs(0x9002, 1, new uint[] { 0x3002 }, 0x9102),
            MakeMc(0x9102, 0x9202, new uint[] { 0x11111111 }, new uint[] { 0x11111111, 0x3002 }));
        var ceBytes = BuildDok(
            MakeTbc(0x2010, kBaseKtid001),
            MakeDm(0x2000, kG1m001, kGrp001, kMtl001, kOidex001, 0x2010, kSwg001, kRigbin001, kMud001),
            MakeTex(0x2100, 0x21000001),
            MakeTbc(0x9211, kBaseKtid901),
            MakeDm(0x9201, kG1m901, kGrp901, kMtl901, kOidex901, 0x9211, kSwg001, kRigbin001, kMud001),
            MakeTbc(0x9212, kBaseKtid902),
            MakeDm(0x9202, kG1m902, kGrp902, kMtl902, kOidex902, 0x9212, kSwg001, kRigbin001, kMud001));
        var matBytes = BuildDok(
            MakeTbc(0x3100, kBaseKtid001),
            MakeMbe(0x3000, 0x3100),
            MakeMbe(0x3001, 0x3100),
            MakeMbe(0x3002, 0x3100),
            MakeTex(0x3200, 0x21000001));

        foreach (var (fk, bytes) in new[] { (Doa6SingletonSet.ScnDbFk, scnBytes), (Doa6SingletonSet.Ce1CommonFk, ce1Bytes), (Doa6SingletonSet.CeFk, ceBytes), (Doa6SingletonSet.MatEditorFk, matBytes) })
        {
            var container = BuildTestContainer(bytes, 0x20A6A0BBu, fk);
            File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), container);
            vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
            vanillaDeps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() });
        }

        File.WriteAllLines(Path.Combine(setDir, "vanilla.tsv"), vanillaTsv);
        File.WriteAllText(Path.Combine(setDir, "layer2.tsv"),
            "b65a0df5\tModA\tLayer2/0001_MAR_HAIR_001/redirects.tsv\n" +
            "b65a0df5\tModB\tLayer2/0002_MAR_HAIR_001/redirects.tsv\n");
        File.WriteAllText(Path.Combine(setDir, "private_models.json"), """
        [
          { "mod": 1, "slot": "MAR_HAIR_001", "status": "isolated", "models": { "MAR_HAIR_001": "MAR_HAIR_901" } },
          { "mod": 2, "slot": "MAR_HAIR_001", "status": "isolated", "models": { "MAR_HAIR_001": "MAR_HAIR_902" } }
        ]
        """);
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "mod.ini"), "[General]\nname = ModA\n[Costume]\nslot = MAR_HAIR_001\n[PrivateModel]\nenabled=1\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0002_MAR_HAIR_001", "mod.ini"), "[General]\nname = ModB\n[Costume]\nslot = MAR_HAIR_001\n[PrivateModel]\nenabled=1\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "redirects.tsv"), $"fdata_package/data/0x{kG1m901:x8}.file\tvanilla/data/0x{kG1m901:x8}.file\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0002_MAR_HAIR_001", "redirects.tsv"), $"fdata_package/data/0x{kG1m902:x8}.file\tvanilla/data/0x{kG1m902:x8}.file\n");

        var g1mA = new byte[] { 10, 20, 30, 40 };
        var g1mB = new byte[] { 50, 60, 70, 80 };
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kG1m901:x8}.file"), IdrkBlock.Build(g1mA, default, false, kG1m901));
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kG1m902:x8}.file"), IdrkBlock.Build(g1mB, default, false, kG1m902));

        var manifest = new JsonObject
        {
            ["format"] = "LR Layer2 native-ID 0.2",
            ["default"] = "vanilla",
            ["mods"] = 2,
            ["assets"] = new JsonArray
            {
                new JsonObject { ["mod"] = 1, ["id"] = $"0x{kG1m901:x}", ["slot"] = "MAR_HAIR_001", ["payload_sha256"] = Sha(g1mA), ["vanilla_sha256"] = Sha(g1mA) },
                new JsonObject { ["mod"] = 2, ["id"] = $"0x{kG1m902:x}", ["slot"] = "MAR_HAIR_001", ["payload_sha256"] = Sha(g1mB), ["vanilla_sha256"] = Sha(g1mB) },
            },
            ["dependencies"] = vanillaDeps,
        };
        File.WriteAllText(Path.Combine(setDir, "manifest.json"), manifest.ToJsonString());

        // Two colliding extended mods: same g1t name & same TexCtx OIDs, but different g1t bytes and swg/oid!
        var modADir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "ModA");
        var modBDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "ModB");
        CreateSyntheticExtendedMod(modADir, "ModA", "0x22222222", new byte[] { 0xAA, 1, 2, 3 }, new byte[] { 0xA1, 0xA2, 0xA3, 0xA4 });
        CreateSyntheticExtendedMod(modBDir, "ModB", "0x33333333", new byte[] { 0xBB, 4, 5, 6 }, new byte[] { 0xB1, 0xB2, 0xB3, 0xB4 });

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        using var live = LiveFdataReader.Open(gameDir)!;
        RedelbeSetEditor.ApplyExtendedMods(gameDir, setDir, mods, live);

        var summary = RedelbeSetVerifier.Verify(setDir);
        Assert.Equal(2, summary.VerifiedMods);

        var updatedCe1 = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.Ce1CommonFk:x8}.file")));
        var updatedCe = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.CeFk:x8}.file")));
        var updatedMat = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.MatEditorFk:x8}.file")));

        // Vanilla 0x1000 must stay untouched!
        Assert.Single(updatedCe1.Find(0x1100)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr));
        // Both 901 and 902 gained new materials and isolated swg!
        var nameArr901 = updatedCe1.Find(0x9101)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr);
        var nameArr902 = updatedCe1.Find(0x9102)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr);
        Assert.Equal(new uint[] { 0x11111111, 0x22222222 }, nameArr901);
        Assert.Equal(new uint[] { 0x11111111, 0x33333333 }, nameArr902);
        Assert.Equal(4, updatedCe1.Find(0x9001)!.ReadU32Array(Doa6SingletonSet.P_Cs_Mi).Length); // 2 slots * cvn 2

        uint swg901 = updatedCe.Find(0x9201)!.ReadU32(0xB4840ACA);
        uint swg902 = updatedCe.Find(0x9202)!.ReadU32(0xB4840ACA);
        Assert.NotEqual(kSwg001, swg901);
        Assert.NotEqual(kSwg001, swg902);
        Assert.NotEqual(swg901, swg902);

        // Isolated .rigbin and .mud(.kidsobjdb): vanilla 0x2000 stays untouched, 901 & 902 get distinct new FKs
        Assert.Equal(kRigbin001, updatedCe.Find(0x2000)!.ReadU32(0x1B4FF321));
        Assert.Equal(kMud001, updatedCe.Find(0x2000)!.ReadU32(0x2B6EB4F6));
        uint rigbin901 = updatedCe.Find(0x9201)!.ReadU32(0x1B4FF321);
        uint rigbin902 = updatedCe.Find(0x9202)!.ReadU32(0x1B4FF321);
        Assert.NotEqual(kRigbin001, rigbin901);
        Assert.NotEqual(kRigbin001, rigbin902);
        Assert.NotEqual(rigbin901, rigbin902);
        uint mud901 = updatedCe.Find(0x9201)!.ReadU32(0x2B6EB4F6);
        uint mud902 = updatedCe.Find(0x9202)!.ReadU32(0x2B6EB4F6);
        Assert.NotEqual(kMud001, mud901);
        Assert.NotEqual(kMud001, mud902);
        Assert.NotEqual(mud901, mud902);
        Assert.Equal(new byte[] { 0xA1, 0xA2, 0xA3, 0xA4 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{rigbin901:x8}.file")));
        Assert.Equal(new byte[] { 0xB1, 0xB2, 0xB3, 0xB4 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{rigbin902:x8}.file")));
        Assert.Equal(new byte[] { 0xA1, 0xA2, 0xA3, 0xA4, 0x55 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{mud901:x8}.file")));
        Assert.Equal(new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0x55 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{mud902:x8}.file")));

        // Collision on ModB's mat TexCtx OID (0x55550002) should remap ModB's Material ktid safely to a new TexCtx!
        var mrnh901 = updatedCe1.Find(0x9101)!.ReadU32Array(Doa6SingletonSet.P_Mc_Mrnh);
        var mrnh902 = updatedCe1.Find(0x9102)!.ReadU32Array(Doa6SingletonSet.P_Mc_Mrnh);
        uint ktidFkA = updatedMat.Find(updatedMat.Find(mrnh901[3])!.ReadU32(Doa6SingletonSet.P_Dm_TbcObj))!.ReadU32(Doa6SingletonSet.P_Tbc_Ktid);
        uint ktidFkB = updatedMat.Find(updatedMat.Find(mrnh902[3])!.ReadU32(Doa6SingletonSet.P_Dm_TbcObj))!.ReadU32(Doa6SingletonSet.P_Tbc_Ktid);
        Assert.NotEqual(ktidFkA, ktidFkB);
        uint texOidA = BinaryPrimitives.ReadUInt32LittleEndian(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{ktidFkA:x8}.file")).AsSpan(4));
        uint texOidB = BinaryPrimitives.ReadUInt32LittleEndian(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{ktidFkB:x8}.file")).AsSpan(4));
        Assert.Equal(0x55550002u, texOidA);
        Assert.NotEqual(texOidA, texOidB);
        uint g1tA = updatedMat.Find(texOidA)!.ReadU32(Doa6SingletonSet.P_Tex_G1t);
        uint g1tB = updatedMat.Find(texOidB)!.ReadU32(Doa6SingletonSet.P_Tex_G1t);
        Assert.NotEqual(g1tA, g1tB);
        Assert.Equal(new byte[] { 0xAA, 1, 2, 3 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{g1tA:x8}.file")));
        Assert.Equal(new byte[] { 0xBB, 4, 5, 6 }, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{g1tB:x8}.file")));

        // Check IDRK header length of isolated .ktid, .swg, .rigbin, .mud, and redirected .oid matches overlay/root.rdb (56 bytes, not padded to 88)
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "vanilla", "data", $"0x{ktidFkA:x8}.file")));
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "vanilla", "data", $"0x{swg901:x8}.file")));
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "vanilla", "data", $"0x{rigbin901:x8}.file")));
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "vanilla", "data", $"0x{mud901:x8}.file")));
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "vanilla", "data", $"0x{actualOidFk:x8}.file")));
        Assert.Equal(56L, GetIdrkHeaderSize(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "data", $"0x{actualOidFk:x8}.file")));

        // Verify redirects.tsv has only forward slashes and no BOM
        string r2Raw = File.ReadAllText(Path.Combine(setDir, "Layer2", "0002_MAR_HAIR_001", "redirects.tsv"));
        Assert.DoesNotContain("\\", r2Raw);
        Assert.Contains("Layer2/0002_MAR_HAIR_001/data/", r2Raw);

        // Header-length mismatch (e.g. 88 vs 56 in RDB) -> verifier must catch it!
        string oidPath = Path.Combine(setDir, "vanilla", "data", $"0x{actualOidFk:x8}.file");
        byte[] origOidFile = File.ReadAllBytes(oidPath);
        File.WriteAllBytes(oidPath, IdrkBlock.Build(Unwrap(oidPath), default, false, actualOidFk));
        Assert.Throws<InvalidDataException>(() => RedelbeSetVerifier.Verify(setDir));
        File.WriteAllBytes(oidPath, origOidFile);

        // Tamper one asset -> verifier must catch hash mismatch!
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{g1tB:x8}.file"), IdrkBlock.Build(new byte[] { 9, 9 }, new byte[0x38], false, g1tB));
        Assert.Throws<InvalidDataException>(() => RedelbeSetVerifier.Verify(setDir));
    }

    [Fact]
    public void SetEditor_AutoWiresMaterialWithoutDokPatchJson_AndClassicFallbackWorks()
    {
        var gameDir = Path.Combine(_tempRoot, "game_nodok");
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        var setDir = Path.Combine(gameDir, "REDELBE_LR", "sets", "test_nodok");
        Directory.CreateDirectory(fdataDir);
        Directory.CreateDirectory(Path.Combine(setDir, "overlay"));
        Directory.CreateDirectory(Path.Combine(setDir, "vanilla", "data"));
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "data"));

        const uint kG1m001 = 0x20000001, kMtl001 = 0x20000002, kGrp001 = 0x20000003, kOidex001 = 0x20000004, kBaseKtid001 = 0x20000005;
        string matName = "MPR_Custom_AutoWire_TestMat";
        uint matNameHash = KatanaHash.HashRaw(matName);
        Assert.True(KatanaHash.TryResolveFileKtid($"{matName}.ktid", out uint matKtidFk, out _, out _));

        var rawDummy = new byte[] { 1, 2, 3, 4 };
        var rdbMs = new MemoryStream();
        var rdbHdr = new byte[0x20];
        "_DRK0000"u8.CopyTo(rdbHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbHdr.AsSpan(0x08), 0x20);
        "data/\0\0\0"u8.CopyTo(rdbHdr.AsSpan(0x18));
        rdbMs.Write(rdbHdr);

        var defs = new (uint fk, uint tid, uint etype)[]
        {
            (kG1m001, 0x563BDEF1, 0x14),
            (kMtl001, 0xB340861A, 0x00),
            (kGrp001, 0x56EFE45C, 0x04),
            (kOidex001, 0xE6A3C3BB, 0x00),
            (kBaseKtid001, 0x8E39AA37, 0x00),
            (0x21000001, 0xAFBEC60C, 0x08),
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BB, 0x01),
            (Doa6SingletonSet.CeFk, 0x20A6A0BB, 0x01),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BB, 0x01),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BB, 0x01),
        }.OrderBy(x => x.fk).ToList();

        var contBuf = new MemoryStream();
        var deps = new JsonArray();
        var vanillaTsv = new List<string>();
        foreach (var (fk, tid, etype) in defs)
        {
            byte[] tplPrefix = new byte[0x38];
            "IDRK0000"u8.CopyTo(tplPrefix);
            BinaryPrimitives.WriteUInt32LittleEndian(tplPrefix.AsSpan(0x28), tid);
            byte[] block = IdrkBlock.Build(rawDummy, tplPrefix, false, fk);
            long fOff = contBuf.Position;
            contBuf.Write(block);

            var entry = new byte[72];
            "IDRK0000"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x08), 69);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), 13);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x18), (ulong)rawDummy.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x20), etype);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x24), fk);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x28), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x2C), 0x00020000u);
            int meta = 69 - 13;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta), 3073);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 2), (uint)fOff);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 6), (uint)block.Length);
            rdbMs.Write(entry);
        }
        var rdbBytes = rdbMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rdbBytes.AsSpan(0x10), (uint)defs.Count);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdb"), rdbBytes);
        File.WriteAllBytes(Path.Combine(setDir, "overlay", "root.rdb"), rdbBytes);

        var rdxBuf = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(rdxBuf.AsSpan(4), 0x12345678u);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdx"), rdxBuf);
        File.WriteAllBytes(Path.Combine(fdataDir, RdxFile.FdataName(0x12345678u)), contBuf.ToArray());

        var scnBytes = BuildDok(MakeScnRoot(0x100, new[] { "MAR_HAIR_001" }, new uint[] { 0x1000 }));
        var ce1Bytes = BuildDok(
            MakeCs(0x1000, 1, new uint[] { 0x3000 }, 0x1100),
            MakeMc(0x1100, 0x2000, new uint[] { 0x11111111 }, new uint[] { 0x11111111, 0x3000 }));
        var ceBytes = BuildDok(
            MakeTbc(0x2010, kBaseKtid001),
            MakeDm(0x2000, kG1m001, kGrp001, kMtl001, kOidex001, 0x2010, 0));
        var matBytes = BuildDok(
            MakeTbc(0x3100, kBaseKtid001),
            MakeMbe(0x3000, 0x3100),
            MakeTex(0x3200, 0x21000001));

        foreach (var (fk, bytes) in new[] { (Doa6SingletonSet.ScnDbFk, scnBytes), (Doa6SingletonSet.Ce1CommonFk, ce1Bytes), (Doa6SingletonSet.CeFk, ceBytes), (Doa6SingletonSet.MatEditorFk, matBytes) })
        {
            var container = BuildTestContainer(bytes, 0x20A6A0BBu, fk);
            File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), container);
            vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
            deps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Sha(bytes) });
        }

        File.WriteAllLines(Path.Combine(setDir, "vanilla.tsv"), vanillaTsv);
        File.WriteAllText(Path.Combine(setDir, "layer2.tsv"), "b65a0df5\tNoDokMod\tLayer2/0001_MAR_HAIR_001/redirects.tsv\n");
        File.WriteAllText(Path.Combine(setDir, "private_models.json"), """[{ "mod": 1, "slot": "MAR_HAIR_001", "status": "classic", "reason": "test", "models": {} }]""");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "mod.ini"), "[General]\nname=NoDokMod\n[Hair]\nslot=MAR_HAIR_001\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "redirects.tsv"), "");
        File.WriteAllText(Path.Combine(setDir, "manifest.json"), new JsonObject
        {
            ["format"] = "LR Layer2 native-ID 0.2",
            ["default"] = "vanilla",
            ["mods"] = 1,
            ["assets"] = new JsonArray(),
            ["dependencies"] = deps,
        }.ToJsonString());

        // Mod without .dokpatch.json: adds 2nd material in .mtl + Material/<matName>.ktid!
        var modDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "NoDokMod");
        Directory.CreateDirectory(Path.Combine(modDir, "Character"));
        Directory.CreateDirectory(Path.Combine(modDir, "Material"));
        File.WriteAllText(Path.Combine(modDir, "mod.ini"), "[General]\nname=NoDokMod\n[Hair]\nslot=MAR_HAIR_001\n");

        // Build 2-material .mtl (0x11111111 + matNameHash)
        var mtl = new byte[0x10 + 24];
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x00), 2); // num_names
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x04), 2); // num_mat
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x10), 0x11111111u);
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x18), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x1C), matNameHash);
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mtl.AsSpan(0x24), 1);
        File.WriteAllBytes(Path.Combine(modDir, "Character", "MAR_HAIR_001.mtl"), mtl);

        var ktidBytes = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(ktidBytes.AsSpan(4), 0x3200u);
        File.WriteAllBytes(Path.Combine(modDir, "Material", $"{matName}.ktid"), ktidBytes);

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        using var live = LiveFdataReader.Open(gameDir)!;
        RedelbeSetEditor.ApplyExtendedMods(gameDir, setDir, mods, live);

        var summary = RedelbeSetVerifier.Verify(setDir);
        Assert.Equal(1, summary.VerifiedMods);

        var updatedCe1 = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.Ce1CommonFk:x8}.file")));
        Assert.Equal(new uint[] { 0x11111111, matNameHash }, updatedCe1.Find(0x1100)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr));
        string classicRedir = File.ReadAllText(Path.Combine(setDir, "Layer2", "0001_MAR_HAIR_001", "redirects.tsv"));
        Assert.DoesNotContain("\\", classicRedir);
        Assert.Contains($"0x{matKtidFk:x8}.file", classicRedir);
        Assert.Contains($"0x{kMtl001:x8}.file", classicRedir);
    }

    private static void CreateSyntheticExtendedMod(string dir, string name, string matHashHex, byte[] g1tBytes, byte[] swgBytes)
    {
        Directory.CreateDirectory(Path.Combine(dir, "Character"));
        Directory.CreateDirectory(Path.Combine(dir, "Material"));
        File.WriteAllText(Path.Combine(dir, "mod.ini"), $"[General]\nname = {name}\n[Hair]\nslot = MAR_HAIR_001\n");
        File.WriteAllBytes(Path.Combine(dir, "Character", "MAR_HAIR_001.g1m"), new byte[] { 10, 20, 30, 40 });
        File.WriteAllBytes(Path.Combine(dir, "Character", "MAR_HAIR_001.swg"), swgBytes);
        File.WriteAllBytes(Path.Combine(dir, "Character", "MAR_HAIR_001.rigbin"), swgBytes);
        File.WriteAllBytes(Path.Combine(dir, "Character", "MAR_HAIR_001.mud.kidsobjdb"), swgBytes.Concat(new byte[] { 0x55 }).ToArray());
        File.WriteAllBytes(Path.Combine(dir, "Character", "MAR_HAIR_001.oid"), swgBytes);
        File.WriteAllBytes(Path.Combine(dir, "Material", "0x77770001.g1t"), g1tBytes);
        var matKtid = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(matKtid.AsSpan(4), 0x55550002u);
        File.WriteAllBytes(Path.Combine(dir, "Material", "0x88880001.ktid"), matKtid);
        File.WriteAllText(Path.Combine(dir, "Character", "MAR_HAIR_001.dokpatch.json"), $$"""
        {
          "format": "kashira-dok-patch",
          "schemaVersion": 1,
          "slotName": "MAR_HAIR_001",
          "cosOid": "0x1000",
          "renderSettingOid": "0x1100",
          "templateMaterialSlot": 0,
          "templateMiOid": "0x3000",
          "ceTextures": [{ "oid": "0x55550001", "g1tFileKtid": "0x77770001" }],
          "matTextures": [{ "oid": "0x55550002", "g1tFileKtid": "0x77770001" }],
          "newMaterials": [{ "name": "TestMat_{{name}}", "nameHash": "{{matHashHex}}", "ktidFileKtid": "0x88880001" }]
        }
        """);
    }

    private static byte[] BuildTestContainer(byte[] payload, uint typeKtid, uint fk)
    {
        byte[] prefix = new byte[0x38];
        "IDRK0000"u8.CopyTo(prefix);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(0x28), typeKtid);
        return IdrkBlock.Build(payload, prefix, compress: false, fileKtid: fk);
    }

    private static long GetIdrkHeaderSize(string path)
    {
        var raw = File.ReadAllBytes(path);
        long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0x08));
        long comp = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0x10));
        return size - comp;
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    private static byte[] Unwrap(string path)
    {
        var raw = File.ReadAllBytes(path);
        long u = (long)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(0x18));
        return raw.AsSpan(raw.Length - (int)u, (int)u).ToArray();
    }

    private static byte[] BuildDok(params byte[][] records)
    {
        var ordered = records.OrderBy(r => BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(0x0C))).ToArray();
        int total = 0x1C + ordered.Sum(r => r.Length);
        var buf = new byte[total];
        "_DOK0000"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x08), 0x1C);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C), 0x0E);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10), (uint)ordered.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x18), (uint)total);
        int p = 0x1C;
        foreach (var r in ordered) { r.CopyTo(buf, p); p += r.Length; }
        return buf;
    }

    private static byte[] MakeScnRoot(uint oid, string[] names, uint[] oids)
    {
        var nameBytes = Encoding.ASCII.GetBytes(string.Join('\0', names) + "\0");
        var oidBytes = new byte[oids.Length * 4];
        for (int i = 0; i < oids.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(oidBytes.AsSpan(i * 4), oids[i]);
        return BuildIdok(oid, Doa6SingletonSet.T_ScnRoot,
            (1u, Doa6SingletonSet.P_Names, nameBytes.Length, nameBytes),
            (5u, Doa6SingletonSet.P_CosOids, oids.Length, oidBytes));
    }

    private static byte[] MakeCs(uint oid, uint cvn, uint[] mi, uint motor)
    {
        var miB = new byte[mi.Length * 4];
        for (int i = 0; i < mi.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(miB.AsSpan(i * 4), mi[i]);
        return BuildIdok(oid, Doa6SingletonSet.T_CharSetting,
            (5u, Doa6SingletonSet.P_Cs_Cvn, 1, U32(cvn)),
            (5u, Doa6SingletonSet.P_Cs_Mi, mi.Length, miB),
            (5u, Doa6SingletonSet.P_Cs_Motor, 1, U32(motor)));
    }

    private static byte[] MakeMc(uint oid, uint dm, uint[] nameArr, uint[] mrnh)
    {
        var nb = new byte[nameArr.Length * 4];
        for (int i = 0; i < nameArr.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(nb.AsSpan(i * 4), nameArr[i]);
        var mb = new byte[mrnh.Length * 4];
        for (int i = 0; i < mrnh.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(mb.AsSpan(i * 4), mrnh[i]);
        return BuildIdok(oid, Doa6SingletonSet.T_MotorChar,
            (5u, Doa6SingletonSet.P_Mc_Dm, 1, U32(dm)),
            (5u, Doa6SingletonSet.P_Mc_NameArr, nameArr.Length, nb),
            (5u, Doa6SingletonSet.P_Mc_Mrnh, mrnh.Length, mb));
    }

    private static byte[] MakeDm(uint oid, uint g1m, uint grp, uint mtl, uint oidex, uint tbc, uint swg, uint rigbin = 0, uint mud = 0)
    {
        var props = new List<(uint, uint, int, byte[])>
        {
            (5u, Doa6SingletonSet.P_Dm_G1m, 1, U32(g1m)),
            (5u, Doa6SingletonSet.P_Dm_Grp, 1, U32(grp)),
            (5u, Doa6SingletonSet.P_Dm_Mtl, 1, U32(mtl)),
            (5u, Doa6SingletonSet.P_Dm_Oidex, 1, U32(oidex)),
            (5u, Doa6SingletonSet.P_Dm_TbcObj, 1, U32(tbc)),
            (5u, 0xB4840ACA, 1, U32(swg)),
        };
        if (rigbin != 0) props.Add((5u, 0x1B4FF321, 1, U32(rigbin)));
        if (mud != 0) props.Add((5u, 0x2B6EB4F6, 1, U32(mud)));
        return BuildIdok(oid, Doa6SingletonSet.T_Dm, props.ToArray());
    }

    [Fact]
    public void DokPatch_SupportsCrossSlotTemplateAndRigbinCompanion()
    {
        var dokDir = Path.Combine(_tempRoot, "REDELBE_LR", "Layer2", "KASUMI", "BlenderMod");
        Directory.CreateDirectory(Path.Combine(dokDir, "Character"));
        Directory.CreateDirectory(Path.Combine(dokDir, "Material"));
        File.WriteAllText(Path.Combine(dokDir, "mod.ini"), "[General]\ntype = costume\nname = BlenderMod\n[Costume]\nslot = \"KAS_COS_009\"\n");
        File.WriteAllBytes(Path.Combine(dokDir, "Character", "KAS_COS_009.rigbin"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(dokDir, "Character", "KAS_COS_009.mud.kidsobjdb"), new byte[] { 5, 6, 7, 8 });
        File.WriteAllText(Path.Combine(dokDir, "Character", "KAS_COS_009.dokpatch.json"), """
        {
          "schemaVersion": 1,
          "format": "kashira-dok-patch",
          "slotName": "KAS_COS_009",
          "slotKind": "Costume",
          "onlyNewMaterials": false,
          "templateSlotName": "AYA_COS_001",
          "templateMaterialSlot": 0,
          "ceTextures": [],
          "matTextures": [],
          "newMaterials": [
            {
              "name": "KAS_COS_009_NewMat",
              "nameHash": "0x0bdaac23",
              "ktidFileKtid": "0x6c9b2bf0",
              "ktidFileName": "KAS_COS_009_NewMat.ktid",
              "templateSlotName": "AYA_COS_001",
              "templateMaterialSlot": 0
            }
          ]
        }
        """);

        var (mods, _, _, _) = Layer2Scanner.Scan(_tempRoot);
        var mod = Assert.Single(mods);
        Assert.Equal("KAS_COS_009", mod.Slot);
        Assert.True(mod.NeedsExtendedSupport);
        var dp = Assert.Single(mod.DokPatches);
        Assert.Equal("AYA_COS_001", dp.NewMaterials[0].TemplateSlotName);
        Assert.Contains(mod.Files, f => f.ExtensionLower == ".rigbin");
        Assert.Contains(mod.Files, f => f.FileName.EndsWith(".mud.kidsobjdb", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SetEditor_PreservesCrossSlotFaceHairAndInjectsPrivateModelHashes()
    {
        var gameDir = Path.Combine(_tempRoot, "game_fh");
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        var setDir = Path.Combine(gameDir, "REDELBE_LR", "sets", "test_fh");
        Directory.CreateDirectory(fdataDir);
        Directory.CreateDirectory(Path.Combine(setDir, "overlay"));
        Directory.CreateDirectory(Path.Combine(setDir, "vanilla", "data"));
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "data"));

        const uint kG1m001 = 0x20000101, kMtl001 = 0x20000102, kGrp001 = 0x20000103, kOidex001 = 0x20000104, kBaseKtid001 = 0x20000105, kSwg001 = 0x20000106;
        const uint kG1m901 = 0x0FA90101;
        var rawDummy = new byte[] { 1, 2, 3, 4 };
        var contBuf = new MemoryStream();
        uint fdataHash = 0x12345679;
        var fdataName = RdxFile.FdataName(fdataHash);

        uint cos001Oid = KatanaHash.HashRaw("MAR_COS_001");
        uint cos901Oid = KatanaHash.HashRaw("MAR_COS_901");

        var rdbMs = new MemoryStream();
        var rdbHdr = new byte[0x20];
        "_DRK0000"u8.CopyTo(rdbHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbHdr.AsSpan(0x08), 0x20);
        "data/\0\0\0"u8.CopyTo(rdbHdr.AsSpan(0x18));
        rdbMs.Write(rdbHdr);
        var rdbDefs = new (uint fk, uint tid, uint etype, byte[] payload)[]
        {
            (kG1m001, 0x563BDEF1u, 0x14u, rawDummy),
            (kMtl001, 0xB340861Au, 0x00u, rawDummy),
            (kGrp001, 0x56EFE45Cu, 0x04u, rawDummy),
            (kOidex001, 0x786F9372u, 0x00u, rawDummy),
            (kBaseKtid001, 0x8E39AA37u, 0x00u, new byte[8]),
            (kSwg001, 0x5C3E543Cu, 0x00u, rawDummy),
            (kG1m901, 0x563BDEF1u, 0x14u, rawDummy),
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BBu, 0x01u, Array.Empty<byte>()),
            (Doa6SingletonSet.CeFk, 0x20A6A0BBu, 0x01u, Array.Empty<byte>()),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BBu, 0x01u, Array.Empty<byte>()),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BBu, 0x01u, Array.Empty<byte>()),
        }.OrderBy(x => x.fk).ToList();

        foreach (var (fk, tid, etype, payload) in rdbDefs)
        {
            long off = contBuf.Position;
            var c = BuildTestContainer(payload, tid, fk);
            contBuf.Write(c);
            var entry = new byte[72];
            "IDRK0000"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x08), 69);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), 13);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x18), (ulong)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x20), etype);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x24), fk);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x28), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x2C), 0x00020000u);
            int meta = 69 - 13;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta), 3073);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 2), (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 6), (uint)c.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta + 10), 0);
            rdbMs.Write(entry);
        }
        File.WriteAllBytes(Path.Combine(fdataDir, fdataName), contBuf.ToArray());
        var rdxBuf = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(2), 0xFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(rdxBuf.AsSpan(4), fdataHash);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdx"), rdxBuf);
        var rootRdbBytes = rdbMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rootRdbBytes.AsSpan(0x10), (uint)rdbDefs.Count);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdb"), rootRdbBytes);
        File.WriteAllBytes(Path.Combine(setDir, "overlay", "root.rdb"), rootRdbBytes);

        var scnBytes = BuildDok(MakeScnRoot(0x100, new[] { "MAR_COS_001", "MAR_COS_901" }, new[] { cos001Oid, cos901Oid }));
        var ce1Bytes = BuildDok(
            MakeCs(cos001Oid, 1, new[] { 0x3000u }, 0x1100),
            MakeMc(0x1100, 0x2000, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3000u }),
            MakeCs(cos901Oid, 1, new[] { 0x3000u }, 0x9101),
            MakeMc(0x9101, 0x9201, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3000u }));
        var ceBytes = BuildDok(
            MakeTbc(0x2010, kBaseKtid001),
            MakeDm(0x2000, kG1m001, kGrp001, kMtl001, kOidex001, 0x2010, kSwg001),
            MakeTbc(0x9211, kBaseKtid001),
            MakeDm(0x9201, kG1m901, kGrp001, kMtl001, kOidex001, 0x9211, kSwg001));
        var matBytes = BuildDok(MakeTbc(0x3100, kBaseKtid001), MakeMbe(0x3000, 0x3100));

        var vanillaTsv = new List<string>();
        var vanillaDeps = new JsonArray();
        foreach (var (fk, bytes) in new[]
        {
            (Doa6SingletonSet.ScnDbFk, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, ce1Bytes),
            (Doa6SingletonSet.CeFk, ceBytes),
            (Doa6SingletonSet.MatEditorFk, matBytes),
        })
        {
            File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), BuildTestContainer(bytes, 0x20A6A0BBu, fk));
            vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
            vanillaDeps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Sha(bytes) });
        }

        File.WriteAllLines(Path.Combine(setDir, "vanilla.tsv"), vanillaTsv);
        File.WriteAllText(Path.Combine(setDir, "layer2.tsv"), $"{cos001Oid:x8}\tBunnyCostume\tLayer2/0001_MAR_COS_001/redirects.tsv\n");
        File.WriteAllText(Path.Combine(setDir, "private_models.json"),
            $"[{{ \"mod\": 1, \"slot\": \"MAR_COS_001\", \"status\": \"isolated\", \"models\": {{ \"MAR_COS_001\": \"MAR_COS_901\" }} }}]");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "mod.ini"),
            "[General]\ntype = costume\nname = BunnyCostume\n[Costume]\nslot = MAR_COS_001\n[PrivateModel]\nenabled = 1\ncount = 1\nsource_0 = 0xafd01628\nwork_0 = 0x4665103f\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "redirects.tsv"),
            $"fdata_package/data/0x{kG1m901:x8}.file\tvanilla/data/0x{kG1m901:x8}.file\n");
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kG1m901:x8}.file"), IdrkBlock.Build(rawDummy, default, false, kG1m901));
        File.WriteAllText(Path.Combine(setDir, "manifest.json"), new JsonObject
        {
            ["format"] = "LR Layer2 native-ID 0.2",
            ["default"] = "vanilla",
            ["mods"] = 1,
            ["assets"] = new JsonArray
            {
                new JsonObject { ["mod"] = 1, ["id"] = $"0x{kG1m901:x}", ["slot"] = "MAR_COS_001", ["payload_sha256"] = Sha(rawDummy), ["vanilla_sha256"] = Sha(rawDummy) },
            },
            ["dependencies"] = vanillaDeps,
        }.ToJsonString());

        var modDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "MARIE", "BunnyCostume");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod.ini"),
            "[General]\ntype = costume\nname = BunnyCostume\n\n[Costume]\nslot = \"MAR_COS_001\"\n\n[Face]\nslot = \"MAR_FACE_001\"\nwork = \"ARD_FACE_001\"\n\n[Hair]\nslot = \"MAR_HAIR_001\"\nwork = \"DGO_HAIR_000\"\n");

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        var bunny = Assert.Single(mods);
        Assert.True(bunny.NeedsExtendedSupport);

        using var live = LiveFdataReader.Open(gameDir)!;
        RedelbeSetEditor.ApplyExtendedMods(gameDir, setDir, mods, live);

        var genIni = Layer2Scanner.ParseIni(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "mod.ini"));
        Assert.Equal("\"ARD_FACE_001\"", Layer2Scanner.GetIniValue(genIni, "Face", "work"));
        Assert.Equal("\"DGO_HAIR_000\"", Layer2Scanner.GetIniValue(genIni, "Hair", "work"));
        Assert.Equal("0xbc2fac70", Layer2Scanner.GetIniValue(genIni, "PrivateModel", "source_face"));
        Assert.Equal("0xbc298d9b", Layer2Scanner.GetIniValue(genIni, "PrivateModel", "work_face"));
        Assert.Equal("0xb65a0df5", Layer2Scanner.GetIniValue(genIni, "PrivateModel", "source_hair"));
        Assert.Equal("0xc7d5bfc6", Layer2Scanner.GetIniValue(genIni, "PrivateModel", "work_hair"));
    }

    [Fact]
    public void ScannerAndLiveReader_FallBackToLiveFdata_WhenKashiraBackupIsStale()
    {
        var gameDir = Path.Combine(_tempRoot, "stale_backup_game");
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        var bakDir = Path.Combine(gameDir, "_Kashira", "backup");
        Directory.CreateDirectory(fdataDir);
        Directory.CreateDirectory(bakDir);

        const uint kG1m001 = 0x20000001;
        var g1mPayload = new byte[] { 0x47, 0x31, 0x4D, 0x5F, 1, 2, 3, 4 };
        var scnBytes = BuildDok(MakeScnRoot(0x100, new[] { "JAN_FACE_001" }, new uint[] { 0x1000 }));
        var ce1Bytes = BuildDok(
            MakeCs(0x1000, 1, new uint[] { 0x3000 }, 0x1100),
            MakeMc(0x1100, 0x2000, new uint[] { 0x11111111 }, new uint[] { 0x11111111, 0x3000 }));
        var ceBytes = BuildDok(
            MakeTbc(0x2010, 0x20000005),
            MakeDm(0x2000, kG1m001, 0x20000003, 0x20000002, 0x20000004, 0x2010, 0x20000006, 0x20000007, 0x20000008));
        var matBytes = BuildDok(
            MakeTbc(0x3100, 0x20000005),
            MakeMbe(0x3000, 0x3100));

        var contBuf = new MemoryStream();
        uint fdataHash = 0x12345678;
        var rdbMs = new MemoryStream();
        var rdbHdr = new byte[0x20];
        "_DRK0000"u8.CopyTo(rdbHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbHdr.AsSpan(0x08), 0x20);
        "data/\0\0\0"u8.CopyTo(rdbHdr.AsSpan(0x18));
        rdbMs.Write(rdbHdr);

        var defs = new (uint fk, uint tid, uint etype, byte[] pl)[]
        {
            (kG1m001, 0x563BDEF1, 0x14, g1mPayload),
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BB, 0x01, scnBytes),
            (Doa6SingletonSet.CeFk, 0x20A6A0BB, 0x01, ceBytes),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BB, 0x01, ce1Bytes),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BB, 0x01, matBytes),
        }.OrderBy(x => x.fk).ToList();

        foreach (var (fk, tid, etype, pl) in defs)
        {
            byte[] tplPrefix = new byte[0x38];
            "IDRK0000"u8.CopyTo(tplPrefix);
            BinaryPrimitives.WriteUInt32LittleEndian(tplPrefix.AsSpan(0x28), tid);
            byte[] block = IdrkBlock.Build(pl, tplPrefix, compress: false, fileKtid: fk);
            long fOff = contBuf.Position;
            contBuf.Write(block);

            var entry = new byte[72];
            "IDRK0000"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x08), 69);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), 13);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x18), (ulong)pl.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x20), etype);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x24), fk);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x28), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x2C), 0x00020000u);
            int meta = 69 - 13;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta), 3073);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 2), (uint)fOff);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 6), (uint)block.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta + 10), 0);
            rdbMs.Write(entry);
        }

        var liveRdb = rdbMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(liveRdb.AsSpan(0x10), (uint)defs.Count);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdb"), liveRdb);

        var rdxBuf = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(2), 0xFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(rdxBuf.AsSpan(4), fdataHash);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdx"), rdxBuf);
        File.WriteAllBytes(Path.Combine(fdataDir, RdxFile.FdataName(fdataHash)), contBuf.ToArray());

        // Write stale backup RDB pointing to bogus offsets inside the fdata file
        var staleRdb = (byte[])liveRdb.Clone();
        for (int pos = 0x20; pos + 69 <= staleRdb.Length; pos += 72)
        {
            int meta = pos + 69 - 13;
            BinaryPrimitives.WriteUInt32LittleEndian(staleRdb.AsSpan(meta + 2), 3u); // misaligned non-IDRK offset
        }
        File.WriteAllBytes(Path.Combine(bakDir, "root.rdb"), staleRdb);
        File.WriteAllBytes(Path.Combine(bakDir, "root.rdx"), rdxBuf);

        var (_, _, _, singletons) = Layer2Scanner.Scan(gameDir);
        Assert.NotNull(singletons);
        uint cosOid = singletons!.CostumeOid("JAN_FACE_001");
        Assert.Equal(kG1m001, singletons.ResolveAssets(cosOid).G1m);

        using var live = LiveFdataReader.Open(gameDir)!;
        var extracted = live.ExtractFromBackupOrLive(gameDir, kG1m001);
        Assert.Equal(g1mPayload, extracted);
    }

    [Fact]
    public void Scanner_LegacyKidsG1tAndMultiSlotHairHeadWithoutWork_StayInNativeBaseSync()
    {
        var gameDir = Path.Combine(_tempRoot, "legacy_kids_native");
        var scnBytes = BuildDok(MakeScnRoot(0x100, new[] { "KOK_COS_001", "KOK_HAIR_001", "KOK_FACE_001", "KOK_FACE_032" },
            new[] { KatanaHash.HashRaw("KOK_COS_001"), KatanaHash.HashRaw("KOK_HAIR_001"), KatanaHash.HashRaw("KOK_FACE_001"), KatanaHash.HashRaw("KOK_FACE_032") }));
        var cosMtl = BuildMtl(0x11111111u);
        var hairMtl = BuildMtl(0x22222222u);
        var faceMtl = BuildMtl(0x33333333u);

        uint cosOid = KatanaHash.HashRaw("KOK_COS_001");
        uint hairOid = KatanaHash.HashRaw("KOK_HAIR_001");
        uint faceOid = KatanaHash.HashRaw("KOK_FACE_001");
        uint face032Oid = KatanaHash.HashRaw("KOK_FACE_032");

        var ce1Bytes = BuildDok(
            MakeCs(cosOid, 1, new[] { 0x3001u }, 0x1101),
            MakeMc(0x1101, 0x2001, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(hairOid, 1, new[] { 0x3002u }, 0x1102),
            MakeMc(0x1102, 0x2002, new[] { 0x22222222u }, new[] { 0x22222222u, 0x3002u }),
            MakeCs(faceOid, 1, new[] { 0x3003u }, 0x1103),
            MakeMc(0x1103, 0x2003, new[] { 0x33333333u }, new[] { 0x33333333u, 0x3003u }),
            MakeCs(face032Oid, 1, new[] { 0x3004u }, 0x1104),
            MakeMc(0x1104, 0x2004, new[] { 0x33333333u }, new[] { 0x33333333u, 0x3004u }));
        var ceBytes = BuildDok(
            MakeTbc(0x2101, 0x20000105u), MakeDm(0x2001, 0x20000101u, 0x20000103u, 0x20000102u, 0x20000104u, 0x2101u, 0x20000106u),
            MakeTbc(0x2102, 0x20000205u), MakeDm(0x2002, 0x20000201u, 0x20000203u, 0x20000202u, 0x20000204u, 0x2102u, 0x20000206u),
            MakeTbc(0x2103, 0x20000305u), MakeDm(0x2003, 0x20000301u, 0x20000303u, 0x20000302u, 0x20000304u, 0x2103u, 0x20000306u),
            MakeTbc(0x2104, 0x20000405u), MakeDm(0x2004, 0x20000401u, 0x20000403u, 0x20000402u, 0x20000404u, 0x2104u, 0x20000406u));
        var matBytes = BuildDok(
            MakeTbc(0x3101, 0x20000105u), MakeMbe(0x3001, 0x3101),
            MakeTbc(0x3102, 0x20000205u), MakeMbe(0x3002, 0x3102),
            MakeTbc(0x3103, 0x20000305u), MakeMbe(0x3003, 0x3103),
            MakeTbc(0x3104, 0x20000405u), MakeMbe(0x3004, 0x3104));

        WriteSyntheticRdb(gameDir, null, new (uint, uint, uint, byte[])[]
        {
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BBu, 0x01u, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BBu, 0x01u, ce1Bytes),
            (Doa6SingletonSet.CeFk, 0x20A6A0BBu, 0x01u, ceBytes),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BBu, 0x01u, matBytes),
        });

        // Mod 1: Olivia costume with empty [General] name and unregistered _kidsalb.g1t
        var oliviaDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "(Custom Character) Olivia");
        Directory.CreateDirectory(Path.Combine(oliviaDir, "Character"));
        Directory.CreateDirectory(Path.Combine(oliviaDir, "Material"));
        File.WriteAllText(Path.Combine(oliviaDir, "mod.ini"), "[General]\ntype = costume\nname = \n[Costume]\nslot = KOK_COS_001\n");
        File.WriteAllBytes(Path.Combine(oliviaDir, "Character", "KOK_COS_001.g1m"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(oliviaDir, "Character", "KOK_COS_001.mtl"), cosMtl);
        File.WriteAllBytes(Path.Combine(oliviaDir, "Material", "MPR_COS_001_01_kidsalb.g1t"), new byte[] { 9, 8, 7 });

        // Mod 2: Hair-Head multi-slot without work override and with unregistered _kidsalb.g1t
        var hairHeadDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "(Hair-Head) Olivia Side Bun");
        Directory.CreateDirectory(Path.Combine(hairHeadDir, "Character"));
        Directory.CreateDirectory(Path.Combine(hairHeadDir, "Material"));
        File.WriteAllText(Path.Combine(hairHeadDir, "mod.ini"), "[General]\ntype = hair\nname = \n[Hair]\nslot = KOK_HAIR_001\n[Face]\nslot = KOK_FACE_001\n");
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Character", "KOK_HAIR_001.g1m"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Character", "KOK_HAIR_001.mtl"), hairMtl);
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Character", "KOK_FACE_001.g1m"), new byte[] { 4, 5, 6 });
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Character", "KOK_FACE_001.mtl"), faceMtl);
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Character", "KOK_FACE_032.g1m"), new byte[] { 7, 8, 9 });
        File.WriteAllBytes(Path.Combine(hairHeadDir, "Material", "MPR_HAIR_001_01_kidsalb.g1t"), new byte[] { 5, 4, 3 });

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        Assert.Equal(2, mods.Count);

        var olivia = mods.Single(m => m.ModName == "(Custom Character) Olivia");
        Assert.Equal("KOK_COS_001", olivia.Slot);
        Assert.False(olivia.NeedsExtendedSupport);

        var hairHead = mods.Single(m => m.ModName == "(Hair-Head) Olivia Side Bun");
        Assert.Equal("KOK_HAIR_001", hairHead.Slot);
        Assert.Equal(new[] { "KOK_HAIR_001", "KOK_FACE_001", "KOK_FACE_032" }, hairHead.TargetSlots);
        Assert.False(hairHead.NeedsExtendedSupport);
    }

    [Fact]
    public void SetEditor_MultiSlotExtendedMod_PatchesBothHairAndFaceIsolatedSlots()
    {
        var gameDir = Path.Combine(_tempRoot, "game_multislot");
        var setDir = Path.Combine(gameDir, "REDELBE_LR", "sets", "test_multislot");
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0001_KOK_HAIR_001", "data"));

        uint hair001 = KatanaHash.HashRaw("KOK_HAIR_001"), hair901 = KatanaHash.HashRaw("KOK_HAIR_901");
        uint face001 = KatanaHash.HashRaw("KOK_FACE_001"), face901 = KatanaHash.HashRaw("KOK_FACE_901");
        const uint kHairG1m001 = 0x20001001, kHairG1m901 = 0x0FA91001, kHairMtl = 0x20001002, kHairGrp = 0x20001003, kHairOidex = 0x20001004, kHairKtid = 0x20001005, kHairSwg = 0x20001006;
        const uint kFaceG1m001 = 0x20002001, kFaceG1m901 = 0x0FA92001, kFaceMtl = 0x20002002, kFaceGrp = 0x20002003, kFaceOidex = 0x20002004, kFaceKtid = 0x20002005, kFaceSwg = 0x20002006;
        const uint kTemplateKtid = 0x20009001, kTemplateG1t = 0x20009002;
        var dummy = new byte[] { 1, 2, 3, 4 };

        var scnBytes = BuildDok(MakeScnRoot(0x100,
            new[] { "KOK_HAIR_001", "KOK_HAIR_901", "KOK_FACE_001", "KOK_FACE_901" },
            new[] { hair001, hair901, face001, face901 }));
        var ce1Bytes = BuildDok(
            MakeCs(hair001, 1, new[] { 0x3001u }, 0x1101),
            MakeMc(0x1101, 0x2001, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(hair901, 1, new[] { 0x3001u }, 0x9101),
            MakeMc(0x9101, 0x9201, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(face001, 1, new[] { 0x3002u }, 0x1102),
            MakeMc(0x1102, 0x2002, new[] { 0x22222222u }, new[] { 0x22222222u, 0x3002u }),
            MakeCs(face901, 1, new[] { 0x3002u }, 0x9102),
            MakeMc(0x9102, 0x9202, new[] { 0x22222222u }, new[] { 0x22222222u, 0x3002u }));
        var ceBytes = BuildDok(
            MakeTbc(0x2101, kHairKtid), MakeDm(0x2001, kHairG1m001, kHairGrp, kHairMtl, kHairOidex, 0x2101, kHairSwg),
            MakeTbc(0x9211, kHairKtid), MakeDm(0x9201, kHairG1m901, kHairGrp, kHairMtl, kHairOidex, 0x9211, kHairSwg),
            MakeTbc(0x2102, kFaceKtid), MakeDm(0x2002, kFaceG1m001, kFaceGrp, kFaceMtl, kFaceOidex, 0x2102, kFaceSwg),
            MakeTbc(0x9212, kFaceKtid), MakeDm(0x9202, kFaceG1m901, kFaceGrp, kFaceMtl, kFaceOidex, 0x9212, kFaceSwg));
        var matBytes = BuildDok(
            MakeTbc(0x3101, kHairKtid), MakeMbe(0x3001, 0x3101),
            MakeTbc(0x3102, kFaceKtid), MakeMbe(0x3002, 0x3102));

        WriteSyntheticRdb(gameDir, setDir, new (uint, uint, uint, byte[])[]
        {
            (kHairG1m001, 0x563BDEF1u, 0x14u, dummy), (kHairG1m901, 0x563BDEF1u, 0x14u, dummy),
            (kFaceG1m001, 0x563BDEF1u, 0x14u, dummy), (kFaceG1m901, 0x563BDEF1u, 0x14u, dummy),
            (kHairSwg, 0x5C3E543Cu, 0x00u, dummy), (kFaceSwg, 0x5C3E543Cu, 0x00u, dummy),
            (kTemplateKtid, 0x8E39AA37u, 0x00u, new byte[8]), (kTemplateG1t, 0xAFBEC60Cu, 0x04u, dummy),
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BBu, 0x01u, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BBu, 0x01u, ce1Bytes),
            (Doa6SingletonSet.CeFk, 0x20A6A0BBu, 0x01u, ceBytes),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BBu, 0x01u, matBytes),
        });

        var vanillaTsv = new List<string>();
        var vanillaDeps = new JsonArray();
        foreach (var (fk, bytes) in new[]
        {
            (Doa6SingletonSet.ScnDbFk, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, ce1Bytes),
            (Doa6SingletonSet.CeFk, ceBytes),
            (Doa6SingletonSet.MatEditorFk, matBytes),
        })
        {
            File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), BuildTestContainer(bytes, 0x20A6A0BBu, fk));
            vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
            vanillaDeps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Sha(bytes) });
        }
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kHairG1m901:x8}.file"), BuildTestContainer(dummy, 0x563BDEF1u, kHairG1m901));
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kFaceG1m901:x8}.file"), BuildTestContainer(dummy, 0x563BDEF1u, kFaceG1m901));
        File.WriteAllLines(Path.Combine(setDir, "vanilla.tsv"), vanillaTsv);
        File.WriteAllText(Path.Combine(setDir, "layer2.tsv"), $"{hair001:x8}\tMultiSlotHair\tLayer2/0001_KOK_HAIR_001/redirects.tsv\n");
        File.WriteAllText(Path.Combine(setDir, "private_models.json"),
            """[{"mod":1,"slot":"KOK_HAIR_001","status":"isolated","models":{"KOK_HAIR_001":"KOK_HAIR_901","KOK_FACE_001":"KOK_FACE_901"}}]""");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_KOK_HAIR_001", "mod.ini"),
            "[General]\ntype = hair\nname = MultiSlotHair\n[Hair]\nslot = KOK_HAIR_001\n[Face]\nslot = KOK_FACE_001\n[PrivateModel]\nenabled = 1\ncount = 2\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_KOK_HAIR_001", "redirects.tsv"),
            $"fdata_package/data/0x{kHairG1m901:x8}.file\tvanilla/data/0x{kHairG1m901:x8}.file\nfdata_package/data/0x{kFaceG1m901:x8}.file\tvanilla/data/0x{kFaceG1m901:x8}.file\n");
        File.WriteAllText(Path.Combine(setDir, "manifest.json"), new JsonObject
        {
            ["format"] = "LR Layer2 native-ID 0.2",
            ["default"] = "vanilla",
            ["mods"] = 1,
            ["assets"] = new JsonArray
            {
                new JsonObject { ["mod"] = 1, ["id"] = $"0x{kHairG1m901:x}", ["slot"] = "KOK_HAIR_001", ["payload_sha256"] = Sha(dummy), ["vanilla_sha256"] = Sha(dummy) },
                new JsonObject { ["mod"] = 1, ["id"] = $"0x{kFaceG1m901:x}", ["slot"] = "KOK_FACE_001", ["payload_sha256"] = Sha(dummy), ["vanilla_sha256"] = Sha(dummy) },
            },
            ["dependencies"] = vanillaDeps,
        }.ToJsonString());

        var modDir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "KOKORO", "MultiSlotHair");
        Directory.CreateDirectory(Path.Combine(modDir, "Character"));
        Directory.CreateDirectory(Path.Combine(modDir, "Material"));
        File.WriteAllText(Path.Combine(modDir, "mod.ini"), "[General]\ntype = hair\nname = MultiSlotHair\n[Hair]\nslot = KOK_HAIR_001\n[Face]\nslot = KOK_FACE_001\n");
        var customHairG1m = new byte[] { 0x48, 0x41, 0x49, 0x52 };
        var customFaceG1m = new byte[] { 0x46, 0x41, 0x43, 0x45 };
        var customFaceSwg = new byte[] { 0x53, 0x57, 0x47, 0x31 };
        File.WriteAllBytes(Path.Combine(modDir, "Character", "KOK_HAIR_001.g1m"), customHairG1m);
        File.WriteAllBytes(Path.Combine(modDir, "Character", "KOK_FACE_001.g1m"), customFaceG1m);
        File.WriteAllBytes(Path.Combine(modDir, "Character", "KOK_FACE_001.swg"), customFaceSwg);
        uint faceMatKtidFk = KatanaHash.HashFileName("face_custom_mat.ktid");
        uint faceMatHash = KatanaHash.HashRaw("face_custom_mat");
        File.WriteAllBytes(Path.Combine(modDir, "Material", "face_custom_mat.ktid"), new byte[8]);
        File.WriteAllText(Path.Combine(modDir, "Character", "KOK_FACE_001.dokpatch.json"), $$"""
        {
          "schemaVersion": 1,
          "format": "kashira-dok-patch",
          "slotName": "KOK_FACE_001",
          "slotKind": "Face",
          "templateSlotName": "KOK_FACE_001",
          "templateMaterialSlot": 0,
          "ceTextures": [],
          "matTextures": [],
          "newMaterials": [
            {
              "name": "face_custom_mat",
              "nameHash": "0x{{faceMatHash:x8}}",
              "ktidFileKtid": "0x{{faceMatKtidFk:x8}}"
            }
          ]
        }
        """);

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        var mod = Assert.Single(mods);
        Assert.True(mod.NeedsExtendedSupport);
        Assert.Equal(new[] { "KOK_HAIR_001", "KOK_FACE_001" }, mod.TargetSlots);

        using var live = LiveFdataReader.Open(gameDir)!;
        RedelbeSetEditor.ApplyExtendedMods(gameDir, setDir, mods, live);

        Assert.Equal(customHairG1m, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{kHairG1m901:x8}.file")));
        Assert.Equal(customFaceG1m, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{kFaceG1m901:x8}.file")));

        var ceDb = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.CeFk:x8}.file")));
        uint newFaceSwgFk = ceDb.Find(0x9202)!.ReadU32(0xB4840ACA);
        Assert.NotEqual(kFaceSwg, newFaceSwgFk);
        Assert.Equal(customFaceSwg, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{newFaceSwgFk:x8}.file")));

        var ce1Db = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.Ce1CommonFk:x8}.file")));
        Assert.DoesNotContain(faceMatHash, ce1Db.Find(0x9101)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr));
        Assert.Contains(faceMatHash, ce1Db.Find(0x9102)!.ReadU32Array(Doa6SingletonSet.P_Mc_NameArr));
    }

    [Fact]
    public void SetEditor_CustomKtidWithNamedG1tWithoutDokPatch_SynthesizesAndIsolatesTexCtx()
    {
        var gameDir = Path.Combine(_tempRoot, "game_custom_ktid_g1t");
        var setDir = Path.Combine(gameDir, "REDELBE_LR", "sets", "test_custom_ktid_g1t");
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "data"));
        Directory.CreateDirectory(Path.Combine(setDir, "Layer2", "0002_MAR_COS_002", "data"));

        uint cos001 = KatanaHash.HashRaw("MAR_COS_001"), cos901 = KatanaHash.HashRaw("MAR_COS_901");
        uint cos002 = KatanaHash.HashRaw("MAR_COS_002"), cos902 = KatanaHash.HashRaw("MAR_COS_902");
        const uint kG1m001 = 0x20003001, kG1m901 = 0x0FA93001;
        const uint kG1m002 = 0x20004001, kG1m902 = 0x0FA94001;
        const uint kMtl001 = 0x20003002, kGrp001 = 0x20003003, kOidex001 = 0x20003004, kKtid001 = 0x20003005, kSwg001 = 0x20003006;
        const uint kTemplateG1t = 0x20009010, kTemplateTexOid = 0x30009010;
        var dummy = new byte[] { 1, 2, 3, 4 };

        var scnBytes = BuildDok(MakeScnRoot(0x100,
            new[] { "MAR_COS_001", "MAR_COS_901", "MAR_COS_002", "MAR_COS_902" },
            new[] { cos001, cos901, cos002, cos902 }));
        var ce1Bytes = BuildDok(
            MakeCs(cos001, 1, new[] { 0x3001u }, 0x1101),
            MakeMc(0x1101, 0x2001, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(cos901, 1, new[] { 0x3001u }, 0x9101),
            MakeMc(0x9101, 0x9201, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(cos002, 1, new[] { 0x3001u }, 0x1102),
            MakeMc(0x1102, 0x2002, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }),
            MakeCs(cos902, 1, new[] { 0x3001u }, 0x9102),
            MakeMc(0x9102, 0x9202, new[] { 0x11111111u }, new[] { 0x11111111u, 0x3001u }));
        var ceBytes = BuildDok(
            MakeTbc(0x2101, kKtid001), MakeDm(0x2001, kG1m001, kGrp001, kMtl001, kOidex001, 0x2101, kSwg001),
            MakeTbc(0x9211, kKtid001), MakeDm(0x9201, kG1m901, kGrp001, kMtl001, kOidex001, 0x9211, kSwg001),
            MakeTbc(0x2102, kKtid001), MakeDm(0x2002, kG1m002, kGrp001, kMtl001, kOidex001, 0x2102, kSwg001),
            MakeTbc(0x9212, kKtid001), MakeDm(0x9202, kG1m902, kGrp001, kMtl001, kOidex001, 0x9212, kSwg001));
        var matBytes = BuildDok(
            MakeTex(kTemplateTexOid, kTemplateG1t),
            MakeTbc(0x3101, kKtid001), MakeMbe(0x3001, 0x3101));

        WriteSyntheticRdb(gameDir, setDir, new (uint, uint, uint, byte[])[]
        {
            (kG1m001, 0x563BDEF1u, 0x14u, dummy), (kG1m901, 0x563BDEF1u, 0x14u, dummy),
            (kG1m002, 0x563BDEF1u, 0x14u, dummy), (kG1m902, 0x563BDEF1u, 0x14u, dummy),
            (kMtl001, 0xB340861Au, 0x00u, BuildMtl(0x11111111u)),
            (kKtid001, 0x8E39AA37u, 0x00u, new byte[8]), (kTemplateG1t, 0xAFBEC60Cu, 0x04u, dummy),
            (Doa6SingletonSet.ScnDbFk, 0x20A6A0BBu, 0x01u, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, 0x20A6A0BBu, 0x01u, ce1Bytes),
            (Doa6SingletonSet.CeFk, 0x20A6A0BBu, 0x01u, ceBytes),
            (Doa6SingletonSet.MatEditorFk, 0x20A6A0BBu, 0x01u, matBytes),
        });

        var vanillaTsv = new List<string>();
        var vanillaDeps = new JsonArray();
        foreach (var (fk, bytes) in new[]
        {
            (Doa6SingletonSet.ScnDbFk, scnBytes),
            (Doa6SingletonSet.Ce1CommonFk, ce1Bytes),
            (Doa6SingletonSet.CeFk, ceBytes),
            (Doa6SingletonSet.MatEditorFk, matBytes),
        })
        {
            File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{fk:x8}.file"), BuildTestContainer(bytes, 0x20A6A0BBu, fk));
            vanillaTsv.Add($"fdata_package/data/0x{fk:x8}.file\tvanilla/data/0x{fk:x8}.file");
            vanillaDeps.Add(new JsonObject { ["id"] = $"0x{fk:x}", ["sha256"] = Sha(bytes) });
        }
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kG1m901:x8}.file"), BuildTestContainer(dummy, 0x563BDEF1u, kG1m901));
        File.WriteAllBytes(Path.Combine(setDir, "vanilla", "data", $"0x{kG1m902:x8}.file"), BuildTestContainer(dummy, 0x563BDEF1u, kG1m902));
        File.WriteAllLines(Path.Combine(setDir, "vanilla.tsv"), vanillaTsv);
        File.WriteAllText(Path.Combine(setDir, "layer2.tsv"),
            $"{cos001:x8}\tModOne\tLayer2/0001_MAR_COS_001/redirects.tsv\n{cos002:x8}\tModTwo\tLayer2/0002_MAR_COS_002/redirects.tsv\n");
        File.WriteAllText(Path.Combine(setDir, "private_models.json"),
            """[{"mod":1,"slot":"MAR_COS_001","status":"isolated","models":{"MAR_COS_001":"MAR_COS_901"}},{"mod":2,"slot":"MAR_COS_002","status":"isolated","models":{"MAR_COS_002":"MAR_COS_902"}}]""");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "mod.ini"), "[General]\ntype = costume\nname = ModOne\n[Costume]\nslot = MAR_COS_001\n[PrivateModel]\nenabled = 1\ncount = 1\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0002_MAR_COS_002", "mod.ini"), "[General]\ntype = costume\nname = ModTwo\n[Costume]\nslot = MAR_COS_002\n[PrivateModel]\nenabled = 1\ncount = 1\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0001_MAR_COS_001", "redirects.tsv"), $"fdata_package/data/0x{kG1m901:x8}.file\tvanilla/data/0x{kG1m901:x8}.file\n");
        File.WriteAllText(Path.Combine(setDir, "Layer2", "0002_MAR_COS_002", "redirects.tsv"), $"fdata_package/data/0x{kG1m902:x8}.file\tvanilla/data/0x{kG1m902:x8}.file\n");
        File.WriteAllText(Path.Combine(setDir, "manifest.json"), new JsonObject
        {
            ["format"] = "LR Layer2 native-ID 0.2",
            ["default"] = "vanilla",
            ["mods"] = 2,
            ["assets"] = new JsonArray
            {
                new JsonObject { ["mod"] = 1, ["id"] = $"0x{kG1m901:x}", ["slot"] = "MAR_COS_001", ["payload_sha256"] = Sha(dummy), ["vanilla_sha256"] = Sha(dummy) },
                new JsonObject { ["mod"] = 2, ["id"] = $"0x{kG1m902:x}", ["slot"] = "MAR_COS_002", ["payload_sha256"] = Sha(dummy), ["vanilla_sha256"] = Sha(dummy) },
            },
            ["dependencies"] = vanillaDeps,
        }.ToJsonString());

        uint sharedTexOid = KatanaHash.HashRaw("CE1ResourceStaticTexture\uFF3Bcustom_shared_tex\uFF3D");
        byte[] ktidPair = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(ktidPair.AsSpan(4), sharedTexOid);

        var mod1Dir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "MARIE", "ModOne");
        Directory.CreateDirectory(Path.Combine(mod1Dir, "Character"));
        Directory.CreateDirectory(Path.Combine(mod1Dir, "Material"));
        var g1tBytes1 = new byte[] { 0x47, 0x31, 0x54, 0x01 };
        File.WriteAllText(Path.Combine(mod1Dir, "mod.ini"), "[General]\ntype = costume\nname = ModOne\n[Costume]\nslot = MAR_COS_001\n");
        File.WriteAllBytes(Path.Combine(mod1Dir, "Character", "MAR_COS_001.mtl"), BuildMtl(0x11111111u, KatanaHash.HashRaw("custom_mat1")));
        File.WriteAllBytes(Path.Combine(mod1Dir, "Material", "custom_mat1.ktid"), ktidPair);
        File.WriteAllBytes(Path.Combine(mod1Dir, "Material", "custom_shared_tex.g1t"), g1tBytes1);

        var mod2Dir = Path.Combine(gameDir, "REDELBE_LR", "Layer2", "MARIE", "ModTwo");
        Directory.CreateDirectory(Path.Combine(mod2Dir, "Character"));
        Directory.CreateDirectory(Path.Combine(mod2Dir, "Material"));
        var g1tBytes2 = new byte[] { 0x47, 0x31, 0x54, 0x02 };
        File.WriteAllText(Path.Combine(mod2Dir, "mod.ini"), "[General]\ntype = costume\nname = ModTwo\n[Costume]\nslot = MAR_COS_002\n");
        File.WriteAllBytes(Path.Combine(mod2Dir, "Character", "MAR_COS_002.mtl"), BuildMtl(0x11111111u, KatanaHash.HashRaw("custom_mat2")));
        File.WriteAllBytes(Path.Combine(mod2Dir, "Material", "custom_mat2.ktid"), ktidPair);
        File.WriteAllBytes(Path.Combine(mod2Dir, "Material", "custom_shared_tex.g1t"), g1tBytes2);

        var (mods, _, _, _) = Layer2Scanner.Scan(gameDir);
        Assert.Equal(2, mods.Count);
        Assert.All(mods, m => Assert.True(m.NeedsExtendedSupport));

        using var live = LiveFdataReader.Open(gameDir)!;
        RedelbeSetEditor.ApplyExtendedMods(gameDir, setDir, mods, live);

        var matDb = SingletonDb.Parse(Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{Doa6SingletonSet.MatEditorFk:x8}.file")));
        var origTexCtx = matDb.Find(sharedTexOid);
        Assert.NotNull(origTexCtx);
        uint fk1 = origTexCtx!.ReadU32(Doa6SingletonSet.P_Tex_G1t);
        Assert.Equal(g1tBytes1, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{fk1:x8}.file")));

        var kt2Fk = KatanaHash.HashFileName("custom_mat2.ktid");
        var kt2Bytes = Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{kt2Fk:x8}.file"));
        uint remappedTexOid = BinaryPrimitives.ReadUInt32LittleEndian(kt2Bytes.AsSpan(4));
        Assert.NotEqual(sharedTexOid, remappedTexOid);
        var remappedTexCtx = matDb.Find(remappedTexOid);
        Assert.NotNull(remappedTexCtx);
        uint fk2 = remappedTexCtx!.ReadU32(Doa6SingletonSet.P_Tex_G1t);
        Assert.NotEqual(fk1, fk2);
        Assert.Equal(g1tBytes2, Unwrap(Path.Combine(setDir, "vanilla", "data", $"0x{fk2:x8}.file")));
    }

    private static byte[] BuildMtl(params uint[] nameHashes)
    {
        var buf = new byte[0x10 + nameHashes.Length * 12];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x00), (uint)nameHashes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x04), (uint)nameHashes.Length);
        for (int i = 0; i < nameHashes.Length; i++)
        {
            int off = 0x10 + i * 12;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off), nameHashes[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 8), (uint)i);
        }
        return buf;
    }

    private static void WriteSyntheticRdb(
        string gameDir,
        string? setDir,
        IReadOnlyList<(uint Fk, uint Tid, uint Etype, byte[] Payload)> entries)
    {
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        Directory.CreateDirectory(fdataDir);
        const uint fdataHash = 0x1234567A;
        var contBuf = new MemoryStream();
        var rdbMs = new MemoryStream();
        var rdbHdr = new byte[0x20];
        "_DRK0000"u8.CopyTo(rdbHdr);
        BinaryPrimitives.WriteUInt32LittleEndian(rdbHdr.AsSpan(0x08), 0x20);
        "data/\0\0\0"u8.CopyTo(rdbHdr.AsSpan(0x18));
        rdbMs.Write(rdbHdr);

        var sorted = entries.OrderBy(e => e.Fk).ToList();
        foreach (var (fk, tid, etype, payload) in sorted)
        {
            long off = contBuf.Position;
            var block = BuildTestContainer(payload, tid, fk);
            contBuf.Write(block);

            var entry = new byte[72];
            "IDRK0000"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x08), 69);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), 13);
            BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x18), (ulong)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x20), etype);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x24), fk);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x28), tid);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0x2C), 0x00020000u);
            int meta = 69 - 13;
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta), 3073);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 2), (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(meta + 6), (uint)block.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(meta + 10), 0);
            rdbMs.Write(entry);
        }

        File.WriteAllBytes(Path.Combine(fdataDir, RdxFile.FdataName(fdataHash)), contBuf.ToArray());
        var rdxBuf = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(rdxBuf.AsSpan(2), 0xFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(rdxBuf.AsSpan(4), fdataHash);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdx"), rdxBuf);

        var rdbBytes = rdbMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(rdbBytes.AsSpan(0x10), (uint)sorted.Count);
        File.WriteAllBytes(Path.Combine(fdataDir, "root.rdb"), rdbBytes);

        if (!string.IsNullOrEmpty(setDir))
        {
            Directory.CreateDirectory(Path.Combine(setDir, "overlay"));
            Directory.CreateDirectory(Path.Combine(setDir, "vanilla", "data"));
            File.WriteAllBytes(Path.Combine(setDir, "overlay", "root.rdb"), rdbBytes);
        }
    }

    private static byte[] MakeMbe(uint oid, uint tbc) => BuildIdok(oid, Doa6SingletonSet.T_Mbe, (5u, Doa6SingletonSet.P_Dm_TbcObj, 1, U32(tbc)));
    private static byte[] MakeTbc(uint oid, uint ktid) => BuildIdok(oid, Doa6SingletonSet.T_Tbc, (5u, Doa6SingletonSet.P_Tbc_Ktid, 1, U32(ktid)));
    private static byte[] MakeTex(uint oid, uint g1t) => BuildIdok(oid, Doa6SingletonSet.T_TexCtx, (5u, Doa6SingletonSet.P_Tex_G1t, 1, U32(g1t)));
    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    private static byte[] BuildIdok(uint oid, uint type, params (uint propType, uint hash, int count, byte[] val)[] props)
    {
        int content = 0x18 + props.Length * 12 + props.Sum(p => p.val.Length);
        int padded = (content + 3) & ~3;
        var buf = new byte[padded];
        "IDOK0000"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x08), (uint)content);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x0C), oid);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x10), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x14), (uint)props.Length);
        int meta = 0x18;
        int val = meta + props.Length * 12;
        foreach (var p in props)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(meta), p.propType);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(meta + 4), (uint)p.count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(meta + 8), p.hash);
            p.val.CopyTo(buf, val);
            meta += 12;
            val += p.val.Length;
        }
        return buf;
    }
}
