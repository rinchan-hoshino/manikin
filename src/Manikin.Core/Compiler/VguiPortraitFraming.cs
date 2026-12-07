using System.Numerics;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;

namespace Manikin.Core.Compiler;

/// <summary>
/// Pure bind-pose camera framing calculation for L4D2 VGUI portraits (512x512 1:1 transparent-cutout bust
/// composited into 128x128 standing panel, 256x128 2:1 incap card, 256x256 lobby/select cards, and 256x256 addonimage).
/// Anchors strictly to <c>ValveBiped.Bip01_Head1</c> and head-weighted vertices in BindPose so
/// tall rabbit ears, floating halos, or active weapon/crouch preview poses never corrupt framing.
/// </summary>
public readonly record struct VguiPortraitCameraFrame(
    Vector3 Target,
    float Distance,
    float FovDeg,
    float HeadMinZ,
    float HeadMaxZ,
    float FrameTopZ,
    float TopSquareBottomZ,
    float FrameBottomZ);

public static class VguiPortraitFraming
{
    public const string HeadBoneName = "ValveBiped.Bip01_Head1";
    public const float DefaultFovDeg = 26f;
    public const float TopHeadroomFraction = 0.14f;

    public static VguiPortraitCameraFrame ComputeBindPoseFrame(
        AvatarPreviewData previewData,
        IReadOnlyDictionary<string, PartExportMode>? partModes = null,
        int width = 512,
        int height = 512,
        float fovDeg = DefaultFovDeg)
    {
        ArgumentNullException.ThrowIfNull(previewData);

        Vector3 headPos = FindBindPoseBonePosition(previewData, HeadBoneName)
            ?? new Vector3(0f, 0f, Math.Clamp(previewData.BoundsMax.Z, 44f, 84f) - 8f);

        var headZSamples = new List<float>(256);
        double sumX = 0;
        int countX = 0;

        var retargeted = previewData.RetargetedModel;
        if (retargeted is not null)
        {
            int headBoneId = -1;
            foreach (var b in retargeted.ProportionSkeleton)
            {
                if (b.Name.Equals(HeadBoneName, StringComparison.OrdinalIgnoreCase))
                {
                    headBoneId = b.Id;
                    break;
                }
            }

            if (headBoneId >= 0)
            {
                foreach (var part in retargeted.MeshParts)
                {
                    PartExportMode mode = partModes is not null && partModes.TryGetValue(part.Name, out var configured)
                        ? configured
                        : part.ExportMode;
                    if (mode == PartExportMode.Hidden)
                        continue;

                    foreach (var v in part.Vertices)
                    {
                        if (GetWeightForBone(v, headBoneId) < 0.50f)
                            continue;

                        float dx = v.Position.X - headPos.X;
                        float dy = v.Position.Y - headPos.Y;
                        // Reject distant props/tall rabbit ears/halos even if weighted to Head1
                        if (dx * dx + dy * dy > 8.5f * 8.5f)
                            continue;
                        if (v.Position.Z < headPos.Z - 4.0f || v.Position.Z > headPos.Z + 14.0f)
                            continue;

                        headZSamples.Add(v.Position.Z);
                        sumX += v.Position.X;
                        countX++;
                    }
                }
            }
        }

        float headMinZ;
        float headMaxZ;
        float targetX = headPos.X;

        if (headZSamples.Count >= 12)
        {
            headZSamples.Sort();
            float p03 = headZSamples[(int)MathF.Floor((headZSamples.Count - 1) * 0.03f)];
            float p94 = headZSamples[(int)MathF.Floor((headZSamples.Count - 1) * 0.94f)];
            headMinZ = Math.Clamp(p03, headPos.Z - 3.5f, headPos.Z + 1.5f);
            headMaxZ = Math.Clamp(p94, headPos.Z + 6.0f, headPos.Z + 11.5f);
            if (countX > 0)
            {
                float avgX = (float)(sumX / countX);
                targetX = Math.Clamp(avgX, headPos.X - 1.5f, headPos.X + 1.5f);
            }
        }
        else
        {
            headMinZ = headPos.Z - 1.2f;
            headMaxZ = headPos.Z + 8.5f;
        }

        float headHeight = Math.Clamp(headMaxZ - headMinZ, 6.5f, 12.5f);
        // Bottom of top 1:1 square sits at clavicle / upper chest (~45% of head height below chin)
        float clavicleZ = Math.Clamp(headMinZ - headHeight * 0.45f, headPos.Z - 9.0f, headMinZ - 2.4f);

        float contentHeight = Math.Max(9.0f, headMaxZ - clavicleZ);
        // Reserve ~14% headroom above skull crown for cat ears / bangs while keeping facial features centered
        float topSquareSpanZ = Math.Clamp(contentHeight / (1.0f - TopHeadroomFraction), 12.5f, 20.5f);
        float frameTopZ = headMaxZ + topSquareSpanZ * TopHeadroomFraction;
        float topSquareBottomZ = frameTopZ - topSquareSpanZ;

        float aspect = Math.Clamp(width / (float)Math.Max(1, height), 0.25f, 2.0f);
        float totalSpanZ = aspect < 1.0f
            ? topSquareSpanZ / aspect
            : topSquareSpanZ;

        float frameBottomZ = frameTopZ - totalSpanZ;
        float centerZ = frameTopZ - totalSpanZ * 0.5f;

        float fovRad = MathF.PI * fovDeg / 180f;
        // Add +4.5" depth compensation because facial geometry sits in front of the Head1 bone pivot
        float distance = (totalSpanZ * 0.5f) / MathF.Tan(fovRad * 0.5f) + 4.5f;

        return new VguiPortraitCameraFrame(
            Target: new Vector3(targetX, headPos.Y, centerZ),
            Distance: distance,
            FovDeg: fovDeg,
            HeadMinZ: headMinZ,
            HeadMaxZ: headMaxZ,
            FrameTopZ: frameTopZ,
            TopSquareBottomZ: topSquareBottomZ,
            FrameBottomZ: frameBottomZ);
    }

    private static Vector3? FindBindPoseBonePosition(AvatarPreviewData previewData, string boneName)
    {
        foreach (var b in previewData.Bones)
        {
            if (b.Name.Equals(boneName, StringComparison.OrdinalIgnoreCase))
                return b.WorldPosition;
        }

        if (previewData.RetargetedModel is not null)
        {
            foreach (var b in previewData.RetargetedModel.ProportionSkeleton)
            {
                if (b.Name.Equals(boneName, StringComparison.OrdinalIgnoreCase))
                    return b.WorldPosition;
            }
        }

        return null;
    }

    private static float GetWeightForBone(RetargetedVertex v, int boneId)
    {
        float sum = 0f;
        if (v.LinkCount >= 1 && v.Bone0 == boneId) sum += v.Weight0;
        if (v.LinkCount >= 2 && v.Bone1 == boneId) sum += v.Weight1;
        if (v.LinkCount >= 3 && v.Bone2 == boneId) sum += v.Weight2;
        return sum;
    }
}
