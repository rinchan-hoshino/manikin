using System.Numerics;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;

namespace Manikin.Core.Compiler;

public sealed record PreviewUpdateResult(
    AvatarPreviewData PreviewData,
    bool FullGeometryRebuild,
    IReadOnlyList<string> ChangedPartNames,
    int CacheHits,
    int RecompiledParts);

/// <summary>
/// Stateful compiled-result cache for an <see cref="AvatarScene"/> preview session.
/// Decouples material decoding (once per scene) and global skeleton retargeting
/// (<see cref="CompiledRetargetContext"/>) so toggling parts is O(1) (~0ms).
/// </summary>
public sealed class AvatarPreviewSession
{
    private readonly record struct RetargetContextKey(
        SurvivorKind TargetSurvivor,
        bool MatchReferenceHeight,
        bool UniformMedianSurvivorHeight,
        float HeightScale,
        float GroundOffsetInches,
        float ArmFoldAngleDeg,
        Vector3 WeaponHandOffset,
        int MaxBoneCount,
        int MaxJiggleBoneCount,
        bool JiggleEnabled,
        bool SkirtThighBlend,
        bool GenerateFirstPersonArms,
        string FirstPersonArmOverridesKey,
        string PhysBoneChainOverridesKey)
    {
        public static RetargetContextKey FromOptions(ConvertOptions o) => new(
            o.TargetSurvivor,
            o.MatchReferenceHeight,
            o.UniformMedianSurvivorHeight,
            MathF.Round(o.HeightScale, 4),
            MathF.Round(o.GroundOffsetInches, 4),
            MathF.Round(o.ArmFoldAngleDeg, 3),
            new Vector3(
                MathF.Round(o.WeaponHandOffset.X, 4),
                MathF.Round(o.WeaponHandOffset.Y, 4),
                MathF.Round(o.WeaponHandOffset.Z, 4)),
            o.MaxBoneCount,
            o.MaxJiggleBoneCount,
            o.EnableJiggleBones && o.JiggleConeAngleDeg > 0.5f,
            o.SkirtThighBlend,
            o.GenerateFirstPersonArms,
            BuildBoolMapSignature(o.FirstPersonArmPartOverrides),
            BuildBoolMapSignature(o.PhysBoneChainOverrides));

        private static string BuildBoolMapSignature(IReadOnlyDictionary<string, bool> map)
        {
            if (map.Count == 0) return string.Empty;
            return string.Join("|", map
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key.ToLowerInvariant()}={(kv.Value ? '1' : '0')}"));
        }
    }

    private readonly AvatarScene _baseScene;
    private readonly AvatarRetargetPipeline _pipeline;
    private readonly IReadOnlyList<PreviewMaterial> _cachedMaterials;
    private readonly HashSet<int> _armInfluencedPartIndices = [];
    private readonly HashSet<int> _bodyCandidatePartIndices = [];
    private readonly HashSet<string> _recommended1PPartNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, RetargetedMeshPart> _cachedUnculledBodyParts = [];
    private readonly Dictionary<int, RetargetedMeshPart> _cachedIntact1PBodyParts = [];
    private readonly LivePreviewCompileCache _liveCompileCache = new();
    private readonly object _liveCompileLock = new();
    private readonly string _defaultLiveSandboxDir;

    private RetargetContextKey? _activeContextKey;
    private CompiledRetargetContext? _context;
    private AvatarPreviewData? _previewData;
    private int _nextPartGeometryVersion = 1;

    public AvatarPreviewSession(AvatarScene baseScene, AvatarRetargetPipeline? pipeline = null)
    {
        _baseScene = baseScene;
        _pipeline = pipeline ?? new AvatarRetargetPipeline();
        _cachedMaterials = ManikinConverter.BuildPreviewMaterials(baseScene.Materials);
        string safeSessionName = Exporters.SmdWriter.MakeSafeIdentifier(baseScene.Name, "avatar");
        _defaultLiveSandboxDir = Path.Combine(
            Path.GetTempPath(),
            "ManikinLivePreviewCache",
            $"{safeSessionName}_{Guid.NewGuid():N}");
    }

    public LivePreviewCompileCache LiveCompileCache => _liveCompileCache;
    public string DefaultLiveSandboxDirectory => _defaultLiveSandboxDir;

    public IReadOnlyList<PreviewMaterial> CachedMaterials => _cachedMaterials;
    public CompiledRetargetContext? ActiveContext => _context;

    public PreviewUpdateResult UpdatePreview(ConvertOptions options)
    {
        var key = RetargetContextKey.FromOptions(options);
        if (_context is null || _previewData is null || _activeContextKey != key)
        {
            return RebuildFullContext(options, key);
        }

        // Fast path: global retarget context is unchanged; sync part visibility in O(1).
        var retargeted = _previewData.RetargetedModel!;
        bool armVisibilityChanged = SyncPartExportModes(options, _previewData, retargeted, _armInfluencedPartIndices, out bool alwaysVisibleChanged);
        var changedNames = new List<string>();
        int recompiledParts = 0;

        if (alwaysVisibleChanged && _bodyCandidatePartIndices.Count > 0)
        {
            var partModePairs = new List<(AvatarMeshPart Part, PartExportMode Mode)>(_baseScene.MeshParts.Count);
            for (int i = 0; i < _baseScene.MeshParts.Count; i++)
            {
                partModePairs.Add((_baseScene.MeshParts[i], retargeted.MeshParts[i].ExportMode));
            }
            var culledByOrig = AvatarRetargetPipeline.CullOccludedBodySkinParts(_baseScene, partModePairs);
            foreach (int bIdx in _bodyCandidatePartIndices)
            {
                var srcPart = _baseScene.MeshParts[bIdx];
                var effective = culledByOrig.TryGetValue(srcPart, out var culled) ? culled : srcPart;
                var mode = retargeted.MeshParts[bIdx].ExportMode;
                var rPart = _pipeline.RetargetPart(_baseScene, effective, _context, mode);
                var pPart = ManikinConverter.BuildPreviewMeshPart(rPart, NextGeometryVersion());
                retargeted.MeshParts[bIdx] = rPart;
                _previewData.Parts[bIdx] = pPart;
                changedNames.Add(srcPart.Name);
                recompiledParts++;
            }
            _previewData.TotalTriangles = _previewData.Parts.Sum(p => p.TriangleCount);
        }

        if ((armVisibilityChanged || (alwaysVisibleChanged && _bodyCandidatePartIndices.Count > 0)) && options.GenerateFirstPersonArms && _context.ViewmodelSkeleton.Count > 0)
        {
            var selected1PParts = BuildSelectedFirstPersonArmParts(options, retargeted.MeshParts, _context);
            var vmMesh = selected1PParts.Count > 0
                ? AvatarRetargetPipeline.BuildFirstPersonArmsMesh(
                    selected1PParts,
                    _context.ProportionSkeleton,
                    _context.ViewmodelSkeleton,
                    _baseScene.Materials)
                : null;
            bool hadVm = _previewData.ViewmodelArmsPart is not null;
            retargeted.ViewmodelArmsMesh = vmMesh;
            _previewData.ViewmodelArmsPart = vmMesh is not null
                ? ManikinConverter.BuildPreviewMeshPart(vmMesh, NextGeometryVersion())
                : null;
            if (hadVm || _previewData.ViewmodelArmsPart is not null)
            {
                changedNames.Add("v_arms");
            }
        }

        return new PreviewUpdateResult(
            _previewData,
            FullGeometryRebuild: false,
            ChangedPartNames: changedNames,
            CacheHits: 0,
            RecompiledParts: recompiledParts);
    }

    private PreviewUpdateResult RebuildFullContext(ConvertOptions options, RetargetContextKey key)
    {
        _context = _pipeline.BuildCompiledContext(_baseScene, options);
        _activeContextKey = key;

        var resolvedModes = new PartExportMode[_baseScene.MeshParts.Count];
        var partModePairs = new List<(AvatarMeshPart Part, PartExportMode Mode)>(_baseScene.MeshParts.Count);
        for (int i = 0; i < _baseScene.MeshParts.Count; i++)
        {
            var srcPart = _baseScene.MeshParts[i];
            resolvedModes[i] = ResolvePartMode(srcPart.Name, srcPart.DefaultActive, options);
            partModePairs.Add((srcPart, resolvedModes[i]));
        }

        var culledByOrigPart = AvatarRetargetPipeline.CullOccludedBodySkinParts(_baseScene, partModePairs);
        _bodyCandidatePartIndices.Clear();
        _recommended1PPartNames.Clear();
        foreach (string recName in AvatarRetargetPipeline.BuildFirstPersonRecommendedPartNames(_baseScene))
            _recommended1PPartNames.Add(recName);
        _cachedUnculledBodyParts.Clear();
        _cachedIntact1PBodyParts.Clear();
        for (int i = 0; i < _baseScene.MeshParts.Count; i++)
        {
            if (culledByOrigPart.ContainsKey(_baseScene.MeshParts[i]))
                _bodyCandidatePartIndices.Add(i);
        }

        var retargetedParts = new List<RetargetedMeshPart>(_baseScene.MeshParts.Count);
        var previewParts = new List<PreviewMeshPart>(_baseScene.MeshParts.Count);
        var changedNames = new List<string>(_baseScene.MeshParts.Count);

        var visibleMin = new Vector3(float.PositiveInfinity);
        var visibleMax = new Vector3(float.NegativeInfinity);
        var allMin = new Vector3(float.PositiveInfinity);
        var allMax = new Vector3(float.NegativeInfinity);
        int totalTris = 0;

        for (int i = 0; i < _baseScene.MeshParts.Count; i++)
        {
            var srcPart = _baseScene.MeshParts[i];
            var effectivePart = culledByOrigPart.TryGetValue(srcPart, out var culled) ? culled : srcPart;
            var mode = resolvedModes[i];
            var rPart = _pipeline.RetargetPart(_baseScene, effectivePart, _context, mode);
            var pPart = ManikinConverter.BuildPreviewMeshPart(rPart, NextGeometryVersion());

            retargetedParts.Add(rPart);
            previewParts.Add(pPart);
            changedNames.Add(srcPart.Name);

            bool includeInVisibleBounds = rPart.DefaultActive && rPart.ExportMode != PartExportMode.Hidden;
            for (int vi = 0; vi < pPart.Vertices.Length; vi++)
            {
                var pos = pPart.Vertices[vi].Position;
                allMin = Vector3.Min(allMin, pos);
                allMax = Vector3.Max(allMax, pos);
                if (includeInVisibleBounds)
                {
                    visibleMin = Vector3.Min(visibleMin, pos);
                    visibleMax = Vector3.Max(visibleMax, pos);
                }
            }
            totalTris += pPart.TriangleCount;
        }

        Vector3 min = !float.IsInfinity(visibleMin.X) ? visibleMin : allMin;
        Vector3 max = !float.IsInfinity(visibleMax.X) ? visibleMax : allMax;
        if (float.IsInfinity(min.X))
        {
            min = Vector3.Zero;
            max = new Vector3(16f, 16f, 64f);
        }

        RetargetedMeshPart? viewmodelArmsMesh = null;
        RebuildArmInfluencedPartIndices(retargetedParts, _context.ProportionSkeleton);
        if (options.GenerateFirstPersonArms && _context.ViewmodelSkeleton.Count > 0)
        {
            var selected1PParts = BuildSelectedFirstPersonArmParts(options, retargetedParts, _context);
            if (selected1PParts.Count > 0)
            {
                viewmodelArmsMesh = AvatarRetargetPipeline.BuildFirstPersonArmsMesh(
                    selected1PParts,
                    _context.ProportionSkeleton,
                    _context.ViewmodelSkeleton,
                    _baseScene.Materials);
            }
        }

        var retargetedModel = new RetargetedModel(viewmodelArmsMesh)
        {
            Survivor = _context.Survivor,
            OriginalBoneCount = _context.OriginalBoneCount,
            CollapsedBoneCount = _context.CollapsedBoneCount,
            AutoArmFoldAppliedDeg = _context.AutoArmFoldAppliedDeg,
            AutoGroundOffsetInches = _context.AutoGroundOffsetInches,
            AutoHeightScaleApplied = _context.AutoUniformScale
        };
        retargetedModel.ReferenceSkeleton.AddRange(_context.ReferenceSkeleton);
        retargetedModel.ProportionSkeleton.AddRange(_context.ProportionSkeleton);
        retargetedModel.MeshParts.AddRange(retargetedParts);
        retargetedModel.Materials.AddRange(_baseScene.Materials);
        retargetedModel.BoneConstraints.AddRange(_context.BoneConstraints);
        retargetedModel.ViewmodelSkeleton.AddRange(_context.ViewmodelSkeleton);
        retargetedModel.Warnings.AddRange(_context.Warnings);

        var preview = new AvatarPreviewData
        {
            AvatarName = _baseScene.Name,
            TargetSurvivor = _context.Survivor.Kind,
            BoundsMin = min,
            BoundsMax = max,
            OriginalBoneCount = _context.OriginalBoneCount,
            FinalBoneCount = _context.ProportionSkeleton.Count,
            TotalTriangles = totalTris,
            AutoArmFoldAppliedDeg = _context.AutoArmFoldAppliedDeg,
            AutoGroundOffsetInches = _context.AutoGroundOffsetInches,
            AutoHeightScaleApplied = _context.AutoUniformScale,
            RetargetedModel = retargetedModel,
            ViewmodelArmsPart = viewmodelArmsMesh is not null
                ? ManikinConverter.BuildPreviewMeshPart(viewmodelArmsMesh, NextGeometryVersion())
                : null
        };
        preview.Parts.AddRange(previewParts);

        int refCount = _context.ReferenceSkeleton.Count;
        for (int i = 0; i < _context.ProportionSkeleton.Count; i++)
        {
            var b = _context.ProportionSkeleton[i];
            preview.Bones.Add(new PreviewBone
            {
                Id = b.Id,
                ParentId = b.ParentId,
                Name = b.Name,
                WorldPosition = b.WorldPosition,
                IsJiggleBone = b.IsJiggleBone,
                IsCoreValveBone = i < refCount
            });
        }

        foreach (var rb in _context.ReferenceSkeleton)
        {
            preview.ReferenceBones.Add(new PreviewBone
            {
                Id = rb.Id,
                ParentId = rb.ParentId,
                Name = rb.Name,
                WorldPosition = rb.WorldPosition,
                IsJiggleBone = false,
                IsCoreValveBone = true
            });
        }

        preview.Materials.AddRange(_cachedMaterials);
        preview.Warnings.AddRange(_context.Warnings);

        _previewData = preview;

        return new PreviewUpdateResult(
            preview,
            FullGeometryRebuild: true,
            ChangedPartNames: changedNames,
            CacheHits: 0,
            RecompiledParts: previewParts.Count);
    }

    private void RebuildArmInfluencedPartIndices(
        IReadOnlyList<RetargetedMeshPart> parts,
        IReadOnlyList<SmdBone> proportionSkeleton)
    {
        _armInfluencedPartIndices.Clear();
        var armBoneIds = new HashSet<int>();
        for (int i = 0; i < proportionSkeleton.Count; i++)
        {
            string name = proportionSkeleton[i].Name;
            if (name.Contains("_UpperArm", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_Forearm", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_Ulna", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_Hand", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_Finger", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_Clavicle", StringComparison.OrdinalIgnoreCase))
            {
                armBoneIds.Add(i);
            }
        }

        if (armBoneIds.Count == 0)
            return;

        for (int pIdx = 0; pIdx < parts.Count; pIdx++)
        {
            var verts = parts[pIdx].Vertices;
            for (int vIdx = 0; vIdx < verts.Count; vIdx++)
            {
                var v = verts[vIdx];
                if ((v.Weight0 > 0.05f && armBoneIds.Contains(v.Bone0)) ||
                    (v.Weight1 > 0.05f && armBoneIds.Contains(v.Bone1)) ||
                    (v.Weight2 > 0.05f && armBoneIds.Contains(v.Bone2)))
                {
                    _armInfluencedPartIndices.Add(pIdx);
                    break;
                }
            }
        }
    }

    private static bool SyncPartExportModes(
        ConvertOptions options,
        AvatarPreviewData previewData,
        RetargetedModel retargetedModel,
        HashSet<int> armInfluencedPartIndices,
        out bool alwaysVisibleChanged)
    {
        bool armChanged = false;
        alwaysVisibleChanged = false;
        for (int i = 0; i < previewData.Parts.Count; i++)
        {
            var pPart = previewData.Parts[i];
            var rPart = retargetedModel.MeshParts[i];
            var mode = ResolvePartMode(pPart.Name, rPart.DefaultActive, options);
            if (pPart.ExportMode != mode || rPart.ExportMode != mode)
            {
                if (pPart.ExportMode == PartExportMode.AlwaysVisible || mode == PartExportMode.AlwaysVisible)
                    alwaysVisibleChanged = true;
                if (armInfluencedPartIndices.Contains(i))
                    armChanged = true;
            }
            pPart.ExportMode = mode;
            rPart.ExportMode = mode;
        }
        return armChanged;
    }

    private static PartExportMode ResolvePartMode(string partName, bool defaultActive, ConvertOptions options) =>
        options.PartModes.TryGetValue(partName, out var configured)
            ? configured
            : (defaultActive ? PartExportMode.AlwaysVisible : PartExportMode.Hidden);

    private List<RetargetedMeshPart> BuildSelectedFirstPersonArmParts(
        ConvertOptions options,
        IReadOnlyList<RetargetedMeshPart> retargetedParts,
        CompiledRetargetContext context)
    {
        var selected = new List<RetargetedMeshPart>();
        var included = new List<(int Index, AvatarMeshPart SrcPart, RetargetedMeshPart Retargeted)>();
        int count = Math.Min(_baseScene.MeshParts.Count, retargetedParts.Count);
        for (int i = 0; i < count; i++)
        {
            var rPart = retargetedParts[i];
            if (rPart.ExportMode == PartExportMode.Hidden) continue;

            var srcPart = _baseScene.MeshParts[i];
            bool includeIn1P = options.FirstPersonArmPartOverrides.TryGetValue(srcPart.Name, out bool ov)
                ? ov
                : _recommended1PPartNames.Contains(srcPart.Name);
            if (!includeIn1P) continue;

            included.Add((i, srcPart, rPart));
        }

        if (included.Count == 0)
            return selected;

        var bodySkinParts = new HashSet<AvatarMeshPart>();
        foreach (int bi in _bodyCandidatePartIndices)
        {
            if (bi >= 0 && bi < _baseScene.MeshParts.Count)
                bodySkinParts.Add(_baseScene.MeshParts[bi]);
        }

        bool hasExternalArmCover = AvatarRetargetPipeline.HasExternalArmCoveringPartIn1P(
            _baseScene,
            included.Select(e => e.SrcPart).ToList(),
            bodySkinParts);

        foreach (var (i, srcPart, rPart) in included)
        {
            bool isBody = _bodyCandidatePartIndices.Contains(i);
            if (isBody)
            {
                var resolvedSrc = AvatarRetargetPipeline.ResolveFirstPersonSourceMesh(srcPart, isBodySkinPart: true, hasExternalArmCover);
                if (ReferenceEquals(resolvedSrc, srcPart.Intact1PMesh))
                {
                    if (!_cachedIntact1PBodyParts.TryGetValue(i, out var intactRetargeted))
                    {
                        intactRetargeted = _pipeline.RetargetPart(_baseScene, resolvedSrc, context, rPart.ExportMode);
                        _cachedIntact1PBodyParts[i] = intactRetargeted;
                    }
                    selected.Add(intactRetargeted);
                }
                else
                {
                    // Body skin was occluded-culled for 3rd person; retarget the unculled source body once per context
                    // so bare forearms and hands stay intact for first-person v_arms without penalizing O(1) part toggles.
                    if (!_cachedUnculledBodyParts.TryGetValue(i, out var unculledRetargeted))
                    {
                        unculledRetargeted = _pipeline.RetargetPart(_baseScene, srcPart, context, rPart.ExportMode);
                        _cachedUnculledBodyParts[i] = unculledRetargeted;
                    }
                    selected.Add(unculledRetargeted);
                }
            }
            else
            {
                selected.Add(rPart);
            }
        }
        return selected;
    }

    private int NextGeometryVersion() => Interlocked.Increment(ref _nextPartGeometryVersion);

    /// <summary>
    /// Loads a compiled L4D2 survivor .vpk directly into a true-MDL <see cref="AvatarPreviewData"/>
    /// (with 3-weight LBS skinning, VTF-decoded textures, procedural QuatInterp/JiggleBone definitions,
    /// and companion $proportiontrick predeltas).
    /// </summary>
    public static AvatarPreviewData LoadCompiledVpkPreview(
        string vpkPath,
        string? mdlRelativePath = null,
        string? externalMaterialsVpkPath = null) =>
        CompiledCharacterVpkLoader.LoadFromVpk(vpkPath, mdlRelativePath, externalMaterialsVpkPath);

    /// <summary>
    /// Incrementally compiles the current workbench scene into a persistent live-preview sandbox
    /// (0 VTF re-encodes on parameter/jiggle/VMT changes, VMT-only hot reload, cached prop/shim &amp; v_arms)
    /// and immediately loads the compiled .mdl/.vvd/.dx90.vtx/.vmt/.vtf directly from disk via
    /// <see cref="CompiledCharacterVpkLoader.LoadFromDirectory"/>.
    /// </summary>
    public (AvatarPreviewData PreviewData, LivePreviewCompileReport Report) CompileForLivePreview(
        ConvertOptions options,
        string? sandboxDir = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string targetSandbox = string.IsNullOrWhiteSpace(sandboxDir)
            ? _defaultLiveSandboxDir
            : Path.GetFullPath(sandboxDir);

        lock (_liveCompileLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var converter = new ManikinConverter();
            var report = converter.CompileForLivePreview(
                _baseScene,
                options,
                targetSandbox,
                _liveCompileCache,
                progress,
                cancellationToken);

            if (!report.Success)
            {
                string errDetail = report.Errors.Count > 0
                    ? string.Join("; ", report.Errors)
                    : (!string.IsNullOrWhiteSpace(report.CompilerLog) ? report.CompilerLog : "unknown compiler error");
                throw new InvalidOperationException(
                    $"True-MDL live preview compilation failed: {errDetail}");
            }

            var preview = CompiledCharacterVpkLoader.LoadFromDirectory(targetSandbox, report.MainMdlRelativePath);
            return (preview, report);
        }
    }

    public Task<(AvatarPreviewData PreviewData, LivePreviewCompileReport Report)> CompileForLivePreviewAsync(
        ConvertOptions options,
        string? sandboxDir = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => CompileForLivePreview(options, sandboxDir, progress, cancellationToken), cancellationToken);

    /// <summary>
    /// Compiles the current workbench scene into the live-preview sandbox using <see cref="CompileForLivePreview"/>
    /// and returns the compiled true-MDL <see cref="AvatarPreviewData"/>.
    /// </summary>
    public AvatarPreviewData CompileAndLoadTrueMdlPreview(
        ConvertOptions options,
        string? tempCacheRoot = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        CompileForLivePreview(options, tempCacheRoot, progress, cancellationToken).PreviewData;

    public Task<AvatarPreviewData> CompileAndLoadTrueMdlPreviewAsync(
        ConvertOptions options,
        string? tempCacheRoot = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => CompileAndLoadTrueMdlPreview(options, tempCacheRoot, progress, cancellationToken), cancellationToken);
}
