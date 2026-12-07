using System.Diagnostics;
using System.Text;

namespace Manikin.Core.Compiler;

public sealed class ModelCompileResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string CompilerPath { get; init; } = string.Empty;
    public string QcPath { get; init; } = string.Empty;
    public string SandboxGameDir { get; init; } = string.Empty;
    public string Log { get; init; } = string.Empty;
    public List<string> CompiledFiles { get; } = [];
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Isolated Source Engine MDL compiler runner for studiomdl.exe and nekomdl.exe.
/// Generates a temporary sandbox gameinfo.txt so compiled outputs never touch the real Left 4 Dead 2 directory.
/// </summary>
public static class ModelCompiler
{
    public static readonly string[] ExpectedModelExtensions = [".mdl", ".vvd", ".dx90.vtx", ".phy"];

    /// <summary>
    /// Builds a sandbox gameinfo.txt placing the temporary sandbox directory first in SearchPaths
    /// while mounting the real Left 4 Dead 2 game and DLC directories read-only behind it.
    /// </summary>
    public static string BuildSandboxGameInfo(string sandboxGameDir, string l4d2RootPath, bool verifyDirectoriesExist = true)
    {
        string normalizedRoot = l4d2RootPath.Trim().TrimEnd('/', '\\');
        string[] subDirs =
        [
            "update",
            "left4dead2_dlc3",
            "left4dead2_dlc2",
            "left4dead2_dlc1",
            "left4dead2",
            "hl2"
        ];

        var sb = new StringBuilder(1024);
        sb.AppendLine("\"GameInfo\"");
        sb.AppendLine("{");
        sb.AppendLine("    game        \"Manikin Sandbox\"");
        sb.AppendLine("    FileSystem");
        sb.AppendLine("    {");
        sb.AppendLine("        SteamAppId  550");
        sb.AppendLine("        SearchPaths");
        sb.AppendLine("        {");
        sb.AppendLine("            Game                |gameinfo_path|.");

        foreach (string sub in subDirs)
        {
            string full = CombineForGameInfo(normalizedRoot, sub);
            if (!verifyDirectoriesExist || Directory.Exists(full))
            {
                sb.AppendLine($"            Game                \"{full}\"");
            }
        }

        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    public static string PrepareSandboxDirectory(string sandboxGameDir, string l4d2RootPath, IEnumerable<string> relativeModelPaths)
    {
        Directory.CreateDirectory(sandboxGameDir);
        string modelsRoot = Path.Combine(sandboxGameDir, "models");
        Directory.CreateDirectory(modelsRoot);

        foreach (string relModel in relativeModelPaths)
        {
            string norm = relModel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string? dir = Path.GetDirectoryName(Path.Combine(modelsRoot, norm));
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
        }

        string gameInfoPath = Path.Combine(sandboxGameDir, "gameinfo.txt");
        string content = BuildSandboxGameInfo(sandboxGameDir, l4d2RootPath, verifyDirectoriesExist: true);
        File.WriteAllText(gameInfoPath, content, new UTF8Encoding(false));
        return gameInfoPath;
    }

    public static ModelCompileResult CompileQc(
        string compilerExePath,
        string qcPath,
        string sandboxGameDir,
        string expectedRelativeModelPath,
        bool requirePhysicsFile,
        int timeoutMs = 180_000,
        CancellationToken cancellationToken = default,
        bool requireMeshFiles = true)
    {
        if (!File.Exists(compilerExePath))
        {
            return new ModelCompileResult
            {
                Success = false,
                ExitCode = -1,
                CompilerPath = compilerExePath,
                QcPath = qcPath,
                SandboxGameDir = sandboxGameDir,
                ErrorMessage = $"Compiler executable not found: {compilerExePath}"
            };
        }

        if (!File.Exists(qcPath))
        {
            return new ModelCompileResult
            {
                Success = false,
                ExitCode = -1,
                CompilerPath = compilerExePath,
                QcPath = qcPath,
                SandboxGameDir = sandboxGameDir,
                ErrorMessage = $"QC file not found: {qcPath}"
            };
        }

        string fullSandbox = Path.GetFullPath(sandboxGameDir);
        string fullQc = Path.GetFullPath(qcPath);
        string fullCompiler = Path.GetFullPath(compilerExePath);

        // Ensure output directory inside sandbox exists
        string normalizedModelRel = expectedRelativeModelPath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        string expectedMdlFull = Path.Combine(fullSandbox, "models", normalizedModelRel);
        string? expectedMdlDir = Path.GetDirectoryName(expectedMdlFull);
        if (!string.IsNullOrWhiteSpace(expectedMdlDir))
            Directory.CreateDirectory(expectedMdlDir);

        var psi = new ProcessStartInfo
        {
            FileName = fullCompiler,
            Arguments = $"-game \"{fullSandbox}\" -nop4 -verbose \"{fullQc}\"",
            WorkingDirectory = Path.GetDirectoryName(fullQc) ?? fullSandbox,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var logBuilder = new StringBuilder(4096);
        int exitCode = -1;
        bool timedOut = false;

        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (logBuilder) logBuilder.AppendLine(e.Data);
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (logBuilder) logBuilder.AppendLine(e.Data);
                }
            };

            if (!proc.Start())
            {
                return new ModelCompileResult
                {
                    Success = false,
                    ExitCode = -1,
                    CompilerPath = fullCompiler,
                    QcPath = fullQc,
                    SandboxGameDir = fullSandbox,
                    ErrorMessage = $"Failed to start compiler process: {fullCompiler}"
                };
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var reg = cancellationToken.Register(() =>
            {
                try
                {
                    if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore process kill race
                }
            });

            if (!proc.WaitForExit(timeoutMs))
            {
                timedOut = true;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            else
            {
                proc.WaitForExit();
                exitCode = proc.ExitCode;
            }
        }
        catch (Exception ex)
        {
            return new ModelCompileResult
            {
                Success = false,
                ExitCode = -1,
                CompilerPath = fullCompiler,
                QcPath = fullQc,
                SandboxGameDir = fullSandbox,
                Log = logBuilder.ToString(),
                ErrorMessage = $"Compiler invocation failed: {ex.Message}"
            };
        }

        string log = logBuilder.ToString();
        if (timedOut)
        {
            return new ModelCompileResult
            {
                Success = false,
                ExitCode = -1,
                CompilerPath = fullCompiler,
                QcPath = fullQc,
                SandboxGameDir = fullSandbox,
                Log = log,
                ErrorMessage = $"Compiler timed out after {timeoutMs / 1000}s."
            };
        }

        // Collect generated compiled model files inside sandbox
        string baseWithoutExt = expectedMdlFull.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
            ? expectedMdlFull[..^4]
            : expectedMdlFull;

        var compiledFiles = new List<string>();
        foreach (string ext in ExpectedModelExtensions)
        {
            string candidate = baseWithoutExt + ext;
            if (File.Exists(candidate))
                compiledFiles.Add(candidate);
        }

        // Also capture any extra .vtx variants if produced (e.g. .dx80.vtx, .sw.vtx)
        string? dirPath = Path.GetDirectoryName(baseWithoutExt);
        string baseName = Path.GetFileName(baseWithoutExt);
        if (!string.IsNullOrWhiteSpace(dirPath) && Directory.Exists(dirPath))
        {
            foreach (string extra in Directory.EnumerateFiles(dirPath, baseName + ".*"))
            {
                if (!compiledFiles.Contains(extra, StringComparer.OrdinalIgnoreCase))
                    compiledFiles.Add(extra);
            }
        }

        bool hasMdl = File.Exists(baseWithoutExt + ".mdl");
        bool hasVvd = File.Exists(baseWithoutExt + ".vvd");
        bool hasDx90 = File.Exists(baseWithoutExt + ".dx90.vtx");
        bool hasPhy = File.Exists(baseWithoutExt + ".phy");

        bool hasFatalLogError = log.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) &&
                                (!hasMdl || (requireMeshFiles && (!hasVvd || !hasDx90)));

        bool ok = exitCode == 0 && hasMdl && (!requireMeshFiles || (hasVvd && hasDx90)) && (!requirePhysicsFile || hasPhy) && !hasFatalLogError;
        string? errMsg = null;
        if (!ok)
        {
            var missing = new List<string>();
            if (!hasMdl) missing.Add(".mdl");
            if (!hasVvd) missing.Add(".vvd");
            if (!hasDx90) missing.Add(".dx90.vtx");
            if (requirePhysicsFile && !hasPhy) missing.Add(".phy");
            string missingDesc = missing.Count > 0 ? $" Missing outputs: {string.Join(", ", missing)}." : string.Empty;
            string logExcerpt = ExtractCompilerErrorSummary(log);
            string detailDesc = string.IsNullOrEmpty(logExcerpt) ? string.Empty : $" Compiler log: {logExcerpt}";
            errMsg = $"Compiler exited with code {exitCode}.{missingDesc}{detailDesc}";
        }

        var result = new ModelCompileResult
        {
            Success = ok,
            ExitCode = exitCode,
            CompilerPath = fullCompiler,
            QcPath = fullQc,
            SandboxGameDir = fullSandbox,
            Log = log,
            ErrorMessage = errMsg
        };
        result.CompiledFiles.AddRange(compiledFiles);
        return result;
    }

    internal static string ExtractCompilerErrorSummary(string? log)
    {
        if (string.IsNullOrWhiteSpace(log))
            return string.Empty;

        string[] lines = log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return string.Empty;

        var errorLines = new List<string>();
        foreach (string line in lines)
        {
            if (line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                errorLines.Add(line);
                if (errorLines.Count >= 4)
                    break;
            }
        }

        if (errorLines.Count > 0)
            return string.Join(" | ", errorLines);

        int tailStart = Math.Max(0, lines.Length - 8);
        return string.Join(" | ", lines[tailStart..]);
    }

    private static string CombineForGameInfo(string root, string subDir)
    {
        if (root.Contains('\\'))
            return $"{root.TrimEnd('\\')}\\{subDir}";
        return Path.Combine(root, subDir);
    }
}
