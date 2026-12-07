using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Manikin.Core.Models;

/// <summary>
/// Atomic JSON persistence for <see cref="WorkspaceProfile"/> and cached VGUI portraits.
/// Defaults to <c>%LocalAppData%\Manikin\workspace-profile.json</c> with
/// <c>MANIKIN_PROFILE_PATH</c> environment variable override for hermetic tests and <c>--verify-ui</c>.
/// </summary>
public static class WorkspaceProfileStore
{
    public const string ProfilePathEnvVar = "MANIKIN_PROFILE_PATH";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetProfilePath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath.Trim());

        string? envPath = Environment.GetEnvironmentVariable(ProfilePathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
            return Path.GetFullPath(envPath.Trim());

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();

        return Path.Combine(localAppData, "Manikin", "workspace-profile.json");
    }

    public static string GetPortraitsDirectory(string? profilePathOverride = null)
    {
        string profilePath = GetProfilePath(profilePathOverride);
        string dir = Path.GetDirectoryName(profilePath) ?? Path.GetTempPath();
        return Path.Combine(dir, "portraits");
    }

    public static WorkspaceProfile Load(string? profilePathOverride = null)
    {
        string path = GetProfilePath(profilePathOverride);
        if (!File.Exists(path))
            return WorkspaceProfile.CreateDefault();

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<WorkspaceProfile>(json, JsonOptions);
            if (loaded is null)
                return WorkspaceProfile.CreateDefault();

            // Ensure case-insensitive dictionary comparers after JSON deserialization
            var normalizedAvatarPresets = new Dictionary<string, SavedConvertPreset>(StringComparer.OrdinalIgnoreCase);
            if (loaded.AvatarPresets is not null)
            {
                foreach (var kv in loaded.AvatarPresets)
                {
                    if (kv.Value is not null)
                        normalizedAvatarPresets[kv.Key] = NormalizePresetComparers(kv.Value);
                }
            }
            loaded.AvatarPresets = normalizedAvatarPresets;

            loaded.SurvivorBindings = NormalizeBindings(loaded.SurvivorBindings);

            if (loaded.Presets is { Count: > 0 })
            {
                var normalizedRosterPresets = new List<NamedRosterPreset>(loaded.Presets.Count);
                foreach (var preset in loaded.Presets)
                {
                    if (preset is null) continue;
                    preset.Bindings = NormalizeBindings(preset.Bindings);
                    normalizedRosterPresets.Add(preset);
                }
                loaded.Presets = normalizedRosterPresets;
            }
            else
            {
                loaded.Presets = new List<NamedRosterPreset>();
            }

            // Lossless migration: if Presets is empty, EnsurePresetsInitialized() migrates
            // legacy SurvivorBindings into "默认方案" (or initializes an empty "默认方案").
            loaded.EnsurePresetsInitialized();
            return loaded;
        }
        catch
        {
            return WorkspaceProfile.CreateDefault();
        }
    }

    public static void SaveAtomic(WorkspaceProfile profile, string? profilePathOverride = null)
    {
        if (profile is null)
            throw new ArgumentNullException(nameof(profile));

        profile.EnsurePresetsInitialized();

        string path = GetProfilePath(profilePathOverride);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(profile, JsonOptions);
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static string? SaveCachedPortrait(
        SurvivorKind survivor,
        byte[]? pngBytes,
        string? profilePathOverride = null,
        string? presetId = null)
    {
        if (pngBytes is not { Length: > 0 })
            return null;

        try
        {
            string portraitsDir = GetPortraitsDirectory(profilePathOverride);
            Directory.CreateDirectory(portraitsDir);
            string safePreset = SanitizeFileToken(presetId);
            string fileName = string.IsNullOrEmpty(safePreset)
                ? $"{survivor.ToString().ToLowerInvariant()}.png"
                : $"{safePreset}_{survivor.ToString().ToLowerInvariant()}.png";
            string dest = Path.Combine(portraitsDir, fileName);
            string tmp = $"{dest}.tmp.{Guid.NewGuid():N}";
            File.WriteAllBytes(tmp, pngBytes);
            File.Move(tmp, dest, overwrite: true);
            return dest;
        }
        catch
        {
            return null;
        }
    }

    public static string? SaveCachedIncapPortrait(
        SurvivorKind survivor,
        byte[]? pngBytes,
        string? profilePathOverride = null,
        string? presetId = null)
    {
        if (pngBytes is not { Length: > 0 })
            return null;

        try
        {
            string portraitsDir = GetPortraitsDirectory(profilePathOverride);
            Directory.CreateDirectory(portraitsDir);
            string safePreset = SanitizeFileToken(presetId);
            string fileName = string.IsNullOrEmpty(safePreset)
                ? $"{survivor.ToString().ToLowerInvariant()}_incap.png"
                : $"{safePreset}_{survivor.ToString().ToLowerInvariant()}_incap.png";
            string dest = Path.Combine(portraitsDir, fileName);
            string tmp = $"{dest}.tmp.{Guid.NewGuid():N}";
            File.WriteAllBytes(tmp, pngBytes);
            File.Move(tmp, dest, overwrite: true);
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static Dictionary<SurvivorKind, SurvivorSlotBinding> NormalizeBindings(
        Dictionary<SurvivorKind, SurvivorSlotBinding>? raw)
    {
        var normalized = new Dictionary<SurvivorKind, SurvivorSlotBinding>();
        if (raw is null)
            return normalized;

        foreach (var kv in raw)
        {
            if (kv.Value is null) continue;
            kv.Value.Survivor = kv.Key;
            kv.Value.OptionsPreset = NormalizePresetComparers(kv.Value.OptionsPreset ?? new SavedConvertPreset());
            normalized[kv.Key] = kv.Value;
        }
        return normalized;
    }

    private static SavedConvertPreset NormalizePresetComparers(SavedConvertPreset preset)
    {
        preset.PartModes = new Dictionary<string, PartExportMode>(
            preset.PartModes ?? [], StringComparer.OrdinalIgnoreCase);
        preset.PartBodygroupGroups = new Dictionary<string, string>(
            preset.PartBodygroupGroups ?? [], StringComparer.OrdinalIgnoreCase);
        preset.PartBodygroupOptions = new Dictionary<string, int>(
            preset.PartBodygroupOptions ?? [], StringComparer.OrdinalIgnoreCase);
        preset.BodygroupIncludeBlankOverrides = new Dictionary<string, bool>(
            preset.BodygroupIncludeBlankOverrides ?? [], StringComparer.OrdinalIgnoreCase);
        preset.FirstPersonArmPartOverrides = new Dictionary<string, bool>(
            preset.FirstPersonArmPartOverrides ?? [], StringComparer.OrdinalIgnoreCase);
        preset.PhysBoneChainOverrides = new Dictionary<string, bool>(
            preset.PhysBoneChainOverrides ?? [], StringComparer.OrdinalIgnoreCase);
        preset.PortraitSettings ??= new VguiPortraitSettings();
        return preset;
    }
}
