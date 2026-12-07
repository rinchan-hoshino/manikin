using System.Numerics;
using System.Text;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Xunit;

namespace Manikin.Tests;

public sealed class Stage1ImporterAndMaterialTests
{
    [Fact]
    public void AvatarScene_ApplyUniformScale_ScalesBonesMeshAndPhysBones()
    {
        var scene = new AvatarScene { OriginalUnitMeters = 0.01f };
        scene.Bones.Add(new AvatarBone
        {
            Index = 0,
            Name = "Hips",
            LocalPosition = new Vector3(0, 1, 0),
            WorldMatrix = Matrix4x4.CreateTranslation(0, 1, 0)
        });
        scene.PhysBones.Add(new PhysBoneChainSpec
        {
            RootBoneIndex = 0,
            EndpointPosition = new Vector3(0, -0.1f, 0)
        });
        scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
        {
            Index = 0,
            BoneIndex = 0,
            HumanBone = HumanoidBone.LeftUpperLeg,
            Radius = 0.08f,
            Height = 0.25f,
            Position = new Vector3(0.1f, -0.2f, 0)
        });
        var part = new AvatarMeshPart { Name = "Body" };
        part.Vertices.Add(new AvatarVertex { Position = new Vector3(1, 2, 3), Normal = Vector3.UnitY });
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Grow",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0, 0.1f, 0)]
        });
        scene.MeshParts.Add(part);

        scene.ApplyUniformScale(2.0f);
        Assert.Equal(new Vector3(0, 2, 0), scene.Bones[0].LocalPosition);
        Assert.Equal(2f, scene.Bones[0].WorldMatrix.M42, 4);
        Assert.Equal(new Vector3(2, 4, 6), part.Vertices[0].Position);
        Assert.Equal(new Vector3(0, 0.2f, 0), part.BlendShapes[0].PositionDeltas[0]);
        Assert.Equal(new Vector3(0, -0.2f, 0), scene.PhysBones[0].EndpointPosition);
        Assert.Equal(0.16f, scene.PhysBoneColliders[0].Radius, 4);
        Assert.Equal(0.50f, scene.PhysBoneColliders[0].Height, 4);
    }

    [Fact]
    public void BlendShape_UpdatesNormalsFromNormalDeltas_AndRecalculatesSmoothNormalsWhenMissing()
    {
        // Case 1: explicit NormalDeltas
        var partWithNormals = new AvatarMeshPart { Name = "Face" };
        partWithNormals.Vertices.Add(new AvatarVertex { Position = Vector3.Zero, Normal = Vector3.UnitZ });
        partWithNormals.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Smile",
            VertexIndices = [0],
            PositionDeltas = [new Vector3(0, 0.05f, 0)],
            NormalDeltas = [new Vector3(0, 1f, -1f)]
        });

        Assert.True(partWithNormals.ApplyBlendShapeWeight(0, 100f));
        Assert.InRange(partWithNormals.Vertices[0].Normal.Y, 0.99f, 1.01f);
        Assert.InRange(partWithNormals.Vertices[0].Normal.Length(), 0.999f, 1.001f);

        // Case 2: missing NormalDeltas with large deformation -> smooth normal recalculated from deformed triangle
        var partNoNormals = new AvatarMeshPart { Name = "Chest" };
        partNoNormals.Vertices.Add(new AvatarVertex { Position = new Vector3(0, 0, 0), Normal = Vector3.UnitZ });
        partNoNormals.Vertices.Add(new AvatarVertex { Position = new Vector3(1, 0, 0), Normal = Vector3.UnitZ });
        partNoNormals.Vertices.Add(new AvatarVertex { Position = new Vector3(0, 1, 0), Normal = Vector3.UnitZ });
        partNoNormals.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Tilt",
            VertexIndices = [2],
            PositionDeltas = [new Vector3(0, 0, 1.0f)] // tilts triangle 45 deg
        });

        Assert.True(partNoNormals.ApplyBlendShapeWeight(0, 100f));
        var n2 = partNoNormals.Vertices[2].Normal;
        Assert.InRange(n2.Length(), 0.999f, 1.001f);
        Assert.True(MathF.Abs(n2.Y) > 0.5f, $"Expected tilted normal Y, got {n2}");
    }

    [Fact]
    public void MeshPart_RemoveTriangles_CompactsSubMeshesAndRemapsBlendShapes()
    {
        var part = new AvatarMeshPart { Name = "Body" };
        for (int i = 0; i < 6; i++)
            part.Vertices.Add(new AvatarVertex { Position = new Vector3(i, 0, 0), Normal = Vector3.UnitY });
        part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        part.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 1, StartVertex = 3, VertexCount = 3 });
        part.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "Shift",
            VertexIndices = [1, 4],
            PositionDeltas = [Vector3.UnitY, Vector3.UnitZ],
            NormalDeltas = [Vector3.UnitX, Vector3.UnitY]
        });

        int removed = part.RemoveTriangles(t => t == 0);
        Assert.Equal(1, removed);
        Assert.Equal(3, part.Vertices.Count);
        Assert.Single(part.SubMeshes);
        Assert.Equal(1, part.SubMeshes[0].MaterialIndex);
        Assert.Equal(0, part.SubMeshes[0].StartVertex);
        Assert.Equal(3, part.SubMeshes[0].VertexCount);
        Assert.Single(part.BlendShapes[0].VertexIndices);
        Assert.Equal(1, part.BlendShapes[0].VertexIndices[0]);
        Assert.Equal(Vector3.UnitZ, part.BlendShapes[0].PositionDeltas[0]);
        Assert.Equal(Vector3.UnitY, part.BlendShapes[0].NormalDeltas[0]);
    }
}
