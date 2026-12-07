using System.Numerics;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.SourceEngine;

public sealed class EvaluatedSkeletonPose
{
    public string SequenceName { get; init; } = string.Empty;
    public Matrix4x4[] BoneWorldMatrices { get; init; } = [];
    public Matrix4x4[] BoneSkinMatrices { get; init; } = [];
    public DualQuaternion[] BoneSkinDualQuaternions { get; init; } = [];
    public Dictionary<string, Matrix4x4> WorldByBoneName { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGetWeaponBoneWorld(out Matrix4x4 world) =>
        WorldByBoneName.TryGetValue("ValveBiped.weapon_bone", out world);

    public bool TryGetLeftWeaponBoneWorld(out Matrix4x4 world) =>
        WorldByBoneName.TryGetValue("ValveBiped.L_weapon_bone", out world);
}

/// <summary>
/// Evaluates a RetargetedModel under a Source Engine animation pose by strictly applying
/// Source's $proportiontrick predelta math (a_proportions = custom_proportions_pose - reference_vanilla)
/// on top of the animation sequence frame, then computing forward kinematics & DQS skinning matrices.
/// </summary>
public static class SourcePoseEvaluator
{
    public static EvaluatedSkeletonPose EvaluateClipPoseAtTime(
        RetargetedModel model,
        PreviewPoseKind poseKind,
        float timeSeconds,
        string? l4d2Dir = null,
        bool enableProportionTrick = true)
    {
        var localPoses = BuiltinPoseLibrary.EvaluateClipPoseAtTime(model.Survivor.Kind, poseKind, timeSeconds, l4d2Dir);
        if (localPoses is null || localPoses.Count == 0)
        {
            return EvaluatePose(model, new Dictionary<string, SourceBonePose>(), "BindPose", enableProportionTrick: false);
        }

        return EvaluatePose(
            model,
            localPoses,
            $"{poseKind}@{timeSeconds:F2}s",
            enableProportionTrick: enableProportionTrick);
    }

    public static EvaluatedSkeletonPose EvaluatePose(
        RetargetedModel model,
        IReadOnlyDictionary<string, SourceBonePose> animLocalPoses,
        string sequenceName = "custom",
        bool enableProportionTrick = true,
        SourceJiggleBoneSimulator? jiggleSimulator = null,
        float deltaTimeSeconds = 0f)
    {
        var propBones = model.ProportionSkeleton;
        var refBones = model.ReferenceSkeleton;
        var refByName = refBones.ToDictionary(b => b.Name, StringComparer.OrdinalIgnoreCase);

        int count = propBones.Count;
        var localMats = new Matrix4x4[count];
        var posedWorld = new Matrix4x4[count];
        var skinMatrices = new Matrix4x4[count];
        var skinDqs = new DualQuaternion[count];
        var result = new EvaluatedSkeletonPose
        {
            SequenceName = sequenceName,
            BoneWorldMatrices = posedWorld,
            BoneSkinMatrices = skinMatrices,
            BoneSkinDualQuaternions = skinDqs
        };

        var propIndexByName = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
        bool hasCompiledDeltas = model.CompiledProportionDeltas.Count > 0;

        for (int i = 0; i < count; i++)
        {
            var pb = propBones[i];
            propIndexByName[pb.Name] = i;
            Matrix4x4 localMat;

            if (animLocalPoses.TryGetValue(pb.Name, out var animPose))
            {
                Vector3 finalLocalPos = animPose.LocalPosition;
                Quaternion finalLocalRot = animPose.LocalRotation;

                if (enableProportionTrick)
                {
                    if (hasCompiledDeltas && model.CompiledProportionDeltas.TryGetValue(pb.Name, out var compiledDelta))
                    {
                        finalLocalPos += compiledDelta.LocalPosition;
                        finalLocalRot = Quaternion.Normalize(finalLocalRot * compiledDelta.LocalRotation);
                    }
                    else if (refByName.TryGetValue(pb.Name, out var rb))
                    {
                        // Source a_proportions predelta:
                        // final_pos = anim_pos + (prop_pos - ref_pos)
                        // final_rot = anim_rot * (conj(ref_rot) * prop_rot)
                        finalLocalPos += (pb.LocalPosition - rb.LocalPosition);

                        var refRotMat = SourceMath.ExtractRotationMatrix(rb.LocalMatrix);
                        var propRotMat = SourceMath.ExtractRotationMatrix(pb.LocalMatrix);
                        Quaternion refQ = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(refRotMat));
                        Quaternion propQ = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(propRotMat));
                        Quaternion deltaQ = Quaternion.Normalize(Quaternion.Conjugate(refQ) * propQ);
                        finalLocalRot = Quaternion.Normalize(finalLocalRot * deltaQ);
                    }
                }

                localMat = Matrix4x4.CreateFromQuaternion(finalLocalRot);
                localMat.M41 = finalLocalPos.X;
                localMat.M42 = finalLocalPos.Y;
                localMat.M43 = finalLocalPos.Z;
                localMat.M44 = 1.0f;
            }
            else
            {
                // Auxiliary / jiggle bone: preserve its bind-pose local transform relative to parent
                localMat = pb.LocalMatrix;
            }

            localMats[i] = localMat;
            posedWorld[i] = pb.ParentId >= 0 && pb.ParentId < i
                ? localMat * posedWorld[pb.ParentId]
                : localMat;
        }

        // Two-Bone IK for left arm when holding two-handed weapons (matches vanilla survivor's L_Hand grip on weapon_bone)
        if (enableProportionTrick && animLocalPoses.Count > 0)
        {
            ApplyLeftArmWeaponTwoBoneIk(refBones, propBones, propIndexByName, animLocalPoses, localMats, posedWorld);
        }

        // Evaluate active Unity/VRC bone constraints (Parent, Position, Rotation) in topological order
        if (model.BoneConstraints.Count > 0)
        {
            ApplyBoneConstraints(model.BoneConstraints, propBones, localMats, posedWorld);
        }

        // Evaluate Source Engine Procedural Bones (STUDIO_PROC_QUATINTERP & STUDIO_PROC_AXISINTERP)
        // in topological order, matching Valve SDK CalcBoneQuatInterp / CalcBoneAxisInterp.
        if (model.ProceduralBones.Count > 0)
        {
            ApplyProceduralHelperBones(model.ProceduralBones, propBones, localMats, posedWorld);
        }

        // Evaluate Source Engine JiggleBone (STUDIO_PROC_JIGGLE = 5) spring-damper physics if a simulator is supplied
        if (jiggleSimulator is not null)
        {
            jiggleSimulator.Step(propBones, model.ProceduralBones, localMats, posedWorld, deltaTimeSeconds);
        }

        for (int i = 0; i < count; i++)
        {
            var pb = propBones[i];
            Matrix4x4.Invert(pb.WorldMatrix, out var invBind);
            skinMatrices[i] = invBind * posedWorld[i];
            skinDqs[i] = DualQuaternion.FromRigidMatrix(skinMatrices[i]);
            result.WorldByBoneName[pb.Name] = posedWorld[i];
        }

        return result;
    }

    /// <summary>
    /// Evaluates Valve SDK STUDIO_PROC_QUATINTERP (2) and STUDIO_PROC_AXISINTERP (1) procedural helper bones
    /// (e.g. ValveBiped.Bip01_L/R_Ulna, Wrist, Elbow, Knee, Bicep, hlp_*) in topological parent-child order.
    /// </summary>
    public static void ApplyProceduralHelperBones(
        IReadOnlyList<SourceMdlBone> mdlBones,
        IReadOnlyList<SmdBone> propBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld)
    {
        int count = Math.Min(mdlBones.Count, propBones.Count);
        Span<float> w = stackalloc float[6];
        for (int i = 0; i < count; i++)
        {
            var mb = mdlBones[i];
            if (mb.ProcType == StudioProcType.QuatInterp && mb.QuatInterp is { Triggers.Length: > 0 } qi)
            {
                int ctrl = qi.ControlBoneId;
                if ((uint)ctrl >= (uint)count) continue;

                Quaternion qCtrl = Quaternion.Normalize(
                    Quaternion.CreateFromRotationMatrix(SourceMath.ExtractRotationMatrix(localMats[ctrl])));

                var (pos, rot) = EvaluateQuatInterp(qi, qCtrl, mb.LocalPosition, mb.LocalQuaternion);
                Matrix4x4 lm = Matrix4x4.CreateFromQuaternion(rot);
                lm.M41 = pos.X;
                lm.M42 = pos.Y;
                lm.M43 = pos.Z;
                lm.M44 = 1.0f;
                localMats[i] = lm;

                int pid = propBones[i].ParentId;
                posedWorld[i] = (pid >= 0 && pid < i) ? lm * posedWorld[pid] : lm;
                PropagateDescendants(propBones, localMats, posedWorld, i);
            }
            else if (mb.ProcType == StudioProcType.AxisInterp && mb.AxisInterp is { } ai)
            {
                int ctrl = ai.ControlBoneId;
                if ((uint)ctrl >= (uint)count) continue;

                Matrix4x4 ctrlRot = SourceMath.ExtractRotationMatrix(localMats[ctrl]);
                Vector3 axisVec = ai.Axis switch
                {
                    0 => new Vector3(ctrlRot.M11, ctrlRot.M12, ctrlRot.M13),
                    1 => new Vector3(ctrlRot.M21, ctrlRot.M22, ctrlRot.M23),
                    _ => new Vector3(ctrlRot.M31, ctrlRot.M32, ctrlRot.M33)
                };

                w[0] = MathF.Max(0f, axisVec.X);
                w[1] = MathF.Max(0f, -axisVec.X);
                w[2] = MathF.Max(0f, axisVec.Y);
                w[3] = MathF.Max(0f, -axisVec.Y);
                w[4] = MathF.Max(0f, axisVec.Z);
                w[5] = MathF.Max(0f, -axisVec.Z);

                float total = w[0] + w[1] + w[2] + w[3] + w[4] + w[5];
                if (total <= 1e-6f) continue;

                Vector3 posAccum = Vector3.Zero;
                Quaternion qAccum = default;
                Quaternion refQ = Quaternion.Identity;
                bool hasRef = false;
                for (int k = 0; k < 6; k++)
                {
                    float wk = w[k] / total;
                    if (wk <= 1e-6f) continue;
                    posAccum += ai.Pos[k] * wk;
                    Quaternion qk = ai.Quat[k];
                    if (!hasRef)
                    {
                        refQ = qk;
                        qAccum = qk * wk;
                        hasRef = true;
                    }
                    else
                    {
                        float sign = Quaternion.Dot(refQ, qk) < 0f ? -1f : 1f;
                        qAccum += qk * (sign * wk);
                    }
                }

                Quaternion finalQ = qAccum.LengthSquared() > 1e-10f ? Quaternion.Normalize(qAccum) : mb.LocalQuaternion;
                Matrix4x4 lm = Matrix4x4.CreateFromQuaternion(finalQ);
                lm.M41 = posAccum.X;
                lm.M42 = posAccum.Y;
                lm.M43 = posAccum.Z;
                lm.M44 = 1.0f;
                localMats[i] = lm;

                int pid = propBones[i].ParentId;
                posedWorld[i] = (pid >= 0 && pid < i) ? lm * posedWorld[pid] : lm;
                PropagateDescendants(propBones, localMats, posedWorld, i);
            }
        }
    }

    /// <summary>
    /// Pure Valve SDK CalcBoneQuatInterp math: blends trigger (pos, quat) pairs weighted by
    /// <c>max(0, 1 - 2 * acos(|dot(qControl, trigger)|) * inv_tolerance)</c>.
    /// </summary>
    public static (Vector3 Position, Quaternion Rotation) EvaluateQuatInterp(
        SourceMdlQuatInterpBone qi,
        Quaternion controlLocalRot,
        Vector3 basePos,
        Quaternion baseQuat)
    {
        Vector3 posAccum = Vector3.Zero;
        Quaternion qAccum = default;
        Quaternion refQ = Quaternion.Identity;
        bool hasRef = false;
        float totalWeight = 0f;

        for (int t = 0; t < qi.Triggers.Length; t++)
        {
            var trig = qi.Triggers[t];
            float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(controlLocalRot, trig.Trigger)), 0f, 1f);
            float angle = 2.0f * MathF.Acos(dot);
            float w = 1.0f - angle * trig.InvTolerance;
            if (w <= 0f) continue;

            posAccum += trig.Pos * w;
            if (!hasRef)
            {
                refQ = trig.Quat;
                qAccum = trig.Quat * w;
                hasRef = true;
            }
            else
            {
                float sign = Quaternion.Dot(refQ, trig.Quat) < 0f ? -1f : 1f;
                qAccum += trig.Quat * (sign * w);
            }
            totalWeight += w;
        }

        if (totalWeight <= 1e-6f)
            return (basePos, baseQuat);

        if (totalWeight < 1.0f)
        {
            float rem = 1.0f - totalWeight;
            posAccum += basePos * rem;
            float sign = Quaternion.Dot(refQ, baseQuat) < 0f ? -1f : 1f;
            qAccum += baseQuat * (sign * rem);
        }
        else
        {
            posAccum /= totalWeight;
        }

        Quaternion finalQ = qAccum.LengthSquared() > 1e-10f ? Quaternion.Normalize(qAccum) : baseQuat;
        return (posAccum, finalQ);
    }

    private static void ApplyLeftArmWeaponTwoBoneIk(
        IReadOnlyList<SmdBone> refBones,
        IReadOnlyList<SmdBone> propBones,
        Dictionary<string, int> propIndexByName,
        IReadOnlyDictionary<string, SourceBonePose> animLocalPoses,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld)
    {
        if (refBones.Count == 0) return;
        if (!propIndexByName.TryGetValue("ValveBiped.Bip01_L_UpperArm", out int upperIdx) ||
            !propIndexByName.TryGetValue("ValveBiped.Bip01_L_Forearm", out int lowerIdx) ||
            !propIndexByName.TryGetValue("ValveBiped.Bip01_L_Hand", out int handIdx) ||
            !propIndexByName.TryGetValue("ValveBiped.weapon_bone", out int weaponIdx))
        {
            return;
        }

        // Evaluate vanilla survivor's world transforms for this animation frame
        var vanillaWorld = new Matrix4x4[refBones.Count];
        int refLHandIdx = -1;
        int refWeaponIdx = -1;
        for (int i = 0; i < refBones.Count; i++)
        {
            var rb = refBones[i];
            Matrix4x4 lm;
            if (animLocalPoses.TryGetValue(rb.Name, out var ap))
            {
                lm = Matrix4x4.CreateFromQuaternion(ap.LocalRotation);
                lm.M41 = ap.LocalPosition.X;
                lm.M42 = ap.LocalPosition.Y;
                lm.M43 = ap.LocalPosition.Z;
                lm.M44 = 1.0f;
            }
            else
            {
                lm = rb.LocalMatrix;
            }

            vanillaWorld[i] = rb.ParentId >= 0 && rb.ParentId < i
                ? lm * vanillaWorld[rb.ParentId]
                : lm;

            if (rb.Name.Equals("ValveBiped.Bip01_L_Hand", StringComparison.OrdinalIgnoreCase))
                refLHandIdx = i;
            else if (rb.Name.Equals("ValveBiped.weapon_bone", StringComparison.OrdinalIgnoreCase))
                refWeaponIdx = i;
        }

        if (refLHandIdx < 0 || refWeaponIdx < 0) return;
        if (!Matrix4x4.Invert(vanillaWorld[refWeaponIdx], out var invVanillaWeapon)) return;

        // Check vanilla L_Hand distance to weapon_bone grip (< 18" indicates two-handed weapon grip)
        Vector3 vanillaLHandInWeapon = Vector3.Transform(vanillaWorld[refLHandIdx].Translation, invVanillaWeapon);
        float vanillaDist = vanillaLHandInWeapon.Length();
        if (vanillaDist >= 18.0f || vanillaDist < 0.05f)
            return;

        // Target L_Hand position in avatar's posed weapon_bone world space
        Vector3 targetPos = Vector3.Transform(vanillaLHandInWeapon, posedWorld[weaponIdx]);

        Vector3 posA = posedWorld[upperIdx].Translation;
        Vector3 posB = posedWorld[lowerIdx].Translation;
        Vector3 posC = posedWorld[handIdx].Translation;

        float len1 = Vector3.Distance(posA, posB);
        float len2 = Vector3.Distance(posB, posC);
        if (len1 < 0.5f || len2 < 0.5f) return;

        Vector3 toTarget = targetPos - posA;
        float rawDist = toTarget.Length();
        if (rawDist < 1e-4f) return;

        float minDist = MathF.Abs(len1 - len2) + 0.1f;
        float maxDist = (len1 + len2) * 0.995f;
        float d = Math.Clamp(rawDist, minDist, maxDist);
        Vector3 dirAT = toTarget / rawDist;

        // Pole vector: blend current elbow bend plane with natural downward-outward physiological left-elbow bend
        Vector3 curBend = (posB - posA) - Vector3.Dot(posB - posA, dirAT) * dirAT;
        Vector3 naturalHint = new Vector3(0.45f, 0.25f, -0.85f);
        naturalHint -= Vector3.Dot(naturalHint, dirAT) * dirAT;

        Vector3 pole = (curBend.LengthSquared() > 1e-4f ? Vector3.Normalize(curBend) * 0.65f : Vector3.Zero)
                     + (naturalHint.LengthSquared() > 1e-4f ? Vector3.Normalize(naturalHint) * 0.35f : Vector3.Zero);
        pole -= Vector3.Dot(pole, dirAT) * dirAT;
        if (pole.LengthSquared() <= 1e-6f)
        {
            pole = Vector3.Cross(dirAT, Vector3.UnitZ);
            if (pole.LengthSquared() <= 1e-6f)
                pole = Vector3.Cross(dirAT, Vector3.UnitX);
        }
        pole = Vector3.Normalize(pole);

        float cosAlpha = Math.Clamp((len1 * len1 + d * d - len2 * len2) / (2.0f * len1 * d), -1.0f, 1.0f);
        float sinAlpha = MathF.Sqrt(MathF.Max(0.0f, 1.0f - cosAlpha * cosAlpha));
        Vector3 newB = posA + (dirAT * cosAlpha + pole * sinAlpha) * len1;
        Vector3 newC = posA + dirAT * d;

        // 1. Rotate UpperArm to aim current (B - A) onto (newB - A)
        Quaternion qUpperWorld = SourceMath.CreateFromToRotation(posB - posA, newB - posA);
        ApplyWorldRotationToBoneAndPropagate(propBones, localMats, posedWorld, upperIdx, qUpperWorld);

        // 2. Rotate Forearm to aim updated (C' - newB) onto (newC - newB)
        Vector3 curB = posedWorld[lowerIdx].Translation;
        Vector3 curC = posedWorld[handIdx].Translation;
        Quaternion qLowerWorld = SourceMath.CreateFromToRotation(curC - curB, newC - curB);
        ApplyWorldRotationToBoneAndPropagate(propBones, localMats, posedWorld, lowerIdx, qLowerWorld);
    }

    private static void ApplyBoneConstraints(
        IReadOnlyList<RetargetedBoneConstraint> constraints,
        IReadOnlyList<SmdBone> propBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld)
    {
        int count = propBones.Count;
        if (count == 0 || constraints.Count == 0) return;

        var ordered = constraints
            .Where(c => c.GlobalWeight > 1e-3f &&
                        c.TargetBoneId >= 0 && c.TargetBoneId < count &&
                        c.Sources.Count > 0 &&
                        c.Type is BoneConstraintType.Parent or BoneConstraintType.Position or BoneConstraintType.Rotation)
            .OrderBy(c => c.TargetBoneId)
            .ToList();

        foreach (var con in ordered)
        {
            int targetId = con.TargetBoneId;
            float gw = Math.Clamp(con.GlobalWeight, 0f, 1f);
            Matrix4x4 targetBind = propBones[targetId].WorldMatrix;
            Matrix4x4 currentWorld = posedWorld[targetId];
            Vector3 currentPos = currentWorld.Translation;
            Quaternion currentRot = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(SourceMath.ExtractRotationMatrix(currentWorld)));

            Vector3 targetPos = currentPos;
            Quaternion targetRot = currentRot;
            bool applyPos = false;
            bool applyRot = false;

            if (con.Type == BoneConstraintType.Parent)
            {
                Vector3 posAccum = Vector3.Zero;
                Quaternion rotAccum = default;
                Quaternion refQ = Quaternion.Identity;
                bool hasRefQ = false;
                float weightSum = 0f;

                foreach (var src in con.Sources)
                {
                    if (src.BoneId < 0 || src.BoneId >= count || src.Weight <= 1e-5f) continue;
                    if (!Matrix4x4.Invert(propBones[src.BoneId].WorldMatrix, out var invSrcBind)) continue;

                    Matrix4x4 driven = targetBind * invSrcBind * posedWorld[src.BoneId];
                    Quaternion drivenQ = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(SourceMath.ExtractRotationMatrix(driven)));
                    posAccum += driven.Translation * src.Weight;

                    if (!hasRefQ)
                    {
                        refQ = drivenQ;
                        rotAccum = drivenQ * src.Weight;
                        hasRefQ = true;
                    }
                    else
                    {
                        float sign = Quaternion.Dot(refQ, drivenQ) < 0f ? -1f : 1f;
                        rotAccum += drivenQ * (sign * src.Weight);
                    }
                    weightSum += src.Weight;
                }

                if (weightSum <= 1e-5f) continue;

                Vector3 idealPos = posAccum / weightSum;
                Quaternion idealRot = rotAccum.LengthSquared() > 1e-10f ? Quaternion.Normalize(rotAccum) : currentRot;

                if (con.AffectsPositionX || con.AffectsPositionY || con.AffectsPositionZ)
                {
                    targetPos = new Vector3(
                        con.AffectsPositionX ? float.Lerp(currentPos.X, idealPos.X, gw) : currentPos.X,
                        con.AffectsPositionY ? float.Lerp(currentPos.Y, idealPos.Y, gw) : currentPos.Y,
                        con.AffectsPositionZ ? float.Lerp(currentPos.Z, idealPos.Z, gw) : currentPos.Z);
                    applyPos = true;
                }
                if (con.AffectsRotationX || con.AffectsRotationY || con.AffectsRotationZ)
                {
                    targetRot = Quaternion.Slerp(currentRot, idealRot, gw);
                    applyRot = true;
                }
            }
            else if (con.Type == BoneConstraintType.Position)
            {
                Vector3 posAccum = Vector3.Zero;
                float weightSum = 0f;
                foreach (var src in con.Sources)
                {
                    if (src.BoneId < 0 || src.BoneId >= count || src.Weight <= 1e-5f) continue;
                    Vector3 delta = posedWorld[src.BoneId].Translation - propBones[src.BoneId].WorldMatrix.Translation;
                    posAccum += (targetBind.Translation + delta) * src.Weight;
                    weightSum += src.Weight;
                }
                if (weightSum <= 1e-5f) continue;

                Vector3 idealPos = posAccum / weightSum;
                if (con.AffectsPositionX || con.AffectsPositionY || con.AffectsPositionZ)
                {
                    targetPos = new Vector3(
                        con.AffectsPositionX ? float.Lerp(currentPos.X, idealPos.X, gw) : currentPos.X,
                        con.AffectsPositionY ? float.Lerp(currentPos.Y, idealPos.Y, gw) : currentPos.Y,
                        con.AffectsPositionZ ? float.Lerp(currentPos.Z, idealPos.Z, gw) : currentPos.Z);
                    applyPos = true;
                }
            }
            else if (con.Type == BoneConstraintType.Rotation)
            {
                Matrix4x4 targetBindRotMat = SourceMath.ExtractRotationMatrix(targetBind);
                Quaternion rotAccum = default;
                Quaternion refQ = Quaternion.Identity;
                bool hasRefQ = false;
                float weightSum = 0f;

                foreach (var src in con.Sources)
                {
                    if (src.BoneId < 0 || src.BoneId >= count || src.Weight <= 1e-5f) continue;
                    Matrix4x4 srcBindRot = SourceMath.ExtractRotationMatrix(propBones[src.BoneId].WorldMatrix);
                    Matrix4x4 srcPosedRot = SourceMath.ExtractRotationMatrix(posedWorld[src.BoneId]);
                    Matrix4x4 worldDeltaRot = Matrix4x4.Transpose(srcBindRot) * srcPosedRot;
                    Matrix4x4 idealRotMat = targetBindRotMat * worldDeltaRot;
                    Quaternion drivenQ = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(idealRotMat));

                    if (!hasRefQ)
                    {
                        refQ = drivenQ;
                        rotAccum = drivenQ * src.Weight;
                        hasRefQ = true;
                    }
                    else
                    {
                        float sign = Quaternion.Dot(refQ, drivenQ) < 0f ? -1f : 1f;
                        rotAccum += drivenQ * (sign * src.Weight);
                    }
                    weightSum += src.Weight;
                }
                if (weightSum <= 1e-5f) continue;

                Quaternion idealRot = rotAccum.LengthSquared() > 1e-10f ? Quaternion.Normalize(rotAccum) : currentRot;
                if (con.AffectsRotationX || con.AffectsRotationY || con.AffectsRotationZ)
                {
                    targetRot = Quaternion.Slerp(currentRot, idealRot, gw);
                    applyRot = true;
                }
            }

            if (!applyPos && !applyRot) continue;

            Matrix4x4 updatedWorld = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(targetRot));
            updatedWorld.M41 = targetPos.X;
            updatedWorld.M42 = targetPos.Y;
            updatedWorld.M43 = targetPos.Z;
            updatedWorld.M44 = 1.0f;
            posedWorld[targetId] = updatedWorld;

            int pid = propBones[targetId].ParentId;
            if (pid >= 0 && Matrix4x4.Invert(posedWorld[pid], out var invParent))
                localMats[targetId] = posedWorld[targetId] * invParent;
            else
                localMats[targetId] = posedWorld[targetId];

            PropagateDescendants(propBones, localMats, posedWorld, targetId);
        }
    }

    private static void PropagateDescendants(
        IReadOnlyList<SmdBone> propBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld,
        int rootIdx)
    {
        var dirty = new bool[propBones.Count];
        dirty[rootIdx] = true;
        for (int i = rootIdx + 1; i < propBones.Count; i++)
        {
            int pid = propBones[i].ParentId;
            if (pid >= 0 && dirty[pid])
            {
                posedWorld[i] = localMats[i] * posedWorld[pid];
                dirty[i] = true;
            }
        }
    }

    private static void ApplyWorldRotationToBone(
        IReadOnlyList<SmdBone> propBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld,
        int boneIdx,
        Quaternion worldDeltaRot)
    {
        Matrix4x4 deltaMat = Matrix4x4.CreateFromQuaternion(worldDeltaRot);
        Vector3 pos = posedWorld[boneIdx].Translation;
        Matrix4x4 rotPart = SourceMath.ExtractRotationMatrix(posedWorld[boneIdx]) * deltaMat;
        rotPart.M41 = pos.X;
        rotPart.M42 = pos.Y;
        rotPart.M43 = pos.Z;
        rotPart.M44 = 1.0f;
        posedWorld[boneIdx] = rotPart;

        int pid = propBones[boneIdx].ParentId;
        if (pid >= 0 && Matrix4x4.Invert(posedWorld[pid], out var invParent))
            localMats[boneIdx] = posedWorld[boneIdx] * invParent;
        else
            localMats[boneIdx] = posedWorld[boneIdx];
    }

    private static void ApplyWorldRotationToBoneAndPropagate(
        IReadOnlyList<SmdBone> propBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld,
        int rootIdx,
        Quaternion worldDeltaRot)
    {
        ApplyWorldRotationToBone(propBones, localMats, posedWorld, rootIdx, worldDeltaRot);

        // Propagate to all descendants of rootIdx (topological order guarantees ParentId < i)
        var dirty = new bool[propBones.Count];
        dirty[rootIdx] = true;
        for (int i = rootIdx + 1; i < propBones.Count; i++)
        {
            int pid = propBones[i].ParentId;
            if (pid >= 0 && dirty[pid])
            {
                posedWorld[i] = localMats[i] * posedWorld[pid];
                dirty[i] = true;
            }
        }
    }

    /// <summary>
    /// Transforms a single RetargetedVertex by the evaluated pose using Dual Quaternion Skinning (DQS).
    /// </summary>
    public static (Vector3 Position, Vector3 Normal) SkinVertexDqs(
        RetargetedVertex v,
        DualQuaternion[] skinDqs)
    {
        if ((uint)v.Bone0 >= (uint)skinDqs.Length)
            return (v.Position, v.Normal);

        var dq0 = skinDqs[v.Bone0];
        Quaternion refReal = dq0.Real;
        Quaternion sumReal = dq0.Real * v.Weight0;
        Quaternion sumDual = dq0.Dual * v.Weight0;

        if (v.LinkCount >= 2 && v.Weight1 > 1e-6f && (uint)v.Bone1 < (uint)skinDqs.Length)
        {
            var dq1 = skinDqs[v.Bone1];
            float s1 = Quaternion.Dot(refReal, dq1.Real) < 0f ? -v.Weight1 : v.Weight1;
            sumReal += dq1.Real * s1;
            sumDual += dq1.Dual * s1;
        }

        if (v.LinkCount >= 3 && v.Weight2 > 1e-6f && (uint)v.Bone2 < (uint)skinDqs.Length)
        {
            var dq2 = skinDqs[v.Bone2];
            float s2 = Quaternion.Dot(refReal, dq2.Real) < 0f ? -v.Weight2 : v.Weight2;
            sumReal += dq2.Real * s2;
            sumDual += dq2.Dual * s2;
        }

        var blended = new DualQuaternion(sumReal, sumDual).Normalized();
        return (blended.TransformPoint(v.Position), blended.TransformNormal(v.Normal));
    }

    /// <summary>
    /// Transforms a single RetargetedVertex by the evaluated pose using strict Source Engine
    /// 3-weight Linear Blend Skinning (LBS: w0*M[b0] + w1*M[b1] + w2*M[b2]).
    /// Matches Valve studio render shader skinning 1:1 for True-MDL compiled previews.
    /// </summary>
    public static (Vector3 Position, Vector3 Normal) SkinVertexLbs(
        RetargetedVertex v,
        Matrix4x4[] skinMatrices)
    {
        if ((uint)v.Bone0 >= (uint)skinMatrices.Length)
            return (v.Position, v.Normal);

        float w0 = v.Weight0;
        Matrix4x4 m = skinMatrices[v.Bone0] * w0;
        float totalW = w0;

        if (v.LinkCount >= 2 && v.Weight1 > 1e-6f && (uint)v.Bone1 < (uint)skinMatrices.Length)
        {
            m += skinMatrices[v.Bone1] * v.Weight1;
            totalW += v.Weight1;
        }

        if (v.LinkCount >= 3 && v.Weight2 > 1e-6f && (uint)v.Bone2 < (uint)skinMatrices.Length)
        {
            m += skinMatrices[v.Bone2] * v.Weight2;
            totalW += v.Weight2;
        }

        if (totalW > 1e-6f && MathF.Abs(totalW - 1f) > 1e-4f)
        {
            float inv = 1f / totalW;
            m *= inv;
        }

        Vector3 pos = Vector3.Transform(v.Position, m);
        Vector3 norm = Vector3.TransformNormal(v.Normal, m);
        float nLenSq = norm.LengthSquared();
        if (nLenSq > 1e-10f && float.IsFinite(nLenSq))
            norm = Vector3.Normalize(norm);
        else
            norm = v.Normal;

        return (pos, norm);
    }

    /// <summary>
    /// Unified vertex skinning entry point dispatching between Source-accurate 3-weight LBS
    /// (used for compiled True-MDL previews) and DQS (used for fast pre-compile previews).
    /// </summary>
    public static (Vector3 Position, Vector3 Normal) SkinVertex(
        RetargetedVertex v,
        Matrix4x4[] skinMatrices,
        DualQuaternion[] skinDqs,
        bool useLbs) =>
        useLbs ? SkinVertexLbs(v, skinMatrices) : SkinVertexDqs(v, skinDqs);

    /// <summary>
    /// Unified vertex skinning entry point taking an <see cref="EvaluatedSkeletonPose"/>.
    /// </summary>
    public static (Vector3 Position, Vector3 Normal) SkinVertex(
        RetargetedVertex v,
        EvaluatedSkeletonPose pose,
        bool useLbs) =>
        useLbs ? SkinVertexLbs(v, pose.BoneSkinMatrices) : SkinVertexDqs(v, pose.BoneSkinDualQuaternions);

    /// <summary>
    /// Rigidly mounts a SourceWeaponMesh onto ValveBiped.weapon_bone (or an explicit attachment matrix)
    /// and returns world-space triangle vertices.
    /// </summary>
    public static SourceWeaponVertex[] MountWeaponMesh(SourceWeaponMesh weapon, Matrix4x4 mountWorld)
    {
        var output = new SourceWeaponVertex[weapon.TriangleVertices.Count];
        for (int i = 0; i < weapon.TriangleVertices.Count; i++)
        {
            var v = weapon.TriangleVertices[i];
            Vector3 p = Vector3.Transform(v.Position, mountWorld);
            Vector3 n = Vector3.TransformNormal(v.Normal, mountWorld);
            if (n.LengthSquared() > 1e-8f) n = Vector3.Normalize(n);
            output[i] = new SourceWeaponVertex(p, n, v.Uv);
        }
        return output;
    }
}
