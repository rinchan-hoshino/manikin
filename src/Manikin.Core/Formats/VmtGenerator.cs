using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Models;

namespace Manikin.Core.Formats;

public static class VmtGenerator
{
    /// <summary>
    /// Generates an anime character VMT.
    /// Always emits VertexLitGeneric (never UnlitGeneric) so 3D character/arm models respect L4D2 HDR
    /// auto-exposure and flashlights without blooming nuclear white.
    /// When <paramref name="unlitSelfIllum"/> is true, pairs VertexLitGeneric with lightwarp_flat for
    /// clean shadowless flat color; otherwise optionally pairs with lightwarp_anime for soft cel-shading.
    /// Uses $alphatest 1 for cutout alpha (hair/lace), or $translucent 1 + $alpha for genuine semi-transparent glass/lenses.
    /// </summary>
    public static string GenerateAnimeCharacterVmt(
        string materialSubDir,
        string textureName,
        bool enableAlphaTest,
        bool enableAnimeLightwarp = true,
        float? translucentAlpha = null,
        bool forceTranslucent = false,
        bool unlitSelfIllum = false,
        float alphaTestReference = 0.4f,
        bool enableNoCull = true,
        bool allowAlphaToCoverage = true)
    {
        string prefix = materialSubDir.Trim('/').Replace('\\', '/');
        var sb = new StringBuilder(512);

        sb.AppendLine("\"VertexLitGeneric\"");
        sb.AppendLine("{");
        sb.AppendLine($"    \"$basetexture\" \"{prefix}/{textureName}\"");
        sb.AppendLine("    \"$color2\" \"[0.94 0.94 0.94]\"");
        if (unlitSelfIllum)
        {
            sb.AppendLine($"    \"$lightwarptexture\" \"{prefix}/lightwarp_flat\"");
        }
        else if (enableAnimeLightwarp)
        {
            sb.AppendLine($"    \"$lightwarptexture\" \"{prefix}/lightwarp_anime\"");
        }
        sb.AppendLine("    \"$halflambert\" \"1\"");
        if (enableNoCull)
        {
            sb.AppendLine("    \"$nocull\" \"1\"");
        }
        sb.AppendLine("    \"$nodecal\" \"1\"");
        sb.AppendLine("    \"$ambientocclusion\" \"0\"");

        bool isTranslucent = forceTranslucent || translucentAlpha is >= 0f and < 0.98f;
        if (!isTranslucent)
        {
            // Route opaque and $alphatest character materials through Source Engine's phong_ps20b/ps30
            // shader path so dynamic flashlights sample $lightwarptexture and $halflambert instead of
            // falling back to raw un-warped flashlight_ps20b (which blows out cheeks and darkens eye sockets).
            sb.AppendLine($"    \"$bumpmap\" \"{prefix}/flat_normal\"");
            sb.AppendLine("    \"$phong\" \"1\"");
            sb.AppendLine("    \"$phongboost\" \"0.005\"");
            sb.AppendLine("    \"$phongalbedotint\" \"1\"");
            sb.AppendLine("    \"$phongexponent\" \"5\"");
            sb.AppendLine("    \"$phongfresnelranges\" \"[0 0.5 1]\"");
        }

        if (isTranslucent)
        {
            sb.AppendLine("    \"$translucent\" \"1\"");
            if (translucentAlpha is >= 0f and < 0.98f)
            {
                float effectiveAlpha = Math.Clamp(translucentAlpha.Value, 0f, 1f);
                sb.AppendLine($"    \"$alpha\" \"{effectiveAlpha.ToString("0.###", CultureInfo.InvariantCulture)}\"");
            }
        }
        else if (enableAlphaTest)
        {
            float cutoff = Math.Clamp(float.IsFinite(alphaTestReference) ? alphaTestReference : 0.4f, 0.005f, 0.98f);
            sb.AppendLine("    \"$alphatest\" \"1\"");
            sb.AppendLine($"    \"$alphatestreference\" \"{cutoff.ToString("0.###", CultureInfo.InvariantCulture)}\"");
            if (allowAlphaToCoverage)
            {
                sb.AppendLine("    \"$allowalphatocoverage\" \"1\"");
            }
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    public static string GenerateOutlineVmt(string materialSubDir)
    {
        string prefix = materialSubDir.Trim('/').Replace('\\', '/');
        var sb = new StringBuilder(256);
        sb.AppendLine("\"VertexLitGeneric\"");
        sb.AppendLine("{");
        sb.AppendLine($"    \"$basetexture\" \"{prefix}/outline_hull\"");
        sb.AppendLine($"    \"$lightwarptexture\" \"{prefix}/lightwarp_flat\"");
        sb.AppendLine("    \"$halflambert\" \"1\"");
        sb.AppendLine("    \"$nodecal\" \"1\"");
        sb.AppendLine("    \"$ambientocclusion\" \"0\"");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Emits independent .vmt files for automatically chunked submesh materials (e.g. jacket_chunk2.vmt)
    /// by reusing the exact VMT definition (and therefore the same $basetexture .vtf) of the base material.
    /// This splits drawcalls into safe Source DX9 index buffers with zero texture duplication.
    /// </summary>
    public static int WriteDerivedMaterialVmts(
        string materialOutputDir,
        IReadOnlyDictionary<string, string> derivedMaterialAliases,
        IReadOnlyDictionary<string, string> baseMaterialVmts)
    {
        if (derivedMaterialAliases.Count == 0)
            return 0;

        Directory.CreateDirectory(materialOutputDir);
        int written = 0;
        var utf8NoBom = new UTF8Encoding(false);
        foreach (var (derivedName, baseName) in derivedMaterialAliases)
        {
            if (string.IsNullOrWhiteSpace(derivedName) || string.IsNullOrWhiteSpace(baseName))
                continue;
            if (!baseMaterialVmts.TryGetValue(baseName, out string? vmtText) || string.IsNullOrEmpty(vmtText))
                continue;

            File.WriteAllText(Path.Combine(materialOutputDir, $"{derivedName}.vmt"), vmtText, utf8NoBom);
            written++;
        }

        return written;
    }

    public static string GenerateVguiVmt(string vguiTexturePath)
    {
        string normalized = vguiTexturePath.Trim('/').Replace('\\', '/');
        var sb = new StringBuilder(256);
        sb.AppendLine("\"UnlitGeneric\"");
        sb.AppendLine("{");
        sb.AppendLine($"    \"$basetexture\" \"{normalized}\"");
        sb.AppendLine("    \"$translucent\" \"1\"");
        sb.AppendLine("    \"$vertexalpha\" \"1\"");
        sb.AppendLine("    \"$vertexcolor\" \"1\"");
        sb.AppendLine("    \"$nolod\" \"1\"");
        sb.AppendLine("    \"$ignorez\" \"1\"");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static readonly Regex TrailingSurvivorSuffixRegex = new(
        @"\s*[\(\uFF08]\s*(?:Zoey|Rochelle|Nick|Ellis|Coach|Bill|Francis|Louis|teenangst|producer|gambler|mechanic|namvet|biker|manager)\s*[\)\uFF09]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Formats an add-on title as <c>&lt;Title&gt; (&lt;Survivor&gt;)</c>, stripping any existing
    /// trailing single-survivor suffix (such as <c>(Zoey)</c> or <c>（Nick）</c>) so multiple
    /// single-survivor VPKs in L4D2's Add-ons menu are immediately distinguishable.
    /// </summary>
    public static string FormatSurvivorAddonTitle(string? baseTitle, string avatarName, string survivorDisplayName)
    {
        string fallback = string.IsNullOrWhiteSpace(avatarName) ? "VRChat Avatar" : avatarName.Trim();
        string raw = string.IsNullOrWhiteSpace(baseTitle) ? fallback : baseTitle.Trim();

        string cleaned = raw;
        while (TrailingSurvivorSuffixRegex.IsMatch(cleaned))
        {
            cleaned = TrailingSurvivorSuffixRegex.Replace(cleaned, string.Empty).Trim();
        }

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = fallback;

        string survivor = string.IsNullOrWhiteSpace(survivorDisplayName) ? "Survivor" : survivorDisplayName.Trim();
        return $"{cleaned} ({survivor})";
    }

    public static string GenerateAddonInfo(ConvertOptions options, string avatarName, string survivorDisplayName)
    {
        string title = FormatSurvivorAddonTitle(options.AddonTitle, avatarName, survivorDisplayName);

        static string Escape(string s) => s.Replace("\"", "'").Replace("\r", "").Replace("\n", " ");

        var sb = new StringBuilder(512);
        sb.AppendLine("\"AddonInfo\"");
        sb.AppendLine("{");
        sb.AppendLine("    addonSteamAppID         550");
        sb.AppendLine($"    addontitle              \"{Escape(title)}\"");
        sb.AppendLine("    addonversion            1.0");
        sb.AppendLine($"    addonauthor             \"{Escape(options.AddonAuthor)}\"");
        sb.AppendLine($"    addonDescription        \"{Escape(options.AddonDescription)}\"");
        sb.AppendLine("    addonContent_Survivor   1");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
