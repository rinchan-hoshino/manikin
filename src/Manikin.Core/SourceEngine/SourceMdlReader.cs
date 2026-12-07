using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Manikin.Core.SourceEngine;

public static class StudioProcType
{
    public const int None = 0;
    public const int AxisInterp = 1;
    public const int QuatInterp = 2;
    public const int AimAtBone = 3;
    public const int AimAtAttach = 4;
    public const int Jiggle = 5;
}

[Flags]
public enum StudioJiggleFlags
{
    None = 0,
    IsFlexible = 0x01,
    IsRigid = 0x02,
    HasYawConstraint = 0x04,
    HasPitchConstraint = 0x08,
    HasAngleConstraint = 0x10,
    HasLengthConstraint = 0x20,
    HasBaseSpring = 0x40
}

public readonly record struct SourceMdlQuatInterpTrigger(
    float InvTolerance,
    Quaternion Trigger,
    Vector3 Pos,
    Quaternion Quat);

public sealed class SourceMdlQuatInterpBone
{
    public int ControlBoneId { get; init; }
    public SourceMdlQuatInterpTrigger[] Triggers { get; init; } = [];
}

public sealed class SourceMdlAxisInterpBone
{
    public int ControlBoneId { get; init; }
    public int Axis { get; init; } // 0=X, 1=Y, 2=Z
    public Vector3[] Pos { get; init; } = new Vector3[6];
    public Quaternion[] Quat { get; init; } = new Quaternion[6];
}

public sealed class SourceMdlJiggleBone
{
    public StudioJiggleFlags Flags { get; init; }
    public float Length { get; init; }
    public float TipMass { get; init; }
    public float YawStiffness { get; init; }
    public float YawDamping { get; init; }
    public float PitchStiffness { get; init; }
    public float PitchDamping { get; init; }
    public float AlongStiffness { get; init; }
    public float AlongDamping { get; init; }
    public float AngleLimit { get; init; }
    public float MinYaw { get; init; }
    public float MaxYaw { get; init; }
    public float YawFriction { get; init; }
    public float YawBounce { get; init; }
    public float MinPitch { get; init; }
    public float MaxPitch { get; init; }
    public float PitchFriction { get; init; }
    public float PitchBounce { get; init; }
    public float BaseMass { get; init; }
    public float BaseStiffness { get; init; }
    public float BaseDamping { get; init; }
    public float BaseMinLeft { get; init; }
    public float BaseMaxLeft { get; init; }
    public float BaseLeftFriction { get; init; }
    public float BaseMinUp { get; init; }
    public float BaseMaxUp { get; init; }
    public float BaseUpFriction { get; init; }
    public float BaseMinForward { get; init; }
    public float BaseMaxForward { get; init; }
    public float BaseForwardFriction { get; init; }
}

public sealed class SourceMdlPoseParam
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Flags { get; init; }
    public float Start { get; init; }
    public float End { get; init; }
    public float Loop { get; init; }
}

public sealed class SourceMdlFlexController
{
    public int Index { get; init; }
    public string Type { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public float Min { get; init; }
    public float Max { get; init; } = 1.0f;
}

public sealed class SourceMdlBone
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public int ParentId { get; init; } = -1;
    public Vector3 LocalPosition { get; init; }
    public Quaternion LocalQuaternion { get; init; } = Quaternion.Identity;
    public Vector3 LocalEuler { get; init; }
    public Vector3 PosScale { get; init; }
    public Vector3 RotScale { get; init; }
    public int ProcType { get; init; }
    public SourceMdlQuatInterpBone? QuatInterp { get; init; }
    public SourceMdlAxisInterpBone? AxisInterp { get; init; }
    public SourceMdlJiggleBone? JiggleBone { get; init; }
}

public sealed class SourceMdlSequenceInfo
{
    public const int FlagLooping = 0x0001;
    public const int FlagDelta = 0x0004;
    public const int FlagAutoplay = 0x0008;
    public const int FlagPost = 0x0010;
    public const int FlagPredelta = 0x0004; // STUDIO_DELTA

    public int Index { get; init; }
    public string Label { get; init; } = string.Empty;
    public string ActivityName { get; init; } = string.Empty;
    public int Flags { get; init; }
    public int GroupSizeX { get; init; }
    public int GroupSizeY { get; init; }
    public int ParamIndex0 { get; init; } = -1;
    public int ParamIndex1 { get; init; } = -1;
    public float ParamStart0 { get; init; }
    public float ParamStart1 { get; init; }
    public float ParamEnd0 { get; init; }
    public float ParamEnd1 { get; init; }
    public short[] AnimIndices { get; init; } = [];
    public float[] BoneWeights { get; init; } = [];

    public bool IsLooping => (Flags & FlagLooping) != 0;
    public bool IsDelta => (Flags & FlagDelta) != 0;
    public bool IsAutoplay => (Flags & FlagAutoplay) != 0;
}

public sealed class SourceMdlAnimInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public float Fps { get; init; }
    public int Flags { get; init; }
    public int NumFrames { get; init; }
    public int AnimBlock { get; init; }
    public int AnimIndex { get; init; }
    public int SectionIndex { get; init; }
    public int SectionFrames { get; init; }
    public int StructOffset { get; init; }
}

public readonly struct SourceBonePose
{
    public readonly Vector3 LocalPosition;
    public readonly Quaternion LocalRotation;

    public SourceBonePose(Vector3 pos, Quaternion rot)
    {
        LocalPosition = pos;
        LocalRotation = rot;
    }
}

/// <summary>
/// Lightweight Source Engine MDL v48/v49 + ANI reader for evaluating official L4D2 survivor
/// animation sequences (both STUDIO_FRAMEANIM v49 and legacy RLE mstudio_rle_anim_t).
/// </summary>
public sealed class SourceMdlArchive
{
    private const int StudioAnimLooping = 0x0001;
    private const int StudioAnimDelta = 0x0004;
    private const int StudioAnimAllZeros = 0x0020;
    private const int StudioFrameAnim = 0x0040;

    // mstudio_frame_anim_t per-bone flags
    private const byte FrameRawPos = 0x01;
    private const byte FrameRawRot = 0x02;
    private const byte FrameAnimPos = 0x04;
    private const byte FrameAnimRot = 0x08;
    private const byte FrameFullAnimPos = 0x10;
    private const byte FrameConstPos2 = 0x20;
    private const byte FrameConstRot2 = 0x40;
    private const byte FrameAnimRot2 = 0x80;

    // mstudio_rle_anim_t per-bone flags
    private const byte RleRawPos = 0x01;
    private const byte RleRawRot = 0x02;
    private const byte RleAnimPos = 0x04;
    private const byte RleAnimRot = 0x08;
    private const byte RleDelta = 0x10;
    private const byte RleRawRot2 = 0x20;

    private readonly byte[] _mdl;
    private readonly byte[]? _ani;
    private readonly (int Start, int End)[] _animBlocks;

    public int Version { get; }
    public string Name { get; }
    public IReadOnlyList<SourceMdlBone> Bones { get; }
    public IReadOnlyList<SourceMdlSequenceInfo> Sequences { get; }
    public IReadOnlyList<SourceMdlAnimInfo> Animations { get; }
    public IReadOnlyList<SourceMdlPoseParam> PoseParameters { get; }
    public IReadOnlyList<string> IncludeModels { get; }
    public IReadOnlyList<string> TextureNames { get; }
    public IReadOnlyList<string> CdTextures { get; }
    public IReadOnlyList<string> FlexDescriptions { get; }
    public IReadOnlyList<SourceMdlFlexController> FlexControllers { get; }
    public byte[] RawMdlBytes => _mdl;

    private SourceMdlArchive(
        byte[] mdl,
        byte[]? ani,
        int version,
        string name,
        List<SourceMdlBone> bones,
        List<SourceMdlSequenceInfo> sequences,
        List<SourceMdlAnimInfo> animations,
        (int Start, int End)[] animBlocks,
        List<SourceMdlPoseParam> poseParameters,
        List<string> includeModels,
        List<string> textureNames,
        List<string> cdTextures,
        List<string> flexDescriptions,
        List<SourceMdlFlexController> flexControllers)
    {
        _mdl = mdl;
        _ani = ani;
        Version = version;
        Name = name;
        Bones = bones;
        Sequences = sequences;
        Animations = animations;
        _animBlocks = animBlocks;
        PoseParameters = poseParameters;
        IncludeModels = includeModels;
        TextureNames = textureNames;
        CdTextures = cdTextures;
        FlexDescriptions = flexDescriptions;
        FlexControllers = flexControllers;
    }

    public static SourceMdlArchive Load(string mdlPath, string? aniPath = null)
    {
        byte[] mdl = File.ReadAllBytes(mdlPath);
        byte[]? ani = null;
        if (!string.IsNullOrWhiteSpace(aniPath) && File.Exists(aniPath))
        {
            ani = File.ReadAllBytes(aniPath);
        }
        else
        {
            string companionAni = Path.ChangeExtension(mdlPath, ".ani");
            if (File.Exists(companionAni))
                ani = File.ReadAllBytes(companionAni);
        }

        return Parse(mdl, ani);
    }

    public static SourceMdlArchive Parse(byte[] mdl, byte[]? ani = null)
    {
        if (mdl.Length < 408)
            throw new InvalidDataException("MDL file too small.");

        string magic = Encoding.ASCII.GetString(mdl, 0, 4);
        if (magic != "IDST")
            throw new InvalidDataException($"Invalid MDL magic '{magic}'.");

        int version = ReadInt32(mdl, 4);
        string name = ReadNullTerminatedAscii(mdl, 12, 64);

        int boneCount = ReadInt32(mdl, 156);
        int boneOffset = ReadInt32(mdl, 160);
        int localAnimCount = ReadInt32(mdl, 180);
        int localAnimOffset = ReadInt32(mdl, 184);
        int localSeqCount = ReadInt32(mdl, 188);
        int localSeqOffset = ReadInt32(mdl, 192);

        int numAnimBlocks = ReadInt32(mdl, 352);
        int animBlockOffset = ReadInt32(mdl, 356);

        var animBlocks = Array.Empty<(int, int)>();
        if (numAnimBlocks > 0 && animBlockOffset > 0 && animBlockOffset + numAnimBlocks * 8 <= mdl.Length)
        {
            animBlocks = new (int, int)[numAnimBlocks];
            for (int i = 0; i < numAnimBlocks; i++)
            {
                int s = ReadInt32(mdl, animBlockOffset + i * 8);
                int e = ReadInt32(mdl, animBlockOffset + i * 8 + 4);
                animBlocks[i] = (s, e);
            }
        }

        var bones = new List<SourceMdlBone>(Math.Max(0, boneCount));
        for (int i = 0; i < boneCount; i++)
        {
            int bo = boneOffset + i * 216;
            if (bo + 216 > mdl.Length) break;
            int szNameIdx = ReadInt32(mdl, bo);
            int parent = ReadInt32(mdl, bo + 4);
            string bName = ReadNullTerminatedAscii(mdl, bo + szNameIdx, 128);
            var pos = ReadVector3(mdl, bo + 32);
            var quat = new Quaternion(
                ReadSingle(mdl, bo + 44),
                ReadSingle(mdl, bo + 48),
                ReadSingle(mdl, bo + 52),
                ReadSingle(mdl, bo + 56));
            var euler = ReadVector3(mdl, bo + 60);
            var posScale = ReadVector3(mdl, bo + 72);
            var rotScale = ReadVector3(mdl, bo + 84);

            int procType = ReadInt32(mdl, bo + 164);
            int procIndex = ReadInt32(mdl, bo + 168);
            SourceMdlQuatInterpBone? quatInterp = null;
            SourceMdlAxisInterpBone? axisInterp = null;
            SourceMdlJiggleBone? jiggleBone = null;

            if (procType != 0 && procIndex > 0)
            {
                int po = bo + procIndex;
                if (procType == StudioProcType.QuatInterp && po + 12 <= mdl.Length)
                {
                    int control = ReadInt32(mdl, po);
                    int numTriggers = ReadInt32(mdl, po + 4);
                    int triggerIndex = ReadInt32(mdl, po + 8);
                    int trigStart = po + triggerIndex;
                    if (numTriggers > 0 && numTriggers <= 128 && trigStart >= 0 && trigStart + numTriggers * 48 <= mdl.Length)
                    {
                        var triggers = new SourceMdlQuatInterpTrigger[numTriggers];
                        for (int t = 0; t < numTriggers; t++)
                        {
                            int to = trigStart + t * 48;
                            float invTol = ReadSingle(mdl, to);
                            var trigQ = new Quaternion(
                                ReadSingle(mdl, to + 4),
                                ReadSingle(mdl, to + 8),
                                ReadSingle(mdl, to + 12),
                                ReadSingle(mdl, to + 16));
                            var tPos = ReadVector3(mdl, to + 20);
                            var tQuat = new Quaternion(
                                ReadSingle(mdl, to + 32),
                                ReadSingle(mdl, to + 36),
                                ReadSingle(mdl, to + 40),
                                ReadSingle(mdl, to + 44));
                            triggers[t] = new SourceMdlQuatInterpTrigger(
                                invTol,
                                trigQ.LengthSquared() > 1e-8f ? Quaternion.Normalize(trigQ) : Quaternion.Identity,
                                tPos,
                                tQuat.LengthSquared() > 1e-8f ? Quaternion.Normalize(tQuat) : Quaternion.Identity);
                        }
                        quatInterp = new SourceMdlQuatInterpBone
                        {
                            ControlBoneId = control,
                            Triggers = triggers
                        };
                    }
                }
                else if (procType == StudioProcType.AxisInterp && po + 176 <= mdl.Length)
                {
                    int control = ReadInt32(mdl, po);
                    int axis = ReadInt32(mdl, po + 4);
                    var aPos = new Vector3[6];
                    var aQuat = new Quaternion[6];
                    for (int k = 0; k < 6; k++)
                    {
                        aPos[k] = ReadVector3(mdl, po + 8 + k * 12);
                        var aq = new Quaternion(
                            ReadSingle(mdl, po + 80 + k * 16),
                            ReadSingle(mdl, po + 84 + k * 16),
                            ReadSingle(mdl, po + 88 + k * 16),
                            ReadSingle(mdl, po + 92 + k * 16));
                        aQuat[k] = aq.LengthSquared() > 1e-8f ? Quaternion.Normalize(aq) : Quaternion.Identity;
                    }
                    axisInterp = new SourceMdlAxisInterpBone
                    {
                        ControlBoneId = control,
                        Axis = axis,
                        Pos = aPos,
                        Quat = aQuat
                    };
                }
                else if (procType == StudioProcType.Jiggle && po + 72 <= mdl.Length)
                {
                    bool hasBaseFields = po + 120 <= mdl.Length;
                    jiggleBone = new SourceMdlJiggleBone
                    {
                        Flags = (StudioJiggleFlags)ReadInt32(mdl, po),
                        Length = ReadSingle(mdl, po + 4),
                        TipMass = ReadSingle(mdl, po + 8),
                        YawStiffness = ReadSingle(mdl, po + 12),
                        YawDamping = ReadSingle(mdl, po + 16),
                        PitchStiffness = ReadSingle(mdl, po + 20),
                        PitchDamping = ReadSingle(mdl, po + 24),
                        AlongStiffness = ReadSingle(mdl, po + 28),
                        AlongDamping = ReadSingle(mdl, po + 32),
                        AngleLimit = ReadSingle(mdl, po + 36),
                        MinYaw = ReadSingle(mdl, po + 40),
                        MaxYaw = ReadSingle(mdl, po + 44),
                        YawFriction = ReadSingle(mdl, po + 48),
                        YawBounce = ReadSingle(mdl, po + 52),
                        MinPitch = ReadSingle(mdl, po + 56),
                        MaxPitch = ReadSingle(mdl, po + 60),
                        PitchFriction = ReadSingle(mdl, po + 64),
                        PitchBounce = ReadSingle(mdl, po + 68),
                        BaseMass = hasBaseFields ? ReadSingle(mdl, po + 72) : 0f,
                        BaseStiffness = hasBaseFields ? ReadSingle(mdl, po + 76) : 0f,
                        BaseDamping = hasBaseFields ? ReadSingle(mdl, po + 80) : 0f,
                        BaseMinLeft = hasBaseFields ? ReadSingle(mdl, po + 84) : 0f,
                        BaseMaxLeft = hasBaseFields ? ReadSingle(mdl, po + 88) : 0f,
                        BaseLeftFriction = hasBaseFields ? ReadSingle(mdl, po + 92) : 0f,
                        BaseMinUp = hasBaseFields ? ReadSingle(mdl, po + 96) : 0f,
                        BaseMaxUp = hasBaseFields ? ReadSingle(mdl, po + 100) : 0f,
                        BaseUpFriction = hasBaseFields ? ReadSingle(mdl, po + 104) : 0f,
                        BaseMinForward = hasBaseFields ? ReadSingle(mdl, po + 108) : 0f,
                        BaseMaxForward = hasBaseFields ? ReadSingle(mdl, po + 112) : 0f,
                        BaseForwardFriction = hasBaseFields ? ReadSingle(mdl, po + 116) : 0f
                    };
                }
            }

            bones.Add(new SourceMdlBone
            {
                Id = i,
                Name = bName,
                ParentId = parent,
                LocalPosition = pos,
                LocalQuaternion = quat.LengthSquared() > 1e-8f ? Quaternion.Normalize(quat) : Quaternion.Identity,
                LocalEuler = euler,
                PosScale = posScale,
                RotScale = rotScale,
                ProcType = procType,
                QuatInterp = quatInterp,
                AxisInterp = axisInterp,
                JiggleBone = jiggleBone
            });
        }

        var anims = new List<SourceMdlAnimInfo>(Math.Max(0, localAnimCount));
        for (int i = 0; i < localAnimCount; i++)
        {
            int ao = localAnimOffset + i * 100;
            if (ao + 100 > mdl.Length) break;
            int szNameIdx = ReadInt32(mdl, ao + 4);
            float fps = ReadSingle(mdl, ao + 8);
            int flags = ReadInt32(mdl, ao + 12);
            int numFrames = ReadInt32(mdl, ao + 16);
            int animBlock = ReadInt32(mdl, ao + 52);
            int animIndex = ReadInt32(mdl, ao + 56);
            int sectionIndex = ReadInt32(mdl, ao + 80);
            int sectionFrames = ReadInt32(mdl, ao + 84);

            string aName = szNameIdx > 0 && ao + szNameIdx < mdl.Length
                ? ReadNullTerminatedAscii(mdl, ao + szNameIdx, 128)
                : $"anim_{i}";

            anims.Add(new SourceMdlAnimInfo
            {
                Index = i,
                Name = aName,
                Fps = fps,
                Flags = flags,
                NumFrames = numFrames,
                AnimBlock = animBlock,
                AnimIndex = animIndex,
                SectionIndex = sectionIndex,
                SectionFrames = sectionFrames,
                StructOffset = ao
            });
        }

        var seqs = new List<SourceMdlSequenceInfo>(Math.Max(0, localSeqCount));
        for (int i = 0; i < localSeqCount; i++)
        {
            int so = localSeqOffset + i * 212;
            if (so + 212 > mdl.Length) break;
            int szLabelIdx = ReadInt32(mdl, so + 4);
            int szActIdx = ReadInt32(mdl, so + 8);
            int flags = ReadInt32(mdl, so + 12);
            int animIndexIndex = ReadInt32(mdl, so + 60);
            int groupX = ReadInt32(mdl, so + 68);
            int groupY = ReadInt32(mdl, so + 72);
            int paramIdx0 = ReadInt32(mdl, so + 76);
            int paramIdx1 = ReadInt32(mdl, so + 80);
            float paramStart0 = ReadSingle(mdl, so + 84);
            float paramStart1 = ReadSingle(mdl, so + 88);
            float paramEnd0 = ReadSingle(mdl, so + 92);
            float paramEnd1 = ReadSingle(mdl, so + 96);
            int weightListIdx = ReadInt32(mdl, so + 112);

            string label = szLabelIdx > 0 && so + szLabelIdx < mdl.Length
                ? ReadNullTerminatedAscii(mdl, so + szLabelIdx, 128)
                : $"seq_{i}";
            string activity = szActIdx > 0 && so + szActIdx < mdl.Length
                ? ReadNullTerminatedAscii(mdl, so + szActIdx, 128)
                : string.Empty;

            int totalAnims = Math.Clamp(groupX * groupY, 0, 256);
            var animIds = new short[totalAnims];
            int tblOff = so + animIndexIndex;
            if (totalAnims > 0 && tblOff >= 0 && tblOff + totalAnims * 2 <= mdl.Length)
            {
                for (int k = 0; k < totalAnims; k++)
                    animIds[k] = ReadInt16(mdl, tblOff + k * 2);
            }

            float[] boneWeights = [];
            if (weightListIdx > 0 && bones.Count > 0)
            {
                int wOff = so + weightListIdx;
                if (wOff >= 0 && wOff + bones.Count * 4 <= mdl.Length)
                {
                    boneWeights = new float[bones.Count];
                    for (int b = 0; b < bones.Count; b++)
                        boneWeights[b] = ReadSingle(mdl, wOff + b * 4);
                }
            }

            seqs.Add(new SourceMdlSequenceInfo
            {
                Index = i,
                Label = label,
                ActivityName = activity,
                Flags = flags,
                GroupSizeX = groupX,
                GroupSizeY = groupY,
                ParamIndex0 = paramIdx0,
                ParamIndex1 = paramIdx1,
                ParamStart0 = paramStart0,
                ParamStart1 = paramStart1,
                ParamEnd0 = paramEnd0,
                ParamEnd1 = paramEnd1,
                AnimIndices = animIds,
                BoneWeights = boneWeights
            });
        }

        // Pose parameters (offset 300/304, mstudioposeparamdesc_t = 20 bytes)
        int numPoseParams = ReadInt32(mdl, 300);
        int poseParamOffset = ReadInt32(mdl, 304);
        var poseParams = new List<SourceMdlPoseParam>(Math.Max(0, Math.Min(numPoseParams, 128)));
        if (numPoseParams > 0 && numPoseParams <= 128 && poseParamOffset > 0)
        {
            for (int i = 0; i < numPoseParams; i++)
            {
                int po = poseParamOffset + i * 20;
                if (po + 20 > mdl.Length) break;
                int szIdx = ReadInt32(mdl, po);
                string ppName = szIdx > 0 && po + szIdx < mdl.Length
                    ? ReadNullTerminatedAscii(mdl, po + szIdx, 128)
                    : $"param_{i}";
                poseParams.Add(new SourceMdlPoseParam
                {
                    Index = i,
                    Name = ppName,
                    Flags = ReadInt32(mdl, po + 4),
                    Start = ReadSingle(mdl, po + 8),
                    End = ReadSingle(mdl, po + 12),
                    Loop = ReadSingle(mdl, po + 16)
                });
            }
        }

        // Include models (offset 336/340, mstudiomodelgroup_t = 8 bytes)
        int numIncludeModels = ReadInt32(mdl, 336);
        int includeModelOffset = ReadInt32(mdl, 340);
        var includeModels = new List<string>(Math.Max(0, Math.Min(numIncludeModels, 128)));
        if (numIncludeModels > 0 && numIncludeModels <= 128 && includeModelOffset > 0)
        {
            for (int i = 0; i < numIncludeModels; i++)
            {
                int io = includeModelOffset + i * 8;
                if (io + 8 > mdl.Length) break;
                int szNameIdx = ReadInt32(mdl, io + 4);
                if (szNameIdx > 0 && io + szNameIdx < mdl.Length)
                {
                    string incName = ReadNullTerminatedAscii(mdl, io + szNameIdx, 260);
                    if (!string.IsNullOrWhiteSpace(incName))
                        includeModels.Add(incName.Replace('\\', '/'));
                }
            }
        }

        // Textures (offset 204/208, mstudiotexture_t = 64 bytes)
        int numTextures = ReadInt32(mdl, 204);
        int textureOffset = ReadInt32(mdl, 208);
        var textureNames = new List<string>(Math.Max(0, Math.Min(numTextures, 512)));
        if (numTextures > 0 && numTextures <= 512 && textureOffset > 0)
        {
            for (int i = 0; i < numTextures; i++)
            {
                int to = textureOffset + i * 64;
                if (to + 64 > mdl.Length) break;
                int szIdx = ReadInt32(mdl, to);
                string tName = szIdx > 0 && to + szIdx < mdl.Length
                    ? ReadNullTerminatedAscii(mdl, to + szIdx, 260).Replace('\\', '/')
                    : $"material_{i}";
                textureNames.Add(tName);
            }
        }

        // CD textures (offset 212/216, array of int32 offsets relative to MDL start)
        int numCdTextures = ReadInt32(mdl, 212);
        int cdTextureOffset = ReadInt32(mdl, 216);
        var cdTextures = new List<string>(Math.Max(0, Math.Min(numCdTextures, 128)));
        if (numCdTextures > 0 && numCdTextures <= 128 && cdTextureOffset > 0)
        {
            for (int i = 0; i < numCdTextures; i++)
            {
                int co = cdTextureOffset + i * 4;
                if (co + 4 > mdl.Length) break;
                int strOff = ReadInt32(mdl, co);
                if (strOff >= 0 && strOff < mdl.Length)
                {
                    cdTextures.Add(ReadNullTerminatedAscii(mdl, strOff, 260).Replace('\\', '/'));
                }
            }
        }

        // Flex descriptions (offset 260/264, mstudioflexdesc_t = 4 bytes)
        int numFlexDesc = ReadInt32(mdl, 260);
        int flexDescOffset = ReadInt32(mdl, 264);
        var flexDescs = new List<string>(Math.Max(0, Math.Min(numFlexDesc, 1024)));
        if (numFlexDesc > 0 && numFlexDesc <= 1024 && flexDescOffset > 0)
        {
            for (int i = 0; i < numFlexDesc; i++)
            {
                int fo = flexDescOffset + i * 4;
                if (fo + 4 > mdl.Length) break;
                int szIdx = ReadInt32(mdl, fo);
                string fName = szIdx > 0 && fo + szIdx < mdl.Length
                    ? ReadNullTerminatedAscii(mdl, fo + szIdx, 128)
                    : $"flex_{i}";
                flexDescs.Add(fName);
            }
        }

        // Flex controllers (offset 268/272, mstudioflexcontroller_t = 20 bytes)
        int numFlexCtrl = ReadInt32(mdl, 268);
        int flexCtrlOffset = ReadInt32(mdl, 272);
        var flexCtrls = new List<SourceMdlFlexController>(Math.Max(0, Math.Min(numFlexCtrl, 512)));
        if (numFlexCtrl > 0 && numFlexCtrl <= 512 && flexCtrlOffset > 0)
        {
            for (int i = 0; i < numFlexCtrl; i++)
            {
                int fo = flexCtrlOffset + i * 20;
                if (fo + 20 > mdl.Length) break;
                int szTypeIdx = ReadInt32(mdl, fo);
                int szNameIdx = ReadInt32(mdl, fo + 4);
                string fType = szTypeIdx > 0 && fo + szTypeIdx < mdl.Length
                    ? ReadNullTerminatedAscii(mdl, fo + szTypeIdx, 128)
                    : "default";
                string fName = szNameIdx > 0 && fo + szNameIdx < mdl.Length
                    ? ReadNullTerminatedAscii(mdl, fo + szNameIdx, 128)
                    : $"ctrl_{i}";
                flexCtrls.Add(new SourceMdlFlexController
                {
                    Index = i,
                    Type = fType,
                    Name = fName,
                    Min = ReadSingle(mdl, fo + 12),
                    Max = ReadSingle(mdl, fo + 16)
                });
            }
        }

        return new SourceMdlArchive(
            mdl, ani, version, name, bones, seqs, anims, animBlocks,
            poseParams, includeModels, textureNames, cdTextures, flexDescs, flexCtrls);
    }

    public SourceMdlSequenceInfo? FindSequence(string sequenceName)
    {
        return Sequences.FirstOrDefault(s => s.Label.Equals(sequenceName, StringComparison.OrdinalIgnoreCase))
            ?? Sequences.FirstOrDefault(s => s.Label.Contains(sequenceName, StringComparison.OrdinalIgnoreCase));
    }

    public SourceMdlAnimInfo? GetPrimaryAnimation(SourceMdlSequenceInfo seq)
    {
        if (seq.AnimIndices.Length == 0) return null;
        int cx = Math.Max(0, seq.GroupSizeX / 2);
        int cy = Math.Max(0, seq.GroupSizeY / 2);
        int cell = Math.Clamp(cy * Math.Max(1, seq.GroupSizeX) + cx, 0, seq.AnimIndices.Length - 1);
        int animIdx = seq.AnimIndices[cell];
        return (uint)animIdx < (uint)Animations.Count ? Animations[animIdx] : null;
    }

    /// <summary>
    /// Evaluates a named sequence at a given frame and returns bone-name -> local (Position, Rotation).
    /// </summary>
    public Dictionary<string, SourceBonePose> EvaluateSequencePose(string sequenceName, int frame = 0)
    {
        var seq = FindSequence(sequenceName)
            ?? throw new KeyNotFoundException($"Sequence '{sequenceName}' not found in MDL '{Name}'.");
        var anim = GetPrimaryAnimation(seq);
        if (anim is null)
            return BuildBindPoseMap();
        return EvaluateAnimationPose(anim, frame);
    }

    /// <summary>
    /// Evaluates a sequence with full 2D PoseParameter bilinear blending (e.g. move_x/move_y 9-way run,
    /// body_yaw/body_pitch aim matrices) and sub-frame linear/slerp interpolation.
    /// </summary>
    public Dictionary<string, SourceBonePose> EvaluateSequencePoseBlended(
        SourceMdlSequenceInfo seq,
        float normalizedCycleOrFrame,
        bool isNormalizedCycle = false,
        IReadOnlyDictionary<string, float>? poseParams = null,
        bool returnRawDelta = false)
    {
        if (seq.AnimIndices.Length == 0 || seq.GroupSizeX <= 0 || seq.GroupSizeY <= 0)
            return returnRawDelta ? BuildZeroDeltaMap() : BuildBindPoseMap();

        int gx = Math.Max(1, seq.GroupSizeX);
        int gy = Math.Max(1, seq.GroupSizeY);

        float u = ResolveBlendParam(seq.ParamIndex0, seq.ParamStart0, seq.ParamEnd0, gx, poseParams);
        float v = ResolveBlendParam(seq.ParamIndex1, seq.ParamStart1, seq.ParamEnd1, gy, poseParams);

        float fx = u * (gx - 1);
        float fy = v * (gy - 1);
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, gx - 1);
        int x1 = Math.Clamp(x0 + 1, 0, gx - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, gy - 1);
        int y1 = Math.Clamp(y0 + 1, 0, gy - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        Dictionary<string, SourceBonePose> SampleCell(int cx, int cy)
        {
            int idx = Math.Clamp(cy * gx + cx, 0, seq.AnimIndices.Length - 1);
            int animIdx = seq.AnimIndices[idx];
            if ((uint)animIdx >= (uint)Animations.Count)
                return returnRawDelta ? BuildZeroDeltaMap() : BuildBindPoseMap();
            return EvaluateAnimationAtFloatFrame(Animations[animIdx], normalizedCycleOrFrame, isNormalizedCycle, returnRawDelta);
        }

        var p00 = SampleCell(x0, y0);
        if (x0 == x1 && y0 == y1)
            return p00;

        Dictionary<string, SourceBonePose> top = x0 == x1
            ? p00
            : InterpolatePoses(p00, SampleCell(x1, y0), tx);

        if (y0 == y1)
            return top;

        Dictionary<string, SourceBonePose> bottom = x0 == x1
            ? SampleCell(x0, y1)
            : InterpolatePoses(SampleCell(x0, y1), SampleCell(x1, y1), tx);

        return InterpolatePoses(top, bottom, ty);
    }

    private float ResolveBlendParam(
        int paramIdx,
        float paramStart,
        float paramEnd,
        int groupSize,
        IReadOnlyDictionary<string, float>? poseParams)
    {
        if (groupSize <= 1) return 0f;
        if (poseParams is null || (uint)paramIdx >= (uint)PoseParameters.Count)
            return 0.5f;

        var pp = PoseParameters[paramIdx];
        if (!poseParams.TryGetValue(pp.Name, out float val))
            return 0.5f;

        float span = paramEnd - paramStart;
        if (MathF.Abs(span) < 1e-6f)
            return 0.5f;

        if (pp.Loop > 1e-4f)
        {
            float minP = MathF.Min(paramStart, paramEnd);
            float maxP = MathF.Max(paramStart, paramEnd);
            while (val < minP) val += pp.Loop;
            while (val > maxP) val -= pp.Loop;
        }

        return Math.Clamp((val - paramStart) / span, 0f, 1f);
    }

    public Dictionary<string, SourceBonePose> EvaluateAnimationAtFloatFrame(
        SourceMdlAnimInfo anim,
        float cycleOrFrame,
        bool isNormalizedCycle = false,
        bool returnRawDelta = false)
    {
        if (anim.NumFrames <= 1)
            return EvaluateAnimationPoseCore(anim, 0, returnRawDelta);

        int maxFrame = anim.NumFrames - 1;
        float rawFrame = isNormalizedCycle
            ? Math.Clamp(cycleOrFrame, 0f, 1f) * maxFrame
            : Math.Clamp(cycleOrFrame, 0f, maxFrame);
        int f0 = Math.Clamp((int)MathF.Floor(rawFrame), 0, maxFrame);
        int f1 = Math.Clamp(f0 + 1, 0, maxFrame);
        float alpha = rawFrame - f0;

        var p0 = EvaluateAnimationPoseCore(anim, f0, returnRawDelta);
        if (alpha <= 1e-4f || f0 == f1)
            return p0;

        var p1 = EvaluateAnimationPoseCore(anim, f1, returnRawDelta);
        return InterpolatePoses(p0, p1, alpha);
    }

    public Dictionary<string, SourceBonePose> EvaluateAnimationPose(SourceMdlAnimInfo anim, int frame = 0) =>
        EvaluateAnimationPoseCore(anim, frame, returnRawDelta: false);

    public Dictionary<string, SourceBonePose> EvaluateAnimationDelta(SourceMdlAnimInfo anim, int frame = 0) =>
        EvaluateAnimationPoseCore(anim, frame, returnRawDelta: true);

    private Dictionary<string, SourceBonePose> EvaluateAnimationPoseCore(SourceMdlAnimInfo anim, int frame, bool returnRawDelta)
    {
        var result = new SourceBonePose[Bones.Count];
        bool isDelta = (anim.Flags & StudioAnimDelta) != 0;
        for (int i = 0; i < Bones.Count; i++)
        {
            result[i] = returnRawDelta
                ? new SourceBonePose(Vector3.Zero, Quaternion.Identity)
                : new SourceBonePose(Bones[i].LocalPosition, Bones[i].LocalQuaternion);
        }

        if ((anim.Flags & StudioAnimAllZeros) != 0 || anim.NumFrames <= 0)
        {
            return ToNameMap(result);
        }

        int clampedFrame = Math.Clamp(frame, 0, Math.Max(0, anim.NumFrames - 1));
        int animBlock = anim.AnimBlock;
        int animOffset = anim.AnimIndex;
        int localFrame = clampedFrame;

        if (anim.SectionFrames > 0 && anim.SectionIndex != 0)
        {
            int section = clampedFrame / anim.SectionFrames;
            localFrame = clampedFrame - section * anim.SectionFrames;
            int secTableOff = anim.StructOffset + anim.SectionIndex + section * 8;
            if (secTableOff >= 0 && secTableOff + 8 <= _mdl.Length)
            {
                animBlock = ReadInt32(_mdl, secTableOff);
                animOffset = ReadInt32(_mdl, secTableOff + 4);
            }
        }

        byte[] buf;
        int basePtr;
        if (animBlock == 0)
        {
            buf = _mdl;
            basePtr = anim.StructOffset + animOffset;
        }
        else
        {
            if (_ani is null || (uint)animBlock >= (uint)_animBlocks.Length)
                return ToNameMap(result);
            buf = _ani;
            basePtr = _animBlocks[animBlock].Start + animOffset;
        }

        if (basePtr < 0 || basePtr >= buf.Length)
            return ToNameMap(result);

        if ((anim.Flags & StudioFrameAnim) != 0)
        {
            DecodeFrameAnim(buf, basePtr, localFrame, isDelta, returnRawDelta, result);
        }
        else
        {
            DecodeRleAnim(buf, basePtr, localFrame, isDelta, returnRawDelta, result);
        }

        return ToNameMap(result);
    }

    public static Dictionary<string, SourceBonePose> InterpolatePoses(
        IReadOnlyDictionary<string, SourceBonePose> a,
        IReadOnlyDictionary<string, SourceBonePose> b,
        float t)
    {
        float alpha = Math.Clamp(t, 0f, 1f);
        var blended = new Dictionary<string, SourceBonePose>(a.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (boneName, pa) in a)
        {
            if (b.TryGetValue(boneName, out var pb))
            {
                Vector3 pos = Vector3.Lerp(pa.LocalPosition, pb.LocalPosition, alpha);
                Quaternion rot = Quaternion.Slerp(pa.LocalRotation, pb.LocalRotation, alpha);
                if (rot.LengthSquared() > 1e-8f) rot = Quaternion.Normalize(rot);
                else rot = Quaternion.Identity;
                blended[boneName] = new SourceBonePose(pos, rot);
            }
            else
            {
                blended[boneName] = pa;
            }
        }
        return blended;
    }

    /// <summary>
    /// Applies a STUDIO_DELTA overlay (e.g. AimMatrix, Gesture, or $proportiontrick predelta)
    /// additively onto a base bone pose dictionary.
    /// </summary>
    public static void ApplyDeltaOverlay(
        Dictionary<string, SourceBonePose> basePose,
        IReadOnlyDictionary<string, SourceBonePose> deltaPose,
        float weight = 1.0f,
        IReadOnlyDictionary<string, float>? boneWeights = null)
    {
        float gw = Math.Clamp(weight, 0f, 1f);
        if (gw <= 1e-5f) return;

        foreach (var (boneName, delta) in deltaPose)
        {
            if (!basePose.TryGetValue(boneName, out var cur))
                continue;

            float w = gw;
            if (boneWeights is not null && boneWeights.TryGetValue(boneName, out float bw))
                w *= Math.Clamp(bw, 0f, 1f);
            if (w <= 1e-5f) continue;

            Vector3 newPos = cur.LocalPosition + delta.LocalPosition * w;
            Quaternion scaledDeltaRot = w >= 0.9999f
                ? delta.LocalRotation
                : Quaternion.Slerp(Quaternion.Identity, delta.LocalRotation, w);
            Quaternion newRot = Quaternion.Normalize(cur.LocalRotation * scaledDeltaRot);
            basePose[boneName] = new SourceBonePose(newPos, newRot);
        }
    }

    private void DecodeFrameAnim(byte[] buf, int basePtr, int localFrame, bool isDelta, bool returnRawDelta, SourceBonePose[] poses)
    {
        if (basePtr + 24 + Bones.Count > buf.Length) return;

        int constantsOffset = ReadInt32(buf, basePtr);
        int frameOffset = ReadInt32(buf, basePtr + 4);
        int frameLength = ReadInt32(buf, basePtr + 8);

        int flagsPtr = basePtr + 24;
        int constPtr = basePtr + constantsOffset;
        int framePtr = basePtr + frameOffset + localFrame * frameLength;

        for (int i = 0; i < Bones.Count; i++)
        {
            byte f = buf[flagsPtr + i];
            Vector3 pos = isDelta ? Vector3.Zero : Bones[i].LocalPosition;
            Quaternion rot = isDelta ? Quaternion.Identity : Bones[i].LocalQuaternion;

            // Constants stream order in Source MDL v49:
            // CONST_ROT2 (6B) / RAWROT (6B), then RAWPOS (6B) / CONST_POS2 (12B)
            if ((f & FrameConstRot2) != 0 && constPtr + 6 <= buf.Length)
            {
                rot = DecodeQuaternion48S(buf, constPtr);
                constPtr += 6;
            }
            if ((f & FrameRawRot) != 0 && constPtr + 6 <= buf.Length)
            {
                rot = DecodeQuaternion48(buf, constPtr);
                constPtr += 6;
            }
            if ((f & FrameRawPos) != 0 && constPtr + 6 <= buf.Length)
            {
                pos = DecodeVector48(buf, constPtr);
                constPtr += 6;
            }
            if ((f & FrameConstPos2) != 0 && constPtr + 12 <= buf.Length)
            {
                pos = ReadVector3(buf, constPtr);
                constPtr += 12;
            }

            // Per-frame stream order:
            // ANIM_ROT2 (6B) / ANIMROT (6B), then ANIMPOS (6B) / FULLANIMPOS (12B)
            if ((f & FrameAnimRot2) != 0 && framePtr + 6 <= buf.Length)
            {
                rot = DecodeQuaternion48S(buf, framePtr);
                framePtr += 6;
            }
            if ((f & FrameAnimRot) != 0 && framePtr + 6 <= buf.Length)
            {
                rot = DecodeQuaternion48(buf, framePtr);
                framePtr += 6;
            }
            if ((f & FrameAnimPos) != 0 && framePtr + 6 <= buf.Length)
            {
                pos = DecodeVector48(buf, framePtr);
                framePtr += 6;
            }
            if ((f & FrameFullAnimPos) != 0 && framePtr + 12 <= buf.Length)
            {
                pos = ReadVector3(buf, framePtr);
                framePtr += 12;
            }

            if (isDelta && !returnRawDelta)
            {
                pos = Bones[i].LocalPosition + pos;
                rot = Quaternion.Normalize(Bones[i].LocalQuaternion * rot);
            }
            else if (!isDelta && returnRawDelta)
            {
                pos -= Bones[i].LocalPosition;
                rot = Quaternion.Normalize(Quaternion.Conjugate(Bones[i].LocalQuaternion) * rot);
            }

            poses[i] = new SourceBonePose(pos, rot);
        }
    }

    private void DecodeRleAnim(byte[] buf, int basePtr, int localFrame, bool isDelta, bool returnRawDelta, SourceBonePose[] poses)
    {
        int ptr = basePtr;
        int guard = 0;
        while (ptr + 4 <= buf.Length && guard++ < Bones.Count + 4)
        {
            byte boneId = buf[ptr];
            byte flags = buf[ptr + 1];
            short nextOffset = ReadInt16(buf, ptr + 2);

            if (boneId == 255) break;
            if (boneId < Bones.Count)
            {
                int dataPtr = ptr + 4;
                bool boneDelta = isDelta || (flags & RleDelta) != 0;
                Vector3 pos = boneDelta ? Vector3.Zero : Bones[boneId].LocalPosition;
                Quaternion rot = boneDelta ? Quaternion.Identity : Bones[boneId].LocalQuaternion;

                if ((flags & RleRawRot2) != 0 && dataPtr + 8 <= buf.Length)
                {
                    rot = DecodeQuaternion64(buf, dataPtr);
                    dataPtr += 8;
                }
                else if ((flags & RleRawRot) != 0 && dataPtr + 6 <= buf.Length)
                {
                    rot = DecodeQuaternion48(buf, dataPtr);
                    dataPtr += 6;
                }
                else if ((flags & RleAnimRot) != 0 && dataPtr + 6 <= buf.Length)
                {
                    var euler = Bones[boneId].LocalEuler;
                    if (boneDelta) euler = Vector3.Zero;
                    float rx = euler.X + ReadRleTrack(buf, dataPtr, 0, localFrame) * Bones[boneId].RotScale.X;
                    float ry = euler.Y + ReadRleTrack(buf, dataPtr, 1, localFrame) * Bones[boneId].RotScale.Y;
                    float rz = euler.Z + ReadRleTrack(buf, dataPtr, 2, localFrame) * Bones[boneId].RotScale.Z;
                    var rotMat = Matrix4x4.CreateRotationX(rx) * Matrix4x4.CreateRotationY(ry) * Matrix4x4.CreateRotationZ(rz);
                    rot = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));
                    dataPtr += 6;
                }

                if ((flags & RleRawPos) != 0 && dataPtr + 6 <= buf.Length)
                {
                    pos = DecodeVector48(buf, dataPtr);
                }
                else if ((flags & RleAnimPos) != 0 && dataPtr + 6 <= buf.Length)
                {
                    float px = pos.X + ReadRleTrack(buf, dataPtr, 0, localFrame) * Bones[boneId].PosScale.X;
                    float py = pos.Y + ReadRleTrack(buf, dataPtr, 1, localFrame) * Bones[boneId].PosScale.Y;
                    float pz = pos.Z + ReadRleTrack(buf, dataPtr, 2, localFrame) * Bones[boneId].PosScale.Z;
                    pos = new Vector3(px, py, pz);
                }

                if (boneDelta && !returnRawDelta)
                {
                    pos = Bones[boneId].LocalPosition + pos;
                    rot = Quaternion.Normalize(Bones[boneId].LocalQuaternion * rot);
                }
                else if (!boneDelta && returnRawDelta)
                {
                    pos -= Bones[boneId].LocalPosition;
                    rot = Quaternion.Normalize(Quaternion.Conjugate(Bones[boneId].LocalQuaternion) * rot);
                }

                poses[boneId] = new SourceBonePose(pos, rot);
            }

            if (nextOffset <= 0) break;
            ptr += nextOffset;
        }
    }

    private static float ReadRleTrack(byte[] buf, int valuePtrTable, int axis, int frame)
    {
        short relOffset = ReadInt16(buf, valuePtrTable + axis * 2);
        if (relOffset == 0) return 0f;
        int ptr = valuePtrTable + relOffset;
        if (ptr < 0 || ptr + 2 > buf.Length) return 0f;

        int k = frame;
        int guard = 0;
        while (ptr + 2 <= buf.Length && guard++ < 4096)
        {
            byte valid = buf[ptr];
            byte total = buf[ptr + 1];
            if (total == 0) return 0f;
            if (k < total)
            {
                int idx = Math.Min(k, Math.Max(0, valid - 1));
                int valPtr = ptr + 2 + idx * 2;
                return valPtr + 2 <= buf.Length ? ReadInt16(buf, valPtr) : 0f;
            }
            k -= total;
            ptr += 2 + valid * 2;
        }
        return 0f;
    }

    /// <summary>
    /// Decodes Valve Source MDL v49 Quaternion48S (3 x uint16 smallest-three encoding).
    /// Missing component index 0=W, 1=X, 2=Y, 3=Z; sign bit is bit 15 of word 2.
    /// </summary>
    public static Quaternion DecodeQuaternion48S(byte[] buf, int offset)
    {
        ushort w0 = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2));
        ushort w1 = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 2, 2));
        ushort w2 = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 4, 2));

        const float scale = 1.0f / (1.41421356237f * 16384.0f);
        float a = ((w0 & 0x7FFF) - 16384) * scale;
        float b = ((w1 & 0x7FFF) - 16384) * scale;
        float c = ((w2 & 0x7FFF) - 16384) * scale;

        int missing = (((w0 >> 15) & 1) << 1) | ((w1 >> 15) & 1);
        bool neg = ((w2 >> 15) & 1) != 0;

        float rem = MathF.Max(0f, 1.0f - a * a - b * b - c * c);
        float d = MathF.Sqrt(rem) * (neg ? -1.0f : 1.0f);

        // Valve Quaternion48S stores the 3 smallest components in cyclic order starting after the missing index:
        // missing index: 0=W(3), 1=X(0), 2=Y(1), 3=Z(2)
        //   0 (missing W): X=a, Y=b, Z=c, W=d
        //   1 (missing X): X=d, Y=a, Z=b, W=c
        //   2 (missing Y): X=c, Y=d, Z=a, W=b
        //   3 (missing Z): X=b, Y=c, Z=d, W=a
        Quaternion q = missing switch
        {
            0 => new Quaternion(a, b, c, d),
            1 => new Quaternion(d, a, b, c),
            2 => new Quaternion(c, d, a, b),
            _ => new Quaternion(b, c, d, a)
        };
        return q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    public static Quaternion DecodeQuaternion48(byte[] buf, int offset)
    {
        ushort xBits = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2));
        ushort yBits = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 2, 2));
        ushort zBits = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 4, 2));

        float x = (xBits - 32768) * (1.0f / 32768.0f);
        float y = (yBits - 32768) * (1.0f / 32768.0f);
        float z = ((zBits & 0x7FFF) - 16384) * (1.0f / 16384.0f);
        float w = MathF.Sqrt(MathF.Max(0f, 1.0f - x * x - y * y - z * z));
        if ((zBits & 0x8000) != 0) w = -w;
        return Quaternion.Normalize(new Quaternion(x, y, z, w));
    }

    public static Quaternion DecodeQuaternion64(byte[] buf, int offset)
    {
        ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset, 8));
        int xi = (int)(bits & 0x1FFFFF);
        int yi = (int)((bits >> 21) & 0x1FFFFF);
        int zi = (int)((bits >> 42) & 0x1FFFFF);
        bool wNeg = ((bits >> 63) & 1) != 0;

        float x = (xi - 1048576) * (1.0f / 1048576.5f);
        float y = (yi - 1048576) * (1.0f / 1048576.5f);
        float z = (zi - 1048576) * (1.0f / 1048576.5f);
        float w = MathF.Sqrt(MathF.Max(0f, 1.0f - x * x - y * y - z * z));
        if (wNeg) w = -w;
        return Quaternion.Normalize(new Quaternion(x, y, z, w));
    }

    public static Vector3 DecodeVector48(byte[] buf, int offset)
    {
        ushort hx = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2));
        ushort hy = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 2, 2));
        ushort hz = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 4, 2));
        return new Vector3(
            (float)BitConverter.UInt16BitsToHalf(hx),
            (float)BitConverter.UInt16BitsToHalf(hy),
            (float)BitConverter.UInt16BitsToHalf(hz));
    }

    private Dictionary<string, SourceBonePose> BuildBindPoseMap()
    {
        var map = new Dictionary<string, SourceBonePose>(Bones.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var b in Bones)
            map[b.Name] = new SourceBonePose(b.LocalPosition, b.LocalQuaternion);
        return map;
    }

    private Dictionary<string, SourceBonePose> BuildZeroDeltaMap()
    {
        var map = new Dictionary<string, SourceBonePose>(Bones.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var b in Bones)
            map[b.Name] = new SourceBonePose(Vector3.Zero, Quaternion.Identity);
        return map;
    }

    private Dictionary<string, SourceBonePose> ToNameMap(SourceBonePose[] poses)
    {
        var map = new Dictionary<string, SourceBonePose>(Bones.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Bones.Count; i++)
            map[Bones[i].Name] = poses[i];
        return map;
    }

    private static int ReadInt32(byte[] buf, int offset) => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
    private static short ReadInt16(byte[] buf, int offset) => BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset, 2));
    private static float ReadSingle(byte[] buf, int offset) => BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(offset, 4));
    private static Vector3 ReadVector3(byte[] buf, int offset) => new(ReadSingle(buf, offset), ReadSingle(buf, offset + 4), ReadSingle(buf, offset + 8));

    private static string ReadNullTerminatedAscii(byte[] buf, int offset, int maxLen)
    {
        if (offset < 0 || offset >= buf.Length) return string.Empty;
        int end = Math.Min(buf.Length, offset + maxLen);
        int len = 0;
        while (offset + len < end && buf[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(buf, offset, len);
    }
}
