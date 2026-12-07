using System.Numerics;

namespace Manikin.Core.Models;

public enum HumanoidBone
{
    None = 0,
    Hips,
    Spine,
    Chest,
    UpperChest,
    Neck,
    Head,
    LeftEye,
    RightEye,
    Jaw,

    LeftUpperLeg,
    LeftLowerLeg,
    LeftFoot,
    LeftToes,
    RightUpperLeg,
    RightLowerLeg,
    RightFoot,
    RightToes,

    LeftShoulder,
    LeftUpperArm,
    LeftLowerArm,
    LeftHand,
    RightShoulder,
    RightUpperArm,
    RightLowerArm,
    RightHand,

    LeftThumbProximal,
    LeftThumbIntermediate,
    LeftThumbDistal,
    LeftIndexProximal,
    LeftIndexIntermediate,
    LeftIndexDistal,
    LeftMiddleProximal,
    LeftMiddleIntermediate,
    LeftMiddleDistal,
    LeftRingProximal,
    LeftRingIntermediate,
    LeftRingDistal,
    LeftLittleProximal,
    LeftLittleIntermediate,
    LeftLittleDistal,

    RightThumbProximal,
    RightThumbIntermediate,
    RightThumbDistal,
    RightIndexProximal,
    RightIndexIntermediate,
    RightIndexDistal,
    RightMiddleProximal,
    RightMiddleIntermediate,
    RightMiddleDistal,
    RightRingProximal,
    RightRingIntermediate,
    RightRingDistal,
    RightLittleProximal,
    RightLittleIntermediate,
    RightLittleDistal
}

public sealed class AvatarBone
{
    public int Index { get; set; }
    public int ParentIndex { get; set; } = -1;
    public string Name { get; set; } = string.Empty;
    public Vector3 LocalPosition { get; set; }
    public Quaternion LocalRotation { get; set; } = Quaternion.Identity;
    public Vector3 LocalScale { get; set; } = Vector3.One;
    public Matrix4x4 WorldMatrix { get; set; } = Matrix4x4.Identity;
    public HumanoidBone HumanoidRole { get; set; } = HumanoidBone.None;
    public bool IsSpringBone { get; set; }
}

public struct BoneWeight4
{
    public int Bone0;
    public int Bone1;
    public int Bone2;
    public int Bone3;
    public float Weight0;
    public float Weight1;
    public float Weight2;
    public float Weight3;

    public static BoneWeight4 Single(int boneIndex) => new()
    {
        Bone0 = boneIndex,
        Weight0 = 1.0f
    };

    public readonly void GetPairs(Span<(int Bone, float Weight)> buffer)
    {
        buffer[0] = (Bone0, Weight0);
        buffer[1] = (Bone1, Weight1);
        buffer[2] = (Bone2, Weight2);
        buffer[3] = (Bone3, Weight3);
    }
}

public struct AvatarVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
    public BoneWeight4 Weights;
}

public sealed class AvatarSubMesh
{
    public int MaterialIndex { get; set; } = -1;
    public int StartVertex { get; set; }
    public int VertexCount { get; set; }
}

public sealed class AvatarBlendShapeChannel
{
    public string Name { get; set; } = string.Empty;
    public int[] VertexIndices { get; set; } = [];
    public Vector3[] PositionDeltas { get; set; } = [];
    public Vector3[] NormalDeltas { get; set; } = [];
    public float AppliedWeight { get; set; }

    /// <summary>
    /// Computes the remaining flex position &amp; normal deltas from the current baked base mesh
    /// (<see cref="AppliedWeight"/> = w0) to full 100% activation: <c>((100 - w0) / 100) * delta</c>,
    /// preventing double-application when an already-baked shape is also exported as a DMX/VTA facial flex.
    /// </summary>
    public (Vector3[] PositionDeltas, Vector3[] NormalDeltas) ComputeRemainingFlexDeltas()
    {
        float remainingScale = Math.Clamp((100f - AppliedWeight) * 0.01f, 0f, 1f);
        var pos = new Vector3[PositionDeltas.Length];
        for (int i = 0; i < PositionDeltas.Length; i++)
            pos[i] = PositionDeltas[i] * remainingScale;

        var nrm = new Vector3[NormalDeltas.Length];
        for (int i = 0; i < NormalDeltas.Length; i++)
            nrm[i] = NormalDeltas[i] * remainingScale;

        return (pos, nrm);
    }

    public AvatarBlendShapeChannel Clone(bool resetWeight = false) => new()
    {
        Name = Name,
        VertexIndices = VertexIndices.Length == 0 ? [] : (int[])VertexIndices.Clone(),
        PositionDeltas = PositionDeltas.Length == 0 ? [] : (Vector3[])PositionDeltas.Clone(),
        NormalDeltas = NormalDeltas.Length == 0 ? [] : (Vector3[])NormalDeltas.Clone(),
        AppliedWeight = resetWeight ? 0f : AppliedWeight
    };
}

public sealed class AvatarMeshPart
{
    public string Name { get; set; } = string.Empty;
    public int SourceNodeIndex { get; set; } = -1;
    public bool DefaultActive { get; set; } = true;
    /// <summary>
    /// True when <see cref="Vertices"/> already include each channel's <see cref="AvatarBlendShapeChannel.AppliedWeight"/>
    /// (e.g. from Unity's <c>SkinnedMeshRenderer.BakeMesh</c> or after <see cref="BakeInitialBlendShapes"/> has run).
    /// </summary>
    public bool BlendShapesPreBakedIntoVertices { get; set; }
    public List<AvatarVertex> Vertices { get; } = [];
    public List<AvatarSubMesh> SubMeshes { get; } = [];
    public List<AvatarBlendShapeChannel> BlendShapes { get; } = [];

    /// <summary>
    /// Pristine pre-deformation, pre-deletion mesh snapshot captured right after import/assembly
    /// so dynamic BlendShape/ShapeChanger/AAO/Animator rules can be re-evaluated non-destructively.
    /// </summary>
    public List<AvatarVertex> BaseVertices { get; } = [];
    public List<AvatarSubMesh> BaseSubMeshes { get; } = [];
    public List<AvatarBlendShapeChannel> BaseBlendShapes { get; } = [];
    public Dictionary<string, float> InitialBlendShapeWeights { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional pre-NDMF / pre-shrink / unmasked intact mesh snapshot (Bridge v19+) used as the 1P bare-arm
    /// fallback when no external arm-covering clothing part is enabled in 1P.
    /// </summary>
    public AvatarMeshPart? Intact1PMesh { get; set; }

    public bool HasBaseSnapshot => BaseVertices.Count > 0;
    public int TriangleCount => Vertices.Count / 3;

    public void CaptureBaseSnapshot()
    {
        BaseVertices.Clear();
        BaseVertices.AddRange(Vertices);

        BaseSubMeshes.Clear();
        foreach (var sm in SubMeshes)
        {
            BaseSubMeshes.Add(new AvatarSubMesh
            {
                MaterialIndex = sm.MaterialIndex,
                StartVertex = sm.StartVertex,
                VertexCount = sm.VertexCount
            });
        }

        BaseBlendShapes.Clear();
        foreach (var bs in BlendShapes)
        {
            BaseBlendShapes.Add(bs.Clone(resetWeight: true));
        }
    }

    public void ResetToBaseSnapshot()
    {
        if (!HasBaseSnapshot) return;

        Vertices.Clear();
        Vertices.AddRange(BaseVertices);

        SubMeshes.Clear();
        foreach (var sm in BaseSubMeshes)
        {
            SubMeshes.Add(new AvatarSubMesh
            {
                MaterialIndex = sm.MaterialIndex,
                StartVertex = sm.StartVertex,
                VertexCount = sm.VertexCount
            });
        }

        BlendShapes.Clear();
        foreach (var bs in BaseBlendShapes)
        {
            BlendShapes.Add(bs.Clone(resetWeight: true));
        }
    }

    public AvatarMeshPart CloneForEvaluation()
    {
        var clone = new AvatarMeshPart
        {
            Name = Name,
            SourceNodeIndex = SourceNodeIndex,
            DefaultActive = DefaultActive,
            BlendShapesPreBakedIntoVertices = !HasBaseSnapshot && BlendShapesPreBakedIntoVertices
        };

        if (HasBaseSnapshot)
        {
            clone.Vertices.AddRange(BaseVertices);
            foreach (var sm in BaseSubMeshes)
            {
                clone.SubMeshes.Add(new AvatarSubMesh
                {
                    MaterialIndex = sm.MaterialIndex,
                    StartVertex = sm.StartVertex,
                    VertexCount = sm.VertexCount
                });
            }
            foreach (var bs in BaseBlendShapes)
            {
                clone.BlendShapes.Add(bs.Clone(resetWeight: true));
            }
        }
        else
        {
            clone.Vertices.AddRange(Vertices);
            foreach (var sm in SubMeshes)
            {
                clone.SubMeshes.Add(new AvatarSubMesh
                {
                    MaterialIndex = sm.MaterialIndex,
                    StartVertex = sm.StartVertex,
                    VertexCount = sm.VertexCount
                });
            }
            foreach (var bs in BlendShapes)
            {
                clone.BlendShapes.Add(bs.Clone(resetWeight: false));
            }
        }

        foreach (var kv in InitialBlendShapeWeights)
        {
            clone.InitialBlendShapeWeights[kv.Key] = kv.Value;
        }

        clone.Intact1PMesh = Intact1PMesh?.CloneForEvaluation();

        return clone;
    }

    /// <summary>
    /// Bakes all non-zero initial BlendShape weights (<see cref="InitialBlendShapeWeights"/> or unbaked
    /// <see cref="AvatarBlendShapeChannel.AppliedWeight"/>) directly into <see cref="Vertices"/> (both positions
    /// and normals) without ever double-applying weights already baked by Unity <c>SkinnedMeshRenderer.BakeMesh</c>.
    /// </summary>
    public int BakeInitialBlendShapes()
    {
        if (BlendShapes.Count == 0 || Vertices.Count == 0)
        {
            BlendShapesPreBakedIntoVertices = true;
            return 0;
        }

        int bakedCount = 0;
        if (!BlendShapesPreBakedIntoVertices)
        {
            for (int i = 0; i < BlendShapes.Count; i++)
            {
                var ch = BlendShapes[i];
                float targetW = InitialBlendShapeWeights.TryGetValue(ch.Name, out float initW)
                    ? initW
                    : ch.AppliedWeight;
                ch.AppliedWeight = 0f;
                if (MathF.Abs(targetW) > 1e-4f)
                {
                    if (ApplyBlendShapeWeight(i, targetW))
                        bakedCount++;
                }
            }
            BlendShapesPreBakedIntoVertices = true;
        }
        else if (InitialBlendShapeWeights.Count > 0)
        {
            for (int i = 0; i < BlendShapes.Count; i++)
            {
                var ch = BlendShapes[i];
                if (InitialBlendShapeWeights.TryGetValue(ch.Name, out float targetW) &&
                    MathF.Abs(targetW - ch.AppliedWeight) > 1e-4f)
                {
                    if (ApplyBlendShapeWeight(i, targetW))
                        bakedCount++;
                }
            }
        }

        return bakedCount;
    }

    public bool ApplyBlendShapeWeight(int index, float weight0To100)
    {
        if (index < 0 || index >= BlendShapes.Count)
            return false;
        if (!float.IsFinite(weight0To100))
            return false;

        var channel = BlendShapes[index];
        float deltaFactor = (weight0To100 - channel.AppliedWeight) * 0.01f;
        channel.AppliedWeight = weight0To100;

        if (MathF.Abs(deltaFactor) < 1e-6f || channel.VertexIndices.Length == 0)
            return true;

        int count = Math.Min(channel.VertexIndices.Length, channel.PositionDeltas.Length);
        bool hasNormalDeltas = channel.NormalDeltas.Length >= count;
        float maxDeltaSq = 0f;
        HashSet<int>? affectedVerts = hasNormalDeltas ? null : [];

        for (int i = 0; i < count; i++)
        {
            int vi = channel.VertexIndices[i];
            if ((uint)vi >= (uint)Vertices.Count) continue;
            var v = Vertices[vi];
            var dp = channel.PositionDeltas[i] * deltaFactor;
            v.Position += dp;
            if (hasNormalDeltas)
            {
                var n = v.Normal + channel.NormalDeltas[i] * deltaFactor;
                float nLenSq = n.LengthSquared();
                if (nLenSq > 1e-10f)
                {
                    v.Normal = n / MathF.Sqrt(nLenSq);
                }
            }
            else
            {
                float dSq = dp.LengthSquared();
                if (dSq > maxDeltaSq) maxDeltaSq = dSq;
                affectedVerts!.Add(vi);
            }
            Vertices[vi] = v;
        }

        // If the FBX blendshape did not carry normal offsets and the deformation is significant (>1mm),
        // recalculate smooth vertex normals across adjacent triangles for the deformed region.
        if (!hasNormalDeltas && affectedVerts is { Count: > 0 } && maxDeltaSq > 1e-6f)
        {
            RecalculateSmoothNormalsForVertices(affectedVerts);
        }
        return true;
    }

    private void RecalculateSmoothNormalsForVertices(HashSet<int> affectedVerts)
    {
        static (int X, int Y, int Z) QuantizePos(Vector3 p) =>
            ((int)MathF.Round(p.X * 10000f), (int)MathF.Round(p.Y * 10000f), (int)MathF.Round(p.Z * 10000f));

        var affectedPositions = new HashSet<(int, int, int)>();
        foreach (int vi in affectedVerts)
        {
            if ((uint)vi < (uint)Vertices.Count)
            {
                affectedPositions.Add(QuantizePos(Vertices[vi].Position));
            }
        }

        if (affectedPositions.Count == 0) return;

        var accum = new Dictionary<(int, int, int), Vector3>(affectedPositions.Count);
        int triCount = Vertices.Count / 3;
        for (int t = 0; t < triCount; t++)
        {
            int i0 = t * 3;
            var v0 = Vertices[i0];
            var v1 = Vertices[i0 + 1];
            var v2 = Vertices[i0 + 2];

            var q0 = QuantizePos(v0.Position);
            var q1 = QuantizePos(v1.Position);
            var q2 = QuantizePos(v2.Position);

            if (!affectedPositions.Contains(q0) && !affectedPositions.Contains(q1) && !affectedPositions.Contains(q2))
                continue;

            var faceNormal = Vector3.Cross(v1.Position - v0.Position, v2.Position - v0.Position);
            if (faceNormal.LengthSquared() <= 1e-14f)
                continue;

            // Preserve original mesh winding orientation.
            var origAvg = v0.Normal + v1.Normal + v2.Normal;
            if (origAvg.LengthSquared() > 1e-10f && Vector3.Dot(faceNormal, origAvg) < 0f)
            {
                faceNormal = -faceNormal;
            }

            if (affectedPositions.Contains(q0))
                accum[q0] = accum.TryGetValue(q0, out var a0) ? a0 + faceNormal : faceNormal;
            if (affectedPositions.Contains(q1))
                accum[q1] = accum.TryGetValue(q1, out var a1) ? a1 + faceNormal : faceNormal;
            if (affectedPositions.Contains(q2))
                accum[q2] = accum.TryGetValue(q2, out var a2) ? a2 + faceNormal : faceNormal;
        }

        foreach (int vi in affectedVerts)
        {
            if ((uint)vi >= (uint)Vertices.Count) continue;
            var v = Vertices[vi];
            var q = QuantizePos(v.Position);
            if (accum.TryGetValue(q, out var n) && n.LengthSquared() > 1e-12f)
            {
                v.Normal = Vector3.Normalize(n);
                Vertices[vi] = v;
            }
        }
    }

    public bool ApplyBlendShapeWeight(string name, float weight0To100)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        for (int i = 0; i < BlendShapes.Count; i++)
        {
            if (string.Equals(BlendShapes[i].Name, name, StringComparison.Ordinal))
                return ApplyBlendShapeWeight(i, weight0To100);
        }

        for (int i = 0; i < BlendShapes.Count; i++)
        {
            if (string.Equals(BlendShapes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return ApplyBlendShapeWeight(i, weight0To100);
        }

        return false;
    }

    /// <summary>
    /// Removes triangles matching <paramref name="shouldRemoveTriangle"/> (given triangle index 0..TriangleCount-1),
    /// compacting Vertices, updating SubMeshes, and remapping BlendShapes.
    /// Returns the number of removed triangles.
    /// </summary>
    public int RemoveTriangles(Func<int, bool> shouldRemoveTriangle)
    {
        int triCount = Vertices.Count / 3;
        if (triCount == 0) return 0;

        bool[] keepTri = new bool[triCount];
        int keptTris = 0;
        for (int t = 0; t < triCount; t++)
        {
            if (!shouldRemoveTriangle(t))
            {
                keepTri[t] = true;
                keptTris++;
            }
        }

        int removedTris = triCount - keptTris;
        if (removedTris == 0) return 0;

        int[] oldToNewVertex = new int[Vertices.Count];
        Array.Fill(oldToNewVertex, -1);

        var newVerts = new List<AvatarVertex>(keptTris * 3);
        var newSubMeshes = new List<AvatarSubMesh>(SubMeshes.Count);

        if (SubMeshes.Count > 0)
        {
            foreach (var sm in SubMeshes)
            {
                int newStart = newVerts.Count;
                int smTriStart = sm.StartVertex / 3;
                int smTriCount = sm.VertexCount / 3;
                for (int t = smTriStart; t < smTriStart + smTriCount && t < triCount; t++)
                {
                    if (!keepTri[t]) continue;
                    int b = t * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        oldToNewVertex[b + c] = newVerts.Count;
                        newVerts.Add(Vertices[b + c]);
                    }
                }
                int newCount = newVerts.Count - newStart;
                if (newCount > 0)
                {
                    newSubMeshes.Add(new AvatarSubMesh
                    {
                        MaterialIndex = sm.MaterialIndex,
                        StartVertex = newStart,
                        VertexCount = newCount
                    });
                }
            }
        }
        else
        {
            for (int t = 0; t < triCount; t++)
            {
                if (!keepTri[t]) continue;
                int b = t * 3;
                for (int c = 0; c < 3; c++)
                {
                    oldToNewVertex[b + c] = newVerts.Count;
                    newVerts.Add(Vertices[b + c]);
                }
            }
        }

        Vertices.Clear();
        Vertices.AddRange(newVerts);
        SubMeshes.Clear();
        SubMeshes.AddRange(newSubMeshes);

        foreach (var ch in BlendShapes)
        {
            if (ch.VertexIndices.Length == 0) continue;
            bool hasNormals = ch.NormalDeltas.Length >= ch.VertexIndices.Length;
            var remappedIdx = new List<int>(ch.VertexIndices.Length);
            var remappedPos = new List<Vector3>(ch.PositionDeltas.Length);
            var remappedNrm = hasNormals ? new List<Vector3>(ch.NormalDeltas.Length) : null;

            int len = Math.Min(ch.VertexIndices.Length, ch.PositionDeltas.Length);
            for (int i = 0; i < len; i++)
            {
                int oldVi = ch.VertexIndices[i];
                if ((uint)oldVi >= (uint)oldToNewVertex.Length) continue;
                int newVi = oldToNewVertex[oldVi];
                if (newVi < 0) continue;
                remappedIdx.Add(newVi);
                remappedPos.Add(ch.PositionDeltas[i]);
                if (remappedNrm is not null)
                    remappedNrm.Add(ch.NormalDeltas[i]);
            }

            ch.VertexIndices = remappedIdx.ToArray();
            ch.PositionDeltas = remappedPos.ToArray();
            if (remappedNrm is not null)
                ch.NormalDeltas = remappedNrm.ToArray();
        }

        return removedTris;
    }
}

public sealed class AvatarPackageEntry
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string AssetPath { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty; // "PrefabVariant", "Prefab", "Scene", "Fbx"
    public int Score { get; init; }

    public override string ToString() => DisplayName;
}

public sealed class AvatarTexture
{
    public string Name { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public byte[] EncodedBytes { get; set; } = [];
}

public enum MaterialAlphaMode
{
    Opaque = 0,
    Cutout = 1,
    Translucent = 2
}

public enum MaterialCullMode
{
    Off = 0,
    Front = 1,
    Back = 2
}

public sealed class AvatarMaterial
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TextureHint { get; set; } = string.Empty;
    public AvatarTexture? MainTexture { get; set; }
    public Vector4 BaseColor { get; set; } = Vector4.One;
    public bool ForceAlphaTest { get; set; }
    public MaterialAlphaMode AlphaMode { get; set; } = MaterialAlphaMode.Opaque;
    public float AlphaCutoff { get; set; } = 0.5f;
    public int RenderQueue { get; set; } = -1;
    public MaterialCullMode CullMode { get; set; } = MaterialCullMode.Off;
    public bool HasExplicitUnityMaterial { get; set; }
}

public sealed class SpringBoneChain
{
    public string Name { get; set; } = string.Empty;
    public List<int> BoneIndices { get; } = [];
}

public sealed class PhysBoneChainSpec
{
    public int RootBoneIndex { get; set; } = -1;
    public List<int> IgnoreBoneIndices { get; } = [];
    /// <summary>Endpoint offset in Right-Handed Y-Up meters.</summary>
    public Vector3 EndpointPosition { get; set; }
    /// <summary>"None", "Angle", "Hinge", or "Polar".</summary>
    public string LimitType { get; set; } = "None";
    public float MaxAngleX { get; set; } = 45f;
    public float MaxAngleZ { get; set; }
    /// <summary>Limit rotation Euler angles (degrees).</summary>
    public Vector3 LimitRotation { get; set; }
    public float Pull { get; set; } = 0.2f;
    public float Spring { get; set; } = 0.2f;
    public float Stiffness { get; set; } = 0.2f;
    public float Gravity { get; set; }
    public float GravityFalloff { get; set; }
    public float Immobile { get; set; }
    public float Radius { get; set; }
    public List<int> ColliderIndices { get; } = [];
}

public sealed class PhysBoneColliderSpec
{
    public int Index { get; set; }
    public int BoneIndex { get; set; } = -1;
    public HumanoidBone HumanBone { get; set; } = HumanoidBone.None;
    /// <summary>"Sphere", "Capsule", or "Plane".</summary>
    public string ShapeType { get; set; } = "Sphere";
    public float Radius { get; set; } = 0.05f;
    public float Height { get; set; }
    /// <summary>Collider local position in Right-Handed Y-Up meters.</summary>
    public Vector3 Position { get; set; }
    /// <summary>Collider local rotation in Right-Handed Y-Up.</summary>
    public Quaternion Rotation { get; set; } = Quaternion.Identity;
    public bool InsideBounds { get; set; }
}

public enum BoneConstraintType
{
    Parent,
    Position,
    Rotation,
    Scale,
    Aim
}

public sealed record BoneConstraintSourceSpec(
    int BoneIndex,
    float Weight,
    Vector3 TranslationOffset = default,
    Vector3 RotationOffset = default);

public sealed class BoneConstraintSpec
{
    public BoneConstraintType Type { get; set; } = BoneConstraintType.Rotation;
    public int TargetBoneIndex { get; set; } = -1;
    public float GlobalWeight { get; set; } = 1.0f;
    public bool Locked { get; set; } = true;
    public bool AffectsPositionX { get; set; }
    public bool AffectsPositionY { get; set; }
    public bool AffectsPositionZ { get; set; }
    public bool AffectsRotationX { get; set; }
    public bool AffectsRotationY { get; set; }
    public bool AffectsRotationZ { get; set; }
    public bool AffectsScaleX { get; set; }
    public bool AffectsScaleY { get; set; }
    public bool AffectsScaleZ { get; set; }
    public Vector3 TranslationAtRest { get; set; }
    public Vector3 RotationAtRest { get; set; }
    public Vector3 ScaleAtRest { get; set; } = Vector3.One;
    public Vector3 TranslationOffset { get; set; }
    public Vector3 RotationOffset { get; set; }
    public Vector3 ScaleOffset { get; set; } = Vector3.One;
    public Vector3 AimVector { get; set; } = Vector3.UnitZ;
    public Vector3 UpVector { get; set; } = Vector3.UnitY;
    public List<BoneConstraintSourceSpec> Sources { get; } = [];

    public bool AffectsAnyPosition => AffectsPositionX || AffectsPositionY || AffectsPositionZ;
    public bool AffectsAnyRotation => AffectsRotationX || AffectsRotationY || AffectsRotationZ;
}

public sealed record RotationConstraintSourceSpec(int BoneIndex, float Weight);

public sealed class RotationConstraintSpec
{
    public int TargetBoneIndex { get; set; } = -1;
    public float GlobalWeight { get; set; } = 1.0f;
    public bool AffectsX { get; set; } = true;
    public bool AffectsY { get; set; } = true;
    public bool AffectsZ { get; set; } = true;
    public List<RotationConstraintSourceSpec> Sources { get; } = [];
}

public sealed class AvatarFacialMapping
{
    public string? VisemeMeshName { get; set; }
    /// <summary>VRChat 15-element viseme blendshape names: sil, PP, FF, TH, DD, kk, CH, SS, nn, RR, aa, E, ih, oh, ou.</summary>
    public string[] VisemeBlendShapes { get; set; } = [];
    public string? EyelidsMeshName { get; set; }
    public string? BlinkBlendShape { get; set; }
    public string? LookUpBlendShape { get; set; }
    public string? LookDownBlendShape { get; set; }
}

/// <summary>
/// Single-source-of-truth descriptor for a toggleable PhysBone / spring-bone chain discovered in an
/// <see cref="AvatarScene"/>. Consumed by both the desktop UI and <c>AvatarRetargetPipeline</c>.
/// </summary>
public sealed record PhysBoneChainInfo(
    string RootBoneName,
    string DisplayName,
    int BoneCount,
    bool DefaultEnabled);

/// <summary>
/// Unified intermediate avatar scene in Right-Handed Y-Up Meters (+X right, +Y up, +Z forward),
/// with OpenGL UV convention (V=0 at bottom, V=1 at top).
/// </summary>
public sealed class AvatarScene
{
    public string Name { get; set; } = "Avatar";
    public string SourcePath { get; set; } = string.Empty;
    public string SourceFormat { get; set; } = string.Empty;
    public int BridgeVersion { get; set; }
    public float OriginalUnitMeters { get; set; } = 1.0f;
    public List<AvatarBone> Bones { get; } = [];
    public List<AvatarMeshPart> MeshParts { get; } = [];
    public List<AvatarMaterial> Materials { get; } = [];
    public List<SpringBoneChain> SpringChains { get; } = [];
    public List<PhysBoneChainSpec> PhysBones { get; } = [];
    public List<PhysBoneColliderSpec> PhysBoneColliders { get; } = [];
    public List<BoneConstraintSpec> Constraints { get; } = [];
    public List<RotationConstraintSpec> RotationConstraints { get; } = [];
    public AvatarFacialMapping? FacialMapping { get; set; }
    public List<AvatarPackageEntry> AvailableEntries { get; } = [];
    public string? SelectedEntryId { get; set; }
    public byte[]? ThumbnailImageBytes { get; set; }
    public List<string> Diagnostics { get; } = [];

    public int TotalTriangles => MeshParts.Sum(p => p.TriangleCount);

    public void ApplyUniformScale(float scale)
    {
        if (!float.IsFinite(scale) || scale <= 1e-6f || MathF.Abs(scale - 1.0f) < 1e-5f)
            return;

        foreach (var b in Bones)
        {
            b.LocalPosition *= scale;
            var wm = b.WorldMatrix;
            wm.M41 *= scale;
            wm.M42 *= scale;
            wm.M43 *= scale;
            b.WorldMatrix = wm;
        }

        foreach (var pb in PhysBones)
            pb.EndpointPosition *= scale;

        foreach (var col in PhysBoneColliders)
        {
            col.Position *= scale;
            col.Radius *= scale;
            col.Height *= scale;
        }

        foreach (var con in Constraints)
        {
            con.TranslationAtRest *= scale;
            con.TranslationOffset *= scale;
            for (int i = 0; i < con.Sources.Count; i++)
            {
                var src = con.Sources[i];
                con.Sources[i] = src with { TranslationOffset = src.TranslationOffset * scale };
            }
        }

        foreach (var part in MeshParts)
        {
            for (int i = 0; i < part.Vertices.Count; i++)
            {
                var v = part.Vertices[i];
                v.Position *= scale;
                part.Vertices[i] = v;
            }

            foreach (var bs in part.BlendShapes)
            {
                for (int i = 0; i < bs.PositionDeltas.Length; i++)
                {
                    bs.PositionDeltas[i] *= scale;
                }
            }

            for (int i = 0; i < part.BaseVertices.Count; i++)
            {
                var v = part.BaseVertices[i];
                v.Position *= scale;
                part.BaseVertices[i] = v;
            }

            foreach (var bs in part.BaseBlendShapes)
            {
                for (int i = 0; i < bs.PositionDeltas.Length; i++)
                {
                    bs.PositionDeltas[i] *= scale;
                }
            }

            if (part.Intact1PMesh is not null)
            {
                for (int i = 0; i < part.Intact1PMesh.Vertices.Count; i++)
                {
                    var v = part.Intact1PMesh.Vertices[i];
                    v.Position *= scale;
                    part.Intact1PMesh.Vertices[i] = v;
                }
            }
        }
    }
}
