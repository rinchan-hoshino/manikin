using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Models;
using Xunit;

namespace Manikin.Tests;

/// <summary>
/// Comprehensive test suite for Manikin v0.11.0:
/// 1. Clean original-name VPK formatting (zero prefix stripping, exact case preservation, 60-byte cap).
/// 2. WorkspaceProfile &amp; WorkspaceProfileStore atomic persistence + 8-survivor roster bindings.
/// 3. RosterCompileItem preparation &amp; independent per-survivor option snapshots.
/// </summary>
public sealed class ManikinV0110RosterAndNamingTests
{
    private static readonly string[] RealAvatarNames =
    [
        "KLab_Avatar_base",
        "KLab_Avatar_NekonekoParker",
        "KLab_Avatar_plum_UsagisanRoomWearRe",
        "KLab_Avatar_shinano_CampusLook",
        "KLab_Avatar_kipfel_TenshiSkirt"
    ];

    [Fact]
    public void BuildAddonVpkFileName_PreservesAllFiveRealAvatarNamesAcrossAllEightSurvivors()
    {
        foreach (string avatarName in RealAvatarNames)
        {
            foreach (SurvivorKind survivor in ManikinConverter.AllSurvivors)
            {
                string expected = $"{avatarName}_{survivor.ToString().ToLowerInvariant()}.vpk";
                string actual = ManikinConverter.BuildAddonVpkFileName(avatarName, survivor);

                Assert.Equal(expected, actual);
                Assert.True(Encoding.UTF8.GetByteCount(actual) <= ManikinConverter.MaxAddonVpkFileNameBytes,
                    $"VPK '{actual}' exceeded {ManikinConverter.MaxAddonVpkFileNameBytes} bytes.");
                Assert.StartsWith("KLab_Avatar_", actual);
            }
        }
    }

    [Fact]
    public void BuildAddonVpkFileName_DeduplicatesTrailingSurvivorAndStripsLegacyPrefixOnly()
    {
        Assert.Equal(
            "KLab_Avatar_plum_UsagisanRoomWearRe_zoey.vpk",
            ManikinConverter.BuildAddonVpkFileName("KLab_Avatar_plum_UsagisanRoomWearRe_zoey.vpk", SurvivorKind.Zoey));

        Assert.Equal(
            "KLab_Avatar_plum_UsagisanRoomWearRe_zoey.vpk",
            ManikinConverter.BuildAddonVpkFileName("KLab_Avatar_plum_UsagisanRoomWearRe (Zoey)", SurvivorKind.Zoey));

        Assert.Equal(
            "KLab_Avatar_plum_UsagisanRoomWearRe_rochelle.vpk",
            ManikinConverter.BuildAddonVpkFileName("KLab_Avatar_plum_UsagisanRoomWearRe_producer", SurvivorKind.Rochelle));

        Assert.Equal(
            "KLab_Avatar_NekonekoParker_francis.vpk",
            ManikinConverter.BuildAddonVpkFileName("manikin_francis_KLab_Avatar_NekonekoParker", SurvivorKind.Francis));

        Assert.Equal(
            "KLab_Avatar_base_louis.vpk",
            ManikinConverter.BuildAddonVpkFileName("KLab_Avatar_base_8pack.vpk", SurvivorKind.Louis));

        // Unicode CJK titles are preserved cleanly; punctuation-only names fall back to scene name then "Manikin"
        Assert.Equal(
            "校园制服_玲奈_nick.vpk",
            ManikinConverter.BuildAddonVpkFileName("校园制服 玲奈", SurvivorKind.Nick, "KLab_Avatar_shinano_CampusLook"));

        Assert.Equal(
            "纯中文标题_coach.vpk",
            ManikinConverter.BuildAddonVpkFileName("纯中文标题", SurvivorKind.Coach, "纯中文场景"));

        Assert.Equal(
            "KLab_Avatar_shinano_CampusLook_nick.vpk",
            ManikinConverter.BuildAddonVpkFileName("   ", SurvivorKind.Nick, "KLab_Avatar_shinano_CampusLook"));
    }

    [Fact]
    public void BuildAddonVpkFileName_Over60Bytes_TrimsGracefullyWithDeterministicHash4()
    {
        const string longNameA = "KLab_Avatar_SuperUltraMegaLongAvatarOutfitName_WithExtraAccessories_StyleA";
        const string longNameB = "KLab_Avatar_SuperUltraMegaLongAvatarOutfitName_WithExtraAccessories_StyleB";

        string vpkA1 = ManikinConverter.BuildAddonVpkFileName(longNameA, SurvivorKind.Rochelle);
        string vpkA2 = ManikinConverter.BuildAddonVpkFileName(longNameA, SurvivorKind.Rochelle);
        string vpkB = ManikinConverter.BuildAddonVpkFileName(longNameB, SurvivorKind.Rochelle);

        Assert.Equal(vpkA1, vpkA2);
        Assert.NotEqual(vpkA1, vpkB);
        Assert.True(Encoding.UTF8.GetByteCount(vpkA1) <= 60);
        Assert.True(Encoding.UTF8.GetByteCount(vpkB) <= 60);
        Assert.StartsWith("KLab_Avatar_", vpkA1);
        Assert.EndsWith("_rochelle.vpk", vpkA1);
        Assert.Matches("^[A-Za-z0-9_-]+_[0-9a-f]{4}_rochelle\\.vpk$", vpkA1);
    }

    [Fact]
    public void WorkspaceProfileStore_RoundTripsThreeBoundSurvivorsWithDistinctPresetsAndUnbind()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mk_v0110_profile_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string profilePath = Path.Combine(tempDir, "workspace-profile.json");

        try
        {
            var zoeyOpts = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Zoey,
                AddonTitle = "KLab_Avatar_plum_UsagisanRoomWearRe",
                HeightScale = 0.96f,
                GroundOffsetInches = 0.3f,
                ArmFoldAngleDeg = 4.0f,
                WeaponHandOffset = new Vector3(0f, -0.5f, 0f),
                EnableJiggleBones = true,
                JiggleConeAngleDeg = 18f,
                JiggleStiffness = 90f,
                JiggleDamping = 12f,
                UnlitSelfIllum = false,
                EnableAnimeLightwarp = true
            };
            zoeyOpts.PartModes["Body"] = PartExportMode.AlwaysVisible;
            zoeyOpts.PartModes["Pajama_Jacket"] = PartExportMode.BodygroupToggle;
            zoeyOpts.PartBodygroupGroups["Pajama_Jacket"] = "coat";
            zoeyOpts.PartBodygroupOptions["Pajama_Jacket"] = 1;
            zoeyOpts.FirstPersonArmPartOverrides["Body"] = true;
            zoeyOpts.FirstPersonArmPartOverrides["Pajama_Jacket"] = false;
            zoeyOpts.PhysBoneChainOverrides["Hair_Back_L"] = true;
            zoeyOpts.PhysBoneChainOverrides["Hair_Front"] = false;

            var francisOpts = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Francis,
                AddonTitle = "KLab_Avatar_NekonekoParker",
                HeightScale = 1.04f,
                EnableJiggleBones = false,
                UnlitSelfIllum = true
            };
            francisOpts.PartModes["Body"] = PartExportMode.AlwaysVisible;
            francisOpts.PartModes["CatHood"] = PartExportMode.Hidden;
            francisOpts.FirstPersonArmPartOverrides["Parker_Sleeves"] = true;
            francisOpts.PhysBoneChainOverrides["Tail_01"] = false;

            var rochelleOpts = new ConvertOptions
            {
                TargetSurvivor = SurvivorKind.Rochelle,
                AddonTitle = "KLab_Avatar_shinano_CampusLook",
                HeightScale = 1.00f,
                EnableOutline = true
            };
            rochelleOpts.PartModes["Skirt"] = PartExportMode.AlwaysVisible;
            rochelleOpts.PhysBoneChainOverrides["Skirt_F"] = true;

            var profile = new WorkspaceProfile
            {
                LastOutputDirectory = tempDir,
                LastUnityProjectPath = Path.Combine(tempDir, "UnityProj"),
                LastSelectedSurvivor = SurvivorKind.Francis
            };

            string portraitPath = WorkspaceProfileStore.SaveCachedPortrait(
                SurvivorKind.Zoey,
                [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
                profilePath)!;
            Assert.NotNull(portraitPath);
            Assert.True(File.Exists(portraitPath));

            profile.SurvivorBindings[SurvivorKind.Zoey] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Zoey,
                SourcePath = Path.Combine(tempDir, "UnityProj"),
                AvatarEntryId = "Scene|Assets/Usagisan.unity|KLab_Avatar_plum_UsagisanRoomWearRe",
                AvatarDisplayName = "KLab_Avatar_plum_UsagisanRoomWearRe",
                OptionsPreset = SavedConvertPreset.FromConvertOptions(zoeyOpts),
                CachedPortraitPath = portraitPath
            };
            profile.SurvivorBindings[SurvivorKind.Francis] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Francis,
                SourcePath = Path.Combine(tempDir, "UnityProj"),
                AvatarEntryId = "Scene|Assets/Nekoneko.unity|KLab_Avatar_NekonekoParker",
                AvatarDisplayName = "KLab_Avatar_NekonekoParker",
                OptionsPreset = SavedConvertPreset.FromConvertOptions(francisOpts)
            };
            profile.SurvivorBindings[SurvivorKind.Rochelle] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Rochelle,
                SourcePath = Path.Combine(tempDir, "CampusLook.manikin.zip"),
                AvatarEntryId = null,
                AvatarDisplayName = "KLab_Avatar_shinano_CampusLook",
                OptionsPreset = SavedConvertPreset.FromConvertOptions(rochelleOpts)
            };

            string zoeyKey = WorkspaceProfile.MakeAvatarKey(
                profile.SurvivorBindings[SurvivorKind.Zoey].SourcePath,
                profile.SurvivorBindings[SurvivorKind.Zoey].AvatarEntryId);
            profile.AvatarPresets[zoeyKey] = SavedConvertPreset.FromConvertOptions(zoeyOpts);

            WorkspaceProfileStore.SaveAtomic(profile, profilePath);
            Assert.True(File.Exists(profilePath));

            // Reload from disk and verify exact round-trip fidelity
            var reloaded = WorkspaceProfileStore.Load(profilePath);
            Assert.Equal(tempDir, reloaded.LastOutputDirectory);
            Assert.Equal(SurvivorKind.Francis, reloaded.LastSelectedSurvivor);
            Assert.Equal(3, reloaded.SurvivorBindings.Count);

            var rZoey = reloaded.SurvivorBindings[SurvivorKind.Zoey];
            Assert.Equal("KLab_Avatar_plum_UsagisanRoomWearRe", rZoey.AvatarDisplayName);
            Assert.Equal(portraitPath, rZoey.CachedPortraitPath);
            Assert.Equal(PartExportMode.BodygroupToggle, rZoey.OptionsPreset.PartModes["Pajama_Jacket"]);
            Assert.Equal("coat", rZoey.OptionsPreset.PartBodygroupGroups["Pajama_Jacket"]);
            Assert.True(rZoey.OptionsPreset.FirstPersonArmPartOverrides["Body"]);
            Assert.False(rZoey.OptionsPreset.FirstPersonArmPartOverrides["Pajama_Jacket"]);
            Assert.True(rZoey.OptionsPreset.PhysBoneChainOverrides["Hair_Back_L"]);
            Assert.False(rZoey.OptionsPreset.PhysBoneChainOverrides["Hair_Front"]);
            Assert.Equal(0.96f, rZoey.OptionsPreset.HeightScale, 3);
            Assert.Equal(-0.5f, rZoey.OptionsPreset.WeaponHandOffsetY, 3);

            var rFrancis = reloaded.SurvivorBindings[SurvivorKind.Francis];
            Assert.False(rFrancis.OptionsPreset.EnableJiggleBones);
            Assert.True(rFrancis.OptionsPreset.UnlitSelfIllum);
            Assert.Equal(PartExportMode.Hidden, rFrancis.OptionsPreset.PartModes["CatHood"]);
            Assert.True(rFrancis.OptionsPreset.FirstPersonArmPartOverrides["Parker_Sleeves"]);
            Assert.False(rFrancis.OptionsPreset.PhysBoneChainOverrides["Tail_01"]);

            // Prepare RosterCompileItems from reloaded bindings and verify each gets its own clean VPK name
            var compileItems = reloaded.SurvivorBindings.Values
                .Select(b => new RosterCompileItem
                {
                    Survivor = b.Survivor,
                    Scene = new AvatarScene { Name = b.AvatarDisplayName, SourcePath = b.SourcePath },
                    Options = b.OptionsPreset.ToConvertOptions(b.Survivor),
                    DisplayName = b.AvatarDisplayName
                })
                .ToList();

            Assert.Equal(3, compileItems.Count);
            var generatedNames = compileItems
                .Select(i => ManikinConverter.BuildAddonVpkFileName(i.Options.AddonTitle, i.Survivor, i.Scene.Name))
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("KLab_Avatar_plum_UsagisanRoomWearRe_zoey.vpk", generatedNames);
            Assert.Contains("KLab_Avatar_NekonekoParker_francis.vpk", generatedNames);
            Assert.Contains("KLab_Avatar_shinano_CampusLook_rochelle.vpk", generatedNames);

            // Unbind one slot and re-persist
            reloaded.SurvivorBindings.Remove(SurvivorKind.Francis);
            WorkspaceProfileStore.SaveAtomic(reloaded, profilePath);
            var afterUnbind = WorkspaceProfileStore.Load(profilePath);
            Assert.Equal(2, afterUnbind.SurvivorBindings.Count);
            Assert.False(afterUnbind.SurvivorBindings.ContainsKey(SurvivorKind.Francis));
            Assert.True(afterUnbind.AvatarPresets.ContainsKey(zoeyKey));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
