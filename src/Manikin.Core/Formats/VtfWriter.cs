using System.Numerics;
using Manikin.Core.Models;
using StbImageSharp;

namespace Manikin.Core.Formats;

public enum VtfImageFormat
{
    None = -1,
    Bgr888 = 3,
    Bgra8888 = 12,
    Dxt1 = 13,
    Dxt5 = 15
}

[Flags]
public enum VtfFlags : uint
{
    None = 0,
    PointSample = 0x00000001,
    Trilinear = 0x00000002,
    ClampS = 0x00000004,
    ClampT = 0x00000008,
    Anisotropic = 0x00000010,
    NoMip = 0x00000100,
    NoLod = 0x00000200,
    EightBitAlpha = 0x00002000
}

public sealed record VtfEncodeResult(
    byte[] VtfBytes,
    int Width,
    int Height,
    bool HasAlphaCutout,
    VtfImageFormat Format,
    bool IsSoftGradientOverlay = false,
    float OpaqueRatio = 1.0f,
    bool IsEffectivelyOpaque = true,
    bool HasAnyTransparentPixel = false);

public sealed record DecodedRgbaImage(byte[] RgbaBytes, int Width, int Height);

/// <summary>
/// Pure C# Source Engine VTF v7.2 encoder supporting BGRA8888, DXT1 (BC1), and DXT5 (BC3).
/// Decodes PNG, JPG, TGA, BMP, GIF via StbImageSharp with zero native dependencies.
/// </summary>
public static class VtfWriter
{
    public const int HeaderSizeV72 = 80;

    public static DecodedRgbaImage DecodeToRgba(byte[] encodedImageBytes)
    {
        var img = ImageResult.FromMemory(encodedImageBytes, ColorComponents.RedGreenBlueAlpha);
        return new DecodedRgbaImage(img.Data, img.Width, img.Height);
    }

    public static VtfEncodeResult EncodeFromImageBytes(
        byte[] encodedImageBytes,
        int maxDimension = 1024,
        bool compress = true,
        bool forceUncompressed = false,
        VtfFlags extraFlags = VtfFlags.None,
        bool generateMipmaps = true,
        bool forceOpaqueAlpha = false,
        bool applyHighlightRollOff = false,
        bool requireAlphaChannel = false)
    {
        var decoded = DecodeToRgba(encodedImageBytes);
        return EncodeRgba(decoded.RgbaBytes, decoded.Width, decoded.Height, maxDimension, compress, forceUncompressed, extraFlags, generateMipmaps, forceOpaqueAlpha, applyHighlightRollOff, requireAlphaChannel);
    }

    public static VtfEncodeResult EncodeSolidColor(byte r, byte g, byte b, byte a = 255, int size = 16, bool applyHighlightRollOff = false)
    {
        byte[] rgba = new byte[size * size * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
        return EncodeRgba(rgba, size, size, size, compress: false, forceUncompressed: true, VtfFlags.None, generateMipmaps: true, forceOpaqueAlpha: false, applyHighlightRollOff: applyHighlightRollOff);
    }

    /// <summary>
    /// Applies a hue-preserving C1-continuous soft-knee highlight roll-off to character diffuse RGBA pixels.
    /// Pixels with max(R, G, B) &lt;= 153 (m &lt;= 0.60) are preserved 100% identically so indoor/shadow brightness
    /// never darkens or turns muddy, while bright whites/pastels (154..255) roll off smoothly to max 195 (linear ~0.55),
    /// eliminating HDR bloom blowout under outdoor sunlight and close flashlights while preserving lace/cloud detail.
    /// Must NEVER be applied to normal maps, lightwarps, VGUI portraits, or cuff caps.
    /// </summary>
    public static byte[] ApplyHighlightRollOffRgba(byte[] sourceRgba)
    {
        if (sourceRgba is null || sourceRgba.Length < 4)
            return sourceRgba ?? [];

        byte[] dst = (byte[])sourceRgba.Clone();
        const float knee = 0.60f;
        const float span = 1.0f - knee; // 0.40f
        const float k = 1.4242f;

        for (int i = 0; i + 3 < dst.Length; i += 4)
        {
            byte r = dst[i];
            byte g = dst[i + 1];
            byte b = dst[i + 2];
            byte maxByte = r >= g ? (r >= b ? r : b) : (g >= b ? g : b);
            if (maxByte <= 153)
                continue;

            float m = maxByte / 255.0f;
            if (m <= knee)
                continue;

            float x = (m - knee) / span;
            float mOut = knee + (span * x) / (1.0f + k * x);
            float scale = mOut / m;

            dst[i] = (byte)Math.Clamp((int)MathF.Round(r * scale), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)MathF.Round(g * scale), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)MathF.Round(b * scale), 0, 255);
            // Alpha untouched
        }

        return dst;
    }

    public static VtfEncodeResult EncodeRgba(
        byte[] sourceRgba,
        int sourceWidth,
        int sourceHeight,
        int maxDimension = 1024,
        bool compress = true,
        bool forceUncompressed = false,
        VtfFlags extraFlags = VtfFlags.None,
        bool generateMipmaps = true,
        bool forceOpaqueAlpha = false,
        bool applyHighlightRollOff = false,
        bool requireAlphaChannel = false)
    {
        int targetW = NearestPowerOfTwo(Math.Min(sourceWidth, maxDimension));
        int targetH = NearestPowerOfTwo(Math.Min(sourceHeight, maxDimension));

        byte[] topRgba = (sourceWidth == targetW && sourceHeight == targetH)
            ? ((forceOpaqueAlpha || applyHighlightRollOff) ? (byte[])sourceRgba.Clone() : sourceRgba)
            : ResizeRgba(sourceRgba, sourceWidth, sourceHeight, targetW, targetH);

        if (forceOpaqueAlpha)
        {
            for (int i = 3; i < topRgba.Length; i += 4)
                topRgba[i] = 255;
        }

        if (applyHighlightRollOff)
        {
            topRgba = ApplyHighlightRollOffRgba(topRgba);
        }

        AnalyzeRgba(
            topRgba,
            targetW,
            targetH,
            out bool hasCutoutAlpha,
            out bool isSoftGradientOverlay,
            out float opaqueRatio,
            out bool isEffectivelyOpaque,
            out bool hasAnyTransparentPixel,
            out float refR,
            out float refG,
            out float refB);

        if (forceOpaqueAlpha)
        {
            hasCutoutAlpha = false;
            isSoftGradientOverlay = false;
            opaqueRatio = 1.0f;
            isEffectivelyOpaque = true;
            hasAnyTransparentPixel = false;
        }
        else if (hasCutoutAlpha || isSoftGradientOverlay || (requireAlphaChannel && hasAnyTransparentPixel))
        {
            topRgba = PadCutoutTransparentRgb(topRgba, targetW, targetH);
        }

        bool preserveAlpha = !forceOpaqueAlpha &&
                             (hasCutoutAlpha || isSoftGradientOverlay || (requireAlphaChannel && hasAnyTransparentPixel));

        VtfImageFormat fmt;
        if (forceUncompressed || !compress)
        {
            fmt = VtfImageFormat.Bgra8888;
        }
        else
        {
            fmt = preserveAlpha ? VtfImageFormat.Dxt5 : VtfImageFormat.Dxt1;
        }

        VtfFlags flags = extraFlags;
        if (preserveAlpha || fmt == VtfImageFormat.Dxt5)
            flags |= VtfFlags.EightBitAlpha;
        if (!generateMipmaps)
            flags |= VtfFlags.NoMip | VtfFlags.NoLod;

        byte[] vtf = WriteVtf72(topRgba, targetW, targetH, fmt, flags, generateMipmaps, refR, refG, refB);
        return new VtfEncodeResult(vtf, targetW, targetH, hasCutoutAlpha, fmt, isSoftGradientOverlay, opaqueRatio, isEffectivelyOpaque, hasAnyTransparentPixel);
    }

    /// <summary>
    /// Dilates valid RGB colors from opaque/visible pixels (alpha &gt; <paramref name="alphaCutoff"/>)
    /// outward into neighboring transparent pixels across <paramref name="passes"/> 8-connected iterations,
    /// preserving original alpha values. Eliminates dark/green fringe halos along cutout and soft-alpha
    /// edges during DXT5 block compression and mipmap downsampling.
    /// </summary>
    public static byte[] PadCutoutTransparentRgb(
        byte[] rgba,
        int w,
        int h,
        byte alphaCutoff = 16,
        int passes = 4)
    {
        if (rgba is null || rgba.Length < w * h * 4 || w <= 0 || h <= 0 || passes <= 0)
            return rgba ?? [];

        int pixelCount = w * h;
        byte[] cur = (byte[])rgba.Clone();
        bool[] valid = new bool[pixelCount];
        int validCount = 0;

        for (int i = 0; i < pixelCount; i++)
        {
            if (cur[i * 4 + 3] > alphaCutoff)
            {
                valid[i] = true;
                validCount++;
            }
        }

        if (validCount == 0 || validCount == pixelCount)
            return cur;

        byte[] next = new byte[cur.Length];
        bool[] nextValid = new bool[pixelCount];

        for (int pass = 0; pass < passes; pass++)
        {
            Buffer.BlockCopy(cur, 0, next, 0, cur.Length);
            Array.Copy(valid, nextValid, pixelCount);
            bool changed = false;

            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = rowOffset + x;
                    if (valid[idx])
                        continue;

                    int sumR = 0, sumG = 0, sumB = 0, sumW = 0;
                    int yMin = Math.Max(0, y - 1);
                    int yMax = Math.Min(h - 1, y + 1);
                    int xMin = Math.Max(0, x - 1);
                    int xMax = Math.Min(w - 1, x + 1);

                    for (int ny = yMin; ny <= yMax; ny++)
                    {
                        int nRow = ny * w;
                        for (int nx = xMin; nx <= xMax; nx++)
                        {
                            int nIdx = nRow + nx;
                            if (!valid[nIdx])
                                continue;

                            int nOff = nIdx * 4;
                            int nw = cur[nOff + 3] > alphaCutoff ? cur[nOff + 3] : 1;
                            sumR += cur[nOff + 0] * nw;
                            sumG += cur[nOff + 1] * nw;
                            sumB += cur[nOff + 2] * nw;
                            sumW += nw;
                        }
                    }

                    if (sumW > 0)
                    {
                        int off = idx * 4;
                        next[off + 0] = (byte)Math.Clamp((sumR + (sumW >> 1)) / sumW, 0, 255);
                        next[off + 1] = (byte)Math.Clamp((sumG + (sumW >> 1)) / sumW, 0, 255);
                        next[off + 2] = (byte)Math.Clamp((sumB + (sumW >> 1)) / sumW, 0, 255);
                        // Preserve original alpha untouched
                        nextValid[idx] = true;
                        changed = true;
                    }
                }
            }

            (cur, next) = (next, cur);
            (valid, nextValid) = (nextValid, valid);
            if (!changed)
                break;
        }

        return cur;
    }

    /// <summary>
    /// Generates a flat 4x4 tangent-space normal map VTF (uncompressed BGR888 with CLAMPS | CLAMPT | NOMIP | NOLOD).
    /// Encodes neutral tangent normal (0, 0, +1) as RGB(128, 128, 255) (stored in BGR888 byte order as B=255, G=128, R=128).
    /// Required by Source Engine's phong_ps20b/ps30 shader path so dynamic flashlights sample $lightwarptexture.
    /// </summary>
    public static byte[] CreateFlatNormalVtf()
    {
        const int w = 4;
        const int h = 4;
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4 + 0] = 128; // R (X = 0)
            rgba[i * 4 + 1] = 128; // G (Y = 0)
            rgba[i * 4 + 2] = 255; // B (Z = +1)
            rgba[i * 4 + 3] = 255;
        }

        return WriteVtf72(
            rgba, w, h,
            VtfImageFormat.Bgr888,
            VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod,
            generateMipmaps: false,
            128.0f / 255.0f, 128.0f / 255.0f, 1.0f);
    }

    /// <summary>
    /// Generates a flat shadowless 256x1 lightwarp VTF (uncompressed BGR888 with CLAMPS | CLAMPT | NOMIP | NOLOD).
    /// Calibrated for Source VertexLitGeneric 2.0x overbright space (128/255 * 2.0 ~= 1.0x):
    /// constant neutral RGB(124, 124, 124) (~0.97x) prevents both muddy darkening and HDR bloom blowout.
    /// </summary>
    public static byte[] CreateFlatLightwarpVtf()
    {
        const int w = 256;
        const int h = 1;
        byte[] rgba = new byte[w * h * 4];
        for (int x = 0; x < w; x++)
        {
            rgba[x * 4 + 0] = 124;
            rgba[x * 4 + 1] = 124;
            rgba[x * 4 + 2] = 124;
            rgba[x * 4 + 3] = 255;
        }

        const float refl = 124.0f / 255.0f;
        return WriteVtf72(
            rgba, w, h,
            VtfImageFormat.Bgr888,
            VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod,
            generateMipmaps: false,
            refl, refl, refl);
    }

    /// <summary>
    /// Generates an anime cel-shaded 256x1 lightwarp VTF (uncompressed BGR888 with CLAMPS | CLAMPT | NOMIP | NOLOD).
    /// Calibrated for Source VertexLitGeneric 2.0x overbright space alongside C1 highlight roll-off and $color2 0.94:
    /// shadow floor holds bright clean cool-lavender RGB(58, 56, 60) (~0.455x at 2x) for indoor clarity and rises gently
    /// across t &gt; 0.18 to flat lilToon-like peak RGB(66, 65, 64) (~0.518x at 2x), preventing sunny-map HDR bloom blowout.
    /// </summary>
    public static byte[] CreateAnimeLightwarpVtf()
    {
        const int w = 256;
        const int h = 1;
        byte[] rgba = new byte[w * h * 4];
        for (int x = 0; x < w; x++)
        {
            float t = x / 255.0f;
            float s;
            if (t <= 0.18f)
            {
                s = 0.0f;
            }
            else
            {
                float u = (t - 0.18f) / (1.0f - 0.18f);
                // Smooth gentle anime S-curve mimicking lilToon shallow shadow step
                s = u * u * (3.0f - 2.0f * u);
            }

            byte r = (byte)Math.Clamp((int)MathF.Round(58.0f + (66.0f - 58.0f) * s), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(56.0f + (65.0f - 56.0f) * s), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(60.0f + (64.0f - 60.0f) * s), 0, 255);

            rgba[x * 4 + 0] = r;
            rgba[x * 4 + 1] = g;
            rgba[x * 4 + 2] = b;
            rgba[x * 4 + 3] = 255;
        }

        return WriteVtf72(
            rgba, w, h,
            VtfImageFormat.Bgr888,
            VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod,
            generateMipmaps: false,
            66.0f / 255.0f, 65.0f / 255.0f, 64.0f / 255.0f);
    }

    /// <summary>
    /// Creates the standing HUD portrait VTF (<c>s_panel_&lt;codename&gt;.vtf</c>, 128x128 BGRA8888):
    /// composites the 1:1 character bust onto a clean deep slate blue-gray rounded studio plate.
    /// </summary>
    public static byte[] CreateVguiPanelVtf(byte[]? sourceImageBytes)
    {
        const int size = 128;
        byte[] canvas = new byte[size * size * 4];
        FillRoundedRectGradient(
            canvas, size, size,
            x0: 0, y0: 0, x1: size - 1, y1: size - 1, radius: 6f,
            topR: 28, topG: 37, topB: 50,
            botR: 20, botG: 27, botB: 37,
            alpha: 255,
            borderR: 52, borderG: 66, borderB: 84, borderA: 255);

        byte[] portrait = PrepareCharacterPortraitSquare(sourceImageBytes, size, applyRoundedMaskIfOpaque: true, cornerRadius: 6f);
        CompositeLayerOver(canvas, size, size, portrait, size, size, dstX: 0, dstY: 0, injuredTint: false);
        return EncodeVguiBgraVtf(canvas, size, size);
    }

    /// <summary>
    /// Creates the Valve-spec 256x128 incapacitated HUD background card (<c>s_panel_&lt;codename&gt;_incap.vtf</c>,
    /// strictly 2:1 aspect matching L4D2's 150x75 / 160x80 BackgroundImage):
    /// transparent outer margin (A=0), dark crimson card body (x=14..228, y=18..116),
    /// lower dark HUD info slot (x=18..224, y=62..114) with 1px crimson divider at y=84 for the red health bar &amp; +HP readout,
    /// and a strictly 1:1 aspect character bust at x=20..82, y=0..62 peeking cleanly above the card top edge with zero face distortion or bar overlap.
    /// </summary>
    public static byte[] CreateVguiIncapVtf(byte[]? sourceImageBytes)
    {
        const int w = 256;
        const int h = 128;
        byte[] canvas = new byte[w * h * 4]; // Starts 100% transparent (0, 0, 0, 0)

        // 1. Main critical crimson card body (x=14..228, y=18..116, 4px rounded corners)
        FillRoundedRectGradient(
            canvas, w, h,
            x0: 14, y0: 18, x1: 228, y1: 116, radius: 4f,
            topR: 76, topG: 18, topB: 20,
            botR: 42, botG: 10, botB: 12,
            alpha: 236,
            borderR: 124, borderG: 32, borderB: 36, borderA: 244);

        // 2. Subtle dark crimson diagonal stripe + tactical ECG pulse accent on right upper zone (x=92..220, y=22..58)
        DrawIncapRightAccent(canvas, w, h, x0: 92, y0: 22, x1: 220, y1: 58);

        // 3. Lower dark HUD status slot (x=18..224, y=62..114) matching Valve pak01_dir.vpk s_panel_*_incap
        FillRoundedRectGradient(
            canvas, w, h,
            x0: 18, y0: 62, x1: 224, y1: 114, radius: 2f,
            topR: 9, topG: 9, topB: 12,
            botR: 9, botG: 9, botB: 12,
            alpha: 244,
            borderR: 58, borderG: 18, borderB: 20, borderA: 210);

        // 1px dark crimson divider at y=84 separating health bar (v=64..85) and +HP/name (v=75..116)
        for (int x = 20; x <= 222; x++)
        {
            BlendPixel(canvas, w, h, x, 84, 118, 28, 32, 232);
        }

        // 4. Strictly 1:1 square character bust (62x62 at x=20..82, y=0..62): zero horizontal stretching in 150x75 HUD
        //    and eyes stay completely clear above y=62 health bar slot, head peeking naturally above y=18 card edge.
        const int bustSize = 62;
        byte[] bust = PrepareCharacterPortraitSquare(sourceImageBytes, bustSize, applyRoundedMaskIfOpaque: true, cornerRadius: 5f);
        CompositeLayerOver(canvas, w, h, bust, bustSize, bustSize, dstX: 20, dstY: 0, injuredTint: true);

        return EncodeVguiBgraVtf(canvas, w, h);
    }

    /// <summary>
    /// Creates a Valve-spec 256x256 1:1 square VGUI card for <c>s_panel_lobby_&lt;codename&gt;.vtf</c>
    /// and <c>select_&lt;survivor&gt;.vtf</c> with a refined dark slate inner frame.
    /// </summary>
    public static byte[] CreateVguiLobbyOrSelectVtf(byte[]? sourceImageBytes)
    {
        const int size = 256;
        byte[] canvas = new byte[size * size * 4];

        // Outer dark studio backdrop
        FillRoundedRectGradient(
            canvas, size, size,
            x0: 0, y0: 0, x1: size - 1, y1: size - 1, radius: 8f,
            topR: 32, topG: 42, topB: 56,
            botR: 16, botG: 22, botB: 31,
            alpha: 255,
            borderR: 54, borderG: 68, borderB: 86, borderA: 255);

        // Refined 4px inset inner frame
        FillRoundedRectGradient(
            canvas, size, size,
            x0: 5, y0: 5, x1: size - 6, y1: size - 6, radius: 5f,
            topR: 26, topG: 35, topB: 48,
            botR: 18, botG: 24, botB: 34,
            alpha: 255,
            borderR: 72, borderG: 90, borderB: 112, borderA: 230);

        const int inset = 8;
        int portraitSize = size - inset * 2;
        byte[] portrait = PrepareCharacterPortraitSquare(sourceImageBytes, portraitSize, applyRoundedMaskIfOpaque: true, cornerRadius: 4f);
        CompositeLayerOver(canvas, size, size, portrait, portraitSize, portraitSize, dstX: inset, dstY: inset, injuredTint: false);

        // Re-stroke thin inner frame highlight on top of bottom edge for crisp polish
        DrawRoundedRectOutline(canvas, size, size, 5, 5, size - 6, size - 6, 5f, 76, 94, 118, 170);

        return EncodeVguiBgraVtf(canvas, size, size);
    }

    /// <summary>
    /// Creates a VGUI portrait VTF (BGRA8888, CLAMPS|CLAMPT|NOMIP|NOLOD) cropped/resized to target dimensions.
    /// Delegates standard L4D2 VGUI formats (128x128 panel, 256x128 incap, 256x256 lobby/select) to their
    /// dedicated Valve-aligned card composers.
    /// </summary>
    public static byte[] CreateVguiPortraitVtf(byte[]? sourceImageBytes, int width, int height, bool grayscaleIncap = false)
    {
        if (grayscaleIncap && width == 256 && height == 128)
            return CreateVguiIncapVtf(sourceImageBytes);
        if (!grayscaleIncap && width == 128 && height == 128)
            return CreateVguiPanelVtf(sourceImageBytes);
        if (!grayscaleIncap && width == 256 && height == 256)
            return CreateVguiLobbyOrSelectVtf(sourceImageBytes);

        byte[] rgba = sourceImageBytes is { Length: > 0 }
            ? LoadAndCropPortraitRgba(sourceImageBytes, width, height)
            : CreateDefaultPlaceholderPortraitRgba(width, height);

        if (grayscaleIncap)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                float lum = 0.299f * rgba[i] + 0.587f * rgba[i + 1] + 0.114f * rgba[i + 2];
                rgba[i] = (byte)Math.Clamp((int)MathF.Round(rgba[i] * 0.92f + lum * 0.14f + 12f), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 1] * 0.72f + lum * 0.08f), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 2] * 0.72f + lum * 0.08f), 0, 255);
            }
        }

        return EncodeVguiBgraVtf(rgba, width, height);
    }

    private static byte[] EncodeVguiBgraVtf(byte[] rgba, int width, int height)
    {
        AnalyzeRgba(rgba, width, height, out _, out _, out _, out _, out _, out float r, out float gRef, out float b);
        return WriteVtf72(
            rgba, width, height,
            VtfImageFormat.Bgra8888,
            VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod | VtfFlags.EightBitAlpha,
            generateMipmaps: false,
            r, gRef, b);
    }

    private static byte[] PrepareCharacterPortraitSquare(
        byte[]? sourceImageBytes,
        int size,
        bool applyRoundedMaskIfOpaque,
        float cornerRadius)
    {
        if (sourceImageBytes is not { Length: > 0 })
        {
            return CreateDefaultPlaceholderPortraitRgba(size, size);
        }

        byte[] square = LoadAndCropPortraitRgba(sourceImageBytes, size, size);
        if (applyRoundedMaskIfOpaque && !HasTransparentCutoutCorners(square, size, size))
        {
            ApplyRoundedAlphaMask(square, size, size, cornerRadius);
        }
        return square;
    }

    private static bool HasTransparentCutoutCorners(byte[] rgba, int width, int height)
    {
        if (width <= 2 || height <= 2) return false;
        int transparentCorners = 0;
        if (rgba[3] < 200) transparentCorners++;
        if (rgba[(width - 1) * 4 + 3] < 200) transparentCorners++;
        if (rgba[((height - 1) * width) * 4 + 3] < 200) transparentCorners++;
        if (rgba[((height - 1) * width + (width - 1)) * 4 + 3] < 200) transparentCorners++;
        return transparentCorners >= 2;
    }

    private static void ApplyRoundedAlphaMask(byte[] rgba, int width, int height, float radius)
    {
        if (radius <= 0.5f) return;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float cov = ComputeRoundedRectCoverage(x, y, 0, 0, width - 1, height - 1, radius);
                if (cov >= 0.999f) continue;
                int o = (y * width + x) * 4;
                rgba[o + 3] = (byte)Math.Clamp((int)MathF.Round(rgba[o + 3] * cov), 0, 255);
            }
        }
    }

    private static float ComputeRoundedRectCoverage(int x, int y, int x0, int y0, int x1, int y1, float radius)
    {
        if (x < x0 || x > x1 || y < y0 || y > y1) return 0f;
        float r = MathF.Min(radius, MathF.Min((x1 - x0) * 0.5f, (y1 - y0) * 0.5f));
        if (r <= 0.5f) return 1f;

        float dx = 0f;
        if (x < x0 + r) dx = (x0 + r) - x;
        else if (x > x1 - r) dx = x - (x1 - r);

        float dy = 0f;
        if (y < y0 + r) dy = (y0 + r) - y;
        else if (y > y1 - r) dy = y - (y1 - r);

        if (dx == 0f || dy == 0f) return 1f;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        return Math.Clamp(r + 0.5f - dist, 0f, 1f);
    }

    private static void FillRoundedRectGradient(
        byte[] canvas, int w, int h,
        int x0, int y0, int x1, int y1, float radius,
        byte topR, byte topG, byte topB,
        byte botR, byte botG, byte botB,
        byte alpha,
        byte borderR, byte borderG, byte borderB, byte borderA)
    {
        int xMin = Math.Max(0, x0);
        int xMax = Math.Min(w - 1, x1);
        int yMin = Math.Max(0, y0);
        int yMax = Math.Min(h - 1, y1);
        float spanY = Math.Max(1f, y1 - y0);

        for (int y = yMin; y <= yMax; y++)
        {
            float t = Math.Clamp((y - y0) / spanY, 0f, 1f);
            byte fillR = (byte)Math.Clamp((int)MathF.Round(topR + (botR - topR) * t), 0, 255);
            byte fillG = (byte)Math.Clamp((int)MathF.Round(topG + (botG - topG) * t), 0, 255);
            byte fillB = (byte)Math.Clamp((int)MathF.Round(topB + (botB - topB) * t), 0, 255);

            for (int x = xMin; x <= xMax; x++)
            {
                float outerCov = ComputeRoundedRectCoverage(x, y, x0, y0, x1, y1, radius);
                if (outerCov <= 0.001f) continue;

                float innerCov = ComputeRoundedRectCoverage(x, y, x0 + 1, y0 + 1, x1 - 1, y1 - 1, MathF.Max(0f, radius - 1f));
                float borderMix = Math.Clamp(outerCov - innerCov, 0f, 1f);

                byte pr = (byte)Math.Clamp((int)MathF.Round(fillR * (1f - borderMix) + borderR * borderMix), 0, 255);
                byte pg = (byte)Math.Clamp((int)MathF.Round(fillG * (1f - borderMix) + borderG * borderMix), 0, 255);
                byte pb = (byte)Math.Clamp((int)MathF.Round(fillB * (1f - borderMix) + borderB * borderMix), 0, 255);
                byte pa = (byte)Math.Clamp((int)MathF.Round((alpha * (1f - borderMix) + borderA * borderMix) * outerCov), 0, 255);
                BlendPixel(canvas, w, h, x, y, pr, pg, pb, pa);
            }
        }
    }

    private static void DrawRoundedRectOutline(
        byte[] canvas, int w, int h,
        int x0, int y0, int x1, int y1, float radius,
        byte r, byte g, byte b, byte a)
    {
        int xMin = Math.Max(0, x0);
        int xMax = Math.Min(w - 1, x1);
        int yMin = Math.Max(0, y0);
        int yMax = Math.Min(h - 1, y1);
        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = xMin; x <= xMax; x++)
            {
                float outerCov = ComputeRoundedRectCoverage(x, y, x0, y0, x1, y1, radius);
                if (outerCov <= 0.001f) continue;
                float innerCov = ComputeRoundedRectCoverage(x, y, x0 + 1, y0 + 1, x1 - 1, y1 - 1, MathF.Max(0f, radius - 1f));
                float edge = Math.Clamp(outerCov - innerCov, 0f, 1f);
                if (edge > 0.02f)
                {
                    BlendPixel(canvas, w, h, x, y, r, g, b, (byte)Math.Clamp((int)MathF.Round(a * edge), 0, 255));
                }
            }
        }
    }

    private static void DrawIncapRightAccent(byte[] canvas, int w, int h, int x0, int y0, int x1, int y1)
    {
        // Subtle dark crimson diagonal hatch inside the upper-right banner area
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int diag = (x + y) % 10;
                if (diag is 0 or 1)
                {
                    BlendPixel(canvas, w, h, x, y, 108, 24, 28, 42);
                }
            }
        }

        // Clean tactical ECG heartbeat pulse trace across y = 41
        int baseY = (y0 + y1) / 2 + 1;
        int prevY = baseY;
        for (int x = x0 + 4; x <= x1 - 4; x++)
        {
            int rel = x - (x0 + 4);
            int curY = baseY;
            if (rel is >= 28 and <= 31) curY = baseY - (rel - 27) * 1;
            else if (rel is >= 32 and <= 35) curY = baseY - (36 - rel) * 1;
            else if (rel is >= 44 and <= 46) curY = baseY + (rel - 43) * 2;
            else if (rel is >= 47 and <= 50) curY = baseY + 6 - (rel - 46) * 5;
            else if (rel is >= 51 and <= 54) curY = baseY - 14 + (rel - 50) * 6;
            else if (rel is >= 55 and <= 58) curY = baseY + 10 - (rel - 54) * 2;
            else if (rel is >= 68 and <= 73) curY = baseY - (int)MathF.Round(3f * MathF.Sin((rel - 68) / 5f * MathF.PI));

            int yLo = Math.Min(prevY, curY);
            int yHi = Math.Max(prevY, curY);
            for (int py = yLo; py <= yHi; py++)
            {
                BlendPixel(canvas, w, h, x, py, 168, 44, 48, 165);
            }
            prevY = curY;
        }
    }

    private static void CompositeLayerOver(
        byte[] dst, int dstW, int dstH,
        byte[] src, int srcW, int srcH,
        int dstX, int dstY,
        bool injuredTint)
    {
        for (int sy = 0; sy < srcH; sy++)
        {
            int dy = dstY + sy;
            if (dy < 0 || dy >= dstH) continue;
            for (int sx = 0; sx < srcW; sx++)
            {
                int dx = dstX + sx;
                if (dx < 0 || dx >= dstW) continue;
                int so = (sy * srcW + sx) * 4;
                byte sa = src[so + 3];
                if (sa == 0) continue;

                byte sr = src[so];
                byte sg = src[so + 1];
                byte sb = src[so + 2];
                if (injuredTint)
                {
                    // Warm injured crimson atmosphere while preserving clear anime eyes, hair hue, and facial contrast
                    float lum = 0.299f * sr + 0.587f * sg + 0.114f * sb;
                    sr = (byte)Math.Clamp((int)MathF.Round(sr * 0.92f + lum * 0.14f + 12f), 0, 255);
                    sg = (byte)Math.Clamp((int)MathF.Round(sg * 0.72f + lum * 0.08f), 0, 255);
                    sb = (byte)Math.Clamp((int)MathF.Round(sb * 0.72f + lum * 0.08f), 0, 255);
                }

                BlendPixel(dst, dstW, dstH, dx, dy, sr, sg, sb, sa);
            }
        }
    }

    private static void BlendPixel(byte[] canvas, int w, int h, int x, int y, byte sr, byte sg, byte sb, byte sa)
    {
        if (x < 0 || x >= w || y < 0 || y >= h || sa == 0) return;
        int o = (y * w + x) * 4;
        float aSrc = sa / 255f;
        float aDst = canvas[o + 3] / 255f;
        float outA = aSrc + aDst * (1f - aSrc);
        if (outA <= 1e-5f)
        {
            canvas[o] = canvas[o + 1] = canvas[o + 2] = canvas[o + 3] = 0;
            return;
        }

        float r = (sr * aSrc + canvas[o] * aDst * (1f - aSrc)) / outA;
        float g = (sg * aSrc + canvas[o + 1] * aDst * (1f - aSrc)) / outA;
        float b = (sb * aSrc + canvas[o + 2] * aDst * (1f - aSrc)) / outA;
        canvas[o] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
        canvas[o + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
        canvas[o + 2] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
        canvas[o + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
    }

    /// <summary>
    /// Creates a standard Baseline RGB JPEG suitable for L4D2 <c>addonimage.jpg</c> at VPK root.
    /// </summary>
    public static byte[] CreateAddonImageJpg(byte[]? sourceImageBytes, int width = 256, int height = 256, int quality = 90)
    {
        byte[] rgba = sourceImageBytes is { Length: > 0 }
            ? LoadAndCropPortraitRgba(sourceImageBytes, width, height)
            : CreateDefaultPlaceholderPortraitRgba(width, height);

        // Composite onto a clean dark studio backdrop so any alpha channel yields crisp opaque RGB
        byte[] rgb = new byte[width * height * 3];
        const float bgR = 24f;
        const float bgG = 28f;
        const float bgB = 38f;
        for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 3)
        {
            float a = rgba[i + 3] / 255f;
            float invA = 1f - a;
            rgb[j] = (byte)Math.Clamp((int)MathF.Round(rgba[i] * a + bgR * invA), 0, 255);
            rgb[j + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 1] * a + bgG * invA), 0, 255);
            rgb[j + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 2] * a + bgB * invA), 0, 255);
        }

        using var ms = new MemoryStream();
        var writer = new StbImageWriteSharp.ImageWriter();
        writer.WriteJpg(rgb, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlue, ms, Math.Clamp(quality, 50, 98));
        return ms.ToArray();
    }

    private static byte[] LoadAndCropPortraitRgba(byte[] bytes, int width, int height)
    {
        var src = DecodeToRgba(bytes);
        float targetAspect = width / (float)height;
        float srcAspect = src.Width / (float)src.Height;

        int cropX = 0, cropY = 0, cropW = src.Width, cropH = src.Height;
        if (srcAspect > targetAspect)
        {
            cropW = Math.Max(1, (int)MathF.Round(src.Height * targetAspect));
            cropX = Math.Max(0, (src.Width - cropW) / 2);
        }
        else if (srcAspect < targetAspect)
        {
            cropH = Math.Max(1, (int)MathF.Round(src.Width / targetAspect));
            cropY = 0; // Anchor to top so character face stays centered
        }

        byte[] cropped = new byte[cropW * cropH * 4];
        for (int y = 0; y < cropH; y++)
        {
            int sy = Math.Min(cropY + y, src.Height - 1);
            Buffer.BlockCopy(src.RgbaBytes, (sy * src.Width + cropX) * 4, cropped, y * cropW * 4, cropW * 4);
        }

        return (cropW == width && cropH == height)
            ? cropped
            : ResizeRgba(cropped, cropW, cropH, width, height);
    }

    private static byte[] CreateDefaultPlaceholderPortraitRgba(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            float t = y / (float)Math.Max(1, height - 1);
            byte r = (byte)(42 + (int)(26 * (1 - t)));
            byte g = (byte)(48 + (int)(32 * (1 - t)));
            byte b = (byte)(66 + (int)(44 * (1 - t)));
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                rgba[o] = r;
                rgba[o + 1] = g;
                rgba[o + 2] = b;
                rgba[o + 3] = 255;
            }
        }
        return rgba;
    }

    public static byte[] WriteVtf72(
        byte[] topLevelRgba,
        int width,
        int height,
        VtfImageFormat format,
        VtfFlags flags,
        bool generateMipmaps,
        float reflectivityR,
        float reflectivityG,
        float reflectivityB)
    {
        // Build mipmap pyramid from largest (index 0) to smallest (1x1)
        var mipLevels = new List<(int W, int H, byte[] Rgba)> { (width, height, topLevelRgba) };
        if (generateMipmaps)
        {
            int cw = width, ch = height;
            byte[] cur = topLevelRgba;
            while (cw > 1 || ch > 1)
            {
                int nw = Math.Max(1, cw >> 1);
                int nh = Math.Max(1, ch >> 1);
                cur = DownsampleBox2x(cur, cw, ch, nw, nh);
                mipLevels.Add((nw, nh, cur));
                cw = nw;
                ch = nh;
            }
        }

        // Low-res thumbnail (16x16 DXT1 if image >= 16x16 and mipmapped; skip for NoMip textures like lightwarp/VGUI)
        byte lowResW = 0, lowResH = 0;
        VtfImageFormat lowResFmt = VtfImageFormat.None;
        byte[] lowResBytes = [];
        if (width >= 16 && height >= 16 && (flags & VtfFlags.NoMip) == 0)
        {
            lowResW = 16;
            lowResH = 16;
            lowResFmt = VtfImageFormat.Dxt1;
            var thumb = mipLevels.FirstOrDefault(m => m.W == 16 && m.H == 16);
            byte[] thumbRgba = thumb.Rgba ?? DownsampleNearest(topLevelRgba, width, height, 16, 16);
            lowResBytes = DxtEncoder.EncodeDxt1(thumbRgba, 16, 16);
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // 80-byte VTF v7.2 header
        bw.Write((byte)'V'); bw.Write((byte)'T'); bw.Write((byte)'F'); bw.Write((byte)0); // 0..3
        bw.Write(7u);                                // 4..7 major version
        bw.Write(2u);                                // 8..11 minor version
        bw.Write((uint)HeaderSizeV72);               // 12..15 header size (80)
        bw.Write((ushort)width);                     // 16..17
        bw.Write((ushort)height);                    // 18..19
        bw.Write((uint)flags);                       // 20..23
        bw.Write((ushort)1);                         // 24..25 frames
        bw.Write((ushort)0);                         // 26..27 firstFrame
        bw.Write(0u);                                // 28..31 padding0
        bw.Write(reflectivityR);                     // 32..35
        bw.Write(reflectivityG);                     // 36..39
        bw.Write(reflectivityB);                     // 40..43
        bw.Write(0u);                                // 44..47 padding1
        bw.Write(1.0f);                              // 48..51 bumpmapScale
        bw.Write((int)format);                       // 52..55 highResImageFormat
        bw.Write((byte)mipLevels.Count);             // 56 mipmapCount
        bw.Write((int)lowResFmt);                    // 57..60 lowResImageFormat
        bw.Write(lowResW);                           // 61 lowResImageWidth
        bw.Write(lowResH);                           // 62 lowResImageHeight
        bw.Write((ushort)1);                         // 63..64 depth (v7.2)
        for (int p = 0; p < 15; p++) bw.Write((byte)0); // 65..79 pad to 80 bytes

        // Write low-res image first
        if (lowResBytes.Length > 0)
            bw.Write(lowResBytes);

        // Write high-res mipmaps from SMALLEST to LARGEST
        for (int i = mipLevels.Count - 1; i >= 0; i--)
        {
            var (mw, mh, mRgba) = mipLevels[i];
            byte[] encoded = format switch
            {
                VtfImageFormat.Bgr888 => ConvertRgbaToBgr(mRgba),
                VtfImageFormat.Bgra8888 => ConvertRgbaToBgra(mRgba),
                VtfImageFormat.Dxt1 => DxtEncoder.EncodeDxt1(mRgba, mw, mh),
                VtfImageFormat.Dxt5 => DxtEncoder.EncodeDxt5(mRgba, mw, mh),
                _ => throw new NotSupportedException($"Unsupported VTF format: {format}")
            };
            bw.Write(encoded);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static void AnalyzeRgba(
        byte[] rgba,
        int width,
        int height,
        out bool hasCutoutAlpha,
        out bool isSoftGradientOverlay,
        out float opaqueRatio,
        out bool isEffectivelyOpaque,
        out bool hasAnyTransparentPixel,
        out float avgR,
        out float avgG,
        out float avgB)
    {
        int totalPixels = width * height;
        long sumR = 0, sumG = 0, sumB = 0;
        int transparentCount = 0;
        int emptyUnder20Count = 0;
        int emptyCount = 0;
        int visibleCount = 0;
        int midSemiCount = 0;
        int solidOpaqueCount = 0;

        for (int i = 0; i < totalPixels; i++)
        {
            int o = i * 4;
            byte a = rgba[o + 3];
            sumR += rgba[o];
            sumG += rgba[o + 1];
            sumB += rgba[o + 2];
            if (a < 245) transparentCount++;
            if (a < 20) emptyUnder20Count++;
            if (a < 10)
            {
                emptyCount++;
            }
            else
            {
                visibleCount++;
                if (a >= 20 && a <= 224)
                    midSemiCount++;
                if (a >= 240)
                    solidOpaqueCount++;
            }
        }

        float emptyUnder20Ratio = totalPixels > 0 ? (float)emptyUnder20Count / totalPixels : 0f;
        float transparentRatio = totalPixels > 0 ? (float)transparentCount / totalPixels : 0f;
        hasAnyTransparentPixel = transparentCount > 0;
        isEffectivelyOpaque = emptyUnder20Ratio < 0.0005f && transparentRatio < 0.005f;
        hasCutoutAlpha = !isEffectivelyOpaque && transparentCount > totalPixels / 2000;

        float visibleRatio = totalPixels > 0 ? (float)visibleCount / totalPixels : 0f;
        opaqueRatio = totalPixels > 0 ? (float)solidOpaqueCount / totalPixels : 1f;
        float emptyRatio = totalPixels > 0 ? (float)emptyCount / totalPixels : 0f;
        float midSemiOfVisible = visibleCount > 0 ? (float)midSemiCount / visibleCount : 0f;

        // Soft semi-transparent decal/overlay heuristic (100% texture-histogram driven, zero name hardcoding):
        // True face-shadow / blush / expression decals consist primarily of soft gradient alpha (0.08..0.88)
        // with low solid-opaque area (< 25% of canvas), unlike solid skin masks with eye cutouts (opaqueRatio ~90%)
        // or crisp hair/lace/eyelash cutouts (midSemiOfVisible < 30%).
        isSoftGradientOverlay =
            !isEffectivelyOpaque &&
            visibleCount >= 16 &&
            visibleRatio >= 0.0005f &&
            opaqueRatio < 0.25f &&
            ((emptyRatio >= 0.15f && midSemiOfVisible >= 0.45f) ||
             (opaqueRatio < 0.05f && midSemiOfVisible >= 0.70f));

        double denom = Math.Max(1.0, totalPixels * 255.0);
        avgR = (float)(sumR / denom);
        avgG = (float)(sumG / denom);
        avgB = (float)(sumB / denom);
    }

    private static byte[] ResizeRgba(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        float scaleX = sw / (float)dw;
        float scaleY = sh / (float)dh;

        // Area averaging when downscaling (>= 1.5x), bilinear interpolation when upscaling or slight resize.
        // Uses alpha-weighted RGB accumulation (falling back to unweighted mean when all alpha == 0)
        // so transparent cutout margins never bleed dark/green fringe colors into opaque edges.
        if (scaleX >= 1.5f || scaleY >= 1.5f)
        {
            for (int y = 0; y < dh; y++)
            {
                float y0 = y * scaleY;
                float y1 = Math.Min(sh, (y + 1) * scaleY);
                int iy0 = Math.Clamp((int)MathF.Floor(y0), 0, sh - 1);
                int iy1 = Math.Clamp((int)MathF.Ceiling(y1), iy0 + 1, sh);

                for (int x = 0; x < dw; x++)
                {
                    float x0 = x * scaleX;
                    float x1 = Math.Min(sw, (x + 1) * scaleX);
                    int ix0 = Math.Clamp((int)MathF.Floor(x0), 0, sw - 1);
                    int ix1 = Math.Clamp((int)MathF.Ceiling(x1), ix0 + 1, sw);

                    float rW = 0, gW = 0, bW = 0, waSum = 0;
                    float rRaw = 0, gRaw = 0, bRaw = 0, aSum = 0, wSum = 0;
                    for (int sy = iy0; sy < iy1; sy++)
                    {
                        float wy = Math.Min(y1, sy + 1) - Math.Max(y0, sy);
                        if (wy <= 0f) wy = 1f;
                        int row = sy * sw;
                        for (int sx = ix0; sx < ix1; sx++)
                        {
                            float wx = Math.Min(x1, sx + 1) - Math.Max(x0, sx);
                            if (wx <= 0f) wx = 1f;
                            float w = wx * wy;
                            int o = (row + sx) * 4;
                            float aVal = src[o + 3];
                            float wa = w * aVal;
                            rW += src[o] * wa;
                            gW += src[o + 1] * wa;
                            bW += src[o + 2] * wa;
                            waSum += wa;

                            rRaw += src[o] * w;
                            gRaw += src[o + 1] * w;
                            bRaw += src[o + 2] * w;
                            aSum += aVal * w;
                            wSum += w;
                        }
                    }

                    float invW = wSum > 1e-6f ? 1f / wSum : 1f;
                    int dstO = (y * dw + x) * 4;
                    if (waSum > 1e-4f)
                    {
                        float invWa = 1f / waSum;
                        dst[dstO] = (byte)Math.Clamp((int)MathF.Round(rW * invWa), 0, 255);
                        dst[dstO + 1] = (byte)Math.Clamp((int)MathF.Round(gW * invWa), 0, 255);
                        dst[dstO + 2] = (byte)Math.Clamp((int)MathF.Round(bW * invWa), 0, 255);
                    }
                    else
                    {
                        dst[dstO] = (byte)Math.Clamp((int)MathF.Round(rRaw * invW), 0, 255);
                        dst[dstO + 1] = (byte)Math.Clamp((int)MathF.Round(gRaw * invW), 0, 255);
                        dst[dstO + 2] = (byte)Math.Clamp((int)MathF.Round(bRaw * invW), 0, 255);
                    }
                    dst[dstO + 3] = (byte)Math.Clamp((int)MathF.Round(aSum * invW), 0, 255);
                }
            }
            return dst;
        }

        for (int y = 0; y < dh; y++)
        {
            float fy = (y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float ty = Math.Clamp(fy - y0, 0f, 1f);

            for (int x = 0; x < dw; x++)
            {
                float fx = (x + 0.5f) * scaleX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float tx = Math.Clamp(fx - x0, 0f, 1f);

                int p00 = (y0 * sw + x0) * 4;
                int p10 = (y0 * sw + x1) * 4;
                int p01 = (y1 * sw + x0) * 4;
                int p11 = (y1 * sw + x1) * 4;
                int dstO = (y * dw + x) * 4;

                float w00 = (1f - tx) * (1f - ty);
                float w10 = tx * (1f - ty);
                float w01 = (1f - tx) * ty;
                float w11 = tx * ty;

                float a00 = src[p00 + 3];
                float a10 = src[p10 + 3];
                float a01 = src[p01 + 3];
                float a11 = src[p11 + 3];
                float alphaOut = w00 * a00 + w10 * a10 + w01 * a01 + w11 * a11;

                if (alphaOut > 1e-4f)
                {
                    float invWa = 1f / alphaOut;
                    for (int c = 0; c < 3; c++)
                    {
                        float val = (src[p00 + c] * w00 * a00 +
                                     src[p10 + c] * w10 * a10 +
                                     src[p01 + c] * w01 * a01 +
                                     src[p11 + c] * w11 * a11) * invWa;
                        dst[dstO + c] = (byte)Math.Clamp((int)MathF.Round(val), 0, 255);
                    }
                }
                else
                {
                    for (int c = 0; c < 3; c++)
                    {
                        float val = src[p00 + c] * w00 + src[p10 + c] * w10 + src[p01 + c] * w01 + src[p11 + c] * w11;
                        dst[dstO + c] = (byte)Math.Clamp((int)MathF.Round(val), 0, 255);
                    }
                }
                dst[dstO + 3] = (byte)Math.Clamp((int)MathF.Round(alphaOut), 0, 255);
            }
        }
        return dst;
    }

    private static byte[] ConvertRgbaToBgr(byte[] rgba)
    {
        int pixels = rgba.Length / 4;
        byte[] bgr = new byte[pixels * 3];
        for (int i = 0; i < pixels; i++)
        {
            int si = i * 4;
            int di = i * 3;
            bgr[di + 0] = rgba[si + 2];
            bgr[di + 1] = rgba[si + 1];
            bgr[di + 2] = rgba[si + 0];
        }
        return bgr;
    }

    private static byte[] ConvertRgbaToBgra(byte[] rgba)
    {
        byte[] bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i + 0] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i + 0];
            bgra[i + 3] = rgba[i + 3];
        }
        return bgra;
    }

    private static byte[] DownsampleBox2x(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(y * 2, sh - 1);
            int sy1 = Math.Min(sy0 + 1, sh - 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(x * 2, sw - 1);
                int sx1 = Math.Min(sx0 + 1, sw - 1);

                int p00 = (sy0 * sw + sx0) * 4;
                int p10 = (sy0 * sw + sx1) * 4;
                int p01 = (sy1 * sw + sx0) * 4;
                int p11 = (sy1 * sw + sx1) * 4;
                int o = (y * dw + x) * 4;

                int a00 = src[p00 + 3];
                int a10 = src[p10 + 3];
                int a01 = src[p01 + 3];
                int a11 = src[p11 + 3];
                int aSum = a00 + a10 + a01 + a11;

                if (aSum > 0)
                {
                    int half = aSum >> 1;
                    for (int c = 0; c < 3; c++)
                    {
                        int weighted = src[p00 + c] * a00 + src[p10 + c] * a10 + src[p01 + c] * a01 + src[p11 + c] * a11;
                        dst[o + c] = (byte)Math.Clamp((weighted + half) / aSum, 0, 255);
                    }
                }
                else
                {
                    for (int c = 0; c < 3; c++)
                    {
                        dst[o + c] = (byte)((src[p00 + c] + src[p10 + c] + src[p01 + c] + src[p11 + c] + 2) >> 2);
                    }
                }
                dst[o + 3] = (byte)((aSum + 2) >> 2);
            }
        }
        return dst;
    }

    private static byte[] DownsampleNearest(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            int sy = y * sh / dh;
            for (int x = 0; x < dw; x++)
            {
                int sx = x * sw / dw;
                int s = (sy * sw + sx) * 4;
                int d = (y * dw + x) * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = src[s + 3];
            }
        }
        return dst;
    }

    public static byte[] EncodeRgbaToTga(byte[] rgba, int width, int height)
    {
        byte[] tga = new byte[18 + width * height * 4];
        tga[2] = 2; // Uncompressed true-color
        tga[12] = (byte)(width & 0xFF);
        tga[13] = (byte)((width >> 8) & 0xFF);
        tga[14] = (byte)(height & 0xFF);
        tga[15] = (byte)((height >> 8) & 0xFF);
        tga[16] = 32;   // 32 bpp BGRA
        tga[17] = 0x28; // Top-left origin + 8 alpha bits

        int dst = 18;
        for (int i = 0; i < width * height * 4; i += 4)
        {
            tga[dst++] = rgba[i + 2]; // B
            tga[dst++] = rgba[i + 1]; // G
            tga[dst++] = rgba[i];     // R
            tga[dst++] = rgba[i + 3]; // A
        }
        return tga;
    }

    public static int NearestPowerOfTwo(int value)
    {
        if (value <= 1) return 1;
        int p = 1;
        while (p * 2 <= value && p < 4096) p <<= 1;
        // Choose closest power of two without exceeding 4096
        if (p < 4096 && (value - p) > (p * 2 - value))
            return p * 2;
        return p;
    }
}
