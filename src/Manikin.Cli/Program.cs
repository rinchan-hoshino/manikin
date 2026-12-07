using System.Globalization;
using Manikin.Core.Compiler;
using Manikin.Core.Models;

namespace Manikin.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "env" => RunEnv(rest),
                "inspect" => RunInspect(rest),
                "convert" => RunConvert(rest),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: '{command}'.");
        PrintUsage();
        return 1;
    }

    private static int RunEnv(string[] args)
    {
        string? customL4d2 = null;
        string? customNeko = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--l4d2-root" && i + 1 < args.Length)
                customL4d2 = args[++i];
            else if (args[i] == "--nekomdl" && i + 1 < args.Length)
                customNeko = args[++i];
            else if (IsHelpFlag(args[i]))
            {
                Console.WriteLine("Usage: manikin env [--l4d2-root <dir>] [--nekomdl <path>]");
                return 0;
            }
        }

        var converter = new ManikinConverter();
        var env = converter.DetectEnvironment(customL4d2, customNeko);

        Console.WriteLine("Manikin Environment Check");
        Console.WriteLine($"  Steam Root     : {env.SteamRootPath ?? "(not found)"}");
        Console.WriteLine($"  Steam Libraries: {(env.SteamLibraryPaths.Count > 0 ? string.Join(", ", env.SteamLibraryPaths) : "(none)")}");
        Console.WriteLine($"  L4D2 Root      : {env.L4d2RootPath ?? "(not found)"}");
        Console.WriteLine($"  L4D2 Addons    : {env.AddonsDir ?? "(not found)"}");
        Console.WriteLine($"  studiomdl.exe  : {env.StudioMdlPath ?? "(not found)"}");
        Console.WriteLine($"  vpk.exe        : {env.VpkExePath ?? "(not found)"}");
        Console.WriteLine($"  nekomdl.exe    : {env.NekoMdlPath ?? "(not found)"}");
        Console.WriteLine($"  Compile Ready  : {(env.CanCompile ? "YES" : "NO")}");
        return env.CanCompile ? 0 : 2;
    }

    private static int RunInspect(string[] args)
    {
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            Console.WriteLine("Usage: manikin inspect <avatar-file> [--entry <id|index|name>]");
            return args.Length == 0 ? 1 : 0;
        }

        string? inputPath = null;
        string? entryId = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (IsHelpFlag(arg))
            {
                Console.WriteLine("Usage: manikin inspect <avatar-file> [--entry <id|index|name>]");
                return 0;
            }
            if ((arg == "--entry" || arg == "-e"))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for option '{arg}'.");
                entryId = args[++i];
            }
            else if (!arg.StartsWith("-", StringComparison.Ordinal) && inputPath is null)
            {
                inputPath = arg;
            }
            else
            {
                throw new ArgumentException($"Unknown option: '{arg}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("Missing <avatar-file> path.");

        var converter = new ManikinConverter();
        var bakeProgress = new Progress<string>(msg => Console.WriteLine($"[Unity] {msg}"));
        var info = converter.Inspect(inputPath, entryId, bakeProgress);

        Console.WriteLine($"Avatar        : {info.AvatarName}");
        Console.WriteLine($"Format        : {info.SourceFormat}");
        Console.WriteLine($"Source        : {info.SourcePath}");
        if (!string.IsNullOrWhiteSpace(info.SelectedEntryId))
            Console.WriteLine($"Selected Entry: {info.SelectedEntryId}");
        Console.WriteLine($"Bones         : {info.TotalBones} total, {info.MatchedHumanoidBones} humanoid matched, {info.MatchedCoreHumanoidBones}/{info.RequiredCoreHumanoidBones} core ({info.CoreBoneMatchRate * 100f:F1}%), {info.SpringBoneCount} spring");
        Console.WriteLine($"Geometry      : {info.TotalTriangles} triangles, {info.TotalVertices} corner vertices, {info.Parts.Count} mesh parts");
        Console.WriteLine($"Materials     : {info.Materials.Count} total, {info.EmbeddedTextureCount} with textures");

        if (info.AvailableEntries.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Package Entries ({info.AvailableEntries.Count}):");
            for (int i = 0; i < info.AvailableEntries.Count; i++)
            {
                var entry = info.AvailableEntries[i];
                bool selected = !string.IsNullOrWhiteSpace(info.SelectedEntryId) &&
                                string.Equals(entry.Id, info.SelectedEntryId, StringComparison.OrdinalIgnoreCase);
                string mark = selected ? "*" : " ";
                Console.WriteLine($"  {mark} [{i}] {entry.DisplayName} | kind={entry.Kind} | score={entry.Score} | id={entry.Id} | path={entry.AssetPath}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Mesh Parts:");
        foreach (var p in info.Parts)
        {
            string mats = p.MaterialNames.Count > 0 ? string.Join(", ", p.MaterialNames) : "(none)";
            Console.WriteLine($"  - {p.Name} | mode={p.RecommendedMode} | tris={p.TriangleCount} | verts={p.VertexCount} | materials=[{mats}]");
        }

        if (info.Materials.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Materials:");
            foreach (var m in info.Materials)
            {
                string texStatus = m.HasTexture ? $"OK ({m.TextureName})" : $"MISSING ({m.TextureName})";
                Console.WriteLine($"  - [{m.Index}] {m.Name} | tex={texStatus} | alphaTest={m.ForceAlphaTest}");
            }
        }

        if (info.Diagnostics.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Diagnostics:");
            foreach (var d in info.Diagnostics)
                Console.WriteLine($"  * {d}");
        }

        return 0;
    }

    private static int RunConvert(string[] args)
    {
        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            PrintConvertUsage();
            return args.Length == 0 ? 1 : 0;
        }

        string? inputPath = null;
        string? outputVpk = null;
        string? entryId = null;
        bool convertAllSurvivors = false;
        var options = new ConvertOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("-", StringComparison.Ordinal) && inputPath is null)
            {
                inputPath = arg;
                continue;
            }

            string NextValue(string flag)
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for option '{flag}'.");
                return args[++i];
            }

            switch (arg)
            {
                case "--entry":
                case "-e":
                    entryId = NextValue(arg);
                    break;
                case "--survivor":
                {
                    string rawSurvivor = NextValue(arg);
                    if (rawSurvivor.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        convertAllSurvivors = true;
                    }
                    else
                    {
                        convertAllSurvivors = false;
                        options.TargetSurvivor = ParseSurvivor(rawSurvivor);
                    }
                    break;
                }
                case "--out":
                case "--output":
                    outputVpk = NextValue(arg);
                    break;
                case "--compiler":
                    ApplyCompilerOption(options, NextValue(arg));
                    break;
                case "--l4n-parts":
                    ApplyPartList(options, NextValue(arg), PartExportMode.BodygroupToggle);
                    break;
                case "--hide-parts":
                    ApplyPartList(options, NextValue(arg), PartExportMode.Hidden);
                    break;
                case "--height-offset":
                    options.GroundOffsetInches = ParseFloat(NextValue(arg), arg);
                    break;
                case "--height-scale":
                    options.HeightScale = ParseFloat(NextValue(arg), arg);
                    break;
                case "--uniform-median-height":
                    options.UniformMedianSurvivorHeight = true;
                    break;
                case "--arm-adduction":
                    options.ArmFoldAngleDeg = ParseFloat(NextValue(arg), arg);
                    break;
                case "--jiggle-cone":
                    options.JiggleConeAngleDeg = ParseFloat(NextValue(arg), arg);
                    break;
                case "--l4d2-root":
                    options.CustomL4d2RootPath = NextValue(arg);
                    break;
                case "--nekomdl":
                    options.CustomNekoMdlPath = NextValue(arg);
                    break;
                case "--title":
                    options.AddonTitle = NextValue(arg);
                    break;
                case "--author":
                    options.AddonAuthor = NextValue(arg);
                    break;
                case "--namespace":
                    options.ModelNamespace = NextValue(arg);
                    break;
                case "--portrait":
                    options.CustomVguiPortraitPath = NextValue(arg);
                    break;
                case "--max-tex":
                    options.MaxTextureSize = int.Parse(NextValue(arg), CultureInfo.InvariantCulture);
                    break;
                case "--no-v-arms":
                    options.GenerateFirstPersonArms = false;
                    break;
                case "--no-compress":
                    options.CompressTextures = false;
                    break;
                case "--keep-work":
                    options.KeepWorkingDirectory = true;
                    break;
                case "--work-dir":
                    options.WorkingDirectoryOverride = NextValue(arg);
                    options.KeepWorkingDirectory = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option: '{arg}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("Missing <input> avatar file path.");
        if (string.IsNullOrWhiteSpace(outputVpk))
            throw new ArgumentException(convertAllSurvivors
                ? "Missing required option '--out <output-dir-or-prefix.vpk>'."
                : "Missing required option '--out <output.vpk>'.");

        var converter = new ManikinConverter();
        var progress = new Progress<ConversionProgress>(p =>
        {
            Console.WriteLine($"[{p.Percent,3}%] {p.Stage}: {p.Message}");
        });

        if (convertAllSurvivors)
        {
            string fullOut = Path.GetFullPath(outputVpk);
            string outDir;
            string? baseName = null;
            if (fullOut.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
            {
                outDir = Path.GetDirectoryName(fullOut) ?? Environment.CurrentDirectory;
                baseName = Path.GetFileNameWithoutExtension(fullOut);
            }
            else
            {
                outDir = fullOut;
            }

            var batch = converter.ConvertAllSurvivorsToVpks(
                inputPath, outDir, baseName, options, progress, entryId: entryId);

            Console.WriteLine();
            Console.WriteLine($"Result        : {(batch.AllSucceeded ? "SUCCESS" : "FAILED")} ({batch.SucceededCount}/{batch.Reports.Count} survivors)");
            Console.WriteLine($"Output Dir    : {batch.OutputDirectory}");
            Console.WriteLine($"Base Prefix   : {batch.BaseFileName}");
            if (options.KeepWorkingDirectory)
                Console.WriteLine($"Work Dir      : {batch.WorkingDirectory}");

            foreach (var r in batch.Reports)
            {
                string status = r.Success ? "OK" : "FAIL";
                string detail = r.Success
                    ? r.OutputVpkPath
                    : (r.Errors.FirstOrDefault() ?? "Compilation failed");
                Console.WriteLine($"  [{status,-4}] {r.TargetSurvivor,-8} -> {detail}");
            }

            if (batch.Warnings.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"Shared Warnings ({batch.Warnings.Count}):");
                foreach (var w in batch.Warnings)
                    Console.WriteLine($"  [WARN] {w}");
            }

            if (batch.Errors.Count > 0)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Errors ({batch.Errors.Count}):");
                foreach (var e in batch.Errors)
                    Console.Error.WriteLine($"  [ERR] {e}");
            }

            return batch.AllSucceeded ? 0 : 1;
        }

        var report = converter.ConvertToVpk(inputPath, outputVpk, options, progress, entryId: entryId);

        Console.WriteLine();
        Console.WriteLine($"Result        : {(report.Success ? "SUCCESS" : "FAILED")}");
        Console.WriteLine($"Survivor      : {report.TargetSurvivor}");
        Console.WriteLine($"Compiler      : {report.CompilerUsed}");
        Console.WriteLine($"Bones         : {report.OriginalBoneCount} -> {report.FinalBoneCount} (collapsed {report.CollapsedBoneCount}, jiggle {report.JiggleBoneCount})");
        Console.WriteLine($"Geometry      : {report.ExportedTriangleCount} tris, {report.ExportedMeshChunks} body chunks, {report.ExportedBodygroups} L4N bodygroups");
        Console.WriteLine($"Textures      : {report.ExportedTextureCount} encoded");
        Console.WriteLine($"Auto Align    : armFold={report.AutoArmFoldAppliedDeg:F1} deg, groundShift={report.AutoGroundOffsetInches:F2} in, v_arms={report.GeneratedFirstPersonArms}");

        if (report.Success)
            Console.WriteLine($"Output VPK    : {report.OutputVpkPath}");
        if (options.KeepWorkingDirectory)
            Console.WriteLine($"Work Dir      : {report.WorkingDirectory}");

        if (report.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Warnings ({report.Warnings.Count}):");
            foreach (var w in report.Warnings)
                Console.WriteLine($"  [WARN] {w}");
        }

        if (report.Errors.Count > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Errors ({report.Errors.Count}):");
            foreach (var e in report.Errors)
                Console.Error.WriteLine($"  [ERR] {e}");
        }

        if (!report.Success && !string.IsNullOrWhiteSpace(report.CompilerLog))
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Compiler Log:");
            Console.Error.WriteLine(report.CompilerLog);
        }

        return report.Success ? 0 : 1;
    }

    private static SurvivorKind ParseSurvivor(string raw)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "zoey" or "teenangst" => SurvivorKind.Zoey,
            "rochelle" or "producer" => SurvivorKind.Rochelle,
            "nick" or "gambler" => SurvivorKind.Nick,
            "ellis" or "mechanic" => SurvivorKind.Ellis,
            "coach" => SurvivorKind.Coach,
            "bill" or "namvet" => SurvivorKind.Bill,
            "francis" or "biker" => SurvivorKind.Francis,
            "louis" or "manager" => SurvivorKind.Louis,
            _ => throw new ArgumentException($"Unknown survivor '{raw}'. Expected: zoey, nick, rochelle, coach, ellis, bill, francis, louis.")
        };
    }

    private static void ApplyCompilerOption(ConvertOptions options, string raw)
    {
        string low = raw.Trim().ToLowerInvariant();
        if (low == "auto")
        {
            options.PreferredCompiler = CompilerKind.Auto;
        }
        else if (low == "studiomdl")
        {
            options.PreferredCompiler = CompilerKind.StudioMdl;
        }
        else if (low == "nekomdl")
        {
            options.PreferredCompiler = CompilerKind.NekoMdl;
        }
        else
        {
            options.CustomCompilerPath = raw;
        }
    }

    private static void ApplyPartList(ConvertOptions options, string commaList, PartExportMode mode)
    {
        foreach (string item in commaList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            options.PartModes[item] = mode;
        }
    }

    private static float ParseFloat(string raw, string flag)
    {
        if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
            throw new ArgumentException($"Invalid numeric value '{raw}' for option '{flag}'.");
        return val;
    }

    private static bool IsHelpFlag(string arg) =>
        arg is "-h" or "--help" or "help" or "/?";

    private static void PrintUsage()
    {
        Console.WriteLine("Manikin CLI");
        Console.WriteLine("Usage:");
        Console.WriteLine("  manikin env [--l4d2-root <dir>] [--nekomdl <path>]");
        Console.WriteLine("  manikin inspect <input-avatar> [--entry <id|index|name>]");
        Console.WriteLine("  manikin convert <input-avatar> --survivor <name|all> --out <output.vpk|output-dir> [options]");
        Console.WriteLine();
        Console.WriteLine("Run 'manikin convert --help' for full conversion options.");
    }

    private static void PrintConvertUsage()
    {
        Console.WriteLine("Usage: manikin convert <input> --survivor <zoey|nick|rochelle|coach|ellis|bill|francis|louis|all> --out <output.vpk|output-dir> [options]");
        Console.WriteLine("Options:");
        Console.WriteLine("  --output <path>                           Alias for --out (directory or <prefix>.vpk when --survivor all)");
        Console.WriteLine("  --entry, -e <id|index|name>               Select specific Avatar inside a Unity project directory");
        Console.WriteLine("  --compiler <auto|studiomdl|nekomdl|path>  MDL compiler selection");
        Console.WriteLine("  --l4n-parts <part1,part2>                 Export parts as L4N toggleable $BodyGroup with blank");
        Console.WriteLine("  --hide-parts <part1,part2>                Exclude parts completely from export");
        Console.WriteLine("  --height-offset <inches>                  Manual vertical ground offset in Source inches");
        Console.WriteLine("  --height-scale <factor>                   Height scale multiplier (default 1.0)");
        Console.WriteLine("  --uniform-median-height                   Uniformly align all 8 survivors to L4D2 median head height (64.60 in)");
        Console.WriteLine("  --arm-adduction <deg>                     Extra A-Pose arm fold angle in degrees");
        Console.WriteLine("  --jiggle-cone <deg>                       Jigglebone max cone angle in degrees (0 disables)");
        Console.WriteLine("  --l4d2-root <dir>                         Override Left 4 Dead 2 install directory");
        Console.WriteLine("  --nekomdl <path>                          Override nekomdl.exe path");
        Console.WriteLine("  --title <text>                            Addon title in addoninfo.txt");
        Console.WriteLine("  --author <text>                           Addon author in addoninfo.txt");
        Console.WriteLine("  --namespace <id>                          Material namespace under models/survivors/manikin/");
        Console.WriteLine("  --portrait <image-path>                   Custom VGUI portrait image");
        Console.WriteLine("  --max-tex <size>                          Max power-of-two texture dimension (default 1024)");
        Console.WriteLine("  --no-v-arms                               Skip first-person arms generation");
        Console.WriteLine("  --no-compress                             Store uncompressed BGRA8888 VTF textures");
        Console.WriteLine("  --keep-work                               Preserve temporary working directory");
        Console.WriteLine("  --work-dir <dir>                          Use explicit working directory");
    }
}
