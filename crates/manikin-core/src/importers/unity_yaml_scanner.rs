//! Pure-Rust Unity YAML scanner that discovers VRChat scene avatars (`VRCAvatarDescriptor`)
//! across `.unity` scenes without launching Unity Editor.
//!
//! Internally parses `.prefab` assets to resolve nested `PrefabInstance` / Prefab Variant
//! hierarchies (including 64-bit XOR derived FileIDs) and `m_Name` / removal overrides placed
//! inside scenes.

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::{self, File};
use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};

use crate::importers::unity_auto_bake::{UnityAutoBakeService, UnityProjectAvatarInfo};

#[derive(Debug)]
struct PrefabQuickScan {
    asset_path: String,
    full_path: PathBuf,
    guid: String,
    direct_has_descriptor: bool,
    referenced_prefab_guids: HashSet<String>,
}

#[derive(Debug, Default)]
struct ParsedPrefabInstance {
    file_id: i64,
    source_prefab_guid: String,
    transform_parent_id: i64,
    name_overrides: HashMap<(i64, String), String>,
    removed_game_objects: HashSet<(i64, String)>,
    removed_components: HashSet<(i64, String)>,
}

#[derive(Debug, Clone)]
struct StrippedRef {
    local_file_id: i64,
    source_file_id: i64,
    source_guid: String,
    prefab_instance_id: i64,
}

#[derive(Debug)]
struct ParsedYamlFile {
    asset_path: String,
    asset_guid: String,
    local_game_objects: Vec<(i64, String)>,
    stripped_game_objects: Vec<StrippedRef>,
    local_transforms: Vec<(i64, (i64, i64, i32))>,
    stripped_transforms: Vec<StrippedRef>,
    direct_descriptors: Vec<(i64, i64)>,
    prefab_instances: Vec<ParsedPrefabInstance>,
    scene_roots: Vec<i64>,
}

#[derive(Debug, Clone)]
struct ResolvedNode {
    name: String,
    parent_index: i32,
    root_order: i32,
    has_avatar_descriptor: bool,
    removed: bool,
    game_object_aliases: Vec<(i64, String)>,
    transform_aliases: Vec<(i64, String)>,
    descriptor_component_aliases: Vec<(i64, String)>,
}

impl ResolvedNode {
    fn new(name: String) -> Self {
        Self {
            name,
            parent_index: -1,
            root_order: i32::MAX,
            has_avatar_descriptor: false,
            removed: false,
            game_object_aliases: Vec::new(),
            transform_aliases: Vec::new(),
            descriptor_component_aliases: Vec::new(),
        }
    }

    fn clone_with_offset(&self, parent_offset: usize) -> Self {
        Self {
            name: self.name.clone(),
            parent_index: if self.parent_index >= 0 {
                self.parent_index + parent_offset as i32
            } else {
                -1
            },
            root_order: self.root_order,
            has_avatar_descriptor: self.has_avatar_descriptor,
            removed: self.removed,
            game_object_aliases: self.game_object_aliases.clone(),
            transform_aliases: self.transform_aliases.clone(),
            descriptor_component_aliases: self.descriptor_component_aliases.clone(),
        }
    }
}

pub struct UnityYamlAvatarScanner;

impl UnityYamlAvatarScanner {
    pub const DEFAULT_VRC_AVATAR_DESCRIPTOR_FILE_ID: i64 = 542_108_242;
    pub const DEFAULT_VRC_AVATAR_DESCRIPTOR_GUID: &'static str =
        "67cc4cb7839cd3741b63733d5adf0442";

    /// Discovers all `VRCAvatarDescriptor`-bearing `.unity` scene avatars under `Assets/`
    /// in pure Rust without launching Unity Editor.
    pub fn discover_avatars(project_path: impl AsRef<Path>) -> Vec<UnityProjectAvatarInfo> {
        let Some(project_root) = UnityAutoBakeService::resolve_unity_project_root(project_path)
        else {
            return Vec::new();
        };

        let assets_dir = project_root.join("Assets");
        if !assets_dir.is_dir() {
            return Vec::new();
        }

        let descriptor_guid_lower = resolve_vrc_sdk3a_guid(&project_root).to_ascii_lowercase();
        let descriptor_file_id_token = Self::DEFAULT_VRC_AVATAR_DESCRIPTOR_FILE_ID.to_string();

        let mut prefab_files = Vec::new();
        let mut scene_files = Vec::new();
        enumerate_asset_files(&assets_dir, &mut prefab_files, &mut scene_files);

        // Pass 1: Quick scan all .prefab + .prefab.meta files to build GUID index & dependency graph
        let mut quick_scans: HashMap<String, PrefabQuickScan> = HashMap::new();
        for full_path in &prefab_files {
            let mut meta_os = full_path.as_os_str().to_os_string();
            meta_os.push(".meta");
            let meta_path = PathBuf::from(meta_os);
            let asset_path = to_unity_asset_path(&project_root, full_path);
            let guid = read_meta_guid(&meta_path)
                .unwrap_or_else(|| format!("path:{}", asset_path.to_ascii_lowercase()));

            if let Some(scan) = quick_scan_prefab(
                full_path,
                &asset_path,
                &guid,
                &descriptor_file_id_token,
                &descriptor_guid_lower,
            ) {
                quick_scans.insert(guid.to_ascii_lowercase(), scan);
            }
        }

        // Reverse BFS from prefabs directly containing VRCAvatarDescriptor -> transitive prefabs
        let mut reverse_deps: HashMap<String, Vec<String>> = HashMap::new();
        let mut relevant_guids: HashSet<String> = HashSet::new();
        let mut queue: VecDeque<String> = VecDeque::new();

        for (guid_key, scan) in &quick_scans {
            if scan.direct_has_descriptor && relevant_guids.insert(guid_key.clone()) {
                queue.push_back(guid_key.clone());
            }
            for ref_guid in &scan.referenced_prefab_guids {
                reverse_deps
                    .entry(ref_guid.to_ascii_lowercase())
                    .or_default()
                    .push(guid_key.clone());
            }
        }

        while let Some(cur) = queue.pop_front() {
            if let Some(parents) = reverse_deps.get(&cur) {
                for parent_guid in parents {
                    if relevant_guids.insert(parent_guid.clone()) {
                        queue.push_back(parent_guid.clone());
                    }
                }
            }
        }

        // Pass 2: Full YAML parse ONLY on relevant prefabs and non-ignored scenes
        let mut parsed_prefabs: HashMap<String, ParsedYamlFile> = HashMap::new();
        for guid in &relevant_guids {
            if let Some(scan) = quick_scans.get(guid) {
                if let Some(parsed) = parse_unity_yaml(
                    &scan.full_path,
                    &scan.asset_path,
                    &scan.guid,
                    &descriptor_file_id_token,
                    &descriptor_guid_lower,
                ) {
                    parsed_prefabs.insert(guid.clone(), parsed);
                }
            }
        }

        let mut non_ignored_scenes: Vec<(PathBuf, String)> = scene_files
            .into_iter()
            .map(|full| {
                let asset = to_unity_asset_path(&project_root, &full);
                (full, asset)
            })
            .filter(|(_, asset)| !Self::is_ignored_asset_path(asset))
            .collect();

        non_ignored_scenes.sort_by(|a, b| {
            let da = a.1.bytes().filter(|&c| c == b'/').count();
            let db = b.1.bytes().filter(|&c| c == b'/').count();
            da.cmp(&db)
                .then_with(|| a.1.to_ascii_lowercase().cmp(&b.1.to_ascii_lowercase()))
        });

        let mut parsed_scenes: HashMap<String, ParsedYamlFile> = HashMap::new();
        for (full_path, asset_path) in &non_ignored_scenes {
            let asset_guid = format!("scene:{asset_path}");
            if let Some(parsed) = parse_unity_yaml(
                full_path,
                asset_path,
                &asset_guid,
                &descriptor_file_id_token,
                &descriptor_guid_lower,
            ) {
                parsed_scenes.insert(asset_path.clone(), parsed);
            }
        }

        // Pass 3: Resolve prefab & scene node trees with memoization
        let mut resolver = PrefabResolver {
            parsed_prefabs: &parsed_prefabs,
            cache: HashMap::new(),
            stack: HashSet::new(),
        };

        let mut results: Vec<UnityProjectAvatarInfo> = Vec::new();
        let mut dedup: HashSet<String> = HashSet::new();

        for (_, asset_path) in &non_ignored_scenes {
            let Some(parsed) = parsed_scenes.get(asset_path) else {
                continue;
            };
            let nodes = resolver.resolve_yaml_file(parsed);
            for (i, node) in nodes.iter().enumerate() {
                if !node.has_avatar_descriptor || node.removed || is_ancestor_removed(&nodes, i) {
                    continue;
                }
                let hierarchy_path = build_hierarchy_path(&nodes, i);
                if hierarchy_path.trim().is_empty() {
                    continue;
                }
                let key = format!("Scene|{asset_path}|{hierarchy_path}").to_ascii_lowercase();
                if dedup.insert(key) {
                    let name = if node.name.trim().is_empty() {
                        Path::new(asset_path)
                            .file_stem()
                            .and_then(|s| s.to_str())
                            .unwrap_or("Avatar")
                            .to_owned()
                    } else {
                        node.name.clone()
                    };
                    results.push(UnityProjectAvatarInfo {
                        name,
                        source_type: "Scene".to_owned(),
                        asset_path: asset_path.clone(),
                        hierarchy_path,
                        is_active_scene: false,
                    });
                }
            }
        }

        UnityProjectAvatarInfo::sort_scene_avatars(results)
    }

    pub fn is_ignored_asset_path(asset_path: &str) -> bool {
        if asset_path.is_empty() {
            return true;
        }
        let lower = asset_path.to_ascii_lowercase();
        if !lower.starts_with("assets/") {
            return true;
        }
        lower.contains("/vrcsdk/")
            || lower.contains("/editor/")
            || lower.contains("/samples/")
            || lower.contains("/liltoon/")
            || lower.contains("/modular avatar/")
            || lower.contains("/nadena.dev.")
    }

    pub fn unescape_yaml_scalar(raw: &str) -> String {
        let bytes = raw.as_bytes();
        if bytes.len() < 2 {
            return raw.to_owned();
        }
        if bytes[0] == b'\'' && bytes[bytes.len() - 1] == b'\'' {
            return raw[1..raw.len() - 1].replace("''", "'");
        }
        if bytes[0] == b'"' && bytes[bytes.len() - 1] == b'"' {
            let inner = &raw[1..raw.len() - 1];
            let chars: Vec<char> = inner.chars().collect();
            let mut out = String::with_capacity(inner.len());
            let mut i = 0usize;
            while i < chars.len() {
                let c = chars[i];
                if c != '\\' || i + 1 >= chars.len() {
                    out.push(c);
                    i += 1;
                    continue;
                }
                i += 1;
                match chars[i] {
                    '"' => out.push('"'),
                    '\\' => out.push('\\'),
                    'n' => out.push('\n'),
                    'r' => out.push('\r'),
                    't' => out.push('\t'),
                    'u' if i + 4 < chars.len() => {
                        let hex: String = chars[i + 1..=i + 4].iter().collect();
                        if let Ok(code) = u32::from_str_radix(&hex, 16) {
                            if let Some(ch) = char::from_u32(code) {
                                out.push(ch);
                                i += 4;
                            } else {
                                out.push_str("\\u");
                            }
                        } else {
                            out.push_str("\\u");
                        }
                    }
                    'x' if i + 2 < chars.len() => {
                        let hex: String = chars[i + 1..=i + 2].iter().collect();
                        if let Ok(code) = u32::from_str_radix(&hex, 16) {
                            if let Some(ch) = char::from_u32(code) {
                                out.push(ch);
                                i += 2;
                            } else {
                                out.push_str("\\x");
                            }
                        } else {
                            out.push_str("\\x");
                        }
                    }
                    other => out.push(other),
                }
                i += 1;
            }
            return out;
        }
        raw.to_owned()
    }
}

struct PrefabResolver<'a> {
    parsed_prefabs: &'a HashMap<String, ParsedYamlFile>,
    cache: HashMap<String, Vec<ResolvedNode>>,
    stack: HashSet<String>,
}

impl<'a> PrefabResolver<'a> {
    fn resolve_prefab(&mut self, guid: &str) -> Vec<ResolvedNode> {
        let key = guid.to_ascii_lowercase();
        if let Some(cached) = self.cache.get(&key) {
            return cached.clone();
        }
        let Some(parsed) = self.parsed_prefabs.get(&key) else {
            return Vec::new();
        };
        if !self.stack.insert(key.clone()) {
            return Vec::new();
        }
        let resolved = self.resolve_yaml_file(parsed);
        self.stack.remove(&key);
        self.cache.insert(key, resolved.clone());
        resolved
    }

    fn resolve_yaml_file(&mut self, parsed: &ParsedYamlFile) -> Vec<ResolvedNode> {
        let mut nodes: Vec<ResolvedNode> = Vec::new();
        let mut local_go_to_node: HashMap<i64, usize> = HashMap::new();
        let mut transform_to_node: HashMap<i64, usize> = HashMap::new();
        let mut pending_parent_transform: Vec<(usize, i64)> = Vec::new();

        // 1. Local GameObjects
        for (go_id, name) in &parsed.local_game_objects {
            let idx = nodes.len();
            let mut node = ResolvedNode::new(name.clone());
            node.game_object_aliases
                .push((*go_id, parsed.asset_guid.clone()));
            nodes.push(node);
            local_go_to_node.insert(*go_id, idx);
        }

        // Local Transforms
        for &(tr_id, (go_id, father_id, root_order)) in &parsed.local_transforms {
            let Some(&node_idx) = local_go_to_node.get(&go_id) else {
                continue;
            };
            transform_to_node.insert(tr_id, node_idx);
            nodes[node_idx]
                .transform_aliases
                .push((tr_id, parsed.asset_guid.clone()));
            if root_order < nodes[node_idx].root_order {
                nodes[node_idx].root_order = root_order;
            }
            if father_id != 0 {
                pending_parent_transform.push((node_idx, father_id));
            }
        }

        // Group stripped refs by PrefabInstanceId
        let mut stripped_go_by_pi: HashMap<i64, Vec<&StrippedRef>> = HashMap::new();
        for sr in &parsed.stripped_game_objects {
            stripped_go_by_pi
                .entry(sr.prefab_instance_id)
                .or_default()
                .push(sr);
        }
        let mut stripped_tr_by_pi: HashMap<i64, Vec<&StrippedRef>> = HashMap::new();
        for sr in &parsed.stripped_transforms {
            stripped_tr_by_pi
                .entry(sr.prefab_instance_id)
                .or_default()
                .push(sr);
        }

        // 2. Expand PrefabInstances
        for pi in &parsed.prefab_instances {
            let source_nodes = self.resolve_prefab(&pi.source_prefab_guid);
            if source_nodes.is_empty() {
                // Model Prefab (e.g. .fbx) or non-YAML source: synthesize nodes for stripped GameObjects
                if let Some(model_stripped_gos) = stripped_go_by_pi.get(&pi.file_id) {
                    let fallback_name = Path::new(&parsed.asset_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or("Avatar")
                        .to_owned();
                    for s_go in model_stripped_gos {
                        let idx = nodes.len();
                        let key = (s_go.source_file_id, s_go.source_guid.to_ascii_lowercase());
                        let name = pi
                            .name_overrides
                            .get(&key)
                            .cloned()
                            .unwrap_or_else(|| fallback_name.clone());
                        let mut node = ResolvedNode::new(name);
                        node.game_object_aliases
                            .push((s_go.source_file_id, s_go.source_guid.clone()));
                        node.game_object_aliases
                            .push((s_go.local_file_id, parsed.asset_guid.clone()));
                        nodes.push(node);
                        local_go_to_node.insert(s_go.local_file_id, idx);

                        if pi.transform_parent_id != 0 {
                            pending_parent_transform.push((idx, pi.transform_parent_id));
                        }
                    }
                }
                continue;
            }

            let base_offset = nodes.len();
            let mut go_alias_map: HashMap<(i64, String), usize> = HashMap::new();
            let mut tr_alias_map: HashMap<(i64, String), usize> = HashMap::new();

            for (i, src) in source_nodes.iter().enumerate() {
                let mut cloned = src.clone_with_offset(base_offset);
                let new_idx = base_offset + i;

                for (fid, guid) in &cloned.game_object_aliases {
                    let key = (*fid, guid.to_ascii_lowercase());
                    if let Some(new_name) = pi.name_overrides.get(&key) {
                        cloned.name = new_name.clone();
                    }
                    if pi.removed_game_objects.contains(&key) {
                        cloned.removed = true;
                    }
                    go_alias_map.entry(key).or_insert(new_idx);
                }

                if cloned.has_avatar_descriptor && !pi.removed_components.is_empty() {
                    let removed_desc = !cloned.descriptor_component_aliases.is_empty()
                        && cloned
                            .descriptor_component_aliases
                            .iter()
                            .any(|(fid, g)| pi.removed_components.contains(&(*fid, g.to_ascii_lowercase())));
                    if removed_desc {
                        cloned.has_avatar_descriptor = false;
                        cloned.descriptor_component_aliases.clear();
                    }
                }

                for (fid, guid) in &cloned.transform_aliases {
                    tr_alias_map
                        .entry((*fid, guid.to_ascii_lowercase()))
                        .or_insert(new_idx);
                }

                let is_root = cloned.parent_index == -1;
                nodes.push(cloned);

                if is_root && pi.transform_parent_id != 0 {
                    pending_parent_transform.push((new_idx, pi.transform_parent_id));
                }
            }

            // Attach stripped GameObjects & Transforms
            if let Some(s_gos) = stripped_go_by_pi.get(&pi.file_id) {
                for s_go in s_gos {
                    let key = (s_go.source_file_id, s_go.source_guid.to_ascii_lowercase());
                    if let Some(&node_idx) = go_alias_map.get(&key) {
                        nodes[node_idx]
                            .game_object_aliases
                            .push((s_go.local_file_id, parsed.asset_guid.clone()));
                        local_go_to_node.insert(s_go.local_file_id, node_idx);
                    }
                }
            }

            if let Some(s_trs) = stripped_tr_by_pi.get(&pi.file_id) {
                for s_tr in s_trs {
                    let key = (s_tr.source_file_id, s_tr.source_guid.to_ascii_lowercase());
                    if let Some(&node_idx) = tr_alias_map.get(&key) {
                        nodes[node_idx]
                            .transform_aliases
                            .push((s_tr.local_file_id, parsed.asset_guid.clone()));
                        transform_to_node.insert(s_tr.local_file_id, node_idx);
                    }
                }
            }

            // Unity Nested Prefab / Prefab Variant FileID derivation:
            // derivedLocalFileId = sourceFileId ^ prefabInstanceFileId (exact 64-bit XOR).
            if !parsed.asset_guid.starts_with("scene:") {
                for i in 0..source_nodes.len() {
                    let cloned = &mut nodes[base_offset + i];
                    derive_xor_aliases(
                        &mut cloned.game_object_aliases,
                        &pi.source_prefab_guid,
                        pi.file_id,
                        &parsed.asset_guid,
                    );
                    derive_xor_aliases(
                        &mut cloned.transform_aliases,
                        &pi.source_prefab_guid,
                        pi.file_id,
                        &parsed.asset_guid,
                    );
                    derive_xor_aliases(
                        &mut cloned.descriptor_component_aliases,
                        &pi.source_prefab_guid,
                        pi.file_id,
                        &parsed.asset_guid,
                    );
                }
            }
        }

        // 3. Resolve parent transform links
        for (node_idx, parent_tr_id) in pending_parent_transform {
            if let Some(&parent_node_idx) = transform_to_node.get(&parent_tr_id) {
                if parent_node_idx != node_idx {
                    nodes[node_idx].parent_index = parent_node_idx as i32;
                }
            }
        }

        // 4. Attach direct VRCAvatarDescriptor components
        for &(comp_id, go_id) in &parsed.direct_descriptors {
            if let Some(&node_idx) = local_go_to_node.get(&go_id) {
                nodes[node_idx].has_avatar_descriptor = true;
                nodes[node_idx]
                    .descriptor_component_aliases
                    .push((comp_id, parsed.asset_guid.clone()));
            }
        }

        // 5. Apply SceneRoots (classId 1660057539) explicit root ordering
        for (r, &root_tr_id) in parsed.scene_roots.iter().enumerate() {
            if let Some(&root_node_idx) = transform_to_node.get(&root_tr_id) {
                nodes[root_node_idx].root_order = r as i32;
            }
        }

        nodes
    }
}

fn derive_xor_aliases(
    aliases: &mut Vec<(i64, String)>,
    source_prefab_guid: &str,
    pi_file_id: i64,
    asset_guid: &str,
) {
    let mut additions = Vec::new();
    for (existing_fid, existing_guid) in aliases.iter() {
        if existing_guid.eq_ignore_ascii_case(source_prefab_guid) {
            let derived = (*existing_fid ^ pi_file_id, asset_guid.to_owned());
            if !aliases.contains(&derived) && !additions.contains(&derived) {
                additions.push(derived);
            }
        }
    }
    aliases.extend(additions);
}

fn resolve_vrc_sdk3a_guid(project_root: &Path) -> String {
    let candidates = [
        project_root.join("Packages/com.vrchat.avatars/Runtime/VRCSDK/Plugins/VRCSDK3A.dll.meta"),
        project_root.join("Assets/VRCSDK/Plugins/VRCSDK3A.dll.meta"),
    ];
    for meta_path in &candidates {
        if let Some(guid) = read_meta_guid(meta_path) {
            return guid;
        }
    }
    UnityYamlAvatarScanner::DEFAULT_VRC_AVATAR_DESCRIPTOR_GUID.to_owned()
}

fn enumerate_asset_files(root_dir: &Path, prefabs: &mut Vec<PathBuf>, scenes: &mut Vec<PathBuf>) {
    let mut stack = vec![root_dir.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            let Ok(ft) = entry.file_type() else {
                continue;
            };
            if ft.is_dir() {
                let name = entry.file_name();
                let name_str = name.to_string_lossy();
                if name_str.starts_with('.') || name_str.eq_ignore_ascii_case("Library") {
                    continue;
                }
                stack.push(path);
            } else if ft.is_file() {
                if let Some(ext) = path.extension().and_then(|s| s.to_str()) {
                    if ext.eq_ignore_ascii_case("prefab") {
                        prefabs.push(path);
                    } else if ext.eq_ignore_ascii_case("unity") {
                        scenes.push(path);
                    }
                }
            }
        }
    }
}

fn to_unity_asset_path(project_root: &Path, full_path: &Path) -> String {
    full_path
        .strip_prefix(project_root)
        .unwrap_or(full_path)
        .to_string_lossy()
        .replace('\\', "/")
}

fn read_meta_guid(meta_path: &Path) -> Option<String> {
    let file = File::open(meta_path).ok()?;
    let reader = BufReader::new(file);
    for line in reader.lines().take(8).flatten() {
        let trimmed_bom = line.trim_start_matches('\u{feff}');
        if let Some(rest) = trimmed_bom.strip_prefix("guid:") {
            let guid = rest.trim();
            if guid.len() >= 16 {
                return Some(guid.to_ascii_lowercase());
            }
        }
    }
    None
}

fn quick_scan_prefab(
    full_path: &Path,
    asset_path: &str,
    guid: &str,
    descriptor_file_id_token: &str,
    descriptor_guid_lower: &str,
) -> Option<PrefabQuickScan> {
    let file = File::open(full_path).ok()?;
    let mut reader = BufReader::with_capacity(16384, file);
    let mut first_line = String::new();
    if reader.read_line(&mut first_line).ok()? == 0 {
        return None;
    }
    if !first_line.trim_start_matches('\u{feff}').starts_with("%YAML") {
        return None;
    }

    let mut scan = PrefabQuickScan {
        asset_path: asset_path.to_owned(),
        full_path: full_path.to_path_buf(),
        guid: guid.to_owned(),
        direct_has_descriptor: false,
        referenced_prefab_guids: HashSet::new(),
    };

    let mut line = String::new();
    loop {
        line.clear();
        if reader.read_line(&mut line).ok()? == 0 {
            break;
        }
        if !scan.direct_has_descriptor
            && line.contains("m_Script:")
            && line.contains(descriptor_file_id_token)
            && line.to_ascii_lowercase().contains(descriptor_guid_lower)
        {
            scan.direct_has_descriptor = true;
        } else if line.contains("m_SourcePrefab:") {
            if let Some(ref_guid) = extract_guid_from_inline_brace(&line) {
                scan.referenced_prefab_guids.insert(ref_guid);
            }
        }
    }

    Some(scan)
}

#[allow(unused_assignments)]
fn parse_unity_yaml(
    full_path: &Path,
    asset_path: &str,
    asset_guid: &str,
    descriptor_file_id_token: &str,
    descriptor_guid_lower: &str,
) -> Option<ParsedYamlFile> {
    let file = File::open(full_path).ok()?;
    let mut reader = BufReader::with_capacity(32768, file);
    let mut first_line = String::new();
    if reader.read_line(&mut first_line).ok()? == 0 {
        return None;
    }
    if !first_line.trim_start_matches('\u{feff}').starts_with("%YAML") {
        return None;
    }

    let mut parsed = ParsedYamlFile {
        asset_path: asset_path.to_owned(),
        asset_guid: asset_guid.to_owned(),
        local_game_objects: Vec::new(),
        stripped_game_objects: Vec::new(),
        local_transforms: Vec::new(),
        stripped_transforms: Vec::new(),
        direct_descriptors: Vec::new(),
        prefab_instances: Vec::new(),
        scene_roots: Vec::new(),
    };

    let mut current_class_id: i32 = 0;
    let mut current_file_id: i64 = 0;
    let mut current_stripped = false;

    let mut go_name: Option<String> = None;
    let mut ref_go_id: i64 = 0;
    let mut ref_father_id: i64 = 0;
    let mut ref_root_order: i32 = i32::MAX;
    let mut stripped_source_file_id: i64 = 0;
    let mut stripped_source_guid: Option<String> = None;
    let mut stripped_pi_id: i64 = 0;
    let mut mb_is_descriptor = false;
    let mut in_scene_roots_list = false;

    let mut current_pi: Option<ParsedPrefabInstance> = None;
    let mut pi_section: u8 = 0; // 0=none, 1=modifications, 2=removedComponents, 3=removedGameObjects
    let mut pending_mod_target: Option<(i64, String)> = None;
    let mut pending_mod_prop_path: Option<String> = None;

    macro_rules! flush_block {
        () => {
            if current_class_id == 1 {
                if current_stripped {
                    if stripped_source_file_id != 0 && stripped_pi_id != 0 {
                        if let Some(sg) = stripped_source_guid.take() {
                            if !sg.is_empty() {
                                parsed.stripped_game_objects.push(StrippedRef {
                                    local_file_id: current_file_id,
                                    source_file_id: stripped_source_file_id,
                                    source_guid: sg,
                                    prefab_instance_id: stripped_pi_id,
                                });
                            }
                        }
                    }
                } else {
                    parsed
                        .local_game_objects
                        .push((current_file_id, go_name.take().unwrap_or_default()));
                }
            } else if current_class_id == 4 || current_class_id == 224 {
                if current_stripped {
                    if stripped_source_file_id != 0 && stripped_pi_id != 0 {
                        if let Some(sg) = stripped_source_guid.take() {
                            if !sg.is_empty() {
                                parsed.stripped_transforms.push(StrippedRef {
                                    local_file_id: current_file_id,
                                    source_file_id: stripped_source_file_id,
                                    source_guid: sg,
                                    prefab_instance_id: stripped_pi_id,
                                });
                            }
                        }
                    }
                } else if ref_go_id != 0 {
                    parsed
                        .local_transforms
                        .push((current_file_id, (ref_go_id, ref_father_id, ref_root_order)));
                }
            } else if current_class_id == 114 && !current_stripped {
                if mb_is_descriptor && ref_go_id != 0 {
                    parsed.direct_descriptors.push((current_file_id, ref_go_id));
                }
            } else if current_class_id == 1001 {
                if let Some(pi) = current_pi.take() {
                    if !pi.source_prefab_guid.is_empty() {
                        parsed.prefab_instances.push(pi);
                    }
                }
            }

            current_class_id = 0;
            current_file_id = 0;
            current_stripped = false;
            go_name = None;
            ref_go_id = 0;
            ref_father_id = 0;
            ref_root_order = i32::MAX;
            stripped_source_file_id = 0;
            stripped_source_guid = None;
            stripped_pi_id = 0;
            mb_is_descriptor = false;
            in_scene_roots_list = false;
            current_pi = None;
            pi_section = 0;
            pending_mod_target = None;
            pending_mod_prop_path = None;
        };
    }

    let mut raw_line = String::new();
    loop {
        raw_line.clear();
        if reader.read_line(&mut raw_line).ok()? == 0 {
            break;
        }
        let line = raw_line.trim_end_matches(&['\r', '\n'][..]);

        if line.starts_with("--- !u!") {
            flush_block!();
            if let Some((cls, fid, stripped)) = try_parse_document_header(line) {
                current_class_id = cls;
                current_file_id = fid;
                current_stripped = stripped;
                if cls == 1001 {
                    current_pi = Some(ParsedPrefabInstance {
                        file_id: fid,
                        ..Default::default()
                    });
                }
            }
            continue;
        }

        if current_class_id == 0 {
            continue;
        }

        if current_stripped && (current_class_id == 1 || current_class_id == 4 || current_class_id == 224)
        {
            if line.contains("m_CorrespondingSourceObject:") {
                let combined = read_complete_brace_value(line, &mut reader);
                if let (Some(fid), Some(guid)) = (
                    try_extract_file_id(&combined),
                    extract_guid_from_inline_brace(&combined),
                ) {
                    stripped_source_file_id = fid;
                    stripped_source_guid = Some(guid);
                }
            } else if line.contains("m_PrefabInstance:") {
                if let Some(pid) = try_extract_file_id(line) {
                    stripped_pi_id = pid;
                }
            }
            continue;
        }

        if current_class_id == 1 {
            if let Some(rest) = line.strip_prefix("  m_Name:") {
                go_name = Some(UnityYamlAvatarScanner::unescape_yaml_scalar(rest.trim()));
            }
        } else if current_class_id == 4 || current_class_id == 224 {
            if line.starts_with("  m_GameObject:") {
                if let Some(id) = try_extract_file_id(line) {
                    ref_go_id = id;
                }
            } else if line.starts_with("  m_Father:") {
                if let Some(id) = try_extract_file_id(line) {
                    ref_father_id = id;
                }
            } else if let Some(rest) = line.strip_prefix("  m_RootOrder:") {
                if let Ok(order) = rest.trim().parse::<i32>() {
                    ref_root_order = order;
                }
            }
        } else if current_class_id == 1_660_057_539 {
            if line.starts_with("  m_Roots:") {
                in_scene_roots_list = !line.contains("[]");
            } else if in_scene_roots_list && line.starts_with("  - {") {
                if let Some(root_tr_id) = try_extract_file_id(line) {
                    if root_tr_id != 0 {
                        parsed.scene_roots.push(root_tr_id);
                    }
                }
            } else if in_scene_roots_list && !line.starts_with("  -") && !line.starts_with("    ")
            {
                in_scene_roots_list = false;
            }
        } else if current_class_id == 114 {
            if line.starts_with("  m_GameObject:") {
                if let Some(id) = try_extract_file_id(line) {
                    ref_go_id = id;
                }
            } else if line.starts_with("  m_Script:") {
                let combined = read_complete_brace_value(line, &mut reader);
                if combined.contains(descriptor_file_id_token)
                    && combined.to_ascii_lowercase().contains(descriptor_guid_lower)
                {
                    mb_is_descriptor = true;
                }
            }
        } else if current_class_id == 1001 {
            if let Some(pi) = current_pi.as_mut() {
                if line.starts_with("  m_SourcePrefab:") {
                    let combined = read_complete_brace_value(line, &mut reader);
                    pi.source_prefab_guid =
                        extract_guid_from_inline_brace(&combined).unwrap_or_default();
                    pi_section = 0;
                } else if line.starts_with("    m_TransformParent:") {
                    if let Some(parent_id) = try_extract_file_id(line) {
                        pi.transform_parent_id = parent_id;
                    }
                } else if line.starts_with("    m_Modifications:") {
                    pi_section = if line.contains("[]") { 0 } else { 1 };
                    pending_mod_target = None;
                    pending_mod_prop_path = None;
                } else if line.starts_with("    m_RemovedComponents:") {
                    pi_section = if line.contains("[]") { 0 } else { 2 };
                } else if line.starts_with("    m_RemovedGameObjects:") {
                    pi_section = if line.contains("[]") { 0 } else { 3 };
                } else if line.starts_with("    m_Added") {
                    pi_section = 0;
                } else if pi_section == 1 {
                    if line.starts_with("    - target:") {
                        let combined = read_complete_brace_value(line, &mut reader);
                        if let (Some(t_fid), Some(t_guid)) = (
                            try_extract_file_id(&combined),
                            extract_guid_from_inline_brace(&combined),
                        ) {
                            pending_mod_target = Some((t_fid, t_guid.to_ascii_lowercase()));
                        } else {
                            pending_mod_target = None;
                        }
                        pending_mod_prop_path = None;
                    } else if let Some(rest) = line.strip_prefix("      propertyPath:") {
                        pending_mod_prop_path = Some(rest.trim().to_owned());
                    } else if let Some(rest) = line.strip_prefix("      value:") {
                        if pending_mod_prop_path.as_deref() == Some("m_Name") {
                            if let Some(target) = pending_mod_target.clone() {
                                pi.name_overrides.insert(
                                    target,
                                    UnityYamlAvatarScanner::unescape_yaml_scalar(rest.trim()),
                                );
                            }
                        }
                    }
                } else if pi_section == 2 && line.starts_with("    - {") {
                    let combined = read_complete_brace_value(line, &mut reader);
                    if let (Some(r_fid), Some(r_guid)) = (
                        try_extract_file_id(&combined),
                        extract_guid_from_inline_brace(&combined),
                    ) {
                        pi.removed_components
                            .insert((r_fid, r_guid.to_ascii_lowercase()));
                    }
                } else if pi_section == 3 && line.starts_with("    - {") {
                    let combined = read_complete_brace_value(line, &mut reader);
                    if let (Some(r_fid), Some(r_guid)) = (
                        try_extract_file_id(&combined),
                        extract_guid_from_inline_brace(&combined),
                    ) {
                        pi.removed_game_objects
                            .insert((r_fid, r_guid.to_ascii_lowercase()));
                    }
                }
            }
        }
    }

    flush_block!();
    Some(parsed)
}

fn is_ancestor_removed(nodes: &[ResolvedNode], index: usize) -> bool {
    let mut cur = nodes[index].parent_index;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < nodes.len() && guard < 256 {
        guard += 1;
        if nodes[cur as usize].removed {
            return true;
        }
        cur = nodes[cur as usize].parent_index;
    }
    false
}

fn build_hierarchy_path(nodes: &[ResolvedNode], index: usize) -> String {
    let mut segments = Vec::with_capacity(4);
    let mut cur = index as i32;
    let mut guard = 0usize;
    while cur >= 0 && (cur as usize) < nodes.len() && guard < 256 {
        guard += 1;
        segments.push(nodes[cur as usize].name.as_str());
        cur = nodes[cur as usize].parent_index;
    }
    segments.reverse();
    segments.join("/")
}

fn read_complete_brace_value<R: BufRead>(first_line: &str, reader: &mut R) -> String {
    let Some(open_idx) = first_line.find('{') else {
        return first_line.to_owned();
    };
    if first_line[open_idx..].contains('}') {
        return first_line.to_owned();
    }
    let mut out = String::from(first_line);
    let mut next = String::new();
    for _ in 0..4 {
        next.clear();
        let Ok(n) = reader.read_line(&mut next) else {
            break;
        };
        if n == 0 {
            break;
        }
        out.push(' ');
        out.push_str(next.trim());
        if next.contains('}') {
            break;
        }
    }
    out
}

fn try_parse_document_header(line: &str) -> Option<(i32, i64, bool)> {
    // Format: --- !u!<classId> &<fileId>[ stripped]
    let rest = line.strip_prefix("--- !u!")?;
    let amp_idx = rest.find('&')?;
    let class_id = rest[..amp_idx].trim().parse::<i32>().ok()?;
    let after_amp = rest[amp_idx + 1..].trim();
    let (fid_str, stripped) = if let Some(space_idx) = after_amp.find(' ') {
        (
            &after_amp[..space_idx],
            after_amp[space_idx + 1..].contains("stripped"),
        )
    } else {
        (after_amp, false)
    };
    let file_id = fid_str.parse::<i64>().ok()?;
    Some((class_id, file_id, stripped))
}

fn try_extract_file_id(text: &str) -> Option<i64> {
    let idx = text.find("fileID:")?;
    let span = text[idx + 7..].trim_start();
    let bytes = span.as_bytes();
    let mut end = 0usize;
    if end < bytes.len() && bytes[end] == b'-' {
        end += 1;
    }
    while end < bytes.len() && bytes[end].is_ascii_digit() {
        end += 1;
    }
    if end == 0 {
        return None;
    }
    span[..end].parse::<i64>().ok()
}

fn extract_guid_from_inline_brace(text: &str) -> Option<String> {
    let idx = text.find("guid:")?;
    let span = text[idx + 5..].trim_start();
    let bytes = span.as_bytes();
    let mut end = 0usize;
    while end < bytes.len() && bytes[end].is_ascii_hexdigit() {
        end += 1;
    }
    if end < 16 {
        return None;
    }
    Some(span[..end].to_ascii_lowercase())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn make_temp_unity_project(label: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!("manikin_yaml_scan_{label}_{nonce}"));
        fs::create_dir_all(dir.join("Assets/Avatars")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        dir
    }

    #[test]
    fn discovers_direct_and_prefab_variant_scene_avatars_with_name_override() {
        let proj = make_temp_unity_project("nested");
        let desc_guid = UnityYamlAvatarScanner::DEFAULT_VRC_AVATAR_DESCRIPTOR_GUID;
        let desc_fid = UnityYamlAvatarScanner::DEFAULT_VRC_AVATAR_DESCRIPTOR_FILE_ID;

        let base_prefab_guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        fs::write(
            proj.join("Assets/Avatars/Base.prefab.meta"),
            format!("fileFormatVersion: 2\nguid: {base_prefab_guid}\n"),
        )
        .unwrap();
        fs::write(
            proj.join("Assets/Avatars/Base.prefab"),
            format!(
                concat!(
                    "%YAML 1.1\n",
                    "--- !u!1 &100\n",
                    "GameObject:\n",
                    "  m_Name: BaseAvatar\n",
                    "--- !u!4 &200\n",
                    "Transform:\n",
                    "  m_GameObject: {{fileID: 100}}\n",
                    "  m_Father: {{fileID: 0}}\n",
                    "--- !u!114 &300\n",
                    "MonoBehaviour:\n",
                    "  m_GameObject: {{fileID: 100}}\n",
                    "  m_Script: {{fileID: {desc_fid}, guid: {desc_guid}, type: 3}}\n",
                ),
                desc_fid = desc_fid,
                desc_guid = desc_guid,
            ),
        )
        .unwrap();

        fs::write(
            proj.join("Assets/Avatars/Main.unity"),
            format!(
                concat!(
                    "%YAML 1.1\n",
                    "--- !u!1 &10\n",
                    "GameObject:\n",
                    "  m_Name: StageRoot\n",
                    "--- !u!4 &20\n",
                    "Transform:\n",
                    "  m_GameObject: {{fileID: 10}}\n",
                    "  m_Father: {{fileID: 0}}\n",
                    "--- !u!1001 &500\n",
                    "PrefabInstance:\n",
                    "  m_Modification:\n",
                    "    m_TransformParent: {{fileID: 20}}\n",
                    "    m_Modifications:\n",
                    "    - target: {{fileID: 100, guid: {base_prefab_guid}, type: 3}}\n",
                    "      propertyPath: m_Name\n",
                    "      value: \"Kipfel Winter\"\n",
                    "    m_RemovedComponents: []\n",
                    "    m_RemovedGameObjects: []\n",
                    "  m_SourcePrefab: {{fileID: 100100000, guid: {base_prefab_guid}, type: 3}}\n",
                ),
                base_prefab_guid = base_prefab_guid,
            ),
        )
        .unwrap();

        let avatars = UnityYamlAvatarScanner::discover_avatars(&proj);
        assert_eq!(avatars.len(), 1);
        assert_eq!(avatars[0].name, "Kipfel Winter");
        assert_eq!(avatars[0].asset_path, "Assets/Avatars/Main.unity");
        assert_eq!(avatars[0].hierarchy_path, "StageRoot/Kipfel Winter");
        assert_eq!(
            avatars[0].entry_id(),
            "Scene|Assets/Avatars/Main.unity|StageRoot/Kipfel Winter"
        );

        let _ = fs::remove_dir_all(&proj);
    }

    #[test]
    fn unescapes_yaml_scalars_and_filters_ignored_paths() {
        assert_eq!(
            UnityYamlAvatarScanner::unescape_yaml_scalar("'Kip''s Avatar'"),
            "Kip's Avatar"
        );
        assert_eq!(
            UnityYamlAvatarScanner::unescape_yaml_scalar("\"\\u3042\\nOK\""),
            "あ\nOK"
        );
        assert!(UnityYamlAvatarScanner::is_ignored_asset_path(
            "Assets/lilToon/Samples/Demo.unity"
        ));
        assert!(!UnityYamlAvatarScanner::is_ignored_asset_path(
            "Assets/MyAvatar/Scene.unity"
        ));
    }
}
