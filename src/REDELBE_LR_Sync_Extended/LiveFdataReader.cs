using System.Buffers.Binary;
using Kashira.Core.Formats;

namespace RedelbeLrSync;

/// <summary>
/// Reads live fdata_package RDB/RDX/FDATA directly (matching runtime REDELBE_LR behavior,
/// even when _Kashira has patched live root.rdb).
/// </summary>
public sealed class LiveFdataReader : IDisposable
{
    private sealed record DbPair(RdbFile Rdb, RdxFile Rdx);

    private readonly string _fdataDir;
    private readonly List<DbPair> _dbs = new();
    private readonly Dictionary<string, FileStream> _streams = new(StringComparer.OrdinalIgnoreCase);

    private LiveFdataReader(string fdataDir) => _fdataDir = fdataDir;

    public static LiveFdataReader? Open(string gameDir)
    {
        var fdataDir = Path.Combine(gameDir, "fdata_package");
        if (!Directory.Exists(fdataDir)) return null;

        var reader = new LiveFdataReader(fdataDir);
        foreach (var db in new[] { "root", "system" })
        {
            var rdbPath = Path.Combine(fdataDir, $"{db}.rdb");
            var rdxPath = Path.Combine(fdataDir, $"{db}.rdx");
            if (File.Exists(rdbPath) && File.Exists(rdxPath))
                reader._dbs.Add(new DbPair(RdbFile.Load(rdbPath), RdxFile.Load(rdxPath)));
        }
        return reader._dbs.Count > 0 ? reader : null;
    }

    public RdbEntry? Find(uint fileKtid, out RdbFile? ownerRdb, out RdxFile? ownerRdx)
    {
        foreach (var db in _dbs)
        {
            var e = db.Rdb.Find(fileKtid);
            if (e is not null)
            {
                ownerRdb = db.Rdb;
                ownerRdx = db.Rdx;
                return e;
            }
        }
        ownerRdb = null;
        ownerRdx = null;
        return null;
    }

    public byte[]? Extract(uint fileKtid)
    {
        var e = Find(fileKtid, out _, out var rdx);
        if (e is null || rdx is null) return null;
        if (!rdx.Map.TryGetValue(e.FdataId, out var pkgHash)) return null;

        var fs = GetStream(RdxFile.FdataName(pkgHash));
        if (fs is null) return null;

        fs.Seek(e.FdataOffset, SeekOrigin.Begin);
        const int idrkMinHeaderSize = 0x30;
        var head = new byte[idrkMinHeaderSize];
        if (fs.Read(head, 0, head.Length) != head.Length) return null;
        long total = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x08));
        if (total < idrkMinHeaderSize || total > int.MaxValue) return null;

        var block = new byte[total];
        fs.Seek(e.FdataOffset, SeekOrigin.Begin);
        if (fs.Read(block, 0, block.Length) != block.Length) return null;
        return IdrkBlock.Extract(block, 0);
    }

    public byte[]? ExtractFromBackupOrLive(string gameDir, uint fileKtid)
    {
        var bakRdbPath = Path.Combine(gameDir, "_Kashira", "backup", "root.rdb");
        var bakRdxPath = Path.Combine(gameDir, "_Kashira", "backup", "root.rdx");
        if (File.Exists(bakRdbPath) && File.Exists(bakRdxPath))
        {
            try
            {
                var bakRdb = RdbFile.Load(bakRdbPath);
                var bakRdx = RdxFile.Load(bakRdxPath);
                var e = bakRdb.Find(fileKtid);
                if (e is not null && bakRdx.Map.TryGetValue(e.FdataId, out var pkgHash))
                {
                    var fs = GetStream(RdxFile.FdataName(pkgHash));
                    if (fs is not null)
                    {
                        fs.Seek(e.FdataOffset, SeekOrigin.Begin);
                        const int idrkMinHeaderSize = 0x30;
                        var head = new byte[idrkMinHeaderSize];
                        if (fs.Read(head, 0, head.Length) == head.Length &&
                            head.AsSpan(0, 8).SequenceEqual("IDRK0000"u8) &&
                            BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x24)) == fileKtid)
                        {
                            long total = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(0x08));
                            if (total >= idrkMinHeaderSize && total <= int.MaxValue)
                            {
                                var block = new byte[total];
                                fs.Seek(e.FdataOffset, SeekOrigin.Begin);
                                if (fs.Read(block, 0, block.Length) == block.Length)
                                    return IdrkBlock.Extract(block, 0);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Stale or corrupted _Kashira backup after a game update; fall back to live fdata_package.
            }
        }
        return Extract(fileKtid);
    }

    private FileStream? GetStream(string fileName)
    {
        if (_streams.TryGetValue(fileName, out var fs)) return fs;
        var path = Path.Combine(_fdataDir, fileName);
        if (!File.Exists(path)) return null;
        fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        _streams[fileName] = fs;
        return fs;
    }

    public void Dispose()
    {
        foreach (var fs in _streams.Values) fs.Dispose();
        _streams.Clear();
    }
}
