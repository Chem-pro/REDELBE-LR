using Kashira.Core.Formats;

namespace Kashira.Core.Patching;

/// <summary>
/// DebugMods 폴더의 날것 파일(해시명 0x{file_ktid}.{ext} 또는 에셋명 MAR_HAIR_001.g1m 등)을 교체 목록으로 로드.
/// </summary>
public static class DebugMods
{
    /// <summary>주입할 파일 1개. Ext 는 확장자(점 제외, 소문자) — 신규 등록 시 타입 결정용.</summary>
    public sealed record Entry(uint FileKtid, string FileName, string FullPath, long Size, string Ext);

    public static List<Entry> List(string debugModsDir)
    {
        var list = new List<Entry>();
        if (!Directory.Exists(debugModsDir)) return list;

        foreach (var path in Directory.EnumerateFiles(debugModsDir, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(path);
            if (KatanaHash.TryResolveFileKtid(fileName, out var ktid, out var ext, out _))
            {
                list.Add(new Entry(ktid, fileName, path, new FileInfo(path).Length, ext));
            }
        }
        return list.OrderBy(e => e.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool TryParseKtid(string name, out uint ktid) => KatanaHash.TryParseHexKtid(name, out ktid);

    public static bool TryResolveFile(string fileName, out uint ktid, out string ext)
        => KatanaHash.TryResolveFileKtid(fileName, out ktid, out ext, out _);
}
