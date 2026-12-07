namespace Manikin.Core.Models;

/// <summary>
/// Source mode for generating all 4 L4D2 survivor VGUI VTF textures.
/// </summary>
public enum PortraitSourceMode
{
    /// <summary>Automatic neutral BindPose 3D headshot.</summary>
    Auto3D = 0,
    /// <summary>In-tool 3D studio photo captured with custom framing, pose, and expression.</summary>
    Captured3D = 1,
    /// <summary>User-selected local image (.png/.jpg/.jpeg/.webp/.bmp) with pan/zoom crop.</summary>
    LocalImage = 2
}

/// <summary>
/// Curated L4D2-authentic atmospheric background presets for VGUI portraits.
/// </summary>
public enum PortraitBackgroundPreset
{
    /// <summary>求生暗调冷钢 — Deep slate blue-gray studio gradient (default).</summary>
    SurvivalColdSteel = 0,
    /// <summary>暖琥珀逆光 — Warm amber backlight over deep espresso.</summary>
    WarmAmberBacklight = 1,
    /// <summary>深青夜雾 — Nocturnal L4D2 deep teal-cyan mist gradient.</summary>
    DeepTealNightFog = 2,
    /// <summary>绯红警戒 — Dark tactical crimson alert atmosphere.</summary>
    CrimsonAlert = 3,
    /// <summary>纯色自定义 — User-specified #RRGGBB solid backdrop.</summary>
    SolidColor = 4,
    /// <summary>透明底 Alpha — Clean transparent silhouette with zero opaque plate.</summary>
    Transparent = 5
}

/// <summary>
/// One-click 3D camera framing presets for in-tool portrait photography.
/// </summary>
public enum PortraitCameraFramingPreset
{
    /// <summary>标准半身头像 — Balanced bust portrait.</summary>
    StandardBust = 0,
    /// <summary>大头特写 — Tight face close-up.</summary>
    HeadCloseUp = 1,
    /// <summary>微侧 3/4 肖像 — Classic 3/4 turned studio portrait.</summary>
    ThreeQuarterPortrait = 2,
    /// <summary>当前视口角度 — Captures the live 3D viewport camera angle directly.</summary>
    CurrentViewport = 3
}

/// <summary>
/// Serializable per-slot VGUI Portrait Studio settings persisted in <see cref="SavedConvertPreset"/>
/// and consumed by <see cref="Formats.VguiPortraitComposer"/> during live preview and VPK compilation.
/// </summary>
public sealed class VguiPortraitSettings
{
    public PortraitSourceMode SourceMode { get; set; } = PortraitSourceMode.Auto3D;
    public PortraitBackgroundPreset BackgroundPreset { get; set; } = PortraitBackgroundPreset.SurvivalColdSteel;
    public string CustomBackgroundHex { get; set; } = "#1E293B";
    public PortraitCameraFramingPreset CameraFramingPreset { get; set; } = PortraitCameraFramingPreset.StandardBust;
    public bool IncludeCurrentPoseAndExpression { get; set; } = true;

    public string? LocalImagePath { get; set; }
    public float Zoom { get; set; } = 1.0f;
    public float PanX { get; set; } = 0.0f;
    public float PanY { get; set; } = 0.0f;

    public bool UseCustomIncapImage { get; set; } = false;
    public string? CustomIncapImagePath { get; set; }
    public bool ApplyIncapInjuredTint { get; set; } = true;

    public bool IsDefault =>
        SourceMode == PortraitSourceMode.Auto3D &&
        BackgroundPreset == PortraitBackgroundPreset.SurvivalColdSteel &&
        !UseCustomIncapImage &&
        ApplyIncapInjuredTint &&
        MathF.Abs(Zoom - 1.0f) <= 1e-3f &&
        MathF.Abs(PanX) <= 1e-3f &&
        MathF.Abs(PanY) <= 1e-3f;

    public VguiPortraitSettings Clone() => new()
    {
        SourceMode = SourceMode,
        BackgroundPreset = BackgroundPreset,
        CustomBackgroundHex = CustomBackgroundHex ?? "#1E293B",
        CameraFramingPreset = CameraFramingPreset,
        IncludeCurrentPoseAndExpression = IncludeCurrentPoseAndExpression,
        LocalImagePath = LocalImagePath,
        Zoom = Zoom,
        PanX = PanX,
        PanY = PanY,
        UseCustomIncapImage = UseCustomIncapImage,
        CustomIncapImagePath = CustomIncapImagePath,
        ApplyIncapInjuredTint = ApplyIncapInjuredTint
    };

    public bool ContentEquals(VguiPortraitSettings? other)
    {
        if (other is null)
            return IsDefault;

        static bool FloatEq(float a, float b) => MathF.Abs(a - b) <= 1e-3f;
        static bool StrEq(string? a, string? b) =>
            string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

        return SourceMode == other.SourceMode &&
               BackgroundPreset == other.BackgroundPreset &&
               StrEq(CustomBackgroundHex, other.CustomBackgroundHex) &&
               CameraFramingPreset == other.CameraFramingPreset &&
               IncludeCurrentPoseAndExpression == other.IncludeCurrentPoseAndExpression &&
               StrEq(LocalImagePath, other.LocalImagePath) &&
               FloatEq(Zoom, other.Zoom) &&
               FloatEq(PanX, other.PanX) &&
               FloatEq(PanY, other.PanY) &&
               UseCustomIncapImage == other.UseCustomIncapImage &&
               StrEq(CustomIncapImagePath, other.CustomIncapImagePath) &&
               ApplyIncapInjuredTint == other.ApplyIncapInjuredTint;
    }

    public static string NormalizeHexColor(string? raw, string fallback = "#1E293B")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        string s = raw.Trim();
        if (s.StartsWith('#'))
            s = s[1..];
        if (s.Length == 3 &&
            IsHexDigit(s[0]) && IsHexDigit(s[1]) && IsHexDigit(s[2]))
        {
            return $"#{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}".ToUpperInvariant();
        }
        if (s.Length == 6 && s.All(IsHexDigit))
        {
            return $"#{s.ToUpperInvariant()}";
        }
        return fallback;
    }

    public static bool TryParseHexRgb(string? raw, out byte r, out byte g, out byte b)
    {
        string normalized = NormalizeHexColor(raw, string.Empty);
        if (normalized.Length == 7 && normalized[0] == '#')
        {
            r = Convert.ToByte(normalized.Substring(1, 2), 16);
            g = Convert.ToByte(normalized.Substring(3, 2), 16);
            b = Convert.ToByte(normalized.Substring(5, 2), 16);
            return true;
        }
        r = 0x1E;
        g = 0x29;
        b = 0x3B;
        return false;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') ||
        (c >= 'a' && c <= 'f') ||
        (c >= 'A' && c <= 'F');
}
