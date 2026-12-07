using System.Buffers.Binary;
using System.Text;

namespace Manikin.Core.SourceEngine;

/// <summary>
/// Valve Texture Format (VTF) image format codes matching Valve SDK ImageFormat enum.
/// </summary>
public enum SourceVtfFormat
{
    None = -1,
    Rgba8888 = 0,
    Abgr8888 = 1,
    Rgb888 = 2,
    Bgr888 = 3,
    Rgb565 = 4,
    I8 = 5,
    Ia88 = 6,
    P8 = 7,
    A8 = 8,
    Rgb888BlueScreen = 9,
    Bgr888BlueScreen = 10,
    Argb8888 = 11,
    Bgra8888 = 12,
    Dxt1 = 13,
    Dxt3 = 14,
    Dxt5 = 15,
    Bgrx8888 = 16,
    Dxt1OneBitAlpha = 20,
    Bgra4444 = 19,
    Bgra5551 = 21,
    Uv88 = 22
}

public sealed class DecodedVtfTexture
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int VersionMajor { get; init; }
    public int VersionMinor { get; init; }
    public SourceVtfFormat Format { get; init; }
    public uint Flags { get; init; }
    public int MipmapCount { get; init; }
    public int Frames { get; init; }
    /// <summary>Decoded RGBA8888 pixels (width * height * 4 bytes, top-to-bottom).</summary>
    public byte[] RgbaBytes { get; init; } = [];
}

/// <summary>
/// Pure C# Valve VTF v7.0-v7.5 binary decoder.
/// Decodes the highest-resolution mipmap (mip 0, frame 0, face 0) directly to RGBA8888,
/// faithfully preserving DXT1/DXT3/DXT5 block compression artifacts and alpha channels.
/// </summary>
public static class SourceVtfReader
{
    private const uint VtfSignature = 0x00465456u; // "VTF\0"
    private const uint FlagEnvMap = 0x00004000u;

    public static DecodedVtfTexture Decode(byte[] vtfBytes)
    {
        if (vtfBytes is null || vtfBytes.Length < 64)
            throw new InvalidDataException("VTF buffer too small.");

        uint sig = BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(0, 4));
        if (sig != VtfSignature)
            throw new InvalidDataException($"Invalid VTF signature 0x{sig:X8}.");

        int versionMajor = (int)BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(4, 4));
        int versionMinor = (int)BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(8, 4));
        if (versionMajor != 7 || versionMinor < 0 || versionMinor > 5)
            throw new InvalidDataException($"Unsupported VTF version {versionMajor}.{versionMinor}.");

        int headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(12, 4));
        if (headerSize < 63 || headerSize > vtfBytes.Length)
            throw new InvalidDataException($"Invalid VTF header size {headerSize}.");

        int width = BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(16, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(18, 2));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(20, 4));
        int frames = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(24, 2)));
        ushort firstFrame = BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(26, 2));

        var highResFormat = (SourceVtfFormat)BinaryPrimitives.ReadInt32LittleEndian(vtfBytes.AsSpan(52, 4));
        int mipmapCount = Math.Max(1, (int)vtfBytes[56]);
        var lowResFormat = (SourceVtfFormat)BinaryPrimitives.ReadInt32LittleEndian(vtfBytes.AsSpan(57, 4));
        int lowResWidth = vtfBytes[61];
        int lowResHeight = vtfBytes[62];

        int depth = 1;
        if (versionMinor >= 2 && headerSize >= 65 && vtfBytes.Length >= 65)
        {
            depth = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(vtfBytes.AsSpan(63, 2)));
        }

        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"Invalid VTF dimensions {width}x{height}.");

        // Locate high-res image data start
        long highResDataStart = -1;
        if (versionMinor >= 3 && headerSize >= 80 && vtfBytes.Length >= 80)
        {
            uint numResources = BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(68, 4));
            int resBase = 80;
            for (uint r = 0; r < numResources; r++)
            {
                int ro = resBase + (int)r * 8;
                if (ro + 8 > vtfBytes.Length) break;
                byte tag0 = vtfBytes[ro];
                byte tag1 = vtfBytes[ro + 1];
                byte tag2 = vtfBytes[ro + 2];
                byte resFlags = vtfBytes[ro + 3];
                uint resData = BinaryPrimitives.ReadUInt32LittleEndian(vtfBytes.AsSpan(ro + 4, 4));
                if (tag0 == 0x30 && tag1 == 0x00 && tag2 == 0x00 && (resFlags & 0x02) == 0)
                {
                    highResDataStart = resData;
                    break;
                }
            }
        }

        if (highResDataStart < 0)
        {
            long lowResBytes = 0;
            if (lowResFormat != SourceVtfFormat.None && lowResWidth > 0 && lowResHeight > 0)
            {
                lowResBytes = ComputeImageByteSize(lowResWidth, lowResHeight, lowResFormat);
            }
            highResDataStart = headerSize + lowResBytes;
        }

        int faces = (flags & FlagEnvMap) != 0
            ? ((versionMinor >= 1 && versionMinor <= 4 && firstFrame != 0xFFFF) ? 7 : 6)
            : 1;

        // Mipmaps are stored smallest-to-largest: skip mips (mipmapCount - 1) down to 1
        long mip0Offset = highResDataStart;
        for (int mip = mipmapCount - 1; mip >= 1; mip--)
        {
            int mw = Math.Max(1, width >> mip);
            int mh = Math.Max(1, height >> mip);
            int md = Math.Max(1, depth >> mip);
            long sliceBytes = ComputeImageByteSize(mw, mh, highResFormat);
            mip0Offset += sliceBytes * frames * faces * md;
        }

        long mip0Size = ComputeImageByteSize(width, height, highResFormat);
        if (mip0Offset < 0 || mip0Offset + mip0Size > vtfBytes.Length)
        {
            // Retry with 6 faces if 7-face cubemap heuristic overshot
            if (faces == 7)
            {
                faces = 6;
                mip0Offset = highResDataStart;
                for (int mip = mipmapCount - 1; mip >= 1; mip--)
                {
                    int mw = Math.Max(1, width >> mip);
                    int mh = Math.Max(1, height >> mip);
                    int md = Math.Max(1, depth >> mip);
                    mip0Offset += ComputeImageByteSize(mw, mh, highResFormat) * frames * faces * md;
                }
            }

            if (mip0Offset < 0 || mip0Offset + mip0Size > vtfBytes.Length)
            {
                throw new InvalidDataException(
                    $"VTF mip0 data out of range: offset={mip0Offset}, size={mip0Size}, fileLen={vtfBytes.Length}, fmt={highResFormat}, {width}x{height}, mips={mipmapCount}.");
            }
        }

        byte[] rgba = DecodeSurface(vtfBytes.AsSpan((int)mip0Offset, (int)mip0Size), width, height, highResFormat);
        return new DecodedVtfTexture
        {
            Width = width,
            Height = height,
            VersionMajor = versionMajor,
            VersionMinor = versionMinor,
            Format = highResFormat,
            Flags = flags,
            MipmapCount = mipmapCount,
            Frames = frames,
            RgbaBytes = rgba
        };
    }

    public static DecodedVtfTexture Load(string vtfPath) => Decode(File.ReadAllBytes(vtfPath));

    public static long ComputeImageByteSize(int width, int height, SourceVtfFormat format)
    {
        return format switch
        {
            SourceVtfFormat.Rgba8888 or
            SourceVtfFormat.Abgr8888 or
            SourceVtfFormat.Argb8888 or
            SourceVtfFormat.Bgra8888 or
            SourceVtfFormat.Bgrx8888 => (long)width * height * 4,

            SourceVtfFormat.Rgb888 or
            SourceVtfFormat.Bgr888 or
            SourceVtfFormat.Rgb888BlueScreen or
            SourceVtfFormat.Bgr888BlueScreen => (long)width * height * 3,

            SourceVtfFormat.Ia88 or
            SourceVtfFormat.Rgb565 or
            SourceVtfFormat.Bgra4444 or
            SourceVtfFormat.Bgra5551 or
            SourceVtfFormat.Uv88 => (long)width * height * 2,

            SourceVtfFormat.I8 or
            SourceVtfFormat.A8 or
            SourceVtfFormat.P8 => (long)width * height,

            SourceVtfFormat.Dxt1 or
            SourceVtfFormat.Dxt1OneBitAlpha => (long)Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * 8,

            SourceVtfFormat.Dxt3 or
            SourceVtfFormat.Dxt5 => (long)Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * 16,

            _ => throw new NotSupportedException($"Unsupported VTF image format: {format} ({(int)format}).")
        };
    }

    private static byte[] DecodeSurface(ReadOnlySpan<byte> src, int width, int height, SourceVtfFormat format)
    {
        byte[] rgba = new byte[width * height * 4];

        switch (format)
        {
            case SourceVtfFormat.Rgba8888:
                src[..rgba.Length].CopyTo(rgba);
                return rgba;

            case SourceVtfFormat.Abgr8888:
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = src[i + 3];     // R
                    rgba[i + 1] = src[i + 2]; // G
                    rgba[i + 2] = src[i + 1]; // B
                    rgba[i + 3] = src[i];     // A
                }
                return rgba;

            case SourceVtfFormat.Argb8888:
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = src[i + 1];     // R
                    rgba[i + 1] = src[i + 2]; // G
                    rgba[i + 2] = src[i + 3]; // B
                    rgba[i + 3] = src[i];     // A
                }
                return rgba;

            case SourceVtfFormat.Bgra8888:
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = src[i + 2];     // R
                    rgba[i + 1] = src[i + 1]; // G
                    rgba[i + 2] = src[i];     // B
                    rgba[i + 3] = src[i + 3]; // A
                }
                return rgba;

            case SourceVtfFormat.Bgrx8888:
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = src[i + 2];
                    rgba[i + 1] = src[i + 1];
                    rgba[i + 2] = src[i];
                    rgba[i + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.Rgb888:
            case SourceVtfFormat.Rgb888BlueScreen:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 3, d += 4)
                {
                    rgba[d] = src[s];
                    rgba[d + 1] = src[s + 1];
                    rgba[d + 2] = src[s + 2];
                    rgba[d + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.Bgr888:
            case SourceVtfFormat.Bgr888BlueScreen:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 3, d += 4)
                {
                    rgba[d] = src[s + 2];
                    rgba[d + 1] = src[s + 1];
                    rgba[d + 2] = src[s];
                    rgba[d + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.I8:
                for (int p = 0, d = 0; p < width * height; p++, d += 4)
                {
                    byte v = src[p];
                    rgba[d] = v;
                    rgba[d + 1] = v;
                    rgba[d + 2] = v;
                    rgba[d + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.Ia88:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 2, d += 4)
                {
                    byte v = src[s];
                    rgba[d] = v;
                    rgba[d + 1] = v;
                    rgba[d + 2] = v;
                    rgba[d + 3] = src[s + 1];
                }
                return rgba;

            case SourceVtfFormat.A8:
                for (int p = 0, d = 0; p < width * height; p++, d += 4)
                {
                    rgba[d] = 255;
                    rgba[d + 1] = 255;
                    rgba[d + 2] = 255;
                    rgba[d + 3] = src[p];
                }
                return rgba;

            case SourceVtfFormat.Rgb565:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 2, d += 4)
                {
                    ushort px = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2));
                    rgba[d] = (byte)(((px >> 11) & 0x1F) * 255 / 31);
                    rgba[d + 1] = (byte)(((px >> 5) & 0x3F) * 255 / 63);
                    rgba[d + 2] = (byte)((px & 0x1F) * 255 / 31);
                    rgba[d + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.Bgra4444:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 2, d += 4)
                {
                    ushort px = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2));
                    rgba[d] = (byte)(((px >> 8) & 0x0F) * 17);
                    rgba[d + 1] = (byte)(((px >> 4) & 0x0F) * 17);
                    rgba[d + 2] = (byte)((px & 0x0F) * 17);
                    rgba[d + 3] = (byte)(((px >> 12) & 0x0F) * 17);
                }
                return rgba;

            case SourceVtfFormat.Bgra5551:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 2, d += 4)
                {
                    ushort px = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2));
                    rgba[d] = (byte)(((px >> 10) & 0x1F) * 255 / 31);
                    rgba[d + 1] = (byte)(((px >> 5) & 0x1F) * 255 / 31);
                    rgba[d + 2] = (byte)((px & 0x1F) * 255 / 31);
                    rgba[d + 3] = (px & 0x8000) != 0 ? (byte)255 : (byte)0;
                }
                return rgba;

            case SourceVtfFormat.Uv88:
                for (int p = 0, s = 0, d = 0; p < width * height; p++, s += 2, d += 4)
                {
                    rgba[d] = (byte)((sbyte)src[s] + 128);
                    rgba[d + 1] = (byte)((sbyte)src[s + 1] + 128);
                    rgba[d + 2] = 255;
                    rgba[d + 3] = 255;
                }
                return rgba;

            case SourceVtfFormat.Dxt1:
            case SourceVtfFormat.Dxt1OneBitAlpha:
                DecodeDxt1(src, width, height, rgba);
                return rgba;

            case SourceVtfFormat.Dxt3:
                DecodeDxt3(src, width, height, rgba);
                return rgba;

            case SourceVtfFormat.Dxt5:
                DecodeDxt5(src, width, height, rgba);
                return rgba;

            default:
                throw new NotSupportedException($"Unsupported VTF decode format: {format} ({(int)format}).");
        }
    }

    private static void DecodeDxt1(ReadOnlySpan<byte> src, int width, int height, byte[] dst)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        Span<byte> palette = stackalloc byte[16];

        int offset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset + 2, 2));
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(offset + 4, 4));
                offset += 8;

                UnpackRgb565(c0, out byte r0, out byte g0, out byte b0);
                UnpackRgb565(c1, out byte r1, out byte g1, out byte b1);

                palette[0] = r0; palette[1] = g0; palette[2] = b0; palette[3] = 255;
                palette[4] = r1; palette[5] = g1; palette[6] = b1; palette[7] = 255;

                if (c0 > c1)
                {
                    palette[8] = (byte)((2 * r0 + r1 + 1) / 3);
                    palette[9] = (byte)((2 * g0 + g1 + 1) / 3);
                    palette[10] = (byte)((2 * b0 + b1 + 1) / 3);
                    palette[11] = 255;

                    palette[12] = (byte)((r0 + 2 * r1 + 1) / 3);
                    palette[13] = (byte)((g0 + 2 * g1 + 1) / 3);
                    palette[14] = (byte)((b0 + 2 * b1 + 1) / 3);
                    palette[15] = 255;
                }
                else
                {
                    palette[8] = (byte)((r0 + r1) / 2);
                    palette[9] = (byte)((g0 + g1) / 2);
                    palette[10] = (byte)((b0 + b1) / 2);
                    palette[11] = 255;

                    palette[12] = 0;
                    palette[13] = 0;
                    palette[14] = 0;
                    palette[15] = 0;
                }

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        int code = (int)((indices >> (2 * (py * 4 + px))) & 0x3);
                        if (x >= width) continue;

                        int di = (y * width + x) * 4;
                        int pi = code * 4;
                        dst[di] = palette[pi];
                        dst[di + 1] = palette[pi + 1];
                        dst[di + 2] = palette[pi + 2];
                        dst[di + 3] = palette[pi + 3];
                    }
                }
            }
        }
    }

    private static void DecodeDxt3(ReadOnlySpan<byte> src, int width, int height, byte[] dst)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        Span<byte> palette = stackalloc byte[12];

        int offset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(offset, 8));
                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset + 8, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset + 10, 2));
                uint colorIndices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(offset + 12, 4));
                offset += 16;

                Build4ColorPalette(c0, c1, palette);

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) continue;
                        int bitIdx = py * 4 + px;
                        int code = (int)((colorIndices >> (2 * bitIdx)) & 0x3);
                        int a4 = (int)((alphaBits >> (4 * bitIdx)) & 0xF);
                        byte alpha = (byte)((a4 << 4) | a4);

                        int di = (y * width + x) * 4;
                        int pi = code * 3;
                        dst[di] = palette[pi];
                        dst[di + 1] = palette[pi + 1];
                        dst[di + 2] = palette[pi + 2];
                        dst[di + 3] = alpha;
                    }
                }
            }
        }
    }

    private static void DecodeDxt5(ReadOnlySpan<byte> src, int width, int height, byte[] dst)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        Span<byte> alphaLut = stackalloc byte[8];
        Span<byte> palette = stackalloc byte[12];

        int offset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                byte a0 = src[offset];
                byte a1 = src[offset + 1];
                alphaLut[0] = a0;
                alphaLut[1] = a1;
                if (a0 > a1)
                {
                    alphaLut[2] = (byte)((6 * a0 + 1 * a1 + 3) / 7);
                    alphaLut[3] = (byte)((5 * a0 + 2 * a1 + 3) / 7);
                    alphaLut[4] = (byte)((4 * a0 + 3 * a1 + 3) / 7);
                    alphaLut[5] = (byte)((3 * a0 + 4 * a1 + 3) / 7);
                    alphaLut[6] = (byte)((2 * a0 + 5 * a1 + 3) / 7);
                    alphaLut[7] = (byte)((1 * a0 + 6 * a1 + 3) / 7);
                }
                else
                {
                    alphaLut[2] = (byte)((4 * a0 + 1 * a1 + 2) / 5);
                    alphaLut[3] = (byte)((3 * a0 + 2 * a1 + 2) / 5);
                    alphaLut[4] = (byte)((2 * a0 + 3 * a1 + 2) / 5);
                    alphaLut[5] = (byte)((1 * a0 + 4 * a1 + 2) / 5);
                    alphaLut[6] = 0;
                    alphaLut[7] = 255;
                }

                ulong alphaIndices =
                    (ulong)src[offset + 2] |
                    ((ulong)src[offset + 3] << 8) |
                    ((ulong)src[offset + 4] << 16) |
                    ((ulong)src[offset + 5] << 24) |
                    ((ulong)src[offset + 6] << 32) |
                    ((ulong)src[offset + 7] << 40);

                ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset + 8, 2));
                ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(offset + 10, 2));
                uint colorIndices = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(offset + 12, 4));
                offset += 16;

                Build4ColorPalette(c0, c1, palette);

                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) continue;
                        int bitIdx = py * 4 + px;
                        int colorCode = (int)((colorIndices >> (2 * bitIdx)) & 0x3);
                        int alphaCode = (int)((alphaIndices >> (3 * bitIdx)) & 0x7);

                        int di = (y * width + x) * 4;
                        int pi = colorCode * 3;
                        dst[di] = palette[pi];
                        dst[di + 1] = palette[pi + 1];
                        dst[di + 2] = palette[pi + 2];
                        dst[di + 3] = alphaLut[alphaCode];
                    }
                }
            }
        }
    }

    private static void Build4ColorPalette(ushort c0, ushort c1, Span<byte> palette)
    {
        UnpackRgb565(c0, out byte r0, out byte g0, out byte b0);
        UnpackRgb565(c1, out byte r1, out byte g1, out byte b1);

        palette[0] = r0; palette[1] = g0; palette[2] = b0;
        palette[3] = r1; palette[4] = g1; palette[5] = b1;
        palette[6] = (byte)((2 * r0 + r1 + 1) / 3);
        palette[7] = (byte)((2 * g0 + g1 + 1) / 3);
        palette[8] = (byte)((2 * b0 + b1 + 1) / 3);
        palette[9] = (byte)((r0 + 2 * r1 + 1) / 3);
        palette[10] = (byte)((g0 + 2 * g1 + 1) / 3);
        palette[11] = (byte)((b0 + 2 * b1 + 1) / 3);
    }

    private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
    {
        int r5 = (c >> 11) & 0x1F;
        int g6 = (c >> 5) & 0x3F;
        int b5 = c & 0x1F;
        r = (byte)((r5 << 3) | (r5 >> 2));
        g = (byte)((g6 << 2) | (g6 >> 4));
        b = (byte)((b5 << 3) | (b5 >> 2));
    }
}
