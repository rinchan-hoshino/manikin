using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Exporters;
using Manikin.Core.Formats;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.SourceEngine;
using Manikin.Core.Templates;
using Manikin.Core.Updater;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0150RegressionTests
{
    [Fact]
    public void V0150_FrontBangsAndUprightEarsLockedByDefault_BackHairDrapesUnderGravityWithoutCeilingFlip()
    {
        var scene = BuildHairAvatarScene(out int headIdx, out int bangs0, out int ear0, out int back0, out int back1);

        var options = new ConvertOptions
        {
            TargetSurvivor = SurvivorKind.Zoey,
            MatchReferenceHeight = false,
            EnableJiggleBones = true
        };

        var retargeted = new AvatarRetargetPipeline().Process(scene, options);

        // 1. v0.15.2: 所有 active PhysBone 链默认开启（不再做前发/兽耳启发式硬锁）
        var chains = AvatarRetargetPipeline.InspectPhysBoneChains(scene);
        Assert.True(chains.Single(c => c.RootBoneName == "前发_0").DefaultEnabled);
        Assert.True(chains.Single(c => c.RootBoneName == "兽耳_L_0").DefaultEnabled);
        Assert.True(chains.Single(c => c.RootBoneName == "Hair_Back_0").DefaultEnabled);

        Assert.Contains(retargeted.ProportionSkeleton, b => b.Name.Contains("前发", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);
        Assert.Contains(retargeted.ProportionSkeleton, b => b.Name.Contains("兽耳", StringComparison.OrdinalIgnoreCase) && b.IsJiggleBone);

        var backBone0 = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Back_0", StringComparison.OrdinalIgnoreCase));
        var backBone1 = retargeted.ProportionSkeleton.Single(b => b.Name.Contains("Hair_Back_1", StringComparison.OrdinalIgnoreCase));
        Assert.True(backBone0.IsJiggleBone);
        Assert.True(backBone1.IsJiggleBone);
        Assert.InRange(backBone0.PhysBoneTipMass, 0.5f, 12.1f);
        Assert.True(backBone0.HasAsymmetricPitchConstraint);
        Assert.InRange(backBone0.PhysBoneMinPitchDeg, -3.5f, -0.5f);

        // 2. Simulate 90-degree forward-bent healing/crouch head pose under -386.09 in/s^2 Source gravity
        int boneCount = retargeted.ProportionSkeleton.Count;
        var baseLocalMats = new Matrix4x4[boneCount];
        var baseWorlds = new Matrix4x4[boneCount];
        var localMats = new Matrix4x4[boneCount];
        var worldPoses = new Matrix4x4[boneCount];

        // Tilt the head forward by 90 degrees around local X (pitching +Z toward -Y forward)
        var headBone = retargeted.ProportionSkeleton.Single(b => b.Name == "ValveBiped.Bip01_Head1");
        Vector3 headOrigin = headBone.WorldPosition;
        Matrix4x4 tiltForward90 = Matrix4x4.CreateTranslation(-headOrigin)
                                * Matrix4x4.CreateRotationX(-MathF.PI * 0.5f)
                                * Matrix4x4.CreateTranslation(headOrigin);

        for (int i = 0; i < boneCount; i++)
        {
            var b = retargeted.ProportionSkeleton[i];
            bool underHead = i == headBone.Id || IsDescendantOf(retargeted.ProportionSkeleton, i, headBone.Id);
            baseWorlds[i] = underHead ? b.WorldMatrix * tiltForward90 : b.WorldMatrix;
        }
        for (int i = 0; i < boneCount; i++)
        {
            var b = retargeted.ProportionSkeleton[i];
            if (b.ParentId >= 0 && b.ParentId < boneCount && Matrix4x4.Invert(baseWorlds[b.ParentId], out var invParent))
                baseLocalMats[i] = baseWorlds[i] * invParent;
            else
                baseLocalMats[i] = baseWorlds[i];
        }

        var sim = new SourceJiggleBoneSimulator();
        for (int step = 0; step < 90; step++)
        {
            Array.Copy(baseLocalMats, localMats, boneCount);
            Array.Copy(baseWorlds, worldPoses, boneCount);
            sim.Step(retargeted.ProportionSkeleton, null, localMats, worldPoses, 1f / 60f);
        }

        // Verify back hair tip hangs downward (lower Z than rigid tilted-up pose, never flipping toward +Z ceiling)
        Vector3 rigidTipDir = Vector3.Normalize(new Vector3(
            baseWorlds[backBone0.Id].M31,
            baseWorlds[backBone0.Id].M32,
            baseWorlds[backBone0.Id].M33));
        Vector3 simTipDir = Vector3.Normalize(new Vector3(
            worldPoses[backBone0.Id].M31,
            worldPoses[backBone0.Id].M32,
            worldPoses[backBone0.Id].M33));

        Assert.True(simTipDir.Z < rigidTipDir.Z,
            $"Expected gravity to pull back hair downward under 90° bend: simZ={simTipDir.Z:F3}, rigidZ={rigidTipDir.Z:F3}");
        Assert.True(simTipDir.Z < 0.5f,
            $"Back hair must not flip upward toward the ceiling: simTipDir={simTipDir}");
    }

    [Fact]
    public void V0150_MdlAsymmetricJiggleBone_ParsedAndConsumedDirectlyBySimulator()
    {
        // Construct a minimal 2-bone skeleton with a binary-style SourceMdlJiggleBone definition
        // carrying asymmetric pitch constraints (-2.0° inner dead-wall, +28.0° outward drape) & tip_mass 30.
        var skeleton = new List<SmdBone>
        {
            new()
            {
                Id = 0,
                ParentId = -1,
                Name = "ValveBiped.Bip01_Head1",
                LocalPosition = new Vector3(0, 0, 60),
                WorldMatrix = Matrix4x4.CreateTranslation(0, 0, 60)
            },
            new()
            {
                Id = 1,
                ParentId = 0,
                Name = "Hair_Back_Mdl",
                LocalPosition = new Vector3(0, 4, -2),
                // Local +Z points horizontally along +Y so world -Z gravity pulls downward across pitch
                WorldMatrix = Matrix4x4.CreateRotationX(-MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(0, 4, 58),
                IsJiggleBone = true,
                HasPhysBoneSpec = true,
                PhysBoneStiffness = 50f,
                PhysBoneDamping = 6f,
                PhysBoneTipMass = 30f,
                PhysBoneAngleLimitDeg = 28f,
                HasAsymmetricPitchConstraint = true,
                PhysBoneMinPitchDeg = -2.0f,
                PhysBoneMaxPitchDeg = 28.0f
            }
        };

        const float degToRad = MathF.PI / 180f;
        var mdlJiggle = new SourceMdlJiggleBone
        {
            Flags = StudioJiggleFlags.IsFlexible | StudioJiggleFlags.HasPitchConstraint | StudioJiggleFlags.HasYawConstraint | StudioJiggleFlags.HasLengthConstraint,
            Length = 6.0f,
            TipMass = 32.0f,
            YawStiffness = 50f,
            YawDamping = 6f,
            PitchStiffness = 50f,
            PitchDamping = 6f,
            AlongStiffness = 100f,
            AlongDamping = 10f,
            AngleLimit = 28f * degToRad,
            MinYaw = -16f * degToRad,
            MaxYaw = 16f * degToRad,
            YawFriction = 2.0f,
            YawBounce = 0.1f,
            MinPitch = -2.0f * degToRad,
            MaxPitch = 28.0f * degToRad,
            PitchFriction = 3.0f,
            PitchBounce = 0.15f
        };

        var mdlBones = new List<SourceMdlBone>
        {
            new() { Id = 0, Name = "ValveBiped.Bip01_Head1", ParentId = -1, ProcType = StudioProcType.None },
            new() { Id = 1, Name = "Hair_Back_Mdl", ParentId = 0, LocalPosition = new Vector3(0, 4, -2), ProcType = StudioProcType.Jiggle, JiggleBone = mdlJiggle }
        };

        // Run simulator with direct MDL jigglebone override in BOTH pitch orientations:
        // (A) Outward (+pitch): local +Z -> +Y, local +Y -> -Z so gravity pulls into +pitch (MaxPitch = +28°) -> droops freely
        var simOutward = new SourceJiggleBoneSimulator();
        var localMats = new Matrix4x4[2];
        var worldPoses = new Matrix4x4[2];
        Matrix4x4 hairLocalOutward = Matrix4x4.CreateRotationX(-MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(0, 4, -2);
        for (int i = 0; i < 60; i++)
        {
            localMats[0] = skeleton[0].WorldMatrix;
            localMats[1] = hairLocalOutward;
            worldPoses[0] = skeleton[0].WorldMatrix;
            worldPoses[1] = hairLocalOutward * worldPoses[0];
            simOutward.Step(skeleton, mdlBones, localMats, worldPoses, 1f / 60f);
        }

        Vector3 outwardForward = new(worldPoses[1].M31, worldPoses[1].M32, worldPoses[1].M33);
        Assert.False(float.IsNaN(outwardForward.X) || float.IsNaN(outwardForward.Y) || float.IsNaN(outwardForward.Z));
        Assert.True(outwardForward.Z < -0.25f, $"Expected MDL jigglebone gravity droop (-Z) into +pitch, got {outwardForward}");

        // (B) Inward dead-wall (-pitch): local +Z -> -Y, local +Y -> +Z so gravity pulls into -pitch (MinPitch = -2.0°) -> clamped by dead-wall!
        var simInward = new SourceJiggleBoneSimulator();
        Matrix4x4 hairLocalInward = Matrix4x4.CreateRotationX(MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(0, 4, -2);
        for (int i = 0; i < 60; i++)
        {
            localMats[0] = skeleton[0].WorldMatrix;
            localMats[1] = hairLocalInward;
            worldPoses[0] = skeleton[0].WorldMatrix;
            worldPoses[1] = hairLocalInward * worldPoses[0];
            simInward.Step(skeleton, mdlBones, localMats, worldPoses, 1f / 60f);
        }

        Vector3 inwardForward = new(worldPoses[1].M31, worldPoses[1].M32, worldPoses[1].M33);
        Assert.InRange(inwardForward.Z, -0.045f, 0.0f);
    }

    [Fact]
    public void V0150_LivePreviewMaterialVtfCache_ZeroReencodesOnJiggleOrVmtChanges()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"manikin_vtf_cache_{Guid.NewGuid():N}");
        try
        {
            byte[] pngBytes = CreateMinimalRgbaTga(16, 16, 220, 180, 160, 255);
            var materials = new List<AvatarMaterial>
            {
                new()
                {
                    Index = 0,
                    Name = "HairMat",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Opaque,
                    MainTexture = new AvatarTexture { Name = "hair.tga", EncodedBytes = pngBytes }
                },
                new()
                {
                    Index = 1,
                    Name = "DressMat",
                    HasExplicitUnityMaterial = true,
                    AlphaMode = MaterialAlphaMode.Opaque,
                    BaseColor = new Vector4(0.9f, 0.7f, 0.8f, 1.0f)
                }
            };

            var cache = new LivePreviewCompileCache();
            var warnings = new List<string>();
            var opts1 = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                EnableAnimeLightwarp = true,
                UnlitSelfIllum = false,
                EnableJiggleBones = true
            };

            // Pass 1: Cold cache -> encodes both material VTFs
            ManikinConverter.ExportMaterialsToDirectory(
                materials, opts1, "CacheTest", tempDir, warnings, cache,
                out int reencoded1, out int hits1);
            Assert.Equal(2, reencoded1);
            Assert.Equal(0, hits1);

            // Pass 2: Change VMT / jiggle options (UnlitSelfIllum=true, JiggleStiffness changed) -> 0 VTF re-encodes!
            var opts2 = opts1.Clone();
            opts2.UnlitSelfIllum = true;
            opts2.JiggleStiffness = 55f;
            ManikinConverter.ExportMaterialsToDirectory(
                materials, opts2, "CacheTest", tempDir, warnings, cache,
                out int reencoded2, out int hits2);
            Assert.Equal(0, reencoded2);
            Assert.Equal(2, hits2);

            // VMT content updated to UnlitSelfIllum (lightwarp_flat) without touching cached VTFs
            string vmtText = File.ReadAllText(Path.Combine(tempDir, "hairmat.vmt"), Encoding.UTF8);
            Assert.Contains("lightwarp_flat", vmtText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void V0150_SingleTrueMdlMode_NoDualModeToggle_AndAmberRestartUpdateUi()
    {
        string repoRoot = FindRepoRoot();
        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml"), Encoding.UTF8);
        string mainCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml.cs"), Encoding.UTF8);
        string workbenchCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "WorkbenchState.cs"), Encoding.UTF8);
        string rendererCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "Viewport3DRenderer.cs"), Encoding.UTF8);

        // 1. Dual preview mode completely removed
        Assert.DoesNotContain("FidelityFastBtn", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("FidelityTrueMdlBtn", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PreviewFidelityMode", workbenchCs, StringComparison.Ordinal);
        Assert.DoesNotContain("SwitchToPreCompileFastMode", workbenchCs, StringComparison.Ordinal);
        Assert.DoesNotContain("SetFidelityModeAsync", workbenchCs, StringComparison.Ordinal);

        // 2. Unified public GitHub Releases auto-updater (single-flavor build, zero #if split)
        Assert.Contains("HeaderUpdateButton", mainXaml, StringComparison.Ordinal);
        Assert.Contains("AmberUpdateButtonStyle", mainXaml, StringComparison.Ordinal);
        Assert.Contains("点击立即重启生效", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MANIKIN_INTERNAL_" + "UPDATER", mainCs, StringComparison.Ordinal);
        Assert.Equal(600_000, ManikinUpdaterCore.DefaultCheckIntervalMs);
        Assert.StartsWith("https://api.github.com/repos/", ManikinUpdaterCore.DefaultReleaseApiUrl, StringComparison.Ordinal);

        // 3. Renderer guards against double highlight roll-off & double 0.94 $color2 on IsCompiledVmt,
        //    binds per-material LightwarpTex (t1) + ClampSamp (s1) + IsSelfIllum + IsAdditive, and uses 3-weight LBS for 1P arms.
        Assert.Contains("LightwarpTex : register(t1)", rendererCs, StringComparison.Ordinal);
        Assert.Contains("ClampSamp : register(s1)", rendererCs, StringComparison.Ordinal);
        Assert.Contains("isCompiledVmt ? float3(1.0, 1.0, 1.0) : float3(0.94, 0.94, 0.94)", rendererCs, StringComparison.Ordinal);
        Assert.Contains("SkinVertexLbs(rv, skinMatrices)", rendererCs, StringComparison.Ordinal);
        Assert.Contains("_additiveBlendState", rendererCs, StringComparison.Ordinal);
    }

    [Fact]
    public void V0150_UnityBridgeRoute_ReusesSameProjectResidentAndRestartsOnScriptUpdate()
    {
        int ver = UnityAutoBakeService.ExpectedBridgeVersion;

        // 1. Same-project alive resident worker with matching version & unchanged script -> reuse directly, never fall into GUI IPC
        var reuse = UnityAutoBakeService.DecideBridgeRoute(
            hasAliveSameProjectResident: true,
            residentPid: 4242,
            scriptUpdated: false,
            readyVersion: ver,
            readyPid: 4242,
            hasInteractiveGuiEditor: true);
        Assert.Equal(UnityAutoBakeService.BridgeRouteAction.ReuseResidentWorker, reuse);

        // 2. Same-project alive resident worker when script was updated -> must restart (batchmode never auto-recompiles on focus)
        var restartOnScript = UnityAutoBakeService.DecideBridgeRoute(
            hasAliveSameProjectResident: true,
            residentPid: 4242,
            scriptUpdated: true,
            readyVersion: ver,
            readyPid: 4242,
            hasInteractiveGuiEditor: false);
        Assert.Equal(UnityAutoBakeService.BridgeRouteAction.RestartResidentWorker, restartOnScript);

        // 3. Same-project alive resident worker with older bridge version -> must restart
        var restartOnOldVer = UnityAutoBakeService.DecideBridgeRoute(
            hasAliveSameProjectResident: true,
            residentPid: 4242,
            scriptUpdated: false,
            readyVersion: ver - 1,
            readyPid: 4242,
            hasInteractiveGuiEditor: false);
        Assert.Equal(UnityAutoBakeService.BridgeRouteAction.RestartResidentWorker, restartOnOldVer);

        // 4. No alive resident worker -> route by verified interactive GUI Editor state
        Assert.Equal(
            UnityAutoBakeService.BridgeRouteAction.UseInteractiveEditorIpc,
            UnityAutoBakeService.DecideBridgeRoute(false, null, false, ver, 9001, hasInteractiveGuiEditor: true));
        Assert.Equal(
            UnityAutoBakeService.BridgeRouteAction.LaunchNewWorker,
            UnityAutoBakeService.DecideBridgeRoute(false, null, false, 0, null, hasInteractiveGuiEditor: false));
    }

    [Fact]
    public void V0150_UnityLockDetection_ExcludesResidentAndWindowlessResidualLocks_AndCleansStaleArtifacts()
    {
        // 1. Mode=Resident even when OS lockfile is held -> NEVER misclassified as interactive GUI Unity Editor
        Assert.False(UnityAutoBakeService.EvaluateInteractiveEditorLockState(
            lockFileExists: true,
            lockFileHeldByOs: true,
            readyMode: "Resident",
            readyPid: 5001,
            ownResidentPid: null,
            isWindows: true,
            isPidAlive: _ => true,
            hasVisibleWindow: _ => false,
            findVisibleUnityPidForProject: () => null,
            hasAnyVisibleUnityWindow: () => false));

        // 2. Windows OS lock held by windowless/headless PID (MainWindowHandle == 0) with no matching visible Unity window -> NOT GUI Editor
        Assert.False(UnityAutoBakeService.EvaluateInteractiveEditorLockState(
            lockFileExists: true,
            lockFileHeldByOs: true,
            readyMode: "Editor",
            readyPid: 5002,
            ownResidentPid: null,
            isWindows: true,
            isPidAlive: _ => true,
            hasVisibleWindow: _ => false,
            findVisibleUnityPidForProject: () => null,
            hasAnyVisibleUnityWindow: () => true));

        // 3. Windows OS lock held by leaked child process (dead bridgePid, zero visible Unity windows on machine) -> NOT GUI Editor
        Assert.False(UnityAutoBakeService.EvaluateInteractiveEditorLockState(
            lockFileExists: true,
            lockFileHeldByOs: true,
            readyMode: null,
            readyPid: 5003,
            ownResidentPid: null,
            isWindows: true,
            isPidAlive: _ => false,
            hasVisibleWindow: _ => false,
            findVisibleUnityPidForProject: () => null,
            hasAnyVisibleUnityWindow: () => false));

        // 4. Real interactive GUI Unity Editor with visible MainWindowHandle -> detected as true
        Assert.True(UnityAutoBakeService.EvaluateInteractiveEditorLockState(
            lockFileExists: true,
            lockFileHeldByOs: true,
            readyMode: "Editor",
            readyPid: 5004,
            ownResidentPid: null,
            isWindows: true,
            isPidAlive: _ => true,
            hasVisibleWindow: pid => pid == 5004,
            findVisibleUnityPidForProject: () => 5004,
            hasAnyVisibleUnityWindow: () => true));

        // 5. Real filesystem check: Mode=Resident + UnityLockfile is excluded & cleaned up cleanly
        string tempProj = Path.Combine(Path.GetTempPath(), $"manikin_v150_lock_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempProj, "Assets"));
            Directory.CreateDirectory(Path.Combine(tempProj, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(tempProj, "Temp", "ManikinBridge"));

            string lockFile = Path.Combine(tempProj, "Temp", "UnityLockfile");
            string markerFile = Path.Combine(tempProj, "Temp", "ManikinBridge", "bridge_ready.txt");
            File.WriteAllText(lockFile, "stale-resident-lock");
            File.WriteAllText(markerFile, $"BridgeVersion={UnityAutoBakeService.ExpectedBridgeVersion}\nPid=999999\nMode=Resident\n");

            Assert.False(UnityAutoBakeService.IsUnityEditorRunningForProject(tempProj, out _));
            Assert.True(UnityAutoBakeService.TryCleanupHeadlessResidualLock(tempProj));
            Assert.False(File.Exists(lockFile));
            Assert.False(File.Exists(markerFile));
        }
        finally
        {
            if (Directory.Exists(tempProj))
                Directory.Delete(tempProj, recursive: true);
        }
    }

    private static AvatarScene BuildHairAvatarScene(
        out int headIdx,
        out int bangs0,
        out int ear0,
        out int back0,
        out int back1)
    {
        var scene = new AvatarScene { Name = "KLab_Avatar_plum_NekonekoParker", SourceFormat = "Baked" };
        scene.Materials.Add(new AvatarMaterial { Index = 0, Name = "Hair", BaseColor = Vector4.One });

        int hips = AddBone(scene, "Hips", -1, new Vector3(0f, 0.90f, 0f), HumanoidBone.Hips);
        int spine = AddBone(scene, "Spine", hips, new Vector3(0f, 1.02f, 0f), HumanoidBone.Spine);
        int chest = AddBone(scene, "Chest", spine, new Vector3(0f, 1.18f, 0f), HumanoidBone.Chest);
        int neck = AddBone(scene, "Neck", chest, new Vector3(0f, 1.40f, 0f), HumanoidBone.Neck);
        headIdx = AddBone(scene, "Head", neck, new Vector3(0f, 1.50f, 0f), HumanoidBone.Head);

        int lSh = AddBone(scene, "LeftShoulder", chest, new Vector3(0.06f, 1.36f, 0f), HumanoidBone.LeftShoulder);
        int lUa = AddBone(scene, "LeftUpperArm", lSh, new Vector3(0.15f, 1.35f, 0f), HumanoidBone.LeftUpperArm);
        int lLa = AddBone(scene, "LeftLowerArm", lUa, new Vector3(0.38f, 1.35f, 0f), HumanoidBone.LeftLowerArm);
        AddBone(scene, "LeftHand", lLa, new Vector3(0.60f, 1.35f, 0f), HumanoidBone.LeftHand);

        int rSh = AddBone(scene, "RightShoulder", chest, new Vector3(-0.06f, 1.36f, 0f), HumanoidBone.RightShoulder);
        int rUa = AddBone(scene, "RightUpperArm", rSh, new Vector3(-0.15f, 1.35f, 0f), HumanoidBone.RightUpperArm);
        int rLa = AddBone(scene, "RightLowerArm", rUa, new Vector3(-0.38f, 1.35f, 0f), HumanoidBone.RightLowerArm);
        AddBone(scene, "RightHand", rLa, new Vector3(-0.60f, 1.35f, 0f), HumanoidBone.RightHand);

        int lUl = AddBone(scene, "LeftUpperLeg", hips, new Vector3(0.09f, 0.85f, 0f), HumanoidBone.LeftUpperLeg);
        int lLl = AddBone(scene, "LeftLowerLeg", lUl, new Vector3(0.09f, 0.45f, 0f), HumanoidBone.LeftLowerLeg);
        AddBone(scene, "LeftFoot", lLl, new Vector3(0.09f, 0.05f, 0f), HumanoidBone.LeftFoot);

        int rUl = AddBone(scene, "RightUpperLeg", hips, new Vector3(-0.09f, 0.85f, 0f), HumanoidBone.RightUpperLeg);
        int rLl = AddBone(scene, "RightLowerLeg", rUl, new Vector3(-0.09f, 0.45f, 0f), HumanoidBone.RightLowerLeg);
        AddBone(scene, "RightFoot", rLl, new Vector3(-0.09f, 0.05f, 0f), HumanoidBone.RightFoot);

        // Front bangs ("前发") in front of Head (+Z in Unity)
        bangs0 = AddBone(scene, "前发_0", headIdx, new Vector3(0f, 1.56f, 0.11f), HumanoidBone.None, isSpring: true);
        int bangs1 = AddBone(scene, "前发_1", bangs0, new Vector3(0f, 1.46f, 0.12f), HumanoidBone.None, isSpring: true);
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = bangs0, LimitType = "Angle", MaxAngleX = 25f });

        // Upright kemono ear ("兽耳")
        ear0 = AddBone(scene, "兽耳_L_0", headIdx, new Vector3(0.07f, 1.63f, 0.01f), HumanoidBone.None, isSpring: true);
        int ear1 = AddBone(scene, "兽耳_L_1", ear0, new Vector3(0.09f, 1.72f, 0.01f), HumanoidBone.None, isSpring: true);
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = ear0, LimitType = "Angle", MaxAngleX = 20f });

        // Long back hair behind Head (-Z in Unity)
        back0 = AddBone(scene, "Hair_Back_0", headIdx, new Vector3(0f, 1.50f, -0.10f), HumanoidBone.None, isSpring: true);
        back1 = AddBone(scene, "Hair_Back_1", back0, new Vector3(0f, 1.32f, -0.12f), HumanoidBone.None, isSpring: true);
        int back2 = AddBone(scene, "Hair_Back_2", back1, new Vector3(0f, 1.15f, -0.13f), HumanoidBone.None, isSpring: true);
        scene.PhysBones.Add(new PhysBoneChainSpec { RootBoneIndex = back0, LimitType = "Angle", MaxAngleX = 30f, Gravity = 0.5f });

        var mesh = new AvatarMeshPart { Name = "Hair", DefaultActive = true };
        foreach (int bi in new[] { headIdx, bangs0, bangs1, ear0, ear1, back0, back1, back2 })
        {
            Vector3 p = scene.Bones[bi].WorldMatrix.Translation;
            mesh.Vertices.Add(new AvatarVertex { Position = p, Normal = Vector3.UnitZ, Uv = Vector2.Zero, Weights = BoneWeight4.Single(bi) });
            mesh.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0.02f, 0, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitX, Weights = BoneWeight4.Single(bi) });
            mesh.Vertices.Add(new AvatarVertex { Position = p + new Vector3(0, 0.02f, 0), Normal = Vector3.UnitZ, Uv = Vector2.UnitY, Weights = BoneWeight4.Single(bi) });
        }
        mesh.SubMeshes.Add(new AvatarSubMesh { MaterialIndex = 0, StartVertex = 0, VertexCount = mesh.Vertices.Count });
        scene.MeshParts.Add(mesh);
        return scene;
    }

    private static int AddBone(AvatarScene scene, string name, int parentIndex, Vector3 pos, HumanoidBone role, bool isSpring = false)
    {
        int idx = scene.Bones.Count;
        scene.Bones.Add(new AvatarBone
        {
            Index = idx,
            Name = name,
            ParentIndex = parentIndex,
            WorldMatrix = Matrix4x4.CreateTranslation(pos),
            HumanoidRole = role,
            IsSpringBone = isSpring
        });
        return idx;
    }

    private static bool IsDescendantOf(IReadOnlyList<SmdBone> bones, int boneIndex, int ancestorIndex)
    {
        int cur = bones[boneIndex].ParentId;
        int guard = 0;
        while (cur >= 0 && cur < bones.Count && guard++ < 64)
        {
            if (cur == ancestorIndex) return true;
            cur = bones[cur].ParentId;
        }
        return false;
    }

    private static byte[] CreateMinimalRgbaTga(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] data = new byte[18 + width * height * 4];
        data[2] = 2; // uncompressed true-color
        data[12] = (byte)(width & 0xFF);
        data[13] = (byte)((width >> 8) & 0xFF);
        data[14] = (byte)(height & 0xFF);
        data[15] = (byte)((height >> 8) & 0xFF);
        data[16] = 32; // 32bpp BGRA
        data[17] = 0x28; // top-left origin, 8 alpha bits
        for (int i = 0; i < width * height; i++)
        {
            int o = 18 + i * 4;
            data[o + 0] = b;
            data[o + 1] = g;
            data[o + 2] = r;
            data[o + 3] = a;
        }
        return data;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Manikin.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Manikin.sln from test base directory.");
    }
}
