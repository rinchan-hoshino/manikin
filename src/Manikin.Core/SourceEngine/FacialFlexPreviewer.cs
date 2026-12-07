using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Pipeline;

namespace Manikin.Core.SourceEngine;

public enum FacialExpressionPreset
{
    None = 0,
    SpeakAa = 1,
    SpeakOh = 2,
    Smile = 3,
    Blink = 4,
    Pain = 5
}

public sealed class DeformedFacialMesh
{
    public Vector3[] Positions { get; init; } = [];
    public Vector3[] Normals { get; init; } = [];
    public Dictionary<string, float> ActiveChannelWeights { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Export-exact facial VTA flex previewer that evaluates RetargetedMeshPart.FlexChannels
/// using the exact [0, 1] controller bounds emitted by VtaWriter.ResolveControllerBinding.
/// </summary>
public static class FacialFlexPreviewer
{
    public static string GetDisplayName(FacialExpressionPreset preset) => preset switch
    {
        FacialExpressionPreset.None => "默认闭嘴",
        FacialExpressionPreset.SpeakAa => "说话张嘴 (aa)",
        FacialExpressionPreset.SpeakOh => "圆唇 (oh)",
        FacialExpressionPreset.Smile => "微笑",
        FacialExpressionPreset.Blink => "眨眼",
        FacialExpressionPreset.Pain => "受击表情",
        _ => "默认闭嘴"
    };

    public static Dictionary<string, float> GetPresetChannelWeights(
        FacialExpressionPreset preset,
        float weight = 1.0f)
    {
        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        var map = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (preset == FacialExpressionPreset.None || w <= 1e-5f)
            return map;

        switch (preset)
        {
            case FacialExpressionPreset.SpeakAa:
                // VRChat visemes (vrc.v_aa / vrc.v_e / vrc.v_oh / vrc.v_ou) are mutually exclusive;
                // never stack jaw_drop + lip_part above 1.0x or inner oral-cavity geometry pokes through lips.
                map["jaw_drop"] = 0.85f * w;
                break;

            case FacialExpressionPreset.SpeakOh:
                map["lip_funnel"] = 0.85f * w;
                break;

            case FacialExpressionPreset.Smile:
                map["smile"] = 0.90f * w;
                break;

            case FacialExpressionPreset.Blink:
                map["blink"] = 1.00f * w;
                map["left_lid_closer"] = 1.00f * w;
                map["right_lid_closer"] = 1.00f * w;
                break;

            case FacialExpressionPreset.Pain:
                map["jaw_drop"] = 0.55f * w;
                map["frown"] = 0.80f * w;
                map["brow_lower"] = 0.85f * w;
                map["blink"] = 0.50f * w;
                break;
        }

        return map;
    }

    public static DeformedFacialMesh Evaluate(
        RetargetedMeshPart headPart,
        FacialExpressionPreset preset,
        float weight = 1.0f)
    {
        var weights = GetPresetChannelWeights(preset, weight);
        // Avoid double-driving blink + left/right_lid_closer when unified "blink" channel exists
        if (preset == FacialExpressionPreset.Blink &&
            headPart.FlexChannels.Any(c => c.Name.Equals("blink", StringComparison.OrdinalIgnoreCase)))
        {
            weights.Remove("left_lid_closer");
            weights.Remove("right_lid_closer");
        }

        return EvaluateCustom(headPart, weights);
    }

    public static DeformedFacialMesh EvaluateCustom(
        RetargetedMeshPart headPart,
        IReadOnlyDictionary<string, float> channelWeights)
    {
        int vertCount = headPart.Vertices.Count;
        var positions = new Vector3[vertCount];
        var normals = new Vector3[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            positions[i] = headPart.Vertices[i].Position;
            normals[i] = headPart.Vertices[i].Normal;
        }

        var active = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (headPart.FlexChannels.Count == 0 || channelWeights.Count == 0)
        {
            return new DeformedFacialMesh
            {
                Positions = positions,
                Normals = normals,
                ActiveChannelWeights = active
            };
        }

        // Clamp per-channel weights to exact VtaWriter controller bounds and ensure mutually-exclusive
        // mouth-opening visemes never sum above 1.0x (preventing oral-cavity poke-through).
        var clampedWeights = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        float mouthVisemeSum = 0f;
        foreach (var ch in headPart.FlexChannels)
        {
            if (!channelWeights.TryGetValue(ch.Name, out float rawW))
                continue;

            var binding = VtaWriter.ResolveControllerBinding(ch.Name);
            float minBound = binding.Controllers.Count > 0 ? binding.Controllers[0].RangeMin : 0f;
            float maxBound = binding.Controllers.Count > 0 ? binding.Controllers[0].RangeMax : 1f;
            float w = float.IsFinite(rawW) ? Math.Clamp(rawW, minBound, maxBound) : 0f;
            if (MathF.Abs(w) <= 1e-5f)
                continue;

            clampedWeights[ch.Name] = w;
            if (IsMutuallyExclusiveMouthViseme(ch.Name))
                mouthVisemeSum += MathF.Abs(w);
        }

        float mouthVisemeScale = mouthVisemeSum > 1.0f ? (1.0f / mouthVisemeSum) : 1.0f;

        var touchedNormal = new bool[vertCount];
        foreach (var ch in headPart.FlexChannels)
        {
            if (!clampedWeights.TryGetValue(ch.Name, out float w))
                continue;

            if (mouthVisemeScale < 1.0f && IsMutuallyExclusiveMouthViseme(ch.Name))
                w *= mouthVisemeScale;

            active[ch.Name] = w;
            int n = Math.Min(ch.VertexIndices.Length, ch.PositionDeltas.Length);
            bool hasNormalDeltas = ch.NormalDeltas.Length >= n;

            for (int i = 0; i < n; i++)
            {
                int vi = ch.VertexIndices[i];
                if ((uint)vi >= (uint)vertCount) continue;

                positions[vi] += ch.PositionDeltas[i] * w;
                if (hasNormalDeltas)
                {
                    normals[vi] += ch.NormalDeltas[i] * w;
                    touchedNormal[vi] = true;
                }
            }
        }

        for (int i = 0; i < vertCount; i++)
        {
            if (touchedNormal[i] && normals[i].LengthSquared() > 1e-8f)
                normals[i] = Vector3.Normalize(normals[i]);
        }

        return new DeformedFacialMesh
        {
            Positions = positions,
            Normals = normals,
            ActiveChannelWeights = active
        };
    }

    private static bool IsMutuallyExclusiveMouthViseme(string channelName) =>
        channelName.Equals("jaw_drop", StringComparison.OrdinalIgnoreCase) ||
        channelName.Equals("lip_part", StringComparison.OrdinalIgnoreCase) ||
        channelName.Equals("lip_funnel", StringComparison.OrdinalIgnoreCase) ||
        channelName.Equals("lip_pucker", StringComparison.OrdinalIgnoreCase) ||
        channelName.Equals("lip_stretch", StringComparison.OrdinalIgnoreCase);
}
