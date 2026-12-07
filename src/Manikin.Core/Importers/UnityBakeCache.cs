using System.IO.Compression;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Manikin.Core.Importers;

/// <summary>
/// Persistent content-fingerprinted bake cache stored under <c>&lt;projectPath&gt;/Library/ManikinCache/</c>.
/// Enables &lt;0.3s instant avatar reloads when Unity project assets have not changed, without launching Unity.exe.
/// </summary>
public static class UnityBakeCache
{
    public const int MaxCachedBundles = 24;
    public const string CacheFolderName = "ManikinCache";
    public const string CacheHitProgressMessage = "命中本地烘焙缓存，秒开完成";

    private static readonly string[] TrackedRootFiles =
    [
        "ProjectSettings/ProjectVersion.txt",
        "Packages/manifest.json",
        "Packages/packages-lock.json"
    ];

    public static string GetCacheDirectory(string projectRoot)
    {
        string normalizedRoot = Path.GetFullPath(projectRoot);
        return Path.Combine(normalizedRoot, "Library", CacheFolderName);
    }

    /// <summary>
    /// Computes a deterministic 24-char lowercase hex SHA-256 prefix covering:
    /// 1) bridgeVersion,
    /// 2) normalized entryId,
    /// 3) ordinal-sorted metadata (relativePath + Length + LastWriteTimeUtc.Ticks) of
    ///    ProjectVersion.txt, Packages/manifest.json, Packages/packages-lock.json, and all files
    ///    under Assets/ excluding Assets/Editor/ManikinAutoBakeTemp/, ManikinBakedExporter.cs(.meta),
    ///    .DS_Store, and Thumbs.db.
    /// </summary>
    public static string ComputeFingerprint(
        string projectRoot,
        string? entryId,
        int bridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion)
    {
        string normalizedRoot = Path.GetFullPath(projectRoot);
        var records = new List<(string RelPath, long Length, long Ticks)>(1024);

        foreach (string rel in TrackedRootFiles)
        {
            string full = Path.Combine(normalizedRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                var fi = new FileInfo(full);
                records.Add((rel, fi.Length, fi.LastWriteTimeUtc.Ticks));
            }
        }

        string assetsDir = Path.Combine(normalizedRoot, "Assets");
        if (Directory.Exists(assetsDir))
        {
            string assetsPrefix = assetsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int prefixLen = assetsPrefix.Length;
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var enumerable = new FileSystemEnumerable<(string RelPath, long Length, long Ticks)?>(
                assetsDir,
                (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory)
                        return null;

                    if (entry.FileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
                        entry.FileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    string rel = BuildAssetsRelativePath(entry.Directory, entry.FileName, prefixLen);
                    if (IsExcludedAssetRelativePath(rel))
                        return null;

                    return (rel, entry.Length, entry.LastWriteTimeUtc.Ticks);
                },
                enumOptions)
            {
                ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                {
                    if (!entry.IsDirectory)
                        return false;

                    string relDir = BuildAssetsRelativePath(entry.Directory, entry.FileName, prefixLen);
                    return !IsExcludedAssetDirectory(relDir);
                }
            };

            foreach (var item in enumerable)
            {
                if (item.HasValue)
                    records.Add(item.Value);
            }
        }

        records.Sort(static (a, b) => string.CompareOrdinal(a.RelPath, b.RelPath));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string normalizedEntry = (entryId ?? string.Empty).Trim().ToLowerInvariant();
        AppendUtf8Line(hasher, $"bridge={bridgeVersion}");
        AppendUtf8Line(hasher, $"entry={normalizedEntry}");

        foreach (var (relPath, length, ticks) in records)
        {
            AppendUtf8Line(hasher, $"{relPath}|{length}|{ticks}");
        }

        byte[] hash = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hash)[..24];
    }

    public static string GetCacheFilePath(
        string projectRoot,
        string? entryId,
        string? entryDisplayName = null,
        int bridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion)
    {
        string hash24 = ComputeFingerprint(projectRoot, entryId, bridgeVersion);
        string slug = SanitizeSlug(!string.IsNullOrWhiteSpace(entryDisplayName) ? entryDisplayName : entryId);
        return Path.Combine(GetCacheDirectory(projectRoot), $"{slug}-{hash24}.manikin.zip");
    }

    /// <summary>
    /// Verifies that <paramref name="zipPath"/> is a valid zip archive containing a readable
    /// <c>manifest.json</c> whose <c>bridgeVersion</c> matches <paramref name="expectedBridgeVersion"/>.
    /// </summary>
    public static bool IsValidCachedBundle(
        string zipPath,
        int expectedBridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion)
    {
        return TryReadCachedManifest(zipPath, expectedBridgeVersion, out _);
    }

    public static bool TryReadCachedManifest(
        string zipPath,
        int expectedBridgeVersion,
        out string? avatarName)
    {
        avatarName = null;
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            return false;

        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 22)
                return false;

            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var manifestEntry = zip.GetEntry("manifest.json");
            if (manifestEntry is null)
                return false;

            using var s = manifestEntry.Open();
            using var doc = JsonDocument.Parse(s);
            var root = doc.RootElement;

            if (!root.TryGetProperty("bridgeVersion", out var bvProp) ||
                bvProp.ValueKind != JsonValueKind.Number ||
                !bvProp.TryGetInt32(out int bv) ||
                bv != expectedBridgeVersion)
            {
                return false;
            }

            if (root.TryGetProperty("avatarName", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                avatarName = nameProp.GetString();

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetCachedBundle(
        string projectRoot,
        string? entryId,
        string? entryDisplayName,
        out string cachedZipPath,
        out string? cachedAvatarName,
        int expectedBridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion)
    {
        string hash24 = ComputeFingerprint(projectRoot, entryId, expectedBridgeVersion);
        string slug = SanitizeSlug(!string.IsNullOrWhiteSpace(entryDisplayName) ? entryDisplayName : entryId);
        string cacheDir = GetCacheDirectory(projectRoot);
        cachedZipPath = Path.Combine(cacheDir, $"{slug}-{hash24}.manikin.zip");
        if (TryReadCachedManifest(cachedZipPath, expectedBridgeVersion, out cachedAvatarName))
            return true;

        // Fallback: match any cached bundle sharing the exact fingerprint hash (entryId + bridgeVersion + all Assets metadata)
        if (Directory.Exists(cacheDir))
        {
            try
            {
                string suffix = $"-{hash24}.manikin.zip";
                foreach (string candidate in Directory.EnumerateFiles(cacheDir, "*" + suffix))
                {
                    if (TryReadCachedManifest(candidate, expectedBridgeVersion, out cachedAvatarName))
                    {
                        cachedZipPath = candidate;
                        return true;
                    }
                }
            }
            catch
            {
                // Non-fatal directory enumeration failure
            }
        }

        cachedAvatarName = null;
        return false;
    }

    /// <summary>
    /// Atomically writes <paramref name="sourceZipPath"/> into <c>Library/ManikinCache/</c>
    /// via <c>&lt;cacheFile&gt;.tmp</c> -&gt; <c>&lt;cacheFile&gt;</c> and prunes oldest bundles
    /// if the cache exceeds <paramref name="maxEntries"/>.
    /// </summary>
    public static string StoreBundleAtomic(
        string projectRoot,
        string? entryId,
        string? entryDisplayName,
        string sourceZipPath,
        int expectedBridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion,
        int maxEntries = MaxCachedBundles)
    {
        if (!IsValidCachedBundle(sourceZipPath, expectedBridgeVersion))
        {
            throw new InvalidDataException(
                $"Refusing to cache invalid or mismatched-bridgeVersion bundle '{sourceZipPath}' (expected bridgeVersion={expectedBridgeVersion}).");
        }

        string cachePath = GetCacheFilePath(projectRoot, entryId, entryDisplayName, expectedBridgeVersion);
        string cacheDir = Path.GetDirectoryName(cachePath)!;
        Directory.CreateDirectory(cacheDir);

        if (!string.Equals(Path.GetFullPath(sourceZipPath), Path.GetFullPath(cachePath), StringComparison.OrdinalIgnoreCase))
        {
            string tmpPath = cachePath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(sourceZipPath, tmpPath, overwrite: true);
                File.Move(tmpPath, cachePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        PruneOldEntries(cacheDir, maxEntries, keepPath: cachePath);
        return cachePath;
    }

    public static void PruneOldEntries(string cacheDir, int maxEntries = MaxCachedBundles, string? keepPath = null)
    {
        if (maxEntries <= 0 || !Directory.Exists(cacheDir))
            return;

        try
        {
            string? normalizedKeep = string.IsNullOrWhiteSpace(keepPath) ? null : Path.GetFullPath(keepPath);
            var files = Directory.EnumerateFiles(cacheDir, "*.manikin.zip", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ToList();

            if (files.Count <= maxEntries)
                return;

            int kept = 0;
            foreach (var fi in files)
            {
                if (normalizedKeep is not null &&
                    string.Equals(fi.FullName, normalizedKeep, StringComparison.OrdinalIgnoreCase))
                {
                    kept++;
                    continue;
                }

                if (kept < maxEntries)
                {
                    kept++;
                    continue;
                }

                try { fi.Delete(); } catch { }
            }
        }
        catch
        {
            // Non-fatal cache cleanup
        }
    }

    /// <summary>
    /// High-level cache-or-bake orchestrator. Returns the cached bundle path immediately on hit
    /// without invoking <paramref name="bakeCallback"/>; on miss (or <paramref name="forceRebake"/>),
    /// invokes <paramref name="bakeCallback"/>, validates and atomically stores the result in
    /// <c>Library/ManikinCache/</c>, and returns the cached path.
    /// </summary>
    public static async Task<(string ZipPath, bool CacheHit, string? AvatarName)> GetOrBakeAsync(
        string projectRoot,
        string? entryId,
        string? entryDisplayName,
        bool forceRebake,
        Func<CancellationToken, Task<string>> bakeCallback,
        IProgress<string>? progress = null,
        int expectedBridgeVersion = UnityAutoBakeService.ExpectedBridgeVersion,
        int maxEntries = MaxCachedBundles,
        CancellationToken ct = default)
    {
        if (!forceRebake &&
            TryGetCachedBundle(projectRoot, entryId, entryDisplayName, out string cachedPath, out string? cachedName, expectedBridgeVersion))
        {
            progress?.Report(CacheHitProgressMessage);
            return (cachedPath, true, cachedName);
        }

        string bakedPath = await bakeCallback(ct).ConfigureAwait(false);
        string storedPath = StoreBundleAtomic(
            projectRoot,
            entryId,
            entryDisplayName,
            bakedPath,
            expectedBridgeVersion,
            maxEntries);
        TryReadCachedManifest(storedPath, expectedBridgeVersion, out string? bakedName);
        return (storedPath, false, bakedName);
    }

    private static string BuildAssetsRelativePath(ReadOnlySpan<char> directory, ReadOnlySpan<char> name, int assetsPrefixLen)
    {
        ReadOnlySpan<char> subDir = directory.Length > assetsPrefixLen
            ? directory[(assetsPrefixLen + 1)..]
            : ReadOnlySpan<char>.Empty;

        int totalLen = 7 + (subDir.IsEmpty ? 0 : subDir.Length + 1) + name.Length;
        return string.Create(totalLen, (subDir.ToString(), name.ToString()), static (span, state) =>
        {
            int pos = 0;
            "Assets/".AsSpan().CopyTo(span);
            pos += 7;
            if (state.Item1.Length > 0)
            {
                for (int i = 0; i < state.Item1.Length; i++)
                {
                    char c = state.Item1[i];
                    span[pos++] = c == '\\' ? '/' : c;
                }
                span[pos++] = '/';
            }
            state.Item2.AsSpan().CopyTo(span[pos..]);
        });
    }

    private static bool IsExcludedAssetDirectory(string relDir)
    {
        return string.Equals(relDir, "Assets/Editor/ManikinAutoBakeTemp", StringComparison.OrdinalIgnoreCase) ||
               relDir.StartsWith("Assets/Editor/ManikinAutoBakeTemp/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedAssetRelativePath(string relPath)
    {
        return relPath.StartsWith("Assets/Editor/ManikinAutoBakeTemp/", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(relPath, "Assets/Editor/ManikinBakedExporter.cs", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(relPath, "Assets/Editor/ManikinBakedExporter.cs.meta", StringComparison.OrdinalIgnoreCase);
    }

    private static void AppendUtf8Line(IncrementalHash hasher, string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        hasher.AppendData(bytes);
        hasher.AppendData([(byte)'\n']);
    }

    private static string SanitizeSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "avatar";

        var sb = new StringBuilder(Math.Min(raw.Length, 40));
        bool lastDash = false;
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(char.ToLowerInvariant(c));
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }

            if (sb.Length >= 40)
                break;
        }

        string slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "avatar" : slug;
    }
}
