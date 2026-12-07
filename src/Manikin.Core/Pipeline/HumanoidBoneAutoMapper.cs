using System.Text;
using Manikin.Core.Models;

namespace Manikin.Core.Pipeline;

/// <summary>
/// Non-destructive fallback auto-mapper for missing <see cref="AvatarBone.HumanoidRole"/> entries
/// across major VRChat Booth bases (Plum, Chocolat, Kikyo, Shinano, Manuka), VRoid Studio
/// (<c>J_Bip_*</c>), Mixamo/Blender rigs, and MMD PMX Japanese skeletons.
/// Existing authoritative Unity Animator Humanoid mappings are never overwritten.
/// </summary>
public static class HumanoidBoneAutoMapper
{
    private static readonly HashSet<string> DisallowedTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "twist", "roll", "bend", "helper", "sec", "sode", "sleeve", "skirt",
        "hair", "ribbon", "ear", "ears", "tail", "breast", "boob", "bust",
        "collider", "physbone", "dynamic", "spring", "ik", "target", "pole",
        "end", "tip", "nub", "ex", "dummy", "proxy", "constraint", "cancel",
        "wing", "cape", "collar", "tie", "scarf", "ahoge", "bang", "bangs"
    };

    private static readonly string[] DisallowedJapaneseSubstrings =
    [
        "捩", "補助", "先", "ダミー", "ＩＫ", "ＥＸ", "髪", "スカート", "胸", "耳", "尻尾", "袖", "リボン"
    ];

    /// <summary>
    /// Populates missing <see cref="AvatarBone.HumanoidRole"/> values on <paramref name="scene"/>
    /// without overwriting any role already assigned by Unity's Humanoid Animator.
    /// Returns the number of newly mapped bones.
    /// </summary>
    public static int FillMissingHumanoidRoles(AvatarScene scene)
    {
        if (scene.Bones.Count == 0)
            return 0;

        var assignedRoles = new HashSet<HumanoidBone>();
        foreach (var b in scene.Bones)
        {
            if (b.HumanoidRole != HumanoidBone.None)
                assignedRoles.Add(b.HumanoidRole);
        }

        // Fast-path: all 54 standard humanoid roles are already mapped
        if (assignedRoles.Count >= 52)
            return 0;

        int mappedCount = 0;

        // Pass 1: Direct deterministic matching (MMD Japanese, VRoid J_Bip_*, Booth/Unity/Blender English)
        foreach (var bone in scene.Bones)
        {
            if (bone.HumanoidRole != HumanoidBone.None)
                continue;

            HumanoidBone candidate = TryInferRoleFromName(bone.Name);
            if (candidate != HumanoidBone.None && assignedRoles.Add(candidate))
            {
                bone.HumanoidRole = candidate;
                mappedCount++;
            }
        }

        return mappedCount;
    }

    /// <summary>
    /// Attempts to infer a <see cref="HumanoidBone"/> role from a single bone name.
    /// Returns <see cref="HumanoidBone.None"/> for secondary/twist/helper/unknown bones.
    /// </summary>
    public static HumanoidBone TryInferRoleFromName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return HumanoidBone.None;

        string trimmed = rawName.Trim();

        // 1. MMD PMX Japanese bone names (normalize full-width digits/letters)
        HumanoidBone jpRole = TryInferJapaneseMmdRole(trimmed);
        if (jpRole != HumanoidBone.None)
            return jpRole;

        foreach (string badJp in DisallowedJapaneseSubstrings)
        {
            if (trimmed.Contains(badJp, StringComparison.OrdinalIgnoreCase))
                return HumanoidBone.None;
        }

        // Strip common rig prefixes (Mixamo, VRoid, Unity Armature)
        string clean = trimmed;
        if (clean.StartsWith("mixamorig:", StringComparison.OrdinalIgnoreCase))
            clean = clean["mixamorig:".Length..];
        else if (clean.StartsWith("mixamorig", StringComparison.OrdinalIgnoreCase) && clean.Length > 9 && !char.IsLetter(clean[9]))
            clean = clean[9..].TrimStart('_', '-', ':', '.');

        // VRoid eye bones (`J_Adj_L_FaceEye` / `J_Adj_R_FaceEye`)
        if (clean.Equals("J_Adj_L_FaceEye", StringComparison.OrdinalIgnoreCase))
            return HumanoidBone.LeftEye;
        if (clean.Equals("J_Adj_R_FaceEye", StringComparison.OrdinalIgnoreCase))
            return HumanoidBone.RightEye;

        // Reject VRoid J_Sec_* / J_Opt_* secondary/optional bones immediately
        if (clean.StartsWith("J_Sec_", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("J_Opt_", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("J_Adj_", StringComparison.OrdinalIgnoreCase))
        {
            return HumanoidBone.None;
        }

        if (clean.StartsWith("J_Bip_", StringComparison.OrdinalIgnoreCase))
            clean = clean["J_Bip_".Length..];

        var tokens = TokenizeBoneName(clean);
        if (tokens.Count == 0)
            return HumanoidBone.None;

        // Reject helper/twist/secondary bones
        foreach (string tok in tokens)
        {
            if (DisallowedTokens.Contains(tok))
                return HumanoidBone.None;
        }

        // Extract side (Left = -1, Right = +1, Center/None = 0)
        int side = 0;
        var core = new List<string>(tokens.Count);
        for (int i = 0; i < tokens.Count; i++)
        {
            string t = tokens[i];
            bool isEdge = i == 0 || i == tokens.Count - 1;
            if (t.Equals("left", StringComparison.OrdinalIgnoreCase) || (isEdge && t.Equals("l", StringComparison.OrdinalIgnoreCase)))
            {
                side = -1;
                continue;
            }
            if (t.Equals("right", StringComparison.OrdinalIgnoreCase) || (isEdge && t.Equals("r", StringComparison.OrdinalIgnoreCase)))
            {
                side = 1;
                continue;
            }
            if (isEdge && t.Equals("c", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            core.Add(t.ToLowerInvariant());
        }

        if (core.Count == 0)
            return HumanoidBone.None;

        string joined = string.Join('_', core);

        // Center torso / head bones
        if (side == 0)
        {
            return joined switch
            {
                "hips" or "hip" or "pelvis" or "root_hips" => HumanoidBone.Hips,
                "spine" or "spine_0" or "spine_1" => HumanoidBone.Spine,
                "chest" or "spine_2" => HumanoidBone.Chest,
                "upper_chest" or "upperchest" or "chest_upper" or "spine_3" or "spine_4" => HumanoidBone.UpperChest,
                "neck" or "neck_1" => HumanoidBone.Neck,
                "head" or "head_1" => HumanoidBone.Head,
                "jaw" => HumanoidBone.Jaw,
                _ => HumanoidBone.None
            };
        }

        bool isLeft = side < 0;

        // Fingers (check before limbs so "thumb"/"index" etc. resolve cleanly)
        HumanoidBone finger = TryInferFingerRole(core, isLeft);
        if (finger != HumanoidBone.None)
            return finger;

        // Limbs & Eyes
        return joined switch
        {
            "eye" or "face_eye" or "eyeball" => isLeft ? HumanoidBone.LeftEye : HumanoidBone.RightEye,
            "shoulder" or "clavicle" or "collar" => isLeft ? HumanoidBone.LeftShoulder : HumanoidBone.RightShoulder,
            "upper_arm" or "upperarm" or "arm" or "arm_upper" => isLeft ? HumanoidBone.LeftUpperArm : HumanoidBone.RightUpperArm,
            "lower_arm" or "lowerarm" or "fore_arm" or "forearm" or "elbow" => isLeft ? HumanoidBone.LeftLowerArm : HumanoidBone.RightLowerArm,
            "hand" or "wrist" => isLeft ? HumanoidBone.LeftHand : HumanoidBone.RightHand,
            "upper_leg" or "upperleg" or "thigh" or "leg" or "leg_upper" => isLeft ? HumanoidBone.LeftUpperLeg : HumanoidBone.RightUpperLeg,
            "lower_leg" or "lowerleg" or "calf" or "shin" or "knee" => isLeft ? HumanoidBone.LeftLowerLeg : HumanoidBone.RightLowerLeg,
            "foot" or "ankle" => isLeft ? HumanoidBone.LeftFoot : HumanoidBone.RightFoot,
            "toe" or "toes" or "toe_base" or "toebase" or "toe_0" or "ball" => isLeft ? HumanoidBone.LeftToes : HumanoidBone.RightToes,
            _ => HumanoidBone.None
        };
    }

    private static HumanoidBone TryInferFingerRole(List<string> core, bool isLeft)
    {
        // Identify finger kind
        int fingerKind = -1; // 0=Thumb, 1=Index, 2=Middle, 3=Ring, 4=Little
        int phalanx = -1;    // 1=Proximal, 2=Intermediate, 3=Distal

        foreach (string tok in core)
        {
            switch (tok)
            {
                case "thumb":
                    fingerKind = 0;
                    break;
                case "index":
                    fingerKind = 1;
                    break;
                case "middle" or "mid":
                    fingerKind = 2;
                    break;
                case "ring":
                    fingerKind = 3;
                    break;
                case "little" or "pinky":
                    fingerKind = 4;
                    break;
                case "proximal" or "prox" or "metacarpal" or "1":
                    phalanx = 1;
                    break;
                case "intermediate" or "inter" or "medial" or "2":
                    phalanx = 2;
                    break;
                case "distal" or "dist" or "3":
                    phalanx = 3;
                    break;
                case "0":
                    // 0-indexed thumb (e.g., Thumb_0 -> Proximal)
                    if (fingerKind == 0)
                        phalanx = 1;
                    break;
            }
        }

        if (fingerKind < 0 || phalanx is < 1 or > 3)
            return HumanoidBone.None;

        return (isLeft, fingerKind, phalanx) switch
        {
            (true, 0, 1) => HumanoidBone.LeftThumbProximal,
            (true, 0, 2) => HumanoidBone.LeftThumbIntermediate,
            (true, 0, 3) => HumanoidBone.LeftThumbDistal,
            (true, 1, 1) => HumanoidBone.LeftIndexProximal,
            (true, 1, 2) => HumanoidBone.LeftIndexIntermediate,
            (true, 1, 3) => HumanoidBone.LeftIndexDistal,
            (true, 2, 1) => HumanoidBone.LeftMiddleProximal,
            (true, 2, 2) => HumanoidBone.LeftMiddleIntermediate,
            (true, 2, 3) => HumanoidBone.LeftMiddleDistal,
            (true, 3, 1) => HumanoidBone.LeftRingProximal,
            (true, 3, 2) => HumanoidBone.LeftRingIntermediate,
            (true, 3, 3) => HumanoidBone.LeftRingDistal,
            (true, 4, 1) => HumanoidBone.LeftLittleProximal,
            (true, 4, 2) => HumanoidBone.LeftLittleIntermediate,
            (true, 4, 3) => HumanoidBone.LeftLittleDistal,
            (false, 0, 1) => HumanoidBone.RightThumbProximal,
            (false, 0, 2) => HumanoidBone.RightThumbIntermediate,
            (false, 0, 3) => HumanoidBone.RightThumbDistal,
            (false, 1, 1) => HumanoidBone.RightIndexProximal,
            (false, 1, 2) => HumanoidBone.RightIndexIntermediate,
            (false, 1, 3) => HumanoidBone.RightIndexDistal,
            (false, 2, 1) => HumanoidBone.RightMiddleProximal,
            (false, 2, 2) => HumanoidBone.RightMiddleIntermediate,
            (false, 2, 3) => HumanoidBone.RightMiddleDistal,
            (false, 3, 1) => HumanoidBone.RightRingProximal,
            (false, 3, 2) => HumanoidBone.RightRingIntermediate,
            (false, 3, 3) => HumanoidBone.RightRingDistal,
            (false, 4, 1) => HumanoidBone.RightLittleProximal,
            (false, 4, 2) => HumanoidBone.RightLittleIntermediate,
            (false, 4, 3) => HumanoidBone.RightLittleDistal,
            _ => HumanoidBone.None
        };
    }

    private static HumanoidBone TryInferJapaneseMmdRole(string raw)
    {
        // Normalize full-width digits ０..９ -> 0..9
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is >= '０' and <= '９')
                sb.Append((char)('0' + (c - '０')));
            else if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }
        string s = sb.ToString();

        return s switch
        {
            "下半身" or "腰" => HumanoidBone.Hips,
            "上半身" => HumanoidBone.Spine,
            "上半身2" => HumanoidBone.Chest,
            "上半身3" => HumanoidBone.UpperChest,
            "首" => HumanoidBone.Neck,
            "頭" => HumanoidBone.Head,
            "左目" => HumanoidBone.LeftEye,
            "右目" => HumanoidBone.RightEye,
            "左肩" => HumanoidBone.LeftShoulder,
            "右肩" => HumanoidBone.RightShoulder,
            "左腕" => HumanoidBone.LeftUpperArm,
            "右腕" => HumanoidBone.RightUpperArm,
            "左ひじ" => HumanoidBone.LeftLowerArm,
            "右ひじ" => HumanoidBone.RightLowerArm,
            "左手首" => HumanoidBone.LeftHand,
            "右手首" => HumanoidBone.RightHand,
            "左足" => HumanoidBone.LeftUpperLeg,
            "右足" => HumanoidBone.RightUpperLeg,
            "左ひざ" => HumanoidBone.LeftLowerLeg,
            "右ひざ" => HumanoidBone.RightLowerLeg,
            "左足首" => HumanoidBone.LeftFoot,
            "右足首" => HumanoidBone.RightFoot,
            "左つま先" => HumanoidBone.LeftToes,
            "右つま先" => HumanoidBone.RightToes,

            // MMD Left fingers
            "左親指0" => HumanoidBone.LeftThumbProximal,
            "左親指1" => HumanoidBone.LeftThumbIntermediate,
            "左親指2" => HumanoidBone.LeftThumbDistal,
            "左人指1" or "左人差指1" => HumanoidBone.LeftIndexProximal,
            "左人指2" or "左人差指2" => HumanoidBone.LeftIndexIntermediate,
            "左人指3" or "左人差指3" => HumanoidBone.LeftIndexDistal,
            "左中指1" => HumanoidBone.LeftMiddleProximal,
            "左中指2" => HumanoidBone.LeftMiddleIntermediate,
            "左中指3" => HumanoidBone.LeftMiddleDistal,
            "左薬指1" => HumanoidBone.LeftRingProximal,
            "左薬指2" => HumanoidBone.LeftRingIntermediate,
            "左薬指3" => HumanoidBone.LeftRingDistal,
            "左小指1" => HumanoidBone.LeftLittleProximal,
            "左小指2" => HumanoidBone.LeftLittleIntermediate,
            "左小指3" => HumanoidBone.LeftLittleDistal,

            // MMD Right fingers
            "右親指0" => HumanoidBone.RightThumbProximal,
            "右親指1" => HumanoidBone.RightThumbIntermediate,
            "右親指2" => HumanoidBone.RightThumbDistal,
            "右人指1" or "右人差指1" => HumanoidBone.RightIndexProximal,
            "右人指2" or "右人差指2" => HumanoidBone.RightIndexIntermediate,
            "右人指3" or "右人差指3" => HumanoidBone.RightIndexDistal,
            "右中指1" => HumanoidBone.RightMiddleProximal,
            "右中指2" => HumanoidBone.RightMiddleIntermediate,
            "右中指3" => HumanoidBone.RightMiddleDistal,
            "右薬指1" => HumanoidBone.RightRingProximal,
            "右薬指2" => HumanoidBone.RightRingIntermediate,
            "右薬指3" => HumanoidBone.RightRingDistal,
            "右小指1" => HumanoidBone.RightLittleProximal,
            "右小指2" => HumanoidBone.RightLittleIntermediate,
            "右小指3" => HumanoidBone.RightLittleDistal,

            _ => HumanoidBone.None
        };
    }

    private static List<string> TokenizeBoneName(string name)
    {
        var tokens = new List<string>(6);
        var current = new StringBuilder();

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '_' or '-' or '.' or ' ' or ':' or '/' or '\\')
            {
                Flush(tokens, current);
                continue;
            }

            if (current.Length > 0)
            {
                char prev = current[^1];
                bool prevIsDigit = char.IsDigit(prev);
                bool curIsDigit = char.IsDigit(c);
                bool camelBoundary = char.IsLower(prev) && char.IsUpper(c);
                bool digitBoundary = prevIsDigit != curIsDigit;

                if (camelBoundary || digitBoundary)
                    Flush(tokens, current);
            }

            current.Append(c);
        }

        Flush(tokens, current);
        return tokens;
    }

    private static void Flush(List<string> tokens, StringBuilder current)
    {
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
            current.Clear();
        }
    }
}
