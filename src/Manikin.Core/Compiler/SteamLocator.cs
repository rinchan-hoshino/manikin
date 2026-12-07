using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Manikin.Core.Compiler;

public sealed class L4d2EnvironmentInfo
{
    public string? SteamRootPath { get; init; }
    public List<string> SteamLibraryPaths { get; } = [];
    public string? L4d2RootPath { get; init; }
    public string? Left4Dead2GameDir { get; init; }
    public string? AddonsDir { get; init; }
    public string? StudioMdlPath { get; init; }
    public string? VpkExePath { get; init; }
    public string? NekoMdlPath { get; init; }

    public bool HasL4d2 => !string.IsNullOrWhiteSpace(Left4Dead2GameDir) && Directory.Exists(Left4Dead2GameDir);
    public bool HasStudioMdl => !string.IsNullOrWhiteSpace(StudioMdlPath) && File.Exists(StudioMdlPath);
    public bool HasVpkExe => !string.IsNullOrWhiteSpace(VpkExePath) && File.Exists(VpkExePath);
    public bool HasNekoMdl => !string.IsNullOrWhiteSpace(NekoMdlPath) && File.Exists(NekoMdlPath);
    public bool CanCompile => HasL4d2 && (HasStudioMdl || HasNekoMdl);
}

/// <summary>
/// Cross-drive Steam, Left 4 Dead 2, Authoring Tools (studiomdl.exe, vpk.exe), and nekomdl.exe locator.
/// </summary>
public static partial class SteamLocator
{
    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex("^\\s*\"\\d+\"\\s+\"([^\"]+)\"", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex LegacyVdfPathRegex();

    public static L4d2EnvironmentInfo Locate(string? customL4d2Root = null, string? customNekoMdlPath = null)
    {
        string? steamRoot = FindSteamRoot();
        var libraries = new List<string>();
        var seenLibs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddLibrary(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string trimmed = path.Trim().TrimEnd('/', '\\');
            if (seenLibs.Add(trimmed) && Directory.Exists(trimmed))
                libraries.Add(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(steamRoot))
        {
            AddLibrary(steamRoot);
            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                foreach (string lib in ParseLibraryFoldersVdf(File.ReadAllText(vdfPath)))
                {
                    AddLibrary(lib);
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                string root = drive.RootDirectory.FullName;
                AddLibrary(Path.Combine(root, "Steam"));
                AddLibrary(Path.Combine(root, "SteamLibrary"));
                AddLibrary(Path.Combine(root, "Games", "Steam"));
                AddLibrary(Path.Combine(root, "Games", "SteamLibrary"));
                AddLibrary(Path.Combine(root, "Program Files (x86)", "Steam"));
                AddLibrary(Path.Combine(root, "Program Files", "Steam"));
            }
        }

        string? l4d2Root = ResolveL4d2Root(customL4d2Root, libraries);
        string? gameDir = l4d2Root is not null ? Path.Combine(l4d2Root, "left4dead2") : null;
        string? addonsDir = gameDir is not null ? Path.Combine(gameDir, "addons") : null;
        string? studioMdl = l4d2Root is not null ? Path.Combine(l4d2Root, "bin", "studiomdl.exe") : null;
        string? vpkExe = l4d2Root is not null ? Path.Combine(l4d2Root, "bin", "vpk.exe") : null;
        string? nekoMdl = FindNekoMdl(customNekoMdlPath, l4d2Root);

        var env = new L4d2EnvironmentInfo
        {
            SteamRootPath = steamRoot,
            L4d2RootPath = l4d2Root,
            Left4Dead2GameDir = gameDir is not null && Directory.Exists(gameDir) ? gameDir : null,
            AddonsDir = addonsDir,
            StudioMdlPath = studioMdl is not null && File.Exists(studioMdl) ? studioMdl : null,
            VpkExePath = vpkExe is not null && File.Exists(vpkExe) ? vpkExe : null,
            NekoMdlPath = nekoMdl
        };
        env.SteamLibraryPaths.AddRange(libraries);
        return env;
    }

    public static List<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string raw)
        {
            string unescaped = raw.Replace("\\\\", "\\").Trim();
            if (unescaped.Length < 2) return;
            if (!unescaped.Contains('\\') && !unescaped.Contains('/')) return;
            if (seen.Add(unescaped))
                results.Add(unescaped);
        }

        foreach (Match m in VdfPathRegex().Matches(vdfContent))
        {
            TryAdd(m.Groups[1].Value);
        }

        foreach (Match m in LegacyVdfPathRegex().Matches(vdfContent))
        {
            TryAdd(m.Groups[1].Value);
        }

        return results;
    }

    private static string? FindSteamRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            string? regPath = ReadSteamPathFromRegistry();
            if (!string.IsNullOrWhiteSpace(regPath) && Directory.Exists(regPath))
                return regPath;

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                string root = drive.RootDirectory.FullName;
                string[] candidates =
                [
                    Path.Combine(root, "Program Files (x86)", "Steam"),
                    Path.Combine(root, "Program Files", "Steam"),
                    Path.Combine(root, "Games", "Steam"),
                    Path.Combine(root, "Steam")
                ];
                foreach (var c in candidates)
                {
                    if (File.Exists(Path.Combine(c, "steam.exe")) ||
                        File.Exists(Path.Combine(c, "steamapps", "libraryfolders.vdf")))
                    {
                        return c;
                    }
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string macSteam = Path.Combine(home, "Library", "Application Support", "Steam");
            if (Directory.Exists(macSteam))
                return macSteam;
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] linuxCandidates =
            [
                Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".local", "share", "Steam")
            ];
            foreach (var c in linuxCandidates)
            {
                if (Directory.Exists(c))
                    return c;
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadSteamPathFromRegistry()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (hkcu?.GetValue("SteamPath") is string p1 && !string.IsNullOrWhiteSpace(p1))
                return p1.Replace('/', '\\');

            using var hklm64 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (hklm64?.GetValue("InstallPath") is string p2 && !string.IsNullOrWhiteSpace(p2))
                return p2;

            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (hklm?.GetValue("InstallPath") is string p3 && !string.IsNullOrWhiteSpace(p3))
                return p3;
        }
        catch
        {
            // Ignore registry access failures on restricted accounts
        }

        return null;
    }

    private static string? ResolveL4d2Root(string? customL4d2Root, IReadOnlyList<string> libraries)
    {
        if (!string.IsNullOrWhiteSpace(customL4d2Root))
        {
            string norm = customL4d2Root.Trim().TrimEnd('/', '\\');
            if (Directory.Exists(Path.Combine(norm, "left4dead2")))
                return norm;
            if (string.Equals(Path.GetFileName(norm), "left4dead2", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(norm);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(Path.Combine(parent, "left4dead2")))
                    return parent;
            }
        }

        foreach (string lib in libraries)
        {
            string candidate = Path.Combine(lib, "steamapps", "common", "Left 4 Dead 2");
            if (Directory.Exists(Path.Combine(candidate, "left4dead2")))
                return candidate;
        }

        return null;
    }

    private static string? FindNekoMdl(string? customNekoMdlPath, string? l4d2Root)
    {
        if (!string.IsNullOrWhiteSpace(customNekoMdlPath) && File.Exists(customNekoMdlPath))
            return Path.GetFullPath(customNekoMdlPath);

        string? envVar = Environment.GetEnvironmentVariable("NEKOMDL_PATH");
        if (!string.IsNullOrWhiteSpace(envVar) && File.Exists(envVar))
            return Path.GetFullPath(envVar);

        string baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "tools", "nekomdl.exe"),
            Path.Combine(baseDir, "tools", "nekomdl", "nekomdl.exe"),
            Path.Combine(baseDir, "nekomdl.exe")
        };

        if (!string.IsNullOrWhiteSpace(l4d2Root))
        {
            candidates.Add(Path.Combine(l4d2Root, "bin", "nekomdl.exe"));
        }

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return Path.GetFullPath(c);
        }

        // Check PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), "nekomdl.exe");
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                catch
                {
                    // Skip invalid PATH entries
                }
            }
        }

        return null;
    }
}
