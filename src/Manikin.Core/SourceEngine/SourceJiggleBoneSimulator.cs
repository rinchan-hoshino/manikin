using System.Numerics;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.SourceEngine;

/// <summary>
/// Stateful real-time Source Engine JiggleBone (STUDIO_PROC_JIGGLE = 5) spring-damper physics simulator.
/// Maintains world-space tip/base positions &amp; velocities per bone, integrates Hooke's-law spring forces
/// with substepping, enforces cone/yaw/pitch/length constraints, and reconstructs bone orientation matrices.
/// </summary>
public sealed class SourceJiggleBoneSimulator
{
    private sealed class JiggleState
    {
        public bool Initialized;
        public Vector3 BasePos;
        public Vector3 BaseVel;
        public Vector3 TipPos;
        public Vector3 TipVel;
    }

    private readonly Dictionary<string, JiggleState> _states = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resets all simulated jiggle bones to rest pose on the next evaluation frame.
    /// Call when switching animation sequences or loading a new model.
    /// </summary>
    public void ResetToRest() => _states.Clear();

    public int ActiveBoneCount => _states.Count;

    /// <summary>
    /// Advances all jiggle bones in topological order by <paramref name="deltaTimeSeconds"/>
    /// and updates <paramref name="localMats"/> and <paramref name="posedWorld"/> in-place.
    /// </summary>
    public void Step(
        IReadOnlyList<SmdBone> bones,
        IReadOnlyList<SourceMdlBone>? mdlBones,
        Matrix4x4[] localMats,
        Matrix4x4[] posedWorld,
        float deltaTimeSeconds)
    {
        int count = bones.Count;
        if (count == 0) return;

        float dt = float.IsFinite(deltaTimeSeconds) ? Math.Clamp(deltaTimeSeconds, 0f, 0.1f) : 0f;
        int substeps = dt > 1e-6f ? Math.Clamp((int)MathF.Ceiling(dt * 120f), 1, 8) : 0;
        float subDt = substeps > 0 ? dt / substeps : 0f;

        Dictionary<string, SourceMdlJiggleBone>? mdlJiggleByName = null;
        if (mdlBones is { Count: > 0 })
        {
            mdlJiggleByName = new Dictionary<string, SourceMdlJiggleBone>(StringComparer.OrdinalIgnoreCase);
            foreach (var mb in mdlBones)
            {
                if (mb.ProcType == StudioProcType.Jiggle && mb.JiggleBone is not null)
                    mdlJiggleByName[mb.Name] = mb.JiggleBone;
            }
        }

        for (int i = 0; i < count; i++)
        {
            var bone = bones[i];
            SourceMdlJiggleBone? spec = null;
            if (mdlJiggleByName is not null)
            {
                // When compiled MDL bones are present, ONLY simulate bones with real mstudiojigglebone_t records.
                mdlJiggleByName.TryGetValue(bone.Name, out spec);
            }
            else if (bone.IsJiggleBone)
            {
                spec = SynthesizeSpecFromSmdBone(bone);
            }

            if (spec is null)
                continue;

            // Recompute goal world transform from current parent (parent may itself be a simulated jiggle bone)
            Matrix4x4 parentWorld = bone.ParentId >= 0 && bone.ParentId < i
                ? posedWorld[bone.ParentId]
                : Matrix4x4.Identity;
            Matrix4x4 goalWorld = localMats[i] * parentWorld;

            Vector3 goalBasePos = goalWorld.Translation;
            Vector3 goalLeft = NormalizeOr(new Vector3(goalWorld.M11, goalWorld.M12, goalWorld.M13), Vector3.UnitX);
            Vector3 goalUp = NormalizeOr(new Vector3(goalWorld.M21, goalWorld.M22, goalWorld.M23), Vector3.UnitY);
            Vector3 goalForward = NormalizeOr(new Vector3(goalWorld.M31, goalWorld.M32, goalWorld.M33), Vector3.UnitZ);

            float length = Math.Clamp(spec.Length > 0.05f ? spec.Length : bone.JiggleLengthInches, 0.5f, 60f);
            Vector3 goalTip = goalBasePos + goalForward * length;

            if (!_states.TryGetValue(bone.Name, out var state))
            {
                state = new JiggleState();
                _states[bone.Name] = state;
            }

            if (!state.Initialized || substeps == 0)
            {
                state.BasePos = goalBasePos;
                state.BaseVel = Vector3.Zero;
                state.TipPos = goalTip;
                state.TipVel = Vector3.Zero;
                state.Initialized = true;
                continue;
            }

            bool hasBaseSpring = (spec.Flags & StudioJiggleFlags.HasBaseSpring) != 0 && spec.BaseStiffness > 0.01f;
            bool isRigid = (spec.Flags & StudioJiggleFlags.IsRigid) != 0;
            bool isFlexible = (spec.Flags & StudioJiggleFlags.IsFlexible) != 0 || !isRigid;
            bool hasLengthConstraint = isRigid || (spec.Flags & StudioJiggleFlags.HasLengthConstraint) != 0;
            bool hasAngleConstraint = (spec.Flags & StudioJiggleFlags.HasAngleConstraint) != 0 && spec.AngleLimit > 1e-4f;
            bool hasYawConstraint = (spec.Flags & StudioJiggleFlags.HasYawConstraint) != 0;
            bool hasPitchConstraint = (spec.Flags & StudioJiggleFlags.HasPitchConstraint) != 0;

            float yawK = Math.Clamp(spec.YawStiffness > 0f ? spec.YawStiffness : 50f, 1f, 1000f);
            float pitchK = Math.Clamp(spec.PitchStiffness > 0f ? spec.PitchStiffness : yawK, 1f, 1000f);
            float alongK = Math.Clamp(spec.AlongStiffness > 0f ? spec.AlongStiffness : 100f, 1f, 1000f);
            float yawDamp = Math.Clamp(spec.YawDamping, 0.5f, 40f);
            float pitchDamp = Math.Clamp(spec.PitchDamping > 0f ? spec.PitchDamping : yawDamp, 0.5f, 40f);
            float alongDamp = Math.Clamp(spec.AlongDamping > 0f ? spec.AlongDamping : 10f, 0.5f, 40f);

            // Source SDK jigglebones.cpp gravity: -386.09 in/s^2 along world -Z acting on tip mass.
            // Scale linearly with TipMass (TipMass ~ 38.6 -> full 1G = -386.09 in/s^2, matching L4D2 hair/ribbon droop).
            const float SourceGravityInchesPerSecSq = 386.09f;
            float gravityAccelZ = spec.TipMass > 0f
                ? -SourceGravityInchesPerSecSq * Math.Clamp(spec.TipMass / 38.609f, 0.05f, 3.0f)
                : 0f;
            Vector3 gravityAccel = new(0f, 0f, gravityAccelZ);

            for (int step = 0; step < substeps; step++)
            {
                if (hasBaseSpring)
                {
                    float baseK = Math.Clamp(spec.BaseStiffness, 1f, 1000f);
                    float baseD = Math.Clamp(spec.BaseDamping, 0.5f, 40f);
                    float baseGravZ = spec.BaseMass > 0f
                        ? -SourceGravityInchesPerSecSq * Math.Clamp(spec.BaseMass / 38.609f, 0.05f, 2.0f)
                        : 0f;
                    Vector3 baseDisp = goalBasePos - state.BasePos;
                    state.BaseVel += (baseDisp * baseK + new Vector3(0f, 0f, baseGravZ)) * subDt;
                    state.BaseVel *= MathF.Exp(-baseD * subDt);
                    state.BasePos += state.BaseVel * subDt;

                    Vector3 relBase = state.BasePos - goalBasePos;
                    float bl = Math.Clamp(Vector3.Dot(relBase, goalLeft), spec.BaseMinLeft, spec.BaseMaxLeft);
                    float bu = Math.Clamp(Vector3.Dot(relBase, goalUp), spec.BaseMinUp, spec.BaseMaxUp);
                    float bf = Math.Clamp(Vector3.Dot(relBase, goalForward), spec.BaseMinForward, spec.BaseMaxForward);
                    state.BasePos = goalBasePos + goalLeft * bl + goalUp * bu + goalForward * bf;
                }
                else
                {
                    state.BasePos = goalBasePos;
                    state.BaseVel = Vector3.Zero;
                }

                Vector3 currentGoalTip = state.BasePos + goalForward * length;
                Vector3 err = currentGoalTip - state.TipPos;

                Vector3 springAccel;
                if (isFlexible)
                {
                    float eLeft = Vector3.Dot(err, goalLeft);
                    float eUp = Vector3.Dot(err, goalUp);
                    float eFwd = Vector3.Dot(err, goalForward);
                    springAccel = goalLeft * (eLeft * yawK)
                                + goalUp * (eUp * pitchK)
                                + goalForward * (eFwd * alongK);
                }
                else
                {
                    springAccel = err * MathF.Max(yawK, pitchK);
                }

                // Integrate world-space acceleration (spring + gravity) and apply per-axis local damping
                state.TipVel += (springAccel + gravityAccel) * subDt;
                float vLeft = Vector3.Dot(state.TipVel, goalLeft) * MathF.Exp(-yawDamp * subDt);
                float vUp = Vector3.Dot(state.TipVel, goalUp) * MathF.Exp(-pitchDamp * subDt);
                float vFwd = Vector3.Dot(state.TipVel, goalForward) * MathF.Exp(-alongDamp * subDt);
                state.TipVel = goalLeft * vLeft + goalUp * vUp + goalForward * vFwd;
                state.TipPos += state.TipVel * subDt;

                // Enforce angular & length constraints in goal bone frame
                Vector3 dir = state.TipPos - state.BasePos;
                float dist = dir.Length();
                if (dist < 1e-5f)
                {
                    dir = goalForward;
                    dist = length;
                }
                else
                {
                    dir /= dist;
                }

                bool hitYawWall = false;
                bool hitPitchWall = false;
                float yawWallSign = 0f;
                float pitchWallSign = 0f;

                // Yaw / Pitch local constraints (supports asymmetric minPitch..maxPitch & minYaw..maxYaw)
                if (hasYawConstraint || hasPitchConstraint)
                {
                    float dl = Vector3.Dot(dir, goalLeft);
                    float du = Vector3.Dot(dir, goalUp);
                    float df = Vector3.Dot(dir, goalForward);

                    if (hasYawConstraint && spec.MaxYaw >= spec.MinYaw)
                    {
                        float yaw = MathF.Atan2(dl, MathF.Max(1e-5f, MathF.Sqrt(df * df + du * du)));
                        float clampedYaw = Math.Clamp(yaw, spec.MinYaw, spec.MaxYaw);
                        if (MathF.Abs(clampedYaw - yaw) > 1e-5f)
                        {
                            hitYawWall = true;
                            yawWallSign = yaw < spec.MinYaw ? -1f : 1f;
                            float cosY = MathF.Cos(clampedYaw);
                            float sinY = MathF.Sin(clampedYaw);
                            float horiz = MathF.Sqrt(MathF.Max(1e-8f, df * df + du * du));
                            dl = sinY;
                            df = (df / horiz) * cosY;
                            du = (du / horiz) * cosY;
                        }
                    }

                    if (hasPitchConstraint && spec.MaxPitch >= spec.MinPitch)
                    {
                        float pitch = MathF.Atan2(du, MathF.Max(1e-5f, MathF.Sqrt(df * df + dl * dl)));
                        float clampedPitch = Math.Clamp(pitch, spec.MinPitch, spec.MaxPitch);
                        if (MathF.Abs(clampedPitch - pitch) > 1e-5f)
                        {
                            hitPitchWall = true;
                            pitchWallSign = pitch < spec.MinPitch ? -1f : 1f;
                            float cosP = MathF.Cos(clampedPitch);
                            float sinP = MathF.Sin(clampedPitch);
                            float horiz = MathF.Sqrt(MathF.Max(1e-8f, df * df + dl * dl));
                            du = sinP;
                            df = (df / horiz) * cosP;
                            dl = (dl / horiz) * cosP;
                        }
                    }

                    dir = NormalizeOr(goalLeft * dl + goalUp * du + goalForward * df, goalForward);
                }

                // Cone angle limit constraint
                bool hitAngleWall = false;
                if (hasAngleConstraint)
                {
                    float cosAng = Math.Clamp(Vector3.Dot(dir, goalForward), -1f, 1f);
                    float ang = MathF.Acos(cosAng);
                    if (ang > spec.AngleLimit)
                    {
                        hitAngleWall = true;
                        Vector3 perp = dir - goalForward * cosAng;
                        if (perp.LengthSquared() > 1e-8f)
                        {
                            perp = Vector3.Normalize(perp);
                            dir = goalForward * MathF.Cos(spec.AngleLimit) + perp * MathF.Sin(spec.AngleLimit);
                            dir = NormalizeOr(dir, goalForward);
                        }
                        else
                        {
                            dir = goalForward;
                        }
                    }
                }

                float finalDist = hasLengthConstraint ? length : Math.Clamp(dist, length * 0.25f, length * 1.75f);
                Vector3 constrainedTip = state.BasePos + dir * finalDist;
                if (hitYawWall || hitPitchWall || hitAngleWall || Vector3.DistanceSquared(constrainedTip, state.TipPos) > 1e-6f)
                {
                    state.TipPos = constrainedTip;

                    // Source SDK constraint collision response: reflect normal velocity by bounce (0 = dead stop)
                    // and damp tangential velocity by friction to prevent wall-bounce flare.
                    float vl = Vector3.Dot(state.TipVel, goalLeft);
                    float vu = Vector3.Dot(state.TipVel, goalUp);
                    float vf = Vector3.Dot(state.TipVel, goalForward);

                    if (hitYawWall && vl * yawWallSign > 0f)
                    {
                        float bounce = Math.Clamp(spec.YawBounce, 0f, 1f);
                        vl = -vl * bounce;
                        if (spec.YawFriction > 0f)
                        {
                            float fric = MathF.Exp(-Math.Clamp(spec.YawFriction, 0f, 50f) * subDt);
                            vu *= fric;
                            vf *= fric;
                        }
                    }

                    if (hitPitchWall && vu * pitchWallSign > 0f)
                    {
                        float bounce = Math.Clamp(spec.PitchBounce, 0f, 1f);
                        vu = -vu * bounce;
                        if (spec.PitchFriction > 0f)
                        {
                            float fric = MathF.Exp(-Math.Clamp(spec.PitchFriction, 0f, 50f) * subDt);
                            vl *= fric;
                            vf *= fric;
                        }
                    }

                    state.TipVel = goalLeft * vl + goalUp * vu + goalForward * vf;
                    if (hitAngleWall)
                    {
                        // Remove outward radial velocity beyond cone boundary
                        Vector3 radial = dir - goalForward * Vector3.Dot(dir, goalForward);
                        if (radial.LengthSquared() > 1e-8f)
                        {
                            radial = Vector3.Normalize(radial);
                            float vOut = Vector3.Dot(state.TipVel, radial);
                            if (vOut > 0f)
                                state.TipVel -= radial * vOut;
                        }
                    }
                }
            }

            // Reconstruct bone world matrix from simulated tip direction
            Vector3 simDir = NormalizeOr(state.TipPos - state.BasePos, goalForward);
            Quaternion deltaWorldRot = SourceMath.CreateFromToRotation(goalForward, simDir);
            Matrix4x4 newWorld = SourceMath.ExtractRotationMatrix(goalWorld) * Matrix4x4.CreateFromQuaternion(deltaWorldRot);
            newWorld.M41 = state.BasePos.X;
            newWorld.M42 = state.BasePos.Y;
            newWorld.M43 = state.BasePos.Z;
            newWorld.M44 = 1.0f;
            posedWorld[i] = newWorld;

            if (bone.ParentId >= 0 && Matrix4x4.Invert(posedWorld[bone.ParentId], out var invParent))
                localMats[i] = newWorld * invParent;
            else
                localMats[i] = newWorld;
        }
    }

    private static SourceMdlJiggleBone SynthesizeSpecFromSmdBone(SmdBone b)
    {
        float radLimit = Math.Clamp(b.PhysBoneAngleLimitDeg, 2f, 85f) * (MathF.PI / 180f);
        float yawRad = Math.Clamp(b.PhysBoneYawLimitDeg, 2f, 85f) * (MathF.PI / 180f);
        var flags = StudioJiggleFlags.IsFlexible | StudioJiggleFlags.HasLengthConstraint | StudioJiggleFlags.HasAngleConstraint;
        float minPitch = -radLimit;
        float maxPitch = radLimit;
        float minYaw = -yawRad;
        float maxYaw = yawRad;
        if (b.HasAsymmetricPitchConstraint || b.HasAsymmetricYawConstraint)
        {
            flags |= StudioJiggleFlags.HasPitchConstraint | StudioJiggleFlags.HasYawConstraint;
            float minPitchDeg = Math.Clamp(b.PhysBoneMinPitchDeg, -85f, 85f);
            float maxPitchDeg = Math.Clamp(b.PhysBoneMaxPitchDeg, minPitchDeg, 85f);
            minPitch = minPitchDeg * (MathF.PI / 180f);
            maxPitch = maxPitchDeg * (MathF.PI / 180f);
            if (b.HasAsymmetricYawConstraint)
            {
                float minYawDeg = Math.Clamp(b.PhysBoneMinYawDeg, -85f, 85f);
                float maxYawDeg = Math.Clamp(b.PhysBoneMaxYawDeg, minYawDeg, 85f);
                minYaw = minYawDeg * (MathF.PI / 180f);
                maxYaw = maxYawDeg * (MathF.PI / 180f);
            }
        }
        return new SourceMdlJiggleBone
        {
            Flags = flags,
            Length = Math.Clamp(b.JiggleLengthInches, 1f, 30f),
            TipMass = Math.Clamp(b.PhysBoneTipMass, 0f, 2000f),
            YawStiffness = Math.Clamp(b.PhysBoneStiffness, 5f, 800f),
            YawDamping = Math.Clamp(b.PhysBoneDamping, 1f, 30f),
            PitchStiffness = Math.Clamp(b.PhysBoneStiffness, 5f, 800f),
            PitchDamping = Math.Clamp(b.PhysBoneDamping, 1f, 30f),
            AlongStiffness = 100f,
            AlongDamping = 10f,
            AngleLimit = radLimit,
            MinYaw = minYaw,
            MaxYaw = maxYaw,
            YawBounce = b.PhysBoneYawBounce,
            YawFriction = b.PhysBoneYawFriction,
            MinPitch = minPitch,
            MaxPitch = maxPitch,
            PitchBounce = b.PhysBonePitchBounce,
            PitchFriction = b.PhysBonePitchFriction
        };
    }

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        float ls = v.LengthSquared();
        return ls > 1e-10f ? v / MathF.Sqrt(ls) : fallback;
    }
}
