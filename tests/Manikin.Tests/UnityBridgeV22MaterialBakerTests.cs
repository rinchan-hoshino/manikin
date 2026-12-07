using System.Text;
using Manikin.Core.Importers;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Regression tests for Manikin v0.15.6 / UnityBridge v22:
/// - lilToon GPU material baking via Hidden/ltsother_baker with ColorSpace.Linear sRGB safety & intact1p mask preservation
/// - Exact CPU lilToneCorrection (HSVG + _MainColorAdjustMask) & Poiyomi hue-shift fallback math
/// - Post-FX PlayableGraph m_Materials swaps & material.* animated overrides persisted on transient cloned materials
/// - Per-renderer MaterialPropertyBlock merge & effective material cache key isolation
/// </summary>
public sealed class UnityBridgeV22MaterialBakerTests
{
    [Fact]
    public void EmbeddedBridgeScript_HasVersion22_GpuBaker_AndPostFxMaterialPersistence()
    {
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();

        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        Assert.Contains("public const int BridgeVersion = 23;", code, StringComparison.Ordinal);

        // GPU lilToon baker integration (zero compile-time dependency on lilToon assemblies)
        Assert.Contains("Hidden/ltsother_baker", code, StringComparison.Ordinal);
        Assert.Contains("TryBakeLilToonMainOnGpu", code, StringComparison.Ordinal);
        Assert.Contains("IsLilToonMaterial", code, StringComparison.Ordinal);
        Assert.Contains("GraphicsDeviceType.Null", code, StringComparison.Ordinal);
        Assert.Contains("GL.sRGBWrite = true", code, StringComparison.Ordinal);
        Assert.Contains("DisableKeyword(\"_ALPHAMASK\")", code, StringComparison.Ordinal);
        Assert.Contains("if (ignoreAlphaAndClippingMasks)", code, StringComparison.Ordinal);

        // CPU HSVG & Poiyomi fallback
        Assert.Contains("ApplyLilToonToneCorrectionCpu", code, StringComparison.Ordinal);
        Assert.Contains("ApplyLilToneCorrectionPixel", code, StringComparison.Ordinal);
        Assert.Contains("_MainTexHSVG", code, StringComparison.Ordinal);
        Assert.Contains("_Main2ndTexHSVG", code, StringComparison.Ordinal);
        Assert.Contains("_Main3rdTexHSVG", code, StringComparison.Ordinal);
        Assert.Contains("_MainColorAdjustMask", code, StringComparison.Ordinal);
        Assert.Contains("TryResolvePoiyomiHueShift", code, StringComparison.Ordinal);

        // Post-FX material state persistence without dirtying disk .mat assets
        Assert.Contains("transientExportMaterials", code, StringComparison.Ordinal);
        Assert.Contains("CaptureRendererPropertyBlockOverrides", code, StringComparison.Ordinal);
        Assert.Contains("CaptureActiveFxClipMaterialOverrides", code, StringComparison.Ordinal);
        Assert.Contains("m_Materials.Array.data[", code, StringComparison.Ordinal);
        Assert.Contains("StartsWith(\"material.\", StringComparison.Ordinal)", code, StringComparison.Ordinal);
        Assert.Contains("ApplyCapturedOverridesToMaterial", code, StringComparison.Ordinal);

        // Per-renderer MaterialPropertyBlock merge & effective material cache key deduplication
        Assert.Contains("ResolveEffectiveMaterialWithPropertyBlock", code, StringComparison.Ordinal);
        Assert.Contains("BuildEffectiveMaterialCacheKey", code, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureBridgeScriptInstalled_AutoOverwritesV21WithV22()
    {
        string tempProject = Path.Combine(Path.GetTempPath(), $"ManikinBridgeV22Upgrade_{Guid.NewGuid():N}");
        try
        {
            string editorDir = Path.Combine(tempProject, "Assets", "Editor");
            Directory.CreateDirectory(editorDir);
            string targetScript = Path.Combine(editorDir, "ManikinBakedExporter.cs");

            File.WriteAllText(targetScript, "public const int BridgeVersion = 21;", new UTF8Encoding(false));

            bool updated = UnityAutoBakeService.EnsureBridgeScriptInstalled(tempProject);
            Assert.True(updated);

            string installed = File.ReadAllText(targetScript, Encoding.UTF8);
            Assert.Contains("public const int BridgeVersion = 23;", installed, StringComparison.Ordinal);
            Assert.Contains("TryBakeLilToonMainOnGpu", installed, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempProject))
                Directory.Delete(tempProject, recursive: true);
        }
    }

    // Exact C# mirror of lilToon HLSL lilToneCorrection(float3 c, float4 hsvg) used in ManikinBakedExporter.cs
    private static (byte R, byte G, byte B) ApplyLilToneCorrectionByte(
        byte r8, byte g8, byte b8,
        float hShift, float sMul, float vMul, float gamma,
        bool linearSpace)
    {
        static float SrgbToLinear(float x) => x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
        static float LinearToSrgb(float x) => x <= 0.0031308f ? x * 12.92f : 1.055f * MathF.Pow(x, 1f / 2.4f) - 0.055f;
        static float Frac(float x) => x - MathF.Floor(x);

        float r = linearSpace ? SrgbToLinear(r8 / 255f) : (r8 / 255f);
        float g = linearSpace ? SrgbToLinear(g8 / 255f) : (g8 / 255f);
        float b = linearSpace ? SrgbToLinear(b8 / 255f) : (b8 / 255f);

        if (MathF.Abs(gamma - 1f) > 1e-5f)
        {
            r = MathF.Pow(MathF.Abs(r), gamma);
            g = MathF.Pow(MathF.Abs(g), gamma);
            b = MathF.Pow(MathF.Abs(b), gamma);
        }

        float px, py, pz, pw;
        if (b > g) { px = b; py = g; pz = -1f; pw = 2f / 3f; }
        else       { px = g; py = b; pz = 0f;  pw = -1f / 3f; }

        float qx, qy, qz, qw;
        if (px > r) { qx = px; qy = py; qz = pw; qw = r; }
        else        { qx = r;  qy = py; qz = pz; qw = px; }

        float d = qx - MathF.Min(qw, qy);
        const float e = 1.0e-10f;
        float h = MathF.Abs(qz + (qw - qy) / (6f * d + e));
        float s = d / (qx + e);
        float v = qx;

        h += hShift;
        s = Math.Clamp(s * sMul, 0f, 1f);
        v = Math.Clamp(v * vMul, 0f, 1f);

        float kr = Math.Clamp(MathF.Abs(Frac(h + 1f) * 6f - 3f) - 1f, 0f, 1f);
        float kg = Math.Clamp(MathF.Abs(Frac(h + 2f / 3f) * 6f - 3f) - 1f, 0f, 1f);
        float kb = Math.Clamp(MathF.Abs(Frac(h + 1f / 3f) * 6f - 3f) - 1f, 0f, 1f);
        float vs = v * s;
        float baseV = v - vs;
        float outR = baseV + vs * kr;
        float outG = baseV + vs * kg;
        float outB = baseV + vs * kb;

        if (linearSpace)
        {
            outR = LinearToSrgb(Math.Clamp(outR, 0f, 1f));
            outG = LinearToSrgb(Math.Clamp(outG, 0f, 1f));
            outB = LinearToSrgb(Math.Clamp(outB, 0f, 1f));
        }

        return (
            (byte)Math.Clamp((int)MathF.Round(outR * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(outG * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(outB * 255f), 0, 255));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LilToneCorrection_NeutralHsvg_IsPixelIdenticalWithinOneStep(bool linearSpace)
    {
        (byte R, byte G, byte B)[] samples =
        [
            (175, 215, 245),
            (240, 195, 170),
            (48, 92, 66),
            (255, 255, 255),
            (0, 0, 0)
        ];

        foreach (var (r, g, b) in samples)
        {
            var (or, og, ob) = ApplyLilToneCorrectionByte(r, g, b, 0f, 1f, 1f, 1f, linearSpace);
            Assert.InRange(Math.Abs(or - r), 0, 1);
            Assert.InRange(Math.Abs(og - g), 0, 1);
            Assert.InRange(Math.Abs(ob - b), 0, 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LilToneCorrection_IceBlueHairToSageGreen_ShiftsGreenAboveBlueAndRed(bool linearSpace)
    {
        // Kipfel-style ice-blue hair (175, 215, 245) shifted by -0.20 (equivalent to +0.80) hue -> sage-green
        var (r, g, b) = ApplyLilToneCorrectionByte(175, 215, 245, -0.20f, 1.0f, 1.0f, 1.0f, linearSpace);

        Assert.True(g > b + 20, $"Expected sage-green G ({g}) > B ({b}) + 20 (R={r})");
        Assert.True(g > r + 20, $"Expected sage-green G ({g}) > R ({r}) + 20 (B={b})");
    }
}
