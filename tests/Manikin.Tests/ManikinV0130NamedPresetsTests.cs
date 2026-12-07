using System.Numerics;
using System.Text;
using Manikin.Core.Models;
using Xunit;

namespace Manikin.Tests;

public sealed class ManikinV0130NamedPresetsTests
{
    private static string CreateTempProfilePath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "manikin-v0130-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "workspace-profile.json");
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir, "src", "Manikin.App")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }

        throw new InvalidOperationException("Could not locate Manikin repository root.");
    }

    [Fact]
    public void NamedPresets_Crud_Duplicate_And_PersistenceRoundTrip()
    {
        string profilePath = CreateTempProfilePath();
        try
        {
            var profile = WorkspaceProfile.CreateDefault();
            var defaultPreset = profile.GetActivePreset();
            Assert.Equal(WorkspaceProfile.DefaultPresetName, defaultPreset.Name);
            Assert.Single(profile.Presets);

            defaultPreset.Bindings[SurvivorKind.Zoey] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Zoey,
                SourcePath = @"C:\Avatars\Rin.manikin.zip",
                AvatarEntryId = "rin-main",
                AvatarDisplayName = "Rin_Default",
                OptionsPreset = new SavedConvertPreset
                {
                    AddonTitle = "Rin Zoey",
                    HeightScale = 1.05f,
                    PartModes = new Dictionary<string, PartExportMode>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Coat"] = PartExportMode.BodygroupToggle,
                        ["Hair"] = PartExportMode.AlwaysVisible
                    }
                }
            };

            // Create new preset
            var second = profile.CreatePreset("日常四人组");
            Assert.Equal(2, profile.Presets.Count);
            Assert.Equal(second.Id, profile.ActivePresetId);
            Assert.Empty(second.Bindings);
            Assert.Same(second.Bindings, profile.SurvivorBindings);

            second.Bindings[SurvivorKind.Rochelle] = new SurvivorSlotBinding
            {
                Survivor = SurvivorKind.Rochelle,
                SourcePath = @"C:\Avatars\Miku.manikin.zip",
                AvatarDisplayName = "Miku_Casual",
                OptionsPreset = new SavedConvertPreset { EnableOutline = true }
            };

            // Rename active preset (rejects blank, accepts trimmed)
            Assert.False(profile.RenameActivePreset("   "));
            Assert.True(profile.RenameActivePreset("  双人联机方案  "));
            Assert.Equal("双人联机方案", second.Name);

            // Duplicate active preset -> deep copy independent of source
            var dup = profile.DuplicateActivePreset();
            Assert.Equal(3, profile.Presets.Count);
            Assert.Equal("双人联机方案 副本", dup.Name);
            Assert.NotEqual(second.Id, dup.Id);
            Assert.True(dup.Bindings.ContainsKey(SurvivorKind.Rochelle));
            dup.Bindings[SurvivorKind.Rochelle].OptionsPreset.EnableOutline = false;
            Assert.True(second.Bindings[SurvivorKind.Rochelle].OptionsPreset.EnableOutline);

            // Persist & reload
            WorkspaceProfileStore.SaveAtomic(profile, profilePath);
            var reloaded = WorkspaceProfileStore.Load(profilePath);
            Assert.Equal(3, reloaded.Presets.Count);
            Assert.Equal(dup.Id, reloaded.ActivePresetId);
            Assert.Equal("双人联机方案 副本", reloaded.GetActivePreset().Name);
            Assert.False(reloaded.GetActivePreset().Bindings[SurvivorKind.Rochelle].OptionsPreset.EnableOutline);

            // Select preset
            Assert.True(reloaded.SelectPreset(defaultPreset.Id));
            Assert.Equal(WorkspaceProfile.DefaultPresetName, reloaded.GetActivePreset().Name);
            Assert.True(reloaded.SurvivorBindings.ContainsKey(SurvivorKind.Zoey));
            Assert.Equal(PartExportMode.BodygroupToggle, reloaded.SurvivorBindings[SurvivorKind.Zoey].OptionsPreset.PartModes["coat"]);

            // Delete active presets down to last one, then deleting last one resets to empty 默认方案
            var afterDel1 = reloaded.DeleteActivePreset();
            Assert.Equal(2, reloaded.Presets.Count);
            Assert.Equal(afterDel1.Id, reloaded.ActivePresetId);

            reloaded.DeleteActivePreset();
            Assert.Single(reloaded.Presets);

            var resetLast = reloaded.DeleteActivePreset();
            Assert.Single(reloaded.Presets);
            Assert.Equal(WorkspaceProfile.DefaultPresetName, resetLast.Name);
            Assert.Empty(resetLast.Bindings);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(profilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LegacyWorkspaceProfile_WithoutPresets_MigratesLosslesslyToDefaultPreset()
    {
        string profilePath = CreateTempProfilePath();
        try
        {
            string legacyJson = """
            {
              "LastOutputDirectory": "D:\\Games\\L4D2\\addons",
              "LastSelectedSurvivor": "Bill",
              "SurvivorBindings": {
                "Zoey": {
                  "Survivor": "Zoey",
                  "SourcePath": "C:\\Avatars\\LegacyRin.manikin.zip",
                  "AvatarEntryId": "entry-01",
                  "AvatarDisplayName": "LegacyRin",
                  "CachedPortraitPath": "C:\\Cache\\zoey.png",
                  "OptionsPreset": {
                    "AddonTitle": "Legacy Rin",
                    "HeightScale": 0.96,
                    "EnableJiggleBones": true,
                    "PartModes": {
                      "Jacket": "BodygroupToggle"
                    },
                    "PhysBoneChainOverrides": {
                      "Hair_L": false
                    }
                  }
                },
                "Bill": {
                  "Survivor": "Bill",
                  "SourcePath": "C:\\Avatars\\LegacyLen.manikin.zip",
                  "AvatarDisplayName": "LegacyLen",
                  "OptionsPreset": {
                    "EnableOutline": true
                  }
                }
              }
            }
            """;

            File.WriteAllText(profilePath, legacyJson, new UTF8Encoding(false));

            var migrated = WorkspaceProfileStore.Load(profilePath);
            Assert.Single(migrated.Presets);

            var active = migrated.GetActivePreset();
            Assert.Equal(WorkspaceProfile.DefaultPresetName, active.Name);
            Assert.False(string.IsNullOrWhiteSpace(active.Id));
            Assert.Equal(active.Id, migrated.ActivePresetId);
            Assert.Equal(2, active.Bindings.Count);
            Assert.Same(active.Bindings, migrated.SurvivorBindings);

            var zoey = active.Bindings[SurvivorKind.Zoey];
            Assert.Equal("LegacyRin", zoey.AvatarDisplayName);
            Assert.Equal("entry-01", zoey.AvatarEntryId);
            Assert.Equal(@"C:\Cache\zoey.png", zoey.CachedPortraitPath);
            Assert.Equal(0.96f, zoey.OptionsPreset.HeightScale, precision: 3);
            Assert.Equal(PartExportMode.BodygroupToggle, zoey.OptionsPreset.PartModes["jacket"]);
            Assert.False(zoey.OptionsPreset.PhysBoneChainOverrides["hair_l"]);

            var bill = active.Bindings[SurvivorKind.Bill];
            Assert.Equal("LegacyLen", bill.AvatarDisplayName);
            Assert.True(bill.OptionsPreset.EnableOutline);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(profilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WorkbenchDecoupling_DeepCopyAndDirtyContentEquals_NeverMutatesStoredSlot()
    {
        var profile = WorkspaceProfile.CreateDefault();
        var storedPreset = new SavedConvertPreset
        {
            AddonTitle = "Rin Outfit A",
            HeightScale = 1.0f,
            ArmFoldAngleDeg = 6.0f,
            EnableJiggleBones = true,
            MaxJiggleBoneCount = 48,
            PartModes = new Dictionary<string, PartExportMode>(StringComparer.OrdinalIgnoreCase)
            {
                ["Coat"] = PartExportMode.AlwaysVisible,
                ["Hat"] = PartExportMode.Hidden
            },
            FirstPersonArmPartOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Sleeve"] = true
            },
            PhysBoneChainOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ribbon_L"] = true
            }
        };

        var active = profile.GetActivePreset();
        active.Bindings[SurvivorKind.Zoey] = new SurvivorSlotBinding
        {
            Survivor = SurvivorKind.Zoey,
            SourcePath = @"C:\Avatars\Rin.manikin.zip",
            AvatarDisplayName = "Rin",
            OptionsPreset = storedPreset.Clone()
        };

        // Load into workbench via deep copy (Clone + ToConvertOptions)
        var loadedOptions = active.Bindings[SurvivorKind.Zoey].OptionsPreset.Clone().ToConvertOptions(SurvivorKind.Zoey);
        var cleanSnapshot = SavedConvertPreset.FromConvertOptions(loadedOptions);
        Assert.True(active.Bindings[SurvivorKind.Zoey].OptionsPreset.ContentEquals(cleanSnapshot));

        // Mutate workbench options & part/1P/PhysBone dictionaries freely
        loadedOptions.HeightScale = 1.12f;
        loadedOptions.WeaponHandOffset = new Vector3(1.5f, 0f, -0.5f);
        loadedOptions.PartModes["Coat"] = PartExportMode.Hidden;
        loadedOptions.FirstPersonArmPartOverrides["Sleeve"] = false;
        loadedOptions.PhysBoneChainOverrides["Ribbon_L"] = false;

        // Stored slot must remain completely untouched
        var slotPreset = active.Bindings[SurvivorKind.Zoey].OptionsPreset;
        Assert.Equal(1.0f, slotPreset.HeightScale, precision: 3);
        Assert.Equal(0f, slotPreset.WeaponHandOffsetX, precision: 3);
        Assert.Equal(PartExportMode.AlwaysVisible, slotPreset.PartModes["Coat"]);
        Assert.True(slotPreset.FirstPersonArmPartOverrides["Sleeve"]);
        Assert.True(slotPreset.PhysBoneChainOverrides["Ribbon_L"]);

        // ContentEquals must accurately report dirty state
        var dirtySnapshot = SavedConvertPreset.FromConvertOptions(loadedOptions);
        Assert.False(slotPreset.ContentEquals(dirtySnapshot));

        // Restoring values brings ContentEquals back to clean
        loadedOptions.HeightScale = 1.0f;
        loadedOptions.WeaponHandOffset = Vector3.Zero;
        loadedOptions.PartModes["Coat"] = PartExportMode.AlwaysVisible;
        loadedOptions.FirstPersonArmPartOverrides["Sleeve"] = true;
        loadedOptions.PhysBoneChainOverrides["Ribbon_L"] = true;
        Assert.True(slotPreset.ContentEquals(SavedConvertPreset.FromConvertOptions(loadedOptions)));
    }

    [Fact]
    public void CachedPortraits_AreIsolatedByPresetId()
    {
        string profilePath = CreateTempProfilePath();
        try
        {
            byte[] pngA = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02];
            byte[] pngB = [0x89, 0x50, 0x4E, 0x47, 0x09, 0x0A, 0x0B];

            string? pathA = WorkspaceProfileStore.SaveCachedPortrait(SurvivorKind.Zoey, pngA, profilePath, presetId: "preset_alpha");
            string? pathB = WorkspaceProfileStore.SaveCachedPortrait(SurvivorKind.Zoey, pngB, profilePath, presetId: "preset_beta");

            Assert.False(string.IsNullOrWhiteSpace(pathA));
            Assert.False(string.IsNullOrWhiteSpace(pathB));
            Assert.NotEqual(pathA, pathB, StringComparer.OrdinalIgnoreCase);
            Assert.EndsWith("preset_alpha_zoey.png", pathA!, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("preset_beta_zoey.png", pathB!, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(pngA, File.ReadAllBytes(pathA!));
            Assert.Equal(pngB, File.ReadAllBytes(pathB!));
        }
        finally
        {
            string? dir = Path.GetDirectoryName(profilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UiSources_HaveZeroUserFacingNdmfCopy_AndCarryV0130Badge()
    {
        string repoRoot = FindRepoRoot();
        string mainXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml"), Encoding.UTF8);
        string workbenchCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Manikin.App", "WorkbenchState.cs"), Encoding.UTF8);
        string[] mainCsLines = File.ReadAllLines(Path.Combine(repoRoot, "src", "Manikin.App", "MainWindow.xaml.cs"), Encoding.UTF8);

        Assert.DoesNotContain("NDMF", mainXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NDMF", workbenchCs, StringComparison.OrdinalIgnoreCase);

        // In MainWindow.xaml.cs, only backend log-progress matching (message.Contains("NDMF")) is permitted;
        // no user-facing copy may contain "NDMF".
        foreach (string line in mainCsLines)
        {
            if (line.Contains("NDMF", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("message.Contains(\"NDMF\"", line, StringComparison.Ordinal);
            }
        }

        Assert.Contains("v0.15.8", mainXaml, StringComparison.Ordinal);
        Assert.Contains("VRCSDK", mainXaml, StringComparison.Ordinal);
    }
}
