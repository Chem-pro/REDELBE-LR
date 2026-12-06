namespace Kashira.Core.Formats;

/// <summary>확장자 → TypeKtid 매핑 (새 엔트리 등록 시 타입 결정용). 근거: 03_ktid_system.md.</summary>
public static class AssetTypes
{
    public const uint G1s = 0x7BCD279F; // system.rdb 에 주로 존재
    public const uint KidsRender = 0xB1630F51; // system.rdb 에 주로 존재
    public const uint KidsTask = 0x1FDCAA40;   // system.rdb 에 존재

    private static readonly Dictionary<string, uint> ExtToType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["g1m"] = 0x563BDEF1,
        ["g1t"] = 0xAFBEC60C,
        ["g1a"] = 0x6FA91671,
        ["g1s"] = G1s,
        ["mtl"] = 0xB340861A,   // 실측 정정: 이전 0x5153729B 는 오류 → 새 mtl 이 잘못된 타입으로 등록돼 코스튬 로드 실패
        ["ktid"] = 0x8E39AA37,
        ["grp"] = 0x56EFE45C,
        ["oid"] = 0x1AB40AE8,     // OIDBindTableBinaryFile (oidex와 별개 타입)
        ["oidex"] = 0xE6A3C3BB,
        ["oidsq"] = 0x753AA042,
        ["rigbin"] = 0x27BC54B7,
        ["swg"] = 0x5C3E543C,
        ["sid"] = 0x133D2C3B,
        ["kts"] = 0xED410290,
        ["kidsobjdb"] = 0x20A6A0BB,
        ["kidsscndb"] = 0x20A6A0BB,
        ["kidssingletondb"] = 0x20A6A0BB,
        ["mud"] = 0x20A6A0BB,
        ["name"] = 0xBF6B52C7,
        ["ndb"] = 0xBF6B52C7,
        ["kidsrender"] = KidsRender,
        ["kidstask"] = KidsTask,
        ["srsa"] = 0xBBD39F2D,
        ["srst"] = 0x0D34474D,
        ["g1h"] = 0x7461C7CA,
        ["g1co"] = 0x54738C76,
        ["g1n"] = 0x786DCD84,
        ["g1mx"] = 0x17614AF5,
        ["g1p"] = 0x79C724C2,
        ["g1cox"] = 0xA8D88566,
        ["g1e"] = 0xB097D41F,
        ["g1em"] = 0x4D0102AC,
        ["efpl"] = 0xD7F47FB1,
        ["2dmap"] = 0xD7F47FB1,
        ["table"] = 0xD7F47FB1,
        ["g1sv"] = 0xD7F47FB1,
        ["g2sv"] = 0xD7F47FB1,
        ["texinfo"] = 0xF20DE437,
        ["kscl"] = 0x5599AA51,
        ["sgcbin"] = 0xB0A14534,
        ["oboro"] = 0x8D735C52,
        ["g2n"] = 0xA1BDB205,
        ["mov"] = 0xA027E46B,
        ["ktf2"] = 0x5B2970FC,
        ["bpo"] = 0x757347E0,
        ["mit"] = 0x6DBD6EA6,
        ["csv"] = 0x6DBD6EA6,
        ["gii"] = 0xDB0AE0AA,
        ["grbf"] = 0x193D2E44,
        ["lsqtree"] = 0x82945A44,
        ["mmdb"] = 0xCBFD49B2,
        ["rbg"] = 0x4638B72D,
        ["g1fr"] = 0x60A5ABFF,
        ["g1fpose"] = 0x8725D306,
    };

    public static bool TryGetTypeKtid(string? ext, out uint typeKtid)
    {
        typeKtid = 0;
        if (string.IsNullOrEmpty(ext)) return false;
        return ExtToType.TryGetValue(ext.TrimStart('.'), out typeKtid);
    }
}
