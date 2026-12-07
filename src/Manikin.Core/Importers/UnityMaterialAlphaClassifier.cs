namespace Manikin.Core.Importers;

/// <summary>
/// Pure-C# mirror of UnityBridge v13's first-principles alpha mode classification
/// (<c>ManikinBakedExporter.ResolveAlphaMode</c>) for deterministic offline verification.
/// </summary>
public static class UnityMaterialAlphaClassifier
{
    public readonly record struct MaterialClassificationInput(
        string ShaderName,
        string RenderType,
        int RenderQueue,
        float BaseColorAlpha,
        bool HasZWrite,
        bool ZWriteOn,
        bool HasTransparentMode,
        float TransparentMode,
        int DstBlend,
        int StdMode,
        bool AlphaClip,
        int Surface,
        bool HasAlphaMask,
        bool ForceTranslucentSpecial,
        bool IsExplicitOpaqueShader);

    public static bool ComputeIsExplicitOpaqueShader(in MaterialClassificationInput input)
    {
        if (input.ForceTranslucentSpecial) return false;
        if (input.IsExplicitOpaqueShader) return true;

        string shaderName = input.ShaderName ?? string.Empty;
        string renderType = input.RenderType ?? string.Empty;
        int transparentMode = input.HasTransparentMode ? (int)MathF.Round(input.TransparentMode) : -1;

        bool shaderIsSpecialAlpha =
            shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("Transparent", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("Gem", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("FakeShadow", StringComparison.OrdinalIgnoreCase) ||
            shaderName.Contains("Fur", StringComparison.OrdinalIgnoreCase);

        if (input.HasTransparentMode && transparentMode == 0 && !input.AlphaClip && !input.HasAlphaMask && !shaderIsSpecialAlpha)
            return true;

        if (input.StdMode == 0 && !input.HasAlphaMask && !input.AlphaClip && !shaderIsSpecialAlpha)
            return true;

        if (input.Surface == 0 && !input.HasAlphaMask && !input.AlphaClip && !shaderIsSpecialAlpha)
            return true;

        if (input.RenderQueue >= 0 && input.RenderQueue < 2450 &&
            !input.HasAlphaMask &&
            !input.AlphaClip &&
            !shaderIsSpecialAlpha &&
            !shaderName.Contains("Outline", StringComparison.OrdinalIgnoreCase) &&
            !renderType.Contains("Cutout", StringComparison.OrdinalIgnoreCase) &&
            !renderType.Contains("Transparent", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Enforces opaque alpha (255) on RGBA pixel buffer whenever the classified mode is Opaque,
    /// matching UnityBridge's GPU bake PNG export guard.
    /// </summary>
    public static void EnforceOpaqueAlpha(string alphaMode, Span<byte> rgbaBytes)
    {
        if (!string.Equals(alphaMode, "Opaque", StringComparison.OrdinalIgnoreCase))
            return;
        for (int i = 3; i < rgbaBytes.Length; i += 4)
            rgbaBytes[i] = 255;
    }

    public static float NormalizeCutoutThreshold(float cutoff, bool hasAlphaMask = false)
    {
        if (hasAlphaMask && cutoff < 0.05f)
            return 0.15f;
        return cutoff <= 0.0005f ? 0.5f : Math.Clamp(cutoff, 0.005f, 0.98f);
    }

    public static string Classify(
        in MaterialClassificationInput input,
        ReadOnlySpan<float> bakedAlphas,
        ref float alphaCutoff)
    {
        string shaderName = input.ShaderName ?? string.Empty;
        string renderType = input.RenderType ?? string.Empty;
        int transparentMode = input.HasTransparentMode ? (int)MathF.Round(input.TransparentMode) : -1;

        bool isExplicitOpaque = ComputeIsExplicitOpaqueShader(in input);
        bool isFurCutout = shaderName.Contains("FurCutout", StringComparison.OrdinalIgnoreCase);
        bool isFurNonCutout = !isFurCutout && shaderName.Contains("Fur", StringComparison.OrdinalIgnoreCase);

        bool shaderWantsCutout =
            isFurCutout ||
            shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase) ||
            transparentMode == 1 ||
            input.StdMode == 1 ||
            input.AlphaClip ||
            renderType.Contains("Cutout", StringComparison.OrdinalIgnoreCase);

        bool alphaTestHint = shaderWantsCutout || input.HasAlphaMask;

        bool shaderWantsBlend =
            input.ForceTranslucentSpecial ||
            (!isFurCutout &&
             (shaderName.Contains("Transparent", StringComparison.OrdinalIgnoreCase) ||
              shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase) ||
              shaderName.Contains("Gem", StringComparison.OrdinalIgnoreCase) ||
              isFurNonCutout ||
              transparentMode >= 2 ||
              input.Surface == 1 ||
              input.DstBlend == 10 || input.DstBlend == 1 || input.DstBlend >= 5 ||
              input.StdMode == 2 || input.StdMode == 3 ||
              (renderType.Contains("Transparent", StringComparison.OrdinalIgnoreCase) &&
               !renderType.Contains("Cutout", StringComparison.OrdinalIgnoreCase))));

        if (isExplicitOpaque)
            return "Opaque";

        if (bakedAlphas.IsEmpty)
        {
            if (input.ForceTranslucentSpecial)
                return "Translucent";
            if (input.RenderQueue >= 0 && input.RenderQueue < 2500)
            {
                if (alphaTestHint)
                {
                    alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
                    return "Cutout";
                }
                return "Opaque";
            }
            if (input.BaseColorAlpha < 0.98f)
                return "Translucent";
            if (input.HasTransparentMode && input.TransparentMode < 0.5f)
            {
                if (alphaTestHint)
                {
                    alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
                    return "Cutout";
                }
                return "Opaque";
            }
            if (shaderWantsBlend)
                return "Translucent";
            return "Opaque";
        }

        int total = bakedAlphas.Length;
        int step = total > 65536 ? (total / 65536) : 1;
        int sampled = 0;
        int transparentCount = 0;
        int semiCount = 0;
        int midSemiCount = 0;
        int visibleCount = 0;
        int sub250Count = 0;
        const float alpha250 = 250f / 255f;
        for (int i = 0; i < total; i += step)
        {
            float a = bakedAlphas[i];
            sampled++;
            if (a < alpha250)
                sub250Count++;
            if (a < 0.04f)
            {
                transparentCount++;
            }
            else
            {
                visibleCount++;
                if (a < 0.96f)
                    semiCount++;
                if (a >= 0.08f && a <= 0.88f)
                    midSemiCount++;
            }
        }

        float cutoutRatio = sampled > 0 ? (float)transparentCount / sampled : 0f;
        float semiRatio = sampled > 0 ? (float)semiCount / sampled : 0f;
        float sub250Ratio = sampled > 0 ? (float)sub250Count / sampled : 0f;
        float opaqueRatio = sampled > 0 ? (float)(sampled - sub250Count) / sampled : 1f;
        float semiOfVisible = visibleCount > 0 ? (float)semiCount / visibleCount : 0f;
        float midSemiOfVisible = visibleCount > 0 ? (float)midSemiCount / visibleCount : 0f;
        float visibleRatio = sampled > 0 ? (float)visibleCount / sampled : 0f;

        if (!input.ForceTranslucentSpecial && input.BaseColorAlpha >= 0.98f && sub250Ratio < 0.001f)
            return "Opaque";

        // Soft semi-transparent decal/overlay guard (e.g. eye-shadow / blush / tear decals):
        // When a non-fur alpha overlay has low solid-opaque coverage (< 25%) and its visible pixels are
        // predominantly continuous mid-alpha gradients (0.08..0.88), binary Cutout at 0.15 would turn
        // subtle translucent shadows into opaque black patches. Classify as Translucent.
        bool isSoftGradientOverlay =
            !isFurCutout &&
            (shaderWantsBlend || alphaTestHint) &&
            visibleCount >= 16 &&
            visibleRatio >= 0.0005f &&
            opaqueRatio < 0.25f &&
            ((cutoutRatio >= 0.15f && midSemiOfVisible >= 0.45f) ||
             (opaqueRatio < 0.05f && midSemiOfVisible >= 0.70f));
        if (isSoftGradientOverlay)
            return "Translucent";

        if (!input.ForceTranslucentSpecial && input.RenderQueue >= 0 && input.RenderQueue < 2500)
        {
            if (cutoutRatio > 0.0005f || alphaTestHint)
            {
                alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
                return "Cutout";
            }
            return "Opaque";
        }

        if (!input.ForceTranslucentSpecial && input.BaseColorAlpha >= 0.98f &&
            ((input.HasZWrite && input.ZWriteOn && opaqueRatio >= 0.80f) ||
             (input.HasTransparentMode && input.TransparentMode < 0.5f)))
        {
            if (cutoutRatio > 0.0005f || alphaTestHint)
            {
                alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
                return "Cutout";
            }
            return "Opaque";
        }

        if (isFurCutout || (shaderWantsCutout && !shaderWantsBlend))
        {
            alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
            return "Cutout";
        }

        if (shaderWantsBlend)
        {
            if (input.ForceTranslucentSpecial || input.BaseColorAlpha < 0.98f || semiOfVisible >= 0.20f || semiRatio >= 0.01f ||
                (sub250Ratio >= 0.002f && cutoutRatio < 0.002f))
            {
                return "Translucent";
            }

            alphaCutoff = NormalizeCutoutThreshold(alphaCutoff, input.HasAlphaMask);
            return "Cutout";
        }

        if (input.BaseColorAlpha < 0.98f)
            return "Translucent";

        return "Opaque";
    }
}
