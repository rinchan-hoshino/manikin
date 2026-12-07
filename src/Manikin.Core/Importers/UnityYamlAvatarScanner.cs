using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Manikin.Core.Importers;

/// <summary>
/// Instant (&lt;0.1s) pure-C# Unity YAML scanner that discovers VRChat scene avatars
/// (<c>VRCAvatarDescriptor</c>) across <c>.unity</c> scenes without launching Unity Editor.
/// Internally parses <c>.prefab</c> assets to resolve nested <c>PrefabInstance</c> / Prefab Variant
/// hierarchies and <c>m_Name</c> overrides placed inside scenes, without emitting standalone Prefab entries.
/// </summary>
public static partial class UnityYamlAvatarScanner
{
    public const long DefaultVrcAvatarDescriptorFileId = 542108242L;
    public const string DefaultVrcAvatarDescriptorGuid = "67cc4cb7839cd3741b63733d5adf0442";

    private sealed class PrefabQuickScan
    {
        public required string AssetPath { get; init; }
        public required string FullPath { get; init; }
        public required string Guid { get; init; }
        public bool DirectHasDescriptor { get; set; }
        public HashSet<string> ReferencedPrefabGuids { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ParsedPrefabInstance
    {
        public long FileId { get; init; }
        public string SourcePrefabGuid { get; set; } = string.Empty;
        public long TransformParentId { get; set; }
        public Dictionary<(long FileId, string Guid), string> NameOverrides { get; } = new();
        public HashSet<(long FileId, string Guid)> RemovedGameObjects { get; } = new();
        public HashSet<(long FileId, string Guid)> RemovedComponents { get; } = new();
    }

    private sealed record StrippedRef(long LocalFileId, long SourceFileId, string SourceGuid, long PrefabInstanceId);

    private sealed class ParsedYamlFile
    {
        public required string AssetPath { get; init; }
        public required string AssetGuid { get; init; }
        public Dictionary<long, string> LocalGameObjects { get; } = new();
        public List<StrippedRef> StrippedGameObjects { get; } = [];
        public Dictionary<long, (long GameObjectId, long FatherTransformId, int RootOrder)> LocalTransforms { get; } = new();
        public List<StrippedRef> StrippedTransforms { get; } = [];
        public List<(long ComponentFileId, long GameObjectId)> DirectDescriptors { get; } = [];
        public List<ParsedPrefabInstance> PrefabInstances { get; } = [];
        public List<long> SceneRoots { get; } = [];
    }

    private sealed class ResolvedNode
    {
        public string Name { get; set; } = string.Empty;
        public int ParentIndex { get; set; } = -1;
        public int RootOrder { get; set; } = int.MaxValue;
        public bool HasAvatarDescriptor { get; set; }
        public bool Removed { get; set; }
        public List<(long FileId, string Guid)> GameObjectAliases { get; } = [];
        public List<(long FileId, string Guid)> TransformAliases { get; } = [];
        public List<(long FileId, string Guid)> DescriptorComponentAliases { get; } = [];

        public ResolvedNode Clone(int parentOffset)
        {
            var copy = new ResolvedNode
            {
                Name = Name,
                ParentIndex = ParentIndex >= 0 ? ParentIndex + parentOffset : -1,
                RootOrder = RootOrder,
                HasAvatarDescriptor = HasAvatarDescriptor,
                Removed = Removed
            };
            copy.GameObjectAliases.AddRange(GameObjectAliases);
            copy.TransformAliases.AddRange(TransformAliases);
            copy.DescriptorComponentAliases.AddRange(DescriptorComponentAliases);
            return copy;
        }
    }

    /// <summary>
    /// Discovers all <c>VRCAvatarDescriptor</c>-bearing <c>.unity</c> scene avatars under <c>Assets/</c>
    /// in pure C# (skipping binary YAML assets and standalone <c>.prefab</c> assets).
    /// </summary>
    public static IReadOnlyList<UnityProjectAvatarInfo> DiscoverAvatars(string projectPath)
    {
        string? projectRoot = UnityAutoBakeService.ResolveUnityProjectRoot(projectPath);
        if (string.IsNullOrWhiteSpace(projectRoot))
            return [];

        string assetsDir = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assetsDir))
            return [];

        string descriptorGuid = ResolveVrcSdk3AGuid(projectRoot);
        string descriptorGuidLower = descriptorGuid.ToLowerInvariant();
        string descriptorFileIdToken = DefaultVrcAvatarDescriptorFileId.ToString(CultureInfo.InvariantCulture);

        var prefabFiles = new List<string>();
        var sceneFiles = new List<string>();
        EnumerateAssetFiles(assetsDir, prefabFiles, sceneFiles);

        // Pass 1: Parallel quick scan of all .prefab + .prefab.meta files to build GUID index and dependency graph
        var quickScans = new ConcurrentDictionary<string, PrefabQuickScan>(StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(prefabFiles, fullPath =>
        {
            string? guid = ReadMetaGuid(fullPath + ".meta");
            if (string.IsNullOrEmpty(guid))
                guid = "path:" + ToUnityAssetPath(projectRoot, fullPath);

            string assetPath = ToUnityAssetPath(projectRoot, fullPath);
            var scan = QuickScanPrefab(fullPath, assetPath, guid, descriptorFileIdToken, descriptorGuidLower);
            if (scan is not null)
            {
                quickScans[guid] = scan;
            }
        });

        // Reverse BFS from prefabs directly containing VRCAvatarDescriptor -> all prefabs transitively containing one
        var reverseDeps = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var relevantGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (var scan in quickScans.Values)
        {
            if (scan.DirectHasDescriptor && relevantGuids.Add(scan.Guid))
            {
                queue.Enqueue(scan.Guid);
            }

            foreach (string refGuid in scan.ReferencedPrefabGuids)
            {
                if (!reverseDeps.TryGetValue(refGuid, out var parents))
                {
                    parents = [];
                    reverseDeps[refGuid] = parents;
                }
                parents.Add(scan.Guid);
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!reverseDeps.TryGetValue(cur, out var parents))
                continue;
            foreach (string parentGuid in parents)
            {
                if (relevantGuids.Add(parentGuid))
                    queue.Enqueue(parentGuid);
            }
        }

        // Pass 2: Parallel full YAML parse ONLY on relevant prefabs and non-ignored scenes
        var parsedPrefabs = new ConcurrentDictionary<string, ParsedYamlFile>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(relevantGuids, guid =>
        {
            if (quickScans.TryGetValue(guid, out var scan))
            {
                var parsed = ParseUnityYaml(scan.FullPath, scan.AssetPath, scan.Guid, descriptorFileIdToken, descriptorGuidLower);
                if (parsed is not null)
                    parsedPrefabs[guid] = parsed;
            }
        });

        var nonIgnoredScenes = sceneFiles
            .Select(full => (FullPath: full, AssetPath: ToUnityAssetPath(projectRoot, full)))
            .Where(s => !IsIgnoredAssetPath(s.AssetPath))
            .OrderBy(s => s.AssetPath.Count(c => c == '/'))
            .ThenBy(s => s.AssetPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parsedScenes = new ConcurrentDictionary<string, ParsedYamlFile>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(nonIgnoredScenes, scene =>
        {
            var parsed = ParseUnityYaml(scene.FullPath, scene.AssetPath, "scene:" + scene.AssetPath, descriptorFileIdToken, descriptorGuidLower);
            if (parsed is not null)
                parsedScenes[scene.AssetPath] = parsed;
        });

        // Pass 3: Resolve prefab & scene node trees with memoization
        var resolvedCache = new Dictionary<string, List<ResolvedNode>>(StringComparer.OrdinalIgnoreCase);
        var resolvingStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        List<ResolvedNode> ResolvePrefab(string guid)
        {
            if (resolvedCache.TryGetValue(guid, out var cached))
                return cached;

            if (!parsedPrefabs.TryGetValue(guid, out var parsed) || !resolvingStack.Add(guid))
                return [];

            var resolved = ResolveYamlFile(parsed, ResolvePrefab);
            resolvingStack.Remove(guid);
            resolvedCache[guid] = resolved;
            return resolved;
        }

        var results = new List<UnityProjectAvatarInfo>();
        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Scene avatars only (PrefabInstance hierarchies are resolved internally via ResolvePrefab)
        foreach (var scene in nonIgnoredScenes)
        {
            if (!parsedScenes.TryGetValue(scene.AssetPath, out var parsed))
                continue;

            var nodes = ResolveYamlFile(parsed, ResolvePrefab);
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (!node.HasAvatarDescriptor || node.Removed || IsAncestorRemoved(nodes, i))
                    continue;

                string hierarchyPath = BuildHierarchyPath(nodes, i);
                if (string.IsNullOrWhiteSpace(hierarchyPath))
                    continue;

                string key = $"Scene|{scene.AssetPath}|{hierarchyPath}";
                if (dedup.Add(key))
                {
                    results.Add(new UnityProjectAvatarInfo(
                        Name: string.IsNullOrWhiteSpace(node.Name) ? Path.GetFileNameWithoutExtension(scene.AssetPath) : node.Name,
                        SourceType: "Scene",
                        AssetPath: scene.AssetPath,
                        HierarchyPath: hierarchyPath,
                        IsActiveScene: false));
                }
            }
        }

        return UnityProjectAvatarInfo.SortSceneAvatars(results);
    }

    internal static bool IsIgnoredAssetPath(string assetPath)
    {
        if (string.IsNullOrEmpty(assetPath)) return true;
        if (!assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return true;
        string lower = assetPath.ToLowerInvariant();
        return lower.Contains("/vrcsdk/", StringComparison.Ordinal) ||
               lower.Contains("/editor/", StringComparison.Ordinal) ||
               lower.Contains("/samples/", StringComparison.Ordinal) ||
               lower.Contains("/liltoon/", StringComparison.Ordinal) ||
               lower.Contains("/modular avatar/", StringComparison.Ordinal) ||
               lower.Contains("/nadena.dev.", StringComparison.Ordinal);
    }

    private static string ResolveVrcSdk3AGuid(string projectRoot)
    {
        string[] candidates =
        [
            Path.Combine(projectRoot, "Packages", "com.vrchat.avatars", "Runtime", "VRCSDK", "Plugins", "VRCSDK3A.dll.meta"),
            Path.Combine(projectRoot, "Assets", "VRCSDK", "Plugins", "VRCSDK3A.dll.meta")
        ];

        foreach (string metaPath in candidates)
        {
            string? guid = ReadMetaGuid(metaPath);
            if (!string.IsNullOrEmpty(guid))
                return guid;
        }

        return DefaultVrcAvatarDescriptorGuid;
    }

    private static void EnumerateAssetFiles(string rootDir, List<string> prefabs, List<string> scenes)
    {
        var dirs = new Stack<string>();
        dirs.Push(rootDir);

        while (dirs.Count > 0)
        {
            string dir = dirs.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (file.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        prefabs.Add(file);
                    else if (file.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        scenes.Add(file);
                }

                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.StartsWith('.') || name.Equals("Library", StringComparison.OrdinalIgnoreCase))
                        continue;
                    dirs.Push(sub);
                }
            }
            catch
            {
                // Ignore inaccessible subdirectories
            }
        }
    }

    private static string ToUnityAssetPath(string projectRoot, string fullPath)
    {
        string rel = Path.GetRelativePath(projectRoot, fullPath);
        return rel.Replace('\\', '/');
    }

    private static string? ReadMetaGuid(string metaPath)
    {
        if (!File.Exists(metaPath))
            return null;

        try
        {
            using var sr = new StreamReader(metaPath, Encoding.UTF8);
            for (int i = 0; i < 8; i++)
            {
                string? line = sr.ReadLine();
                if (line is null) break;
                if (line.StartsWith("guid:", StringComparison.Ordinal))
                {
                    string guid = line[5..].Trim();
                    if (guid.Length >= 16)
                        return guid.ToLowerInvariant();
                }
            }
        }
        catch
        {
            // Ignore unreadable meta
        }

        return null;
    }

    private static PrefabQuickScan? QuickScanPrefab(
        string fullPath,
        string assetPath,
        string guid,
        string descriptorFileIdToken,
        string descriptorGuidLower)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);

            string? firstLine = sr.ReadLine();
            if (firstLine is null || !firstLine.StartsWith("%YAML", StringComparison.Ordinal))
                return null;

            var scan = new PrefabQuickScan
            {
                AssetPath = assetPath,
                FullPath = fullPath,
                Guid = guid
            };

            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!scan.DirectHasDescriptor &&
                    line.Contains(descriptorGuidLower, StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("m_Script:", StringComparison.Ordinal) &&
                    line.Contains(descriptorFileIdToken, StringComparison.Ordinal))
                {
                    scan.DirectHasDescriptor = true;
                }
                else if (line.Contains("m_SourcePrefab:", StringComparison.Ordinal))
                {
                    string? refGuid = ExtractGuidFromInlineBrace(line);
                    if (!string.IsNullOrEmpty(refGuid))
                        scan.ReferencedPrefabGuids.Add(refGuid);
                }
            }

            return scan;
        }
        catch
        {
            return null;
        }
    }

    private static ParsedYamlFile? ParseUnityYaml(
        string fullPath,
        string assetPath,
        string assetGuid,
        string descriptorFileIdToken,
        string descriptorGuidLower)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 32768);

            string? firstLine = sr.ReadLine();
            if (firstLine is null || !firstLine.StartsWith("%YAML", StringComparison.Ordinal))
                return null;

            var parsed = new ParsedYamlFile
            {
                AssetPath = assetPath,
                AssetGuid = assetGuid
            };

            int currentClassId = 0;
            long currentFileId = 0;
            bool currentStripped = false;

            // Per-block scratch fields
            string? goName = null;
            long refGameObjectId = 0;
            long refFatherId = 0;
            int refRootOrder = int.MaxValue;
            long strippedSourceFileId = 0;
            string? strippedSourceGuid = null;
            long strippedPiId = 0;
            bool mbIsDescriptor = false;
            bool inSceneRootsList = false;

            ParsedPrefabInstance? currentPi = null;
            int piSection = 0; // 0=none, 1=modifications, 2=removedComponents, 3=removedGameObjects
            (long FileId, string Guid)? pendingModTarget = null;
            string? pendingModPropPath = null;

            void FlushBlock()
            {
                if (currentClassId == 1)
                {
                    if (currentStripped)
                    {
                        if (strippedSourceFileId != 0 && !string.IsNullOrEmpty(strippedSourceGuid) && strippedPiId != 0)
                            parsed.StrippedGameObjects.Add(new StrippedRef(currentFileId, strippedSourceFileId, strippedSourceGuid, strippedPiId));
                    }
                    else
                    {
                        parsed.LocalGameObjects[currentFileId] = goName ?? string.Empty;
                    }
                }
                else if (currentClassId == 4 || currentClassId == 224)
                {
                    if (currentStripped)
                    {
                        if (strippedSourceFileId != 0 && !string.IsNullOrEmpty(strippedSourceGuid) && strippedPiId != 0)
                            parsed.StrippedTransforms.Add(new StrippedRef(currentFileId, strippedSourceFileId, strippedSourceGuid, strippedPiId));
                    }
                    else if (refGameObjectId != 0)
                    {
                        parsed.LocalTransforms[currentFileId] = (refGameObjectId, refFatherId, refRootOrder);
                    }
                }
                else if (currentClassId == 114 && !currentStripped)
                {
                    if (mbIsDescriptor && refGameObjectId != 0)
                        parsed.DirectDescriptors.Add((currentFileId, refGameObjectId));
                }
                else if (currentClassId == 1001 && currentPi is not null)
                {
                    if (!string.IsNullOrEmpty(currentPi.SourcePrefabGuid))
                        parsed.PrefabInstances.Add(currentPi);
                }

                currentClassId = 0;
                currentFileId = 0;
                currentStripped = false;
                goName = null;
                refGameObjectId = 0;
                refFatherId = 0;
                refRootOrder = int.MaxValue;
                strippedSourceFileId = 0;
                strippedSourceGuid = null;
                strippedPiId = 0;
                mbIsDescriptor = false;
                inSceneRootsList = false;
                currentPi = null;
                piSection = 0;
                pendingModTarget = null;
                pendingModPropPath = null;
            }

            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.StartsWith("--- !u!", StringComparison.Ordinal))
                {
                    FlushBlock();
                    if (TryParseDocumentHeader(line, out int cls, out long fid, out bool stripped))
                    {
                        currentClassId = cls;
                        currentFileId = fid;
                        currentStripped = stripped;
                        if (cls == 1001)
                            currentPi = new ParsedPrefabInstance { FileId = fid };
                    }
                    continue;
                }

                if (currentClassId == 0)
                    continue;

                if (currentStripped && (currentClassId == 1 || currentClassId == 4 || currentClassId == 224))
                {
                    if (line.Contains("m_CorrespondingSourceObject:", StringComparison.Ordinal))
                    {
                        string combined = ReadCompleteBraceValue(line, sr);
                        TryExtractFileIdAndGuid(combined, out strippedSourceFileId, out strippedSourceGuid);
                    }
                    else if (line.Contains("m_PrefabInstance:", StringComparison.Ordinal))
                    {
                        TryExtractFileId(line, out strippedPiId);
                    }
                    continue;
                }

                if (currentClassId == 1)
                {
                    if (line.StartsWith("  m_Name:", StringComparison.Ordinal))
                    {
                        goName = UnescapeYamlScalar(line[9..].Trim());
                    }
                }
                else if (currentClassId == 4 || currentClassId == 224)
                {
                    if (line.StartsWith("  m_GameObject:", StringComparison.Ordinal))
                    {
                        TryExtractFileId(line, out refGameObjectId);
                    }
                    else if (line.StartsWith("  m_Father:", StringComparison.Ordinal))
                    {
                        TryExtractFileId(line, out refFatherId);
                    }
                    else if (line.StartsWith("  m_RootOrder:", StringComparison.Ordinal))
                    {
                        if (int.TryParse(line[14..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int order))
                            refRootOrder = order;
                    }
                }
                else if (currentClassId == 1660057539)
                {
                    if (line.StartsWith("  m_Roots:", StringComparison.Ordinal))
                    {
                        inSceneRootsList = !line.Contains("[]", StringComparison.Ordinal);
                    }
                    else if (inSceneRootsList && line.StartsWith("  - {", StringComparison.Ordinal))
                    {
                        if (TryExtractFileId(line, out long rootTrId) && rootTrId != 0)
                            parsed.SceneRoots.Add(rootTrId);
                    }
                    else if (inSceneRootsList && !line.StartsWith("  -", StringComparison.Ordinal) && !line.StartsWith("    ", StringComparison.Ordinal))
                    {
                        inSceneRootsList = false;
                    }
                }
                else if (currentClassId == 114)
                {
                    if (line.StartsWith("  m_GameObject:", StringComparison.Ordinal))
                    {
                        TryExtractFileId(line, out refGameObjectId);
                    }
                    else if (line.StartsWith("  m_Script:", StringComparison.Ordinal))
                    {
                        string combined = ReadCompleteBraceValue(line, sr);
                        if (combined.Contains(descriptorGuidLower, StringComparison.OrdinalIgnoreCase) &&
                            combined.Contains(descriptorFileIdToken, StringComparison.Ordinal))
                        {
                            mbIsDescriptor = true;
                        }
                    }
                }
                else if (currentClassId == 1001 && currentPi is not null)
                {
                    if (line.StartsWith("  m_SourcePrefab:", StringComparison.Ordinal))
                    {
                        string combined = ReadCompleteBraceValue(line, sr);
                        currentPi.SourcePrefabGuid = ExtractGuidFromInlineBrace(combined) ?? string.Empty;
                        piSection = 0;
                    }
                    else if (line.StartsWith("    m_TransformParent:", StringComparison.Ordinal))
                    {
                        TryExtractFileId(line, out long parentId);
                        currentPi.TransformParentId = parentId;
                    }
                    else if (line.StartsWith("    m_Modifications:", StringComparison.Ordinal))
                    {
                        piSection = line.Contains("[]", StringComparison.Ordinal) ? 0 : 1;
                        pendingModTarget = null;
                        pendingModPropPath = null;
                    }
                    else if (line.StartsWith("    m_RemovedComponents:", StringComparison.Ordinal))
                    {
                        piSection = line.Contains("[]", StringComparison.Ordinal) ? 0 : 2;
                    }
                    else if (line.StartsWith("    m_RemovedGameObjects:", StringComparison.Ordinal))
                    {
                        piSection = line.Contains("[]", StringComparison.Ordinal) ? 0 : 3;
                    }
                    else if (line.StartsWith("    m_Added", StringComparison.Ordinal))
                    {
                        piSection = 0;
                    }
                    else if (piSection == 1)
                    {
                        if (line.StartsWith("    - target:", StringComparison.Ordinal))
                        {
                            string combined = ReadCompleteBraceValue(line, sr);
                            if (TryExtractFileIdAndGuid(combined, out long tFid, out string? tGuid) && !string.IsNullOrEmpty(tGuid))
                                pendingModTarget = (tFid, tGuid);
                            else
                                pendingModTarget = null;
                            pendingModPropPath = null;
                        }
                        else if (line.StartsWith("      propertyPath:", StringComparison.Ordinal))
                        {
                            pendingModPropPath = line[19..].Trim();
                        }
                        else if (line.StartsWith("      value:", StringComparison.Ordinal) &&
                                 pendingModTarget is not null &&
                                 string.Equals(pendingModPropPath, "m_Name", StringComparison.Ordinal))
                        {
                            currentPi.NameOverrides[pendingModTarget.Value] = UnescapeYamlScalar(line[12..].Trim());
                        }
                    }
                    else if (piSection == 2 && line.StartsWith("    - {", StringComparison.Ordinal))
                    {
                        string combined = ReadCompleteBraceValue(line, sr);
                        if (TryExtractFileIdAndGuid(combined, out long rFid, out string? rGuid) && !string.IsNullOrEmpty(rGuid))
                            currentPi.RemovedComponents.Add((rFid, rGuid));
                    }
                    else if (piSection == 3 && line.StartsWith("    - {", StringComparison.Ordinal))
                    {
                        string combined = ReadCompleteBraceValue(line, sr);
                        if (TryExtractFileIdAndGuid(combined, out long rFid, out string? rGuid) && !string.IsNullOrEmpty(rGuid))
                            currentPi.RemovedGameObjects.Add((rFid, rGuid));
                    }
                }
            }

            FlushBlock();
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static List<ResolvedNode> ResolveYamlFile(
        ParsedYamlFile parsed,
        Func<string, List<ResolvedNode>> resolvePrefab)
    {
        var nodes = new List<ResolvedNode>();
        var localGoToNode = new Dictionary<long, int>();
        var transformToNode = new Dictionary<long, int>();
        var pendingParentTransform = new List<(int NodeIndex, long ParentTransformId)>();

        // 1. Add local GameObjects
        foreach (var (goId, name) in parsed.LocalGameObjects)
        {
            int idx = nodes.Count;
            var node = new ResolvedNode { Name = name };
            node.GameObjectAliases.Add((goId, parsed.AssetGuid));
            nodes.Add(node);
            localGoToNode[goId] = idx;
        }

        // Map local transforms -> nodes and record father transform IDs & root order
        foreach (var (trId, (goId, fatherId, rootOrder)) in parsed.LocalTransforms)
        {
            if (!localGoToNode.TryGetValue(goId, out int nodeIdx))
                continue;

            transformToNode[trId] = nodeIdx;
            nodes[nodeIdx].TransformAliases.Add((trId, parsed.AssetGuid));
            if (rootOrder < nodes[nodeIdx].RootOrder)
                nodes[nodeIdx].RootOrder = rootOrder;
            if (fatherId != 0)
                pendingParentTransform.Add((nodeIdx, fatherId));
        }

        // Group stripped refs by PrefabInstanceId for fast attachment
        var strippedGoByPi = new Dictionary<long, List<StrippedRef>>();
        foreach (var sr in parsed.StrippedGameObjects)
        {
            if (!strippedGoByPi.TryGetValue(sr.PrefabInstanceId, out var list))
            {
                list = [];
                strippedGoByPi[sr.PrefabInstanceId] = list;
            }
            list.Add(sr);
        }

        var strippedTrByPi = new Dictionary<long, List<StrippedRef>>();
        foreach (var sr in parsed.StrippedTransforms)
        {
            if (!strippedTrByPi.TryGetValue(sr.PrefabInstanceId, out var list))
            {
                list = [];
                strippedTrByPi[sr.PrefabInstanceId] = list;
            }
            list.Add(sr);
        }

        // 2. Expand PrefabInstances
        foreach (var pi in parsed.PrefabInstances)
        {
            var sourceNodes = resolvePrefab(pi.SourcePrefabGuid);
            if (sourceNodes.Count == 0)
            {
                // Model Prefab (e.g. .fbx) or non-YAML source: synthesize nodes for any stripped GameObjects
                // referencing this PrefabInstance (such as an FBX root carrying a VRCAvatarDescriptor).
                if (strippedGoByPi.TryGetValue(pi.FileId, out var modelStrippedGos))
                {
                    foreach (var sGo in modelStrippedGos)
                    {
                        int idx = nodes.Count;
                        string name = pi.NameOverrides.TryGetValue((sGo.SourceFileId, sGo.SourceGuid), out string? overridden)
                            ? overridden
                            : Path.GetFileNameWithoutExtension(parsed.AssetPath);

                        var node = new ResolvedNode { Name = name };
                        node.GameObjectAliases.Add((sGo.SourceFileId, sGo.SourceGuid));
                        node.GameObjectAliases.Add((sGo.LocalFileId, parsed.AssetGuid));
                        nodes.Add(node);
                        localGoToNode[sGo.LocalFileId] = idx;

                        if (pi.TransformParentId != 0)
                            pendingParentTransform.Add((idx, pi.TransformParentId));
                    }
                }
                continue;
            }

            int baseOffset = nodes.Count;
            var goAliasMap = new Dictionary<(long, string), int>();
            var trAliasMap = new Dictionary<(long, string), int>();

            for (int i = 0; i < sourceNodes.Count; i++)
            {
                var cloned = sourceNodes[i].Clone(baseOffset);
                int newIdx = baseOffset + i;

                // Apply m_Name overrides & removal markers
                foreach (var alias in cloned.GameObjectAliases)
                {
                    if (pi.NameOverrides.TryGetValue(alias, out string? newName))
                        cloned.Name = newName;
                    if (pi.RemovedGameObjects.Contains(alias))
                        cloned.Removed = true;
                    goAliasMap.TryAdd(alias, newIdx);
                }

                if (cloned.HasAvatarDescriptor && pi.RemovedComponents.Count > 0)
                {
                    bool removedDescriptor = cloned.DescriptorComponentAliases.Count > 0 &&
                                             cloned.DescriptorComponentAliases.Any(a => pi.RemovedComponents.Contains(a));
                    if (removedDescriptor)
                    {
                        cloned.HasAvatarDescriptor = false;
                        cloned.DescriptorComponentAliases.Clear();
                    }
                }

                foreach (var trAlias in cloned.TransformAliases)
                {
                    trAliasMap.TryAdd(trAlias, newIdx);
                }

                nodes.Add(cloned);

                if (cloned.ParentIndex == -1 && pi.TransformParentId != 0)
                {
                    pendingParentTransform.Add((newIdx, pi.TransformParentId));
                }
            }

            // Attach stripped GameObjects & Transforms defined in this file for this PrefabInstance
            if (strippedGoByPi.TryGetValue(pi.FileId, out var sGos))
            {
                foreach (var sGo in sGos)
                {
                    if (goAliasMap.TryGetValue((sGo.SourceFileId, sGo.SourceGuid), out int nodeIdx))
                    {
                        nodes[nodeIdx].GameObjectAliases.Add((sGo.LocalFileId, parsed.AssetGuid));
                        localGoToNode[sGo.LocalFileId] = nodeIdx;
                    }
                }
            }

            if (strippedTrByPi.TryGetValue(pi.FileId, out var sTrs))
            {
                foreach (var sTr in sTrs)
                {
                    if (trAliasMap.TryGetValue((sTr.SourceFileId, sTr.SourceGuid), out int nodeIdx))
                    {
                        nodes[nodeIdx].TransformAliases.Add((sTr.LocalFileId, parsed.AssetGuid));
                        transformToNode[sTr.LocalFileId] = nodeIdx;
                    }
                }
            }

            // Unity Nested Prefab / Prefab Variant FileID derivation:
            // derivedLocalFileId = sourceFileId ^ prefabInstanceFileId (exact 64-bit XOR).
            if (!parsed.AssetGuid.StartsWith("scene:", StringComparison.Ordinal))
            {
                for (int i = 0; i < sourceNodes.Count; i++)
                {
                    var cloned = nodes[baseOffset + i];
                    int goCount = cloned.GameObjectAliases.Count;
                    for (int a = 0; a < goCount; a++)
                    {
                        var existing = cloned.GameObjectAliases[a];
                        if (string.Equals(existing.Guid, pi.SourcePrefabGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            long derivedFid = existing.FileId ^ pi.FileId;
                            var derivedAlias = (derivedFid, parsed.AssetGuid);
                            if (!cloned.GameObjectAliases.Contains(derivedAlias))
                                cloned.GameObjectAliases.Add(derivedAlias);
                        }
                    }

                    int trCount = cloned.TransformAliases.Count;
                    for (int a = 0; a < trCount; a++)
                    {
                        var existing = cloned.TransformAliases[a];
                        if (string.Equals(existing.Guid, pi.SourcePrefabGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            long derivedFid = existing.FileId ^ pi.FileId;
                            var derivedAlias = (derivedFid, parsed.AssetGuid);
                            if (!cloned.TransformAliases.Contains(derivedAlias))
                                cloned.TransformAliases.Add(derivedAlias);
                        }
                    }

                    int compCount = cloned.DescriptorComponentAliases.Count;
                    for (int a = 0; a < compCount; a++)
                    {
                        var existing = cloned.DescriptorComponentAliases[a];
                        if (string.Equals(existing.Guid, pi.SourcePrefabGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            long derivedFid = existing.FileId ^ pi.FileId;
                            var derivedAlias = (derivedFid, parsed.AssetGuid);
                            if (!cloned.DescriptorComponentAliases.Contains(derivedAlias))
                                cloned.DescriptorComponentAliases.Add(derivedAlias);
                        }
                    }
                }
            }
        }

        // 3. Resolve parent transform links
        foreach (var (nodeIdx, parentTrId) in pendingParentTransform)
        {
            if (transformToNode.TryGetValue(parentTrId, out int parentNodeIdx) && parentNodeIdx != nodeIdx)
            {
                nodes[nodeIdx].ParentIndex = parentNodeIdx;
            }
        }

        // 4. Attach direct VRCAvatarDescriptor components (works for both local & stripped GameObjects!)
        foreach (var (compId, goId) in parsed.DirectDescriptors)
        {
            if (localGoToNode.TryGetValue(goId, out int nodeIdx))
            {
                nodes[nodeIdx].HasAvatarDescriptor = true;
                nodes[nodeIdx].DescriptorComponentAliases.Add((compId, parsed.AssetGuid));
            }
        }

        // 5. Apply SceneRoots (classId 1660057539) explicit root ordering when present
        for (int r = 0; r < parsed.SceneRoots.Count; r++)
        {
            if (transformToNode.TryGetValue(parsed.SceneRoots[r], out int rootNodeIdx))
            {
                nodes[rootNodeIdx].RootOrder = r;
            }
        }

        return nodes;
    }

    private static bool IsAncestorRemoved(List<ResolvedNode> nodes, int index)
    {
        int cur = nodes[index].ParentIndex;
        int guard = 0;
        while (cur >= 0 && cur < nodes.Count && guard++ < 256)
        {
            if (nodes[cur].Removed)
                return true;
            cur = nodes[cur].ParentIndex;
        }
        return false;
    }

    private static string BuildHierarchyPath(List<ResolvedNode> nodes, int index)
    {
        var segments = new List<string>(4);
        int cur = index;
        int guard = 0;
        while (cur >= 0 && cur < nodes.Count && guard++ < 256)
        {
            segments.Add(nodes[cur].Name);
            cur = nodes[cur].ParentIndex;
        }
        segments.Reverse();
        return string.Join('/', segments);
    }

    private static string ReadCompleteBraceValue(string firstLine, StreamReader sr)
    {
        int openIdx = firstLine.IndexOf('{');
        if (openIdx < 0 || firstLine.IndexOf('}', openIdx) >= 0)
            return firstLine;

        var sb = new StringBuilder(firstLine);
        for (int i = 0; i < 4; i++)
        {
            string? next = sr.ReadLine();
            if (next is null) break;
            sb.Append(' ').Append(next.Trim());
            if (next.Contains('}'))
                break;
        }
        return sb.ToString();
    }

    private static bool TryParseDocumentHeader(string line, out int classId, out long fileId, out bool stripped)
    {
        // Format: --- !u!<classId> &<fileId>[ stripped]
        classId = 0;
        fileId = 0;
        stripped = false;

        int ampIdx = line.IndexOf('&');
        if (ampIdx < 8)
            return false;

        if (!int.TryParse(line.AsSpan(7, ampIdx - 7).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out classId))
            return false;

        ReadOnlySpan<char> rest = line.AsSpan(ampIdx + 1).Trim();
        int spaceIdx = rest.IndexOf(' ');
        if (spaceIdx >= 0)
        {
            stripped = rest[(spaceIdx + 1)..].Contains("stripped", StringComparison.Ordinal);
            rest = rest[..spaceIdx];
        }

        return long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId);
    }

    private static bool TryExtractFileId(string text, out long fileId)
    {
        fileId = 0;
        int idx = text.IndexOf("fileID:", StringComparison.Ordinal);
        if (idx < 0) return false;
        ReadOnlySpan<char> span = text.AsSpan(idx + 7).TrimStart();
        int end = 0;
        if (end < span.Length && span[end] == '-') end++;
        while (end < span.Length && char.IsDigit(span[end])) end++;
        if (end == 0) return false;
        return long.TryParse(span[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId);
    }

    private static string? ExtractGuidFromInlineBrace(string text)
    {
        int idx = text.IndexOf("guid:", StringComparison.Ordinal);
        if (idx < 0) return null;
        ReadOnlySpan<char> span = text.AsSpan(idx + 5).TrimStart();
        int end = 0;
        while (end < span.Length && IsHexChar(span[end])) end++;
        if (end < 16) return null;
        return span[..end].ToString().ToLowerInvariant();
    }

    private static bool TryExtractFileIdAndGuid(string text, out long fileId, out string? guid)
    {
        guid = ExtractGuidFromInlineBrace(text);
        return TryExtractFileId(text, out fileId);
    }

    private static bool IsHexChar(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    internal static string UnescapeYamlScalar(string raw)
    {
        if (raw.Length < 2)
            return raw;

        if (raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (raw[0] == '"' && raw[^1] == '"')
        {
            var sb = new StringBuilder(raw.Length - 2);
            for (int i = 1; i < raw.Length - 1; i++)
            {
                char c = raw[i];
                if (c != '\\' || i + 1 >= raw.Length - 1)
                {
                    sb.Append(c);
                    continue;
                }

                char next = raw[++i];
                switch (next)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u' when i + 4 < raw.Length - 1:
                        if (int.TryParse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codeUnit))
                        {
                            sb.Append((char)codeUnit);
                            i += 4;
                        }
                        else
                        {
                            sb.Append("\\u");
                        }
                        break;
                    case 'x' when i + 2 < raw.Length - 1:
                        if (int.TryParse(raw.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int byteVal))
                        {
                            sb.Append((char)byteVal);
                            i += 2;
                        }
                        else
                        {
                            sb.Append("\\x");
                        }
                        break;
                    default:
                        sb.Append(next);
                        break;
                }
            }
            return sb.ToString();
        }

        return raw;
    }
}
