using System.Globalization;
using System.Numerics;
using System.Text;

namespace Manikin.Core.SourceEngine;

/// <summary>
/// Parsed Source Engine Valve Material Type (.vmt) properties.
/// </summary>
public sealed class SourceVmtMaterial
{
    public string Shader { get; init; } = "VertexLitGeneric";
    public string? BaseTexture { get; init; }
    public string? LightwarpTexture { get; init; }
    public string? BumpMap { get; init; }
    public Vector3 Color2 { get; init; } = Vector3.One;
    public float Alpha { get; init; } = 1.0f;
    public bool AlphaTest { get; init; }
    public float AlphaTestReference { get; init; } = 0.5f;
    public bool Translucent { get; init; }
    public bool NoCull { get; init; }
    public bool Additive { get; init; }
    public bool SelfIllum { get; init; }
    public IReadOnlyDictionary<string, string> RawParameters { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Case-insensitive Valve KeyValues parser for .vmt material files.
/// Strips // and /* */ comments and extracts core rendering parameters.
/// </summary>
public static class SourceVmtParser
{
    public static SourceVmtMaterial Parse(string vmtText)
    {
        if (string.IsNullOrWhiteSpace(vmtText))
            return new SourceVmtMaterial();

        var tokens = Tokenize(vmtText);
        if (tokens.Count == 0)
            return new SourceVmtMaterial();

        string shader = "VertexLitGeneric";
        int idx = 0;

        // First token before '{' is shader name
        if (tokens[0] != "{")
        {
            shader = tokens[0];
            idx = 1;
        }

        // Advance to opening brace if present
        while (idx < tokens.Count && tokens[idx] != "{")
            idx++;
        if (idx < tokens.Count && tokens[idx] == "{")
            idx++;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int depth = 1;

        while (idx < tokens.Count && depth > 0)
        {
            string tok = tokens[idx++];
            if (tok == "}")
            {
                depth--;
                continue;
            }
            if (tok == "{")
            {
                depth++;
                continue;
            }

            if (idx >= tokens.Count)
                break;

            if (tokens[idx] == "{")
            {
                // For Valve "Patch" VMTs, extract parameters inside "insert" / "replace" blocks;
                // skip other nested sub-blocks (e.g. Proxies { ... }).
                bool extractPatchBlock = depth == 1 &&
                    shader.Equals("Patch", StringComparison.OrdinalIgnoreCase) &&
                    (tok.Equals("insert", StringComparison.OrdinalIgnoreCase) ||
                     tok.Equals("replace", StringComparison.OrdinalIgnoreCase));
                idx++;
                int subDepth = 1;
                while (idx < tokens.Count && subDepth > 0)
                {
                    string subTok = tokens[idx++];
                    if (subTok == "{") { subDepth++; continue; }
                    if (subTok == "}") { subDepth--; continue; }
                    if (extractPatchBlock && subDepth == 1 && idx < tokens.Count && tokens[idx] != "{" && tokens[idx] != "}")
                    {
                        string subVal = tokens[idx++];
                        parameters[subTok] = subVal;
                    }
                }
                continue;
            }

            string val = tokens[idx++];
            if (depth == 1 && !parameters.ContainsKey(tok))
            {
                parameters[tok] = val;
            }
        }

        return new SourceVmtMaterial
        {
            Shader = shader,
            BaseTexture = NormalizeTexturePath(GetParam(parameters, "$basetexture")),
            LightwarpTexture = NormalizeTexturePath(GetParam(parameters, "$lightwarptexture")),
            BumpMap = NormalizeTexturePath(GetParam(parameters, "$bumpmap")),
            Color2 = ParseColorVector(GetParam(parameters, "$color2") ?? GetParam(parameters, "$color")),
            Alpha = ParseFloat(GetParam(parameters, "$alpha"), 1.0f),
            AlphaTest = ParseBool(GetParam(parameters, "$alphatest")),
            AlphaTestReference = Math.Clamp(ParseFloat(GetParam(parameters, "$alphatestreference"), 0.5f), 0f, 1f),
            Translucent = ParseBool(GetParam(parameters, "$translucent")),
            NoCull = ParseBool(GetParam(parameters, "$nocull")),
            Additive = ParseBool(GetParam(parameters, "$additive")),
            SelfIllum = ParseBool(GetParam(parameters, "$selfillum")),
            RawParameters = parameters
        };
    }

    public static SourceVmtMaterial ParseBytes(byte[] vmtBytes) =>
        Parse(Encoding.UTF8.GetString(vmtBytes));

    private static string? GetParam(Dictionary<string, string> dict, string key) =>
        dict.TryGetValue(key, out string? v) ? v : null;

    private static string? NormalizeTexturePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string s = raw.Trim().Replace('\\', '/').TrimStart('/');
        if (s.StartsWith("materials/", StringComparison.OrdinalIgnoreCase))
            s = s["materials/".Length..];
        if (s.EndsWith(".vtf", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.Length > 0 ? s : null;
    }

    private static bool ParseBool(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
            return MathF.Abs(f) > 1e-4f;
        return false;
    }

    private static float ParseFloat(string? raw, float defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        return float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && float.IsFinite(f)
            ? f
            : defaultValue;
    }

    private static Vector3 ParseColorVector(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Vector3.One;

        string s = raw.Trim();
        bool isByteRange = s.StartsWith('{') && s.EndsWith('}');
        s = s.Trim('[', ']', '{', '}', ' ');
        var parts = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return Vector3.One;

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
        {
            return Vector3.One;
        }

        if (isByteRange || r > 1.5f || g > 1.5f || b > 1.5f)
        {
            r /= 255f;
            g /= 255f;
            b /= 255f;
        }

        return new Vector3(
            float.IsFinite(r) ? Math.Clamp(r, 0f, 4f) : 1f,
            float.IsFinite(g) ? Math.Clamp(g, 0f, 4f) : 1f,
            float.IsFinite(b) ? Math.Clamp(b, 0f, 4f) : 1f);
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>(64);
        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            char c = text[i];

            // Skip whitespace
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment //
            if (c == '/' && i + 1 < n && text[i + 1] == '/')
            {
                i += 2;
                while (i < n && text[i] != '\n' && text[i] != '\r') i++;
                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = Math.Min(n, i + 2);
                continue;
            }

            // Braces as standalone tokens (unless part of {r g b} color vector — handled when quoted or unquoted)
            if (c == '{' || c == '}')
            {
                // Detect unquoted {r g b} color literal (contains digits/spaces before closing '}', no newlines)
                if (c == '{' && TryReadUnquotedVector(text, i, '}', out string vecTok, out int nextIdx))
                {
                    tokens.Add(vecTok);
                    i = nextIdx;
                    continue;
                }

                tokens.Add(c.ToString());
                i++;
                continue;
            }

            // Unquoted [r g b] vector literal
            if (c == '[')
            {
                int start = i;
                i++;
                while (i < n && text[i] != ']' && text[i] != '\n' && text[i] != '\r') i++;
                if (i < n && text[i] == ']') i++;
                tokens.Add(text[start..i]);
                continue;
            }

            // Quoted string
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < n && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < n && (text[i + 1] == '"' || text[i + 1] == '\\'))
                    {
                        sb.Append(text[i + 1]);
                        i += 2;
                    }
                    else
                    {
                        sb.Append(text[i]);
                        i++;
                    }
                }
                if (i < n && text[i] == '"') i++;
                tokens.Add(sb.ToString());
                continue;
            }

            // Bare token
            int tokStart = i;
            while (i < n && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}' && text[i] != '"')
            {
                if (text[i] == '/' && i + 1 < n && (text[i + 1] == '/' || text[i + 1] == '*'))
                    break;
                i++;
            }
            if (i > tokStart)
                tokens.Add(text[tokStart..i]);
        }

        return tokens;
    }

    private static bool TryReadUnquotedVector(string text, int startIdx, char closeChar, out string token, out int nextIdx)
    {
        token = string.Empty;
        nextIdx = startIdx;
        int i = startIdx + 1;
        int n = text.Length;
        bool hasDigit = false;
        while (i < n && text[i] != closeChar)
        {
            char ch = text[i];
            if (ch == '\n' || ch == '\r' || ch == '{' || ch == '"')
                return false;
            if (char.IsDigit(ch))
                hasDigit = true;
            else if (!char.IsWhiteSpace(ch) && ch != '.' && ch != '-' && ch != '+')
                return false;
            i++;
        }
        if (i < n && text[i] == closeChar && hasDigit)
        {
            token = text[startIdx..(i + 1)];
            nextIdx = i + 1;
            return true;
        }
        return false;
    }
}
