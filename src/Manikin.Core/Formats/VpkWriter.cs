using System.Text;

namespace Manikin.Core.Formats;

/// <summary>
/// Pure C# Valve VPK v1 single-archive packer (Signature 0x55AA1234, Version 1).
/// Output archives are 100% verifiable by Left 4 Dead 2's official bin\vpk.exe.
/// </summary>
public static class VpkWriter
{
    public const uint VpkSignature = 0x55AA1234;
    public const uint VpkVersion1 = 1;
    private const ushort EmbeddedArchiveIndex = 0x7FFF;
    private const ushort EntryTerminator = 0xFFFF;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public sealed record VpkFileEntry(string RelativePath, byte[] Data);

    public static void WriteFromDirectory(string sourceDirectory, string outputVpkPath)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"VPK source directory not found: {sourceDirectory}");

        var entries = new List<VpkFileEntry>();
        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDirectory, file).Replace('\\', '/');
            if (ShouldSkipArchivePath(rel))
                continue;
            entries.Add(new VpkFileEntry(rel, File.ReadAllBytes(file)));
        }

        Write(entries, outputVpkPath);
    }

    public static void Write(IEnumerable<VpkFileEntry> files, string outputVpkPath)
    {
        string? parentDir = Path.GetDirectoryName(outputVpkPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        using var fs = File.Create(outputVpkPath);
        WriteToStream(files, fs);
    }

    public static void WriteToStream(IEnumerable<VpkFileEntry> files, Stream output)
    {
        // Organize entries as: Extension -> Directory -> List<(FileNameWithoutExt, Data, Crc32, DataOffset)>
        var tree = new SortedDictionary<string, SortedDictionary<string, List<(string Name, byte[] Data, uint Crc, uint Offset)>>>(StringComparer.Ordinal);

        uint runningOffset = 0;
        var orderedDataChunks = new List<byte[]>();
        var seenNormalizedPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var f in files.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            string norm = f.RelativePath.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(norm) || ShouldSkipArchivePath(norm)) continue;
            string dedupKey = norm.ToLowerInvariant();
            if (!seenNormalizedPaths.Add(dedupKey)) continue;

            int lastSlash = norm.LastIndexOf('/');
            string dir = lastSlash >= 0 ? norm[..lastSlash].ToLowerInvariant() : " ";
            string leaf = lastSlash >= 0 ? norm[(lastSlash + 1)..] : norm;

            int dot = leaf.LastIndexOf('.');
            string ext;
            string name;
            if (dot > 0 && dot + 1 < leaf.Length)
            {
                ext = leaf[(dot + 1)..].ToLowerInvariant();
                name = leaf[..dot].ToLowerInvariant();
            }
            else
            {
                ext = " ";
                name = leaf.ToLowerInvariant();
            }

            if (!tree.TryGetValue(ext, out var dirMap))
            {
                dirMap = new SortedDictionary<string, List<(string, byte[], uint, uint)>>(StringComparer.Ordinal);
                tree[ext] = dirMap;
            }
            if (!dirMap.TryGetValue(dir, out var fileList))
            {
                fileList = [];
                dirMap[dir] = fileList;
            }

            uint crc = ComputeCrc32(f.Data);
            fileList.Add((name, f.Data, crc, runningOffset));
            orderedDataChunks.Add(f.Data);
            runningOffset += (uint)f.Data.Length;
        }

        // Build directory tree into memory to measure exact TreeSize
        byte[] treeBytes;
        using (var treeMs = new MemoryStream())
        using (var tw = new BinaryWriter(treeMs, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var (ext, dirMap) in tree)
            {
                WriteCString(tw, ext);
                foreach (var (dir, fileList) in dirMap)
                {
                    WriteCString(tw, dir);
                    foreach (var (name, data, crc, offset) in fileList)
                    {
                        WriteCString(tw, name);
                        tw.Write(crc);
                        tw.Write((ushort)0);                  // preload bytes
                        tw.Write(EmbeddedArchiveIndex);       // 0x7FFF = embedded in this VPK
                        tw.Write(offset);                     // offset from end of tree
                        tw.Write((uint)data.Length);          // entry length
                        tw.Write(EntryTerminator);            // 0xFFFF
                    }
                    tw.Write((byte)0); // end of files in dir
                }
                tw.Write((byte)0); // end of dirs in ext
            }
            tw.Write((byte)0); // end of tree
            tw.Flush();
            treeBytes = treeMs.ToArray();
        }

        using var bw = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        // 12-byte VPK v1 header
        bw.Write(VpkSignature);
        bw.Write(VpkVersion1);
        bw.Write((uint)treeBytes.Length);

        // Directory tree
        bw.Write(treeBytes);

        // Concatenated payload bytes
        foreach (var chunk in orderedDataChunks)
        {
            bw.Write(chunk);
        }
        bw.Flush();
    }

    private static bool ShouldSkipArchivePath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
            return true;

        foreach (string segment in normalizedPath.Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;
            if (segment.StartsWith('.'))
                return true;
            if (segment.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void WriteCString(BinaryWriter bw, string s)
    {
        bw.Write(Encoding.UTF8.GetBytes(s));
        bw.Write((byte)0);
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ data[i]) & 0xFF];
        }
        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (poly ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }
}
