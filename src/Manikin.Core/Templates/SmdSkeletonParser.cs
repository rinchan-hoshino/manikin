using System.Globalization;
using System.Numerics;
using Manikin.Core.Pipeline;

namespace Manikin.Core.Templates;

public sealed class SmdBone
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int ParentId { get; set; } = -1;
    public Vector3 LocalPosition { get; set; }
    public Vector3 LocalRotationEuler { get; set; } // Source SMD radians (rx, ry, rz)
    public Matrix4x4 LocalMatrix { get; set; } = Matrix4x4.Identity;
    public Matrix4x4 WorldMatrix { get; set; } = Matrix4x4.Identity;
    public Vector3 WorldPosition => WorldMatrix.Translation;
    public bool IsJiggleBone { get; set; }
    public bool IsFromVrcPhysBone { get; set; }
    public bool IsFrontHairBone { get; set; }
    public bool IsSkirtBone { get; set; }
    public float JiggleLengthInches { get; set; } = 6.0f;
    public bool HasPhysBoneSpec { get; set; }
    public float PhysBoneStiffness { get; set; } = 80.0f;
    public float PhysBoneDamping { get; set; } = 10.0f;
    public float PhysBoneAngleLimitDeg { get; set; } = 18.0f;
    public float PhysBoneYawLimitDeg { get; set; } = 18.0f;
    public float PhysBoneTipMass { get; set; } = 10.0f;
    public bool HasAsymmetricPitchConstraint { get; set; }
    public float PhysBoneMinPitchDeg { get; set; } = -18.0f;
    public float PhysBoneMaxPitchDeg { get; set; } = 18.0f;
    public bool HasAsymmetricYawConstraint { get; set; }
    public float PhysBoneMinYawDeg { get; set; } = -18.0f;
    public float PhysBoneMaxYawDeg { get; set; } = 18.0f;
    public float PhysBonePitchBounce { get; set; }
    public float PhysBoneYawBounce { get; set; }
    public float PhysBonePitchFriction { get; set; }
    public float PhysBoneYawFriction { get; set; }
}

public static class SmdSkeletonParser
{
    public static List<SmdBone> Parse(string smdContent)
    {
        var bones = new Dictionary<int, SmdBone>();
        var lines = smdContent.Split('\n');
        int section = 0; // 1 = nodes, 2 = skeleton
        bool inTime0 = false;

        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (line.Equals("nodes", StringComparison.OrdinalIgnoreCase))
            {
                section = 1;
                continue;
            }
            if (line.Equals("skeleton", StringComparison.OrdinalIgnoreCase))
            {
                section = 2;
                inTime0 = false;
                continue;
            }
            if (line.Equals("end", StringComparison.OrdinalIgnoreCase))
            {
                section = 0;
                inTime0 = false;
                continue;
            }

            if (section == 1)
            {
                // Format: id "name" parentId
                int q1 = line.IndexOf('"');
                int q2 = line.LastIndexOf('"');
                if (q1 > 0 && q2 > q1)
                {
                    int id = int.Parse(line[..q1].Trim(), CultureInfo.InvariantCulture);
                    string name = line[(q1 + 1)..q2];
                    int parentId = int.Parse(line[(q2 + 1)..].Trim(), CultureInfo.InvariantCulture);
                    bones[id] = new SmdBone { Id = id, Name = name, ParentId = parentId };
                }
            }
            else if (section == 2)
            {
                if (line.StartsWith("time", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    inTime0 = parts.Length >= 2 && parts[1] == "0";
                    continue;
                }
                if (!inTime0) continue;

                var tok = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length >= 7 && int.TryParse(tok[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) &&
                    bones.TryGetValue(id, out var b))
                {
                    b.LocalPosition = new Vector3(
                        float.Parse(tok[1], CultureInfo.InvariantCulture),
                        float.Parse(tok[2], CultureInfo.InvariantCulture),
                        float.Parse(tok[3], CultureInfo.InvariantCulture));
                    b.LocalRotationEuler = new Vector3(
                        float.Parse(tok[4], CultureInfo.InvariantCulture),
                        float.Parse(tok[5], CultureInfo.InvariantCulture),
                        float.Parse(tok[6], CultureInfo.InvariantCulture));
                }
            }
        }

        var ordered = bones.Values.OrderBy(b => b.Id).ToList();
        RecomputeWorldMatrices(ordered);
        return ordered;
    }

    public static void RecomputeWorldMatrices(IList<SmdBone> bones)
    {
        var byId = new Dictionary<int, SmdBone>(bones.Count);
        foreach (var b in bones) byId[b.Id] = b;

        foreach (var b in bones)
        {
            b.LocalMatrix = SourceMath.ComposeLocalMatrix(b.LocalPosition, b.LocalRotationEuler);
            if (b.ParentId >= 0 && byId.TryGetValue(b.ParentId, out var parent))
            {
                b.WorldMatrix = b.LocalMatrix * parent.WorldMatrix;
            }
            else
            {
                b.WorldMatrix = b.LocalMatrix;
            }
        }
    }
}
