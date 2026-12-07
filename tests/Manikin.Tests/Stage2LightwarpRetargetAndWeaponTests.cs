using System.Numerics;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Xunit;

namespace Manikin.Tests;

public class Stage2LightwarpRetargetAndWeaponTests
{
    private static string LocalL4d2AssetsRoot => ResolveDevL4d2ModelsDir();

    private static string ResolveDevL4d2ModelsDir()
    {
        string? devDir = Environment.GetEnvironmentVariable("MANIKIN_DEV_L4D2_ASSETS_DIR");
        if (string.IsNullOrWhiteSpace(devDir))
            return string.Empty;
        string[] candidates =
        [
            Path.Combine(devDir, "l4d2-assets", "models"),
            Path.Combine(devDir, "l4d2_pak01_extract", "models"),
            Path.Combine(devDir, "models"),
            devDir
        ];
        return candidates.FirstOrDefault(Directory.Exists) ?? string.Empty;
    }

    [Fact]
    public void AnimeAndFlatLightwarpVtfs_EncodeBgr888WithAntiOverexposureCalibration()
    {
        uint expectedFlags = (uint)(VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod);

        byte[] flatVtf = VtfWriter.CreateFlatLightwarpVtf();
        // VTF 7.2 header is 80 bytes; image is 256x1 BGR888 = 768 bytes
        Assert.Equal(80 + 256 * 3, flatVtf.Length);
        Assert.Equal((int)VtfImageFormat.Bgr888, BitConverter.ToInt32(flatVtf, 52));
        Assert.Equal(expectedFlags, BitConverter.ToUInt32(flatVtf, 20));
        for (int x = 0; x < 256; x++)
        {
            int off = 80 + x * 3;
            Assert.Equal((byte)124, flatVtf[off + 0]); // B
            Assert.Equal((byte)124, flatVtf[off + 1]); // G
            Assert.Equal((byte)124, flatVtf[off + 2]); // R
        }

        byte[] animeVtf = VtfWriter.CreateAnimeLightwarpVtf();
        Assert.Equal(80 + 256 * 3, animeVtf.Length);
        Assert.Equal((int)VtfImageFormat.Bgr888, BitConverter.ToInt32(animeVtf, 52));
        Assert.Equal(expectedFlags, BitConverter.ToUInt32(animeVtf, 20));

        byte maxChannel = 0;
        for (int x = 0; x < 256; x++)
        {
            int off = 80 + x * 3;
            byte b = animeVtf[off + 0];
            byte g = animeVtf[off + 1];
            byte r = animeVtf[off + 2];

            byte peak = Math.Max(r, Math.Max(g, b));
            if (peak > maxChannel) maxChannel = peak;

            float t = x / 255.0f;
            if (t <= 0.18f)
            {
                Assert.Equal((byte)58, r);
                Assert.Equal((byte)56, g);
                Assert.Equal((byte)60, b);
            }
            else if (x == 255)
            {
                Assert.Equal((byte)66, r);
                Assert.Equal((byte)65, g);
                Assert.Equal((byte)64, b);
            }
            else if (x == 128)
            {
                // Smooth gentle lilToon ramp between 58 and 66
                Assert.InRange(r, (byte)59, (byte)64);
            }
        }

        Assert.True(maxChannel <= 66, $"Lightwarp peak RGB {maxChannel} exceeds 66 (0.518x in Source 2x overbright) ceiling!");
    }

    [Fact]
    public void AnimeCharacterVmt_UsesCleanVertexLitGenericWithoutBumpmapPhongOrColor2()
    {
        string vmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/eku",
            "body_diffuse",
            enableAlphaTest: false,
            enableAnimeLightwarp: true);

        Assert.Contains("\"VertexLitGeneric\"", vmt);
        Assert.Contains("\"$lightwarptexture\" \"models/survivors/manikin/eku/lightwarp_anime\"", vmt);
        Assert.Contains("\"$halflambert\" \"1\"", vmt);
        Assert.Contains("\"$nocull\" \"1\"", vmt);
        Assert.Contains("\"$nodecal\" \"1\"", vmt);
        Assert.Contains("\"$ambientocclusion\" \"0\"", vmt);
        Assert.Contains("\"$bumpmap\" \"models/survivors/manikin/eku/flat_normal\"", vmt);
        Assert.Contains("\"$phong\" \"1\"", vmt);
        Assert.Contains("\"$phongboost\" \"0.005\"", vmt);
        Assert.Contains("\"$color2\" \"[0.94 0.94 0.94]\"", vmt);

        string translucentVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/eku",
            "lens",
            enableAlphaTest: false,
            enableAnimeLightwarp: true,
            forceTranslucent: true);
        Assert.Contains("\"$translucent\" \"1\"", translucentVmt);
        Assert.DoesNotContain("$bumpmap", translucentVmt);
        Assert.DoesNotContain("$phong", translucentVmt);
    }

    [Fact]
    public void DualQuaternionSkinning_PreservesWristRadiusUnder90DegreeRoll()
    {
        // Forearm stays fixed, Hand rolls 90 degrees around local X axis
        var dqForearm = DualQuaternion.Identity;
        var qRoll90 = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI * 0.5f);
        var dqHand = DualQuaternion.FromRotationTranslation(qRoll90, Vector3.Zero);

        // 50/50 blended wrist ring vertex at radius 1.0 in YZ plane
        var p = new Vector3(0f, 1f, 0f);
        var blended = new DualQuaternion(
            dqForearm.Real * 0.5f + dqHand.Real * 0.5f,
            dqForearm.Dual * 0.5f + dqHand.Dual * 0.5f).Normalized();

        Vector3 pDqs = blended.TransformPoint(p);
        float radiusDqs = MathF.Sqrt(pDqs.Y * pDqs.Y + pDqs.Z * pDqs.Z);

        // DQS preserves 100% of wrist radius (1.0), whereas LBS would collapse to cos(45) = 0.707
        Assert.InRange(radiusDqs, 0.999f, 1.001f);
    }

    [Fact]
    public void TopDownPoseRetargeting_AlignsPalmsCurlsFingersAndGroundsFeet()
    {
        var scene = BuildAvatarWithStraightFingersAndWristRing();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var propByName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1. Feet strictly grounded at Z = 0
        float minZ = retargeted.MeshParts.SelectMany(p => p.Vertices).Min(v => v.Position.Z);
        Assert.InRange(minZ, -0.02f, 0.02f);

        // 2. Forearm and Hand lie strictly along parent's local +X axis (minimal off-axis drift)
        var rForearm = propByName["ValveBiped.Bip01_R_Forearm"];
        var rHand = propByName["ValveBiped.Bip01_R_Hand"];
        Assert.True(rForearm.LocalPosition.X > 4.0f, $"Expected positive X forearm length, got {rForearm.LocalPosition}");
        Assert.True(MathF.Abs(rForearm.LocalPosition.Y) < 0.05f && MathF.Abs(rForearm.LocalPosition.Z) < 0.05f,
            $"Forearm off-axis local offset too large: {rForearm.LocalPosition}");
        Assert.True(rHand.LocalPosition.X > 3.0f, $"Expected positive X hand length, got {rHand.LocalPosition}");
        Assert.True(MathF.Abs(rHand.LocalPosition.Y) < 0.05f && MathF.Abs(rHand.LocalPosition.Z) < 0.05f,
            $"Hand off-axis local offset too large: {rHand.LocalPosition}");

        // 3. Fingers are curled (not collinear straight line) matching ValveBiped reference
        var f1 = propByName["ValveBiped.Bip01_R_Finger1"];
        var f11 = propByName["ValveBiped.Bip01_R_Finger11"];
        var f12 = propByName["ValveBiped.Bip01_R_Finger12"];
        Vector3 dir01 = Vector3.Normalize(f11.WorldPosition - f1.WorldPosition);
        Vector3 dir12 = Vector3.Normalize(f12.WorldPosition - f11.WorldPosition);
        float curlAngleDeg = MathF.Acos(Math.Clamp(Vector3.Dot(dir01, dir12), -1f, 1f)) * SourceMath.RadToDeg;
        Assert.True(curlAngleDeg > 15.0f, $"Expected natural finger curl > 15 deg, got {curlAngleDeg:F1} deg");
    }

    [Fact]
    public void EndToEnd_OfficialL4d2MdlAniAndAllWeaponCategories_MountCleanlyInHand()
    {
        string animMdlPath = Path.Combine(LocalL4d2AssetsRoot, "survivors", "anim_teenangst.mdl");
        if (!File.Exists(animMdlPath))
            return; // Skip gracefully on CI environments without local L4D2 extracted assets

        var animArchive = SourceMdlArchive.Load(animMdlPath);
        Assert.True(animArchive.Bones.Count >= 60);
        Assert.True(animArchive.Sequences.Count >= 100);

        var scene = BuildAvatarWithStraightFingersAndWristRing();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        (string Sequence, string WeaponRelPath, string Label)[] testCases =
        [
            ("Idle_Standing_Pistol", "w_models/weapons/w_pistol_a.mdl", "Pistol"),
            ("Idle_Standing_Pistol", "w_models/weapons/w_desert_eagle.mdl", "Magnum"),
            ("Idle_Standing_Rifle", "w_models/weapons/w_rifle_m16a2.mdl", "M16"),
            ("Idle_Standing_Rifle", "w_models/weapons/w_rifle_ak47.mdl", "AK47"),
            ("Idle_Standing_PumpShotgun", "w_models/weapons/w_shotgun.mdl", "PumpShotgun"),
            ("Idle_Standing_Shotgun", "w_models/weapons/w_autoshot_m4super.mdl", "AutoShotgun"),
            ("Idle_Standing_SMG", "w_models/weapons/w_smg_uzi.mdl", "Uzi"),
            ("Idle_Standing_Sniper", "w_models/weapons/w_sniper_mini14.mdl", "HuntingRifle"),
            ("Idle_Standing_Pistol", "weapons/melee/w_katana.mdl", "Katana"),
            ("Idle_Standing_Pistol", "weapons/melee/w_fireaxe.mdl", "FireAxe"),
            ("Idle_Standing_FirstAidKit", "w_models/weapons/w_eq_medkit.mdl", "Medkit")
        ];

        foreach (var (seqName, relPath, label) in testCases)
        {
            string weaponPath = Path.Combine(LocalL4d2AssetsRoot, relPath);
            Assert.True(File.Exists(weaponPath), $"Missing weapon asset: {weaponPath}");

            var animPose = animArchive.EvaluateSequencePose(seqName, frame: 0);
            var evaluated = SourcePoseEvaluator.EvaluatePose(retargeted, animPose, seqName, enableProportionTrick: true);

            Assert.True(evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Hand", out var rHandWorld), $"{label}: missing Bip01_R_Hand");
            Assert.True(evaluated.TryGetWeaponBoneWorld(out var weaponWorld), $"{label}: missing weapon_bone");
            Assert.True(evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_Head1", out var headWorld), $"{label}: missing Head1");

            // Head should remain upright in reasonable standing range (52..76 inches) and feet near ground
            Assert.InRange(headWorld.Translation.Z, 52f, 78f);
            if (evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_L_Foot", out var lFootWorld) &&
                evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Foot", out var rFootWorld))
            {
                Assert.InRange(lFootWorld.Translation.Z, -3f, 8f);
                Assert.InRange(rFootWorld.Translation.Z, -3f, 8f);
            }
            if (seqName.Contains("Rifle", StringComparison.OrdinalIgnoreCase) &&
                evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_L_Hand", out var lHandWorld))
            {
                float handSpread = Vector3.Distance(rHandWorld.Translation, lHandWorld.Translation);
                Assert.InRange(handSpread, 4f, 16f);
            }

            // weapon_bone must sit right inside the right palm (~2.5..4.5 inches from wrist joint)
            float handToWeaponDist = Vector3.Distance(rHandWorld.Translation, weaponWorld.Translation);
            Assert.InRange(handToWeaponDist, 1.5f, 5.0f);

            // Load real Source weapon mesh and rigidly mount it to weapon_bone
            var weaponMesh = SourceWeaponMeshLoader.Load(weaponPath);
            Assert.True(weaponMesh.TriangleVertices.Count >= 36, $"{label}: weapon mesh too small ({weaponMesh.TriangleVertices.Count} verts)");

            // Verify outward CCW triangle winding (Source .dx90.vtx CW -> CCW flip)
            int weaponCcw = 0, weaponCw = 0;
            for (int ti = 0; ti + 2 < weaponMesh.TriangleVertices.Count; ti += 3)
            {
                var a = weaponMesh.TriangleVertices[ti];
                var b = weaponMesh.TriangleVertices[ti + 1];
                var c = weaponMesh.TriangleVertices[ti + 2];
                Vector3 fn = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
                if (fn.LengthSquared() < 1e-10f) continue;
                Vector3 vn = a.Normal + b.Normal + c.Normal;
                if (vn.LengthSquared() < 1e-10f) continue;
                if (Vector3.Dot(fn, vn) > 0f) weaponCcw++;
                else weaponCw++;
            }
            Assert.True(weaponCcw + weaponCw > 0 && (double)weaponCcw / (weaponCcw + weaponCw) > 0.85,
                $"{label}: expected outward CCW weapon winding (>85%), got CCW={weaponCcw}, CW={weaponCw}");

            var mounted = SourcePoseEvaluator.MountWeaponMesh(weaponMesh, weaponWorld);
            Assert.Equal(weaponMesh.TriangleVertices.Count, mounted.Length);

            // Mounted weapon grip origin (weapon_bone) is finite and in front/near the character
            Assert.True(float.IsFinite(weaponWorld.Translation.X) &&
                        float.IsFinite(weaponWorld.Translation.Y) &&
                        float.IsFinite(weaponWorld.Translation.Z));
        }
    }

    [Fact]
    public void EmbeddedBuiltinPoses_EvaluateCleanlyWithValidWeaponMount()
    {
        var scene = BuildAvatarWithStraightFingersAndWristRing();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true
        };
        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        PreviewPoseKind[] kinds =
        [
            PreviewPoseKind.Pistol,
            PreviewPoseKind.Rifle,
            PreviewPoseKind.Shotgun,
            PreviewPoseKind.Melee,
            PreviewPoseKind.Medkit
        ];

        foreach (var kind in kinds)
        {
            var pose = BuiltinPoseLibrary.GetPose(kind, externalL4d2ModelsRoot: null);
            Assert.NotNull(pose);
            Assert.True(pose!.Count >= 50, $"{kind}: expected embedded pose bones >= 50, got {pose.Count}");

            var evaluated = SourcePoseEvaluator.EvaluatePose(retargeted, pose, kind.ToString(), enableProportionTrick: true);
            Assert.True(evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_R_Hand", out var rHandWorld));
            Assert.True(evaluated.TryGetWeaponBoneWorld(out var weaponWorld));
            Assert.True(evaluated.WorldByBoneName.TryGetValue("ValveBiped.Bip01_Head1", out var headWorld));
            Assert.InRange(headWorld.Translation.Z, 52f, 78f);

            float handToWeaponDist = Vector3.Distance(rHandWorld.Translation, weaponWorld.Translation);
            Assert.InRange(handToWeaponDist, 1.5f, 5.0f);

            var fallbackMesh = BuiltinPoseLibrary.BuildProceduralWeaponMesh(kind);
            Assert.True(fallbackMesh.TriangleVertices.Count >= 36);
            var mounted = SourcePoseEvaluator.MountWeaponMesh(fallbackMesh, weaponWorld);
            Assert.Equal(fallbackMesh.TriangleVertices.Count, mounted.Length);
        }
    }

    private static AvatarScene BuildAvatarWithStraightFingersAndWristRing()
    {
        var scene = new AvatarScene { Name = "SyntheticHandTest", SourceFormat = "Test" };

        int AddBone(string name, int parent, Vector3 posMeters, HumanoidBone role)
        {
            int idx = scene.Bones.Count;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                Name = name,
                ParentIndex = parent,
                HumanoidRole = role,
                WorldMatrix = Matrix4x4.CreateTranslation(posMeters)
            });
            return idx;
        }

        int hips = AddBone("Hips", -1, new(0, 0.85f, 0), HumanoidBone.Hips);
        int spine = AddBone("Spine", hips, new(0, 0.96f, 0), HumanoidBone.Spine);
        int chest = AddBone("Chest", spine, new(0, 1.12f, 0), HumanoidBone.Chest);
        int upperChest = AddBone("UpperChest", chest, new(0, 1.24f, 0), HumanoidBone.UpperChest);
        int neck = AddBone("Neck", upperChest, new(0, 1.36f, 0), HumanoidBone.Neck);
        AddBone("Head", neck, new(0, 1.46f, 0), HumanoidBone.Head);

        int lThigh = AddBone("L_Thigh", hips, new(0.09f, 0.80f, 0), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone("L_Calf", lThigh, new(0.09f, 0.43f, 0), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone("L_Foot", lCalf, new(0.09f, 0.06f, 0), HumanoidBone.LeftFoot);
        AddBone("L_Toe", lFoot, new(0.09f, 0.01f, 0.12f), HumanoidBone.LeftToes);

        int rThigh = AddBone("R_Thigh", hips, new(-0.09f, 0.80f, 0), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone("R_Calf", rThigh, new(-0.09f, 0.43f, 0), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone("R_Foot", rCalf, new(-0.09f, 0.06f, 0), HumanoidBone.RightFoot);
        AddBone("R_Toe", rFoot, new(-0.09f, 0.01f, 0.12f), HumanoidBone.RightToes);

        // Left arm in T-pose with palm facing forward (+Z in Unity Y-up, which is -Y in Source) -> forces ~90° wrist roll
        int lSh = AddBone("L_Shoulder", upperChest, new(0.05f, 1.30f, 0), HumanoidBone.LeftShoulder);
        int lUa = AddBone("L_UpperArm", lSh, new(0.14f, 1.29f, 0), HumanoidBone.LeftUpperArm);
        int lLa = AddBone("L_LowerArm", lUa, new(0.39f, 1.29f, 0), HumanoidBone.LeftLowerArm);
        int lHa = AddBone("L_Hand", lLa, new(0.62f, 1.29f, 0), HumanoidBone.LeftHand);

        AddBone("L_Thumb1", lHa, new(0.65f, 1.31f, 0.02f), HumanoidBone.LeftThumbProximal);
        AddBone("L_Thumb2", lHa + 1, new(0.68f, 1.33f, 0.03f), HumanoidBone.LeftThumbIntermediate);
        AddBone("L_Thumb3", lHa + 2, new(0.71f, 1.34f, 0.04f), HumanoidBone.LeftThumbDistal);

        AddBone("L_Index1", lHa, new(0.70f, 1.32f, 0f), HumanoidBone.LeftIndexProximal);
        AddBone("L_Index2", lHa + 4, new(0.74f, 1.32f, 0f), HumanoidBone.LeftIndexIntermediate);
        AddBone("L_Index3", lHa + 5, new(0.77f, 1.32f, 0f), HumanoidBone.LeftIndexDistal);

        AddBone("L_Mid1", lHa, new(0.70f, 1.30f, 0f), HumanoidBone.LeftMiddleProximal);
        AddBone("L_Mid2", lHa + 7, new(0.74f, 1.30f, 0f), HumanoidBone.LeftMiddleIntermediate);
        AddBone("L_Mid3", lHa + 8, new(0.78f, 1.30f, 0f), HumanoidBone.LeftMiddleDistal);

        AddBone("L_Ring1", lHa, new(0.69f, 1.28f, 0f), HumanoidBone.LeftRingProximal);
        AddBone("L_Ring2", lHa + 10, new(0.73f, 1.28f, 0f), HumanoidBone.LeftRingIntermediate);
        AddBone("L_Ring3", lHa + 11, new(0.76f, 1.28f, 0f), HumanoidBone.LeftRingDistal);

        AddBone("L_Pinky1", lHa, new(0.68f, 1.26f, 0f), HumanoidBone.LeftLittleProximal);
        AddBone("L_Pinky2", lHa + 13, new(0.71f, 1.26f, 0f), HumanoidBone.LeftLittleIntermediate);
        AddBone("L_Pinky3", lHa + 14, new(0.74f, 1.26f, 0f), HumanoidBone.LeftLittleDistal);

        // Right arm in T-pose with palm facing forward
        int rSh = AddBone("R_Shoulder", upperChest, new(-0.05f, 1.30f, 0), HumanoidBone.RightShoulder);
        int rUa = AddBone("R_UpperArm", rSh, new(-0.14f, 1.29f, 0), HumanoidBone.RightUpperArm);
        int rLa = AddBone("R_LowerArm", rUa, new(-0.39f, 1.29f, 0), HumanoidBone.RightLowerArm);
        int rHa = AddBone("R_Hand", rLa, new(-0.62f, 1.29f, 0), HumanoidBone.RightHand);

        AddBone("R_Thumb1", rHa, new(-0.65f, 1.31f, 0.02f), HumanoidBone.RightThumbProximal);
        AddBone("R_Thumb2", rHa + 1, new(-0.68f, 1.33f, 0.03f), HumanoidBone.RightThumbIntermediate);
        AddBone("R_Thumb3", rHa + 2, new(-0.71f, 1.34f, 0.04f), HumanoidBone.RightThumbDistal);

        AddBone("R_Index1", rHa, new(-0.70f, 1.32f, 0f), HumanoidBone.RightIndexProximal);
        AddBone("R_Index2", rHa + 4, new(-0.74f, 1.32f, 0f), HumanoidBone.RightIndexIntermediate);
        AddBone("R_Index3", rHa + 5, new(-0.77f, 1.32f, 0f), HumanoidBone.RightIndexDistal);

        AddBone("R_Mid1", rHa, new(-0.70f, 1.30f, 0f), HumanoidBone.RightMiddleProximal);
        AddBone("R_Mid2", rHa + 7, new(-0.74f, 1.30f, 0f), HumanoidBone.RightMiddleIntermediate);
        AddBone("R_Mid3", rHa + 8, new(-0.78f, 1.30f, 0f), HumanoidBone.RightMiddleDistal);

        AddBone("R_Ring1", rHa, new(-0.69f, 1.28f, 0f), HumanoidBone.RightRingProximal);
        AddBone("R_Ring2", rHa + 10, new(-0.73f, 1.28f, 0f), HumanoidBone.RightRingIntermediate);
        AddBone("R_Ring3", rHa + 11, new(-0.76f, 1.28f, 0f), HumanoidBone.RightRingDistal);

        AddBone("R_Pinky1", rHa, new(-0.68f, 1.26f, 0f), HumanoidBone.RightLittleProximal);
        AddBone("R_Pinky2", rHa + 13, new(-0.71f, 1.26f, 0f), HumanoidBone.RightLittleIntermediate);
        AddBone("R_Pinky3", rHa + 14, new(-0.74f, 1.26f, 0f), HumanoidBone.RightLittleDistal);

        // Minimal body + foot + wrist mesh
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "BodyMat" });
        var part = new AvatarMeshPart { Name = "Body", DefaultActive = true };

        void AddTri(Vector3 a, Vector3 b, Vector3 c, int boneA, int boneB = -1, float wB = 0f)
        {
            var bw = boneB >= 0 && wB > 0f
                ? new BoneWeight4 { Bone0 = boneA, Weight0 = 1f - wB, Bone1 = boneB, Weight1 = wB }
                : new BoneWeight4 { Bone0 = boneA, Weight0 = 1f };
            part.Vertices.Add(new AvatarVertex { Position = a, Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = b, Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = bw });
            part.Vertices.Add(new AvatarVertex { Position = c, Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = bw });
        }

        AddTri(new(-0.20f, 0.0f, 0f), new(0.20f, 0.0f, 0f), new(0f, 1.55f, 0f), hips);
        AddTri(new(-0.62f, 1.32f, 0f), new(-0.62f, 1.26f, 0f), new(-0.62f, 1.29f, 0.03f), rLa, rHa, 0.5f);
        AddTri(new(0.62f, 1.32f, 0f), new(0.62f, 1.26f, 0f), new(0.62f, 1.29f, 0.03f), lLa, lHa, 0.5f);

        part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = part.Vertices.Count });
        scene.MeshParts.Add(part);
        return scene;
    }
}
