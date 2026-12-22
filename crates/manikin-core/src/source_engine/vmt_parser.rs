//! Case-insensitive Valve KeyValues parser for Source Engine `.vmt` material files.
//!
//! Strips `//` line comments and `/* ... */` block comments, handles quoted strings,
//! unquoted `[r g b]` and `{r g b}` color literals, `Patch` shader `"insert"` / `"replace"`
//! sub-blocks and `$include`/`include` directives, and extracts core rendering parameters.

use std::collections::HashMap;

use glam::Vec3;

/// Parsed Source Engine Valve Material Type (`.vmt`) properties.
#[derive(Debug, Clone, PartialEq)]
pub struct SourceVmtMaterial {
    pub shader: String,
    pub base_texture: Option<String>,
    pub lightwarp_texture: Option<String>,
    pub bump_map: Option<String>,
    pub include: Option<String>,
    pub color2: Vec3,
    pub alpha: f32,
    pub alpha_test: bool,
    pub alpha_test_reference: f32,
    pub translucent: bool,
    pub no_cull: bool,
    pub additive: bool,
    pub self_illum: bool,
    /// Lowercased parameter key -> raw value string (case-insensitive lookup via [`Self::raw_param`]).
    pub raw_parameters: HashMap<String, String>,
}

impl Default for SourceVmtMaterial {
    fn default() -> Self {
        Self {
            shader: "VertexLitGeneric".to_owned(),
            base_texture: None,
            lightwarp_texture: None,
            bump_map: None,
            include: None,
            color2: Vec3::ONE,
            alpha: 1.0,
            alpha_test: false,
            alpha_test_reference: 0.5,
            translucent: false,
            no_cull: false,
            additive: false,
            self_illum: false,
            raw_parameters: HashMap::new(),
        }
    }
}

impl SourceVmtMaterial {
    /// Case-insensitive lookup in `raw_parameters`.
    pub fn raw_param(&self, key: &str) -> Option<&str> {
        self.raw_parameters
            .get(&key.to_ascii_lowercase())
            .map(String::as_str)
    }
}

/// Case-insensitive Valve KeyValues parser for `.vmt` material files.
pub struct SourceVmtParser;

impl SourceVmtParser {
    /// Parses a `.vmt` KeyValues string into [`SourceVmtMaterial`].
    pub fn parse(vmt_text: &str) -> SourceVmtMaterial {
        let trimmed = vmt_text.trim_start_matches('\u{FEFF}');
        if trimmed.trim().is_empty() {
            return SourceVmtMaterial::default();
        }

        let tokens = tokenize(trimmed);
        if tokens.is_empty() {
            return SourceVmtMaterial::default();
        }

        let mut shader = "VertexLitGeneric".to_owned();
        let mut idx = 0usize;

        // First token before '{' is shader name
        if tokens[0] != "{" {
            shader = tokens[0].clone();
            idx = 1;
        }

        // Advance to opening brace if present
        while idx < tokens.len() && tokens[idx] != "{" {
            idx += 1;
        }
        if idx < tokens.len() && tokens[idx] == "{" {
            idx += 1;
        }

        let mut parameters: HashMap<String, String> = HashMap::new();
        let mut depth: i32 = 1;

        while idx < tokens.len() && depth > 0 {
            let tok = &tokens[idx];
            idx += 1;

            if tok == "}" {
                depth -= 1;
                continue;
            }
            if tok == "{" {
                depth += 1;
                continue;
            }

            if idx >= tokens.len() {
                break;
            }

            if tokens[idx] == "{" {
                // For Valve "Patch" VMTs, extract parameters inside "insert" / "replace" blocks;
                // skip other nested sub-blocks (e.g. Proxies { ... }).
                let extract_patch_block = depth == 1
                    && shader.eq_ignore_ascii_case("Patch")
                    && (tok.eq_ignore_ascii_case("insert") || tok.eq_ignore_ascii_case("replace"));
                idx += 1;
                let mut sub_depth: i32 = 1;
                while idx < tokens.len() && sub_depth > 0 {
                    let sub_tok = &tokens[idx];
                    idx += 1;
                    if sub_tok == "{" {
                        sub_depth += 1;
                        continue;
                    }
                    if sub_tok == "}" {
                        sub_depth -= 1;
                        continue;
                    }
                    if extract_patch_block
                        && sub_depth == 1
                        && idx < tokens.len()
                        && tokens[idx] != "{"
                        && tokens[idx] != "}"
                    {
                        let sub_val = tokens[idx].clone();
                        idx += 1;
                        parameters.insert(sub_tok.to_ascii_lowercase(), sub_val);
                    }
                }
                continue;
            }

            let val = tokens[idx].clone();
            idx += 1;
            if depth == 1 {
                parameters.entry(tok.to_ascii_lowercase()).or_insert(val);
            }
        }

        let base_texture = normalize_texture_path(get_param(&parameters, "$basetexture"));
        let lightwarp_texture =
            normalize_texture_path(get_param(&parameters, "$lightwarptexture"));
        let bump_map = normalize_texture_path(get_param(&parameters, "$bumpmap"));
        let include = normalize_vmt_path(
            get_param(&parameters, "include").or_else(|| get_param(&parameters, "$include")),
        );
        let color2 = parse_color_vector(
            get_param(&parameters, "$color2").or_else(|| get_param(&parameters, "$color")),
        );
        let alpha = parse_float(get_param(&parameters, "$alpha"), 1.0);
        let alpha_test = parse_bool(get_param(&parameters, "$alphatest"));
        let alpha_test_reference =
            parse_float(get_param(&parameters, "$alphatestreference"), 0.5).clamp(0.0, 1.0);
        let translucent = parse_bool(get_param(&parameters, "$translucent"));
        let no_cull = parse_bool(get_param(&parameters, "$nocull"));
        let additive = parse_bool(get_param(&parameters, "$additive"));
        let self_illum = parse_bool(get_param(&parameters, "$selfillum"));

        SourceVmtMaterial {
            shader,
            base_texture,
            lightwarp_texture,
            bump_map,
            include,
            color2,
            alpha,
            alpha_test,
            alpha_test_reference,
            translucent,
            no_cull,
            additive,
            self_illum,
            raw_parameters: parameters,
        }
    }

    /// Parses UTF-8 (or lossy UTF-8) `.vmt` file bytes into [`SourceVmtMaterial`].
    pub fn parse_bytes(vmt_bytes: &[u8]) -> SourceVmtMaterial {
        let text = String::from_utf8_lossy(vmt_bytes);
        Self::parse(&text)
    }
}

fn get_param<'a>(map: &'a HashMap<String, String>, key: &str) -> Option<&'a str> {
    map.get(key).map(String::as_str)
}

fn normalize_texture_path(raw: Option<&str>) -> Option<String> {
    let raw = raw?.trim();
    if raw.is_empty() {
        return None;
    }
    let mut s = raw.replace('\\', "/");
    while s.starts_with('/') {
        s.remove(0);
    }
    if s.len() >= 10 && s[..10].eq_ignore_ascii_case("materials/") {
        s = s[10..].to_owned();
    }
    if s.len() >= 4 && s[s.len() - 4..].eq_ignore_ascii_case(".vtf") {
        s.truncate(s.len() - 4);
    }
    if s.is_empty() {
        None
    } else {
        Some(s)
    }
}

fn normalize_vmt_path(raw: Option<&str>) -> Option<String> {
    let raw = raw?.trim();
    if raw.is_empty() {
        return None;
    }
    let mut s = raw.replace('\\', "/");
    while s.starts_with('/') {
        s.remove(0);
    }
    if s.is_empty() {
        None
    } else {
        Some(s)
    }
}

fn parse_bool(raw: Option<&str>) -> bool {
    let Some(s) = raw.map(str::trim) else {
        return false;
    };
    if s.is_empty() {
        return false;
    }
    if s == "1" || s.eq_ignore_ascii_case("true") {
        return true;
    }
    if let Ok(f) = s.parse::<f32>() {
        return f.is_finite() && f.abs() > 1e-4;
    }
    false
}

fn parse_float(raw: Option<&str>, default_value: f32) -> f32 {
    let Some(s) = raw.map(str::trim) else {
        return default_value;
    };
    match s.parse::<f32>() {
        Ok(f) if f.is_finite() => f,
        _ => default_value,
    }
}

fn parse_color_vector(raw: Option<&str>) -> Vec3 {
    let Some(raw) = raw else {
        return Vec3::ONE;
    };
    let s = raw.trim();
    if s.is_empty() {
        return Vec3::ONE;
    }

    let is_byte_range = s.starts_with('{') && s.ends_with('}');
    let inner = s.trim_matches(|c: char| matches!(c, '[' | ']' | '{' | '}' | ' ' | '\t'));
    let mut parts = inner.split_whitespace();
    let (Some(p0), Some(p1), Some(p2)) = (parts.next(), parts.next(), parts.next()) else {
        return Vec3::ONE;
    };

    let (Ok(mut r), Ok(mut g), Ok(mut b)) = (p0.parse::<f32>(), p1.parse::<f32>(), p2.parse::<f32>())
    else {
        return Vec3::ONE;
    };

    if is_byte_range || r > 1.5 || g > 1.5 || b > 1.5 {
        r /= 255.0;
        g /= 255.0;
        b /= 255.0;
    }

    Vec3::new(
        if r.is_finite() { r.clamp(0.0, 4.0) } else { 1.0 },
        if g.is_finite() { g.clamp(0.0, 4.0) } else { 1.0 },
        if b.is_finite() { b.clamp(0.0, 4.0) } else { 1.0 },
    )
}

fn tokenize(text: &str) -> Vec<String> {
    let chars: Vec<char> = text.chars().collect();
    let n = chars.len();
    let mut tokens = Vec::with_capacity(64);
    let mut i = 0usize;

    while i < n {
        let c = chars[i];

        // Skip whitespace
        if c.is_whitespace() {
            i += 1;
            continue;
        }

        // Line comment //
        if c == '/' && i + 1 < n && chars[i + 1] == '/' {
            i += 2;
            while i < n && chars[i] != '\n' && chars[i] != '\r' {
                i += 1;
            }
            continue;
        }

        // Block comment /* ... */
        if c == '/' && i + 1 < n && chars[i + 1] == '*' {
            i += 2;
            while i + 1 < n && !(chars[i] == '*' && chars[i + 1] == '/') {
                i += 1;
            }
            i = (i + 2).min(n);
            continue;
        }

        // Braces as standalone tokens (unless unquoted {r g b} color vector)
        if c == '{' || c == '}' {
            if c == '{' {
                if let Some((vec_tok, next_idx)) = try_read_unquoted_vector(&chars, i, '}') {
                    tokens.push(vec_tok);
                    i = next_idx;
                    continue;
                }
            }
            tokens.push(c.to_string());
            i += 1;
            continue;
        }

        // Unquoted [r g b] vector literal
        if c == '[' {
            let start = i;
            i += 1;
            while i < n && chars[i] != ']' && chars[i] != '\n' && chars[i] != '\r' {
                i += 1;
            }
            if i < n && chars[i] == ']' {
                i += 1;
            }
            tokens.push(chars[start..i].iter().collect());
            continue;
        }

        // Quoted string
        if c == '"' {
            i += 1;
            let mut s = String::new();
            while i < n && chars[i] != '"' {
                if chars[i] == '\\' && i + 1 < n && (chars[i + 1] == '"' || chars[i + 1] == '\\') {
                    s.push(chars[i + 1]);
                    i += 2;
                } else {
                    s.push(chars[i]);
                    i += 1;
                }
            }
            if i < n && chars[i] == '"' {
                i += 1;
            }
            tokens.push(s);
            continue;
        }

        // Bare token
        let start = i;
        while i < n
            && !chars[i].is_whitespace()
            && chars[i] != '{'
            && chars[i] != '}'
            && chars[i] != '"'
        {
            if chars[i] == '/' && i + 1 < n && (chars[i + 1] == '/' || chars[i + 1] == '*') {
                break;
            }
            i += 1;
        }
        if i > start {
            tokens.push(chars[start..i].iter().collect());
        }
    }

    tokens
}

fn try_read_unquoted_vector(
    chars: &[char],
    start_idx: usize,
    close_char: char,
) -> Option<(String, usize)> {
    let mut i = start_idx + 1;
    let n = chars.len();
    let mut has_digit = false;

    while i < n && chars[i] != close_char {
        let ch = chars[i];
        if ch == '\n' || ch == '\r' || ch == '{' || ch == '"' {
            return None;
        }
        if ch.is_ascii_digit() {
            has_digit = true;
        } else if !ch.is_whitespace() && ch != '.' && ch != '-' && ch != '+' {
            return None;
        }
        i += 1;
    }

    if i < n && chars[i] == close_char && has_digit {
        let tok: String = chars[start_idx..=i].iter().collect();
        Some((tok, i + 1))
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_vertexlitgeneric_with_comments_quotes_and_proxies() {
        let vmt = r#"
        // Anime survivor body material
        "VertexLitGeneric"
        {
            "$basetexture" "materials\models\survivors\zoey\body.vtf" // trailing comment
            "$lightwarptexture" "models/survivors/zoey/lightwarp_anime"
            "$bumpmap" "/models/survivors/zoey/flat_normal.vtf"
            /* block comment
               "$alphatest" "1"
            */
            "$color2" "[0.94 0.90 0.88]"
            "$alpha" "0.85"
            "$alphatest" "1"
            "$alphatestreference" "0.35"
            "$nocull" "1"
            "$selfillum" "0"
            "Proxies"
            {
                "AnimatedTexture"
                {
                    "$basetexture" "should/not/overwrite"
                }
            }
        }
        "#;

        let m = SourceVmtParser::parse(vmt);
        assert_eq!(m.shader, "VertexLitGeneric");
        assert_eq!(m.base_texture.as_deref(), Some("models/survivors/zoey/body"));
        assert_eq!(
            m.lightwarp_texture.as_deref(),
            Some("models/survivors/zoey/lightwarp_anime")
        );
        assert_eq!(
            m.bump_map.as_deref(),
            Some("models/survivors/zoey/flat_normal")
        );
        assert!((m.color2.x - 0.94).abs() < 1e-4);
        assert!((m.color2.y - 0.90).abs() < 1e-4);
        assert!((m.color2.z - 0.88).abs() < 1e-4);
        assert!((m.alpha - 0.85).abs() < 1e-4);
        assert!(m.alpha_test);
        assert!((m.alpha_test_reference - 0.35).abs() < 1e-4);
        assert!(m.no_cull);
        assert!(!m.translucent);
        assert!(!m.additive);
        assert!(!m.self_illum);
    }

    #[test]
    fn parses_patch_vmt_insert_replace_include_and_byte_color() {
        let vmt = r#"
        Patch
        {
            include "materials/models/survivors/base.vmt"
            insert
            {
                $basetexture models/custom/hair
                $translucent 1
                $additive true
            }
            replace
            {
                $color {255 128 0}
            }
        }
        "#;

        let m = SourceVmtParser::parse(vmt);
        assert_eq!(m.shader, "Patch");
        assert_eq!(
            m.include.as_deref(),
            Some("materials/models/survivors/base.vmt")
        );
        assert_eq!(m.base_texture.as_deref(), Some("models/custom/hair"));
        assert!(m.translucent);
        assert!(m.additive);
        assert!((m.color2.x - 1.0).abs() < 1e-3);
        assert!((m.color2.y - 128.0 / 255.0).abs() < 1e-3);
        assert!(m.color2.z.abs() < 1e-3);
    }

    #[test]
    fn handles_empty_and_bom_and_unclosed_gracefully() {
        let empty = SourceVmtParser::parse("");
        assert_eq!(empty.shader, "VertexLitGeneric");
        assert_eq!(empty.color2, Vec3::ONE);
        assert_eq!(empty.alpha_test_reference, 0.5);

        let bom = b"\xEF\xBB\xBFUnlitGeneric { $basetexture \"foo/bar\" $color [200 100 50]";
        let parsed = SourceVmtParser::parse_bytes(bom);
        assert_eq!(parsed.shader, "UnlitGeneric");
        assert_eq!(parsed.base_texture.as_deref(), Some("foo/bar"));
        assert!((parsed.color2.x - 200.0 / 255.0).abs() < 1e-3);
    }
}
