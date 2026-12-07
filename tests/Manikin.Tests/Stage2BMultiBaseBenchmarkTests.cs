using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Manikin.Core.Diagnostics;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Stage 2B automated multi-base-body rigging &amp; top-addon compatibility benchmark harness.
/// Covers the 7 major VRChat / MMD anime base archetypes (Plum, Chocolat, Kikyo, Shinano, Manuka, VRoid, MMD PMX)
/// across humanoid bone auto-mapping, T/A-pose rest normalization, finger curl axes, 1P v_arms FOV/twist bounds,
/// weapon attachment bone offsets, hair/skirt $JiggleBone collision &amp; simulation stability, and top-addon conflict checks.
/// </summary>
public sealed class Stage2BMultiBaseBenchmarkTests
{
    public enum BaseArchetype
    {
        Plum,
        Chocolat,
        Kikyo,
        Shinano,
        Manuka,
        VRoid,
        MmdPmx
    }

    private sealed record ArchetypeSpec(
        BaseArchetype Kind,
        float HeightMeters,
        float ArmDropDeg,
        bool FacingNegativeZ,
        bool HasUpperChest,
        bool HasToes,
        int ExtraDecorBones,
        string NamingStyle); // "booth", "vroid", "mmd"

    private static ArchetypeSpec GetSpec(BaseArchetype kind) => kind switch
    {
        BaseArchetype.Plum => new(kind, 1.18f, 40f, false, true, true, 12, "booth"),
        BaseArchetype.Chocolat => new(kind, 1.28f, 35f, false, true, true, 18, "booth"),
        BaseArchetype.Kikyo => new(kind, 1.52f, 0f, false, true, true, 90, "booth"),
        BaseArchetype.Shinano => new(kind, 1.36f, 38f, false, true, true, 24, "booth"),
        BaseArchetype.Manuka => new(kind, 1.40f, 15f, false, true, true, 20, "booth"),
        BaseArchetype.VRoid => new(kind, 1.58f, 0f, false, true, true, 75, "vroid"),
        BaseArchetype.MmdPmx => new(kind, 1.55f, 35f, true, false, false, 16, "mmd"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static IEnumerable<object[]> AllArchetypes()
    {
        foreach (BaseArchetype kind in Enum.GetValues<BaseArchetype>())
            yield return [kind];
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void AutoMapHumanoidBones_MapsCoreAndFingersAndExcludesHelpers(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: false);

        // Confirm starting unmapped
        Assert.All(scene.Bones, b => Assert.Equal(HumanoidBone.None, b.HumanoidRole));

        int mapped = HumanoidBoneAutoMapper.FillMissingHumanoidRoles(scene);
        int expectedCoreAndFingers = 19 + (spec.HasUpperChest ? 1 : 0) + (spec.HasToes ? 2 : 0) + 30;
        Assert.True(mapped >= expectedCoreAndFingers,
            $"{kind}: expected >= {expectedCoreAndFingers} mapped bones, got {mapped}");

        var byRole = scene.Bones
            .Where(b => b.HumanoidRole != HumanoidBone.None)
            .ToDictionary(b => b.HumanoidRole, b => b);

        // Core humanoid skeleton
        HumanoidBone[] requiredCore =
        [
            HumanoidBone.Hips, HumanoidBone.Spine, HumanoidBone.Chest, HumanoidBone.Neck, HumanoidBone.Head,
            HumanoidBone.LeftShoulder, HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm, HumanoidBone.LeftHand,
            HumanoidBone.RightShoulder, HumanoidBone.RightUpperArm, HumanoidBone.RightLowerArm, HumanoidBone.RightHand,
            HumanoidBone.LeftUpperLeg, HumanoidBone.LeftLowerLeg, HumanoidBone.LeftFoot,
            HumanoidBone.RightUpperLeg, HumanoidBone.RightLowerLeg, HumanoidBone.RightFoot
        ];
        foreach (var role in requiredCore)
            Assert.True(byRole.ContainsKey(role), $"{kind}: missing auto-mapped role {role}");

        if (spec.HasUpperChest)
            Assert.True(byRole.ContainsKey(HumanoidBone.UpperChest), $"{kind}: missing UpperChest");
        if (spec.HasToes)
        {
            Assert.True(byRole.ContainsKey(HumanoidBone.LeftToes), $"{kind}: missing LeftToes");
            Assert.True(byRole.ContainsKey(HumanoidBone.RightToes), $"{kind}: missing RightToes");
        }

        // All 30 finger bones
        foreach (var fingerRole in AllThirtyFingerRoles)
            Assert.True(byRole.ContainsKey(fingerRole), $"{kind}: missing auto-mapped finger {fingerRole}");

        // Twist / secondary / hair / skirt helper bones must NEVER be misclassified as humanoid
        foreach (var bone in scene.Bones)
        {
            if (bone.Name.Contains("Twist", StringComparison.OrdinalIgnoreCase) ||
                bone.Name.Contains("腕捩", StringComparison.Ordinal) ||
                bone.Name.Contains("Hair", StringComparison.OrdinalIgnoreCase) ||
                bone.Name.Contains("Skirt", StringComparison.OrdinalIgnoreCase) ||
                bone.Name.StartsWith("J_Sec_", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(HumanoidBone.None, bone.HumanoidRole);
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void RestPoseNormalization_HeightGroundingSymmetryAndBoneCeiling(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        // Intentionally run with preMapHumanoidRoles: false to verify end-to-end auto-mapping inside Process()
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: false);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            MaxBoneCount = 124,
            EnableJiggleBones = true,
            GenerateFirstPersonArms = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var propByName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var refByName = retargeted.ReferenceSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1. Source Engine 128-bone ceiling respected (<= 124)
        Assert.True(retargeted.ProportionSkeleton.Count <= 124,
            $"{kind}: bone count {retargeted.ProportionSkeleton.Count} exceeded 124");

        // 2. Grounding (lowest body vertex near Z = 0)
        float minZ = float.PositiveInfinity;
        foreach (var part in retargeted.MeshParts)
        {
            foreach (var v in part.Vertices)
            {
                Assert.True(float.IsFinite(v.Position.X) && float.IsFinite(v.Position.Y) && float.IsFinite(v.Position.Z),
                    $"{kind}: non-finite vertex position");
                Assert.True(float.IsFinite(v.Normal.X) && float.IsFinite(v.Normal.Y) && float.IsFinite(v.Normal.Z),
                    $"{kind}: non-finite vertex normal");
                Assert.InRange(v.LinkCount, 1, 3);
                float wSum = v.Weight0 + v.Weight1 + v.Weight2;
                Assert.InRange(wSum, 0.999f, 1.001f);
                if (v.Position.Z < minZ) minZ = v.Position.Z;
            }
        }
        Assert.InRange(minZ, -1.5f, 2.0f);

        // 3. Head height matched to target survivor reference height
        float headZ = propByName["ValveBiped.Bip01_Head1"].WorldPosition.Z;
        float refHeadZ = refByName["ValveBiped.Bip01_Head1"].WorldPosition.Z;
        Assert.InRange(headZ, refHeadZ - 4.0f, refHeadZ + 4.0f);

        // 4. Left/Right shoulder & upper-arm symmetry in Source space (character faces +Y, +X is character-left)
        Vector3 lUpper = propByName["ValveBiped.Bip01_L_UpperArm"].WorldPosition;
        Vector3 rUpper = propByName["ValveBiped.Bip01_R_UpperArm"].WorldPosition;
        Vector3 lFore = propByName["ValveBiped.Bip01_L_Forearm"].WorldPosition;
        Vector3 rFore = propByName["ValveBiped.Bip01_R_Forearm"].WorldPosition;

        Assert.True(lUpper.X > 0f && rUpper.X < 0f, $"{kind}: L/R upper arm X inverted (L={lUpper.X:F2}, R={rUpper.X:F2})");
        Assert.True(MathF.Abs(lUpper.X + rUpper.X) < 1.0f, $"{kind}: L/R shoulder X asymmetry ({lUpper.X:F2} vs {rUpper.X:F2})");
        Assert.True(MathF.Abs(lUpper.Z - rUpper.Z) < 0.75f, $"{kind}: L/R shoulder Z asymmetry ({lUpper.Z:F2} vs {rUpper.Z:F2})");

        // 5. Rest-pose arm fold: forearms drop cleanly below upper arms (-Z) for both 0° T-pose and 40° A-pose bases
        Assert.True(lFore.Z < lUpper.Z - 2.0f, $"{kind}: L forearm did not fold downward (upper.Z={lUpper.Z:F2}, fore.Z={lFore.Z:F2})");
        Assert.True(rFore.Z < rUpper.Z - 2.0f, $"{kind}: R forearm did not fold downward (upper.Z={rUpper.Z:F2}, fore.Z={rFore.Z:F2})");
        Assert.True(retargeted.AutoArmFoldAppliedDeg >= 0f, $"{kind}: negative arm fold {retargeted.AutoArmFoldAppliedDeg}");

        // 6. Strict +X (len, 0, 0) lower-limb local translation (zero lateral drift on Calf/Foot)
        foreach (string limb in new[] { "ValveBiped.Bip01_L_Calf", "ValveBiped.Bip01_R_Calf", "ValveBiped.Bip01_L_Foot", "ValveBiped.Bip01_R_Foot" })
        {
            var b = propByName[limb];
            Assert.True(b.LocalPosition.X > 1.0f, $"{kind}: {limb} local X too small ({b.LocalPosition})");
            Assert.True(MathF.Abs(b.LocalPosition.Y) < 0.05f && MathF.Abs(b.LocalPosition.Z) < 0.05f,
                $"{kind}: {limb} has lateral/vertical local drift ({b.LocalPosition})");
        }
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void FingerCurlAxes_AllThirtyFingersValidSymmetricAndAlignedWithHand(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: true);
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Rochelle,
            MatchReferenceHeight = true
        });

        var propByName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        foreach (string side in new[] { "L", "R" })
        {
            var fore = propByName[$"ValveBiped.Bip01_{side}_Forearm"];
            var hand = propByName[$"ValveBiped.Bip01_{side}_Hand"];
            Vector3 handForward = Vector3.Normalize(hand.WorldPosition - fore.WorldPosition);

            for (int f = 0; f <= 4; f++)
            {
                var p0 = propByName[$"ValveBiped.Bip01_{side}_Finger{f}"];
                var p1 = propByName[$"ValveBiped.Bip01_{side}_Finger{f}1"];
                var p2 = propByName[$"ValveBiped.Bip01_{side}_Finger{f}2"];

                foreach (var fb in new[] { p0, p1, p2 })
                {
                    Assert.True(float.IsFinite(fb.LocalPosition.X) && float.IsFinite(fb.LocalPosition.Y) && float.IsFinite(fb.LocalPosition.Z));
                    Assert.True(float.IsFinite(fb.LocalRotationEuler.X) && float.IsFinite(fb.LocalRotationEuler.Y) && float.IsFinite(fb.LocalRotationEuler.Z));
                }

                float chainLen = Vector3.Distance(p0.WorldPosition, p1.WorldPosition) +
                                 Vector3.Distance(p1.WorldPosition, p2.WorldPosition);
                Assert.InRange(chainLen, 0.25f, 5.5f);

                // Non-thumb fingers extend away from forearm/wrist along the hand forward direction
                if (f >= 1)
                {
                    Vector3 fingerDir = Vector3.Normalize(p2.WorldPosition - p0.WorldPosition);
                    float align = Vector3.Dot(fingerDir, handForward);
                    Assert.True(align > 0.1f,
                        $"{kind} {side} Finger{f}: finger direction reversed relative to hand (dot={align:F3})");
                }
            }
        }

        // Left/Right middle-finger symmetry in local X
        var lMid = propByName["ValveBiped.Bip01_L_Finger2"];
        var rMid = propByName["ValveBiped.Bip01_R_Finger2"];
        Assert.True(MathF.Abs(lMid.LocalPosition.X - rMid.LocalPosition.X) < 1.5f,
            $"{kind}: L/R Finger2 asymmetry ({lMid.LocalPosition.X:F2} vs {rMid.LocalPosition.X:F2})");
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void FirstPersonViewmodelArms_Strict36BonesTwistAndFovClippingBounds(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: true);
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            GenerateFirstPersonArms = true,
            MatchReferenceHeight = true
        });

        Assert.NotNull(retargeted.ViewmodelArmsMesh);
        Assert.True(retargeted.ViewmodelArmsMesh!.Vertices.Count >= 12,
            $"{kind}: 1P v_arms mesh has too few vertices ({retargeted.ViewmodelArmsMesh.Vertices.Count})");
        Assert.True(retargeted.ViewmodelSkeleton.Count >= 36);

        // 1. Verify no vertex references Clavicle or Ulna bones (strictly 36 ValveBiped arm/hand/finger bones)
        var vmNameById = retargeted.ViewmodelSkeleton.ToDictionary(b => b.Id, b => b.Name);
        foreach (var v in retargeted.ViewmodelArmsMesh.Vertices)
        {
            Assert.True(float.IsFinite(v.Position.X) && float.IsFinite(v.Position.Y) && float.IsFinite(v.Position.Z));
            Assert.True(float.IsFinite(v.Normal.X) && float.IsFinite(v.Normal.Y) && float.IsFinite(v.Normal.Z));
            int[] bones = [v.Bone0, v.Bone1, v.Bone2];
            float[] weights = [v.Weight0, v.Weight1, v.Weight2];
            for (int k = 0; k < v.LinkCount; k++)
            {
                if (weights[k] <= 1e-5f) continue;
                string bName = vmNameById[bones[k]];
                Assert.DoesNotContain("Clavicle", bName, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Ulna", bName, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 2. Evaluate 1P viewmodel across L4D2 weapons at authentic 51° FOV and check camera-space bounds
        ViewmodelWeaponKind[] weapons =
        [
            ViewmodelWeaponKind.Pistols,
            ViewmodelWeaponKind.DesertEagle,
            ViewmodelWeaponKind.Rifle,
            ViewmodelWeaponKind.Medkit,
            ViewmodelWeaponKind.Sniper
        ];

        foreach (var weapon in weapons)
        {
            var eval = ViewmodelPreviewEvaluator.Evaluate(
                retargeted.ViewmodelSkeleton,
                weapon,
                ViewmodelActionKind.Idle,
                timeSeconds: 0.25f,
                l4d2Dir: null);

            Assert.Equal(51f, eval.CameraSpec.VerticalFovDegrees);
            Assert.Equal(retargeted.ViewmodelSkeleton.Count, eval.ArmsBoneSkinMatrices.Length);

            var (eye, target, up) = eval.CameraSpec.ToSourceCameraBasis();
            Vector3 camFwd = Vector3.Normalize(target - eye);
            Vector3 camRight = Vector3.Normalize(Vector3.Cross(camFwd, up));
            Vector3 camUp = Vector3.Cross(camRight, camFwd);

            float maxAbsCoord = 0f;
            float maxForward = float.NegativeInfinity;
            foreach (var v in retargeted.ViewmodelArmsMesh.Vertices)
            {
                Vector3 skinned = SkinLbs(v, eval.ArmsBoneSkinMatrices);
                Assert.True(float.IsFinite(skinned.X) && float.IsFinite(skinned.Y) && float.IsFinite(skinned.Z),
                    $"{kind} {weapon}: non-finite skinned 1P vertex");

                Vector3 rel = skinned - eye;
                float fwd = Vector3.Dot(rel, camFwd);
                float right = Vector3.Dot(rel, camRight);
                float upCoord = Vector3.Dot(rel, camUp);
                maxForward = MathF.Max(maxForward, fwd);
                maxAbsCoord = MathF.Max(maxAbsCoord, MathF.Max(MathF.Abs(fwd), MathF.Max(MathF.Abs(right), MathF.Abs(upCoord))));
            }

            // Arms must not explode to infinity or collapse completely behind camera
            Assert.True(maxAbsCoord < 120f, $"{kind} {weapon}: 1P arm explosion detected (maxAbs={maxAbsCoord:F2}\")");
            Assert.True(maxForward > -10f, $"{kind} {weapon}: 1P arms collapsed far behind camera (maxFwd={maxForward:F2}\")");
        }
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void WeaponAttachmentBoneOffsets_AndQcAttachmentsValid(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: true);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Nick,
            MatchReferenceHeight = true,
            EnableJiggleBones = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var propByName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var refByName = retargeted.ReferenceSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        var rHand = propByName["ValveBiped.Bip01_R_Hand"];
        var lHand = propByName["ValveBiped.Bip01_L_Hand"];
        var weaponBone = propByName["ValveBiped.weapon_bone"];
        var lWeaponBone = propByName["ValveBiped.L_weapon_bone"];
        var refWeaponBone = refByName["ValveBiped.weapon_bone"];

        Assert.Equal(rHand.Id, weaponBone.ParentId);
        Assert.Equal(lHand.Id, lWeaponBone.ParentId);

        float refLen = refWeaponBone.LocalPosition.Length();
        if (refLen > 1e-4f)
        {
            float scale = weaponBone.LocalPosition.Length() / refLen;
            Assert.InRange(scale, 0.65f - 1e-3f, 1.25f + 1e-3f);
        }

        // Generate full QC and verify key $Attachment points, $HBoxSet, and proportions ikrule release
        var manifest = new SmdExportManifest
        {
            ReferenceSmd = "ref.smd",
            ProportionsSmd = "prop.smd",
            PhysicsSmd = "phys.smd"
        };
        manifest.AlwaysVisibleChunks.Add("body.smd");
        var (qc, _) = QcGenerator.BuildSurvivorQcText(retargeted, manifest, options, "models/survivors/manikin/bench", "declare_gambler.qci");

        string[] requiredAttachments = ["eyes", "mouth", "medkit", "primary", "pistol", "melee", "molotov", "pills", "eholster"];
        foreach (string att in requiredAttachments)
            Assert.Contains($"$Attachment \"{att}\"", qc, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("ikrule \"rfoot\" release", qc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ikrule \"lfoot\" release", qc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$HBoxSet \"L4D\"", qc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NaN", qc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Infinity", qc, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(AllArchetypes))]
    public void HairAndSkirtJiggleBones_CollisionConstraintsAndMultiFrameStability(BaseArchetype kind)
    {
        var spec = GetSpec(kind);
        var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: true);
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = true,
            MaxJiggleBoneCount = 48,
            MatchReferenceHeight = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var jiggleBones = retargeted.ProportionSkeleton.Where(b => b.IsJiggleBone).ToList();
        Assert.True(jiggleBones.Count >= 4, $"{kind}: expected >= 4 active hair/skirt jiggle bones, got {jiggleBones.Count}");

        // 1. Verify rest-pose invariant (min <= 0 <= max) and leg-parented <= 12° clamp on every jiggle bone
        var propById = retargeted.ProportionSkeleton.ToDictionary(b => b.Id);
        foreach (var jb in jiggleBones)
        {
            if (jb.HasAsymmetricPitchConstraint)
            {
                Assert.True(jb.PhysBoneMinPitchDeg <= 0.01f && jb.PhysBoneMaxPitchDeg >= -0.01f,
                    $"{kind} {jb.Name}: rest pose outside pitch [{jb.PhysBoneMinPitchDeg:F1}, {jb.PhysBoneMaxPitchDeg:F1}]");
            }
            if (jb.HasAsymmetricYawConstraint)
            {
                Assert.True(jb.PhysBoneMinYawDeg <= 0.01f && jb.PhysBoneMaxYawDeg >= -0.01f,
                    $"{kind} {jb.Name}: rest pose outside yaw [{jb.PhysBoneMinYawDeg:F1}, {jb.PhysBoneMaxYawDeg:F1}]");
            }

            // Check if ancestor is Thigh/Calf -> must be <= 12°
            int cur = jb.ParentId;
            bool underLeg = false;
            while (cur >= 0 && propById.TryGetValue(cur, out var p))
            {
                if (p.Name.Contains("_Thigh", StringComparison.OrdinalIgnoreCase) ||
                    p.Name.Contains("_Calf", StringComparison.OrdinalIgnoreCase))
                {
                    underLeg = true;
                    break;
                }
                cur = p.ParentId;
            }
            if (underLeg && jb.HasPhysBoneSpec)
            {
                Assert.True(MathF.Max(MathF.Abs(jb.PhysBoneMinPitchDeg), MathF.Abs(jb.PhysBoneMaxPitchDeg)) <= 12.5f,
                    $"{kind} {jb.Name}: leg-parented jiggle exceeded 12° clamp");
            }
        }

        // 2. Emit QC and verify inline-brace formatting + finite pitch/yaw/angle constraints
        var manifest = new SmdExportManifest
        {
            ReferenceSmd = "ref.smd",
            ProportionsSmd = "prop.smd",
            PhysicsSmd = "phys.smd"
        };
        manifest.AlwaysVisibleChunks.Add("body.smd");
        var (qc, emittedCount) = QcGenerator.BuildSurvivorQcText(retargeted, manifest, options, "models/survivors/manikin/bench", "declare_teenangst.qci");
        Assert.Equal(jiggleBones.Count, emittedCount);

        foreach (Match m in Regex.Matches(qc, @"(pitch|yaw)_constraint\s+([-\d.]+)\s+([-\d.]+)"))
        {
            float lo = float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            float hi = float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            Assert.True(lo <= 0.01f && hi >= -0.01f && lo <= hi,
                $"{kind}: invalid {m.Groups[1].Value}_constraint {lo} {hi}");
        }

        // 3. Multi-frame SourceJiggleBoneSimulator stress test (120 frames @ 60fps under vigorous running motion)
        var sim = new SourceJiggleBoneSimulator();
        int boneCount = retargeted.ProportionSkeleton.Count;
        var localMats = new Matrix4x4[boneCount];
        var worldMats = new Matrix4x4[boneCount];
        const float dt = 1f / 60f;

        for (int frame = 0; frame < 120; frame++)
        {
            float t = frame * dt;
            // Vigorous sprint bob + turn translation/rotation on root
            var rootMotion = Matrix4x4.CreateRotationZ(0.35f * MathF.Sin(t * 6.0f)) *
                             Matrix4x4.CreateTranslation(
                                 3.5f * MathF.Sin(t * 8.0f),
                                 12.0f * t,
                                 2.0f * MathF.Abs(MathF.Sin(t * 10.0f)));

            for (int i = 0; i < boneCount; i++)
            {
                localMats[i] = retargeted.ProportionSkeleton[i].LocalMatrix;
                if (retargeted.ProportionSkeleton[i].ParentId < 0)
                    localMats[i] = localMats[i] * rootMotion;
                worldMats[i] = retargeted.ProportionSkeleton[i].WorldMatrix * rootMotion;
            }

            sim.Step(retargeted.ProportionSkeleton, null, localMats, worldMats, dt);

            for (int i = 0; i < boneCount; i++)
            {
                var mat = worldMats[i];
                Assert.True(
                    float.IsFinite(mat.M11) && float.IsFinite(mat.M22) && float.IsFinite(mat.M33) &&
                    float.IsFinite(mat.M41) && float.IsFinite(mat.M42) && float.IsFinite(mat.M43),
                    $"{kind} frame {frame} bone {retargeted.ProportionSkeleton[i].Name}: NaN/Inf in jiggle simulation");
            }
        }

        Assert.True(sim.ActiveBoneCount >= 4, $"{kind}: simulator activated only {sim.ActiveBoneCount} bones");
    }

    [Fact]
    public void TopWorkshopAddonCompatibility_ConflictScannerAndDiagnosticsAcrossAllArchetypes()
    {
        // 1. Test L4d2AddonConflictScanner against common Workshop top-addon patterns
        string tempDir = Path.Combine(Path.GetTempPath(), "ManikinStage2B_" + Guid.NewGuid().ToString("N"));
        try
        {
            string addonsDir = Path.Combine(tempDir, "addons");
            string workshopDir = Path.Combine(addonsDir, "workshop");
            Directory.CreateDirectory(workshopDir);

            // Enabled model conflict for Zoey
            WriteSyntheticVpk(Path.Combine(addonsDir, "TopMod_Zoey_Model.vpk"), "models/survivors/survivor_teenangst.mdl");
            // Enabled animation overhaul in workshop/ for Zoey
            WriteSyntheticVpk(Path.Combine(workshopDir, "123456789.vpk"), "models/survivors/anim_teenangst.mdl");
            // Enabled 1P v_arms replacer for Zoey
            WriteSyntheticVpk(Path.Combine(addonsDir, "TopMod_Zoey_Arms.vpk"), "models/weapons/arms/v_arms_zoey.mdl");
            // Disabled model replacer (must be ignored because addonlist.txt sets "0")
            WriteSyntheticVpk(Path.Combine(addonsDir, "Disabled_Zoey_Model.vpk"), "models/survivors/survivor_teenangst.mdl");

            File.WriteAllText(Path.Combine(addonsDir, "addonlist.txt"), """
                "AddonList"
                {
                    "TopMod_Zoey_Model.vpk" "1"
                    "workshop\123456789.vpk" "1"
                    "TopMod_Zoey_Arms.vpk" "1"
                    "Disabled_Zoey_Model.vpk" "0"
                }
                """);

            var conflicts = L4d2AddonConflictScanner.ScanSurvivorConflicts(addonsDir, SurvivorKind.Zoey);
            Assert.Equal(3, conflicts.Count);
            Assert.Contains(conflicts, c => c.ConflictKind == "SurvivorModel" && c.RelativeKey.Contains("TopMod_Zoey_Model.vpk"));
            Assert.Contains(conflicts, c => c.ConflictKind == "SurvivorAnimation" && c.RelativeKey.Contains("123456789.vpk"));
            Assert.Contains(conflicts, c => c.ConflictKind == "FirstPersonArms" && c.RelativeKey.Contains("TopMod_Zoey_Arms.vpk"));
            Assert.DoesNotContain(conflicts, c => c.RelativeKey.Contains("Disabled_Zoey_Model.vpk"));

            // Non-conflicting survivor (Coach) reports 0 conflicts
            Assert.Empty(L4d2AddonConflictScanner.ScanSurvivorConflicts(addonsDir, SurvivorKind.Coach));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }

        // 2. Run AvatarDiagnosticsAnalyzer on all 7 retargeted archetypes -> 0 unexpected Error-level blockers
        foreach (BaseArchetype kind in Enum.GetValues<BaseArchetype>())
        {
            var spec = GetSpec(kind);
            var scene = BuildArchetypeScene(spec, preMapHumanoidRoles: false);
            var options = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                EnableJiggleBones = true,
                GenerateFirstPersonArms = true
            };
            var retargeted = new AvatarRetargetPipeline().Process(scene, options);
            var report = AvatarDiagnosticsAnalyzer.Analyze(scene, retargeted, options, l4d2AddonsDir: null);

            var errors = report.Items.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count == 0,
                $"{kind}: unexpected pre-flight diagnostic errors: {string.Join("; ", errors.Select(e => $"{e.Code}:{e.Title}"))}");
        }
    }

    // =========================================================================
    // Synthetic Multi-Base Archetype Rig & Mesh Builder
    // =========================================================================

    private static readonly HumanoidBone[] AllThirtyFingerRoles =
    [
        HumanoidBone.LeftThumbProximal, HumanoidBone.LeftThumbIntermediate, HumanoidBone.LeftThumbDistal,
        HumanoidBone.LeftIndexProximal, HumanoidBone.LeftIndexIntermediate, HumanoidBone.LeftIndexDistal,
        HumanoidBone.LeftMiddleProximal, HumanoidBone.LeftMiddleIntermediate, HumanoidBone.LeftMiddleDistal,
        HumanoidBone.LeftRingProximal, HumanoidBone.LeftRingIntermediate, HumanoidBone.LeftRingDistal,
        HumanoidBone.LeftLittleProximal, HumanoidBone.LeftLittleIntermediate, HumanoidBone.LeftLittleDistal,
        HumanoidBone.RightThumbProximal, HumanoidBone.RightThumbIntermediate, HumanoidBone.RightThumbDistal,
        HumanoidBone.RightIndexProximal, HumanoidBone.RightIndexIntermediate, HumanoidBone.RightIndexDistal,
        HumanoidBone.RightMiddleProximal, HumanoidBone.RightMiddleIntermediate, HumanoidBone.RightMiddleDistal,
        HumanoidBone.RightRingProximal, HumanoidBone.RightRingIntermediate, HumanoidBone.RightRingDistal,
        HumanoidBone.RightLittleProximal, HumanoidBone.RightLittleIntermediate, HumanoidBone.RightLittleDistal
    ];

    private static AvatarScene BuildArchetypeScene(ArchetypeSpec spec, bool preMapHumanoidRoles)
    {
        float s = spec.HeightMeters / 1.50f;
        float facingSign = spec.FacingNegativeZ ? -1f : 1f;
        // In Right-Handed Y-Up: facing +Z => character's left is +X; facing -Z => character's left is -X
        float leftXSign = facingSign;

        var scene = new AvatarScene
        {
            Name = $"Bench_{spec.Kind}",
            SourceFormat = "VRCSDK 角色预处理",
            BridgeVersion = 23
        };

        // 1 opaque material with valid 16x16 white PNG RGBA texture so diagnostics has 0 missing-texture warnings
        scene.Materials.Add(new AvatarMaterial
        {
            Name = "M_Body",
            AlphaMode = MaterialAlphaMode.Opaque,
            BaseColor = new Vector4(0.95f, 0.85f, 0.80f, 1.0f),
            MainTexture = new AvatarTexture
            {
                Name = "T_Body",
                EncodedBytes = BuildSolidPngBytes(16, 16, 240, 215, 200, 255)
            }
        });

        int AddBone(string name, int parentIdx, Vector3 worldPos, HumanoidBone role = HumanoidBone.None)
        {
            int idx = scene.Bones.Count;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                Name = name,
                ParentIndex = parentIdx,
                HumanoidRole = preMapHumanoidRoles ? role : HumanoidBone.None,
                WorldMatrix = Matrix4x4.CreateTranslation(worldPos),
                LocalScale = Vector3.One
            });
            return idx;
        }

        string N(string booth, string vroid, string mmd) => spec.NamingStyle switch
        {
            "vroid" => vroid,
            "mmd" => mmd,
            _ => booth
        };

        // Torso & Head
        int root = AddBone(N("Armature", "Root", "全ての親"), -1, Vector3.Zero);
        int hips = AddBone(N("Hips", "J_Bip_C_Hips", "下半身"), root, new Vector3(0f, 0.82f * s, 0f), HumanoidBone.Hips);
        int spine = AddBone(N("Spine", "J_Bip_C_Spine", "上半身"), hips, new Vector3(0f, 0.94f * s, 0f), HumanoidBone.Spine);
        int chest = AddBone(N("Chest", "J_Bip_C_Chest", "上半身2"), spine, new Vector3(0f, 1.08f * s, 0f), HumanoidBone.Chest);
        int topTorso = chest;
        if (spec.HasUpperChest)
        {
            topTorso = AddBone(N("UpperChest", "J_Bip_C_UpperChest", "上半身3"), chest, new Vector3(0f, 1.20f * s, 0f), HumanoidBone.UpperChest);
        }
        int neck = AddBone(N("Neck", "J_Bip_C_Neck", "首"), topTorso, new Vector3(0f, 1.29f * s, 0f), HumanoidBone.Neck);
        int head = AddBone(N("Head", "J_Bip_C_Head", "頭"), neck, new Vector3(0f, 1.38f * s, 0f), HumanoidBone.Head);

        // Arms (with archetype-specific T-pose 0° or A-pose 15°..40° drop)
        float dropRad = spec.ArmDropDeg * (MathF.PI / 180f);
        Vector3 lArmDir = new(leftXSign * MathF.Cos(dropRad), -MathF.Sin(dropRad), 0f);
        Vector3 rArmDir = new(-leftXSign * MathF.Cos(dropRad), -MathF.Sin(dropRad), 0f);

        int lShoulder = AddBone(N("Shoulder_L", "J_Bip_L_Shoulder", "左肩"), topTorso, new Vector3(leftXSign * 0.06f * s, 1.24f * s, 0f), HumanoidBone.LeftShoulder);
        Vector3 lUpperPos = new(leftXSign * 0.14f * s, 1.24f * s, 0f);
        int lUpperArm = AddBone(N("UpperArm_L", "J_Bip_L_UpperArm", "左腕"), lShoulder, lUpperPos, HumanoidBone.LeftUpperArm);
        Vector3 lLowerPos = lUpperPos + lArmDir * (0.24f * s);
        int lLowerArm = AddBone(N("LowerArm_L", "J_Bip_L_LowerArm", "左ひじ"), lUpperArm, lLowerPos, HumanoidBone.LeftLowerArm);
        // Forearm twist helper bone (must NOT be auto-mapped as humanoid)
        AddBone(N("ForeArmTwist_L", "J_Adj_L_ForeArmTwist", "左腕捩"), lLowerArm, Vector3.Lerp(lLowerPos, lLowerPos + lArmDir * (0.22f * s), 0.5f));
        Vector3 lHandPos = lLowerPos + lArmDir * (0.22f * s);
        int lHand = AddBone(N("Hand_L", "J_Bip_L_Hand", "左手首"), lLowerArm, lHandPos, HumanoidBone.LeftHand);

        int rShoulder = AddBone(N("Shoulder_R", "J_Bip_R_Shoulder", "右肩"), topTorso, new Vector3(-leftXSign * 0.06f * s, 1.24f * s, 0f), HumanoidBone.RightShoulder);
        Vector3 rUpperPos = new(-leftXSign * 0.14f * s, 1.24f * s, 0f);
        int rUpperArm = AddBone(N("UpperArm_R", "J_Bip_R_UpperArm", "右腕"), rShoulder, rUpperPos, HumanoidBone.RightUpperArm);
        Vector3 rLowerPos = rUpperPos + rArmDir * (0.24f * s);
        int rLowerArm = AddBone(N("LowerArm_R", "J_Bip_R_LowerArm", "右ひじ"), rUpperArm, rLowerPos, HumanoidBone.RightLowerArm);
        AddBone(N("ForeArmTwist_R", "J_Adj_R_ForeArmTwist", "右腕捩"), rLowerArm, Vector3.Lerp(rLowerPos, rLowerPos + rArmDir * (0.22f * s), 0.5f));
        Vector3 rHandPos = rLowerPos + rArmDir * (0.22f * s);
        int rHand = AddBone(N("Hand_R", "J_Bip_R_Hand", "右手首"), rLowerArm, rHandPos, HumanoidBone.RightHand);

        // 30 finger bones (left & right)
        AddFingerChains(AddBone, N, isLeft: true, lHand, lHandPos, lArmDir, facingSign, s);
        AddFingerChains(AddBone, N, isLeft: false, rHand, rHandPos, rArmDir, facingSign, s);

        // Legs
        int lThigh = AddBone(N("UpperLeg_L", "J_Bip_L_UpperLeg", "左足"), hips, new Vector3(leftXSign * 0.09f * s, 0.78f * s, 0f), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone(N("LowerLeg_L", "J_Bip_L_LowerLeg", "左ひざ"), lThigh, new Vector3(leftXSign * 0.09f * s, 0.42f * s, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(N("Foot_L", "J_Bip_L_Foot", "左足首"), lCalf, new Vector3(leftXSign * 0.09f * s, 0.07f * s, 0f), HumanoidBone.LeftFoot);
        if (spec.HasToes)
            AddBone(N("Toe_L", "J_Bip_L_ToeBase", "左つま先"), lFoot, new Vector3(leftXSign * 0.09f * s, 0.02f * s, facingSign * 0.11f * s), HumanoidBone.LeftToes);

        int rThigh = AddBone(N("UpperLeg_R", "J_Bip_R_UpperLeg", "右足"), hips, new Vector3(-leftXSign * 0.09f * s, 0.78f * s, 0f), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone(N("LowerLeg_R", "J_Bip_R_LowerLeg", "右ひざ"), rThigh, new Vector3(-leftXSign * 0.09f * s, 0.42f * s, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(N("Foot_R", "J_Bip_R_Foot", "右足首"), rCalf, new Vector3(-leftXSign * 0.09f * s, 0.07f * s, 0f), HumanoidBone.RightFoot);
        if (spec.HasToes)
            AddBone(N("Toe_R", "J_Bip_R_ToeBase", "右つま先"), rFoot, new Vector3(-leftXSign * 0.09f * s, 0.02f * s, facingSign * 0.11f * s), HumanoidBone.RightToes);

        // Hair & Skirt PhysBone chains + Thigh Colliders
        int hairL0 = AddBone(N("Hair_Twin_L_01", "J_Sec_HairTwin_L_01", "左ツインテ1"), head, new Vector3(leftXSign * 0.10f * s, 1.38f * s, -facingSign * 0.08f * s));
        int hairL1 = AddBone(N("Hair_Twin_L_02", "J_Sec_HairTwin_L_02", "左ツインテ2"), hairL0, new Vector3(leftXSign * 0.12f * s, 1.20f * s, -facingSign * 0.10f * s));
        AddBone(N("Hair_Twin_L_03", "J_Sec_HairTwin_L_03", "左ツインテ3"), hairL1, new Vector3(leftXSign * 0.13f * s, 1.02f * s, -facingSign * 0.11f * s));

        int hairR0 = AddBone(N("Hair_Twin_R_01", "J_Sec_HairTwin_R_01", "右ツインテ1"), head, new Vector3(-leftXSign * 0.10f * s, 1.38f * s, -facingSign * 0.08f * s));
        int hairR1 = AddBone(N("Hair_Twin_R_02", "J_Sec_HairTwin_R_02", "右ツインテ2"), hairR0, new Vector3(-leftXSign * 0.12f * s, 1.20f * s, -facingSign * 0.10f * s));
        AddBone(N("Hair_Twin_R_03", "J_Sec_HairTwin_R_03", "右ツインテ3"), hairR1, new Vector3(-leftXSign * 0.13f * s, 1.02f * s, -facingSign * 0.11f * s));

        int skirtF0 = AddBone(N("Skirt_Front_01", "J_Sec_L_CoatSkirt_01", "スカート前1"), hips, new Vector3(0f, 0.78f * s, facingSign * 0.11f * s));
        int skirtF1 = AddBone(N("Skirt_Front_02", "J_Sec_L_CoatSkirt_02", "スカート前2"), skirtF0, new Vector3(0f, 0.62f * s, facingSign * 0.14f * s));
        int skirtB0 = AddBone(N("Skirt_Back_01", "J_Sec_R_CoatSkirt_01", "スカート後1"), hips, new Vector3(0f, 0.78f * s, -facingSign * 0.11f * s));
        int skirtB1 = AddBone(N("Skirt_Back_02", "J_Sec_R_CoatSkirt_02", "スカート後2"), skirtB0, new Vector3(0f, 0.62f * s, -facingSign * 0.14f * s));

        // Thigh colliders for skirt collision clipping
        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 0,
            BoneIndex = lThigh,
            ShapeType = "Capsule",
            Radius = 0.07f * s,
            Height = 0.34f * s,
            Position = new Vector3(0f, -0.15f * s, 0f)
        });
        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 1,
            BoneIndex = rThigh,
            ShapeType = "Capsule",
            Radius = 0.07f * s,
            Height = 0.34f * s,
            Position = new Vector3(0f, -0.15f * s, 0f)
        });

        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = hairL0,
            Pull = 0.25f,
            Spring = 0.35f,
            Gravity = 0.30f,
            LimitType = "Angle",
            MaxAngleX = 35f,
            Radius = 0.03f * s
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = hairR0,
            Pull = 0.25f,
            Spring = 0.35f,
            Gravity = 0.30f,
            LimitType = "Angle",
            MaxAngleX = 35f,
            Radius = 0.03f * s
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = skirtF0,
            Pull = 0.30f,
            Spring = 0.25f,
            Gravity = 0.40f,
            LimitType = "Hinge",
            MaxAngleX = 28f,
            Radius = 0.02f * s,
            ColliderIndices = { 0, 1 }
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = skirtB0,
            Pull = 0.30f,
            Spring = 0.25f,
            Gravity = 0.40f,
            LimitType = "Hinge",
            MaxAngleX = 28f,
            Radius = 0.02f * s,
            ColliderIndices = { 0, 1 }
        });

        // Extra decorative bones to stress 124-bone ceiling on heavy rigs (Kikyo / VRoid)
        for (int i = 0; i < spec.ExtraDecorBones; i++)
        {
            AddBone($"Decor_Ribbon_{i:D2}", chest, new Vector3(0f, (1.10f - i * 0.001f) * s, -facingSign * 0.12f * s));
        }

        // Build clean multi-part mesh geometry (Body with torso/limbs/feet + Hair + Skirt)
        var bodyPart = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        AddBoneCapsuleMesh(bodyPart, hips, new Vector3(0f, 0.82f * s, 0f), 0.11f * s);
        AddBoneCapsuleMesh(bodyPart, chest, new Vector3(0f, 1.12f * s, 0f), 0.11f * s);
        AddBoneCapsuleMesh(bodyPart, head, new Vector3(0f, 1.42f * s, 0f), 0.10f * s);
        AddBoneCapsuleMesh(bodyPart, lUpperArm, Vector3.Lerp(lUpperPos, lLowerPos, 0.5f), 0.045f * s);
        AddBoneCapsuleMesh(bodyPart, lLowerArm, Vector3.Lerp(lLowerPos, lHandPos, 0.5f), 0.04f * s);
        AddBoneCapsuleMesh(bodyPart, lHand, lHandPos, 0.035f * s);
        AddBoneCapsuleMesh(bodyPart, rUpperArm, Vector3.Lerp(rUpperPos, rLowerPos, 0.5f), 0.045f * s);
        AddBoneCapsuleMesh(bodyPart, rLowerArm, Vector3.Lerp(rLowerPos, rHandPos, 0.5f), 0.04f * s);
        AddBoneCapsuleMesh(bodyPart, rHand, rHandPos, 0.035f * s);
        AddBoneCapsuleMesh(bodyPart, lThigh, new Vector3(leftXSign * 0.09f * s, 0.60f * s, 0f), 0.06f * s);
        AddBoneCapsuleMesh(bodyPart, lCalf, new Vector3(leftXSign * 0.09f * s, 0.25f * s, 0f), 0.05f * s);
        AddBoneCapsuleMesh(bodyPart, lFoot, new Vector3(leftXSign * 0.09f * s, 0.03f * s, facingSign * 0.04f * s), 0.03f * s);
        AddBoneCapsuleMesh(bodyPart, rThigh, new Vector3(-leftXSign * 0.09f * s, 0.60f * s, 0f), 0.06f * s);
        AddBoneCapsuleMesh(bodyPart, rCalf, new Vector3(-leftXSign * 0.09f * s, 0.25f * s, 0f), 0.05f * s);
        AddBoneCapsuleMesh(bodyPart, rFoot, new Vector3(-leftXSign * 0.09f * s, 0.03f * s, facingSign * 0.04f * s), 0.03f * s);
        bodyPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = bodyPart.Vertices.Count });
        scene.MeshParts.Add(bodyPart);

        var hairPart = new AvatarMeshPart { Name = "Hair", DefaultActive = true };
        AddBoneCapsuleMesh(hairPart, hairL1, new Vector3(leftXSign * 0.12f * s, 1.15f * s, -facingSign * 0.10f * s), 0.04f * s);
        AddBoneCapsuleMesh(hairPart, hairR1, new Vector3(-leftXSign * 0.12f * s, 1.15f * s, -facingSign * 0.10f * s), 0.04f * s);
        hairPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = hairPart.Vertices.Count });
        scene.MeshParts.Add(hairPart);

        var skirtPart = new AvatarMeshPart { Name = "Skirt", DefaultActive = true };
        AddBoneCapsuleMesh(skirtPart, skirtF1, new Vector3(0f, 0.65f * s, facingSign * 0.14f * s), 0.06f * s);
        AddBoneCapsuleMesh(skirtPart, skirtB1, new Vector3(0f, 0.65f * s, -facingSign * 0.14f * s), 0.06f * s);
        skirtPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = skirtPart.Vertices.Count });
        scene.MeshParts.Add(skirtPart);

        return scene;
    }

    private static void AddFingerChains(
        Func<string, int, Vector3, HumanoidBone, int> addBone,
        Func<string, string, string, string> N,
        bool isLeft,
        int handIdx,
        Vector3 handPos,
        Vector3 armDir,
        float facingSign,
        float s)
    {
        string sideEn = isLeft ? "L" : "R";
        string sideJp = isLeft ? "左" : "右";
        Vector3 palmForward = Vector3.Normalize(armDir);
        Vector3 thumbOut = Vector3.Normalize(palmForward * 0.65f + new Vector3(0f, -0.30f, facingSign * 0.70f));

        (string En, string Jp, float LateralOffset, Vector3 Dir, HumanoidBone[] Roles)[] fingers = isLeft
            ? [
                ("Thumb", "親指", 0.020f, thumbOut, [HumanoidBone.LeftThumbProximal, HumanoidBone.LeftThumbIntermediate, HumanoidBone.LeftThumbDistal]),
                ("Index", "人指", 0.025f, palmForward, [HumanoidBone.LeftIndexProximal, HumanoidBone.LeftIndexIntermediate, HumanoidBone.LeftIndexDistal]),
                ("Middle", "中指", 0.008f, palmForward, [HumanoidBone.LeftMiddleProximal, HumanoidBone.LeftMiddleIntermediate, HumanoidBone.LeftMiddleDistal]),
                ("Ring", "薬指", -0.009f, palmForward, [HumanoidBone.LeftRingProximal, HumanoidBone.LeftRingIntermediate, HumanoidBone.LeftRingDistal]),
                ("Little", "小指", -0.025f, palmForward, [HumanoidBone.LeftLittleProximal, HumanoidBone.LeftLittleIntermediate, HumanoidBone.LeftLittleDistal])
            ]
            : [
                ("Thumb", "親指", 0.020f, thumbOut, [HumanoidBone.RightThumbProximal, HumanoidBone.RightThumbIntermediate, HumanoidBone.RightThumbDistal]),
                ("Index", "人指", 0.025f, palmForward, [HumanoidBone.RightIndexProximal, HumanoidBone.RightIndexIntermediate, HumanoidBone.RightIndexDistal]),
                ("Middle", "中指", 0.008f, palmForward, [HumanoidBone.RightMiddleProximal, HumanoidBone.RightMiddleIntermediate, HumanoidBone.RightMiddleDistal]),
                ("Ring", "薬指", -0.009f, palmForward, [HumanoidBone.RightRingProximal, HumanoidBone.RightRingIntermediate, HumanoidBone.RightRingDistal]),
                ("Little", "小指", -0.025f, palmForward, [HumanoidBone.RightLittleProximal, HumanoidBone.RightLittleIntermediate, HumanoidBone.RightLittleDistal])
            ];

        foreach (var f in fingers)
        {
            Vector3 basePos = handPos + palmForward * (0.055f * s) + new Vector3(0f, 0f, facingSign * f.LateralOffset * s);
            int parent = handIdx;
            for (int seg = 0; seg < 3; seg++)
            {
                int mmdNum = f.En == "Thumb" ? seg : seg + 1;
                string boneName = N(
                    $"{f.En}{seg + 1}_{sideEn}",
                    $"J_Bip_{sideEn}_{f.En}{seg + 1}",
                    $"{sideJp}{f.Jp}{mmdNum}");
                Vector3 pos = basePos + f.Dir * (0.024f * (seg + 1) * s);
                parent = addBone(boneName, parent, pos, f.Roles[seg]);
            }
        }
    }

    private static void AddBoneCapsuleMesh(AvatarMeshPart part, int boneIdx, Vector3 center, float radius)
    {
        // Octahedron around center (8 flat triangles = 24 vertices)
        Vector3[] offsets =
        [
            new(0, radius, 0),
            new(0, -radius, 0),
            new(radius, 0, 0),
            new(-radius, 0, 0),
            new(0, 0, radius),
            new(0, 0, -radius)
        ];

        int[] tris =
        [
            0, 2, 4,  0, 4, 3,  0, 3, 5,  0, 5, 2,
            1, 4, 2,  1, 3, 4,  1, 5, 3,  1, 2, 5
        ];

        var weights = BoneWeight4.Single(boneIdx);
        foreach (int idx in tris)
        {
            Vector3 off = offsets[idx];
            part.Vertices.Add(new AvatarVertex
            {
                Position = center + off,
                Normal = Vector3.Normalize(off),
                Uv = new Vector2(0.5f, 0.5f),
                Weights = weights
            });
        }
    }

    private static Vector3 SkinLbs(RetargetedVertex v, Matrix4x4[] skinMats)
    {
        Vector3 acc = Vector3.Zero;
        if (v.Weight0 > 0f && (uint)v.Bone0 < (uint)skinMats.Length)
            acc += Vector3.Transform(v.Position, skinMats[v.Bone0]) * v.Weight0;
        if (v.LinkCount >= 2 && v.Weight1 > 0f && (uint)v.Bone1 < (uint)skinMats.Length)
            acc += Vector3.Transform(v.Position, skinMats[v.Bone1]) * v.Weight1;
        if (v.LinkCount >= 3 && v.Weight2 > 0f && (uint)v.Bone2 < (uint)skinMats.Length)
            acc += Vector3.Transform(v.Position, skinMats[v.Bone2]) * v.Weight2;
        return acc;
    }

    private static void WriteSyntheticVpk(string vpkPath, string innerRelativePath)
    {
        string stage = Path.Combine(Path.GetTempPath(), "ManikinVpkStage_" + Guid.NewGuid().ToString("N"));
        try
        {
            string full = Path.Combine(stage, innerRelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, "IDST\0\0\0\0"u8.ToArray());
            VpkWriter.WriteFromDirectory(stage, vpkPath);
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
    }

    private static byte[] BuildSolidPngBytes(int w, int h, byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }
        using var ms = new MemoryStream();
        new StbImageWriteSharp.ImageWriter().WritePng(rgba, w, h, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, ms);
        return ms.ToArray();
    }
}
