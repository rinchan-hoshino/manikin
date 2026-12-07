using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Manikin.Core.Models;

namespace Manikin.Core.Updater;

public sealed record UpdateManifest(
    string Version,
    string Url,
    string? Sha256,
    long Size,
    string AssetName = "Manikin.zip",
    string? Sha256SumsUrl = null);

public sealed record ExtractedUpdatePayloads(
    byte[] MainExeBytes,
    byte[]? NekoMdlBytes);

/// <summary>
/// Unified silent auto-updater core backed by public GitHub Releases API:
/// parses <c>/releases/latest</c> JSON, enforces trusted GitHub release origins,
/// performs semver comparison, verifies exact byte length + SHA-256 digest,
/// extracts <c>Manikin/Manikin.exe</c> (+ optional <c>tools/nekomdl.exe</c>),
/// and performs atomic <c>.old</c>/<c>.new</c> binary swap with rollback.
/// </summary>
public static partial class ManikinUpdaterCore
{
    public const string GitHubRepository = "rinchan-hoshino/manikin";
    public const string DefaultReleaseApiUrl = $"https://api.github.com/repos/{GitHubRepository}/releases/latest";

    public static readonly string[] AllowedDownloadOriginPrefixes =
    [
        $"https://github.com/{GitHubRepository}/releases/download/",
        "https://objects.githubusercontent.com/",
        "https://release-assets.githubusercontent.com/"
    ];

    public const int DefaultCheckIntervalMs = 600_000;   // 10 minutes
    public const int InitialCheckDelayMs = 5_000;      // 5 seconds
    public const int MinCheckIntervalMs = 500;

    public const string MainExeArchivePath = "Manikin/Manikin.exe";
    public const string NekoMdlArchivePath = "Manikin/tools/nekomdl.exe";

    public const string UpdateFeedUrlMetadataKey = "Manikin.UpdateFeedUrl";
    public const string AllowedDownloadOriginMetadataKey = "Manikin.AllowedDownloadOrigin";

    [GeneratedRegex(@"\b([0-9a-fA-F]{64})\b", RegexOptions.Compiled)]
    private static partial Regex HexSha256Regex();

    public static string? GetAssemblyMetadataValue(string key, Assembly? assembly = null)
    {
        var asm = assembly ?? typeof(ManikinUpdaterCore).Assembly;
        foreach (var attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, key, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value.Trim();
            }
        }
        return null;
    }

    public static string ResolveReleaseApiUrl(string? envOverride = null, Assembly? assembly = null)
    {
        string? raw = envOverride ?? Environment.GetEnvironmentVariable("MANIKIN_UPDATE_RELEASE_URL");
        if (!string.IsNullOrWhiteSpace(raw))
            return raw.Trim();

        string? embedded = GetAssemblyMetadataValue(UpdateFeedUrlMetadataKey, assembly);
        if (!string.IsNullOrWhiteSpace(embedded))
            return embedded;

        return DefaultReleaseApiUrl;
    }

    public static IReadOnlyList<string> ResolveAllowedDownloadOrigins(Assembly? assembly = null) =>
        ResolveAllowedDownloadOrigins(envReleaseUrlOverride: null, assembly: assembly);

    public static IReadOnlyList<string> ResolveAllowedDownloadOrigins(string? envReleaseUrlOverride, Assembly? assembly = null)
    {
        var list = new List<string>(AllowedDownloadOriginPrefixes);
        string? embedded = GetAssemblyMetadataValue(AllowedDownloadOriginMetadataKey, assembly);
        if (!string.IsNullOrWhiteSpace(embedded))
        {
            foreach (string part in embedded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part) && !list.Contains(part, StringComparer.OrdinalIgnoreCase))
                    list.Add(part);
            }
        }

        string releaseUrl = ResolveReleaseApiUrl(envReleaseUrlOverride, assembly);
        if (Uri.TryCreate(releaseUrl, UriKind.Absolute, out var feedUri) &&
            string.Equals(feedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(feedUri.Authority))
        {
            string derivedOrigin = $"https://{feedUri.Authority}/";
            if (!list.Contains(derivedOrigin, StringComparer.OrdinalIgnoreCase))
                list.Add(derivedOrigin);
        }

        return list;
    }

    public static int ResolveCheckIntervalMs(string? envOverride = null)
    {
        string? raw = envOverride ?? Environment.GetEnvironmentVariable("MANIKIN_AUTO_UPDATE_INTERVAL_MS");
        if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out int parsed))
            return Math.Max(MinCheckIntervalMs, parsed);
        return DefaultCheckIntervalMs;
    }

    public static int ResolveInitialDelayMs(int intervalMs) =>
        Math.Min(intervalMs, InitialCheckDelayMs);

    public static bool ResolveAllowLoopback(string? envOverride = null)
    {
        string? raw = envOverride ?? Environment.GetEnvironmentVariable("MANIKIN_UPDATE_ALLOW_LOOPBACK");
        return string.Equals(raw?.Trim(), "1", StringComparison.Ordinal) ||
               string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetCurrentAppVersion(Assembly? assembly = null) =>
        AppVersionInfo.GetCurrentAppVersion(assembly ?? typeof(ManikinUpdaterCore).Assembly);

    public static int[] ParseVersionKey(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException("Empty version string.");

        string trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx > 0)
            trimmed = trimmed[..plusIdx];
        int dashIdx = trimmed.IndexOf('-');
        if (dashIdx > 0)
            trimmed = trimmed[..dashIdx];

        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidDataException("Empty version string.");

        string[] parts = trimmed.Split('.');
        int[] nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int val) || val < 0)
                throw new InvalidDataException($"Invalid version component '{parts[i]}' in '{version}'.");
            nums[i] = val;
        }
        return nums;
    }

    public static bool IsNewerVersion(string remote, string current)
    {
        int[] r = ParseVersionKey(remote);
        int[] c = ParseVersionKey(current);
        int maxLen = Math.Max(r.Length, c.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int rv = i < r.Length ? r[i] : 0;
            int cv = i < c.Length ? c[i] : 0;
            if (rv != cv)
                return rv > cv;
        }
        return false;
    }

    public static bool IsAllowedDownloadUrl(string url, bool allowLoopback = false, string? extraAllowedOriginPrefix = null, Assembly? assembly = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        foreach (string prefix in ResolveAllowedDownloadOrigins(assembly))
        {
            if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(extraAllowedOriginPrefix) &&
            url.StartsWith(extraAllowedOriginPrefix.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (allowLoopback &&
            (url.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static UpdateManifest ParseReleaseManifest(string json, bool allowLoopback = false, string? extraAllowedOriginPrefix = null, Assembly? assembly = null) =>
        ParseReleaseManifest(Encoding.UTF8.GetBytes(json), allowLoopback, extraAllowedOriginPrefix, assembly);

    public static UpdateManifest ParseReleaseManifest(ReadOnlySpan<byte> payload, bool allowLoopback = false, string? extraAllowedOriginPrefix = null, Assembly? assembly = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload.ToArray());
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid update manifest JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Update manifest JSON root must be an object.");

            if (TryGetPropertyIgnoreCase(root, "assets", out _) || TryGetPropertyIgnoreCase(root, "tag_name", out _))
                return ParseGitHubReleaseLatest(payload, allowLoopback);

            string rawVersion = ReadRequiredString(root, "version").Trim();
            string normalizedVersion = rawVersion.TrimStart('v', 'V').Trim();
            _ = ParseVersionKey(normalizedVersion);

            string url = ReadRequiredString(root, "url").Trim();
            if (!IsAllowedDownloadUrl(url, allowLoopback, extraAllowedOriginPrefix, assembly))
                throw new InvalidDataException($"Update asset URL '{url}' is outside trusted download origins.");

            if (!TryReadInt64(root, "size", out long size) || size <= 0)
                throw new InvalidDataException("Update manifest is missing valid positive 'size'.");

            string? sha256 = null;
            if (TryReadString(root, "sha256", out string? rawSha) && !string.IsNullOrWhiteSpace(rawSha))
            {
                string normSha = rawSha.Trim().ToLowerInvariant();
                if (normSha.Length != 64 || !IsAllHex(normSha))
                    throw new InvalidDataException("Invalid update SHA-256 digest in manifest (expected 64 hex characters).");
                sha256 = normSha;
            }

            string assetName = "Manikin.zip";
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string fileName = Path.GetFileName(uri.AbsolutePath);
                if (!string.IsNullOrWhiteSpace(fileName))
                    assetName = fileName;
            }

            return new UpdateManifest(
                Version: normalizedVersion,
                Url: url,
                Sha256: sha256,
                Size: size,
                AssetName: assetName,
                Sha256SumsUrl: null);
        }
    }

    public static UpdateManifest ParseGitHubReleaseLatest(string json, bool allowLoopback = false) =>
        ParseGitHubReleaseLatest(Encoding.UTF8.GetBytes(json), allowLoopback);

    public static UpdateManifest ParseGitHubReleaseLatest(ReadOnlySpan<byte> payload, bool allowLoopback = false)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload.ToArray());
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid GitHub release JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("GitHub release JSON root must be an object.");

            if (TryReadBool(root, "draft", out bool isDraft) && isDraft)
                throw new InvalidDataException("Skipping draft GitHub release.");
            if (TryReadBool(root, "prerelease", out bool isPrerelease) && isPrerelease)
                throw new InvalidDataException("Skipping prerelease GitHub release.");

            string rawTag = ReadRequiredString(root, "tag_name").Trim();
            string normalizedVersion = rawTag.TrimStart('v', 'V').Trim();
            _ = ParseVersionKey(normalizedVersion);

            if (!TryGetPropertyIgnoreCase(root, "assets", out var assetsElem) ||
                assetsElem.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("GitHub release JSON is missing 'assets' array.");
            }

            string? bestUrl = null;
            string? bestAssetName = null;
            long bestSize = 0;
            string? bestDigest = null;
            int bestPriority = -1;

            string? sumsUrl = null;

            foreach (var asset in assetsElem.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;

                if (!TryReadString(asset, "name", out string? name) || string.IsNullOrWhiteSpace(name))
                    continue;
                if (!TryReadString(asset, "browser_download_url", out string? dlUrl) || string.IsNullOrWhiteSpace(dlUrl))
                    continue;

                string trimmedName = name.Trim();
                string trimmedUrl = dlUrl.Trim();

                if (trimmedName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                    trimmedName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) ||
                    trimmedName.EndsWith(".sha256.txt", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsAllowedDownloadUrl(trimmedUrl, allowLoopback))
                        sumsUrl ??= trimmedUrl;
                    continue;
                }

                int priority = ScoreReleaseAsset(trimmedName);
                if (priority <= bestPriority)
                    continue;

                if (!TryReadInt64(asset, "size", out long assetSize) || assetSize <= 0)
                    continue;

                bestPriority = priority;
                bestAssetName = trimmedName;
                bestUrl = trimmedUrl;
                bestSize = assetSize;
                bestDigest = TryReadAssetDigestSha256(asset);
            }

            if (string.IsNullOrWhiteSpace(bestUrl) || string.IsNullOrWhiteSpace(bestAssetName) || bestSize <= 0)
                throw new InvalidDataException("GitHub release does not contain a valid Manikin .zip/.exe asset.");

            if (!IsAllowedDownloadUrl(bestUrl, allowLoopback))
                throw new InvalidDataException($"Update asset URL '{bestUrl}' is outside trusted GitHub release origins.");

            if (string.IsNullOrWhiteSpace(bestDigest) && TryReadString(root, "body", out string? body) && !string.IsNullOrWhiteSpace(body))
            {
                bestDigest = TryParseSha256FromSumsText(body, bestAssetName);
            }

            return new UpdateManifest(
                Version: normalizedVersion,
                Url: bestUrl,
                Sha256: bestDigest,
                Size: bestSize,
                AssetName: bestAssetName,
                Sha256SumsUrl: sumsUrl);
        }
    }

    public static string? TryParseSha256FromSumsText(string content, string assetName)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        string targetName = Path.GetFileName(assetName ?? string.Empty).Trim();
        string? fallbackSingleHash = null;
        int totalHashes = 0;

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            var match = HexSha256Regex().Match(line);
            if (!match.Success)
                continue;

            string hex = match.Groups[1].Value.ToLowerInvariant();
            totalHashes++;
            fallbackSingleHash ??= hex;

            if (!string.IsNullOrWhiteSpace(targetName) &&
                line.Contains(targetName, StringComparison.OrdinalIgnoreCase))
            {
                return hex;
            }
        }

        return totalHashes == 1 ? fallbackSingleHash : null;
    }

    public static void VerifyArchiveBytes(byte[] bytes, long expectedSize, string expectedSha256)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (expectedSize <= 0)
            throw new InvalidDataException("Invalid expected archive size (must be > 0).");

        if (bytes.LongLength != expectedSize)
        {
            throw new InvalidDataException(
                $"Update archive size mismatch: got {bytes.LongLength} bytes, expected {expectedSize} bytes.");
        }

        string expectedNorm = (expectedSha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (expectedNorm.Length != 64 || !IsAllHex(expectedNorm))
            throw new InvalidDataException("Invalid update SHA-256 digest (expected 64 hex characters).");

        string actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, expectedNorm, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Update archive SHA-256 mismatch: got {actual}, expected {expectedNorm}.");
        }
    }

    public static ExtractedUpdatePayloads ExtractVerifiedPayloads(byte[] payloadBytes, string assetName = "Manikin.zip")
    {
        ArgumentNullException.ThrowIfNull(payloadBytes);

        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            if (payloadBytes.Length < 2 || payloadBytes[0] != (byte)'M' || payloadBytes[1] != (byte)'Z')
                throw new InvalidDataException("Standalone executable update payload is not a valid PE binary.");
            return new ExtractedUpdatePayloads(payloadBytes, null);
        }

        using var ms = new MemoryStream(payloadBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        byte[]? mainExe = null;
        byte[]? nekoMdl = null;

        foreach (var entry in zip.Entries)
        {
            string normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.Equals(normalized, MainExeArchivePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "Manikin.exe", StringComparison.OrdinalIgnoreCase))
            {
                mainExe = ReadEntryBytes(entry);
            }
            else if (string.Equals(normalized, NekoMdlArchivePath, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalized, "tools/nekomdl.exe", StringComparison.OrdinalIgnoreCase))
            {
                nekoMdl = ReadEntryBytes(entry);
            }
        }

        if (mainExe is null || mainExe.Length == 0)
            throw new InvalidDataException($"Update archive is missing required payload '{MainExeArchivePath}'.");

        return new ExtractedUpdatePayloads(mainExe, nekoMdl is { Length: > 0 } ? nekoMdl : null);
    }

    /// <summary>
    /// Writes staged <c>Manikin.exe.new</c> and optional <c>tools/nekomdl.exe.new</c> atomically.
    /// </summary>
    public static void StagePayloads(string appDir, ExtractedUpdatePayloads payloads)
    {
        ArgumentNullException.ThrowIfNull(payloads);
        Directory.CreateDirectory(appDir);

        string mainNew = Path.Combine(appDir, "Manikin.exe.new");
        WriteBytesAtomic(mainNew, payloads.MainExeBytes);

        string nekoNew = Path.Combine(appDir, "tools", "nekomdl.exe.new");
        if (payloads.NekoMdlBytes is { Length: > 0 })
        {
            Directory.CreateDirectory(Path.Combine(appDir, "tools"));
            WriteBytesAtomic(nekoNew, payloads.NekoMdlBytes);
        }
        else if (File.Exists(nekoNew))
        {
            try { File.Delete(nekoNew); } catch { }
        }
    }

    /// <summary>
    /// Atomically swaps staged <c>Manikin.exe.new</c> (and optional <c>tools/nekomdl.exe.new</c>)
    /// into place via <c>.old</c> backups with full rollback on failure.
    /// Returns <c>true</c> if an update was applied, <c>false</c> if nothing was staged.
    /// </summary>
    public static bool ApplyStagedUpdate(string appDir)
    {
        string mainExe = Path.Combine(appDir, "Manikin.exe");
        string mainOld = mainExe + ".old";
        string mainNew = mainExe + ".new";

        if (!File.Exists(mainNew))
            return false;

        string nekoExe = Path.Combine(appDir, "tools", "nekomdl.exe");
        string nekoOld = nekoExe + ".old";
        string nekoNew = nekoExe + ".new";
        bool hasNekoUpdate = File.Exists(nekoNew);

        bool mainMovedToOld = false;
        bool mainMovedToLive = false;
        bool nekoMovedToOld = false;

        try
        {
            if (File.Exists(mainOld))
                File.Delete(mainOld);

            if (File.Exists(mainExe))
            {
                File.Move(mainExe, mainOld);
                mainMovedToOld = true;
            }

            File.Move(mainNew, mainExe);
            mainMovedToLive = true;

            if (hasNekoUpdate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(nekoExe)!);
                if (File.Exists(nekoOld))
                    File.Delete(nekoOld);

                if (File.Exists(nekoExe))
                {
                    File.Move(nekoExe, nekoOld);
                    nekoMovedToOld = true;
                }

                File.Move(nekoNew, nekoExe);
            }

            return true;
        }
        catch
        {
            if (nekoMovedToOld)
            {
                try
                {
                    if (File.Exists(nekoExe) && !File.Exists(nekoNew))
                        File.Move(nekoExe, nekoNew);
                    if (File.Exists(nekoOld))
                        File.Move(nekoOld, nekoExe, overwrite: true);
                }
                catch { }
            }

            if (mainMovedToLive)
            {
                try
                {
                    if (File.Exists(mainExe) && !File.Exists(mainNew))
                        File.Move(mainExe, mainNew);
                }
                catch { }
            }

            if (mainMovedToOld)
            {
                try
                {
                    if (File.Exists(mainOld))
                        File.Move(mainOld, mainExe, overwrite: true);
                }
                catch { }
            }

            throw;
        }
    }

    /// <summary>
    /// Cleans up leftover <c>.old</c> and <c>.new</c> files on startup, retrying locked
    /// <c>.old</c> binaries while the prior instance finishes exiting.
    /// </summary>
    public static void CleanupStagedAndOldFiles(string appDir, int maxRetries = 20, int retryDelayMs = 250)
    {
        string[] immediateTargets =
        [
            Path.Combine(appDir, "Manikin.exe.new"),
            Path.Combine(appDir, "tools", "nekomdl.exe.new")
        ];
        foreach (string p in immediateTargets)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }

        string[] retryTargets =
        [
            Path.Combine(appDir, "Manikin.exe.old"),
            Path.Combine(appDir, "tools", "nekomdl.exe.old")
        ];

        foreach (string p in retryTargets)
        {
            if (!File.Exists(p))
                continue;

            for (int attempt = 0; attempt < Math.Max(1, maxRetries); attempt++)
            {
                try
                {
                    if (!File.Exists(p))
                        break;
                    File.Delete(p);
                    break;
                }
                catch
                {
                    if (attempt + 1 < maxRetries && retryDelayMs > 0)
                        Thread.Sleep(retryDelayMs);
                }
            }
        }
    }

    private static int ScoreReleaseAsset(string assetName)
    {
        if (assetName.Equals("Manikin.zip", StringComparison.OrdinalIgnoreCase))
            return 100;
        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
            assetName.Contains("manikin", StringComparison.OrdinalIgnoreCase))
            return 80;
        if (assetName.Equals("Manikin.exe", StringComparison.OrdinalIgnoreCase))
            return 60;
        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return 40;
        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return 20;
        return -1;
    }

    private static string? TryReadAssetDigestSha256(JsonElement asset)
    {
        if (!TryReadString(asset, "digest", out string? digest) || string.IsNullOrWhiteSpace(digest))
            return null;

        string trimmed = digest.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["sha256:".Length..].Trim();

        string lower = trimmed.ToLowerInvariant();
        return lower.Length == 64 && IsAllHex(lower) ? lower : null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadString(JsonElement root, string name, out string? value)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var elem) && elem.ValueKind == JsonValueKind.String)
        {
            value = elem.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryReadInt64(JsonElement root, string name, out long value)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var elem) &&
            elem.ValueKind == JsonValueKind.Number &&
            elem.TryGetInt64(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryReadBool(JsonElement root, string name, out bool value)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var elem) &&
            (elem.ValueKind == JsonValueKind.True || elem.ValueKind == JsonValueKind.False))
        {
            value = elem.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    private static string ReadRequiredString(JsonElement root, string name)
    {
        if (TryReadString(root, name, out string? val) && !string.IsNullOrWhiteSpace(val))
            return val;
        throw new InvalidDataException($"GitHub release JSON is missing required string field '{name}'.");
    }

    private static bool IsAllHex(string s)
    {
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!ok) return false;
        }
        return true;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void WriteBytesAtomic(string targetPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
