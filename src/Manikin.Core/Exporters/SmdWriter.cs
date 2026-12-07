using System.Globalization;
using System.Numerics;
using System.Text;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.Exporters;

public sealed class BodygroupDefinition
{
    public string Name { get; init; } = string.Empty;
    public List<string> StudioSmdFiles { get; } = [];
    public bool IncludeBlank { get; init; } = true;
}

public sealed class SmdExportManifest
{
    public string? HeadFlexSmd { get; set; }
    public string? ExpressionsVta { get; set; }
    public List<VtaFlexFrameInfo> FlexFrames { get; } = [];
    public bool HasFacialFlexes =>
        !string.IsNullOrWhiteSpace(HeadFlexSmd) &&
        !string.IsNullOrWhiteSpace(ExpressionsVta) &&
        FlexFrames.Count > 0;
    public List<string> AlwaysVisibleChunks { get; } = [];
    public List<(string BodygroupName, string SmdFileName)> BodygroupSmds { get; } = [];
    public List<BodygroupDefinition> Bodygroups { get; } = [];
    public Dictionary<string, string> DerivedMaterialAliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string ReferenceSmd { get; set; } = "reference.smd";
    public string ProportionsSmd { get; set; } = "a_proportions.smd";
    public string PhysicsSmd { get; set; } = "physics.smd";
    public string? ViewmodelArmsSmd { get; set; }
    public List<string> ViewmodelArmsChunks { get; } = [];
    public int TotalExportedTriangles { get; set; }
    public int MaxSingleBodygroupVertices { get; set; }
    public List<string> Warnings { get; } = [];
}

public static class SmdWriter
{
    public const int StudioMdlMaxVerticesPerChunk = 14_500;

    /// <summary>
    /// Unconditional safe triangle ceiling per <c>$Body</c> <c>mstudiomodel_t</c> chunk.
    /// Worst-case unshared vertices = 4,500 * 3 = 13,500 (&lt; half of signed int16 32,767),
    /// eliminating L4D2 combat/incap <c>CStudioRender::AddDecal</c> / <c>CMeshDX8</c> 16-bit
    /// vertex-index wrap-around spikes regardless of compiler (<c>nekomdl.exe</c> or <c>studiomdl.exe</c>).
    /// Each <c>$Body</c> has <c>nummodels == 1</c> and consumes 0 bits in Source <c>m_nBody</c>.
    /// </summary>
    public const int MaxTrianglesPerBodyModelChunk = 4_500;

    /// <summary>
    /// Source Engine DX9 CMeshDX8::LockIndexBuffer hard cap is 32,768 indices (10,922 triangles) per material submesh.
    /// Splitting each material submesh at 8,500 triangles (25,500 indices) and 14,000 unique vertices guarantees
    /// safe drawcalls even for high-poly avatars compiled with nekomdl.exe.
    /// </summary>
    public const int MaxTrianglesPerMaterialChunk = 8_500;
    public const int MaxUniqueVerticesPerMaterialChunk = 14_000;

    private const int MaxDerivedMaterialNameLength = 48;

    public static SmdExportManifest ExportAll(
        RetargetedModel model,
        string outputDir,
        IReadOnlyDictionary<int, string> materialSafeNames,
        bool splitForStudioMdl,
        bool generateOutline = false,
        float outlineWidthInches = 0.08f)
    {
        Directory.CreateDirectory(outputDir);
        var manifest = new SmdExportManifest();

        // 1. Build reference skeleton that shares exact bone list with proportionSkeleton
        //    (core bones keep official reference pose; auxiliary bones keep their proportion local pose so delta = 0)
        var refFullSkeleton = new List<SmdBone>(model.ProportionSkeleton.Count);
        for (int i = 0; i < model.ProportionSkeleton.Count; i++)
        {
            if (i < model.ReferenceSkeleton.Count)
            {
                refFullSkeleton.Add(model.ReferenceSkeleton[i]);
            }
            else
            {
                refFullSkeleton.Add(model.ProportionSkeleton[i]);
            }
        }

        WriteSkeletonOnlySmd(Path.Combine(outputDir, manifest.ReferenceSmd), refFullSkeleton);
        WriteSkeletonOnlySmd(Path.Combine(outputDir, manifest.ProportionsSmd), model.ProportionSkeleton);
        WriteRagdollPhysicsSmd(Path.Combine(outputDir, manifest.PhysicsSmd), model.ProportionSkeleton);

        var reservedBaseMaterials = new HashSet<string>(materialSafeNames.Values, StringComparer.OrdinalIgnoreCase)
        {
            "default_mat",
            "outline_hull"
        };

        // 2. AlwaysVisible parts: isolate primary facial-flex head mesh for VTA alignment + chunk remaining body geometry
        var alwaysVisibleParts = model.MeshParts
            .Where(p => p.ExportMode == PartExportMode.AlwaysVisible)
            .ToList();

        RetargetedMeshPart? flexHeadPart = alwaysVisibleParts
            .Where(p => p.FlexChannels.Count > 0 && p.Vertices.Count > 0)
            .OrderByDescending(p => p.FlexChannels.Count)
            .ThenByDescending(p => p.FlexChannels.Sum(c => c.VertexIndices.Length))
            .FirstOrDefault();

        var frontCulledMaterials = new HashSet<int>();
        foreach (var mat in model.Materials)
        {
            if (mat.CullMode == MaterialCullMode.Front)
                frontCulledMaterials.Add(mat.Index);
        }

        var alwaysTriangles = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>();
        foreach (var part in alwaysVisibleParts)
        {
            if (ReferenceEquals(part, flexHeadPart))
            {
                ExportFlexHeadOrFallback(
                    part,
                    model.ProportionSkeleton,
                    outputDir,
                    materialSafeNames,
                    splitForStudioMdl,
                    generateOutline,
                    outlineWidthInches,
                    reservedBaseMaterials,
                    alwaysTriangles,
                    manifest,
                    frontCulledMaterials);
            }
            else
            {
                CollectTriangles(part, materialSafeNames, alwaysTriangles, generateOutline, outlineWidthInches, frontCulledMaterials);
            }
        }

        manifest.TotalExportedTriangles += alwaysTriangles.Count;

        if (alwaysTriangles.Count == 0 && manifest.HeadFlexSmd is null)
        {
            // Write a minimal valid body chunk so studiomdl never fails on empty geometry
            string emptyChunk = "body_part0.smd";
            WriteMeshSmd(Path.Combine(outputDir, emptyChunk), model.ProportionSkeleton, []);
            manifest.AlwaysVisibleChunks.Add(emptyChunk);
        }
        else if (alwaysTriangles.Count > 0)
        {
            int maxTrisPerChunk = MaxTrianglesPerBodyModelChunk;
            int chunkIndex = 0;
            for (int offset = 0; offset < alwaysTriangles.Count; offset += maxTrisPerChunk)
            {
                int count = Math.Min(maxTrisPerChunk, alwaysTriangles.Count - offset);
                string fileName = $"body_part{chunkIndex++}.smd";
                var slice = alwaysTriangles.GetRange(offset, count);
                var chunkedSlice = ChunkTrianglesByMaterial(slice, reservedBaseMaterials, manifest.DerivedMaterialAliases);
                WriteMeshSmd(Path.Combine(outputDir, fileName), model.ProportionSkeleton, chunkedSlice);
                manifest.AlwaysVisibleChunks.Add(fileName);
            }
        }

        // 3. BodygroupToggle parts (max 31 distinct $BodyGroup blocks):
        //    - Ungrouped part => independent $BodyGroup with 1 studio + blank.
        //    - Named group G => aggregate by (GroupName = G, OptionIndex = k):
        //      * Parts sharing (G, k) are merged into a single bg_<group>_opt<k>.smd (preserving all materials).
        //      * 1 option slot in G => IncludeBlank = true (so the merged set can be toggled off).
        //      * 2+ option slots in G => IncludeBlank = false by default (pure A/B replacement without bald/blank),
        //        unless overridden via model.BodygroupIncludeBlankOverrides[G] == true.
        var usedBgNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedSmdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var namedGroupBuckets = new Dictionary<string, (string RawKey, SortedDictionary<int, List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>> Options)>(StringComparer.OrdinalIgnoreCase);
        var emitOrder = new List<(bool IsNamedGroup, string Key, RetargetedMeshPart? SinglePart)>();
        int bgIdx = 0;

        foreach (var part in model.MeshParts.Where(p => p.ExportMode == PartExportMode.BodygroupToggle))
        {
            if (!string.IsNullOrWhiteSpace(part.BodygroupGroup))
            {
                string groupKey = part.BodygroupGroup.Trim();
                int optIdx = Math.Clamp(part.BodygroupOptionIndex, 1, 8);
                if (!namedGroupBuckets.TryGetValue(groupKey, out var bucket))
                {
                    bucket = (groupKey, new SortedDictionary<int, List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>>());
                    namedGroupBuckets[groupKey] = bucket;
                    emitOrder.Add((true, groupKey, null));
                }
                if (!bucket.Options.TryGetValue(optIdx, out var optTris))
                {
                    optTris = [];
                    bucket.Options[optIdx] = optTris;
                }
                CollectTriangles(part, materialSafeNames, optTris, generateOutline, outlineWidthInches, frontCulledMaterials);
            }
            else
            {
                emitOrder.Add((false, part.Name, part));
            }
        }

        string AllocateUniqueSmdName(string desiredBase)
        {
            string candidate = $"{desiredBase}.smd";
            int suffix = 1;
            while (!usedSmdNames.Add(candidate))
            {
                candidate = $"{desiredBase}_{suffix++}.smd";
            }
            return candidate;
        }

        foreach (var entry in emitOrder)
        {
            if (!entry.IsNamedGroup)
            {
                var part = entry.SinglePart!;
                var tris = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>();
                CollectTriangles(part, materialSafeNames, tris, generateOutline, outlineWidthInches, frontCulledMaterials);
                if (tris.Count == 0) continue;

                manifest.TotalExportedTriangles += tris.Count;
                int bgVerts = tris.Count * 3;
                if (bgVerts > manifest.MaxSingleBodygroupVertices)
                    manifest.MaxSingleBodygroupVertices = bgVerts;

                if (splitForStudioMdl && bgVerts > StudioMdlMaxVerticesPerChunk)
                {
                    manifest.Warnings.Add(
                        $"L4N bodygroup '{part.Name}' has {tris.Count} triangles ({bgVerts} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.");
                }

                int currentBgIndex = bgIdx++;
                string safePart = MakeSafeIdentifier(part.Name, $"part_{currentBgIndex}");
                string smdName = AllocateUniqueSmdName($"bg_{currentBgIndex}_{safePart}");
                var chunkedTris = ChunkTrianglesByMaterial(tris, reservedBaseMaterials, manifest.DerivedMaterialAliases);
                WriteMeshSmd(Path.Combine(outputDir, smdName), model.ProportionSkeleton, chunkedTris);

                // Single toggleable part => 2 submodels (1 studio + 1 blank): L4N displays UTF-8 name directly without ⭐
                string uniqueBg = FormatL4nBodygroupName(part.Name, totalSubmodels: 2, fallbackIndex: currentBgIndex, usedBgNames);

                var singleDef = new BodygroupDefinition
                {
                    Name = uniqueBg,
                    IncludeBlank = true
                };
                singleDef.StudioSmdFiles.Add(smdName);
                manifest.Bodygroups.Add(singleDef);
                manifest.BodygroupSmds.Add((uniqueBg, smdName));
            }
            else
            {
                var bucket = namedGroupBuckets[entry.Key];
                var nonEmptyOptions = bucket.Options.Where(kv => kv.Value.Count > 0).ToList();
                if (nonEmptyOptions.Count == 0) continue;

                int groupIndex = manifest.Bodygroups.Count;
                string safeGroup = MakeSafeIdentifier(bucket.RawKey, $"group_{groupIndex}");
                bool includeBlank = nonEmptyOptions.Count <= 1
                    ? true
                    : (model.BodygroupIncludeBlankOverrides.TryGetValue(bucket.RawKey, out bool ov) && ov);

                int totalSubmodels = nonEmptyOptions.Count + (includeBlank ? 1 : 0);
                // L4N rule (verified via left4neko.dll v2.51.0): nummodels > 2 REQUIRES leading "⭐" (UTF-8 E2 AD 90);
                // nummodels == 2 displays UTF-8 name verbatim without stripping "⭐".
                string uniqueGroup = FormatL4nBodygroupName(bucket.RawKey, totalSubmodels, fallbackIndex: groupIndex, usedBgNames);

                var groupDef = new BodygroupDefinition
                {
                    Name = uniqueGroup,
                    IncludeBlank = includeBlank
                };

                foreach (var (optIdx, tris) in nonEmptyOptions)
                {
                    manifest.TotalExportedTriangles += tris.Count;
                    int bgVerts = tris.Count * 3;
                    if (bgVerts > manifest.MaxSingleBodygroupVertices)
                        manifest.MaxSingleBodygroupVertices = bgVerts;

                    if (splitForStudioMdl && bgVerts > StudioMdlMaxVerticesPerChunk)
                    {
                        manifest.Warnings.Add(
                            $"L4N bodygroup '{uniqueGroup}' option {optIdx} has {tris.Count} triangles ({bgVerts} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.");
                    }

                    string smdName = AllocateUniqueSmdName($"bg_{safeGroup}_opt{optIdx}");
                    var chunkedTris = ChunkTrianglesByMaterial(tris, reservedBaseMaterials, manifest.DerivedMaterialAliases);
                    WriteMeshSmd(Path.Combine(outputDir, smdName), model.ProportionSkeleton, chunkedTris);

                    groupDef.StudioSmdFiles.Add(smdName);
                    manifest.BodygroupSmds.Add((groupDef.Name, smdName));
                }

                manifest.Bodygroups.Add(groupDef);
            }
        }

        int headPartCount = manifest.HeadFlexSmd is not null ? 1 : 0;
        int totalBodyparts = headPartCount + manifest.AlwaysVisibleChunks.Count + manifest.Bodygroups.Count;
        if (totalBodyparts > ConvertOptions.MaxTotalStudioBodyparts)
        {
            manifest.Warnings.Add(
                $"Total bodyparts ({headPartCount + manifest.AlwaysVisibleChunks.Count} body chunks + {manifest.Bodygroups.Count} L4N bodygroups = {totalBodyparts}) exceeds Source MAXSTUDIOBODYPARTS ({ConvertOptions.MaxTotalStudioBodyparts}). Use nekomdl.exe or reduce L4N bodygroups.");
        }

        // 4. First-person viewmodel arms (auto-split into multiple $Body SMDs whenever > 14,500 corner vertices)
        if (model.ViewmodelArmsMesh is not null && model.ViewmodelSkeleton.Count > 0)
        {
            var vmTris = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>();
            CollectTriangles(model.ViewmodelArmsMesh, materialSafeNames, vmTris, frontCulledMaterials: frontCulledMaterials);
            if (vmTris.Count > 0)
            {
                int maxVmTrisPerChunk = MaxTrianglesPerBodyModelChunk;
                int vmChunkIndex = 0;
                for (int offset = 0; offset < vmTris.Count; offset += maxVmTrisPerChunk)
                {
                    int count = Math.Min(maxVmTrisPerChunk, vmTris.Count - offset);
                    string vmFileName = vmChunkIndex == 0 ? "v_arms.smd" : $"v_arms_part{vmChunkIndex}.smd";
                    vmChunkIndex++;
                    var slice = vmTris.GetRange(offset, count);
                    var chunkedVmTris = ChunkTrianglesByMaterial(slice, reservedBaseMaterials, manifest.DerivedMaterialAliases);
                    WriteMeshSmd(Path.Combine(outputDir, vmFileName), model.ViewmodelSkeleton, chunkedVmTris);
                    manifest.ViewmodelArmsChunks.Add(vmFileName);
                }

                manifest.ViewmodelArmsSmd = manifest.ViewmodelArmsChunks[0];
            }
        }

        return manifest;
    }

    private static void ExportFlexHeadOrFallback(
        RetargetedMeshPart part,
        IReadOnlyList<SmdBone> bones,
        string outputDir,
        IReadOnlyDictionary<int, string> materialSafeNames,
        bool splitForStudioMdl,
        bool generateOutline,
        float outlineWidthInches,
        HashSet<string> reservedBaseMaterials,
        List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> alwaysTriangles,
        SmdExportManifest manifest,
        HashSet<int>? frontCulledMaterials = null)
    {
        var flexVertexSet = new HashSet<int>();
        foreach (var ch in part.FlexChannels)
        {
            for (int i = 0; i < ch.VertexIndices.Length; i++)
                flexVertexSet.Add(ch.VertexIndices[i]);
        }

        if (flexVertexSet.Count == 0)
        {
            CollectTriangles(part, materialSafeNames, alwaysTriangles, generateOutline, outlineWidthInches, frontCulledMaterials);
            return;
        }

        // Count total base triangles of this part and identify which submeshes carry flex vertices.
        // Prefer keeping entire flex-carrying submeshes intact in head_flex.smd (avoiding nose/mouth
        // expression-boundary fractures on high-poly faces) and only fall back to per-triangle isolation
        // if even the flex submeshes alone exceed MaxTrianglesPerMaterialChunk.
        int totalBaseVerts = 0;
        var flexSubMeshSet = new HashSet<int>();
        int flexSubMeshTris = 0;
        for (int smIdx = 0; smIdx < part.SubMeshes.Count; smIdx++)
        {
            var sm = part.SubMeshes[smIdx];
            if (frontCulledMaterials is not null && frontCulledMaterials.Contains(sm.MaterialIndex))
                continue;
            int end = Math.Min(sm.StartVertex + sm.VertexCount, part.Vertices.Count);
            int valid = Math.Max(0, end - sm.StartVertex);
            int smTris = valid / 3;
            totalBaseVerts += smTris * 3;

            bool smHasFlex = false;
            for (int i = sm.StartVertex; i < end; i++)
            {
                if (flexVertexSet.Contains(i))
                {
                    smHasFlex = true;
                    break;
                }
            }
            if (smHasFlex)
            {
                flexSubMeshSet.Add(smIdx);
                flexSubMeshTris += smTris;
            }
        }

        bool needsSpill = totalBaseVerts > MaxTrianglesPerBodyModelChunk * 3;
        bool isolateFlexSubMeshesOnly = needsSpill && flexSubMeshTris <= MaxTrianglesPerMaterialChunk;
        bool isolateFlexTrianglesOnly = needsSpill && !isolateFlexSubMeshesOnly;
        // Exempt facial meshes carrying blink/viseme FlexChannels from inverted-hull outline extrusion
        // to eliminate nose-tip / mouth-corner dark spikes during expressions and close-up lighting.
        bool allowOutline = generateOutline && outlineWidthInches > 0.005f && part.FlexChannels.Count == 0 && !IsOutlineExcludedPart(part.Name);

        var headFlexTris = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>();
        var headExportedVertIndices = new List<int>();

        for (int smIdx = 0; smIdx < part.SubMeshes.Count; smIdx++)
        {
            var sm = part.SubMeshes[smIdx];
            // Source Engine has no Cull Front: skip inverted-hull front-culled submeshes so they never render inside-out over the nose/face.
            if (frontCulledMaterials is not null && frontCulledMaterials.Contains(sm.MaterialIndex))
                continue;
            string matName = ResolveSubMeshMaterialName(sm.MaterialIndex, materialSafeNames);
            bool matExcluded = IsOutlineExcludedPart(matName);
            bool smInFlex = flexSubMeshSet.Contains(smIdx);
            int end = Math.Min(sm.StartVertex + sm.VertexCount, part.Vertices.Count);
            for (int i = sm.StartVertex; i + 2 < end; i += 3)
            {
                var v0 = part.Vertices[i];
                var v1 = part.Vertices[i + 1];
                var v2 = part.Vertices[i + 2];

                bool keepInHeadFlex = !needsSpill
                    || (isolateFlexSubMeshesOnly && smInFlex)
                    || (isolateFlexTrianglesOnly && (flexVertexSet.Contains(i) || flexVertexSet.Contains(i + 1) || flexVertexSet.Contains(i + 2)));
                if (keepInHeadFlex)
                {
                    headFlexTris.Add((matName, v0, v1, v2));
                    headExportedVertIndices.Add(i);
                    headExportedVertIndices.Add(i + 1);
                    headExportedVertIndices.Add(i + 2);
                }
                else
                {
                    alwaysTriangles.Add((matName, v0, v1, v2));
                }

                if (allowOutline && !matExcluded)
                {
                    // Outline hull triangles go into alwaysTriangles so head_flex.smd stays pure base vertices matching VTA frame 0
                    alwaysTriangles.Add((
                        "outline_hull",
                        ExtrudeOutlineVertex(v0, outlineWidthInches),
                        ExtrudeOutlineVertex(v2, outlineWidthInches),
                        ExtrudeOutlineVertex(v1, outlineWidthInches)));
                }
            }
        }

        if (headFlexTris.Count == 0)
            return;

        string vtaName = "expressions.vta";
        string vtaPath = Path.Combine(outputDir, vtaName);
        var frames = VtaWriter.Write(vtaPath, bones, part, headExportedVertIndices);
        if (frames.Count == 0)
        {
            alwaysTriangles.AddRange(headFlexTris);
            return;
        }

        string headSmdName = "head_flex.smd";
        var chunkedHeadTris = ChunkTrianglesByMaterial(headFlexTris, reservedBaseMaterials, manifest.DerivedMaterialAliases);
        WriteMeshSmd(Path.Combine(outputDir, headSmdName), bones, chunkedHeadTris);

        manifest.HeadFlexSmd = headSmdName;
        manifest.ExpressionsVta = vtaName;
        manifest.FlexFrames.AddRange(frames);
        manifest.TotalExportedTriangles += headFlexTris.Count;

        if (splitForStudioMdl && headFlexTris.Count * 3 > StudioMdlMaxVerticesPerChunk)
        {
            manifest.Warnings.Add(
                $"Facial flex head SMD '{headSmdName}' has {headFlexTris.Count} triangles ({headFlexTris.Count * 3} corner vertices), which may exceed stock studiomdl single-SMD limit. Consider nekomdl.exe if compilation fails.");
        }
    }

    private static string ResolveSubMeshMaterialName(int materialIndex, IReadOnlyDictionary<int, string> materialSafeNames)
    {
        return materialSafeNames.TryGetValue(materialIndex, out var n) ? n : "default_mat";
    }

    private static void CollectTriangles(
        RetargetedMeshPart part,
        IReadOnlyDictionary<int, string> materialSafeNames,
        List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> target,
        bool generateOutline = false,
        float outlineWidthInches = 0.08f,
        HashSet<int>? frontCulledMaterials = null)
    {
        // Exempt facial meshes carrying blink/viseme FlexChannels from inverted-hull outline extrusion
        // to eliminate nose-tip / mouth-corner dark spikes during expressions and close-up lighting.
        bool allowOutline = generateOutline && outlineWidthInches > 0.005f && part.FlexChannels.Count == 0 && !IsOutlineExcludedPart(part.Name);
        foreach (var sm in part.SubMeshes)
        {
            if (frontCulledMaterials is not null && frontCulledMaterials.Contains(sm.MaterialIndex))
                continue;
            string matName = ResolveSubMeshMaterialName(sm.MaterialIndex, materialSafeNames);
            bool matExcluded = IsOutlineExcludedPart(matName);
            int end = Math.Min(sm.StartVertex + sm.VertexCount, part.Vertices.Count);
            for (int i = sm.StartVertex; i + 2 < end; i += 3)
            {
                var v0 = part.Vertices[i];
                var v1 = part.Vertices[i + 1];
                var v2 = part.Vertices[i + 2];
                target.Add((matName, v0, v1, v2));
                if (allowOutline && !matExcluded)
                {
                    target.Add((
                        "outline_hull",
                        ExtrudeOutlineVertex(v0, outlineWidthInches),
                        ExtrudeOutlineVertex(v2, outlineWidthInches),
                        ExtrudeOutlineVertex(v1, outlineWidthInches)));
                }
            }
        }
    }

    private static bool IsOutlineExcludedPart(string name)
    {
        return name.Contains("eye", StringComparison.OrdinalIgnoreCase)
            || name.Contains("lash", StringComparison.OrdinalIgnoreCase)
            || name.Contains("brow", StringComparison.OrdinalIgnoreCase)
            || name.Contains("mouth", StringComparison.OrdinalIgnoreCase)
            || name.Contains("teeth", StringComparison.OrdinalIgnoreCase)
            || name.Contains("tongue", StringComparison.OrdinalIgnoreCase)
            || name.Contains("blush", StringComparison.OrdinalIgnoreCase)
            || name.Contains("face", StringComparison.OrdinalIgnoreCase)
            || name.Contains("head", StringComparison.OrdinalIgnoreCase)
            || name.Contains("skin", StringComparison.OrdinalIgnoreCase)
            || name.Contains("nose", StringComparison.OrdinalIgnoreCase)
            || name.Contains("cheek", StringComparison.OrdinalIgnoreCase)
            || name.Contains("lip", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ear", StringComparison.OrdinalIgnoreCase);
    }

    private static RetargetedVertex ExtrudeOutlineVertex(RetargetedVertex v, float width)
    {
        Vector3 n = v.Normal.LengthSquared() > 1e-6f ? Vector3.Normalize(v.Normal) : Vector3.UnitZ;
        return new RetargetedVertex
        {
            Position = v.Position + n * width,
            Normal = -n,
            Uv = v.Uv,
            Bone0 = v.Bone0,
            Bone1 = v.Bone1,
            Bone2 = v.Bone2,
            Weight0 = v.Weight0,
            Weight1 = v.Weight1,
            Weight2 = v.Weight2,
            LinkCount = v.LinkCount
        };
    }

    public static void WriteSkeletonOnlySmd(string path, IReadOnlyList<SmdBone> bones)
    {
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
        WriteHeaderAndSkeleton(sw, bones);
    }

    public static void WriteMeshSmd(
        string path,
        IReadOnlyList<SmdBone> bones,
        IReadOnlyList<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> triangles)
    {
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false), bufferSize: 65536);
        WriteHeaderAndSkeleton(sw, bones);
        sw.WriteLine("triangles");

        foreach (var (matName, v0, v1, v2) in triangles)
        {
            sw.WriteLine(matName);
            WriteVertex(sw, v0);
            WriteVertex(sw, v1);
            WriteVertex(sw, v2);
        }

        sw.WriteLine("end");
    }

    private static void WriteHeaderAndSkeleton(StreamWriter sw, IReadOnlyList<SmdBone> bones)
    {
        var inv = CultureInfo.InvariantCulture;
        sw.WriteLine("version 1");
        sw.WriteLine("nodes");
        for (int i = 0; i < bones.Count; i++)
        {
            var b = bones[i];
            sw.WriteLine(string.Create(inv, $"  {b.Id} \"{b.Name}\" {b.ParentId}"));
        }
        sw.WriteLine("end");
        sw.WriteLine("skeleton");
        sw.WriteLine("  time 0");
        for (int i = 0; i < bones.Count; i++)
        {
            var b = bones[i];
            sw.WriteLine(string.Create(inv,
                $"    {b.Id} {b.LocalPosition.X:F6} {b.LocalPosition.Y:F6} {b.LocalPosition.Z:F6} {b.LocalRotationEuler.X:F6} {b.LocalRotationEuler.Y:F6} {b.LocalRotationEuler.Z:F6}"));
        }
        sw.WriteLine("end");
    }

    private static void WriteVertex(StreamWriter sw, RetargetedVertex v)
    {
        var inv = CultureInfo.InvariantCulture;
        if (v.LinkCount <= 1)
        {
            sw.WriteLine(string.Create(inv,
                $"  {v.Bone0} {v.Position.X:F6} {v.Position.Y:F6} {v.Position.Z:F6} {v.Normal.X:F6} {v.Normal.Y:F6} {v.Normal.Z:F6} {v.Uv.X:F6} {v.Uv.Y:F6} 1 {v.Bone0} 1.000000"));
        }
        else if (v.LinkCount == 2)
        {
            sw.WriteLine(string.Create(inv,
                $"  {v.Bone0} {v.Position.X:F6} {v.Position.Y:F6} {v.Position.Z:F6} {v.Normal.X:F6} {v.Normal.Y:F6} {v.Normal.Z:F6} {v.Uv.X:F6} {v.Uv.Y:F6} 2 {v.Bone0} {v.Weight0:F6} {v.Bone1} {v.Weight1:F6}"));
        }
        else
        {
            sw.WriteLine(string.Create(inv,
                $"  {v.Bone0} {v.Position.X:F6} {v.Position.Y:F6} {v.Position.Z:F6} {v.Normal.X:F6} {v.Normal.Y:F6} {v.Normal.Z:F6} {v.Uv.X:F6} {v.Uv.Y:F6} 3 {v.Bone0} {v.Weight0:F6} {v.Bone1} {v.Weight1:F6} {v.Bone2} {v.Weight2:F6}"));
        }
    }

    public readonly record struct RagdollPhysicsHull(
        int BoneId,
        string BoneName,
        Vector3 Center,
        Vector3 AxisX,
        Vector3 AxisY,
        Vector3 AxisZ,
        Vector3 HalfExtents);

    /// <summary>
    /// Writes a proportion-adaptive, bind-pose strictly zero-overlap multi-hull ragdoll collision SMD
    /// (one closed OBB per major limb/torso bone) so studiomdl builds a stable VPhysics .phy
    /// without broken $jointcollide directives or bind-pose self-intersection explosions.
    /// </summary>
    public static void WriteRagdollPhysicsSmd(string path, IReadOnlyList<SmdBone> bones)
    {
        var hulls = BuildRagdollPhysicsHulls(bones);
        var tris = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>(hulls.Count * 12);
        foreach (var h in hulls)
        {
            AppendObbHull(tris, h);
        }

        WriteMeshSmd(path, bones, tris);
    }

    /// <summary>
    /// Computes proportion-adaptive ragdoll OBB hulls for the 11 standard ValveBiped ragdoll bones
    /// and enforces strict pairwise 3D OBB SAT separation in bind pose across any body scale.
    /// </summary>
    public static List<RagdollPhysicsHull> BuildRagdollPhysicsHulls(IReadOnlyList<SmdBone> bones)
    {
        if (bones.Count == 0)
            return [];

        if (bones[0].WorldMatrix.M44 == 0f)
        {
            var copy = bones.ToList();
            SmdSkeletonParser.RecomputeWorldMatrices(copy);
            bones = copy;
        }

        var byName = bones.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // Estimate overall proportion scale relative to a standard ~57" foot-to-head ValveBiped skeleton
        float skelHeight = 57.0f;
        if (byName.TryGetValue("ValveBiped.Bip01_Head1", out var headB))
        {
            float footZ = 0f;
            if (byName.TryGetValue("ValveBiped.Bip01_L_Foot", out var lfB) &&
                byName.TryGetValue("ValveBiped.Bip01_R_Foot", out var rfB))
                footZ = MathF.Min(lfB.WorldPosition.Z, rfB.WorldPosition.Z);
            else if (byName.TryGetValue("ValveBiped.Bip01_Pelvis", out var pelB))
                footZ = MathF.Max(0f, pelB.WorldPosition.Z - 35f);
            float h = headB.WorldPosition.Z - footZ;
            if (h > 10f) skelHeight = h;
        }
        float scale = Math.Clamp(skelHeight / 57.0f, 0.45f, 1.45f);

        float thighSpacing = (byName.TryGetValue("ValveBiped.Bip01_L_Thigh", out var ltB) &&
                              byName.TryGetValue("ValveBiped.Bip01_R_Thigh", out var rtB))
            ? Vector3.Distance(ltB.WorldPosition, rtB.WorldPosition)
            : 6.8f * scale;
        float calfSpacing = (byName.TryGetValue("ValveBiped.Bip01_L_Calf", out var lcB) &&
                             byName.TryGetValue("ValveBiped.Bip01_R_Calf", out var rcB))
            ? Vector3.Distance(lcB.WorldPosition, rcB.WorldPosition)
            : 6.4f * scale;
        float shoulderSpacing = (byName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out var luaB) &&
                                 byName.TryGetValue("ValveBiped.Bip01_R_UpperArm", out var ruaB))
            ? Vector3.Distance(luaB.WorldPosition, ruaB.WorldPosition)
            : 10.5f * scale;

        var hulls = new List<RagdollPhysicsHull>(11);

        static RagdollPhysicsHull MakeSegmentObb(
            SmdBone bone,
            Vector3 p0,
            Vector3 p1,
            float insetStart,
            float insetEnd,
            float halfWidthX,
            float halfDepthY)
        {
            Vector3 delta = p1 - p0;
            float len = delta.Length();
            Vector3 segDir = len > 1e-4f ? delta / len : Vector3.UnitZ;

            float maxInset = MathF.Max(0f, len - 1.0f);
            float totalInset = insetStart + insetEnd;
            if (totalInset > maxInset && totalInset > 1e-5f)
            {
                float ratio = maxInset / totalInset;
                insetStart *= ratio;
                insetEnd *= ratio;
            }

            Vector3 a = p0 + segDir * insetStart;
            Vector3 b = p1 - segDir * insetEnd;
            Vector3 center = 0.5f * (a + b);
            Vector3 segVec = b - a;

            // Align OBB directly to the bone's local WorldMatrix orthonormal frame so VPhysics / bone-local
            // convex hulls never suffer diagonal sqrt(2) bloat from ValveBiped bone roll (e.g. Thigh roll).
            var rot = SourceMath.ExtractRotationMatrix(bone.WorldMatrix);
            Vector3 bx = new(rot.M11, rot.M12, rot.M13);
            Vector3 by = new(rot.M21, rot.M22, rot.M23);
            Vector3 bz = new(rot.M31, rot.M32, rot.M33);

            if (bx.LengthSquared() < 1e-6f || by.LengthSquared() < 1e-6f || bz.LengthSquared() < 1e-6f)
            {
                Vector3 refLateral = MathF.Abs(Vector3.Dot(segDir, Vector3.UnitX)) < 0.85f ? Vector3.UnitX : Vector3.UnitY;
                by = Vector3.Normalize(Vector3.Cross(segDir, refLateral));
                bx = Vector3.Normalize(Vector3.Cross(by, segDir));
                bz = segDir;
            }
            else
            {
                bx = Vector3.Normalize(bx);
                by = Vector3.Normalize(by);
                bz = Vector3.Normalize(bz);
                if (Vector3.Dot(Vector3.Cross(bx, by), bz) < 0f)
                    bz = -bz;
            }

            float dotX = MathF.Abs(Vector3.Dot(segDir, bx));
            float dotY = MathF.Abs(Vector3.Dot(segDir, by));
            float dotZ = MathF.Abs(Vector3.Dot(segDir, bz));

            float wHalf = MathF.Max(0.25f, halfWidthX);
            float dHalf = MathF.Max(0.25f, halfDepthY);
            float hx, hy, hz;

            if (dotX >= dotY && dotX >= dotZ)
            {
                hx = MathF.Max(0.45f, 0.5f * MathF.Abs(Vector3.Dot(segVec, bx)));
                if (MathF.Abs(Vector3.Dot(by, Vector3.UnitX)) >= MathF.Abs(Vector3.Dot(bz, Vector3.UnitX)))
                {
                    hy = wHalf;
                    hz = dHalf;
                }
                else
                {
                    hy = dHalf;
                    hz = wHalf;
                }
            }
            else if (dotY >= dotZ)
            {
                hy = MathF.Max(0.45f, 0.5f * MathF.Abs(Vector3.Dot(segVec, by)));
                if (MathF.Abs(Vector3.Dot(bx, Vector3.UnitX)) >= MathF.Abs(Vector3.Dot(bz, Vector3.UnitX)))
                {
                    hx = wHalf;
                    hz = dHalf;
                }
                else
                {
                    hx = dHalf;
                    hz = wHalf;
                }
            }
            else
            {
                hz = MathF.Max(0.45f, 0.5f * MathF.Abs(Vector3.Dot(segVec, bz)));
                if (MathF.Abs(Vector3.Dot(bx, Vector3.UnitX)) >= MathF.Abs(Vector3.Dot(by, Vector3.UnitX)))
                {
                    hx = wHalf;
                    hy = dHalf;
                }
                else
                {
                    hx = dHalf;
                    hy = wHalf;
                }
            }

            return new RagdollPhysicsHull(
                bone.Id,
                bone.Name,
                center,
                bx,
                by,
                bz,
                new Vector3(hx, hy, hz));
        }

        // 1. Pelvis: lifted slightly above hip joint plane so Thighs below never collide with Pelvis
        if (byName.TryGetValue("ValveBiped.Bip01_Pelvis", out var pelvis))
        {
            Vector3 p0 = pelvis.WorldPosition;
            Vector3 p1;
            if (byName.TryGetValue("ValveBiped.Bip01_Spine1", out var s1) &&
                Vector3.Distance(p0, s1.WorldPosition) >= 2.4f * scale)
            {
                p1 = s1.WorldPosition;
            }
            else if (byName.TryGetValue("ValveBiped.Bip01_Spine2", out var s2))
            {
                p1 = Vector3.Lerp(p0, s2.WorldPosition, 0.45f);
            }
            else
            {
                p1 = p0 + new Vector3(0f, 0f, 5.5f * scale);
            }
            float segLen = Vector3.Distance(p0, p1);
            float pelW = Math.Clamp(MathF.Min(3.4f * scale, 0.48f * thighSpacing + 0.6f * scale), 1.6f, 4.4f);
            float pelD = Math.Clamp(2.8f * scale, 1.3f, 3.6f);
            hulls.Add(MakeSegmentObb(
                pelvis,
                p0,
                p1,
                insetStart: MathF.Max(0.45f * scale, 0.14f * segLen),
                insetEnd: MathF.Max(0.45f * scale, 0.14f * segLen),
                halfWidthX: pelW,
                halfDepthY: pelD));
        }

        // 2. Spine2: inset from both Spine2 base (Pelvis clearance) and Neck1 (Head1 clearance), width strictly inside shoulders
        float estUpperArmRadius = Math.Clamp(1.65f * scale, 0.70f, 2.0f);
        if (byName.TryGetValue("ValveBiped.Bip01_Spine2", out var spine2))
        {
            Vector3 p0 = spine2.WorldPosition;
            Vector3 p1 = byName.TryGetValue("ValveBiped.Bip01_Neck1", out var neck1)
                ? neck1.WorldPosition
                : p0 + new Vector3(0f, 0f, 9.5f * scale);
            float segLen = Vector3.Distance(p0, p1);
            float maxChestW = MathF.Max(1.2f, 0.5f * shoulderSpacing - estUpperArmRadius - 0.65f * scale);
            float chestW = Math.Clamp(MathF.Min(3.8f * scale, maxChestW), 1.2f, 4.2f);
            float chestD = Math.Clamp(3.1f * scale, 1.4f, 4.0f);
            hulls.Add(MakeSegmentObb(
                spine2,
                p0,
                p1,
                insetStart: MathF.Max(0.70f * scale, 0.12f * segLen),
                insetEnd: MathF.Max(0.85f * scale, 0.18f * segLen),
                halfWidthX: chestW,
                halfDepthY: chestD));
        }

        // 3. Head1: lifted above neck joint so Spine2 & Head1 have clean vertical separation
        if (byName.TryGetValue("ValveBiped.Bip01_Head1", out var head))
        {
            Vector3 p0 = head.WorldPosition;
            float headH = Math.Clamp(7.0f * scale, 3.8f, 9.5f);
            float headR = Math.Clamp(2.8f * scale, 1.5f, 3.6f);
            hulls.Add(MakeSegmentObb(
                head,
                p0,
                p0 + new Vector3(0f, 0f, headH),
                insetStart: MathF.Max(0.65f * scale, 0.14f * headH),
                insetEnd: 0.35f * scale,
                halfWidthX: headR,
                halfDepthY: headR));
        }

        // 4-7. Arms (UpperArm & Forearm, left & right)
        void AddLimbHull(string boneName, string childName, float baseRadius, float maxRadius, float startFrac, float endFrac, float minGapStart, float minGapEnd, float maxInterGap)
        {
            if (!byName.TryGetValue(boneName, out var b)) return;
            Vector3 p0 = b.WorldPosition;
            Vector3 p1 = byName.TryGetValue(childName, out var c)
                ? c.WorldPosition
                : p0 + new Vector3(0f, 0f, -8.0f * scale);
            float len = Vector3.Distance(p0, p1);
            if (len < 1.5f) p1 = p0 + new Vector3(0f, 0f, -4.0f * scale);
            len = Vector3.Distance(p0, p1);

            float r = MathF.Min(baseRadius * scale, MathF.Min(0.16f * len, maxInterGap));
            r = Math.Clamp(r, 0.25f, maxRadius);

            hulls.Add(MakeSegmentObb(
                b,
                p0,
                p1,
                insetStart: MathF.Max(minGapStart * scale, startFrac * len),
                insetEnd: MathF.Max(minGapEnd * scale, endFrac * len),
                halfWidthX: r,
                halfDepthY: r));
        }

        AddLimbHull("ValveBiped.Bip01_L_UpperArm", "ValveBiped.Bip01_L_Forearm", 1.75f, 2.1f, 0.22f, 0.14f, 1.05f, 0.70f, 3.0f);
        AddLimbHull("ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_L_Hand", 1.45f, 1.8f, 0.14f, 0.10f, 0.70f, 0.45f, 3.0f);
        AddLimbHull("ValveBiped.Bip01_R_UpperArm", "ValveBiped.Bip01_R_Forearm", 1.75f, 2.1f, 0.22f, 0.14f, 1.05f, 0.70f, 3.0f);
        AddLimbHull("ValveBiped.Bip01_R_Forearm", "ValveBiped.Bip01_R_Hand", 1.45f, 1.8f, 0.14f, 0.10f, 0.70f, 0.45f, 3.0f);

        // 8-11. Legs (Thigh & Calf, left & right): radius strictly constrained by actual L-R spacing
        float maxThighR = MathF.Max(0.25f, 0.38f * thighSpacing - 0.18f * scale);
        float maxCalfR = MathF.Max(0.25f, 0.38f * calfSpacing - 0.18f * scale);
        AddLimbHull("ValveBiped.Bip01_L_Thigh", "ValveBiped.Bip01_L_Calf", 2.25f, 2.6f, 0.19f, 0.14f, 1.15f, 0.80f, maxThighR);
        AddLimbHull("ValveBiped.Bip01_L_Calf", "ValveBiped.Bip01_L_Foot", 1.80f, 2.1f, 0.14f, 0.10f, 0.80f, 0.50f, maxCalfR);
        AddLimbHull("ValveBiped.Bip01_R_Thigh", "ValveBiped.Bip01_R_Calf", 2.25f, 2.6f, 0.19f, 0.14f, 1.15f, 0.80f, maxThighR);
        AddLimbHull("ValveBiped.Bip01_R_Calf", "ValveBiped.Bip01_R_Foot", 1.80f, 2.1f, 0.14f, 0.10f, 0.80f, 0.50f, maxCalfR);

        // Exact 3D OBB SAT iterative separation guarantee: enforce strict positive clearance >= targetGap between ALL hull pairs
        float targetGap = MathF.Max(0.18f, 0.25f * scale);
        const float minExtent = 0.20f;
        for (int iter = 0; iter < 40; iter++)
        {
            bool anyAdjusted = false;
            for (int i = 0; i < hulls.Count; i++)
            {
                for (int j = i + 1; j < hulls.Count; j++)
                {
                    var a = hulls[i];
                    var b = hulls[j];
                    float gap = ComputeObbSatSeparation(in a, in b, out Vector3 sepAxis);
                    if (gap >= targetGap) continue;

                    float needed = (targetGap - gap) + 0.04f;
                    // Shrink each hull along its local axis most aligned with sepAxis, shifting its center away from the neighbor
                    hulls[i] = ShrinkHullAwayAlongAxis(in a, sepAxis, needed * 0.52f, minExtent);
                    hulls[j] = ShrinkHullAwayAlongAxis(in b, -sepAxis, needed * 0.52f, minExtent);
                    anyAdjusted = true;
                }
            }
            if (!anyAdjusted) break;
        }

        return hulls;
    }

    /// <summary>
    /// Computes the exact 3D OBB Separating Axis Theorem (SAT) signed distance between two hulls.
    /// Positive value = strictly separated by that distance (inches); <= 0 = touching or overlapping.
    /// </summary>
    public static float ComputeObbSatSeparation(in RagdollPhysicsHull a, in RagdollPhysicsHull b, out Vector3 bestAxisAtoB)
    {
        var ha = a;
        var hb = b;
        Vector3 d = hb.Center - ha.Center;
        ReadOnlySpan<Vector3> axesA = [ha.AxisX, ha.AxisY, ha.AxisZ];
        ReadOnlySpan<Vector3> axesB = [hb.AxisX, hb.AxisY, hb.AxisZ];

        float maxGap = float.NegativeInfinity;
        Vector3 bestAxis = d.LengthSquared() > 1e-8f ? Vector3.Normalize(d) : Vector3.UnitZ;

        void TestAxis(Vector3 rawAxis)
        {
            float lenSq = rawAxis.LengthSquared();
            if (lenSq < 1e-8f) return;
            Vector3 L = rawAxis / MathF.Sqrt(lenSq);

            float projA = ha.HalfExtents.X * MathF.Abs(Vector3.Dot(ha.AxisX, L))
                        + ha.HalfExtents.Y * MathF.Abs(Vector3.Dot(ha.AxisY, L))
                        + ha.HalfExtents.Z * MathF.Abs(Vector3.Dot(ha.AxisZ, L));
            float projB = hb.HalfExtents.X * MathF.Abs(Vector3.Dot(hb.AxisX, L))
                        + hb.HalfExtents.Y * MathF.Abs(Vector3.Dot(hb.AxisY, L))
                        + hb.HalfExtents.Z * MathF.Abs(Vector3.Dot(hb.AxisZ, L));
            float dist = MathF.Abs(Vector3.Dot(d, L));
            float gap = dist - (projA + projB);
            if (gap > maxGap)
            {
                maxGap = gap;
                bestAxis = Vector3.Dot(d, L) >= 0f ? L : -L;
            }
        }

        for (int i = 0; i < 3; i++) TestAxis(axesA[i]);
        for (int i = 0; i < 3; i++) TestAxis(axesB[i]);
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                TestAxis(Vector3.Cross(axesA[i], axesB[j]));
            }
        }

        bestAxisAtoB = bestAxis;
        return maxGap;
    }

    private static RagdollPhysicsHull ShrinkHullAwayAlongAxis(
        in RagdollPhysicsHull h,
        Vector3 towardNeighborDir,
        float trimDistance,
        float minHalfExtent)
    {
        Vector3[] axes = [h.AxisX, h.AxisY, h.AxisZ];
        float[] extents = [h.HalfExtents.X, h.HalfExtents.Y, h.HalfExtents.Z];
        float[] dots =
        [
            Vector3.Dot(h.AxisX, towardNeighborDir),
            Vector3.Dot(h.AxisY, towardNeighborDir),
            Vector3.Dot(h.AxisZ, towardNeighborDir)
        ];

        // Sort local axes by descending |dot| with towardNeighborDir so we trim the most-aligned face first
        // and cascade to secondary axes if the primary axis hits minHalfExtent on narrow-hip skeletons.
        int[] order = [0, 1, 2];
        if (MathF.Abs(dots[order[1]]) > MathF.Abs(dots[order[0]])) (order[0], order[1]) = (order[1], order[0]);
        if (MathF.Abs(dots[order[2]]) > MathF.Abs(dots[order[1]])) (order[1], order[2]) = (order[2], order[1]);
        if (MathF.Abs(dots[order[1]]) > MathF.Abs(dots[order[0]])) (order[0], order[1]) = (order[1], order[0]);

        Vector3 center = h.Center;
        float remaining = trimDistance;

        foreach (int idx in order)
        {
            if (remaining <= 1e-4f) break;
            float absDot = MathF.Abs(dots[idx]);
            if (absDot < 0.15f) continue;

            float maxFaceTrim = MathF.Max(0f, (extents[idx] - minHalfExtent) * 2f);
            if (maxFaceTrim <= 1e-5f) continue;

            float reqFaceTrim = remaining / absDot;
            float appliedFaceTrim = MathF.Min(reqFaceTrim, maxFaceTrim);
            float halfTrim = appliedFaceTrim * 0.5f;
            float sign = dots[idx] >= 0f ? 1f : -1f;

            extents[idx] = MathF.Max(minHalfExtent, extents[idx] - halfTrim);
            center -= axes[idx] * (sign * halfTrim);
            remaining -= appliedFaceTrim * absDot;
        }

        return h with { Center = center, HalfExtents = new Vector3(extents[0], extents[1], extents[2]) };
    }

    private static void AppendObbHull(
        List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> tris,
        in RagdollPhysicsHull h)
    {
        Vector3 u = h.AxisX * h.HalfExtents.X;
        Vector3 v = h.AxisY * h.HalfExtents.Y;
        Vector3 w = h.AxisZ * h.HalfExtents.Z;
        Vector3 a = h.Center - w;
        Vector3 b = h.Center + w;

        Vector3[] c =
        [
            a - u - v, a + u - v, a + u + v, a - u + v,
            b - u - v, b + u - v, b + u + v, b - u + v
        ];

        int[,] faces =
        {
            {0, 2, 1}, {0, 3, 2}, // bottom
            {4, 5, 6}, {4, 6, 7}, // top
            {0, 1, 5}, {0, 5, 4}, // side 1
            {1, 2, 6}, {1, 6, 5}, // side 2
            {2, 3, 7}, {2, 7, 6}, // side 3
            {3, 0, 4}, {3, 4, 7}  // side 4
        };

        int hullBoneId = h.BoneId;
        for (int f = 0; f < 12; f++)
        {
            Vector3 p0 = c[faces[f, 0]];
            Vector3 p1 = c[faces[f, 1]];
            Vector3 p2 = c[faces[f, 2]];
            Vector3 n = Vector3.Cross(p1 - p0, p2 - p0);
            n = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitZ;

            RetargetedVertex Mk(Vector3 p) => new()
            {
                Position = p,
                Normal = n,
                Uv = Vector2.Zero,
                Bone0 = hullBoneId,
                Weight0 = 1.0f,
                LinkCount = 1
            };

            tris.Add(("phys", Mk(p0), Mk(p1), Mk(p2)));
        }
    }

    private sealed class MaterialChunkState(string baseMaterialName)
    {
        public string BaseMaterialName { get; } = baseMaterialName;
        public string CurrentMaterialName { get; set; } = baseMaterialName;
        public int ChunkIndex { get; set; } = 1;
        public int TriangleCount { get; set; }
        public HashSet<VertexKey> UniqueVertices { get; } = [];
    }

    private readonly record struct VertexKey(
        long Px, long Py, long Pz,
        long Nx, long Ny, long Nz,
        long U, long V,
        int B0, int B1, int B2,
        int W0, int W1, int W2,
        int Links)
    {
        public static VertexKey From(in RetargetedVertex v)
        {
            int links = Math.Clamp(v.LinkCount, 1, 3);
            return new VertexKey(
                (long)Math.Round(v.Position.X * 1_000_000.0),
                (long)Math.Round(v.Position.Y * 1_000_000.0),
                (long)Math.Round(v.Position.Z * 1_000_000.0),
                (long)Math.Round(v.Normal.X * 1_000_000.0),
                (long)Math.Round(v.Normal.Y * 1_000_000.0),
                (long)Math.Round(v.Normal.Z * 1_000_000.0),
                (long)Math.Round(v.Uv.X * 1_000_000.0),
                (long)Math.Round(v.Uv.Y * 1_000_000.0),
                v.Bone0,
                links >= 2 ? v.Bone1 : 0,
                links >= 3 ? v.Bone2 : 0,
                links == 1 ? 1_000_000 : (int)Math.Round(v.Weight0 * 1_000_000.0),
                links >= 2 ? (int)Math.Round(v.Weight1 * 1_000_000.0) : 0,
                links >= 3 ? (int)Math.Round(v.Weight2 * 1_000_000.0) : 0,
                links);
        }
    }

    private static List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> ChunkTrianglesByMaterial(
        IReadOnlyList<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)> triangles,
        HashSet<string> reservedBaseMaterials,
        Dictionary<string, string> derivedMaterialAliases)
    {
        var states = new Dictionary<string, MaterialChunkState>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string MatName, RetargetedVertex V0, RetargetedVertex V1, RetargetedVertex V2)>(triangles.Count);

        for (int i = 0; i < triangles.Count; i++)
        {
            var (baseMatName, v0, v1, v2) = triangles[i];
            if (!states.TryGetValue(baseMatName, out var state))
            {
                state = new MaterialChunkState(baseMatName);
                states[baseMatName] = state;
            }

            var k0 = VertexKey.From(in v0);
            var k1 = VertexKey.From(in v1);
            var k2 = VertexKey.From(in v2);

            int addedVerts = 0;
            if (!state.UniqueVertices.Contains(k0)) addedVerts++;
            if (!k1.Equals(k0) && !state.UniqueVertices.Contains(k1)) addedVerts++;
            if (!k2.Equals(k0) && !k2.Equals(k1) && !state.UniqueVertices.Contains(k2)) addedVerts++;

            if (state.TriangleCount > 0 &&
                (state.TriangleCount + 1 > MaxTrianglesPerMaterialChunk ||
                 state.UniqueVertices.Count + addedVerts > MaxUniqueVerticesPerMaterialChunk))
            {
                state.ChunkIndex++;
                state.TriangleCount = 0;
                state.UniqueVertices.Clear();
                state.CurrentMaterialName = BuildDerivedMaterialName(
                    state.BaseMaterialName,
                    state.ChunkIndex,
                    reservedBaseMaterials,
                    derivedMaterialAliases);
                derivedMaterialAliases[state.CurrentMaterialName] = state.BaseMaterialName;
            }

            state.TriangleCount++;
            state.UniqueVertices.Add(k0);
            state.UniqueVertices.Add(k1);
            state.UniqueVertices.Add(k2);
            result.Add((state.CurrentMaterialName, v0, v1, v2));
        }

        return result;
    }

    private static string BuildDerivedMaterialName(
        string baseMaterialName,
        int chunkIndex,
        HashSet<string> reservedBaseMaterials,
        Dictionary<string, string> derivedMaterialAliases)
    {
        string safeBase = MakeSafeIdentifier(baseMaterialName, "mat");
        string suffix = $"_chunk{chunkIndex}";
        string prefix = safeBase.Length + suffix.Length > MaxDerivedMaterialNameLength
            ? safeBase[..Math.Max(1, MaxDerivedMaterialNameLength - suffix.Length)]
            : safeBase;
        string candidate = prefix + suffix;

        int disambig = 1;
        while (reservedBaseMaterials.Contains(candidate) ||
               (derivedMaterialAliases.TryGetValue(candidate, out var existingBase) &&
                !string.Equals(existingBase, baseMaterialName, StringComparison.OrdinalIgnoreCase)))
        {
            string altSuffix = $"_chunk{chunkIndex}_{disambig++}";
            string altPrefix = safeBase.Length + altSuffix.Length > MaxDerivedMaterialNameLength
                ? safeBase[..Math.Max(1, MaxDerivedMaterialNameLength - altSuffix.Length)]
                : safeBase;
            candidate = altPrefix + altSuffix;
        }

        return candidate;
    }

    public const int MaxL4nBodygroupNameUtf8Bytes = 48;
    public const string L4nMultiOptionStarPrefix = "\u2B50"; // UTF-8 E2 AD 90 ("⭐")

    /// <summary>
    /// Formats a QC <c>$BodyGroup</c> display name for Left4Neko (<c>left4neko.dll</c> v2.51.0):
    /// preserves readable Unicode (Chinese/Japanese/Latin/digits), strips QC-unsafe quotes/backslashes/control chars,
    /// enforces the mandatory leading <c>"⭐"</c> when <paramref name="totalSubmodels"/> &gt; 2 (and strips any leading
    /// <c>"⭐"</c> when == 2), truncates at <see cref="Rune"/> boundaries to &lt;= 48 UTF-8 bytes, and deduplicates
    /// against <paramref name="usedNames"/>.
    /// </summary>
    public static string FormatL4nBodygroupName(
        string? rawName,
        int totalSubmodels,
        int fallbackIndex,
        ISet<string> usedNames)
    {
        var sb = new StringBuilder(rawName?.Length ?? 0);
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            bool prevSpace = false;
            foreach (Rune rune in rawName.EnumerateRunes())
            {
                int v = rune.Value;
                if (v < 0x20 || v == 0x7F || v == '"' || v == '\'' || v == '\\')
                    continue;
                if (Rune.IsWhiteSpace(rune))
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                sb.Append(rune);
                prevSpace = false;
            }
        }

        string cleaned = sb.ToString().Trim();
        // Strip any existing leading ⭐ (and following whitespace) to avoid double-star or leftover star on 2-option groups
        while (cleaned.StartsWith(L4nMultiOptionStarPrefix, StringComparison.Ordinal))
        {
            cleaned = cleaned[L4nMultiOptionStarPrefix.Length..].TrimStart();
        }

        if (string.IsNullOrEmpty(cleaned))
            cleaned = $"part_{fallbackIndex}";

        string prefix = totalSubmodels > 2 ? L4nMultiOptionStarPrefix : string.Empty;
        int prefixBytes = Encoding.UTF8.GetByteCount(prefix);

        string BuildCandidate(string core, string suffix)
        {
            int suffixBytes = Encoding.UTF8.GetByteCount(suffix);
            int maxCoreBytes = Math.Max(1, MaxL4nBodygroupNameUtf8Bytes - prefixBytes - suffixBytes);
            string truncatedCore = TruncateUtf8ByRune(core, maxCoreBytes).TrimEnd();
            if (string.IsNullOrEmpty(truncatedCore))
                truncatedCore = "p";
            return $"{prefix}{truncatedCore}{suffix}";
        }

        string candidate = BuildCandidate(cleaned, string.Empty);
        int dupIndex = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = BuildCandidate(cleaned, $"_{dupIndex++}");
        }
        return candidate;
    }

    private static string TruncateUtf8ByRune(string text, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(text) || maxUtf8Bytes <= 0)
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        int usedBytes = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > maxUtf8Bytes)
                break;
            sb.Append(rune);
            usedBytes += runeBytes;
        }
        return sb.ToString();
    }

    public static string MakeSafeIdentifier(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_')
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch == '-' || ch == ' ' || ch == '.')
                sb.Append('_');
        }
        string s = sb.ToString().Trim('_');
        if (string.IsNullOrEmpty(s)) return fallback;
        if (char.IsAsciiDigit(s[0])) s = "p_" + s;
        return s.Length > 32 ? s[..32] : s;
    }
}
