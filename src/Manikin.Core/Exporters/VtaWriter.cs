using System.Globalization;
using System.Numerics;
using System.Text;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.Exporters;

public sealed record VtaFlexControllerDecl(
    string Group,
    string Name,
    float RangeMin,
    float RangeMax);

public sealed record VtaFlexControllerBinding(
    string PrimaryGroup,
    string PrimaryControllerName,
    IReadOnlyList<VtaFlexControllerDecl> Controllers,
    string RuleExpression);

public sealed record VtaFlexFrameInfo(
    int FrameIndex,
    string FlexName,
    string ControllerName,
    string ControllerGroup,
    string SourceBlendShapeName);

/// <summary>
/// Writes standard Source Engine MDL v49 Vertex Animation (.vta) files for facial blink &amp; viseme flexes.
/// Frame 0 stores the exact base-pose positions and normals of unique vertices in the target head SMD;
/// subsequent frames store only vertices with non-zero remaining deltas so pre-baked shapes never double-apply.
/// </summary>
public static class VtaWriter
{
    public const float MinPositionDeltaSqInches = 1e-8f;
    public const float MinNormalDeltaSq = 1e-7f;

    public static List<VtaFlexFrameInfo> Write(
        string vtaPath,
        IReadOnlyList<SmdBone> bones,
        RetargetedMeshPart headPart,
        IReadOnlyList<int>? exportedVertexIndices = null)
    {
        var frames = new List<VtaFlexFrameInfo>();
        if (headPart.Vertices.Count == 0 || headPart.FlexChannels.Count == 0)
            return frames;

        // Build deduplicated base vertex table (matching studiomdl's VTA position+normal vertex matching)
        var basePositions = new List<Vector3>(headPart.Vertices.Count / 3 + 16);
        var baseNormals = new List<Vector3>(headPart.Vertices.Count / 3 + 16);
        var srcVertToVtaId = new Dictionary<int, int>(headPart.Vertices.Count);
        var keyToVtaId = new Dictionary<BaseVertexKey, int>(headPart.Vertices.Count / 2 + 16);

        void RegisterVertex(int srcIdx)
        {
            if (srcIdx < 0 || srcIdx >= headPart.Vertices.Count) return;
            if (srcVertToVtaId.ContainsKey(srcIdx)) return;

            var v = headPart.Vertices[srcIdx];
            var key = BaseVertexKey.From(v.Position, v.Normal);
            if (!keyToVtaId.TryGetValue(key, out int vtaId))
            {
                vtaId = basePositions.Count;
                keyToVtaId[key] = vtaId;
                basePositions.Add(v.Position);
                baseNormals.Add(v.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(v.Normal) : Vector3.UnitZ);
            }
            srcVertToVtaId[srcIdx] = vtaId;
        }

        if (exportedVertexIndices is not null)
        {
            for (int i = 0; i < exportedVertexIndices.Count; i++)
                RegisterVertex(exportedVertexIndices[i]);
        }
        else
        {
            for (int i = 0; i < headPart.Vertices.Count; i++)
                RegisterVertex(i);
        }

        if (basePositions.Count == 0)
            return frames;

        // Build per-frame sparse vertex delta lists
        var frameEntries = new List<(VtaFlexFrameInfo Info, List<(int VtaId, Vector3 Pos, Vector3 Nrm)> Deltas)>();
        var usedFlexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ch in headPart.FlexChannels)
        {
            if (string.IsNullOrWhiteSpace(ch.Name) || ch.VertexIndices.Length == 0)
                continue;
            if (!usedFlexNames.Add(ch.Name))
                continue;

            var perVtaDelta = new Dictionary<int, (Vector3 PosDelta, Vector3 NrmDelta, float MagSq)>();
            int count = Math.Min(ch.VertexIndices.Length, ch.PositionDeltas.Length);
            for (int i = 0; i < count; i++)
            {
                int srcVi = ch.VertexIndices[i];
                if (!srcVertToVtaId.TryGetValue(srcVi, out int vtaId))
                    continue;

                Vector3 dp = ch.PositionDeltas[i];
                Vector3 dn = i < ch.NormalDeltas.Length ? ch.NormalDeltas[i] : Vector3.Zero;
                float posMagSq = dp.LengthSquared();
                if (posMagSq < MinPositionDeltaSqInches && dn.LengthSquared() < MinNormalDeltaSq)
                    continue;

                if (!perVtaDelta.TryGetValue(vtaId, out var existing) || posMagSq > existing.MagSq)
                {
                    perVtaDelta[vtaId] = (dp, dn, posMagSq);
                }
            }

            if (perVtaDelta.Count == 0)
                continue;

            var sortedIds = perVtaDelta.Keys.OrderBy(id => id).ToList();
            var deltas = new List<(int VtaId, Vector3 Pos, Vector3 Nrm)>(sortedIds.Count);
            foreach (int vtaId in sortedIds)
            {
                var (dp, dn, _) = perVtaDelta[vtaId];
                Vector3 targetPos = basePositions[vtaId] + dp;
                Vector3 targetNrm = baseNormals[vtaId] + dn;
                targetNrm = targetNrm.LengthSquared() > 1e-8f
                    ? Vector3.Normalize(targetNrm)
                    : baseNormals[vtaId];
                deltas.Add((vtaId, targetPos, targetNrm));
            }

            int frameIdx = frameEntries.Count + 1;
            var binding = ResolveControllerBinding(ch.Name);
            var info = new VtaFlexFrameInfo(
                frameIdx,
                ch.Name,
                binding.PrimaryControllerName,
                binding.PrimaryGroup,
                ch.SourceBlendShapeName);
            frameEntries.Add((info, deltas));
            frames.Add(info);
        }

        if (frameEntries.Count == 0)
            return frames;

        var inv = CultureInfo.InvariantCulture;
        using var sw = new StreamWriter(vtaPath, false, new UTF8Encoding(false));
        sw.WriteLine("version 1");

        // 1. nodes
        sw.WriteLine("nodes");
        foreach (var b in bones)
        {
            sw.WriteLine($"  {b.Id} \"{b.Name}\" {b.ParentId}");
        }
        sw.WriteLine("end");

        // 2. skeleton
        sw.WriteLine("skeleton");
        sw.WriteLine("time 0");
        foreach (var b in bones)
        {
            sw.WriteLine(string.Create(inv,
                $"  {b.Id} {b.LocalPosition.X:F6} {b.LocalPosition.Y:F6} {b.LocalPosition.Z:F6} {b.LocalRotationEuler.X:F6} {b.LocalRotationEuler.Y:F6} {b.LocalRotationEuler.Z:F6}"));
        }
        foreach (var (info, _) in frameEntries)
        {
            sw.WriteLine($"time {info.FrameIndex}");
        }
        sw.WriteLine("end");

        // 3. vertexanimation
        sw.WriteLine("vertexanimation");
        sw.WriteLine("time 0");
        for (int i = 0; i < basePositions.Count; i++)
        {
            Vector3 p = basePositions[i];
            Vector3 n = baseNormals[i];
            sw.WriteLine(string.Create(inv,
                $"  {i} {p.X:F6} {p.Y:F6} {p.Z:F6} {n.X:F6} {n.Y:F6} {n.Z:F6}"));
        }

        foreach (var (info, deltas) in frameEntries)
        {
            sw.WriteLine($"time {info.FrameIndex}");
            foreach (var (vtaId, pos, nrm) in deltas)
            {
                sw.WriteLine(string.Create(inv,
                    $"  {vtaId} {pos.X:F6} {pos.Y:F6} {pos.Z:F6} {nrm.X:F6} {nrm.Y:F6} {nrm.Z:F6}"));
            }
        }
        sw.WriteLine("end");

        return frames;
    }

    /// <summary>
    /// Maps a canonical Manikin facial flex name to authentic L4D2 survivor MDL v49 FACS
    /// <c>flexcontroller</c> declarations and Source QC <c>%flex</c> rule expressions
    /// (verified directly against official <c>survivor_producer.mdl</c>, <c>survivor_teenangst.mdl</c>,
    /// <c>survivor_gambler.mdl</c>, and <c>survivor_namvet.mdl</c> headers).
    /// </summary>
    public static VtaFlexControllerBinding ResolveControllerBinding(string flexName)
    {
        return flexName.ToLowerInvariant() switch
        {
            "blink" => new VtaFlexControllerBinding(
                "eyelid", "blink",
                [new("eyelid", "blink", 0f, 1f)],
                "blink"),

            "left_lid_closer" => new VtaFlexControllerBinding(
                "eyelid", "left_lid_closer",
                [new("eyelid", "left_lid_closer", 0f, 1f)],
                "left_lid_closer"),

            "right_lid_closer" => new VtaFlexControllerBinding(
                "eyelid", "right_lid_closer",
                [new("eyelid", "right_lid_closer", 0f, 1f)],
                "right_lid_closer"),

            "lid_raiser" => new VtaFlexControllerBinding(
                "eyelid", "right_lid_raiser",
                [new("eyelid", "right_lid_raiser", 0f, 1f), new("eyelid", "left_lid_raiser", 0f, 1f)],
                "(right_lid_raiser + left_lid_raiser) * 0.5"),

            "lid_droop" => new VtaFlexControllerBinding(
                "eyelid", "right_lid_droop",
                [new("eyelid", "right_lid_droop", 0f, 1f), new("eyelid", "left_lid_droop", 0f, 1f)],
                "(right_lid_droop + left_lid_droop) * 0.5"),

            "jaw_drop" => new VtaFlexControllerBinding(
                "phoneme", "jaw_drop",
                [new("phoneme", "jaw_drop", 0f, 1f)],
                "jaw_drop"),

            "lip_part" => new VtaFlexControllerBinding(
                "phoneme", "right_part",
                [new("phoneme", "right_part", 0f, 1f), new("phoneme", "left_part", 0f, 1f)],
                "(right_part + left_part) * 0.5"),

            "lip_stretch" => new VtaFlexControllerBinding(
                "phoneme", "right_stretcher",
                [new("phoneme", "right_stretcher", 0f, 1f), new("phoneme", "left_stretcher", 0f, 1f)],
                "(right_stretcher + left_stretcher) * 0.5"),

            "lip_funnel" => new VtaFlexControllerBinding(
                "phoneme", "right_funneler",
                [new("phoneme", "right_funneler", 0f, 1f), new("phoneme", "left_funneler", 0f, 1f)],
                "(right_funneler + left_funneler) * 0.5"),

            "lip_pucker" => new VtaFlexControllerBinding(
                "phoneme", "right_puckerer",
                [new("phoneme", "right_puckerer", 0f, 1f), new("phoneme", "left_puckerer", 0f, 1f)],
                "(right_puckerer + left_puckerer) * 0.5"),

            "bite" => new VtaFlexControllerBinding(
                "phoneme", "bite",
                [new("phoneme", "bite", 0f, 1f)],
                "bite"),

            "presser" => new VtaFlexControllerBinding(
                "phoneme", "presser",
                [new("phoneme", "presser", 0f, 1f)],
                "presser"),

            "smile" => new VtaFlexControllerBinding(
                "mouth", "right_corner_puller",
                [new("mouth", "right_corner_puller", 0f, 1f), new("mouth", "left_corner_puller", 0f, 1f)],
                "(right_corner_puller + left_corner_puller) * 0.5"),

            _ => new VtaFlexControllerBinding(
                "phoneme", flexName,
                [new("phoneme", flexName, 0f, 1f)],
                flexName)
        };
    }

    public static string ResolveControllerGroup(string flexName) =>
        ResolveControllerBinding(flexName).PrimaryGroup;

    /// <summary>
    /// Resolves the QC <c>%flex</c> rule expression for <paramref name="flexName"/> while applying
    /// standard Source Engine mutual-exclusion damping against <c>jaw_drop</c> when secondary mouth
    /// visemes (<c>lip_part</c>, <c>lip_funnel</c>, <c>lip_pucker</c>, <c>lip_stretch</c>) coexist,
    /// preventing L4D2 speech scenes from double-driving anime visemes above 1.0x.
    /// </summary>
    public static string ResolveRuleExpression(string flexName, IReadOnlySet<string>? presentFlexNames)
    {
        var binding = ResolveControllerBinding(flexName);
        if (presentFlexNames is not null &&
            presentFlexNames.Contains("jaw_drop") &&
            flexName.ToLowerInvariant() is "lip_part" or "lip_funnel" or "lip_pucker" or "lip_stretch")
        {
            return $"({binding.RuleExpression}) * (1 - jaw_drop)";
        }

        return binding.RuleExpression;
    }

    private readonly record struct BaseVertexKey(long Px, long Py, long Pz, long Nx, long Ny, long Nz)
    {
        public static BaseVertexKey From(Vector3 p, Vector3 n) => new(
            (long)Math.Round(p.X * 100_000.0),
            (long)Math.Round(p.Y * 100_000.0),
            (long)Math.Round(p.Z * 100_000.0),
            (long)Math.Round(n.X * 10_000.0),
            (long)Math.Round(n.Y * 10_000.0),
            (long)Math.Round(n.Z * 10_000.0));
    }
}
