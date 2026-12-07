using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Manikin.Core.SourceEngine;

/// <summary>
/// Lightweight read-only Valve VPK v1/v2 asset reader for loading official L4D2
/// animation (.mdl/.ani) and weapon/viewmodel (.mdl/.vvd/.dx90.vtx) assets directly
/// from pak01_dir.vpk or loose directories without external tools.
/// </summary>
public static class SourceVpkReader
{
    private readonly record struct VpkEntry(
        ushort ArchiveIndex,
        uint EntryOffset,
        uint EntryLength,
        byte[] PreloadBytes);

    private sealed class VpkIndex
    {
        public required string DirVpkPath { get; init; }
        public required long DataSectionStart { get; init; }
        public required Dictionary<string, VpkEntry> Entries { get; init; }
    }

    private static readonly ConcurrentDictionary<string, VpkIndex?> IndexCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Attempts to read a game-relative asset (e.g. "models/v_models/v_rifle.mdl") from
    /// loose files or official L4D2 VPK archives (update/pak01_dir.vpk then left4dead2/pak01_dir.vpk).
    /// </summary>
    public static bool TryReadAsset(string? l4d2RootOrModelsDir, string relativePath, out byte[] data)
    {
        data = [];
        if (string.IsNullOrWhiteSpace(l4d2RootOrModelsDir) || string.IsNullOrWhiteSpace(relativePath))
            return false;

        string normalizedRel = relativePath.Replace('\\', '/').TrimStart('/');
        string osRel = normalizedRel.Replace('/', Path.DirectorySeparatorChar);

        // 1. Check direct loose files first
        string[] looseCandidates =
        [
            Path.Combine(l4d2RootOrModelsDir, osRel),
            Path.Combine(l4d2RootOrModelsDir, "official", osRel),
            Path.Combine(l4d2RootOrModelsDir, "update", osRel),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc3", osRel),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc2", osRel),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc1", osRel),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2", osRel),
            normalizedRel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(l4d2RootOrModelsDir, normalizedRel["models/".Length..].Replace('/', Path.DirectorySeparatorChar))
                : string.Empty
        ];

        foreach (string candidate in looseCandidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                try
                {
                    data = File.ReadAllBytes(candidate);
                    return true;
                }
                catch
                {
                    // Fall through to VPK lookup
                }
            }
        }

        // 2. Check VPK directories (update & DLCs override base left4dead2)
        string[] vpkCandidates =
        [
            Path.Combine(l4d2RootOrModelsDir, "update", "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc3", "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc2", "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc1", "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2", "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "update_pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc3_pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc2_pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_dlc1_pak01_dir.vpk"),
            Path.Combine(l4d2RootOrModelsDir, "left4dead2_pak01_dir.vpk")
        ];

        foreach (string vpkPath in vpkCandidates)
        {
            if (!File.Exists(vpkPath)) continue;
            if (TryReadFromVpk(vpkPath, normalizedRel, out data))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Lists all normalized relative file paths stored in a VPK archive.
    /// </summary>
    public static IReadOnlyList<string> ListEntries(string dirVpkPath)
    {
        if (string.IsNullOrWhiteSpace(dirVpkPath) || !File.Exists(dirVpkPath))
            return [];

        var index = IndexCache.GetOrAdd(dirVpkPath, static path => TryParseVpkIndex(path));
        if (index is null)
            return [];

        return index.Entries.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Invalidates any cached VPK directory index for <paramref name="dirVpkPath"/> (e.g. after overwriting a temp VPK).
    /// </summary>
    public static void InvalidateCache(string dirVpkPath)
    {
        if (!string.IsNullOrWhiteSpace(dirVpkPath))
            IndexCache.TryRemove(dirVpkPath, out _);
    }

    public static bool TryReadFromVpk(string dirVpkPath, string relativePath, out byte[] data)
    {
        data = [];
        if (!File.Exists(dirVpkPath))
            return false;

        var index = IndexCache.GetOrAdd(dirVpkPath, static path => TryParseVpkIndex(path));
        if (index is null)
            return false;

        string key = relativePath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (!index.Entries.TryGetValue(key, out var entry))
            return false;

        try
        {
            byte[] result = new byte[entry.PreloadBytes.Length + entry.EntryLength];
            if (entry.PreloadBytes.Length > 0)
                Buffer.BlockCopy(entry.PreloadBytes, 0, result, 0, entry.PreloadBytes.Length);

            if (entry.EntryLength > 0)
            {
                string sourcePath;
                long offset;
                if (entry.ArchiveIndex == 0x7FFF)
                {
                    sourcePath = index.DirVpkPath;
                    offset = index.DataSectionStart + entry.EntryOffset;
                }
                else
                {
                    sourcePath = index.DirVpkPath.Replace("_dir.vpk", $"_{entry.ArchiveIndex:D3}.vpk", StringComparison.OrdinalIgnoreCase);
                    offset = entry.EntryOffset;
                }

                if (!File.Exists(sourcePath))
                    return false;

                using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                fs.Seek(offset, SeekOrigin.Begin);
                int readTotal = 0;
                int remaining = (int)entry.EntryLength;
                while (remaining > 0)
                {
                    int n = fs.Read(result, entry.PreloadBytes.Length + readTotal, remaining);
                    if (n <= 0) return false;
                    readTotal += n;
                    remaining -= n;
                }
            }

            data = result;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static VpkIndex? TryParseVpkIndex(string dirVpkPath)
    {
        try
        {
            using var fs = new FileStream(dirVpkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (fs.Length < 12) return null;
            uint signature = br.ReadUInt32();
            if (signature != 0x55AA1234u) return null;

            uint version = br.ReadUInt32();
            uint treeSize = br.ReadUInt32();
            if (version == 2)
            {
                if (fs.Length < 28) return null;
                br.ReadBytes(16); // FileDataSectionSize, ArchiveMD5SectionSize, OtherMD5SectionSize, SignatureSectionSize
            }
            else if (version != 1)
            {
                return null;
            }

            long treeStart = fs.Position;
            long dataStart = treeStart + treeSize;
            var entries = new Dictionary<string, VpkEntry>(4096, StringComparer.OrdinalIgnoreCase);

            while (fs.Position < dataStart)
            {
                string ext = ReadCString(br);
                if (ext.Length == 0) break;

                while (fs.Position < dataStart)
                {
                    string path = ReadCString(br);
                    if (path.Length == 0) break;

                    while (fs.Position < dataStart)
                    {
                        string name = ReadCString(br);
                        if (name.Length == 0) break;

                        _ = br.ReadUInt32(); // crc
                        ushort preloadBytes = br.ReadUInt16();
                        ushort archiveIndex = br.ReadUInt16();
                        uint entryOffset = br.ReadUInt32();
                        uint entryLength = br.ReadUInt32();
                        ushort terminator = br.ReadUInt16();
                        if (terminator != 0xFFFF) return null;

                        byte[] preload = preloadBytes > 0 ? br.ReadBytes(preloadBytes) : [];
                        string fullKey = path == " "
                            ? $"{name}.{ext}".ToLowerInvariant()
                            : $"{path}/{name}.{ext}".ToLowerInvariant();

                        entries[fullKey] = new VpkEntry(archiveIndex, entryOffset, entryLength, preload);
                    }
                }
            }

            return new VpkIndex
            {
                DirVpkPath = dirVpkPath,
                DataSectionStart = dataStart,
                Entries = entries
            };
        }
        catch
        {
            return null;
        }
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>(32);
        while (true)
        {
            int b = br.BaseStream.ReadByte();
            if (b <= 0) break;
            bytes.Add((byte)b);
        }
        return bytes.Count == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.ToArray());
    }
}
