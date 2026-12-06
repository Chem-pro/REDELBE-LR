using System.Buffers.Binary;
using System.Text;

namespace Kashira.Core.Formats;

/// <summary>
/// DDS 컨테이너 파서/라이터(최소, BC 위주). g1t ↔ dds 무손실 컨테이너 교환용.
/// 헤더 128B(magic 4 + DDS_HEADER 124). fourCC=="DX10" 이면 DXT10 헤더 20B 추가.
/// 쓰기는 항상 DX10 헤더(DXGI 명시 — 모호성 없음). 읽기는 DX10 + 레거시 fourCC(DXT1/3/5, ATI1/2) 지원.
/// </summary>
public static class DdsFile
{
    private const uint Magic = 0x20534444; // "DDS "

    // 필요한 DXGI 포맷 상수
    public const int DXGI_RGBA32F = 2;
    public const int DXGI_RGBA16F = 10;
    public const int DXGI_R8G8B8A8_UNORM = 28, DXGI_R8G8B8A8_SRGB = 29;
    public const int DXGI_R32_TYPELESS = 39, DXGI_R32_FLOAT = 41;
    public const int DXGI_R16_UNORM = 56;
    public const int DXGI_R8_UNORM = 61;
    public const int DXGI_A8_UNORM = 65;
    public const int DXGI_BC1_UNORM = 71, DXGI_BC1_SRGB = 72;
    public const int DXGI_BC2_UNORM = 74, DXGI_BC2_SRGB = 75;
    public const int DXGI_BC3_UNORM = 77, DXGI_BC3_SRGB = 78;
    public const int DXGI_BC4_UNORM = 80, DXGI_BC4_SNORM = 81;
    public const int DXGI_BC5_UNORM = 83, DXGI_BC5_SNORM = 84;
    public const int DXGI_B8G8R8A8_UNORM = 87, DXGI_B8G8R8A8_SRGB = 91;
    public const int DXGI_BC6H_UF16 = 95, DXGI_BC6H_SF16 = 96;
    public const int DXGI_BC7_UNORM = 98, DXGI_BC7_SRGB = 99;

    public sealed record Image(int DxgiFormat, int Width, int Height, int MipCount, byte[] Data);

    public static Image Parse(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 0x80 || BinaryPrimitives.ReadUInt32LittleEndian(buf) != Magic)
            throw new InvalidDataException("dds: 매직 아님");
        int height = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[0x0C..]);
        int width = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[0x10..]);
        int mips = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[0x1C..]);
        if (mips <= 0) mips = 1;

        uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x50..]);
        string fourCc = Encoding.ASCII.GetString(buf.Slice(0x54, 4));

        int dataOffset = 0x80;
        int dxgi;
        if ((pfFlags & 0x4) != 0 && fourCc == "DX10")     // DDPF_FOURCC + DX10
        {
            if (buf.Length < 0x94) throw new InvalidDataException("dds: DXT10 헤더 부족");
            dxgi = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[0x80..]);
            dataOffset = 0x94;
        }
        else if ((pfFlags & 0x4) != 0)
        {
            uint fourCcU32 = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x54..]);
            dxgi = fourCc switch
            {
                "DXT1" => DXGI_BC1_UNORM,
                "DXT2" or "DXT3" => DXGI_BC2_UNORM,
                "DXT4" or "DXT5" => DXGI_BC3_UNORM,
                "ATI1" or "BC4U" => DXGI_BC4_UNORM,
                "BC4S" => DXGI_BC4_SNORM,
                "ATI2" or "BC5U" => DXGI_BC5_UNORM,
                "BC5S" => DXGI_BC5_SNORM,
                "RGBA" => DXGI_R8G8B8A8_UNORM,
                "BGRA" => DXGI_B8G8R8A8_UNORM,
                "R32F" => DXGI_R32_FLOAT,
                _ => fourCcU32 switch
                {
                    113 => DXGI_RGBA16F,   // D3DFMT_A16B16G16R16F
                    114 => DXGI_R32_FLOAT, // D3DFMT_R32F
                    116 => DXGI_RGBA32F,   // D3DFMT_A32B32G32R32F
                    _ => throw new InvalidDataException($"dds: 미지원 fourCC '{fourCc}'"),
                },
            };
        }
        else
        {
            uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x58..]);
            uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x5C..]);
            if (bitCount == 24)
            {
                // 24bpp RGB/BGR -> 32bpp RGBA8
                bool isBgr = rMask == 0x00FF0000;
                ReadOnlySpan<byte> src = buf[dataOffset..];
                int cw = width, ch = height, soff = 0;
                using var ms24 = new MemoryStream();
                int validMips = 0;
                for (int m = 0; m < mips; m++)
                {
                    int mipBytes = cw * ch * 3;
                    if (soff + mipBytes > src.Length) break;
                    var expanded = new byte[cw * ch * 4];
                    for (int p = 0, d = 0; p < mipBytes; p += 3, d += 4)
                    {
                        expanded[d]     = isBgr ? src[soff + p + 2] : src[soff + p];
                        expanded[d + 1] = src[soff + p + 1];
                        expanded[d + 2] = isBgr ? src[soff + p] : src[soff + p + 2];
                        expanded[d + 3] = 255;
                    }
                    ms24.Write(expanded);
                    soff += mipBytes;
                    validMips++;
                    cw = Math.Max(1, cw / 2);
                    ch = Math.Max(1, ch / 2);
                }
                if (validMips == 0) throw new InvalidDataException("dds: 24bpp payload truncated");
                return new Image(DXGI_R8G8B8A8_UNORM, width, height, validMips, ms24.ToArray());
            }
            dxgi = bitCount switch
            {
                16 => DXGI_R16_UNORM,
                8  => (pfFlags & 0x2) != 0 && (pfFlags & 0x20000) == 0 ? DXGI_A8_UNORM : DXGI_R8_UNORM,
                _  => rMask == 0x00FF0000 ? DXGI_B8G8R8A8_UNORM : DXGI_R8G8B8A8_UNORM,
            };
        }

        return new Image(dxgi, width, height, mips, buf[dataOffset..].ToArray());
    }

    /// <summary>DX10 헤더로 DDS 바이트 생성.</summary>
    public static byte[] Build(Image img)
    {
        var buf = new byte[0x94 + img.Data.Length];
        var s = buf.AsSpan();
        bool isCompressed = DxgiBlockBytes(img.DxgiFormat) > 0;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x04..], 124);          // dwSize
        // flags: CAPS|HEIGHT|WIDTH|PIXELFORMAT|MIPMAPCOUNT + LINEARSIZE(compressed) or PITCH(uncompressed)
        uint sizeFlag = isCompressed ? 0x80000u : 0x8u;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x08..], 0x1u | 0x2u | 0x4u | 0x1000u | 0x20000u | sizeFlag);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x0C..], (uint)img.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x10..], (uint)img.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x14..], (uint)LinearSize(img));  // pitchOrLinearSize
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x1C..], (uint)Math.Max(1, img.MipCount));
        // pixelformat @0x4C
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x4C..], 32);           // pf dwSize
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x50..], 0x4);          // DDPF_FOURCC
        Encoding.ASCII.GetBytes("DX10").CopyTo(s[0x54..]);
        // caps @0x6C: TEXTURE (+ MIPMAP|COMPLEX if mips>1)
        uint caps = 0x1000 | (img.MipCount > 1 ? 0x400000u | 0x8u : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x6C..], caps);
        // DXT10 header @0x80
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x80..], (uint)img.DxgiFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x84..], 3);            // resourceDimension = TEXTURE2D
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x88..], 0);            // miscFlag
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x8C..], 1);            // arraySize
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x90..], 0);            // miscFlags2
        img.Data.CopyTo(s[0x94..]);
        return buf;
    }

    private static int LinearSize(Image img)
    {
        int bb = DxgiBlockBytes(img.DxgiFormat);
        return bb > 0
            ? Math.Max(1, (img.Width + 3) / 4) * Math.Max(1, (img.Height + 3) / 4) * bb
            : img.Width * DxgiPixelBytes(img.DxgiFormat);
    }

    public static int DxgiPixelBytes(int dxgi) => dxgi switch
    {
        DXGI_RGBA32F => 16,
        DXGI_RGBA16F => 8,
        DXGI_R16_UNORM => 2,
        DXGI_R8_UNORM or DXGI_A8_UNORM => 1,
        _ => 4,
    };

    public static int DxgiBlockBytes(int dxgi) => dxgi switch
    {
        DXGI_BC1_UNORM or DXGI_BC1_SRGB or DXGI_BC4_UNORM or DXGI_BC4_SNORM => 8,
        DXGI_BC2_UNORM or DXGI_BC2_SRGB or DXGI_BC3_UNORM or DXGI_BC3_SRGB
            or DXGI_BC5_UNORM or DXGI_BC5_SNORM or DXGI_BC6H_UF16 or DXGI_BC6H_SF16
            or DXGI_BC7_UNORM or DXGI_BC7_SRGB => 16,
        _ => 0,
    };
}
