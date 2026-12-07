using Manikin.Core.Models;

namespace Manikin.Core.Formats;

/// <summary>
/// Live-preview RGBA8888 buffers for all 4 L4D2 survivor VGUI slots at their true in-game resolutions:
/// Panel (128x128), Incap (256x128), Lobby (256x256), Select (256x256).
/// </summary>
public sealed record VguiPortraitSlotRgbaSet(
    byte[] PanelRgba,
    byte[] IncapRgba,
    byte[] LobbyRgba,
    byte[] SelectRgba);

/// <summary>
/// Compiled VTF v7.2 + addonimage.jpg payloads ready to write into a L4D2 VPK.
/// </summary>
public sealed record VguiPortraitEncodedSet(
    byte[] PanelVtf,
    byte[] IncapVtf,
    byte[] LobbyVtf,
    byte[] SelectVtf,
    byte[] AddonImageJpg);

/// <summary>
/// Unified WYSIWYG compositor for all 4 L4D2 survivor VGUI portrait slots
/// (<c>s_panel_*</c> 128x128, <c>s_panel_*_incap</c> 256x128, <c>s_panel_lobby_*</c> 256x256, <c>select_*</c> 256x256).
/// Used identically by both the interactive WPF Portrait Studio live preview and <see cref="Compiler.ManikinConverter"/> VPK export.
/// </summary>
public static class VguiPortraitComposer
{
    public const int PanelSize = 128;
    public const int IncapWidth = 256;
    public const int IncapHeight = 128;
    public const int LobbySize = 256;
    public const int SelectSize = 256;

    /// <summary>
    /// Composes all 4 L4D2 VGUI slots as RGBA8888 buffers using the supplied main/incap source images
    /// and <see cref="VguiPortraitSettings"/>.
    /// </summary>
    public static VguiPortraitSlotRgbaSet ComposeAllFourSlots(
        byte[]? mainSourceBytes,
        byte[]? incapSourceBytes,
        VguiPortraitSettings? settings)
    {
        var cfg = settings ?? new VguiPortraitSettings();
        float zoom = Math.Clamp(cfg.Zoom, 0.5f, 3.0f);
        float panX = Math.Clamp(cfg.PanX, -1.0f, 1.0f);
        float panY = Math.Clamp(cfg.PanY, -1.0f, 1.0f);

        DecodedRgbaImage? mainDecoded = TryDecode(mainSourceBytes);
        DecodedRgbaImage? incapDecoded = cfg.UseCustomIncapImage && incapSourceBytes is { Length: > 0 }
            ? TryDecode(incapSourceBytes)
            : null;

        byte[] panelRgba = ComposePanelRgba(mainDecoded, cfg, zoom, panX, panY);
        byte[] incapRgba = ComposeIncapRgba(incapDecoded ?? mainDecoded, cfg, zoom, panX, panY);
        byte[] lobbyRgba = ComposeLobbyOrSelectRgba(mainDecoded, cfg, zoom, panX, panY, isSelectCard: false);
        byte[] selectRgba = ComposeLobbyOrSelectRgba(mainDecoded, cfg, zoom, panX, panY, isSelectCard: true);

        return new VguiPortraitSlotRgbaSet(panelRgba, incapRgba, lobbyRgba, selectRgba);
    }

    /// <summary>
    /// Composes and encodes all 4 L4D2 VGUI VTF files plus <c>addonimage.jpg</c> (256x256).
    /// </summary>
    public static VguiPortraitEncodedSet ComposeAndEncodeAll(
        byte[]? mainSourceBytes,
        byte[]? incapSourceBytes,
        VguiPortraitSettings? settings)
    {
        var cfg = settings ?? new VguiPortraitSettings();
        var slots = ComposeAllFourSlots(mainSourceBytes, incapSourceBytes, cfg);

        byte[] panelVtf = EncodeVguiBgraVtf(slots.PanelRgba, PanelSize, PanelSize);
        byte[] incapVtf = EncodeVguiBgraVtf(slots.IncapRgba, IncapWidth, IncapHeight);
        byte[] lobbyVtf = EncodeVguiBgraVtf(slots.LobbyRgba, LobbySize, LobbySize);
        byte[] selectVtf = EncodeVguiBgraVtf(slots.SelectRgba, SelectSize, SelectSize);
        byte[] addonJpg = EncodeRgbaToAddonJpg(slots.LobbyRgba, LobbySize, LobbySize, quality: 90);

        return new VguiPortraitEncodedSet(panelVtf, incapVtf, lobbyVtf, selectVtf, addonJpg);
    }

    /// <summary>
    /// Renders a studio background plate of the requested size and preset into a fresh RGBA8888 buffer.
    /// </summary>
    public static byte[] RenderBackgroundLayer(
        int width,
        int height,
        PortraitBackgroundPreset preset,
        string? customHex,
        float cornerRadius = 6f,
        bool drawBorder = true)
    {
        byte[] canvas = new byte[width * height * 4];
        if (preset == PortraitBackgroundPreset.Transparent)
            return canvas;

        GetPresetPalette(
            preset,
            customHex,
            out byte topR, out byte topG, out byte topB,
            out byte botR, out byte botG, out byte botB,
            out byte glowR, out byte glowG, out byte glowB, out float glowStrength,
            out byte borderR, out byte borderG, out byte borderB);

        int x1 = width - 1;
        int y1 = height - 1;
        float spanY = Math.Max(1f, y1);
        float glowCx = width * 0.50f;
        float glowCy = height * 0.42f;
        float glowRad = MathF.Max(width, height) * 0.62f;

        for (int y = 0; y < height; y++)
        {
            float ty = Math.Clamp(y / spanY, 0f, 1f);
            float baseR = topR + (botR - topR) * ty;
            float baseG = topG + (botG - topG) * ty;
            float baseB = topB + (botB - topB) * ty;

            for (int x = 0; x < width; x++)
            {
                float outerCov = ComputeRoundedRectCoverage(x, y, 0, 0, x1, y1, cornerRadius);
                if (outerCov <= 0.001f)
                    continue;

                float r = baseR;
                float g = baseG;
                float b = baseB;

                if (glowStrength > 0.001f)
                {
                    float dx = (x - glowCx) / glowRad;
                    float dy = (y - glowCy) / glowRad;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < 1.0f)
                    {
                        float falloff = (1.0f - d2) * (1.0f - d2) * glowStrength;
                        r += (glowR - r) * falloff;
                        g += (glowG - g) * falloff;
                        b += (glowB - b) * falloff;
                    }
                }

                float borderMix = 0f;
                if (drawBorder)
                {
                    float innerCov = ComputeRoundedRectCoverage(x, y, 1, 1, x1 - 1, y1 - 1, MathF.Max(0f, cornerRadius - 1f));
                    borderMix = Math.Clamp(outerCov - innerCov, 0f, 1f);
                }

                int o = (y * width + x) * 4;
                canvas[o + 0] = (byte)Math.Clamp((int)MathF.Round(r * (1f - borderMix) + borderR * borderMix), 0, 255);
                canvas[o + 1] = (byte)Math.Clamp((int)MathF.Round(g * (1f - borderMix) + borderG * borderMix), 0, 255);
                canvas[o + 2] = (byte)Math.Clamp((int)MathF.Round(b * (1f - borderMix) + borderB * borderMix), 0, 255);
                canvas[o + 3] = (byte)Math.Clamp((int)MathF.Round(255f * outerCov), 0, 255);
            }
        }

        return canvas;
    }

    /// <summary>
    /// Samples a decoded RGBA source image into a square target buffer with bilinear filtering,
    /// cover-aspect framing (top-anchored for tall images), zoom (0.5..3.0), and normalized pan (-1..1).
    /// Out-of-bounds pixels remain transparent (0,0,0,0) so studio backgrounds show cleanly.
    /// </summary>
    public static byte[] SampleTransformedSquareRgba(
        DecodedRgbaImage src,
        int targetSize,
        float zoom = 1.0f,
        float panX = 0.0f,
        float panY = 0.0f)
    {
        zoom = Math.Clamp(zoom, 0.5f, 3.0f);
        panX = Math.Clamp(panX, -1.0f, 1.0f);
        panY = Math.Clamp(panY, -1.0f, 1.0f);

        int sw = src.Width;
        int sh = src.Height;
        byte[] dst = new byte[targetSize * targetSize * 4];
        if (sw <= 0 || sh <= 0 || targetSize <= 0)
            return dst;

        // Base cover crop size in source pixels (1:1 square)
        float baseCrop = MathF.Min(sw, sh);
        float baseOriginX = (sw - baseCrop) * 0.5f;
        // Anchor vertically toward the top (15% down) for tall character portraits so faces stay centered
        float baseOriginY = sh > sw ? MathF.Min((sh - baseCrop) * 0.15f, (sh - baseCrop)) : 0f;

        float cropSpan = baseCrop / zoom;
        float centerX = baseOriginX + baseCrop * 0.5f - panX * (baseCrop * 0.45f);
        float centerY = baseOriginY + baseCrop * 0.5f - panY * (baseCrop * 0.45f);
        float startX = centerX - cropSpan * 0.5f;
        float startY = centerY - cropSpan * 0.5f;

        float step = cropSpan / targetSize;
        byte[] sBytes = src.RgbaBytes;

        for (int y = 0; y < targetSize; y++)
        {
            float sy = startY + (y + 0.5f) * step - 0.5f;
            if (sy < -0.5f || sy > sh - 0.5f)
                continue;

            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;

            for (int x = 0; x < targetSize; x++)
            {
                float sx = startX + (x + 0.5f) * step - 0.5f;
                if (sx < -0.5f || sx > sw - 0.5f)
                    continue;

                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float ix = 1f - fx;

                int o00 = (y0 * sw + x0) * 4;
                int o10 = (y0 * sw + x1) * 4;
                int o01 = (y1 * sw + x0) * 4;
                int o11 = (y1 * sw + x1) * 4;

                float w00 = ix * iy;
                float w10 = fx * iy;
                float w01 = ix * fy;
                float w11 = fx * fy;

                // Alpha-weighted bilinear interpolation prevents dark RGB bleeding from transparent border pixels
                float a00 = sBytes[o00 + 3] / 255f;
                float a10 = sBytes[o10 + 3] / 255f;
                float a01 = sBytes[o01 + 3] / 255f;
                float a11 = sBytes[o11 + 3] / 255f;

                float outA = a00 * w00 + a10 * w10 + a01 * w01 + a11 * w11;
                if (outA <= 1e-4f)
                    continue;

                float aw00 = a00 * w00;
                float aw10 = a10 * w10;
                float aw01 = a01 * w01;
                float aw11 = a11 * w11;

                float r = (sBytes[o00 + 0] * aw00 + sBytes[o10 + 0] * aw10 + sBytes[o01 + 0] * aw01 + sBytes[o11 + 0] * aw11) / outA;
                float g = (sBytes[o00 + 1] * aw00 + sBytes[o10 + 1] * aw10 + sBytes[o01 + 1] * aw01 + sBytes[o11 + 1] * aw11) / outA;
                float b = (sBytes[o00 + 2] * aw00 + sBytes[o10 + 2] * aw10 + sBytes[o01 + 2] * aw01 + sBytes[o11 + 2] * aw11) / outA;

                int doff = (y * targetSize + x) * 4;
                dst[doff + 0] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                dst[doff + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                dst[doff + 2] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                dst[doff + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        }

        return dst;
    }

    private static byte[] ComposePanelRgba(
        DecodedRgbaImage? src,
        VguiPortraitSettings cfg,
        float zoom,
        float panX,
        float panY)
    {
        const int size = PanelSize;
        byte[] canvas = RenderBackgroundLayer(
            size, size, cfg.BackgroundPreset, cfg.CustomBackgroundHex, cornerRadius: 6f, drawBorder: true);

        byte[] fg = PrepareForegroundSquare(
            src, size, zoom, panX, panY,
            applyRoundedMaskIfOpaque: cfg.BackgroundPreset != PortraitBackgroundPreset.Transparent,
            cornerRadius: 6f);
        CompositeLayerOver(canvas, size, size, fg, size, size, dstX: 0, dstY: 0, injuredTint: false);
        return canvas;
    }

    private static byte[] ComposeIncapRgba(
        DecodedRgbaImage? src,
        VguiPortraitSettings cfg,
        float zoom,
        float panX,
        float panY)
    {
        const int w = IncapWidth;
        const int h = IncapHeight;
        byte[] canvas = new byte[w * h * 4]; // Transparent outer margin (A=0)

        // 1. Main critical crimson card body (x=14..228, y=18..116, 4px rounded corners)
        FillRoundedRectGradient(
            canvas, w, h,
            x0: 14, y0: 18, x1: 228, y1: 116, radius: 4f,
            topR: 76, topG: 18, topB: 20,
            botR: 42, botG: 10, botB: 12,
            alpha: 236,
            borderR: 124, borderG: 32, borderB: 36, borderA: 244);

        // 2. Tactical diagonal stripe + ECG pulse accent (x=92..220, y=22..58)
        DrawIncapRightAccent(canvas, w, h, x0: 92, y0: 22, x1: 220, y1: 58);

        // 3. Lower dark HUD status slot (x=18..224, y=62..114)
        FillRoundedRectGradient(
            canvas, w, h,
            x0: 18, y0: 62, x1: 224, y1: 114, radius: 2f,
            topR: 9, topG: 9, topB: 12,
            botR: 9, botG: 9, botB: 12,
            alpha: 244,
            borderR: 58, borderG: 18, borderB: 20, borderA: 210);

        for (int x = 20; x <= 222; x++)
        {
            BlendPixel(canvas, w, h, x, 84, 118, 28, 32, 232);
        }

        // 4. Strictly 1:1 square character bust (62x62 at x=20..82, y=0..62)
        const int bustSize = 62;
        byte[] bust = PrepareForegroundSquare(
            src, bustSize, zoom, panX, panY,
            applyRoundedMaskIfOpaque: true,
            cornerRadius: 5f);
        CompositeLayerOver(canvas, w, h, bust, bustSize, bustSize, dstX: 20, dstY: 0, injuredTint: cfg.ApplyIncapInjuredTint);

        return canvas;
    }

    private static byte[] ComposeLobbyOrSelectRgba(
        DecodedRgbaImage? src,
        VguiPortraitSettings cfg,
        float zoom,
        float panX,
        float panY,
        bool isSelectCard)
    {
        const int size = LobbySize;
        if (cfg.BackgroundPreset == PortraitBackgroundPreset.Transparent)
        {
            byte[] transparentCanvas = new byte[size * size * 4];
            byte[] fgOnly = PrepareForegroundSquare(src, size, zoom, panX, panY, applyRoundedMaskIfOpaque: false, cornerRadius: 0f);
            CompositeLayerOver(transparentCanvas, size, size, fgOnly, size, size, dstX: 0, dstY: 0, injuredTint: false);
            return transparentCanvas;
        }

        byte[] canvas = RenderBackgroundLayer(
            size, size, cfg.BackgroundPreset, cfg.CustomBackgroundHex, cornerRadius: 8f, drawBorder: true);

        const int inset = 8;
        int portraitSize = size - inset * 2;

        // Subtle inner frame accent
        GetPresetPalette(
            cfg.BackgroundPreset, cfg.CustomBackgroundHex,
            out _, out _, out _, out _, out _, out _,
            out _, out _, out _, out _,
            out byte borderR, out byte borderG, out byte borderB);

        byte[] fg = PrepareForegroundSquare(
            src, portraitSize, zoom, panX, panY,
            applyRoundedMaskIfOpaque: true,
            cornerRadius: 4f);
        CompositeLayerOver(canvas, size, size, fg, portraitSize, portraitSize, dstX: inset, dstY: inset, injuredTint: false);

        if (isSelectCard)
        {
            // Gentle bottom studio vignette so L4D2 character-select overlay text remains crisp
            int vigStart = (int)(size * 0.72f);
            for (int y = vigStart; y < size - 5; y++)
            {
                float t = (y - vigStart) / (float)Math.Max(1, size - 5 - vigStart);
                byte a = (byte)Math.Clamp((int)MathF.Round(t * t * 92f), 0, 92);
                if (a == 0) continue;
                for (int x = 6; x < size - 6; x++)
                {
                    BlendPixel(canvas, size, size, x, y, 8, 12, 18, a);
                }
            }
        }

        DrawRoundedRectOutline(
            canvas, size, size,
            5, 5, size - 6, size - 6, 5f,
            (byte)Math.Min(255, borderR + 18),
            (byte)Math.Min(255, borderG + 18),
            (byte)Math.Min(255, borderB + 18),
            175);

        return canvas;
    }

    private static byte[] PrepareForegroundSquare(
        DecodedRgbaImage? src,
        int size,
        float zoom,
        float panX,
        float panY,
        bool applyRoundedMaskIfOpaque,
        float cornerRadius)
    {
        if (src is null)
            return CreateDefaultPlaceholderPortraitRgba(size, size);

        byte[] square = SampleTransformedSquareRgba(src, size, zoom, panX, panY);
        if (applyRoundedMaskIfOpaque && !HasTransparentCutoutCorners(square, size, size))
        {
            ApplyRoundedAlphaMask(square, size, size, cornerRadius);
        }
        return square;
    }

    private static DecodedRgbaImage? TryDecode(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
            return null;
        try
        {
            return VtfWriter.DecodeToRgba(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static void GetPresetPalette(
        PortraitBackgroundPreset preset,
        string? customHex,
        out byte topR, out byte topG, out byte topB,
        out byte botR, out byte botG, out byte botB,
        out byte glowR, out byte glowG, out byte glowB, out float glowStrength,
        out byte borderR, out byte borderG, out byte borderB)
    {
        switch (preset)
        {
            case PortraitBackgroundPreset.WarmAmberBacklight:
                topR = 48; topG = 30; topB = 20;
                botR = 20; botG = 14; botB = 12;
                glowR = 245; glowG = 158; glowB = 11; glowStrength = 0.42f;
                borderR = 146; borderG = 92; borderB = 46;
                break;

            case PortraitBackgroundPreset.DeepTealNightFog:
                topR = 16; topG = 46; topB = 54;
                botR = 9; botG = 21; botB = 27;
                glowR = 45; glowG = 212; glowB = 191; glowStrength = 0.30f;
                borderR = 44; borderG = 114; borderB = 118;
                break;

            case PortraitBackgroundPreset.CrimsonAlert:
                topR = 64; topG = 18; topB = 24;
                botR = 24; botG = 8; botB = 11;
                glowR = 225; glowG = 29; glowB = 72; glowStrength = 0.34f;
                borderR = 136; borderG = 40; borderB = 50;
                break;

            case PortraitBackgroundPreset.SolidColor:
                VguiPortraitSettings.TryParseHexRgb(customHex, out byte sr, out byte sg, out byte sb);
                topR = botR = sr;
                topG = botG = sg;
                topB = botB = sb;
                glowR = sr; glowG = sg; glowB = sb; glowStrength = 0f;
                borderR = (byte)Math.Clamp(sr + 24, 0, 255);
                borderG = (byte)Math.Clamp(sg + 24, 0, 255);
                borderB = (byte)Math.Clamp(sb + 24, 0, 255);
                break;

            default: // SurvivalColdSteel
                topR = 28; topG = 37; topB = 50;
                botR = 20; botG = 27; botB = 37;
                glowR = 56; glowG = 78; glowB = 108; glowStrength = 0.22f;
                borderR = 56; borderG = 70; borderB = 88;
                break;
        }
    }

    private static byte[] EncodeVguiBgraVtf(byte[] rgba, int width, int height)
    {
        double sumR = 0, sumG = 0, sumB = 0;
        int count = width * height;
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            sumR += rgba[o];
            sumG += rgba[o + 1];
            sumB += rgba[o + 2];
        }
        float inv = count > 0 ? 1f / (count * 255f) : 0f;

        return VtfWriter.WriteVtf72(
            rgba, width, height,
            VtfImageFormat.Bgra8888,
            VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod | VtfFlags.EightBitAlpha,
            generateMipmaps: false,
            (float)(sumR * inv),
            (float)(sumG * inv),
            (float)(sumB * inv));
    }

    private static byte[] EncodeRgbaToAddonJpg(byte[] rgba, int width, int height, int quality)
    {
        byte[] rgb = new byte[width * height * 3];
        const float bgR = 24f;
        const float bgG = 28f;
        const float bgB = 38f;
        for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 3)
        {
            float a = rgba[i + 3] / 255f;
            float invA = 1f - a;
            rgb[j + 0] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 0] * a + bgR * invA), 0, 255);
            rgb[j + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 1] * a + bgG * invA), 0, 255);
            rgb[j + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 2] * a + bgB * invA), 0, 255);
        }

        using var ms = new MemoryStream();
        var writer = new StbImageWriteSharp.ImageWriter();
        writer.WriteJpg(rgb, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlue, ms, Math.Clamp(quality, 50, 98));
        return ms.ToArray();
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

        int baseY = (y0 + y1) / 2 + 1;
        int prevY = baseY;
        for (int x = x0 + 4; x <= x1 - 4; x++)
        {
            int rel = x - (x0 + 4);
            int curY = baseY;
            if (rel is >= 28 and <= 31) curY = baseY - (rel - 27);
            else if (rel is >= 32 and <= 35) curY = baseY - (36 - rel);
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
}
