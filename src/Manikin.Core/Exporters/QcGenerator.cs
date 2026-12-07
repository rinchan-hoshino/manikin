using System.Globalization;
using System.Numerics;
using System.Text;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.Exporters;

public static class QcGenerator
{
    public static readonly string[] CoreBoneMergeBones =
    [
        "ValveBiped.Bip01_Pelvis",
        "ValveBiped.Bip01_Spine",
        "ValveBiped.Bip01_Spine1",
        "ValveBiped.Bip01_Spine2",
        "ValveBiped.Bip01_Spine4",
        "ValveBiped.Bip01_Neck1",
        "ValveBiped.Bip01_Head1",
        "ValveBiped.Bip01_L_Clavicle",
        "ValveBiped.Bip01_L_UpperArm",
        "ValveBiped.Bip01_L_Forearm",
        "ValveBiped.Bip01_L_Hand",
        "ValveBiped.Bip01_R_Clavicle",
        "ValveBiped.Bip01_R_UpperArm",
        "ValveBiped.Bip01_R_Forearm",
        "ValveBiped.Bip01_R_Hand",
        "ValveBiped.Bip01_L_Thigh",
        "ValveBiped.Bip01_L_Calf",
        "ValveBiped.Bip01_L_Foot",
        "ValveBiped.Bip01_L_Toe0",
        "ValveBiped.Bip01_R_Thigh",
        "ValveBiped.Bip01_R_Calf",
        "ValveBiped.Bip01_R_Foot",
        "ValveBiped.Bip01_R_Toe0",
        "ValveBiped.weapon_bone",
        "ValveBiped.weapon_bone_Clip",
        "ValveBiped.L_weapon_bone"
    ];

    public static (string MainQcPath, string? ViewmodelQcPath, int JiggleCount) Generate(
        RetargetedModel model,
        SmdExportManifest manifest,
        ConvertOptions options,
        string outputDir,
        string materialSubDir)
    {
        var result = GenerateWithCompanion(model, manifest, options, outputDir, materialSubDir);
        return (result.MainQcPath, result.ViewmodelQcPath, result.JiggleCount);
    }

    public static (string MainQcPath, string? ViewmodelQcPath, string? ProportionsQcPath, string? ProportionsModelRelPath, int JiggleCount) GenerateWithCompanion(
        RetargetedModel model,
        SmdExportManifest manifest,
        ConvertOptions options,
        string outputDir,
        string materialSubDir)
    {
        var r = GenerateWithCompanionAndShim(model, manifest, options, outputDir, materialSubDir);
        return (r.MainQcPath, r.ViewmodelQcPath, r.ProportionsQcPath, r.ProportionsModelRelPath, r.JiggleCount);
    }

    public static (string MainQcPath, string? ViewmodelQcPath, string? ProportionsQcPath, string? ProportionsModelRelPath, string? ProportionsShimQcPath, string? ProportionsShimModelRelPath, int JiggleCount) GenerateWithCompanionAndShim(
        RetargetedModel model,
        SmdExportManifest manifest,
        ConvertOptions options,
        string outputDir,
        string materialSubDir)
    {
        Directory.CreateDirectory(outputDir);

        // Write embedded DeclareSequences QCI alongside the QC (only referenced by Francis & Louis whose official MDLs declare sequences)
        string declareQciName = $"declare_{model.Survivor.Codename}.qci";
        if (RequiresRootDeclareSequences(model.Survivor.Kind))
        {
            string declareQciPath = Path.Combine(outputDir, declareQciName);
            string declareQciText = SurvivorTemplateCatalog.ReadDeclareSequencesQci(model.Survivor.Kind);
            if (!string.Equals(manifest.ReferenceSmd, "reference.smd", StringComparison.Ordinal))
            {
                declareQciText = declareQciText.Replace("\"reference.smd\"", $"\"{manifest.ReferenceSmd}\"", StringComparison.Ordinal);
            }
            File.WriteAllText(declareQciPath, declareQciText, new UTF8Encoding(false));
        }

        string? propQcPath = null;
        string? propModelRelPath = null;
        string? propShimQcPath = null;
        string? propShimModelRelPath = null;
        if (options.EnableProportionTrick)
        {
            propModelRelPath = BuildProportionsModelRelPath(model.Survivor.Kind, materialSubDir);
            propQcPath = Path.Combine(outputDir, $"manikin_prop_{model.Survivor.Codename}.qc");
            string propQcContent = BuildProportionsCompanionQcText(model, manifest, propModelRelPath);
            File.WriteAllText(propQcPath, propQcContent, new UTF8Encoding(false));

            // Depth-1 0-sequence shim MDL that forwards to depth-2 manikin_prop_*.mdl so BFS
            // virtualmodel_t::AppendModels loads all XDR depth-2 slot_001..048 & xnim_*.mdl
            // sequences at 100% unshifted indices before appending proportions last.
            propShimModelRelPath = BuildProportionsShimModelRelPath(model.Survivor.Kind, materialSubDir);
            propShimQcPath = Path.Combine(outputDir, $"manikin_prop_shim_{model.Survivor.Codename}.qc");
            string propShimQcContent = BuildProportionsShimQcText(propShimModelRelPath, propModelRelPath);
            File.WriteAllText(propShimQcPath, propShimQcContent, new UTF8Encoding(false));
        }

        string mainQcPath = Path.Combine(outputDir, $"survivor_{model.Survivor.Codename}.qc");
        var (qcContent, jiggleCount) = BuildSurvivorQcText(model, manifest, options, materialSubDir, declareQciName, propShimModelRelPath);
        File.WriteAllText(mainQcPath, qcContent, new UTF8Encoding(false));

        string? vmQcPath = null;
        if (manifest.ViewmodelArmsChunks.Count > 0)
        {
            vmQcPath = Path.Combine(outputDir, $"v_arms_{model.Survivor.Codename}.qc");
            string vmQcContent = BuildViewmodelQcText(model, manifest.ViewmodelArmsChunks, materialSubDir);
            File.WriteAllText(vmQcPath, vmQcContent, new UTF8Encoding(false));
        }
        else if (!string.IsNullOrWhiteSpace(manifest.ViewmodelArmsSmd))
        {
            vmQcPath = Path.Combine(outputDir, $"v_arms_{model.Survivor.Codename}.qc");
            string vmQcContent = BuildViewmodelQcText(model, manifest.ViewmodelArmsSmd, materialSubDir);
            File.WriteAllText(vmQcPath, vmQcContent, new UTF8Encoding(false));
        }

        return (mainQcPath, vmQcPath, propQcPath, propModelRelPath, propShimQcPath, propShimModelRelPath, jiggleCount);
    }

    /// <summary>
    /// Official L4D2 update/pak01_dir.vpk survivor models have numlocalseq == 2 (codename + ragdoll) and
    /// zero $DeclareSequence entries for 6 of the 8 survivors. Only Francis (biker, 1016) and Louis (manager, 1013)
    /// carry local/declared sequences in their root MDL.
    /// </summary>
    public static bool RequiresRootDeclareSequences(SurvivorKind kind) =>
        kind is SurvivorKind.Francis or SurvivorKind.Louis;

    public static string BuildProportionsModelRelPath(SurvivorKind kind, string materialSubDir)
    {
        var surv = SurvivorTemplateCatalog.Get(kind);
        uint hash = 2166136261u;
        string seed = (materialSubDir ?? string.Empty).Trim().ToLowerInvariant();
        foreach (char c in seed)
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return $"survivors/manikin_prop_{surv.Codename}_{hash:x8}.mdl";
    }

    public static string BuildProportionsShimModelRelPath(SurvivorKind kind, string materialSubDir)
    {
        var surv = SurvivorTemplateCatalog.Get(kind);
        uint hash = 2166136261u;
        string seed = (materialSubDir ?? string.Empty).Trim().ToLowerInvariant();
        foreach (char c in seed)
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return $"survivors/manikin_prop_shim_{surv.Codename}_{hash:x8}.mdl";
    }

    public static string BuildProportionsShimQcText(
        string proportionsShimModelRelPath,
        string proportionsModelRelPath)
    {
        var sb = new StringBuilder(256);
        sb.AppendLine($"$ModelName \"{proportionsShimModelRelPath}\"");
        sb.AppendLine("// Zero-sequence depth-1 shim: defers proportions MDL to BFS depth-2 after XDR slot_001..048 & xnim_*.mdl");
        sb.AppendLine($"$IncludeModel \"{proportionsModelRelPath}\"");
        sb.AppendLine();
        return sb.ToString();
    }

    public static string BuildProportionsCompanionQcText(
        RetargetedModel model,
        SmdExportManifest manifest,
        string proportionsModelRelPath)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine($"$ModelName \"{proportionsModelRelPath}\"");
        sb.AppendLine();
        sb.AppendLine("// Preserve full survivor reference skeleton (Neck1, Head1, fingers, toes, spine, weapon bones)");
        sb.AppendLine("// so stock studiomdl never prunes non-IK bones from the companion proportions delta.");
        var bonesToKeep = model.ReferenceSkeleton.Count > 0 ? model.ReferenceSkeleton : model.ProportionSkeleton;
        var emittedBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bonesToKeep)
        {
            if (!string.IsNullOrWhiteSpace(b.Name) && emittedBones.Add(b.Name))
            {
                sb.AppendLine($"$bonemerge \"{b.Name}\"");
            }
        }
        sb.AppendLine();
        sb.AppendLine("// Keep exact 5-chain IK order 0..4 matching root survivor MDL for rfoot/lfoot IK release");
        sb.AppendLine("$IKChain \"rhand\" \"ValveBiped.Bip01_R_Hand\" knee 0.707 0.707 0");
        sb.AppendLine("$IKChain \"lhand\" \"ValveBiped.Bip01_L_Hand\" knee 0.707 0.707 0");
        sb.AppendLine("$IKChain \"rfoot\" \"ValveBiped.Bip01_R_Foot\" knee 0.707 -0.707 0");
        sb.AppendLine("$IKChain \"lfoot\" \"ValveBiped.Bip01_L_Foot\" knee 0.707 -0.707 0");
        sb.AppendLine("$IKChain \"ikclip\" \"ValveBiped.weapon_bone_Clip\" knee 0.707 -0.707 0");
        sb.AppendLine();
        sb.AppendLine($"$Animation \"reference\" \"{manifest.ReferenceSmd}\"");
        sb.AppendLine($"$Animation \"a_proportions\" \"{manifest.ProportionsSmd}\" subtract \"reference\" 0");
        sb.AppendLine("$Sequence \"proportions\" \"a_proportions\" {");
        sb.AppendLine("    predelta");
        sb.AppendLine("    autoplay");
        sb.AppendLine("    ikrule \"rfoot\" release");
        sb.AppendLine("    ikrule \"lfoot\" release");
        sb.AppendLine("}");
        sb.AppendLine();
        return sb.ToString();
    }

    public static (string QcText, int JiggleCount) BuildSurvivorQcText(
        RetargetedModel model,
        SmdExportManifest manifest,
        ConvertOptions options,
        string materialSubDir,
        string declareQciName,
        string? proportionsIncludeModelPath = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(8192);
        var surv = model.Survivor;

        sb.AppendLine($"$ModelName \"{surv.ModelPath}\"");
        sb.AppendLine($"$CDMaterials \"{materialSubDir}\"");
        sb.AppendLine();

        // Primary facial-flex head $Model block (when valid VTA flex channels exist) + remaining $Body chunks
        if (manifest.HasFacialFlexes)
        {
            sb.AppendLine($"$Model \"head\" \"{manifest.HeadFlexSmd}\" {{");
            sb.AppendLine($"    flexfile \"{manifest.ExpressionsVta}\" {{");
            sb.AppendLine("        defaultflex frame 0");
            foreach (var frame in manifest.FlexFrames)
            {
                sb.AppendLine($"        flex \"{frame.FlexName}\" frame {frame.FrameIndex}");
            }
            sb.AppendLine("    }");

            var declaredControllers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var frame in manifest.FlexFrames)
            {
                var binding = VtaWriter.ResolveControllerBinding(frame.FlexName);
                foreach (var ctrl in binding.Controllers)
                {
                    if (!declaredControllers.Add(ctrl.Name))
                        continue;
                    sb.AppendLine(string.Create(inv,
                        $"    flexcontroller {ctrl.Group} range {ctrl.RangeMin:0.###} {ctrl.RangeMax:0.###} \"{ctrl.Name}\""));
                }
            }

            var presentFlexes = new HashSet<string>(
                manifest.FlexFrames.Select(f => f.FlexName),
                StringComparer.OrdinalIgnoreCase);
            foreach (var frame in manifest.FlexFrames)
            {
                string ruleExpr = VtaWriter.ResolveRuleExpression(frame.FlexName, presentFlexes);
                sb.AppendLine($"    %{frame.FlexName} = {ruleExpr}");
            }

            sb.AppendLine("}");
        }

        // Primary body chunks (AlwaysVisible) - clean $Body when no flexes attached
        for (int i = 0; i < manifest.AlwaysVisibleChunks.Count; i++)
        {
            sb.AppendLine($"$Body \"body_{i}\" \"{manifest.AlwaysVisibleChunks[i]}\"");
        }
        sb.AppendLine();

        // Toggleable / mutually exclusive bodygroups for L4N menu
        if (manifest.Bodygroups.Count > 0)
        {
            foreach (var bg in manifest.Bodygroups)
            {
                if (bg.StudioSmdFiles.Count == 0) continue;
                sb.AppendLine($"$BodyGroup \"{bg.Name}\" {{");
                foreach (var smdFile in bg.StudioSmdFiles)
                {
                    sb.AppendLine($"    studio \"{smdFile}\"");
                }
                if (bg.IncludeBlank)
                {
                    sb.AppendLine("    blank");
                }
                sb.AppendLine("}");
            }
            sb.AppendLine();
        }
        else if (manifest.BodygroupSmds.Count > 0)
        {
            foreach (var (bgName, smdFile) in manifest.BodygroupSmds)
            {
                sb.AppendLine($"$BodyGroup \"{bgName}\" {{");
                sb.AppendLine($"    studio \"{smdFile}\"");
                sb.AppendLine("    blank");
                sb.AppendLine("}");
            }
            sb.AppendLine();
        }

        var rigMetrics = ComputeAdaptiveRigMetrics(model);

        sb.AppendLine("$MostlyOpaque");
        sb.AppendLine("$SurfaceProp \"flesh\"");
        sb.AppendLine("$Contents \"solid\"");
        sb.AppendLine(string.Create(inv, $"$IllumPosition {rigMetrics.IllumPosition.X:F3} {rigMetrics.IllumPosition.Y:F3} {rigMetrics.IllumPosition.Z:F3}"));
        sb.AppendLine(string.Create(inv, $"$EyePosition {rigMetrics.EyePosition.X:F2} {rigMetrics.EyePosition.Y:F2} {rigMetrics.EyePosition.Z:F2}"));
        sb.AppendLine("$MaxEyeDeflection 30");
        sb.AppendLine("$CBox 0 0 0 0 0 0");
        sb.AppendLine(string.Create(inv, $"$BBox {rigMetrics.BBoxMin.X:F2} {rigMetrics.BBoxMin.Y:F2} {rigMetrics.BBoxMin.Z:F2} {rigMetrics.BBoxMax.X:F2} {rigMetrics.BBoxMax.Y:F2} {rigMetrics.BBoxMax.Z:F2}"));
        sb.AppendLine();

        // Adaptive Attachments (proportion & mesh-surface fitted)
        foreach (var att in BuildAdaptiveAttachments(surv, rigMetrics))
        {
            sb.AppendLine(att);
        }
        sb.AppendLine();

        // IK chains (keep exact 5-chain index order 0..4 for anim_*.mdl compatibility;
        // omit $IKAutoPlayLock on rfoot/lfoot so short-legged anime proportions never snap/oscillate on vanilla strides)
        sb.AppendLine("$IKChain \"rhand\" \"ValveBiped.Bip01_R_Hand\" knee 0.707 0.707 0");
        sb.AppendLine("$IKChain \"lhand\" \"ValveBiped.Bip01_L_Hand\" knee 0.707 0.707 0");
        sb.AppendLine("$IKChain \"rfoot\" \"ValveBiped.Bip01_R_Foot\" knee 0.707 -0.707 0");
        sb.AppendLine("$IKChain \"lfoot\" \"ValveBiped.Bip01_L_Foot\" knee 0.707 -0.707 0");
        sb.AppendLine("$IKChain \"ikclip\" \"ValveBiped.weapon_bone_Clip\" knee 0.707 -0.707 0");
        sb.AppendLine();

        // Pose parameters
        sb.AppendLine("$PoseParameter \"body_pitch\" -90 90 loop 360");
        sb.AppendLine("$PoseParameter \"body_yaw\" -90 90 loop 360");
        sb.AppendLine("$PoseParameter \"head_pitch\" -90 90 loop 360");
        sb.AppendLine("$PoseParameter \"head_yaw\" -90 90 loop 360");
        sb.AppendLine("$PoseParameter \"move_y\" -1 1 loop 0");
        sb.AppendLine("$PoseParameter \"move_x\" -1 1 loop 0");
        sb.AppendLine();

        // Preserve core ValveBiped bones even when meshes like shoes are hidden so stock studiomdl never strips $HBox targets
        var skeletonBoneNames = new HashSet<string>(
            model.ProportionSkeleton.Select(b => b.Name),
            StringComparer.OrdinalIgnoreCase);
        foreach (string boneName in CoreBoneMergeBones)
        {
            if (skeletonBoneNames.Contains(boneName))
            {
                sb.AppendLine($"$bonemerge \"{boneName}\"");
            }
        }
        sb.AppendLine();

        // Adaptive L4D hitboxes (17 standard bones fitted to actual skeleton proportions & surface bounds)
        sb.AppendLine("$HBoxSet \"L4D\"");
        foreach (var hboxLine in BuildAdaptiveHitboxes(rigMetrics))
        {
            sb.AppendLine(hboxLine);
        }
        sb.AppendLine("$SkipBoneInBBox");
        sb.AppendLine();

        // Jigglebones (only when EnableJiggleBones && JiggleConeAngleDeg > 0.5)
        int jiggleCount = 0;
        if (options.EnableJiggleBones && options.JiggleConeAngleDeg > 0.5f)
        {
            float defaultCone = Math.Clamp(options.JiggleConeAngleDeg, 1.0f, 35.0f);
            float defaultStiffness = Math.Clamp(options.JiggleStiffness, 10.0f, 300.0f);
            float defaultDamping = Math.Clamp(options.JiggleDamping, 1.0f, 30.0f);
            foreach (var b in model.ProportionSkeleton)
            {
                if (!b.IsJiggleBone) continue;
                jiggleCount++;
                float len = Math.Clamp(b.JiggleLengthInches, 2.0f, 24.0f);

                float boneStiffness;
                float boneDamping;
                float angleLimit;
                float yawLimit;
                float tipMass;

                if (b.HasPhysBoneSpec)
                {
                    boneStiffness = Math.Clamp(b.PhysBoneStiffness, 10.0f, 300.0f);
                    boneDamping = Math.Clamp(b.PhysBoneDamping, 1.0f, 30.0f);
                    angleLimit = Math.Clamp(b.PhysBoneAngleLimitDeg, 4.0f, 35.0f);
                    yawLimit = Math.Clamp(b.PhysBoneYawLimitDeg, 4.0f, angleLimit);
                    tipMass = Math.Clamp(b.PhysBoneTipMass, 0f, 60f);
                }
                else if (b.IsFrontHairBone)
                {
                    boneStiffness = Math.Clamp(defaultStiffness, 45.0f, 75.0f);
                    boneDamping = Math.Clamp(defaultDamping, 5.0f, 8.0f);
                    angleLimit = Math.Clamp(defaultCone, 12.0f, 22.0f);
                    yawLimit = Math.Clamp(angleLimit, 12.0f, 16.0f);
                    tipMass = 18f;
                }
                else if (b.IsSkirtBone)
                {
                    boneStiffness = Math.Clamp(defaultStiffness, 55.0f, 90.0f);
                    boneDamping = Math.Clamp(defaultDamping, 6.5f, 11.0f);
                    angleLimit = Math.Clamp(defaultCone, 14.0f, 22.0f);
                    yawLimit = angleLimit;
                    tipMass = 15f;
                }
                else
                {
                    boneStiffness = Math.Clamp(defaultStiffness, 35.0f, 75.0f);
                    boneDamping = Math.Clamp(defaultDamping, 4.0f, 8.0f);
                    angleLimit = Math.Clamp(defaultCone, 18.0f, 30.0f);
                    yawLimit = angleLimit;
                    tipMass = 25f;
                }

                // Lower-limb attached accessories (sock ribbons, garters, leg rings on Thigh/Calf/Foot/Toe0)
                // must stay tightly damped and <= 12 deg so running/jumping never twists leg skinning.
                bool legAttached = IsLegAttached(b, model.ProportionSkeleton);
                if (legAttached)
                {
                    angleLimit = MathF.Min(angleLimit, 12.0f);
                    yawLimit = MathF.Min(yawLimit, angleLimit);
                    boneStiffness = MathF.Min(boneStiffness, 60.0f);
                    boneDamping = MathF.Max(boneDamping, 16.0f);
                    tipMass = MathF.Min(tipMass, 1.5f);
                }

                // Short lower-limb / foot / pelvis chains (<= 3.0") vibrate rapidly during walking/running
                // if left at high stiffness & low damping; enforce calm overdamped ceiling.
                if (len <= 3.0f && IsLowerLimbOrPelvisAttached(b, model.ProportionSkeleton))
                {
                    boneStiffness = MathF.Min(boneStiffness, 50.0f);
                    boneDamping = MathF.Max(boneDamping, 16.0f);
                    tipMass = MathF.Min(tipMass, 1.5f);
                }

                string tipMassText = MathF.Abs(tipMass - MathF.Round(tipMass)) < 0.05f
                    ? ((int)MathF.Round(tipMass)).ToString(inv)
                    : tipMass.ToString("0.##", inv);

                sb.AppendLine($"$JiggleBone \"{b.Name}\" {{");
                sb.AppendLine("    is_flexible {");
                sb.AppendLine(string.Create(inv, $"        length {len:F2}"));
                sb.AppendLine($"        tip_mass {tipMassText}");
                sb.AppendLine(string.Create(inv, $"        pitch_stiffness {boneStiffness:F0}"));
                sb.AppendLine(string.Create(inv, $"        pitch_damping {boneDamping:F0}"));
                sb.AppendLine(string.Create(inv, $"        yaw_stiffness {boneStiffness:F0}"));
                sb.AppendLine(string.Create(inv, $"        yaw_damping {boneDamping:F0}"));
                sb.AppendLine("        along_stiffness 100");
                sb.AppendLine("        along_damping 10");
                if ((b.HasAsymmetricPitchConstraint || b.HasAsymmetricYawConstraint) && !legAttached)
                {
                    float minPitch = Math.Clamp(MathF.Min(b.PhysBoneMinPitchDeg, 0f), -35.0f, 0.0f);
                    float maxPitch = Math.Clamp(MathF.Max(b.PhysBoneMaxPitchDeg, 0f), 0.0f, 35.0f);
                    float minYaw = b.HasAsymmetricYawConstraint
                        ? Math.Clamp(MathF.Min(b.PhysBoneMinYawDeg, 0f), -35.0f, 0.0f)
                        : -yawLimit;
                    float maxYaw = b.HasAsymmetricYawConstraint
                        ? Math.Clamp(MathF.Max(b.PhysBoneMaxYawDeg, 0f), 0.0f, 35.0f)
                        : yawLimit;
                    float effAngle = MathF.Max(
                        angleLimit,
                        MathF.Max(
                            MathF.Max(MathF.Abs(minPitch), MathF.Abs(maxPitch)),
                            MathF.Max(MathF.Abs(minYaw), MathF.Abs(maxYaw))));
                    sb.AppendLine(string.Create(inv, $"        pitch_constraint {minPitch:F1} {maxPitch:F1}"));
                    sb.AppendLine(string.Create(inv, $"        pitch_bounce {Math.Clamp(b.PhysBonePitchBounce, 0f, 1f):F2}"));
                    if (b.PhysBonePitchFriction > 0.01f)
                        sb.AppendLine(string.Create(inv, $"        pitch_friction {Math.Clamp(b.PhysBonePitchFriction, 0f, 50f):F1}"));
                    sb.AppendLine(string.Create(inv, $"        yaw_constraint {minYaw:F1} {maxYaw:F1}"));
                    sb.AppendLine(string.Create(inv, $"        yaw_bounce {Math.Clamp(b.PhysBoneYawBounce, 0f, 1f):F2}"));
                    if (b.PhysBoneYawFriction > 0.01f)
                        sb.AppendLine(string.Create(inv, $"        yaw_friction {Math.Clamp(b.PhysBoneYawFriction, 0f, 50f):F1}"));
                    sb.AppendLine(string.Create(inv, $"        angle_constraint {effAngle:F1}"));
                }
                else
                {
                    if (yawLimit < angleLimit - 0.5f)
                    {
                        sb.AppendLine(string.Create(inv, $"        pitch_constraint -{angleLimit:F1} {angleLimit:F1}"));
                        sb.AppendLine(string.Create(inv, $"        yaw_constraint -{yawLimit:F1} {yawLimit:F1}"));
                    }
                    sb.AppendLine(string.Create(inv, $"        angle_constraint {angleLimit:F1}"));
                }
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }
            if (jiggleCount > 0) sb.AppendLine();
        }

        // Standard DeclareSequences + base sequences + proportion trick
        // Note: DeclareSequences and $Sequence order must match official L4D2 update/pak01_dir.vpk survivor models 1:1.
        // For Francis (biker, ragdoll at vidx 13 + animHack/francis_AimMatrix_Rifle_Running/idle_axe_mdl)
        // and Louis (manager, ragdoll at vidx 10), the embedded QCI places ragdoll and local sequences at their exact vidx slots.
        sb.AppendLine($"$Sequence \"{surv.Codename}\" \"{manifest.ReferenceSmd}\" {{");
        sb.AppendLine("    fps 30");
        sb.AppendLine("    ikrule \"rhand\" release");
        sb.AppendLine("    ikrule \"lhand\" release");
        sb.AppendLine("    ikrule \"rfoot\" release");
        sb.AppendLine("    ikrule \"lfoot\" release");
        sb.AppendLine("    ikrule \"ikclip\" release");
        sb.AppendLine("}");
        sb.AppendLine();
        if (surv.Kind is not (SurvivorKind.Francis or SurvivorKind.Louis))
        {
            sb.AppendLine($"$Sequence \"ragdoll\" \"{manifest.ReferenceSmd}\" {{");
            sb.AppendLine("    fps 30");
            sb.AppendLine("    activity \"ACT_DIERAGDOLL\" 1");
            sb.AppendLine("    ikrule \"rhand\" release");
            sb.AppendLine("    ikrule \"lhand\" release");
            sb.AppendLine("    ikrule \"rfoot\" release");
            sb.AppendLine("    ikrule \"lfoot\" release");
            sb.AppendLine("    ikrule \"ikclip\" release");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        if (RequiresRootDeclareSequences(surv.Kind))
        {
            sb.AppendLine($"$Include \"{declareQciName}\"");
            sb.AppendLine();
        }
        sb.AppendLine($"$IncludeModel \"survivors/anim_{surv.AnimSet}.mdl\"");
        sb.AppendLine($"$IncludeModel \"survivors/gestures_{surv.AnimSet}.mdl\"");

        // Proportion trick via companion $IncludeModel placed LAST:
        // L4D2 CStudioHdr::CopyAutoplaySequences (datacache.dll) collects STUDIO_AUTOPLAY across all
        // virtualmodel_t $IncludeModel groups. Placing proportions in a companion MDL AFTER anim_* & gestures_*
        // guarantees zero sequence index shift vs official+vanilla AND zero collision with XDReanimsBase seq 923+.
        if (options.EnableProportionTrick)
        {
            string propRel = string.IsNullOrWhiteSpace(proportionsIncludeModelPath)
                ? BuildProportionsModelRelPath(surv.Kind, materialSubDir)
                : proportionsIncludeModelPath;
            sb.AppendLine($"$IncludeModel \"{propRel}\"");
        }
        sb.AppendLine();

        // Safe ragdoll collision joints (strictly no broken $jointcollide directives)
        sb.AppendLine($"$CollisionJoints \"{manifest.PhysicsSmd}\" {{");
        sb.AppendLine("    $mass 100");
        sb.AppendLine("    $inertia 10");
        sb.AppendLine("    $damping 0.05");
        sb.AppendLine("    $rotdamping 5");
        sb.AppendLine("    $rootbone \"ValveBiped.Bip01_Pelvis\"");
        sb.AppendLine("    $jointrotdamping \"ValveBiped.Bip01_Pelvis\" 3");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_Spine2\" 8");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Spine2\" x limit -15 15 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Spine2\" y limit -15 15 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Spine2\" z limit -20 25 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_Head1\" 4");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Head1\" x limit -30 30 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Head1\" y limit -25 25 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_Head1\" z limit -30 30 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_L_UpperArm\" 4");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" x limit -20 25 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" y limit -40 35 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_UpperArm\" z limit -80 30 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_L_Forearm\" 3");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" x limit -40 15 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" y limit 0 0 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Forearm\" z limit -120 10 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_R_UpperArm\" 4");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" x limit -20 25 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" y limit -35 40 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_UpperArm\" z limit -80 30 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_R_Forearm\" 3");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" x limit -15 40 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" y limit 0 0 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Forearm\" z limit -120 10 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_L_Thigh\" 6");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" x limit -25 25 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" y limit -20 20 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Thigh\" z limit -65 30 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_L_Calf\" 4");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" x limit -10 10 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" y limit -10 10 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_L_Calf\" z limit -10 115 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_R_Thigh\" 6");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" x limit -25 25 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" y limit -20 20 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Thigh\" z limit -65 30 0");
        sb.AppendLine("    $jointmassbias \"ValveBiped.Bip01_R_Calf\" 4");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" x limit -10 10 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" y limit -10 10 0");
        sb.AppendLine("    $jointconstrain \"ValveBiped.Bip01_R_Calf\" z limit -10 115 0");
        sb.AppendLine("}");

        return (sb.ToString(), jiggleCount);
    }

    public static string BuildViewmodelQcText(RetargetedModel model, string vmSmdName, string materialSubDir) =>
        BuildViewmodelQcText(model, [vmSmdName], materialSubDir);

    public static string BuildViewmodelQcText(
        RetargetedModel model,
        IReadOnlyList<string> vmSmdNames,
        string materialSubDir)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine($"$ModelName \"{model.Survivor.VArmsModelPath}\"");
        sb.AppendLine($"$CDMaterials \"{materialSubDir}\"");
        if (vmSmdNames.Count <= 1)
        {
            string singleName = vmSmdNames.Count == 1 ? vmSmdNames[0] : "v_arms.smd";
            sb.AppendLine($"$Body \"arms\" \"{singleName}\"");
        }
        else
        {
            for (int i = 0; i < vmSmdNames.Count; i++)
            {
                sb.AppendLine($"$Body \"arms_{i}\" \"{vmSmdNames[i]}\"");
            }
        }
        sb.AppendLine("$SurfaceProp \"flesh\"");
        sb.AppendLine("$Contents \"solid\"");
        sb.AppendLine("$MostlyOpaque");
        sb.AppendLine("$IllumPosition 0 0 -31");
        sb.AppendLine("$CBox 0 0 0 0 0 0");
        if (model.ViewmodelSkeleton is { Count: > 0 })
        {
            var seenBoneMerge = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bone in model.ViewmodelSkeleton)
            {
                if (!string.IsNullOrWhiteSpace(bone.Name) &&
                    bone.Name.StartsWith("ValveBiped.", StringComparison.OrdinalIgnoreCase) &&
                    seenBoneMerge.Add(bone.Name))
                {
                    sb.AppendLine($"$BoneMerge \"{bone.Name}\"");
                }
            }
        }
        string seqSmd = vmSmdNames.Count > 0 ? vmSmdNames[0] : "v_arms.smd";
        sb.AppendLine($"$Sequence \"idle\" \"{seqSmd}\" fps 30");
        return sb.ToString();
    }

    private static readonly string[] MandatoryAttachmentNames =
    [
        "eyes", "mouth", "survivor_light", "bleedout",
        "medkit", "pills", "molotov", "eholster",
        "pistol", "primary", "melee"
    ];

    private readonly record struct HitboxTemplate(
        int Group,
        string BoneName,
        string? ChildBoneName,
        Vector3 RefMin,
        Vector3 RefMax,
        bool IsPelvis = false);

    private static readonly HitboxTemplate[] StandardL4dHitboxes =
    [
        new(3, "ValveBiped.Bip01_Pelvis", "ValveBiped.Bip01_Spine1", new(-6f, -4.5f, -4.5f), new(6f, 4.5f, 4.5f), IsPelvis: true),
        new(6, "ValveBiped.Bip01_L_Thigh", "ValveBiped.Bip01_L_Calf", new(5f, -3.4f, -2.85f), new(19f, 2.6f, 2.15f)),
        new(6, "ValveBiped.Bip01_L_Calf", "ValveBiped.Bip01_L_Foot", new(0.5f, -1.5f, -2f), new(19.5f, 2.5f, 2f)),
        new(6, "ValveBiped.Bip01_L_Toe0", null, new(-3.5f, -0.5f, -1.35f), new(1.5f, 1.5f, 2.45f)),
        new(7, "ValveBiped.Bip01_R_Thigh", "ValveBiped.Bip01_R_Calf", new(5f, -3.4f, -2.85f), new(19f, 2.6f, 2.15f)),
        new(7, "ValveBiped.Bip01_R_Calf", "ValveBiped.Bip01_R_Foot", new(0.5f, -1.5f, -2f), new(19.5f, 2.5f, 2f)),
        new(7, "ValveBiped.Bip01_R_Toe0", null, new(-3.5f, -0.5f, -1.35f), new(1.5f, 1.5f, 2.45f)),
        new(3, "ValveBiped.Bip01_Spine1", "ValveBiped.Bip01_Spine2", new(-5f, -3f, -5.5f), new(5f, 5f, 5.5f)),
        new(2, "ValveBiped.Bip01_Spine2", "ValveBiped.Bip01_Spine4", new(-2.5f, -3.25f, -5.75f), new(11.5f, 5.25f, 5.75f)),
        new(1, "ValveBiped.Bip01_Neck1", "ValveBiped.Bip01_Head1", new(0f, -2f, -2f), new(4f, 2f, 2f)),
        new(1, "ValveBiped.Bip01_Head1", null, new(-0.8f, -3.8f, -3.05f), new(7.2f, 4.2f, 2.45f)),
        new(4, "ValveBiped.Bip01_L_UpperArm", "ValveBiped.Bip01_L_Forearm", new(0f, -1.9f, -1.8f), new(11f, 1.7f, 1.8f)),
        new(4, "ValveBiped.Bip01_L_Forearm", "ValveBiped.Bip01_L_Hand", new(0.5f, -1.5f, -1.5f), new(11.5f, 1.5f, 1.5f)),
        new(4, "ValveBiped.Bip01_L_Hand", "ValveBiped.Bip01_L_Finger2", new(1.06f, -1.29f, -2.15f), new(5.56f, 0.41f, 1.05f)),
        new(5, "ValveBiped.Bip01_R_UpperArm", "ValveBiped.Bip01_R_Forearm", new(0f, -1.9f, -1.8f), new(11f, 1.7f, 1.8f)),
        new(5, "ValveBiped.Bip01_R_Forearm", "ValveBiped.Bip01_R_Hand", new(0.5f, -1.5f, -1.5f), new(11.5f, 1.5f, 1.5f)),
        new(5, "ValveBiped.Bip01_R_Hand", "ValveBiped.Bip01_R_Finger2", new(1.06f, -1.29f, -2.15f), new(5.56f, 0.41f, 1.05f))
    ];

    private readonly record struct BoneLocalSurfaceBounds(
        bool Valid,
        Vector3 Min,
        Vector3 Max,
        int SampleCount);

    private sealed class AdaptiveRigMetrics
    {
        public Dictionary<string, SmdBone> PropByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SmdBone> RefByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, BoneLocalSurfaceBounds> BoneSurface { get; } = new(StringComparer.OrdinalIgnoreCase);
        public float HeightScale { get; set; } = 1.0f;
        public float TorsoScale { get; set; } = 1.0f;
        public float HeadScale { get; set; } = 1.0f;
        public float ShoulderWidthScale { get; set; } = 1.0f;
        public float HipWidthScale { get; set; } = 1.0f;
        public Vector3 EyePosition { get; set; } = new(0f, 0f, 68f);
        public Vector3 IllumPosition { get; set; } = new(-2.397f, 0.123f, 38.156f);
        public Vector3 BBoxMin { get; set; } = new(-13f, -13f, 0f);
        public Vector3 BBoxMax { get; set; } = new(13f, 13f, 72f);
        public bool HasHeadFrontSurface { get; set; }
        public float HeadFrontLocalY { get; set; } = -2.79f;
        public float HeadHeightInches { get; set; } = 7.5f;
        public bool HasBackSurface { get; set; }
        public float Spine4BackLocalY { get; set; } = -4.2f;
        public bool HasWaistSurface { get; set; }
        public float WaistHalfWidth { get; set; } = 6.2f;

        public float GetSegmentScale(string boneName, string? childName, float fallback)
        {
            if (childName is null) return fallback;
            if (PropByName.TryGetValue(boneName, out var pb) &&
                PropByName.TryGetValue(childName, out var pc) &&
                RefByName.TryGetValue(boneName, out var rb) &&
                RefByName.TryGetValue(childName, out var rc))
            {
                float refLen = Vector3.Distance(rb.WorldPosition, rc.WorldPosition);
                float propLen = Vector3.Distance(pb.WorldPosition, pc.WorldPosition);
                if (refLen > 0.25f && propLen > 0.15f)
                    return Math.Clamp(propLen / refLen, 0.45f, 1.45f);
            }
            return fallback;
        }
    }

    private static AdaptiveRigMetrics ComputeAdaptiveRigMetrics(RetargetedModel model)
    {
        var metrics = new AdaptiveRigMetrics();
        if (model.ProportionSkeleton.Count == 0)
            return metrics;

        if (model.ProportionSkeleton[0].WorldMatrix.M44 == 0f)
            SmdSkeletonParser.RecomputeWorldMatrices(model.ProportionSkeleton);
        if (model.ReferenceSkeleton.Count > 0 && model.ReferenceSkeleton[0].WorldMatrix.M44 == 0f)
            SmdSkeletonParser.RecomputeWorldMatrices(model.ReferenceSkeleton);

        foreach (var b in model.ProportionSkeleton)
            metrics.PropByName[b.Name] = b;
        foreach (var b in model.ReferenceSkeleton)
            metrics.RefByName[b.Name] = b;

        static float MeasureSkeletonHeight(Dictionary<string, SmdBone> map, float fallback)
        {
            if (!map.TryGetValue("ValveBiped.Bip01_Head1", out var head)) return fallback;
            float footZ = 0f;
            if (map.TryGetValue("ValveBiped.Bip01_L_Foot", out var lf) &&
                map.TryGetValue("ValveBiped.Bip01_R_Foot", out var rf))
                footZ = MathF.Min(lf.WorldPosition.Z, rf.WorldPosition.Z);
            else if (map.TryGetValue("ValveBiped.Bip01_Pelvis", out var pel))
                footZ = MathF.Max(0f, pel.WorldPosition.Z - 35f);
            float h = head.WorldPosition.Z - footZ;
            return h > 10f ? h : fallback;
        }

        float refSkelH = MeasureSkeletonHeight(metrics.RefByName, 57.0f);
        float propSkelH = MeasureSkeletonHeight(metrics.PropByName, refSkelH);
        metrics.HeightScale = Math.Clamp(propSkelH / refSkelH, 0.45f, 1.45f);

        float torsoSeg = metrics.GetSegmentScale("ValveBiped.Bip01_Pelvis", "ValveBiped.Bip01_Neck1", metrics.HeightScale);
        metrics.TorsoScale = Math.Clamp(0.65f * torsoSeg + 0.35f * metrics.HeightScale, 0.45f, 1.45f);

        float neckHeadSeg = metrics.GetSegmentScale("ValveBiped.Bip01_Neck1", "ValveBiped.Bip01_Head1", metrics.HeightScale);
        metrics.HeadScale = Math.Clamp(0.45f * neckHeadSeg + 0.55f * metrics.HeightScale, 0.50f, 1.40f);

        if (metrics.PropByName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out var pLA) &&
            metrics.PropByName.TryGetValue("ValveBiped.Bip01_R_UpperArm", out var pRA) &&
            metrics.RefByName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out var rLA) &&
            metrics.RefByName.TryGetValue("ValveBiped.Bip01_R_UpperArm", out var rRA))
        {
            float refW = Vector3.Distance(rLA.WorldPosition, rRA.WorldPosition);
            float propW = Vector3.Distance(pLA.WorldPosition, pRA.WorldPosition);
            metrics.ShoulderWidthScale = refW > 1f ? Math.Clamp(propW / refW, 0.45f, 1.45f) : metrics.TorsoScale;
        }
        else
        {
            metrics.ShoulderWidthScale = metrics.TorsoScale;
        }

        if (metrics.PropByName.TryGetValue("ValveBiped.Bip01_L_Thigh", out var pLT) &&
            metrics.PropByName.TryGetValue("ValveBiped.Bip01_R_Thigh", out var pRT) &&
            metrics.RefByName.TryGetValue("ValveBiped.Bip01_L_Thigh", out var rLT) &&
            metrics.RefByName.TryGetValue("ValveBiped.Bip01_R_Thigh", out var rRT))
        {
            float refW = Vector3.Distance(rLT.WorldPosition, rRT.WorldPosition);
            float propW = Vector3.Distance(pLT.WorldPosition, pRT.WorldPosition);
            metrics.HipWidthScale = refW > 1f ? Math.Clamp(propW / refW, 0.45f, 1.45f) : metrics.TorsoScale;
        }
        else
        {
            metrics.HipWidthScale = metrics.TorsoScale;
        }

        // Gather local surface samples for tracked bones + global world bounds
        var trackedIds = new Dictionary<int, string>();
        var invWorldByBoneId = new Dictionary<int, Matrix4x4>();
        foreach (var b in model.ProportionSkeleton)
        {
            if (b.Name.StartsWith("ValveBiped.Bip01_", StringComparison.OrdinalIgnoreCase))
            {
                if (Matrix4x4.Invert(b.WorldMatrix, out var invM))
                {
                    trackedIds[b.Id] = b.Name;
                    invWorldByBoneId[b.Id] = invM;
                }
            }
        }

        var boneSamplesX = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);
        var boneSamplesY = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);
        var boneSamplesZ = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);

        var worldXs = new List<float>(2048);
        var worldYs = new List<float>(2048);
        float worldMinZ = float.PositiveInfinity;
        float worldMaxZ = float.NegativeInfinity;

        int totalVerts = 0;
        foreach (var part in model.MeshParts)
        {
            if (part.ExportMode == PartExportMode.AlwaysVisible)
                totalVerts += part.Vertices.Count;
        }
        int stride = totalVerts > 24000 ? Math.Max(1, totalVerts / 12000) : 1;

        void AddSample(string boneName, Vector3 localPos)
        {
            if (!boneSamplesX.TryGetValue(boneName, out var lx))
            {
                lx = [];
                boneSamplesX[boneName] = lx;
                boneSamplesY[boneName] = [];
                boneSamplesZ[boneName] = [];
            }
            lx.Add(localPos.X);
            boneSamplesY[boneName].Add(localPos.Y);
            boneSamplesZ[boneName].Add(localPos.Z);
        }

        var headCoreY = new List<float>(256);
        var headCoreX = new List<float>(256);
        var spine4BackY = new List<float>(256);
        var waistAbsZ = new List<float>(256);

        Matrix4x4 invHead = Matrix4x4.Identity;
        bool hasHeadInv = metrics.PropByName.TryGetValue("ValveBiped.Bip01_Head1", out var headBone) &&
                          invWorldByBoneId.TryGetValue(headBone.Id, out invHead);
        Matrix4x4 invSpine4 = Matrix4x4.Identity;
        bool hasSpine4Inv = metrics.PropByName.TryGetValue("ValveBiped.Bip01_Spine4", out var spine4Bone) &&
                            invWorldByBoneId.TryGetValue(spine4Bone.Id, out invSpine4);
        Matrix4x4 invSpine = Matrix4x4.Identity;
        bool hasSpineInv = metrics.PropByName.TryGetValue("ValveBiped.Bip01_Spine", out var spineBone) &&
                           invWorldByBoneId.TryGetValue(spineBone.Id, out invSpine);

        foreach (var part in model.MeshParts)
        {
            if (part.ExportMode != PartExportMode.AlwaysVisible) continue;
            var verts = part.Vertices;
            for (int i = 0; i < verts.Count; i += stride)
            {
                var v = verts[i];
                if (!float.IsFinite(v.Position.X) || !float.IsFinite(v.Position.Y) || !float.IsFinite(v.Position.Z))
                    continue;

                worldXs.Add(v.Position.X);
                worldYs.Add(v.Position.Y);
                if (v.Position.Z < worldMinZ) worldMinZ = v.Position.Z;
                if (v.Position.Z > worldMaxZ) worldMaxZ = v.Position.Z;

                int domBone = v.Bone0;
                float domWeight = v.Weight0;
                if (v.LinkCount >= 2 && v.Weight1 > domWeight) { domBone = v.Bone1; domWeight = v.Weight1; }
                if (v.LinkCount >= 3 && v.Weight2 > domWeight) { domBone = v.Bone2; domWeight = v.Weight2; }

                if (domWeight < 0.35f || !trackedIds.TryGetValue(domBone, out var bName))
                    continue;

                Vector3 lp = Vector3.Transform(v.Position, invWorldByBoneId[domBone]);
                AddSample(bName, lp);

                if (hasHeadInv && bName.Equals("ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
                {
                    // Filter out long trailing hair far below/behind skull when measuring front face depth
                    if (lp.X >= -1.0f * metrics.HeadScale && lp.X <= 10.5f * metrics.HeadScale &&
                        MathF.Abs(lp.Z) <= 5.0f * metrics.HeadScale &&
                        lp.Y >= -7.5f * metrics.HeadScale && lp.Y <= 7.5f * metrics.HeadScale)
                    {
                        headCoreX.Add(lp.X);
                        headCoreY.Add(lp.Y);
                    }
                }
                else if (hasSpine4Inv &&
                         (bName.Equals("ValveBiped.Bip01_Spine4", StringComparison.OrdinalIgnoreCase) ||
                          bName.Equals("ValveBiped.Bip01_Spine2", StringComparison.OrdinalIgnoreCase)))
                {
                    Vector3 s4p = bName.Equals("ValveBiped.Bip01_Spine4", StringComparison.OrdinalIgnoreCase)
                        ? lp
                        : Vector3.Transform(v.Position, invSpine4);
                    // Spine4 local -Y is back; keep torso core band so long capes/skirts don't skew back depth
                    if (s4p.X >= -7.0f * metrics.TorsoScale && s4p.X <= 6.0f * metrics.TorsoScale &&
                        MathF.Abs(s4p.Z) <= 6.5f * metrics.ShoulderWidthScale &&
                        s4p.Y <= 1.0f && s4p.Y >= -9.0f * metrics.TorsoScale)
                    {
                        spine4BackY.Add(s4p.Y);
                    }
                }
                else if (hasSpineInv &&
                         (bName.Equals("ValveBiped.Bip01_Spine", StringComparison.OrdinalIgnoreCase) ||
                          bName.Equals("ValveBiped.Bip01_Pelvis", StringComparison.OrdinalIgnoreCase)))
                {
                    Vector3 sp = bName.Equals("ValveBiped.Bip01_Spine", StringComparison.OrdinalIgnoreCase)
                        ? lp
                        : Vector3.Transform(v.Position, invSpine);
                    if (sp.X >= -6.0f * metrics.TorsoScale && sp.X <= 5.0f * metrics.TorsoScale &&
                        MathF.Abs(sp.Z) <= 12.0f * metrics.HipWidthScale)
                    {
                        waistAbsZ.Add(MathF.Abs(sp.Z));
                    }
                }
            }
        }

        static float Quantile(List<float> list, float q)
        {
            list.Sort();
            int idx = Math.Clamp((int)MathF.Round((list.Count - 1) * q), 0, list.Count - 1);
            return list[idx];
        }

        foreach (var (bName, xs) in boneSamplesX)
        {
            if (xs.Count < 4) continue;
            var ys = boneSamplesY[bName];
            var zs = boneSamplesZ[bName];
            metrics.BoneSurface[bName] = new BoneLocalSurfaceBounds(
                true,
                new Vector3(Quantile(xs, 0.05f), Quantile(ys, 0.05f), Quantile(zs, 0.05f)),
                new Vector3(Quantile(xs, 0.95f), Quantile(ys, 0.95f), Quantile(zs, 0.95f)),
                xs.Count);
        }

        if (headCoreY.Count >= 6)
        {
            // Head1 local -Y is character front face
            float frontY = Quantile(headCoreY, 0.05f);
            metrics.HeadFrontLocalY = Math.Clamp(frontY, -6.0f * metrics.HeadScale, -1.5f * metrics.HeadScale);
            metrics.HasHeadFrontSurface = true;
            float headTop = Quantile(headCoreX, 0.95f);
            metrics.HeadHeightInches = Math.Clamp(headTop, 4.0f * metrics.HeadScale, 11.0f * metrics.HeadScale);
        }
        else
        {
            metrics.HeadFrontLocalY = -2.79f * metrics.HeadScale;
            metrics.HeadHeightInches = 7.2f * metrics.HeadScale;
        }

        if (spine4BackY.Count >= 6)
        {
            // Spine4 local -Y is character back surface
            float backY = Quantile(spine4BackY, 0.08f);
            metrics.Spine4BackLocalY = Math.Clamp(backY, -6.5f * metrics.TorsoScale, -1.5f * metrics.TorsoScale);
            metrics.HasBackSurface = true;
        }
        else
        {
            metrics.Spine4BackLocalY = -4.2f * metrics.TorsoScale;
        }

        if (waistAbsZ.Count >= 6)
        {
            float halfW = Quantile(waistAbsZ, 0.90f);
            metrics.WaistHalfWidth = Math.Clamp(halfW, 2.8f * metrics.HipWidthScale, 9.0f * metrics.HipWidthScale);
            metrics.HasWaistSurface = true;
        }
        else
        {
            metrics.WaistHalfWidth = 6.2f * metrics.HipWidthScale;
        }

        // Compute adaptive $EyePosition from Head1 world position + adaptive eye local offset
        Vector3 eyeLocalOffset = ComputeAdaptiveAttachmentOffset("eyes", "ValveBiped.Bip01_Head1", new Vector3(4.04f, -2.79f, 0.06f), metrics);
        float eyeZ;
        if (metrics.PropByName.TryGetValue("ValveBiped.Bip01_Head1", out var hBone))
        {
            Vector3 eyeWorld = Vector3.Transform(eyeLocalOffset, hBone.WorldMatrix);
            eyeZ = Math.Clamp(eyeWorld.Z, 24f, 84f);
        }
        else
        {
            eyeZ = Math.Clamp(68f * metrics.HeightScale, 24f, 84f);
        }
        metrics.EyePosition = new Vector3(0f, 0f, eyeZ);

        // Compute adaptive $BBox
        float estimatedTopZ = metrics.PropByName.TryGetValue("ValveBiped.Bip01_Head1", out var hbTop)
            ? hbTop.WorldPosition.Z + metrics.HeadHeightInches
            : 72f * metrics.HeightScale;

        if (worldXs.Count >= 12 && !float.IsInfinity(worldMinZ))
        {
            float minX = Math.Clamp(Quantile(worldXs, 0.02f) - 1.5f, -22f, -6f);
            float maxX = Math.Clamp(Quantile(worldXs, 0.98f) + 1.5f, 6f, 22f);
            float minY = Math.Clamp(Quantile(worldYs, 0.02f) - 1.5f, -22f, -6f);
            float maxY = Math.Clamp(Quantile(worldYs, 0.98f) + 1.5f, 6f, 22f);
            float minZ = Math.Clamp(MathF.Min(0f, worldMinZ), -4f, 0f);
            float maxZ = Math.Clamp(MathF.Max(worldMaxZ, estimatedTopZ), 28f, 96f);
            metrics.BBoxMin = new Vector3(minX, minY, minZ);
            metrics.BBoxMax = new Vector3(maxX, maxY, maxZ);
        }
        else
        {
            float xyHalf = Math.Clamp(13f * MathF.Sqrt(metrics.HeightScale), 7.5f, 18f);
            metrics.BBoxMin = new Vector3(-xyHalf, -xyHalf, 0f);
            metrics.BBoxMax = new Vector3(xyHalf, xyHalf, Math.Clamp(estimatedTopZ, 28f, 96f));
        }

        // Compute adaptive $IllumPosition at torso center
        if (metrics.PropByName.TryGetValue("ValveBiped.Bip01_Spine2", out var s2Bone) &&
            metrics.PropByName.TryGetValue("ValveBiped.Bip01_Pelvis", out var pelBone))
        {
            Vector3 mid = Vector3.Lerp(pelBone.WorldPosition, s2Bone.WorldPosition, 0.55f);
            metrics.IllumPosition = new Vector3(mid.X, mid.Y, Math.Clamp(mid.Z, 12f, 60f));
        }
        else
        {
            metrics.IllumPosition = new Vector3(
                0.5f * (metrics.BBoxMin.X + metrics.BBoxMax.X),
                0.5f * (metrics.BBoxMin.Y + metrics.BBoxMax.Y),
                0.52f * metrics.BBoxMax.Z);
        }

        return metrics;
    }

    private static Vector3 ComputeAdaptiveAttachmentOffset(
        string name,
        string boneName,
        Vector3 refOffset,
        AdaptiveRigMetrics metrics)
    {
        if (refOffset.LengthSquared() < 1e-6f)
            return Vector3.Zero;

        string lower = name.ToLowerInvariant();
        switch (lower)
        {
            case "eyes":
            {
                float eyeUp = metrics.HasHeadFrontSurface
                    ? Math.Clamp(0.50f * (refOffset.X * metrics.HeadScale + 0.52f * metrics.HeadHeightInches), 1.6f, 6.2f)
                    : refOffset.X * metrics.HeadScale;
                float eyeFrontY = metrics.HasHeadFrontSurface
                    ? metrics.HeadFrontLocalY
                    : refOffset.Y * metrics.HeadScale;
                return new Vector3(eyeUp, eyeFrontY, refOffset.Z * metrics.HeadScale);
            }
            case "mouth":
            {
                float mouthUp = Math.Clamp(refOffset.X * metrics.HeadScale, 0.25f, 2.5f);
                float mouthFrontY = metrics.HasHeadFrontSurface
                    ? Math.Clamp(metrics.HeadFrontLocalY - 0.55f * metrics.HeadScale, -6.8f * metrics.HeadScale, -1.8f * metrics.HeadScale)
                    : refOffset.Y * metrics.HeadScale;
                return new Vector3(mouthUp, mouthFrontY, refOffset.Z * metrics.HeadScale);
            }
            case "forward":
            case "cigarette":
            {
                float frontY = metrics.HasHeadFrontSurface
                    ? Math.Clamp(metrics.HeadFrontLocalY - 0.25f * metrics.HeadScale, -6.5f * metrics.HeadScale, -1.5f * metrics.HeadScale)
                    : refOffset.Y * metrics.HeadScale;
                return new Vector3(refOffset.X * metrics.HeadScale, frontY, refOffset.Z * metrics.HeadScale);
            }
            case "medkit":
            case "primary":
            case "melee":
            {
                float backPad = lower switch
                {
                    "medkit" => 0.85f * metrics.TorsoScale,
                    "melee" => 0.65f * metrics.TorsoScale,
                    _ => 0.45f * metrics.TorsoScale
                };
                float backY = metrics.HasBackSurface
                    ? Math.Clamp(metrics.Spine4BackLocalY - backPad, -7.2f * metrics.TorsoScale, -1.9f * metrics.TorsoScale)
                    : refOffset.Y * metrics.TorsoScale;
                return new Vector3(
                    refOffset.X * metrics.TorsoScale,
                    backY,
                    refOffset.Z * metrics.ShoulderWidthScale);
            }
            case "molotov":
            case "pills":
            case "grenade":
            {
                float signZ = refOffset.Z >= 0f ? 1f : -1f;
                float sideZ = metrics.HasWaistSurface
                    ? signZ * Math.Clamp(metrics.WaistHalfWidth + 0.65f * metrics.HeightScale, 3.0f, 9.5f)
                    : refOffset.Z * metrics.HipWidthScale;
                float depthScale = MathF.Min(metrics.TorsoScale, metrics.HipWidthScale);
                return new Vector3(
                    refOffset.X * metrics.TorsoScale,
                    refOffset.Y * depthScale,
                    sideZ);
            }
            case "pistol":
            case "eholster":
            {
                bool isLeft = boneName.Contains("_L_", StringComparison.OrdinalIgnoreCase);
                string calfName = isLeft ? "ValveBiped.Bip01_L_Calf" : "ValveBiped.Bip01_R_Calf";
                float thighScale = metrics.GetSegmentScale(boneName, calfName, metrics.HeightScale);
                float signZ = refOffset.Z >= 0f ? 1f : -1f;
                float sideZ;
                if (metrics.BoneSurface.TryGetValue(boneName, out var tb) && tb.Valid)
                {
                    float outerZ = signZ > 0f ? MathF.Max(1.5f, tb.Max.Z) : MathF.Max(1.5f, -tb.Min.Z);
                    sideZ = signZ * Math.Clamp(outerZ + 0.45f * thighScale, 2.0f, 6.5f);
                }
                else
                {
                    sideZ = refOffset.Z * thighScale;
                }
                return new Vector3(refOffset.X * thighScale, refOffset.Y * thighScale, sideZ);
            }
            case "bleedout":
                return refOffset * metrics.HeightScale;
            case "survivor_light":
                return new Vector3(
                    refOffset.X * metrics.TorsoScale,
                    refOffset.Y * Math.Clamp(metrics.HeightScale, 0.70f, 1.15f),
                    refOffset.Z * metrics.TorsoScale);
            case "lfoot":
            case "rfoot":
                return refOffset * metrics.HeightScale;
            case "attach_l_shoulderbladeaim":
            case "attach_r_shoulderbladeaim":
                return new Vector3(
                    refOffset.X * metrics.TorsoScale,
                    refOffset.Y * metrics.TorsoScale,
                    refOffset.Z * metrics.ShoulderWidthScale);
            default:
                return refOffset * metrics.HeightScale;
        }
    }

    public readonly record struct ResolvedAttachment(
        string Name,
        string BoneName,
        Vector3 LocalOffset,
        Vector3 RotateAngles);

    public static List<ResolvedAttachment> ResolveAdaptiveAttachments(RetargetedModel model)
    {
        var metrics = ComputeAdaptiveRigMetrics(model);
        var surv = model.Survivor;
        var result = new List<ResolvedAttachment>(surv.Attachments.Length + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectFromMacro(string macroLine)
        {
            if (SurvivorTemplateCatalog.TryParseAttachmentMacro(macroLine, out var parsed) && seen.Add(parsed.Name))
            {
                Vector3 adapted = ComputeAdaptiveAttachmentOffset(parsed.Name, parsed.BoneName, parsed.LocalOffset, metrics);
                result.Add(new ResolvedAttachment(parsed.Name, parsed.BoneName, adapted, parsed.RotateAngles));
            }
        }

        foreach (var raw in surv.Attachments)
            CollectFromMacro(raw);

        foreach (var mandatory in MandatoryAttachmentNames)
        {
            if (!seen.Contains(mandatory) && SurvivorTemplateCatalog.TryGetAttachmentMacro(surv.Kind, mandatory, out var macro))
                CollectFromMacro(macro);
        }

        return result;
    }

    private static List<string> BuildAdaptiveAttachments(SurvivorTemplateInfo surv, AdaptiveRigMetrics metrics)
    {
        var inv = CultureInfo.InvariantCulture;
        var result = new List<string>(surv.Attachments.Length + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void EmitFromMacro(string macroLine)
        {
            if (SurvivorTemplateCatalog.TryParseAttachmentMacro(macroLine, out var parsed))
            {
                if (!seen.Add(parsed.Name)) return;
                Vector3 adapted = ComputeAdaptiveAttachmentOffset(parsed.Name, parsed.BoneName, parsed.LocalOffset, metrics);
                result.Add(string.Create(inv,
                    $"$Attachment \"{parsed.Name}\" \"{parsed.BoneName}\" {adapted.X:F2} {adapted.Y:F2} {adapted.Z:F2} rotate {parsed.RotateAngles.X:F2} {parsed.RotateAngles.Y:F2} {parsed.RotateAngles.Z:F2}"));
            }
            else
            {
                result.Add(macroLine);
            }
        }

        foreach (var raw in surv.Attachments)
            EmitFromMacro(raw);

        // Guarantee all 11 mandatory L4D2 attachments are always emitted
        foreach (var mandatory in MandatoryAttachmentNames)
        {
            if (!seen.Contains(mandatory) && SurvivorTemplateCatalog.TryGetAttachmentMacro(surv.Kind, mandatory, out var macro))
                EmitFromMacro(macro);
        }

        return result;
    }

    private static List<string> BuildAdaptiveHitboxes(AdaptiveRigMetrics metrics)
    {
        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>(StandardL4dHitboxes.Length);

        foreach (var hb in StandardL4dHitboxes)
        {
            float segScale = metrics.GetSegmentScale(hb.BoneName, hb.ChildBoneName, metrics.HeightScale);
            float girthScale = Math.Clamp(MathF.Sqrt(segScale * metrics.HeightScale), 0.50f, 1.35f);

            Vector3 min, max;
            if (hb.IsPelvis)
            {
                min = new Vector3(hb.RefMin.X * metrics.HipWidthScale, hb.RefMin.Y * metrics.TorsoScale, hb.RefMin.Z * girthScale);
                max = new Vector3(hb.RefMax.X * metrics.HipWidthScale, hb.RefMax.Y * metrics.TorsoScale, hb.RefMax.Z * girthScale);
            }
            else if (hb.BoneName.Equals("ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase))
            {
                min = new Vector3(hb.RefMin.X * metrics.HeadScale, hb.RefMin.Y * metrics.HeadScale, hb.RefMin.Z * metrics.HeadScale);
                max = new Vector3(hb.RefMax.X * metrics.HeadScale, hb.RefMax.Y * metrics.HeadScale, hb.RefMax.Z * metrics.HeadScale);
            }
            else if (hb.BoneName.Equals("ValveBiped.Bip01_Spine1", StringComparison.OrdinalIgnoreCase) ||
                     hb.BoneName.Equals("ValveBiped.Bip01_Spine2", StringComparison.OrdinalIgnoreCase))
            {
                float widthScale = hb.BoneName.Contains("Spine2", StringComparison.OrdinalIgnoreCase)
                    ? metrics.ShoulderWidthScale
                    : metrics.HipWidthScale;
                min = new Vector3(hb.RefMin.X * metrics.TorsoScale, hb.RefMin.Y * girthScale, hb.RefMin.Z * widthScale);
                max = new Vector3(hb.RefMax.X * metrics.TorsoScale, hb.RefMax.Y * girthScale, hb.RefMax.Z * widthScale);
            }
            else
            {
                min = new Vector3(hb.RefMin.X * segScale, hb.RefMin.Y * girthScale, hb.RefMin.Z * girthScale);
                max = new Vector3(hb.RefMax.X * segScale, hb.RefMax.Y * girthScale, hb.RefMax.Z * girthScale);
            }

            // Softly blend toward measured bone-local surface bounds when available so hitboxes hug actual silhouette
            if (metrics.BoneSurface.TryGetValue(hb.BoneName, out var surf) && surf.Valid && surf.SampleCount >= 8)
            {
                Vector3 clampedSurfMin = new(
                    Math.Clamp(surf.Min.X, min.X * 1.4f - 1.5f, max.X - 0.8f),
                    Math.Clamp(surf.Min.Y, min.Y * 1.4f - 1.5f, max.Y - 0.8f),
                    Math.Clamp(surf.Min.Z, min.Z * 1.4f - 1.5f, max.Z - 0.8f));
                Vector3 clampedSurfMax = new(
                    Math.Clamp(surf.Max.X, min.X + 0.8f, max.X * 1.4f + 1.5f),
                    Math.Clamp(surf.Max.Y, min.Y + 0.8f, max.Y * 1.4f + 1.5f),
                    Math.Clamp(surf.Max.Z, min.Z + 0.8f, max.Z * 1.4f + 1.5f));
                min = Vector3.Lerp(min, clampedSurfMin, 0.35f);
                max = Vector3.Lerp(max, clampedSurfMax, 0.35f);
            }

            // Guarantee strictly non-degenerate positive extents on every axis
            static void EnsureMinSpan(ref float lo, ref float hi, float minSpan)
            {
                if (hi - lo < minSpan)
                {
                    float mid = 0.5f * (lo + hi);
                    lo = mid - 0.5f * minSpan;
                    hi = mid + 0.5f * minSpan;
                }
            }
            float minSpan = 1.2f * Math.Clamp(metrics.HeightScale, 0.5f, 1.0f);
            EnsureMinSpan(ref min.X, ref max.X, minSpan);
            EnsureMinSpan(ref min.Y, ref max.Y, minSpan);
            EnsureMinSpan(ref min.Z, ref max.Z, minSpan);

            lines.Add(string.Create(inv,
                $"$HBox {hb.Group} \"{hb.BoneName}\" {min.X:F2} {min.Y:F2} {min.Z:F2} {max.X:F2} {max.Y:F2} {max.Z:F2}"));
        }

        return lines;
    }

    private static bool IsLegAttached(SmdBone bone, IReadOnlyList<SmdBone> skeleton)
    {
        int cur = bone.ParentId;
        int guard = 0;
        while (cur >= 0 && cur < skeleton.Count && guard++ < skeleton.Count)
        {
            string name = skeleton[cur].Name;
            if (name.StartsWith("ValveBiped.", StringComparison.OrdinalIgnoreCase))
            {
                return name.EndsWith("_Thigh", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Calf", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Foot", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Toe0", StringComparison.OrdinalIgnoreCase);
            }
            cur = skeleton[cur].ParentId;
        }
        return false;
    }

    private static bool IsLowerLimbOrPelvisAttached(SmdBone bone, IReadOnlyList<SmdBone> skeleton)
    {
        int cur = bone.ParentId;
        int guard = 0;
        while (cur >= 0 && cur < skeleton.Count && guard++ < skeleton.Count)
        {
            string name = skeleton[cur].Name;
            if (name.StartsWith("ValveBiped.", StringComparison.OrdinalIgnoreCase))
            {
                return name.Equals("ValveBiped.Bip01_Pelvis", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Thigh", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Calf", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Foot", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("_Toe0", StringComparison.OrdinalIgnoreCase);
            }
            cur = skeleton[cur].ParentId;
        }
        return false;
    }
}
