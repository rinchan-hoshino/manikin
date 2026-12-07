using System.Text;
using System.Text.RegularExpressions;
using Manikin.Core.Importers;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Static regression guard for the embedded <c>UnityBridge/ManikinBakedExporter.cs</c>
/// Unity Editor script, which is compiled by Unity rather than by <c>dotnet build</c>.
/// Prevents CS0111 duplicate method definitions, unbalanced braces/parens, and
/// BridgeVersion drift from slipping past <c>dotnet test</c>.
/// </summary>
public sealed class UnityBridgeSyntaxRegressionTests
{
    private const string EmbeddedResourceName = "UnityBridge.ManikinBakedExporter.cs";

    private static string LoadEmbeddedBridgeSource()
    {
        var asm = typeof(UnityAutoBakeService).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedResourceName);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public void EmbeddedBridgeScript_HasMatchingBridgeVersion_AndBalancedDelimiters()
    {
        string source = LoadEmbeddedBridgeSource();
        Assert.False(string.IsNullOrWhiteSpace(source));

        var versionMatch = Regex.Match(source, @"public\s+const\s+int\s+BridgeVersion\s*=\s*(\d+)\s*;");
        Assert.True(versionMatch.Success, "BridgeVersion constant not found in embedded ManikinBakedExporter.cs.");
        int bridgeVersion = int.Parse(versionMatch.Groups[1].Value);
        Assert.Equal(UnityAutoBakeService.ExpectedBridgeVersion, bridgeVersion);

        string stripped = StripCommentsAndStrings(source);
        AssertBalancedDelimiters(stripped);
    }

    [Fact]
    public void EmbeddedBridgeScript_HasNoDuplicateMethodSignatures_PreventingCs0111()
    {
        string source = LoadEmbeddedBridgeSource();
        string stripped = StripCommentsAndStrings(source);

        var duplicates = FindDuplicateMethodSignatures(stripped);
        Assert.True(
            duplicates.Count == 0,
            "Duplicate method signatures detected in UnityBridge/ManikinBakedExporter.cs (would fail Unity with CS0111):\n" +
            string.Join("\n", duplicates));
    }

    [Fact]
    public void DuplicateMethodDetector_CatchesInjectedCs0111()
    {
        const string sample = """
            namespace Demo {
                public static class Foo {
                    private static void Helper(int a, string b) { }
                    private static int Helper(int x, string y) { return 0; }
                }
            }
            """;

        var duplicates = FindDuplicateMethodSignatures(StripCommentsAndStrings(sample));
        Assert.Single(duplicates);
        Assert.Contains("Foo.Helper(int,string)", duplicates[0]);
    }

    /// <summary>
    /// Strips single-line comments, multi-line comments, char literals, normal strings,
    /// and verbatim strings while preserving newlines for diagnostics.
    /// </summary>
    private static string StripCommentsAndStrings(string code)
    {
        var sb = new StringBuilder(code.Length);
        int i = 0;
        int n = code.Length;
        while (i < n)
        {
            char c = code[i];
            char next = i + 1 < n ? code[i + 1] : '\0';

            // Line comment
            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && code[i] != '\n') i++;
                continue;
            }
            // Block comment
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(code[i] == '*' && code[i + 1] == '/'))
                {
                    if (code[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(n, i + 2);
                continue;
            }
            // Verbatim string @"..." or $@"..." / @$"..."
            if (c == '@' && next == '"')
            {
                sb.Append("\"\"");
                i += 2;
                while (i < n)
                {
                    if (code[i] == '"')
                    {
                        if (i + 1 < n && code[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    if (code[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }
            // Normal string literal
            if (c == '"')
            {
                sb.Append("\"\"");
                i++;
                while (i < n)
                {
                    if (code[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (code[i] == '"')
                    {
                        i++;
                        break;
                    }
                    if (code[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }
            // Char literal
            if (c == '\'')
            {
                sb.Append("''");
                i++;
                while (i < n)
                {
                    if (code[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (code[i] == '\'')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static void AssertBalancedDelimiters(string stripped)
    {
        var stack = new Stack<(char Ch, int Line)>();
        int line = 1;
        foreach (char c in stripped)
        {
            if (c == '\n')
            {
                line++;
                continue;
            }
            if (c is '{' or '(' or '[')
            {
                stack.Push((c, line));
            }
            else if (c is '}' or ')' or ']')
            {
                Assert.True(stack.Count > 0, $"Unmatched closing '{c}' at line {line}.");
                var (open, openLine) = stack.Pop();
                char expected = open switch { '{' => '}', '(' => ')', '[' => ']', _ => '\0' };
                Assert.True(
                    c == expected,
                    $"Mismatched delimiter '{c}' at line {line} for '{open}' opened at line {openLine}.");
            }
        }

        Assert.True(
            stack.Count == 0,
            stack.Count > 0
                ? $"Unclosed '{stack.Peek().Ch}' opened at line {stack.Peek().Line}."
                : string.Empty);
    }

    private static readonly Regex TypeDeclRegex = new(
        @"\b(?:class|struct|interface)\s+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex MethodDeclRegex = new(
        @"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|new|extern|unsafe|partial)\s+)+([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>]+>)?\s*\(([^;{}]*)\)\s*(?:where\b[^{;]*)?$",
        RegexOptions.Compiled);

    private static List<string> FindDuplicateMethodSignatures(string stripped)
    {
        var duplicates = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var typeStack = new Stack<(string Name, int BraceDepth)>();
        string[] lines = stripped.Split('\n');

        int braceDepth = 0;
        var headerBuf = new StringBuilder();
        int headerStartLine = 0;

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            string rawLine = lines[lineIdx];
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
                continue;

            int lineNum = lineIdx + 1;
            int currentTypeDepth = typeStack.Count > 0 ? typeStack.Peek().BraceDepth : -1;

            // Detect type declarations before updating brace depth on this line
            var typeMatch = TypeDeclRegex.Match(trimmed);
            bool hasOpenBrace = trimmed.Contains('{');

            if (typeMatch.Success && !trimmed.EndsWith(";", StringComparison.Ordinal))
            {
                int targetDepth = braceDepth + 1;
                typeStack.Push((typeMatch.Groups[1].Value, targetDepth));
                headerBuf.Clear();
            }
            else if (typeStack.Count > 0 && braceDepth == currentTypeDepth)
            {
                // Accumulate candidate method header at type member level
                if (trimmed.Length > 0 && !trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    if (headerBuf.Length == 0) headerStartLine = lineNum;
                    headerBuf.Append(' ').Append(trimmed);

                    int openBraceIdx = headerBuf.ToString().IndexOf('{');
                    int semiIdx = headerBuf.ToString().IndexOf(';');
                    int arrowIdx = headerBuf.ToString().IndexOf("=>", StringComparison.Ordinal);

                    if (openBraceIdx >= 0 || semiIdx >= 0 || arrowIdx >= 0)
                    {
                        string full = headerBuf.ToString();
                        int cut = full.Length;
                        if (openBraceIdx >= 0) cut = Math.Min(cut, openBraceIdx);
                        if (semiIdx >= 0) cut = Math.Min(cut, semiIdx);
                        if (arrowIdx >= 0) cut = Math.Min(cut, arrowIdx);
                        string candidate = full[..cut].Trim();
                        headerBuf.Clear();

                        var m = MethodDeclRegex.Match(candidate);
                        if (m.Success)
                        {
                            string methodName = m.Groups[2].Value;
                            string paramList = m.Groups[3].Value.Trim();
                            string normalizedParams = NormalizeParamTypes(paramList);
                            string owner = string.Join(".", typeStack.Reverse().Select(t => t.Name));
                            string key = $"{owner}.{methodName}({normalizedParams})";
                            if (seen.TryGetValue(key, out int prevLine))
                            {
                                duplicates.Add($"{key} (lines {prevLine} and {headerStartLine})");
                            }
                            else
                            {
                                seen[key] = headerStartLine;
                            }
                        }
                    }
                }
            }
            else
            {
                headerBuf.Clear();
            }

            foreach (char c in rawLine)
            {
                if (c == '{')
                {
                    braceDepth++;
                }
                else if (c == '}')
                {
                    if (typeStack.Count > 0 && braceDepth == typeStack.Peek().BraceDepth)
                    {
                        typeStack.Pop();
                    }
                    braceDepth--;
                }
            }
        }

        return duplicates;
    }

    private static string NormalizeParamTypes(string paramList)
    {
        if (string.IsNullOrWhiteSpace(paramList))
            return string.Empty;

        var types = new List<string>();
        int angle = 0;
        int paren = 0;
        int start = 0;
        for (int i = 0; i <= paramList.Length; i++)
        {
            char c = i < paramList.Length ? paramList[i] : ',';
            if (c == '<') angle++;
            else if (c == '>') angle--;
            else if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == ',' && angle == 0 && paren == 0)
            {
                string part = paramList[start..i].Trim();
                start = i + 1;
                if (part.Length == 0) continue;

                // Strip default value "= ..."
                int eq = part.IndexOf('=');
                if (eq >= 0) part = part[..eq].Trim();

                // Strip leading attributes like [Optional]
                part = Regex.Replace(part, @"^\[[^\]]+\]\s*", "");

                // Split off trailing parameter name (last identifier token)
                var tokens = Regex.Split(part, @"\s+").Where(t => t.Length > 0).ToList();
                if (tokens.Count >= 2)
                {
                    tokens.RemoveAt(tokens.Count - 1);
                }
                types.Add(string.Join(" ", tokens));
            }
        }

        return string.Join(",", types);
    }
}
