using System.Diagnostics;
using System.Numerics;
using Manikin.Core.Compiler;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;
using Xunit;

namespace Manikin.Tests;

public sealed class PreviewCacheAndNekoMdlTests
{
    private static AvatarScene BuildDynamicAvatarWithStaticAccessory()
    {
        var scene = RetargetPipelineTests.BuildRichSyntheticAvatar(extraSpringChains: 0, extraDecorBones: 0);
        scene.MeshParts.Clear();

        var body = new AvatarMeshPart { Name = "Body", DefaultActive = true };
        // Triangle 0 (arm, deleted when Coat is AlwaysVisible)
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.3f, 1.2f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.4f, 1.2f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.35f, 1.3f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        // Triangle 1 (torso, always kept)
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.1f, 0.0f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(0.1f, 0.0f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        body.Vertices.Add(new AvatarVertex { Position = new Vector3(0.0f, 1.4f, 0f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        body.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 6 });
        body.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "HideArms",
            VertexIndices = [0, 1, 2],
            PositionDeltas = [new Vector3(0f, 0f, -0.05f), new Vector3(0f, 0f, -0.05f), new Vector3(0f, 0f, -0.05f)]
        });
        body.BlendShapes.Add(new AvatarBlendShapeChannel
        {
            Name = "ShrinkChest",
            VertexIndices = [3, 4, 5],
            PositionDeltas = [new Vector3(0f, 0f, -0.02f), new Vector3(0f, 0f, -0.02f), new Vector3(0f, 0f, -0.02f)]
        });
        body.CaptureBaseSnapshot();
        scene.MeshParts.Add(body);

        var coat = new AvatarMeshPart { Name = "Coat", DefaultActive = true };
        coat.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.15f, 1.0f, 0.1f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        coat.Vertices.Add(new AvatarVertex { Position = new Vector3(0.15f, 1.0f, 0.1f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        coat.Vertices.Add(new AvatarVertex { Position = new Vector3(0.0f, 1.3f, 0.1f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        coat.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        coat.CaptureBaseSnapshot();
        scene.MeshParts.Add(coat);

        var hairRibbon = new AvatarMeshPart { Name = "HairRibbon", DefaultActive = false };
        hairRibbon.Vertices.Add(new AvatarVertex { Position = new Vector3(-0.05f, 1.5f, 0.05f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        hairRibbon.Vertices.Add(new AvatarVertex { Position = new Vector3(0.05f, 1.5f, 0.05f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        hairRibbon.Vertices.Add(new AvatarVertex { Position = new Vector3(0.0f, 1.6f, 0.05f), Normal = Vector3.UnitZ, Weights = new BoneWeight4 { Bone0 = 0, Weight0 = 1f } });
        hairRibbon.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = 3 });
        hairRibbon.CaptureBaseSnapshot();
        scene.MeshParts.Add(hairRibbon);
        return scene;
    }

    [Fact]
    public void PreviewSession_PartModeToggle_IsZeroRecompileFastPath()
    {
        var scene = BuildDynamicAvatarWithStaticAccessory();
        var converter = new ManikinConverter();
        var session = converter.CreatePreviewSession(scene);

        var opts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, MatchReferenceHeight = false };
        opts.PartModes["Body"] = PartExportMode.AlwaysVisible;
        opts.PartModes["Coat"] = PartExportMode.AlwaysVisible;
        opts.PartModes["HairRibbon"] = PartExportMode.Hidden;

        var initial = session.UpdatePreview(opts);
        Assert.True(initial.FullGeometryRebuild);
        Assert.Equal(3, initial.RecompiledParts);
        Assert.Equal(3, initial.PreviewData.Parts.Count);
        Assert.Equal(2, initial.PreviewData.Parts.Single(p => p.Name == "Body").TriangleCount);

        // Toggle HairRibbon & Coat 50 times -> zero recompile, zero full rebuild
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            opts.PartModes["HairRibbon"] = (i % 2 == 0) ? PartExportMode.AlwaysVisible : PartExportMode.Hidden;
            opts.PartModes["Coat"] = (i % 3 == 0) ? PartExportMode.BodygroupToggle : PartExportMode.AlwaysVisible;
            var update = session.UpdatePreview(opts);
            Assert.False(update.FullGeometryRebuild);
            Assert.Empty(update.ChangedPartNames);
            Assert.Equal(0, update.RecompiledParts);
            Assert.Equal(0, update.CacheHits);
        }
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 25, $"50 toggles took {sw.ElapsedMilliseconds}ms, expected < 25ms");
    }

    [Fact]
    public void PreviewSession_GlobalParameterChange_RebuildsGeometryButReusesCachedMaterials()
    {
        var scene = BuildDynamicAvatarWithStaticAccessory();
        var session = new ManikinConverter().CreatePreviewSession(scene);

        var opts = new ConvertOptions { TargetSurvivor = SurvivorKind.Zoey, HeightScale = 1.0f };
        var first = session.UpdatePreview(opts);
        var firstMatRef = first.PreviewData.Materials[0];

        opts.TargetSurvivor = SurvivorKind.Nick;
        opts.HeightScale = 1.15f;
        var second = session.UpdatePreview(opts);

        Assert.True(second.FullGeometryRebuild);
        Assert.Equal(SurvivorKind.Nick, second.PreviewData.TargetSurvivor);
        Assert.Same(firstMatRef, second.PreviewData.Materials[0]);
    }

    [Fact]
    public void BundledNekoMdl_ExistsInRepoAndLocateSucceedsWithoutStudioMdl()
    {
        // Walk up from test output directory to locate repository root tools/nekomdl.exe
        string? dir = AppContext.BaseDirectory;
        string? repoToolsNeko = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "tools", "nekomdl.exe");
            if (File.Exists(candidate))
            {
                repoToolsNeko = candidate;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(repoToolsNeko);
        Assert.True(new FileInfo(repoToolsNeko!).Length > 100_000, "Bundled nekomdl.exe should be a valid binary.");

        // Verify SteamLocator.Locate succeeds with custom L4D2 root lacking studiomdl.exe when nekomdl.exe is provided
        string fakeL4d2 = Path.Combine(Path.GetTempPath(), $"manikin_l4d2_nostudio_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(fakeL4d2, "left4dead2"));
        try
        {
            var env = SteamLocator.Locate(customL4d2Root: fakeL4d2, customNekoMdlPath: repoToolsNeko);
            Assert.True(env.HasL4d2);
            Assert.False(env.HasStudioMdl);
            Assert.True(env.HasNekoMdl);
            Assert.True(env.CanCompile);
            Assert.Equal(Path.GetFullPath(repoToolsNeko!), env.NekoMdlPath);
        }
        finally
        {
            if (Directory.Exists(fakeL4d2))
                Directory.Delete(fakeL4d2, recursive: true);
        }
    }
}
