using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Quantitative regression test suite verifying all 6 in-game L4D2 fixes against
/// authentic L4D2 survivor anim .mdl/.ani files and v_dual_pistola.mdl.
/// </summary>
public sealed class InGameSixBugRegressionTests
{
    private static string AssetsRoot => ResolveDevL4d2ModelsDir();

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

    // -------------------------------------------------------------------------
    // Fix #1: Official 8-Survivor Skeletons, Louis Pelvis Z, Ulna & Viewmodels
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix1_AllEightSurvivors_OfficialSkeletonsUlnaAndViewmodels_MatchAuthenticMdls()
    {
        bool hasAssets = Directory.Exists(AssetsRoot);

        var louisRef = SurvivorTemplateCatalog.LoadReferenceSkeleton(SurvivorKind.Louis);
        var louisPelvis = louisRef.Single(b => b.Name == "ValveBiped.Bip01_Pelvis");
        Assert.InRange(louisPelvis.LocalPosition.Z, 40.233f, 40.234f);

        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var info = SurvivorTemplateCatalog.Get(kind);
            var refSkel = SurvivorTemplateCatalog.LoadReferenceSkeleton(kind);
            var refByName = refSkel.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

            Assert.True(refByName.ContainsKey("ValveBiped.Bip01_L_Ulna"), $"{kind} missing L_Ulna");
            Assert.True(refByName.ContainsKey("ValveBiped.Bip01_R_Ulna"), $"{kind} missing R_Ulna");

            var vmSkel = SurvivorTemplateCatalog.LoadViewmodelSkeleton(kind);
            var vmByName = vmSkel.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("ValveBiped.ValveBiped", vmSkel[0].Name);
            Assert.InRange(vmSkel[0].LocalRotationEuler.X, 1.570f, 1.5715f);
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_L_Forearm_driven"), $"{kind} VM missing L_Forearm_driven");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_R_Forearm_driven"), $"{kind} VM missing R_Forearm_driven");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_L_Driven_ulna"), $"{kind} VM missing L_Driven_ulna");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_R_Driven_ulna"), $"{kind} VM missing R_Driven_ulna");

            if (hasAssets)
            {
                string animPath = Path.Combine(AssetsRoot, "survivors", $"anim_{info.AnimSet}.mdl");
                Assert.True(File.Exists(animPath), $"Missing {animPath}");
                var animMdl = SourceMdlArchive.Load(animPath);

                foreach (var ab in animMdl.Bones)
                {
                    Assert.True(refByName.TryGetValue(ab.Name, out var rb), $"{kind} ref missing {ab.Name}");
                    Assert.True(Vector3.Distance(rb!.LocalPosition, ab.LocalPosition) < 1e-3f,
                        $"{kind} ref {ab.Name} pos mismatch: {rb.LocalPosition} vs {ab.LocalPosition}");
                    Assert.True(Vector3.Distance(rb.LocalRotationEuler, ab.LocalEuler) < 1e-3f,
                        $"{kind} ref {ab.Name} euler mismatch: {rb.LocalRotationEuler} vs {ab.LocalEuler}");
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Fix #2: No-UpperChest Short-Waist Avatar (Plum-like) Waist Subdivision + Real LBS
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix2_NoUpperChestShortWaistAvatar_SmoothSpineWeightsAndZeroCollapsedWaistUnderRealLbs()
    {
        var scene = BuildShortWaistNoUpperChestAvatar();
        var pipeline = new AvatarRetargetPipeline();

        // 1. Verify BOTH Process and BuildCompiledContext+RetargetPart across all 8 survivors
        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var options = new ConvertOptions
            {
                TargetSurvivor = kind,
                MatchReferenceHeight = true,
                EnableProportionTrick = true,
                GenerateFirstPersonArms = false
            };

            var model = pipeline.Process(scene, options);
            var compiledCtx = pipeline.BuildCompiledContext(scene, options);
            var retargetedPart = pipeline.RetargetPart(scene, scene.MeshParts[0], compiledCtx, PartExportMode.AlwaysVisible);

            var propByName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            int spineId = propByName["ValveBiped.Bip01_Spine"].Id;
            int spine1Id = propByName["ValveBiped.Bip01_Spine1"].Id;
            int spine2Id = propByName["ValveBiped.Bip01_Spine2"].Id;
            int spine4Id = propByName["ValveBiped.Bip01_Spine4"].Id;

            Assert.False(compiledCtx.HasUpperChest);
            Assert.Equal(spine1Id, compiledCtx.Spine1Id);
            Assert.Equal(spine2Id, compiledCtx.Spine2Id);
            Assert.Equal(spine4Id, compiledCtx.Spine4Id);

            // Spine1, Spine2, Spine4 must ALL have positive vertex weights on BOTH Process and RetargetPart
            foreach (var (label, part) in new[] { ("Process", model.MeshParts[0]), ("RetargetPart", retargetedPart) })
            {
                float wSpine = SumBoneWeightAcrossPart(part, spineId);
                float wSpine1 = SumBoneWeightAcrossPart(part, spine1Id);
                float wSpine2 = SumBoneWeightAcrossPart(part, spine2Id);
                float wSpine4 = SumBoneWeightAcrossPart(part, spine4Id);

                Assert.True(wSpine > 0.5f, $"{kind}/{label}: Spine weight too low ({wSpine:F3})");
                Assert.True(wSpine1 > 0.5f, $"{kind}/{label}: Spine1 unweighted ({wSpine1:F3})");
                Assert.True(wSpine2 > 0.5f, $"{kind}/{label}: Spine2 unweighted ({wSpine2:F3})");
                Assert.True(wSpine4 > 0.5f, $"{kind}/{label}: Spine4 unweighted ({wSpine4:F3})");
            }
        }

        // 2. Evaluate real L4D2 survivor anim frames under Source Linear Blend Skinning (LBS)
        if (!Directory.Exists(AssetsRoot)) return;

        (SurvivorKind Kind, string AnimSet)[] realAnimCases =
        [
            (SurvivorKind.Coach, "coach"),
            (SurvivorKind.Francis, "biker"),
            (SurvivorKind.Nick, "gambler"),
            (SurvivorKind.Rochelle, "producer"),
            (SurvivorKind.Zoey, "teenangst")
        ];

        string[] seqCandidates = ["Idle_Standing_Rifle", "Idle_Standing_Pistol", "Idle_Crouching_Rifle"];

        var allFailures = new List<string>();
        foreach (var (kind, animSet) in realAnimCases)
        {
            string mdlPath = Path.Combine(AssetsRoot, "survivors", $"anim_{animSet}.mdl");
            string aniPath = Path.Combine(AssetsRoot, "survivors", $"anim_{animSet}.ani");
            Assert.True(File.Exists(mdlPath), $"Missing {mdlPath}");

            var archive = SourceMdlArchive.Load(mdlPath, File.Exists(aniPath) ? aniPath : null);
            var model = pipeline.Process(scene, new ConvertOptions
            {
                TargetSurvivor = kind,
                MatchReferenceHeight = true,
                EnableProportionTrick = true,
                GenerateFirstPersonArms = false
            });

            var torsoPart = model.MeshParts[0];
            var propByName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
            float pelvisRestZ = propByName["ValveBiped.Bip01_Pelvis"].WorldPosition.Z;
            float spine4RestZ = propByName["ValveBiped.Bip01_Spine4"].WorldPosition.Z;

            foreach (string seqName in seqCandidates)
            {
                if (archive.FindSequence(seqName) is null) continue;
                var animPose = archive.EvaluateSequencePose(seqName, frame: 0);
                var evaluated = SourcePoseEvaluator.EvaluatePose(model, animPose, seqName, enableProportionTrick: true);

                // Evaluate every waist triangle via authentic Source LBS (BoneSkinMatrices)
                int waistTriCount = 0;
                int collapsedCount = 0;
                int invertedCount = 0;

                Vector3 posedPelvis = evaluated.WorldByBoneName["ValveBiped.Bip01_Pelvis"].Translation;
                Vector3 posedSpine = evaluated.WorldByBoneName["ValveBiped.Bip01_Spine"].Translation;
                Vector3 posedSpine1 = evaluated.WorldByBoneName["ValveBiped.Bip01_Spine1"].Translation;
                Vector3 posedSpine2 = evaluated.WorldByBoneName["ValveBiped.Bip01_Spine2"].Translation;
                Vector3 posedSpine4 = evaluated.WorldByBoneName["ValveBiped.Bip01_Spine4"].Translation;
                float spineRestZ = propByName["ValveBiped.Bip01_Spine"].WorldPosition.Z;
                float spine1RestZ = propByName["ValveBiped.Bip01_Spine1"].WorldPosition.Z;
                float spine2RestZ = propByName["ValveBiped.Bip01_Spine2"].WorldPosition.Z;
                (float RestZ, Vector3 PosedPos)[] spineChain =
                [
                    (pelvisRestZ, posedPelvis),
                    (spineRestZ, posedSpine),
                    (spine1RestZ, posedSpine1),
                    (spine2RestZ, posedSpine2),
                    (spine4RestZ, posedSpine4)
                ];

                for (int i = 0; i + 2 < torsoPart.Vertices.Count; i += 3)
                {
                    var rv0 = torsoPart.Vertices[i];
                    var rv1 = torsoPart.Vertices[i + 1];
                    var rv2 = torsoPart.Vertices[i + 2];
                    float restCentroidZ = (rv0.Position.Z + rv1.Position.Z + rv2.Position.Z) / 3f;
                    if (restCentroidZ < pelvisRestZ + 0.5f || restCentroidZ > spine4RestZ - 0.5f)
                        continue;

                    waistTriCount++;
                    float restArea = 0.5f * Vector3.Cross(rv1.Position - rv0.Position, rv2.Position - rv0.Position).Length();

                    Vector3 p0 = SkinVertexLbs(rv0, evaluated.BoneSkinMatrices);
                    Vector3 p1 = SkinVertexLbs(rv1, evaluated.BoneSkinMatrices);
                    Vector3 p2 = SkinVertexLbs(rv2, evaluated.BoneSkinMatrices);

                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    float posedArea = 0.5f * cross.Length();

                    // Check triangle has not collapsed (< 15% rest area) or inverted inward toward posed spine polyline
                    Vector3 centroid = (p0 + p1 + p2) / 3f;
                    Vector3 axisPt = EvaluateSpinePolyline(spineChain, restCentroidZ);
                    Vector3 outward = centroid - axisPt;

                    if (posedArea < restArea * 0.15f) collapsedCount++;
                    if (Vector3.Dot(cross, outward) <= 0f) invertedCount++;
                }

                Assert.True(waistTriCount >= 24, $"{kind}/{seqName}: expected waist triangles, got {waistTriCount}");
                if (collapsedCount > 0 || invertedCount > 0)
                    allFailures.Add($"{kind}/{seqName}: collapsed={collapsedCount}, inverted={invertedCount}");
            }
        }
        Assert.True(allFailures.Count == 0, string.Join(" | ", allFailures));
    }

    // -------------------------------------------------------------------------
    // Fix #3: Skirt Multi-Branch Hub Rigid, Outward IsSkirtBone, Strong Thigh Weight
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix3_PleatedSkirtHubAndThighEnvelope_RigidHubOutwardJiggleAndStrongNormalizedThighWeights()
    {
        var scene = BuildAvatarWithPleatedSkirtHub();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            EnableJiggleBones = true,
            SkirtThighBlend = true,
            JiggleConeAngleDeg = 28f,
            GenerateFirstPersonArms = false
        };

        var pipeline = new AvatarRetargetPipeline();
        var model = pipeline.Process(scene, options);
        var byName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // Hub must stay rigid; child strands start at depth 0 & 1 with IsSkirtBone = true and outward +Y
        Assert.True(byName.TryGetValue("CYCRPleated_skirtRoot", out var hubBone));
        Assert.False(hubBone!.IsJiggleBone, "CYCRPleated_skirtRoot container hub must NOT be a jigglebone.");
        Assert.False(hubBone.IsSkirtBone, "Rigid container hub must NOT emit skirt jigglebone.");

        Vector3 pelvisPos = byName["ValveBiped.Bip01_Pelvis"].WorldPosition;
        string[] strandDepth0Names = ["Strand_F_0", "Strand_B_0", "Strand_L_0", "Strand_R_0"];
        foreach (string sName in strandDepth0Names)
        {
            Assert.True(byName.TryGetValue(sName, out var sb), $"Missing {sName}");
            Assert.True(sb!.IsJiggleBone, $"{sName} should start at spring depth 0 and be a jigglebone.");
            Assert.True(sb.IsSkirtBone, $"{sName} must be marked IsSkirtBone = true.");

            // Verify local +Y points radially outward from (0, pelvisPos.Y)
            Vector3 localYWorld = new(sb.WorldMatrix.M21, sb.WorldMatrix.M22, sb.WorldMatrix.M23);
            Vector3 radialOut = Vector3.Normalize(new Vector3(sb.WorldPosition.X, sb.WorldPosition.Y - pelvisPos.Y, 0f));
            Assert.True(Vector3.Dot(localYWorld, radialOut) > 0.70f,
                $"{sName} local +Y {localYWorld} does not align radially outward {radialOut}");
        }

        // Verify QcGenerator emits smooth symmetric angle_constraint for skirt strands and excludes hub
        var manifest = new SmdExportManifest { ReferenceSmd = "ref.smd", ProportionsSmd = "prop.smd", PhysicsSmd = "phys.smd" };
        manifest.AlwaysVisibleChunks.Add("body.smd");
        var (qcText, _) = QcGenerator.BuildSurvivorQcText(model, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");
        Assert.DoesNotContain("$JiggleBone \"CYCRPleated_skirtRoot\"", qcText);
        Assert.Contains("$JiggleBone \"Strand_F_0\"", qcText);
        Assert.Contains("angle_constraint 22.0", qcText);
        Assert.DoesNotContain("pitch_constraint 0 ", qcText);

        // Verify skirt vertices preserve authentic bone weights on BOTH Process and RetargetPart
        // without corrupting custom skirt bones onto Thigh (v0.10.0)
        var ctx = pipeline.BuildCompiledContext(scene, options);
        var skirtSourcePart = scene.MeshParts.Single(p => p.Name == "Pleated_Skirt");
        var skirtProcess = model.MeshParts.Single(p => p.Name == "Pleated_Skirt");
        var skirtCached = pipeline.RetargetPart(scene, skirtSourcePart, ctx, PartExportMode.AlwaysVisible);

        Assert.Equal(skirtProcess.Vertices.Count, skirtCached.Vertices.Count);
        for (int i = 0; i < skirtProcess.Vertices.Count; i++)
        {
            float sum = skirtProcess.Vertices[i].Weight0 + skirtProcess.Vertices[i].Weight1 + skirtProcess.Vertices[i].Weight2;
            Assert.InRange(sum, 0.99f, 1.01f);
            Assert.Equal(skirtProcess.Vertices[i].Bone0, skirtCached.Vertices[i].Bone0);
        }
    }

    // -------------------------------------------------------------------------
    // Fix #4: Third-Person Forearm / Cuff _Ulna Twist Split
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix4_ThirdPersonForearmAndTwistBone_TransfersDistalWeightToUlna()
    {
        var scene = BuildAvatarWithArmsGloveAndTwistBone();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Nick,
            GenerateFirstPersonArms = false
        };

        var pipeline = new AvatarRetargetPipeline();
        var model = pipeline.Process(scene, options);
        var ctx = pipeline.BuildCompiledContext(scene, options);
        var retargetedSkin = pipeline.RetargetPart(scene, scene.MeshParts[0], ctx, PartExportMode.AlwaysVisible);

        var propByName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        int lUlnaId = propByName["ValveBiped.Bip01_L_Ulna"].Id;
        int rUlnaId = propByName["ValveBiped.Bip01_R_Ulna"].Id;

        // Twist helper bone should be mapped straight to L_Ulna (not kept as redundant aux bone)
        Assert.DoesNotContain(model.ProportionSkeleton, b => b.Name.Contains("Forearm_Twist", StringComparison.OrdinalIgnoreCase));

        foreach (var (label, part) in new[] { ("Process", model.MeshParts[0]), ("RetargetPart", retargetedSkin) })
        {
            float lUlnaTotal = SumBoneWeightAcrossPart(part, lUlnaId);
            float rUlnaTotal = SumBoneWeightAcrossPart(part, rUlnaId);
            Assert.True(lUlnaTotal > 1.0f, $"{label}: L_Ulna weight too low ({lUlnaTotal:F3})");
            Assert.True(rUlnaTotal > 1.0f, $"{label}: R_Ulna weight too low ({rUlnaTotal:F3})");
        }
    }

    // -------------------------------------------------------------------------
    // Fix #5: First-Person v_arms Dual-Pistol LBS + Glove Inner-Skin Occlusion Culling
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix5_ViewmodelArms_DualPistolLbsAndGloveCulling_PreservesWristVolumeAndExposedFingertips()
    {
        // Build two identical arm+hand+finger avatars: one WITH opaque fingerless glove, one BARE-HAND control
        var glovedScene = BuildAvatarWithArmsGloveAndTwistBone(includeFingerlessGlove: true, includeStraySkirtTri: true);
        var bareScene = BuildAvatarWithArmsGloveAndTwistBone(includeFingerlessGlove: false, includeStraySkirtTri: false);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            GenerateFirstPersonArms = true,
            FirstPersonArmPartOverrides = { ["Glove_Leather"] = true }
        };

        var pipeline = new AvatarRetargetPipeline();
        var glovedModel = pipeline.Process(glovedScene, options);
        var bareModel = pipeline.Process(bareScene, options);

        Assert.NotNull(glovedModel.ViewmodelArmsMesh);
        Assert.NotNull(bareModel.ViewmodelArmsMesh);

        var vmArms = glovedModel.ViewmodelArmsMesh!;
        var bareVmArms = bareModel.ViewmodelArmsMesh!;
        var vmSkel = glovedModel.ViewmodelSkeleton;
        var vmByName = vmSkel.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1. v0.15.2: Forearm weights stay strictly on ValveBiped.Bip01_{L,R}_Forearm (no _Forearm_driven / _Driven_ulna split)
        int lFaId = vmByName["ValveBiped.Bip01_L_Forearm"].Id;
        int rFaId = vmByName["ValveBiped.Bip01_R_Forearm"].Id;

        Assert.True(SumBoneWeightAcrossPart(vmArms, lFaId) > 0.5f, "v_arms L_Forearm must carry weight.");
        Assert.True(SumBoneWeightAcrossPart(vmArms, rFaId) > 0.5f, "v_arms R_Forearm must carry weight.");
        if (vmByName.TryGetValue("ValveBiped.Bip01_L_Forearm_driven", out var lFd))
            Assert.Equal(0f, SumBoneWeightAcrossPart(vmArms, lFd.Id));
        if (vmByName.TryGetValue("ValveBiped.Bip01_L_Driven_ulna", out var lDu))
            Assert.Equal(0f, SumBoneWeightAcrossPart(vmArms, lDu.Id));
        if (vmByName.TryGetValue("ValveBiped.Bip01_R_Forearm_driven", out var rFd))
            Assert.Equal(0f, SumBoneWeightAcrossPart(vmArms, rFd.Id));
        if (vmByName.TryGetValue("ValveBiped.Bip01_R_Driven_ulna", out var rDu))
            Assert.Equal(0f, SumBoneWeightAcrossPart(vmArms, rDu.Id));

        // 2. Covered inner palm skin triangles must be culled, while exposed fingertip skin triangles stay intact!
        int glovedSkinVerts = vmArms.SubMeshes.Where(sm => sm.MaterialIndex == 0).Sum(sm => sm.VertexCount);
        int bareSkinVerts = bareVmArms.SubMeshes.Where(sm => sm.MaterialIndex == 0).Sum(sm => sm.VertexCount);
        int gloveVerts = vmArms.SubMeshes.Where(sm => sm.MaterialIndex == 1).Sum(sm => sm.VertexCount);

        Assert.True(gloveVerts > 0, "Glove outer triangles must be present in v_arms.");
        Assert.True(glovedSkinVerts < bareSkinVerts,
            $"Expected covered palm skin triangles to be culled ({glovedSkinVerts} vs bare {bareSkinVerts}).");

        // Verify exposed distal fingertip skin vertices (weighted to Finger*2) are 100% preserved!
        int lTipId = vmByName["ValveBiped.Bip01_L_Finger22"].Id;
        int rTipId = vmByName["ValveBiped.Bip01_R_Finger22"].Id;
        int glovedTipVerts = CountSkinVerticesWeightedTo(vmArms, materialIndex: 0, lTipId, rTipId);
        int bareTipVerts = CountSkinVerticesWeightedTo(bareVmArms, materialIndex: 0, lTipId, rTipId);
        Assert.True(bareTipVerts >= 12, $"Control bare hand should have fingertip skin verts, got {bareTipVerts}");
        Assert.Equal(bareTipVerts, glovedTipVerts);

        // 3. Evaluate against authentic v_dual_pistola.mdl $bonemerge LBS: wrist cross-section must NOT collapse!
        string dualPistolPath = Path.Combine(AssetsRoot, "v_models", "v_dual_pistola.mdl");
        if (!File.Exists(dualPistolPath)) return;

        var dualPistolMdl = SourceMdlArchive.Load(dualPistolPath);
        Assert.True(dualPistolMdl.Sequences.Count > 0);

        // Pick an active gripping/idle/shoot sequence from v_dual_pistola.mdl
        var seq = dualPistolMdl.FindSequence("idle")
               ?? dualPistolMdl.FindSequence("shoot")
               ?? dualPistolMdl.Sequences[0];
        var vmAnimPose = dualPistolMdl.EvaluateSequencePose(seq.Label, frame: 0);

        // Compute Source $bonemerge LBS skin matrices for v_arms skeleton
        var vmBindWorld = new Matrix4x4[vmSkel.Count];
        var vmPosedWorld = new Matrix4x4[vmSkel.Count];
        var vmSkinLbs = new Matrix4x4[vmSkel.Count];
        for (int i = 0; i < vmSkel.Count; i++)
        {
            var b = vmSkel[i];
            vmBindWorld[i] = b.WorldMatrix;

            Matrix4x4 localMat;
            if (vmAnimPose.TryGetValue(b.Name, out var ap))
            {
                localMat = Matrix4x4.CreateFromQuaternion(ap.LocalRotation);
                localMat.M41 = ap.LocalPosition.X;
                localMat.M42 = ap.LocalPosition.Y;
                localMat.M43 = ap.LocalPosition.Z;
                localMat.M44 = 1f;
            }
            else
            {
                localMat = b.LocalMatrix;
            }

            vmPosedWorld[i] = (b.ParentId >= 0 && b.ParentId < i)
                ? localMat * vmPosedWorld[b.ParentId]
                : localMat;

            Matrix4x4.Invert(vmBindWorld[i], out var invBind);
            vmSkinLbs[i] = invBind * vmPosedWorld[i];
        }

        // Measure left wrist ring cross-section radius before and after v_dual_pistola LBS
        int lHandId = vmByName["ValveBiped.Bip01_L_Hand"].Id;
        var wristVerts = vmArms.Vertices
            .Where(v => GetBoneWeight(v, lFaId) > 0.15f && GetBoneWeight(v, lHandId) > 0.15f)
            .ToList();
        Assert.True(wristVerts.Count >= 6, $"Expected blended wrist ring vertices on Forearm+Hand, got {wristVerts.Count}");

        float restAvgRadius = ComputeRingAverageRadius(wristVerts.Select(v => v.Position).ToList());
        float posedAvgRadius = ComputeRingAverageRadius(wristVerts.Select(v => SkinVertexLbs(v, vmSkinLbs)).ToList());

        Assert.True(restAvgRadius > 0.4f, $"Unexpected tiny rest wrist radius {restAvgRadius:F3}");
        Assert.True(posedAvgRadius >= restAvgRadius * 0.72f,
            $"v_dual_pistola LBS collapsed wrist cross-section: rest={restAvgRadius:F3}\", posed={posedAvgRadius:F3}\"");
    }

    // -------------------------------------------------------------------------
    // Fix #6: Clean VertexLitGeneric VMT & BGR888 Anti-Overexposure Lightwarp VTF
    // -------------------------------------------------------------------------
    [Fact]
    public void Fix6_VmtAndLightwarpVtf_CleanVertexLitGenericBgr888FlagsAndRgbCeiling58()
    {
        uint expectedFlags = (uint)(VtfFlags.ClampS | VtfFlags.ClampT | VtfFlags.NoMip | VtfFlags.NoLod);

        foreach (var (name, vtf) in new[]
        {
            ("Anime", VtfWriter.CreateAnimeLightwarpVtf()),
            ("Flat", VtfWriter.CreateFlatLightwarpVtf())
        })
        {
            Assert.Equal(80 + 256 * 3, vtf.Length);
            Assert.Equal((int)VtfImageFormat.Bgr888, BitConverter.ToInt32(vtf, 52));
            Assert.Equal(expectedFlags, BitConverter.ToUInt32(vtf, 20));
            for (int x = 0; x < 256; x++)
            {
                int off = 80 + x * 3;
                byte lo = name == "Anime" ? (byte)56 : (byte)90;
                byte hi = name == "Anime" ? (byte)66 : (byte)128;
                Assert.InRange(vtf[off + 0], lo, hi);
                Assert.InRange(vtf[off + 1], lo, hi);
                Assert.InRange(vtf[off + 2], lo, hi);
            }
        }

        string vmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/plum",
            "body_diffuse",
            enableAlphaTest: false,
            enableAnimeLightwarp: true);

        Assert.Contains("\"VertexLitGeneric\"", vmt);
        Assert.Contains("\"$color2\" \"[0.94 0.94 0.94]\"", vmt);
        Assert.Contains("\"$lightwarptexture\"", vmt);
        Assert.Contains("\"$bumpmap\" \"models/survivors/manikin/plum/flat_normal\"", vmt);
        Assert.Contains("\"$phong\" \"1\"", vmt);
        Assert.Contains("\"$phongboost\" \"0.005\"", vmt);

        string translucentVmt = VmtGenerator.GenerateAnimeCharacterVmt(
            "models/survivors/manikin/plum",
            "eyeshadow_overlay",
            enableAlphaTest: false,
            enableAnimeLightwarp: true,
            forceTranslucent: true);
        Assert.Contains("\"$translucent\" \"1\"", translucentVmt);
        Assert.DoesNotContain("$bumpmap", translucentVmt);
        Assert.DoesNotContain("$phong", translucentVmt);
    }

    // -------------------------------------------------------------------------
    // Pure-Geometry Regression #1: Combined Mesh + Single Atlas + Zero Keywords
    // -------------------------------------------------------------------------
    [Fact]
    public void PureGeo1_CombinedMeshSingleAtlasZeroKeywords_GloveCullingKeepsOuterAndFingertipsAndCullsInnerPalm()
    {
        var pipeline = new AvatarRetargetPipeline();
        var combinedGloved = BuildZeroKeywordCombinedAtlasGlovedAvatar(includeGloveShell: true, out int expectedOuterGloveVerts);
        var bareControl = BuildZeroKeywordCombinedAtlasGlovedAvatar(includeGloveShell: false, out _);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            GenerateFirstPersonArms = true
        };

        var glovedModel = pipeline.Process(combinedGloved, options);
        var bareModel = pipeline.Process(bareControl, options);

        Assert.NotNull(glovedModel.ViewmodelArmsMesh);
        Assert.NotNull(bareModel.ViewmodelArmsMesh);

        var vmArms = glovedModel.ViewmodelArmsMesh!;
        var bareArms = bareModel.ViewmodelArmsMesh!;
        var vmByName = glovedModel.ViewmodelSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // Single atlas material (Index 0, "Mat_JP_01"): Uv.X < 0.5 marks inner skin shell, Uv.X >= 0.5 marks outer glove shell
        int actualOuterGloveVerts = vmArms.Vertices.Count(v => v.Uv.X >= 0.5f);
        int glovedInnerSkinVerts = vmArms.Vertices.Count(v => v.Uv.X < 0.5f);
        int bareInnerSkinVerts = bareArms.Vertices.Count(v => v.Uv.X < 0.5f);

        // 1) Outer glove shell must have ZERO vertices mistakenly culled
        Assert.Equal(expectedOuterGloveVerts, actualOuterGloveVerts);

        // 2) Inner palm skin covered by the outer glove shell must be culled cleanly
        Assert.True(glovedInnerSkinVerts < bareInnerSkinVerts,
            $"Expected inner palm skin under combined-mesh glove to be culled ({glovedInnerSkinVerts} vs bare {bareInnerSkinVerts}).");

        // 3) Exposed fingerless fingertips (Finger22) must be 100% preserved
        int lTipId = vmByName["ValveBiped.Bip01_L_Finger22"].Id;
        int rTipId = vmByName["ValveBiped.Bip01_R_Finger22"].Id;
        int glovedTipVerts = vmArms.Vertices.Count(v => v.Uv.X < 0.5f && (GetBoneWeight(v, lTipId) >= 0.4f || GetBoneWeight(v, rTipId) >= 0.4f));
        int bareTipVerts = bareArms.Vertices.Count(v => v.Uv.X < 0.5f && (GetBoneWeight(v, lTipId) >= 0.4f || GetBoneWeight(v, rTipId) >= 0.4f));
        Assert.True(bareTipVerts >= 12, $"Bare control should retain fingertip verts, got {bareTipVerts}");
        Assert.Equal(bareTipVerts, glovedTipVerts);
    }

    // -------------------------------------------------------------------------
    // Pure-Geometry Regression #2: Opaque Bone Names (Bone_00..Bone_12)
    // -------------------------------------------------------------------------
    [Fact]
    public void PureGeo2_OpaqueBoneNames_RigidHubSkirtCageAndCollinearForearmUlna()
    {
        var scene = BuildZeroKeywordBoneTopologyAvatar();
        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true,
            SkirtThighBlend = true,
            JiggleConeAngleDeg = 18f,
            GenerateFirstPersonArms = false
        };

        var model = pipeline.Process(scene, options);
        var propByName = model.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        // 1) Multi-branch hub Bone_00 (out-degree = 4) must stay rigid (not jiggle, not skirt)
        Assert.True(propByName.TryGetValue("Bone_00", out var hubBone), "Expected Bone_00 hub in proportion skeleton.");
        Assert.False(hubBone!.IsJiggleBone, "Multi-branch hub Bone_00 must NOT get $JiggleBone.");
        Assert.False(hubBone.IsSkirtBone, "Multi-branch hub Bone_00 must NOT be marked IsSkirtBone.");

        // 2) Surrounding downward skirt cage chains Bone_01..Bone_08 must be detected purely geometrically as IsSkirtBone
        for (int i = 1; i <= 8; i++)
        {
            string bName = $"Bone_{i:D2}";
            Assert.True(propByName.TryGetValue(bName, out var sb), $"Missing skirt cage bone {bName}");
            Assert.True(sb!.IsJiggleBone, $"{bName} must be an active jigglebone.");
            Assert.True(sb.IsSkirtBone, $"{bName} must be geometrically classified as IsSkirtBone without English keywords.");
        }

        // 3) Single rear-extending horizontal tail chain Bone_09 / Bone_10 must NOT be misclassified as skirt
        Assert.True(propByName.TryGetValue("Bone_09", out var tail0), "Missing rear chain Bone_09");
        Assert.False(tail0!.IsSkirtBone, "Single rear horizontal chain Bone_09 must NOT be misclassified as skirt.");

        // 4) Skirt vertices on opaque mesh "Mesh_0" (weighted to custom Bone_01..Bone_08) preserve their custom skirt bone weights
        // without being stolen onto Thigh (v0.10.0)
        var skirtBoneIds = Enumerable.Range(1, 8).Select(i => propByName[$"Bone_{i:D2}"].Id).ToHashSet();
        float pelvisZ = propByName["ValveBiped.Bip01_Pelvis"].WorldPosition.Z;
        var meshPart = model.MeshParts.Single(p => p.Name == "Mesh_0");
        var skirtBandVerts = meshPart.Vertices
            .Where(v => v.Position.Z < pelvisZ - 1.5f && v.Position.Z > pelvisZ - 10.0f &&
                        skirtBoneIds.Any(sid => GetBoneWeight(v, sid) > 0.05f))
            .ToList();
        Assert.True(skirtBandVerts.Count >= 24, $"Expected skirt band vertices, got {skirtBandVerts.Count}");
        float avgSkirtW = skirtBandVerts.Average(v => skirtBoneIds.Sum(sid => GetBoneWeight(v, sid)));
        Assert.True(avgSkirtW >= 0.75f, $"Expected pure-geometry skirt vertices to preserve custom skirt bone weights (>=0.75), got {avgSkirtW:F3}");

        // 5) Collinear forearm helper bones Bone_11 / Bone_12 must map directly to L_Ulna / R_Ulna
        Assert.False(propByName.ContainsKey("Bone_11"), "Collinear left forearm helper Bone_11 should map directly to L_Ulna.");
        Assert.False(propByName.ContainsKey("Bone_12"), "Collinear right forearm helper Bone_12 should map directly to R_Ulna.");

        int lUlnaId = propByName["ValveBiped.Bip01_L_Ulna"].Id;
        int rUlnaId = propByName["ValveBiped.Bip01_R_Ulna"].Id;
        float lUlnaTotal = SumBoneWeightAcrossPart(meshPart, lUlnaId);
        float rUlnaTotal = SumBoneWeightAcrossPart(meshPart, rUlnaId);
        Assert.True(lUlnaTotal > 1.0f, $"Expected L_Ulna weight > 1.0 from collinear Bone_11, got {lUlnaTotal:F3}");
        Assert.True(rUlnaTotal > 1.0f, $"Expected R_Ulna weight > 1.0 from collinear Bone_12, got {rUlnaTotal:F3}");
    }

    private static AvatarScene BuildZeroKeywordCombinedAtlasGlovedAvatar(
        bool includeGloveShell,
        out int expectedOuterGloveVerts)
    {
        var baseScene = BuildAvatarWithArmsGloveAndTwistBone(includeFingerlessGlove: includeGloveShell, includeStraySkirtTri: false);

        // Replace all material & mesh names with opaque Japanese/neutral names and merge EVERYTHING
        // (body skin + outer glove) into ONE AvatarMeshPart ("Mesh_0") and ONE AvatarSubMesh ("Mat_JP_01")!
        baseScene.Name = "Avatar_JP_Combined";
        baseScene.Materials.Clear();
        baseScene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "Mat_JP_01",
            AlphaMode = MaterialAlphaMode.Opaque,
            BaseColor = Vector4.One
        });

        var combined = new AvatarMeshPart { Name = "Mesh_0", DefaultActive = true };
        var skinSrc = baseScene.MeshParts[0];
        foreach (var v in skinSrc.Vertices)
        {
            combined.Vertices.Add(new AvatarVertex
            {
                Position = v.Position,
                Normal = v.Normal,
                Uv = new Vector2(0.25f, v.Uv.Y), // Tag inner shell for test assertion only (pipeline ignores UV)
                Weights = v.Weights
            });
        }

        expectedOuterGloveVerts = 0;
        if (includeGloveShell && baseScene.MeshParts.Count > 1)
        {
            var gloveSrc = baseScene.MeshParts[1];
            expectedOuterGloveVerts = gloveSrc.Vertices.Count;
            foreach (var v in gloveSrc.Vertices)
            {
                combined.Vertices.Add(new AvatarVertex
                {
                    Position = v.Position,
                    Normal = v.Normal,
                    Uv = new Vector2(0.75f, v.Uv.Y), // Tag outer glove shell for test assertion only
                    Weights = v.Weights
                });
            }
        }

        combined.SubMeshes.Add(new AvatarSubMesh
        {
            MaterialIndex = 0,
            StartVertex = 0,
            VertexCount = combined.Vertices.Count
        });

        baseScene.MeshParts.Clear();
        baseScene.MeshParts.Add(combined);
        return baseScene;
    }

    private static AvatarScene BuildZeroKeywordBoneTopologyAvatar()
    {
        var scene = BuildAvatarWithArmsGloveAndTwistBone(includeFingerlessGlove: false, includeStraySkirtTri: false);
        scene.Name = "Avatar_OpaqueBones";

        // Strip all material & part names
        scene.Materials.Clear();
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Mat_JP_01", AlphaMode = MaterialAlphaMode.Opaque });
        scene.MeshParts[0].Name = "Mesh_0";

        // Rename forearm twist helper bones to opaque names Bone_11 / Bone_12
        var lTwist = scene.Bones.Single(b => b.Name == "Forearm_Twist_L");
        var rTwist = scene.Bones.Single(b => b.Name == "Forearm_Twist_R");
        lTwist.Name = "Bone_11";
        rTwist.Name = "Bone_12";

        // Add opaque multi-branch hub Bone_00 + 4 surrounding downward skirt chains Bone_01..Bone_08
        int hips = scene.Bones.Single(b => b.HumanoidRole == HumanoidBone.Hips).Index;
        int hub = AddBone(scene, "Bone_00", hips, new(0f, 0.89f, 0f), isSpring: true);

        (float X, float Z)[] dirs =
        [
            (0f, 0.12f),
            (0f, -0.12f),
            (0.12f, 0f),
            (-0.12f, 0f)
        ];

        var strandBones = new List<int>();
        int nextBoneNum = 1;
        foreach (var (dx, dz) in dirs)
        {
            int s0 = AddBone(scene, $"Bone_{nextBoneNum++:D2}", hub, new(dx, 0.85f, dz), isSpring: true);
            int s1 = AddBone(scene, $"Bone_{nextBoneNum++:D2}", s0, new(dx * 1.15f, 0.72f, dz * 1.15f), isSpring: true);
            strandBones.Add(s0);
            strandBones.Add(s1);
        }

        // Add a single rear-extending horizontal tail chain Bone_09 -> Bone_10 (must NOT be classified as skirt)
        int tail0 = AddBone(scene, "Bone_09", hips, new(0f, 0.88f, -0.14f), isSpring: true);
        int tail1 = AddBone(scene, "Bone_10", tail0, new(0f, 0.87f, -0.32f), isSpring: true);

        // Append skirt cylinder + hub + tail triangles directly into the single opaque mesh "Mesh_0"
        var mesh = scene.MeshParts[0];
        const int segs = 12;
        float[] ringYs = [0.87f, 0.80f, 0.73f, 0.66f];
        const float r = 0.12f;

        for (int ri = 0; ri < ringYs.Length - 1; ri++)
        {
            for (int s = 0; s < segs; s++)
            {
                int sn = (s + 1) % segs;
                int boneA = strandBones[(s % 4) * 2 + Math.Min(ri, 1)];
                int boneB = strandBones[(sn % 4) * 2 + Math.Min(ri, 1)];
                float a0 = s * (2f * MathF.PI / segs);
                float a1 = sn * (2f * MathF.PI / segs);

                AvatarVertex V(float a, float y, int b) => new()
                {
                    Position = new(MathF.Cos(a) * r, y, MathF.Sin(a) * r),
                    Normal = Vector3.Normalize(new(MathF.Cos(a), 0f, MathF.Sin(a))),
                    Weights = new BoneWeight4 { Bone0 = b, Weight0 = 1f }
                };

                var v00 = V(a0, ringYs[ri], boneA);
                var v10 = V(a1, ringYs[ri], boneB);
                var v01 = V(a0, ringYs[ri + 1], boneA);
                var v11 = V(a1, ringYs[ri + 1], boneB);
                mesh.Vertices.Add(v00); mesh.Vertices.Add(v10); mesh.Vertices.Add(v11);
                mesh.Vertices.Add(v00); mesh.Vertices.Add(v11); mesh.Vertices.Add(v01);
            }
        }

        void AddWeightedTri(Vector3 p, int bone)
        {
            var w = new BoneWeight4 { Bone0 = bone, Weight0 = 1f };
            mesh.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Weights = w });
            mesh.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.02f, 0f, 0f), Normal = Vector3.UnitZ, Weights = w });
            mesh.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.02f, 0f), Normal = Vector3.UnitZ, Weights = w });
        }
        AddWeightedTri(new(0f, 0.89f, 0.12f), hub);
        AddWeightedTri(new(0f, 0.88f, -0.16f), tail0);
        AddWeightedTri(new(0f, 0.87f, -0.30f), tail1);

        mesh.SubMeshes.Clear();
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        return scene;
    }

    // =========================================================================
    // Helpers & Synthetic Avatar Builders
    // =========================================================================

    private static Vector3 EvaluateSpinePolyline((float RestZ, Vector3 PosedPos)[] chain, float restZ)
    {
        if (restZ <= chain[0].RestZ) return chain[0].PosedPos;
        for (int i = 0; i < chain.Length - 1; i++)
        {
            if (restZ <= chain[i + 1].RestZ)
            {
                float span = MathF.Max(1e-4f, chain[i + 1].RestZ - chain[i].RestZ);
                float t = Math.Clamp((restZ - chain[i].RestZ) / span, 0f, 1f);
                return Vector3.Lerp(chain[i].PosedPos, chain[i + 1].PosedPos, t);
            }
        }
        return chain[^1].PosedPos;
    }

    private static Vector3 SkinVertexLbs(RetargetedVertex v, Matrix4x4[] skinMats)
    {
        Vector3 p = Vector3.Transform(v.Position, skinMats[v.Bone0]) * v.Weight0;
        if (v.LinkCount >= 2 && v.Weight1 > 1e-6f)
            p += Vector3.Transform(v.Position, skinMats[v.Bone1]) * v.Weight1;
        if (v.LinkCount >= 3 && v.Weight2 > 1e-6f)
            p += Vector3.Transform(v.Position, skinMats[v.Bone2]) * v.Weight2;
        return p;
    }

    private static float GetBoneWeight(RetargetedVertex v, int boneId)
    {
        float w = 0f;
        if (v.Bone0 == boneId) w += v.Weight0;
        if (v.LinkCount >= 2 && v.Bone1 == boneId) w += v.Weight1;
        if (v.LinkCount >= 3 && v.Bone2 == boneId) w += v.Weight2;
        return w;
    }

    private static float SumBoneWeightAcrossPart(RetargetedMeshPart part, int boneId)
    {
        float total = 0f;
        foreach (var v in part.Vertices) total += GetBoneWeight(v, boneId);
        return total;
    }

    private static int CountSkinVerticesWeightedTo(RetargetedMeshPart part, int materialIndex, int boneA, int boneB)
    {
        int count = 0;
        foreach (var sm in part.SubMeshes)
        {
            if (sm.MaterialIndex != materialIndex) continue;
            int end = Math.Min(sm.StartVertex + sm.VertexCount, part.Vertices.Count);
            for (int i = sm.StartVertex; i < end; i++)
            {
                var v = part.Vertices[i];
                if (GetBoneWeight(v, boneA) >= 0.4f || GetBoneWeight(v, boneB) >= 0.4f)
                    count++;
            }
        }
        return count;
    }

    private static float ComputeRingAverageRadius(List<Vector3> pts)
    {
        Vector3 center = Vector3.Zero;
        foreach (var p in pts) center += p;
        center /= pts.Count;
        float sum = 0f;
        foreach (var p in pts) sum += Vector3.Distance(p, center);
        return sum / pts.Count;
    }

    private static int AddBone(AvatarScene scene, string name, int parent, Vector3 posMetersYUp, HumanoidBone role = HumanoidBone.None, bool isSpring = false)
    {
        int idx = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            Name = name,
            ParentIndex = parent,
            HumanoidRole = role,
            IsSpringBone = isSpring,
            WorldMatrix = Matrix4x4.CreateTranslation(posMetersYUp)
        });
        return idx;
    }

    private static AvatarScene BuildShortWaistNoUpperChestAvatar()
    {
        // Plum-like short-waist proportions in Y-Up meters:
        // Hips at Y=0.72m, Spine at Y=0.758m (+1.5"), Chest at Y=0.890m (+5.2"), NO UpperChest!
        var scene = new AvatarScene { Name = "SyntheticPlum" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Body_Skin" });

        int hips = AddBone(scene, "Hips", -1, new(0f, 0.720f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new(0f, 0.758f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new(0f, 0.890f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new(0f, 1.030f, 0f), HumanoidBone.Neck);
        int head = AddBone(scene, "Head", neck, new(0f, 1.120f, 0f), HumanoidBone.Head);

        int lThigh = AddBone(scene, "LeftUpperLeg", hips, new(0.08f, 0.68f, 0f), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone(scene, "LeftLowerLeg", lThigh, new(0.08f, 0.36f, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(scene, "LeftFoot", lCalf, new(0.08f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rThigh = AddBone(scene, "RightUpperLeg", hips, new(-0.08f, 0.68f, 0f), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone(scene, "RightLowerLeg", rThigh, new(-0.08f, 0.36f, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "RightFoot", rCalf, new(-0.08f, 0.05f, 0f), HumanoidBone.RightFoot);

        int lSh = AddBone(scene, "LeftShoulder", chest, new(0.05f, 0.99f, 0f), HumanoidBone.LeftShoulder);
        int lUa = AddBone(scene, "LeftUpperArm", lSh, new(0.14f, 0.99f, 0f), HumanoidBone.LeftUpperArm);
        int lFa = AddBone(scene, "LeftLowerArm", lUa, new(0.32f, 0.99f, 0f), HumanoidBone.LeftLowerArm);
        int lHa = AddBone(scene, "LeftHand", lFa, new(0.49f, 0.99f, 0f), HumanoidBone.LeftHand);

        int rSh = AddBone(scene, "RightShoulder", chest, new(-0.05f, 0.99f, 0f), HumanoidBone.RightShoulder);
        int rUa = AddBone(scene, "RightUpperArm", rSh, new(-0.14f, 0.99f, 0f), HumanoidBone.RightUpperArm);
        int rFa = AddBone(scene, "RightLowerArm", rUa, new(-0.32f, 0.99f, 0f), HumanoidBone.RightLowerArm);
        int rHa = AddBone(scene, "RightHand", rFa, new(-0.49f, 0.99f, 0f), HumanoidBone.RightHand);

        // Build clean outward-facing torso cylinder from Y=0.70m to Y=1.02m (10 rings x 12 segments)
        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        const int rings = 10;
        const int segs = 12;
        const float radius = 0.085f;
        float yMin = 0.70f, yMax = 1.02f;

        AvatarVertex MakeTorsoVert(int r, int s)
        {
            float t = r / (float)(rings - 1);
            float y = float.Lerp(yMin, yMax, t);
            float ang = s * (2f * MathF.PI / segs);
            float x = MathF.Cos(ang) * radius;
            float z = MathF.Sin(ang) * radius;
            var pos = new Vector3(x, y, z);
            var nrm = Vector3.Normalize(new Vector3(x, 0f, z));

            BoneWeight4 w;
            if (y <= 0.78f)
            {
                float hFrac = Math.Clamp((0.78f - y) / (0.78f - 0.70f), 0f, 1f) * 0.8f;
                w = new BoneWeight4 { Bone0 = hips, Weight0 = hFrac, Bone1 = spine, Weight1 = 1f - hFrac };
            }
            else if (y <= 0.89f)
            {
                float u = Math.Clamp((y - 0.758f) / (0.890f - 0.758f), 0f, 1f);
                w = new BoneWeight4 { Bone0 = spine, Weight0 = 1f - u, Bone1 = chest, Weight1 = u };
            }
            else
            {
                w = new BoneWeight4 { Bone0 = chest, Weight0 = 1f };
            }

            return new AvatarVertex { Position = pos, Normal = nrm, Uv = new(s / (float)segs, t), Weights = w };
        }

        for (int r = 0; r < rings - 1; r++)
        {
            for (int s = 0; s < segs; s++)
            {
                int sNext = (s + 1) % segs;
                var v00 = MakeTorsoVert(r, s);
                var v10 = MakeTorsoVert(r, sNext);
                var v01 = MakeTorsoVert(r + 1, s);
                var v11 = MakeTorsoVert(r + 1, sNext);
                // Outward winding in RH Y-Up (maps to outward winding in Source Z-Up)
                body.Vertices.Add(v00); body.Vertices.Add(v01); body.Vertices.Add(v11);
                body.Vertices.Add(v00); body.Vertices.Add(v11); body.Vertices.Add(v10);
            }
        }

        // Grounding feet & head anchor triangles so height scale = ~1.5m -> survivor height
        void AddAnchorTri(Vector3 p, int bone)
        {
            var w = new BoneWeight4 { Bone0 = bone, Weight0 = 1f };
            body.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.02f, 0f, 0f), Normal = Vector3.UnitZ, Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.02f, 0f), Normal = Vector3.UnitZ, Weights = w });
        }
        AddAnchorTri(new(0.08f, 0.0f, 0f), lFoot);
        AddAnchorTri(new(-0.08f, 0.0f, 0f), rFoot);
        AddAnchorTri(new(0f, 1.24f, 0f), head);

        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);
        return scene;
    }

    private static AvatarScene BuildAvatarWithPleatedSkirtHub()
    {
        var scene = BuildShortWaistNoUpperChestAvatar();
        int hips = 0;

        int hub = AddBone(scene, "CYCRPleated_skirtRoot", hips, new(0f, 0.71f, 0f), isSpring: true);
        (string Name, float X, float Z)[] dirs =
        [
            ("Strand_F", 0f, 0.11f),
            ("Strand_B", 0f, -0.11f),
            ("Strand_L", 0.11f, 0f),
            ("Strand_R", -0.11f, 0f)
        ];

        var strandBones = new List<int>();
        foreach (var (dName, dx, dz) in dirs)
        {
            int s0 = AddBone(scene, $"{dName}_0", hub, new(dx, 0.68f, dz), isSpring: true);
            int s1 = AddBone(scene, $"{dName}_1", s0, new(dx * 1.15f, 0.56f, dz * 1.15f), isSpring: true);
            int s2 = AddBone(scene, $"{dName}_2", s1, new(dx * 1.30f, 0.44f, dz * 1.30f), isSpring: true);
            strandBones.AddRange([s0, s1, s2]);
        }

        // Tight pleated skirt cylinder around thighs (~2" to 6" below pelvis after scaling)
        var skirt = new AvatarMeshPart { Name = "Pleated_Skirt", DefaultActive = true };
        const int segs = 12;
        float[] ringYs = [0.70f, 0.64f, 0.58f, 0.52f];
        const float r = 0.11f;

        for (int ri = 0; ri < ringYs.Length - 1; ri++)
        {
            for (int s = 0; s < segs; s++)
            {
                int sn = (s + 1) % segs;
                int boneA = strandBones[(s % 4) * 3 + Math.Min(ri, 2)];
                int boneB = strandBones[(sn % 4) * 3 + Math.Min(ri, 2)];
                float a0 = s * (2f * MathF.PI / segs);
                float a1 = sn * (2f * MathF.PI / segs);

                AvatarVertex V(float a, float y, int b) => new()
                {
                    Position = new(MathF.Cos(a) * r, y, MathF.Sin(a) * r),
                    Normal = Vector3.Normalize(new(MathF.Cos(a), 0f, MathF.Sin(a))),
                    Weights = new BoneWeight4 { Bone0 = b, Weight0 = 1f }
                };

                var v00 = V(a0, ringYs[ri], boneA);
                var v10 = V(a1, ringYs[ri], boneB);
                var v01 = V(a0, ringYs[ri + 1], boneA);
                var v11 = V(a1, ringYs[ri + 1], boneB);
                skirt.Vertices.Add(v00); skirt.Vertices.Add(v10); skirt.Vertices.Add(v11);
                skirt.Vertices.Add(v00); skirt.Vertices.Add(v11); skirt.Vertices.Add(v01);
            }
        }
        // Give the hub itself non-zero weight so it survives bone pruning as a kept aux hub
        skirt.Vertices.Add(new AvatarVertex { Position = new(0f, 0.71f, 0.11f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = hub, Weight0 = 1f } });
        skirt.Vertices.Add(new AvatarVertex { Position = new(0.02f, 0.71f, 0.11f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = hub, Weight0 = 1f } });
        skirt.Vertices.Add(new AvatarVertex { Position = new(0f, 0.70f, 0.11f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = hub, Weight0 = 1f } });

        skirt.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = skirt.Vertices.Count });
        scene.MeshParts.Add(skirt);
        return scene;
    }

    private static AvatarScene BuildAvatarWithArmsGloveAndTwistBone(
        bool includeFingerlessGlove = false,
        bool includeStraySkirtTri = false)
    {
        var scene = new AvatarScene { Name = "SyntheticGlovedArms" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Body_Skin", AlphaMode = MaterialAlphaMode.Opaque });
        scene.Materials.Add(new AvatarMaterial { Index = 1, Name = "Glove_Leather", AlphaMode = MaterialAlphaMode.Opaque });

        int hips = AddBone(scene, "Hips", -1, new(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new(0f, 1.00f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new(0f, 1.15f, 0f), HumanoidBone.Chest);
        int upperChest = AddBone(scene, "UpperChest", chest, new(0f, 1.28f, 0f), HumanoidBone.UpperChest);
        int neck = AddBone(scene, "Neck", upperChest, new(0f, 1.40f, 0f), HumanoidBone.Neck);
        int head = AddBone(scene, "Head", neck, new(0f, 1.50f, 0f), HumanoidBone.Head);

        int lThigh = AddBone(scene, "LeftUpperLeg", hips, new(0.10f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone(scene, "LeftLowerLeg", lThigh, new(0.10f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone(scene, "LeftFoot", lCalf, new(0.10f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rThigh = AddBone(scene, "RightUpperLeg", hips, new(-0.10f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone(scene, "RightLowerLeg", rThigh, new(-0.10f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone(scene, "RightFoot", rCalf, new(-0.10f, 0.05f, 0f), HumanoidBone.RightFoot);

        // Build left & right full arm + fingers + forearm twist helper bone (T-pose in Y-Up meters)
        (int Ua, int Fa, int Twist, int Hand, int F2, int F21, int F22) AddArm(bool isLeft)
        {
            float s = isLeft ? 1f : -1f;
            string p = isLeft ? "Left" : "Right";
            int sh = AddBone(scene, $"{p}Shoulder", upperChest, new(s * 0.06f, 1.34f, 0f), isLeft ? HumanoidBone.LeftShoulder : HumanoidBone.RightShoulder);
            int ua = AddBone(scene, $"{p}UpperArm", sh, new(s * 0.16f, 1.34f, 0f), isLeft ? HumanoidBone.LeftUpperArm : HumanoidBone.RightUpperArm);
            int fa = AddBone(scene, $"{p}LowerArm", ua, new(s * 0.42f, 1.34f, 0f), isLeft ? HumanoidBone.LeftLowerArm : HumanoidBone.RightLowerArm);
            int tw = AddBone(scene, $"Forearm_Twist_{(isLeft ? "L" : "R")}", fa, new(s * 0.56f, 1.34f, 0f));
            int ha = AddBone(scene, $"{p}Hand", fa, new(s * 0.67f, 1.34f, 0f), isLeft ? HumanoidBone.LeftHand : HumanoidBone.RightHand);

            // Add all 5 fingers (middle finger indices returned for fingertip mesh)
            int f2 = -1, f21 = -1, f22 = -1;
            (HumanoidBone P, HumanoidBone I, HumanoidBone D, float ZOff)[] fSpecs = isLeft
                ? [
                    (HumanoidBone.LeftThumbProximal, HumanoidBone.LeftThumbIntermediate, HumanoidBone.LeftThumbDistal, 0.03f),
                    (HumanoidBone.LeftIndexProximal, HumanoidBone.LeftIndexIntermediate, HumanoidBone.LeftIndexDistal, 0.025f),
                    (HumanoidBone.LeftMiddleProximal, HumanoidBone.LeftMiddleIntermediate, HumanoidBone.LeftMiddleDistal, 0.0f),
                    (HumanoidBone.LeftRingProximal, HumanoidBone.LeftRingIntermediate, HumanoidBone.LeftRingDistal, -0.02f),
                    (HumanoidBone.LeftLittleProximal, HumanoidBone.LeftLittleIntermediate, HumanoidBone.LeftLittleDistal, -0.04f)
                ]
                : [
                    (HumanoidBone.RightThumbProximal, HumanoidBone.RightThumbIntermediate, HumanoidBone.RightThumbDistal, 0.03f),
                    (HumanoidBone.RightIndexProximal, HumanoidBone.RightIndexIntermediate, HumanoidBone.RightIndexDistal, 0.025f),
                    (HumanoidBone.RightMiddleProximal, HumanoidBone.RightMiddleIntermediate, HumanoidBone.RightMiddleDistal, 0.0f),
                    (HumanoidBone.RightRingProximal, HumanoidBone.RightRingIntermediate, HumanoidBone.RightRingDistal, -0.02f),
                    (HumanoidBone.RightLittleProximal, HumanoidBone.RightLittleIntermediate, HumanoidBone.RightLittleDistal, -0.04f)
                ];

            for (int fi = 0; fi < fSpecs.Length; fi++)
            {
                var fs = fSpecs[fi];
                float baseX = fi == 0 ? 0.70f : 0.75f;
                int bp = AddBone(scene, $"{p}Finger{fi}", ha, new(s * baseX, 1.34f, fs.ZOff), fs.P);
                int bi = AddBone(scene, $"{p}Finger{fi}1", bp, new(s * (baseX + 0.04f), 1.34f, fs.ZOff), fs.I);
                int bd = AddBone(scene, $"{p}Finger{fi}2", bi, new(s * (baseX + 0.07f), 1.34f, fs.ZOff), fs.D);
                if (fi == 2) { f2 = bp; f21 = bi; f22 = bd; }
            }

            return (ua, fa, tw, ha, f2, f21, f22);
        }

        var leftArm = AddArm(isLeft: true);
        var rightArm = AddArm(isLeft: false);

        var skinPart = new AvatarMeshPart { Name = "Body_Skin", DefaultActive = true };

        void AddArmTube(
            AvatarMeshPart target,
            bool isLeft,
            (int Ua, int Fa, int Twist, int Hand, int F2, int F21, int F22) arm,
            float[] xCoords,
            float radius,
            Func<float, BoneWeight4> weightFn)
        {
            float s = isLeft ? 1f : -1f;
            const int segs = 12;
            for (int r = 0; r < xCoords.Length - 1; r++)
            {
                for (int k = 0; k < segs; k++)
                {
                    int kn = (k + 1) % segs;
                    float a0 = k * (2f * MathF.PI / segs);
                    float a1 = kn * (2f * MathF.PI / segs);

                    AvatarVertex MakeV(float xAbs, float ang)
                    {
                        float dy = MathF.Cos(ang) * radius;
                        float dz = MathF.Sin(ang) * radius;
                        return new AvatarVertex
                        {
                            Position = new(s * xAbs, 1.34f + dy, dz),
                            Normal = Vector3.Normalize(new(0f, dy, dz)),
                            Weights = weightFn(xAbs)
                        };
                    }

                    var v00 = MakeV(xCoords[r], a0);
                    var v10 = MakeV(xCoords[r], a1);
                    var v01 = MakeV(xCoords[r + 1], a0);
                    var v11 = MakeV(xCoords[r + 1], a1);
                    target.Vertices.Add(v00); target.Vertices.Add(v01); target.Vertices.Add(v11);
                    target.Vertices.Add(v00); target.Vertices.Add(v11); target.Vertices.Add(v10);
                }
            }
        }

        // Skin tube from UpperArm (0.20m) -> Forearm (0.42..0.67m) -> Palm (0.67..0.76m) -> Exposed Fingertip (0.76..0.85m)
        float[] skinRings = [0.20f, 0.32f, 0.42f, 0.50f, 0.58f, 0.65f, 0.67f, 0.71f, 0.75f, 0.79f, 0.83f, 0.85f];
        foreach (var (isLeft, arm) in new[] { (true, leftArm), (false, rightArm) })
        {
            AddArmTube(skinPart, isLeft, arm, skinRings, radius: 0.032f, x =>
            {
                if (x < 0.42f) return new BoneWeight4 { Bone0 = arm.Ua, Weight0 = 1f };
                if (x < 0.64f) return new BoneWeight4 { Bone0 = arm.Fa, Weight0 = 0.85f, Bone1 = arm.Twist, Weight1 = 0.15f };
                if (x < 0.68f) return new BoneWeight4 { Bone0 = arm.Fa, Weight0 = 0.5f, Bone1 = arm.Hand, Weight1 = 0.5f };
                if (x < 0.76f) return new BoneWeight4 { Bone0 = arm.Hand, Weight0 = 1f };
                if (x < 0.80f) return new BoneWeight4 { Bone0 = arm.F2, Weight0 = 1f };
                return new BoneWeight4 { Bone0 = arm.F22, Weight0 = 1f };
            });
        }

        // Feet & head grounding anchors
        void AddAnchor(Vector3 p, int b)
        {
            var w = new BoneWeight4 { Bone0 = b, Weight0 = 1f };
            skinPart.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Weights = w });
            skinPart.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.02f, 0f, 0f), Normal = Vector3.UnitZ, Weights = w });
            skinPart.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0f, 0.02f, 0f), Normal = Vector3.UnitZ, Weights = w });
        }
        AddAnchor(new(0.10f, 0.0f, 0f), lFoot);
        AddAnchor(new(-0.10f, 0.0f, 0f), rFoot);
        AddAnchor(new(0f, 1.62f, 0f), head);

        if (includeStraySkirtTri)
        {
            // Stray hip/skirt triangle far below pelvis carrying stray UpperArm weight (must be excluded from v_arms!)
            var wStray = new BoneWeight4 { Bone0 = leftArm.Ua, Weight0 = 0.6f, Bone1 = hips, Weight1 = 0.4f };
            skinPart.Vertices.Add(new AvatarVertex { Position = new(0.05f, 0.65f, 0.10f), Normal = Vector3.UnitZ, Weights = wStray });
            skinPart.Vertices.Add(new AvatarVertex { Position = new(0.08f, 0.65f, 0.10f), Normal = Vector3.UnitZ, Weights = wStray });
            skinPart.Vertices.Add(new AvatarVertex { Position = new(0.06f, 0.60f, 0.10f), Normal = Vector3.UnitZ, Weights = wStray });
        }

        skinPart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = skinPart.Vertices.Count });
        scene.MeshParts.Add(skinPart);

        if (includeFingerlessGlove)
        {
            // Fingerless opaque leather glove covering wrist + palm (0.64m..0.76m), offset +0.004m (~0.16") outside skin!
            var glovePart = new AvatarMeshPart { Name = "Glove_Leather", DefaultActive = true };
            float[] gloveRings = [0.64f, 0.67f, 0.71f, 0.755f];
            foreach (var (isLeft, arm) in new[] { (true, leftArm), (false, rightArm) })
            {
                AddArmTube(glovePart, isLeft, arm, gloveRings, radius: 0.036f, x =>
                {
                    if (x < 0.66f) return new BoneWeight4 { Bone0 = arm.Fa, Weight0 = 0.5f, Bone1 = arm.Hand, Weight1 = 0.5f };
                    return new BoneWeight4 { Bone0 = arm.Hand, Weight0 = 1f };
                });
            }
            glovePart.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 0, VertexCount = glovePart.Vertices.Count });
            scene.MeshParts.Add(glovePart);
        }

        return scene;
    }
}
