using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class RetargetPipelineTests
{
    [Fact]
    public void AllEightSurvivors_LoadEmbeddedReferenceViewmodelAndDeclareSequences()
    {
        foreach (SurvivorKind kind in Enum.GetValues<SurvivorKind>())
        {
            var info = SurvivorTemplateCatalog.Get(kind);
            var refSkel = SurvivorTemplateCatalog.LoadReferenceSkeleton(kind);
            var vmSkel = SurvivorTemplateCatalog.LoadViewmodelSkeleton(kind);
            string qci = SurvivorTemplateCatalog.ReadDeclareSequencesQci(kind);

            Assert.False(string.IsNullOrWhiteSpace(info.ModelPath));
            Assert.False(string.IsNullOrWhiteSpace(info.VArmsModelPath));
            Assert.True(refSkel.Count >= 50, $"{kind} reference skeleton too small: {refSkel.Count}");
            Assert.True(vmSkel.Count >= 10, $"{kind} viewmodel skeleton too small: {vmSkel.Count}");
            Assert.Contains("$DeclareSequence", qci, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AllEightReferenceAndViewmodelSkeletons_MatchOfficialL4d2MdlsAndIncludeUlna()
    {
        string? devDir = Environment.GetEnvironmentVariable("MANIKIN_DEV_L4D2_ASSETS_DIR");
        string assetsRoot = string.IsNullOrWhiteSpace(devDir)
            ? string.Empty
            : new[]
            {
                Path.Combine(devDir, "l4d2-assets", "models"),
                Path.Combine(devDir, "l4d2_pak01_extract", "models"),
                Path.Combine(devDir, "models"),
                devDir
            }.FirstOrDefault(Directory.Exists) ?? string.Empty;
        bool hasAssets = !string.IsNullOrWhiteSpace(assetsRoot) && Directory.Exists(assetsRoot);

        // Verify Louis (manager) uses AnimSet="biker" Pelvis Z = 40.233574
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
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01"), $"{kind} VM missing Bip01");
            Assert.InRange(vmByName["ValveBiped.Bip01"].WorldPosition.Z, 38.0f, 38.6f);
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_L_Driven_ulna"), $"{kind} VM missing L_Driven_ulna");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_R_Driven_ulna"), $"{kind} VM missing R_Driven_ulna");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_L_Forearm_driven"), $"{kind} VM missing L_Forearm_driven");
            Assert.True(vmByName.ContainsKey("ValveBiped.Bip01_R_Forearm_driven"), $"{kind} VM missing R_Forearm_driven");

            if (hasAssets)
            {
                string animPath = Path.Combine(assetsRoot, "survivors", $"anim_{info.AnimSet}.mdl");
                var animMdl = SourceMdlArchive.Load(animPath);
                foreach (var ab in animMdl.Bones)
                {
                    Assert.True(refByName.TryGetValue(ab.Name, out var rb), $"{kind} ref missing {ab.Name}");
                    Assert.True(Vector3.Distance(rb!.LocalPosition, ab.LocalPosition) < 1e-4f,
                        $"{kind} ref {ab.Name} pos mismatch: {rb.LocalPosition} vs {ab.LocalPosition}");
                    Assert.True(Vector3.Distance(rb.LocalRotationEuler, ab.LocalEuler) < 1e-4f,
                        $"{kind} ref {ab.Name} euler mismatch: {rb.LocalRotationEuler} vs {ab.LocalEuler}");
                }

                string vmPath = Path.Combine(assetsRoot, info.VArmsModelPath);
                var vmMdl = SourceMdlArchive.Load(vmPath);
                Assert.Equal(vmMdl.Bones.Count, vmSkel.Count);
                for (int i = 0; i < vmMdl.Bones.Count; i++)
                {
                    Assert.Equal(vmMdl.Bones[i].Name, vmSkel[i].Name);
                    Assert.True(Vector3.Distance(vmSkel[i].LocalPosition, vmMdl.Bones[i].LocalPosition) < 1e-4f,
                        $"{kind} VM {vmSkel[i].Name} pos mismatch");
                    Assert.True(Vector3.Distance(vmSkel[i].LocalRotationEuler, vmMdl.Bones[i].LocalEuler) < 1e-4f,
                        $"{kind} VM {vmSkel[i].Name} euler mismatch");
                }
            }
        }
    }

    [Fact]
    public void RetargetPipeline_PreservesUlnaBonesAndQcEmitsSkirtAndSleeveJiggleConstraints()
    {
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Nick,
            EnableJiggleBones = true,
            JiggleConeAngleDeg = 28f,
            JiggleStiffness = 70f,
            JiggleDamping = 8f
        });

        Assert.Contains(retargeted.ReferenceSkeleton, b => b.Name == "ValveBiped.Bip01_L_Ulna");
        Assert.Contains(retargeted.ReferenceSkeleton, b => b.Name == "ValveBiped.Bip01_R_Ulna");

        int pelvisId = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Pelvis").Id;
        int forearmId = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Forearm").Id;
        retargeted.ProportionSkeleton.Add(new SmdBone
        {
            Id = retargeted.ProportionSkeleton.Count,
            Name = "skirt_front_01",
            ParentId = pelvisId,
            IsJiggleBone = true,
            IsSkirtBone = true,
            JiggleLengthInches = 6.0f
        });
        retargeted.ProportionSkeleton.Add(new SmdBone
        {
            Id = retargeted.ProportionSkeleton.Count,
            Name = "sleeve_L_01",
            ParentId = forearmId,
            IsJiggleBone = true,
            JiggleLengthInches = 5.0f
        });

        var manifest = new SmdExportManifest
        {
            ReferenceSmd = "ref.smd",
            ProportionsSmd = "prop.smd",
            PhysicsSmd = "phys.smd"
        };
        manifest.AlwaysVisibleChunks.Add("body.smd");
        var (qc, count) = QcGenerator.BuildSurvivorQcText(
            retargeted, manifest, new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Nick,
                EnableJiggleBones = true,
                JiggleConeAngleDeg = 28f,
                JiggleStiffness = 70f,
                JiggleDamping = 8f
            }, "models/survivors/manikin/test", "declare_gambler.qci");

        Assert.True(count >= 2);
        int skirtIdx = qc.IndexOf("$JiggleBone \"skirt_front_01\"", StringComparison.Ordinal);
        int sleeveIdx = qc.IndexOf("$JiggleBone \"sleeve_L_01\"", StringComparison.Ordinal);
        Assert.True(skirtIdx >= 0 && sleeveIdx > skirtIdx);

        string skirtBlock = qc[skirtIdx..sleeveIdx];
        Assert.Contains("tip_mass 15", skirtBlock);
        Assert.Contains("pitch_stiffness 70", skirtBlock);
        Assert.Contains("pitch_damping 8", skirtBlock);
        Assert.Contains("angle_constraint 22.0", skirtBlock);
        Assert.DoesNotContain("pitch_constraint 0 ", skirtBlock);

        string sleeveBlock = qc[sleeveIdx..Math.Min(qc.Length, sleeveIdx + 360)];
        Assert.Contains("tip_mass 25", sleeveBlock);
        Assert.Contains("pitch_stiffness 70", sleeveBlock);
        Assert.Contains("pitch_damping 8", sleeveBlock);
        Assert.Contains("angle_constraint 28.0", sleeveBlock);
    }

    [Fact]
    public void BoneCeiling_Collapses220BonesInto124OrLess()
    {
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 12, extraDecorBones: 120);
        Assert.True(scene.Bones.Count >= 180);

        var pipeline = new AvatarRetargetPipeline();
        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MaxBoneCount = 124
        };

        var retargeted = pipeline.Process(scene, options);

        Assert.True(retargeted.ProportionSkeleton.Count <= 124,
            $"Final bone count {retargeted.ProportionSkeleton.Count} exceeded 124 ceiling.");
        Assert.True(retargeted.CollapsedBoneCount > 0);
        Assert.Equal(scene.Bones.Count, retargeted.OriginalBoneCount);
    }

    [Fact]
    public void VertexWeights_StrictlyTop3AndNormalized()
    {
        var accum = new Dictionary<int, float>
        {
            [0] = 0.40f,
            [1] = 0.30f,
            [2] = 0.20f,
            [3] = 0.07f,
            [4] = 0.03f
        };

        var v = AvatarRetargetPipeline.CreateTop3NormalizedVertex(
            new Vector3(1, 2, 3), Vector3.UnitY, new Vector2(0.5f, 0.5f), accum, 0);

        Assert.Equal(3, v.LinkCount);
        Assert.Equal(0, v.Bone0);
        Assert.Equal(1, v.Bone1);
        Assert.Equal(2, v.Bone2);
        Assert.InRange(v.Weight0 + v.Weight1 + v.Weight2, 0.9999f, 1.0001f);

        // Full pipeline check across every vertex
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 4, extraDecorBones: 40);
        var retargeted = new AvatarRetargetPipeline().Process(scene, new ConvertOptions());

        foreach (var part in retargeted.MeshParts)
        {
            foreach (var rv in part.Vertices)
            {
                Assert.InRange(rv.LinkCount, 1, 3);
                float sum = rv.Weight0 + rv.Weight1 + rv.Weight2;
                Assert.InRange(sum, 0.999f, 1.001f);
                Assert.InRange(rv.Bone0, 0, retargeted.ProportionSkeleton.Count - 1);
            }
        }
    }

    [Theory]
    [InlineData(SurvivorKind.Zoey)]
    [InlineData(SurvivorKind.Nick)]
    [InlineData(SurvivorKind.Rochelle)]
    [InlineData(SurvivorKind.Coach)]
    [InlineData(SurvivorKind.Ellis)]
    [InlineData(SurvivorKind.Bill)]
    [InlineData(SurvivorKind.Francis)]
    [InlineData(SurvivorKind.Louis)]
    public void WeaponBone_InheritsVanillaReferenceLocalTransform(SurvivorKind survivor)
    {
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 5);
        var options = new ConvertOptions { TargetSurvivor = survivor };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        var byName = retargeted.ProportionSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);
        var refByName = retargeted.ReferenceSkeleton.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        Assert.True(byName.TryGetValue("ValveBiped.Bip01_R_Hand", out var rHand));
        Assert.True(byName.TryGetValue("ValveBiped.weapon_bone", out var weaponBone));
        Assert.True(refByName.TryGetValue("ValveBiped.weapon_bone", out var refWeaponBone));
        Assert.Equal(rHand!.Id, weaponBone!.ParentId);

        float refLen = refWeaponBone!.LocalPosition.Length();
        if (refLen > 1e-4f)
        {
            float scale = weaponBone.LocalPosition.Length() / refLen;
            Assert.True(scale >= 0.65f - 1e-3f && scale <= 1.25f + 1e-3f,
                $"Survivor {survivor}: weapon_bone hand scale {scale:F3} out of [0.65, 1.25].");
            Assert.True(
                Vector3.Distance(weaponBone.LocalPosition, refWeaponBone.LocalPosition * scale) < 1e-3f,
                $"Survivor {survivor}: weapon_bone local pos direction mismatch.");
        }
        Assert.True(
            Vector3.Distance(weaponBone.LocalRotationEuler, refWeaponBone.LocalRotationEuler) < 1e-3f,
            $"Survivor {survivor}: weapon_bone local rot mismatch.");

        if (byName.TryGetValue("ValveBiped.L_weapon_bone", out var lWeaponBone) &&
            refByName.TryGetValue("ValveBiped.L_weapon_bone", out var refLWeaponBone))
        {
            float refLLen = refLWeaponBone.LocalPosition.Length();
            if (refLLen > 1e-4f)
            {
                float lScale = lWeaponBone.LocalPosition.Length() / refLLen;
                Assert.True(lScale >= 0.65f - 1e-3f && lScale <= 1.25f + 1e-3f);
                Assert.True(Vector3.Distance(lWeaponBone.LocalPosition, refLWeaponBone.LocalPosition * lScale) < 1e-3f);
            }
            Assert.True(Vector3.Distance(lWeaponBone.LocalRotationEuler, refLWeaponBone.LocalRotationEuler) < 1e-3f);
        }
    }

    [Fact]
    public void ThreeStatePartVisibility_HandlesVisibleHiddenL4nToggleAnd31BodygroupCap()
    {
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        // Add 33 toggleable accessory parts plus 1 hidden part
        var hiddenPart = ClonePart(scene.MeshParts[0], "HiddenWings");
        scene.MeshParts.Add(hiddenPart);

        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };
        options.PartModes["HiddenWings"] = PartExportMode.Hidden;

        for (int i = 0; i < 33; i++)
        {
            string name = $"L4nAccessory_{i:D2}";
            scene.MeshParts.Add(ClonePart(scene.MeshParts[0], name));
            options.PartModes[name] = PartExportMode.BodygroupToggle;
        }

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        // Hidden part completely stripped
        Assert.DoesNotContain(retargeted.MeshParts, p => p.Name == "HiddenWings");

        // At most 31 L4N bodygroups, with overflow downgraded to AlwaysVisible + warning emitted
        int toggleCount = retargeted.MeshParts.Count(p => p.ExportMode == PartExportMode.BodygroupToggle);
        Assert.Equal(ConvertOptions.MaxL4nBodygroups, toggleCount);
        Assert.Contains(retargeted.Warnings, w => w.Contains("32-bit bodygroup limit", StringComparison.OrdinalIgnoreCase));

        // Verify QC emits $BodyGroup with studio + blank
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_l4n_test_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);
            Assert.Equal(31, manifest.BodygroupSmds.Count);

            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

            Assert.Contains("$BodyGroup \"L4nAccessory_00\"", qcText);
            Assert.Contains("studio \"bg_0_l4naccessory_00.smd\"", qcText);
            Assert.Contains("    blank", qcText);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void MutualExclusionBodygroupGroup_CombinesMultipleHairsIntoSingleBodygroup()
    {
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 0);
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Hair_Plum"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Hair_Chocolat"));
        scene.MeshParts.Add(ClonePart(scene.MeshParts[0], "Jacket_Toggle"));

        var options = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey };
        options.PartModes["Hair_Plum"] = PartExportMode.BodygroupToggle;
        options.PartModes["Hair_Chocolat"] = PartExportMode.BodygroupToggle;
        options.PartModes["Jacket_Toggle"] = PartExportMode.BodygroupToggle;
        options.PartBodygroupGroups["Hair_Plum"] = "hair";
        options.PartBodygroupOptions["Hair_Plum"] = 1;
        options.PartBodygroupGroups["Hair_Chocolat"] = "hair";
        options.PartBodygroupOptions["Hair_Chocolat"] = 2;

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"manikin_mutex_bg_{Guid.NewGuid():N}");
        try
        {
            var matNames = new Dictionary<int, string> { [0] = "body_mat" };
            var manifest = SmdWriter.ExportAll(retargeted, tmpDir, matNames, splitForStudioMdl: false);

            Assert.Equal(2, manifest.Bodygroups.Count);
            var hairGroup = Assert.Single(manifest.Bodygroups, g => g.Name == "hair");
            Assert.Equal(2, hairGroup.StudioSmdFiles.Count);
            Assert.False(hairGroup.IncludeBlank);

            var (qcText, _) = QcGenerator.BuildSurvivorQcText(
                retargeted, manifest, options, "models/survivors/manikin/test", "declare_teenangst.qci");

            Assert.Contains("$BodyGroup \"hair\"", qcText);
            Assert.Contains($"studio \"{hairGroup.StudioSmdFiles[0]}\"", qcText);
            Assert.Contains($"studio \"{hairGroup.StudioSmdFiles[1]}\"", qcText);
            Assert.Contains("$BodyGroup \"Jacket_Toggle\"", qcText);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void MatchReferenceHeight_LoliPlumScalesUniformly1To1To1WithoutMantisArms()
    {
        // Build a Loli_Plum-proportioned avatar (~1.12m tall, narrow shoulders, short arms)
        var scene = BuildRichSyntheticAvatar(extraSpringChains: 2, extraDecorBones: 4);
        const float loliFactor = 0.72f;
        foreach (var b in scene.Bones)
        {
            var p = b.WorldMatrix.Translation * loliFactor;
            b.WorldMatrix = Matrix4x4.CreateTranslation(p);
            b.LocalPosition *= loliFactor;
        }
        foreach (var part in scene.MeshParts)
        {
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var v = part.Vertices[i];
                v.Position *= loliFactor;
                part.Vertices[i] = v;
            }
        }

        var pipeline = new AvatarRetargetPipeline();
        var unmatched = pipeline.Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableProportionTrick = true
        });
        var matched = pipeline.Process(scene, new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = true,
            EnableProportionTrick = true
        });

        Assert.Equal(1.0f, unmatched.AutoHeightScaleApplied, 3);
        Assert.True(matched.AutoHeightScaleApplied > 1.25f,
            $"Expected Loli_Plum auto scale > 1.25x, got {matched.AutoHeightScaleApplied:F3}x");

        var refHead = matched.ReferenceSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
        var matchedHead = matched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
        var unmatchedHead = unmatched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");

        // Head Z aligns accurately with target survivor reference head Z
        Assert.InRange(MathF.Abs(matchedHead.WorldPosition.Z - refHead.WorldPosition.Z), 0f, 0.25f);
        Assert.True(unmatchedHead.WorldPosition.Z < refHead.WorldPosition.Z - 10f);

        // Verify strict 1:1:1 uniform aspect ratio (width/height preserved)
        static (Vector3 Min, Vector3 Max) Bounds(RetargetedModel m)
        {
            var mn = new Vector3(float.PositiveInfinity);
            var mx = new Vector3(float.NegativeInfinity);
            foreach (var p in m.MeshParts)
                foreach (var v in p.Vertices)
                {
                    mn = Vector3.Min(mn, v.Position);
                    mx = Vector3.Max(mx, v.Position);
                }
            return (mn, mx);
        }

        var (uMin, uMax) = Bounds(unmatched);
        var (mMin, mMax) = Bounds(matched);
        float uRatio = (uMax.X - uMin.X) / (uMax.Z - uMin.Z);
        float mRatio = (mMax.X - mMin.X) / (mMax.Z - mMin.Z);
        Assert.InRange(MathF.Abs(mRatio - uRatio), 0f, 0.01f);

        // Verify arm segments scale uniformly by the exact same factor (no mantis-arm distortion)
        var uLUpper = unmatched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_UpperArm").WorldPosition;
        var uLFore = unmatched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Forearm").WorldPosition;
        var mLUpper = matched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_UpperArm").WorldPosition;
        var mLFore = matched.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_L_Forearm").WorldPosition;
        float uArmLen = Vector3.Distance(uLUpper, uLFore);
        float mArmLen = Vector3.Distance(mLUpper, mLFore);
        Assert.InRange(MathF.Abs((mArmLen / uArmLen) - matched.AutoHeightScaleApplied), 0f, 0.02f);
    }

    internal static AvatarScene BuildRichSyntheticAvatar(int extraSpringChains, int extraDecorBones)
    {
        var scene = new AvatarScene
        {
            Name = "SyntheticTestAvatar",
            SourcePath = "synthetic.vrm",
            SourceFormat = "VRM/glTF"
        };

        int AddBone(string name, int parent, Vector3 worldPos, HumanoidBone role = HumanoidBone.None, bool isSpring = false)
        {
            int idx = scene.Bones.Count;
            Vector3 parentPos = parent >= 0 ? scene.Bones[parent].WorldMatrix.Translation : Vector3.Zero;
            scene.Bones.Add(new AvatarBone
            {
                Index = idx,
                ParentIndex = parent,
                Name = name,
                LocalPosition = worldPos - parentPos,
                LocalRotation = Quaternion.Identity,
                LocalScale = Vector3.One,
                WorldMatrix = Matrix4x4.CreateTranslation(worldPos),
                HumanoidRole = role,
                IsSpringBone = isSpring
            });
            return idx;
        }

        int hips = AddBone("Hips", -1, new(0, 0.90f, 0), HumanoidBone.Hips);
        int spine = AddBone("Spine", hips, new(0, 1.02f, 0), HumanoidBone.Spine);
        int chest = AddBone("Chest", spine, new(0, 1.18f, 0), HumanoidBone.Chest);
        int upperChest = AddBone("UpperChest", chest, new(0, 1.30f, 0), HumanoidBone.UpperChest);
        int neck = AddBone("Neck", upperChest, new(0, 1.40f, 0), HumanoidBone.Neck);
        int head = AddBone("Head", neck, new(0, 1.52f, 0), HumanoidBone.Head);

        int lThigh = AddBone("LeftUpperLeg", hips, new(0.09f, 0.86f, 0), HumanoidBone.LeftUpperLeg);
        int lCalf = AddBone("LeftLowerLeg", lThigh, new(0.09f, 0.45f, 0), HumanoidBone.LeftLowerLeg);
        int lFoot = AddBone("LeftFoot", lCalf, new(0.09f, 0.08f, 0), HumanoidBone.LeftFoot);
        AddBone("LeftToes", lFoot, new(0.09f, 0.02f, 0.12f), HumanoidBone.LeftToes);

        int rThigh = AddBone("RightUpperLeg", hips, new(-0.09f, 0.86f, 0), HumanoidBone.RightUpperLeg);
        int rCalf = AddBone("RightLowerLeg", rThigh, new(-0.09f, 0.45f, 0), HumanoidBone.RightLowerLeg);
        int rFoot = AddBone("RightFoot", rCalf, new(-0.09f, 0.08f, 0), HumanoidBone.RightFoot);
        AddBone("RightToes", rFoot, new(-0.09f, 0.02f, 0.12f), HumanoidBone.RightToes);

        int lShoulder = AddBone("LeftShoulder", upperChest, new(0.06f, 1.35f, 0), HumanoidBone.LeftShoulder);
        int lUpperArm = AddBone("LeftUpperArm", lShoulder, new(0.16f, 1.33f, 0), HumanoidBone.LeftUpperArm);
        int lLowerArm = AddBone("LeftLowerArm", lUpperArm, new(0.40f, 1.33f, 0), HumanoidBone.LeftLowerArm);
        int lHand = AddBone("LeftHand", lLowerArm, new(0.62f, 1.33f, 0), HumanoidBone.LeftHand);

        int rShoulder = AddBone("RightShoulder", upperChest, new(-0.06f, 1.35f, 0), HumanoidBone.RightShoulder);
        int rUpperArm = AddBone("RightUpperArm", rShoulder, new(-0.16f, 1.33f, 0), HumanoidBone.RightUpperArm);
        int rLowerArm = AddBone("RightLowerArm", rUpperArm, new(-0.40f, 1.33f, 0), HumanoidBone.RightLowerArm);
        int rHand = AddBone("RightHand", rLowerArm, new(-0.62f, 1.33f, 0), HumanoidBone.RightHand);

        // Add spring hair chains
        for (int c = 0; c < extraSpringChains; c++)
        {
            int p = head;
            for (int seg = 0; seg < 4; seg++)
            {
                p = AddBone($"Hair_Chain{c}_{seg}", p,
                    new Vector3((c - extraSpringChains * 0.5f) * 0.03f, 1.48f - seg * 0.10f, -0.10f),
                    HumanoidBone.None, isSpring: true);
            }
        }

        // Add decorative extra bones
        for (int d = 0; d < extraDecorBones; d++)
        {
            AddBone($"Ribbon_Decor_{d}", chest, new Vector3(0.05f, 1.15f, -0.12f - d * 0.001f));
        }

        scene.Materials.Add(new AvatarMaterial
        {
            Index = 0,
            Name = "BodyMat",
            MainTexture = new AvatarTexture
            {
                Name = "body_tex",
                EncodedBytes = BakedBundleAndMaterialTests.CreateTinyValidPng(235, 200, 185, 255)
            }
        });

        var body = new AvatarMeshPart { Name = "Body", SourceNodeIndex = hips };

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, BoneWeight4 w)
        {
            Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            body.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0, 0), Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = b, Normal = n, Uv = new(1, 0), Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(1, 1), Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = a, Normal = n, Uv = new(0, 0), Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = c, Normal = n, Uv = new(1, 1), Weights = w });
            body.Vertices.Add(new AvatarVertex { Position = d, Normal = n, Uv = new(0, 1), Weights = w });
        }

        // Torso with 4-bone blend
        var torsoW = new BoneWeight4
        {
            Bone0 = hips, Weight0 = 0.4f,
            Bone1 = spine, Weight1 = 0.3f,
            Bone2 = chest, Weight2 = 0.2f,
            Bone3 = upperChest, Weight3 = 0.1f
        };
        AddQuad(new(-0.15f, 0.85f, 0.08f), new(0.15f, 0.85f, 0.08f), new(0.15f, 1.38f, 0.08f), new(-0.15f, 1.38f, 0.08f), torsoW);

        // Feet at Y=0.0 so grounding check works
        AddQuad(new(0.04f, 0.0f, 0.0f), new(0.14f, 0.0f, 0.0f), new(0.14f, 0.10f, 0.0f), new(0.04f, 0.10f, 0.0f), BoneWeight4.Single(lFoot));
        AddQuad(new(-0.14f, 0.0f, 0.0f), new(-0.04f, 0.0f, 0.0f), new(-0.04f, 0.10f, 0.0f), new(-0.14f, 0.10f, 0.0f), BoneWeight4.Single(rFoot));

        // Left and right forearm + hand quads so first-person v_arms generator extracts arm geometry
        AddQuad(new(0.40f, 1.28f, 0.04f), new(0.62f, 1.28f, 0.04f), new(0.62f, 1.38f, 0.04f), new(0.40f, 1.38f, 0.04f),
            new BoneWeight4 { Bone0 = lLowerArm, Weight0 = 0.6f, Bone1 = lHand, Weight1 = 0.4f });
        AddQuad(new(-0.62f, 1.28f, 0.04f), new(-0.40f, 1.28f, 0.04f), new(-0.40f, 1.38f, 0.04f), new(-0.62f, 1.38f, 0.04f),
            new BoneWeight4 { Bone0 = rLowerArm, Weight0 = 0.6f, Bone1 = rHand, Weight1 = 0.4f });

        // Bind quads to every auxiliary bone so bone-collapse tests exercise real weighted bone reduction
        for (int bIdx = 0; bIdx < scene.Bones.Count; bIdx++)
        {
            if (scene.Bones[bIdx].HumanoidRole != HumanoidBone.None) continue;
            var bp = scene.Bones[bIdx].WorldMatrix.Translation;
            AddQuad(
                bp + new Vector3(-0.02f, -0.02f, 0f),
                bp + new Vector3(0.02f, -0.02f, 0f),
                bp + new Vector3(0.02f, 0.02f, 0f),
                bp + new Vector3(-0.02f, 0.02f, 0f),
                BoneWeight4.Single(bIdx));
        }

        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = body.Vertices.Count });
        scene.MeshParts.Add(body);
        return scene;
    }

    private static AvatarMeshPart ClonePart(AvatarMeshPart src, string newName)
    {
        var p = new AvatarMeshPart { Name = newName, SourceNodeIndex = src.SourceNodeIndex };
        p.Vertices.AddRange(src.Vertices.Take(6));
        p.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = p.Vertices.Count });
        return p;
    }
}
