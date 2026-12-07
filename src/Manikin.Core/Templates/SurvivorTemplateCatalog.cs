using System.Globalization;
using System.Numerics;
using System.Reflection;
using Manikin.Core.Models;

namespace Manikin.Core.Templates;

public readonly record struct AttachmentTemplate(
    string Name,
    string BoneName,
    Vector3 LocalOffset,
    Vector3 RotateAngles);

public sealed record SurvivorTemplateInfo(
    SurvivorKind Kind,
    string DisplayName,
    string Codename,
    string AnimSet,
    string ModelPath,
    string VArmsModelPath,
    string VguiPanelName,
    string VguiIncapName,
    string VguiLobbyName,
    string VguiSelectName,
    string[] Attachments);

public static class SurvivorTemplateCatalog
{
    private static readonly Dictionary<string, string> AttachmentMacros = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eyes"] = "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 4.04 -2.79 0.06 rotate 0 -89.37 -90",
        ["mouth"] = "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.84 -6.09 -0.16 rotate 0 -80 -90",
        ["molotov"] = "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.43 -2.62 7.54 rotate -63.44 -74.67 -101.41",
        ["pills"] = "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -4.48 3.86 -7.36 rotate -39.75 -103.16 -81.96",
        ["grenade"] = "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -0.73 1.26 8.48 rotate -90 -175.23 0",
        ["pistol"] = "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" -3.16 1.95 -5.18 rotate -3.66 -0.47 88.48",
        ["primary"] = "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 2.92 -4.69 -2.5 rotate -13.7 170.19 174.29",
        ["medkit"] = "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.22 -5.31 -1.25 rotate 5.03 77.16 0",
        ["melee"] = "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.61 -5.06 4.98 rotate 24.08 175.37 97.14",
        ["weapon_bone"] = "$Attachment \"weapon_bone\" \"ValveBiped.weapon_bone\" 0 0 0 rotate 0 0 0",
        ["L_weapon_bone"] = "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
        ["attach_R_shoulderBladeAim"] = "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.07 -1.33 -3.36 rotate -90 -102.85 0",
        ["attach_L_shoulderBladeAim"] = "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.07 -1.33 3.36 rotate -90 -102.85 0",
        ["R_shoulderBladeAim"] = "$Attachment \"R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate 0 0 0",
        ["L_shoulderBladeAim"] = "$Attachment \"L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate 0 0 0",
        ["lfoot"] = "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 4.77 0 rotate 0 0 0",
        ["rfoot"] = "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 4.77 0 rotate 0 0 0",
        ["muzzle_flash"] = "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
        ["survivor_neck"] = "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
        ["forward"] = "$Attachment \"forward\" \"ValveBiped.Bip01_Head1\" 1.91 -2.46 0.00 rotate 0 -72 -90",
        ["bleedout"] = "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.07 9.55 4.78 rotate 0 0 0",
        ["survivor_light"] = "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 5.73 22.92 0 rotate 0 -80 -90",
        ["legL_B"] = "$Attachment \"legL_B\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate -90 -90 0",
        ["armL_B"] = "$Attachment \"armL_B\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate -90 -90 0",
        ["armL_T"] = "$Attachment \"armL_T\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate -90 -90 0",
        ["armR_T"] = "$Attachment \"armR_T\" \"ValveBiped.Bip01_R_Forearm\" 0 0 0 rotate -90 -90 0",
        ["armL"] = "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
        ["legL"] = "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
        ["thighL"] = "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
        ["spine"] = "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
        ["legR"] = "$Attachment \"legR\" \"ValveBiped.Bip01_R_Thigh\" 0 0 0 rotate 0 0 0",
        ["legR_B"] = "$Attachment \"legR_B\" \"ValveBiped.Bip01_R_Thigh\" 0 0 0 rotate -90 -90 0",
        ["cigarette"] = "$Attachment \"cigarette\" \"ValveBiped.Bip01_Head1\" -0.2 -5.1 1.8 rotate 0 -90 -90",
        ["eholster"] = "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"
    };

    // Exact per-survivor $Attachment data extracted from Valve's official L4D2 `update/pak01` survivor_*.mdl
    // (bone-local position + AngleMatrix-exact rotation). Each survivor's ValveBiped thigh/spine bone roll differs,
    // so one shared table cannot be reused across survivors: e.g. Ellis's `pistol` (-3.16 1.95 -5.18) applied to
    // Nick's R_Thigh frame lifts the holstered pistol into the crotch. Only attachments on bones present in the
    // Manikin skeleton are listed; `eholster` (Francis-only in stock L4D2) is re-expressed in each survivor's
    // L_Thigh frame from Francis's world placement. Anything missing falls back to <see cref="AttachmentMacros"/>.
    private static readonly Dictionary<SurvivorKind, Dictionary<string, string>> OfficialAttachmentMacros = new()
    {
        [SurvivorKind.Zoey] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.5 10 5 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 3.04 -2.42 -0.01 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Pelvis\" 5.55 4.03 2.44 rotate 0 0 -90",
            "$Attachment \"L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legR\" \"ValveBiped.Bip01_R_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -0.85 -5.42 -2.32 rotate 5.03 88.01 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.64 -4.1 4.45 rotate 24 175 97",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Pelvis\" 6.25 3.04 -2.85 rotate 26.07 5.23 -89.64",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.8 -5.8 -0.15 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Pelvis\" -5.11 -0.49 3.22 rotate -0.71 177.48 91.57",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 4.21 -2.88 -2.7 rotate -15.77 -173.22 167.93",
            "$Attachment \"R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate 0 0 0",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6 24 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 4.69 -1.54 5.72 rotate 3.64 -90.21 101.98"),
        [SurvivorKind.Rochelle] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -9.36 -1.23 3.12 rotate -90 -103 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -9.36 -1.23 -4.51 rotate -90 -103 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 8.44 8.88 4.44 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 3.42 -2.36 0.05 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -0.68 1.17 6.97 rotate -90 -175 0",
            "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 4.44 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -0.65 -3.86 -1.16 rotate 5 77 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.64 -3.47 4.45 rotate 24 -175 97",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.2 -2.44 7.01 rotate -63 -75 -101",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.71 -5.15 -0.13 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -2.63 0.63 -7.56 rotate -41 -88 -87",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" -2.95 1.84 -4.61 rotate -4 0 92",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 2.71 -3.2 -2.33 rotate -14 178 174",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 4.44 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 5.33 21.31 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"weapon_bone\" \"ValveBiped.weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"),
        [SurvivorKind.Nick] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.54 -1.39 3.51 rotate -90 -102.85 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.54 -1.39 -5.08 rotate -90 -102.85 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.5 10 5 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 3.56 -2.83 0.01 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -2.29 1.19 8.98 rotate -90 -175.23 0",
            "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.27 -5.57 -1.31 rotate 5.03 77.16 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.73 -5.3 5.21 rotate 23.08 -177.46 100.01",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.59 -2.79 7.97 rotate -63.44 -74.67 -101.41",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.8 -5.8 -0.15 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -2.96 0.71 -8.06 rotate -41.18 -88.48 -87.05",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" 3.24 0.77 -5.86 rotate -4.35 3.42 83.61",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 2.66 -5.66 -4.2 rotate -19.34 176.49 174.03",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6 24 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"weapon_bone\" \"ValveBiped.weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.2 -2.03 5.1 rotate 9.47 -90.11 96.8"),
        [SurvivorKind.Ellis] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.07 -1.33 3.36 rotate -90 -102.85 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.07 -1.33 -4.85 rotate -90 -102.85 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.07 9.55 4.78 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 2.32 -2.55 0.06 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -0.73 1.26 8.48 rotate -90 -175.23 0",
            "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 4.77 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.22 -5.31 -1.25 rotate 5.03 77.16 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.61 -5.06 4.98 rotate 24.08 175.37 97.14",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.43 -2.62 7.54 rotate -63.44 -74.67 -101.41",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.76 -5.54 -0.14 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -4.48 3.86 -7.36 rotate -39.75 -103.16 -81.96",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" -3.16 1.95 -5.18 rotate -3.66 -0.47 88.48",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 2.92 -4.69 -2.5 rotate -13.7 170.19 174.29",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 4.77 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 5.73 22.92 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"weapon_bone\" \"ValveBiped.weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"),
        [SurvivorKind.Coach] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.97 10.5 5.25 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 2.92 -2.8 0 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -0.81 1.39 9.32 rotate -90 -175 0",
            "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.33 -5.85 -1.38 rotate 5 77 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.87 -5.56 5.47 rotate 24 175 97",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.78 -2.89 8.28 rotate -63 -75 -101",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.84 -6.09 -0.16 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -3.11 0.75 -8.46 rotate -41 -88 -87",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" -3.49 2.17 -5.47 rotate -4 0 96",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 3.2 -5.16 -2.75 rotate -14 170 174",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6.3 25.2 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8"),
        [SurvivorKind.Bill] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.54 -1.39 3.51 rotate -90 -103 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -10.54 -1.39 -5.08 rotate -90 -103 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.5 10 5 rotate 0 0 0",
            "$Attachment \"cigarette\" \"ValveBiped.Bip01_Head1\" -0.2 -5.1 1.8 rotate 0 -90 -90",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 3.56 -2.83 0.01 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -2.29 1.19 8.98 rotate -90 -175 0",
            "$Attachment \"L_weapon_bone\" \"ValveBiped.L_weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.27 -5.57 -1.31 rotate 5 77 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.73 -5.3 5.21 rotate 23 -177 100",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.59 -2.79 7.97 rotate -63 -75 -101",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.8 -5.8 -0.15 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -2.96 0.71 -8.06 rotate -41 -88 -87",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" 3.31 0.69 -6.64 rotate -12 3 84",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 3.05 -4.91 -2.62 rotate -14 170 174",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6 24 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"weapon_bone\" \"ValveBiped.weapon_bone\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.2 -2.03 5.1 rotate 9.47 -90.11 96.8"),
        [SurvivorKind.Francis] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -11.07 -1.46 3.69 rotate -90 -102.85 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -11.07 -1.46 -5.33 rotate -90 -102.85 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.97 10.5 5.25 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 4.04 -2.79 0.06 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -0.8 1.38 9.33 rotate -90 -175.23 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.34 -5.84 -1.37 rotate 5.03 77.16 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 3.01 -5.84 5.74 rotate 24 175 97",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.78 -2.89 8.29 rotate -63.44 -74.67 -101.41",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.84 -6.09 -0.16 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -3.1 0.74 -8.47 rotate -41.18 -88.48 -87.05",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" -3.47 2.15 -5.69 rotate -3.66 -0.47 88.48",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 3.21 -5.16 -2.75 rotate -13.7 170.19 174.29",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6.3 25.2 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0"),
        [SurvivorKind.Louis] = OfficialAttachments(
            "$Attachment \"armL\" \"ValveBiped.Bip01_L_Forearm\" 0 0 0 rotate 0 0 0",
            "$Attachment \"attach_L_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -11.07 -1.46 3.69 rotate -90 -102.85 0",
            "$Attachment \"attach_R_shoulderBladeAim\" \"ValveBiped.Bip01_Spine4\" -11.07 -1.46 -5.33 rotate -90 -102.85 0",
            "$Attachment \"bleedout\" \"ValveBiped.Bip01_Pelvis\" 9.97 10.5 5.25 rotate 0 0 0",
            "$Attachment \"eyes\" \"ValveBiped.Bip01_Head1\" 3.73 -3 0.02 rotate 0 -89.37 -90",
            "$Attachment \"grenade\" \"ValveBiped.Bip01_Spine\" -1.31 -0.67 7.9 rotate -90 -175.23 0",
            "$Attachment \"legL\" \"ValveBiped.Bip01_L_Calf\" 0 0 0 rotate 0 0 0",
            "$Attachment \"lfoot\" \"ValveBiped.Bip01_L_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"medkit\" \"ValveBiped.Bip01_Spine4\" -1.34 -5.84 -1.37 rotate 5.03 77.16 0",
            "$Attachment \"melee\" \"ValveBiped.Bip01_Spine4\" 2.74 -5.31 5.23 rotate 24 175 97",
            "$Attachment \"molotov\" \"ValveBiped.Bip01_Spine\" -3.78 -2.89 8.29 rotate -63.44 -74.67 -101.41",
            "$Attachment \"mouth\" \"ValveBiped.Bip01_Head1\" 0.84 -6.09 -0.16 rotate 0 -80 -90",
            "$Attachment \"muzzle_flash\" \"ValveBiped.Bip01_L_Hand\" 0 0 0 rotate 0 0 0",
            "$Attachment \"pills\" \"ValveBiped.Bip01_Spine\" -3.1 0.74 -8.47 rotate -41.18 -88.48 -87.05",
            "$Attachment \"pistol\" \"ValveBiped.Bip01_R_Thigh\" 2.75 0.37 -5.79 rotate -8.25 3.42 83.61",
            "$Attachment \"primary\" \"ValveBiped.Bip01_Spine4\" 3.21 -5.16 -2.75 rotate -13.7 170.19 174.29",
            "$Attachment \"rfoot\" \"ValveBiped.Bip01_R_Foot\" 0 5.25 0 rotate 0 0 0",
            "$Attachment \"spine\" \"ValveBiped.Bip01_Spine\" 0 0 0 rotate -90 -90 0",
            "$Attachment \"survivor_light\" \"ValveBiped.Bip01_Spine2\" 6.3 25.2 0 rotate 0 0 0",
            "$Attachment \"survivor_neck\" \"ValveBiped.Bip01_Neck1\" 0 0 0 rotate 0 0 0",
            "$Attachment \"thighL\" \"ValveBiped.Bip01_L_Thigh\" 0 0 0 rotate 0 0 0",
            "$Attachment \"eholster\" \"ValveBiped.Bip01_L_Thigh\" 5.12 -2.21 5.1 rotate 9.47 -92.11 96.8")
    };

    private static readonly Dictionary<SurvivorKind, SurvivorTemplateInfo> Catalog = new()
    {
        [SurvivorKind.Zoey] = new(
            SurvivorKind.Zoey, "Zoey", "teenangst", "teenangst",
            "survivors/survivor_teenangst.mdl", "weapons/arms/v_arms_zoey.mdl",
            "s_panel_teenangst", "s_panel_teenangst_incap", "s_panel_lobby_teenangst", "select_zoey",
            BuildAttachments(SurvivorKind.Zoey, "eyes", "mouth", "legR", "legR_B", "molotov", "pills", "grenade", "pistol", "eholster", "primary",
                "medkit", "R_shoulderBladeAim", "L_shoulderBladeAim", "melee", "lfoot", "rfoot", "muzzle_flash",
                "survivor_neck", "forward", "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T", "armR_T",
                "armL", "legL", "thighL", "spine")),

        [SurvivorKind.Rochelle] = new(
            SurvivorKind.Rochelle, "Rochelle", "producer", "producer",
            "survivors/survivor_producer.mdl", "weapons/arms/v_arms_producer_new.mdl",
            "s_panel_producer", "s_panel_producer_incap", "s_panel_lobby_producer", "select_rochelle",
            BuildAttachments(SurvivorKind.Rochelle, "eyes", "mouth", "survivor_light", "forward", "lfoot", "rfoot", "muzzle_flash",
                "survivor_neck", "bleedout", "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL",
                "spine", "pistol", "eholster", "L_weapon_bone", "weapon_bone", "medkit", "primary", "melee", "molotov",
                "grenade", "pills", "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim")),

        [SurvivorKind.Nick] = new(
            SurvivorKind.Nick, "Nick", "gambler", "gambler",
            "survivors/survivor_gambler.mdl", "weapons/arms/v_arms_gambler_new.mdl",
            "s_panel_gambler", "s_panel_gambler_incap", "s_panel_lobby_gambler", "select_nick",
            BuildAttachments(SurvivorKind.Nick, "eyes", "mouth", "pistol", "eholster", "weapon_bone", "medkit", "primary",
                "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim", "melee", "molotov", "grenade", "pills",
                "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "forward", "bleedout", "survivor_light",
                "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL", "spine", "L_weapon_bone")),

        [SurvivorKind.Ellis] = new(
            SurvivorKind.Ellis, "Ellis", "mechanic", "mechanic",
            "survivors/survivor_mechanic.mdl", "weapons/arms/v_arms_mechanic_new.mdl",
            "s_panel_mechanic", "s_panel_mechanic_incap", "s_panel_lobby_mechanic", "select_ellis",
            BuildAttachments(SurvivorKind.Ellis, "eyes", "mouth", "survivor_light", "forward", "pistol", "eholster", "weapon_bone", "medkit",
                "primary", "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim", "melee", "molotov", "grenade",
                "pills", "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "bleedout", "legL_B", "armL_B",
                "armL_T", "armR_T", "armL", "legL", "thighL", "spine", "L_weapon_bone")),

        [SurvivorKind.Coach] = new(
            SurvivorKind.Coach, "Coach", "coach", "coach",
            "survivors/survivor_coach.mdl", "weapons/arms/v_arms_coach_new.mdl",
            "s_panel_coach", "s_panel_coach_incap", "s_panel_lobby_coach", "select_coach",
            BuildAttachments(SurvivorKind.Coach, "eyes", "mouth", "survivor_light", "forward", "pistol", "eholster", "weapon_bone", "medkit", "primary", "melee",
                "molotov", "grenade", "pills", "L_weapon_bone", "lfoot", "rfoot", "muzzle_flash", "survivor_neck",
                "bleedout", "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL", "spine")),

        [SurvivorKind.Bill] = new(
            SurvivorKind.Bill, "Bill", "namvet", "namvet",
            "survivors/survivor_namvet.mdl", "weapons/arms/v_arms_bill.mdl",
            "s_panel_namvet", "s_panel_namvet_incap", "s_panel_lobby_namvet", "select_bill",
            BuildAttachments(SurvivorKind.Bill, "eyes", "mouth", "cigarette", "melee", "pistol", "eholster", "L_weapon_bone", "weapon_bone",
                "medkit", "primary", "attach_R_shoulderBladeAim", "attach_L_shoulderBladeAim", "molotov", "grenade",
                "pills", "lfoot", "rfoot", "muzzle_flash", "survivor_neck", "forward", "bleedout", "survivor_light",
                "legL_B", "armL_B", "armL_T", "armR_T", "armL", "legL", "thighL", "spine")),

        [SurvivorKind.Francis] = new(
            SurvivorKind.Francis, "Francis", "biker", "biker",
            "survivors/survivor_biker.mdl", "weapons/arms/v_arms_francis.mdl",
            "s_panel_biker", "s_panel_biker_incap", "s_panel_lobby_biker", "select_francis",
            BuildAttachments(SurvivorKind.Francis, "eyes", "mouth", "pistol", "medkit", "primary", "attach_R_shoulderBladeAim",
                "attach_L_shoulderBladeAim", "molotov", "grenade", "pills", "melee", "eholster", "lfoot", "rfoot",
                "muzzle_flash", "survivor_neck", "forward", "bleedout", "survivor_light", "legL_B", "armL_B",
                "armL_T", "armR_T", "armL", "legL", "thighL", "spine")),

        // Verified directly against Valve official L4D2 survivor_manager.mdl header:
        // Louis intentionally $includemodel's models/survivors/anim_Biker.mdl and gestures_biker.mdl
        // (anim_manager.mdl only contains 4 revive override sequences). AnimSet = "biker" matches stock L4D2.
        [SurvivorKind.Louis] = new(
            SurvivorKind.Louis, "Louis", "manager", "biker",
            "survivors/survivor_manager.mdl", "weapons/arms/v_arms_louis.mdl",
            "s_panel_manager", "s_panel_manager_incap", "s_panel_lobby_manager", "select_louis",
            BuildAttachments(SurvivorKind.Louis, "eyes", "mouth", "pistol", "eholster", "attach_L_shoulderBladeAim", "attach_R_shoulderBladeAim",
                "primary", "medkit", "pills", "grenade", "molotov", "melee", "lfoot", "rfoot", "muzzle_flash",
                "survivor_neck", "forward", "bleedout", "survivor_light", "legL_B", "armL_B", "armL_T", "armR_T",
                "armL", "legL", "thighL", "spine"))
    };

    public static bool TryParseAttachmentMacro(string macroLine, out AttachmentTemplate parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(macroLine)) return false;

        int q1 = macroLine.IndexOf('"');
        if (q1 < 0) return false;
        int q2 = macroLine.IndexOf('"', q1 + 1);
        if (q2 < 0) return false;
        int q3 = macroLine.IndexOf('"', q2 + 1);
        if (q3 < 0) return false;
        int q4 = macroLine.IndexOf('"', q3 + 1);
        if (q4 < 0) return false;

        string name = macroLine[(q1 + 1)..q2];
        string bone = macroLine[(q3 + 1)..q4];
        string tail = macroLine[(q4 + 1)..].Trim();
        string[] tokens = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 7 || !string.Equals(tokens[3], "rotate", StringComparison.OrdinalIgnoreCase))
            return false;

        var inv = CultureInfo.InvariantCulture;
        if (!float.TryParse(tokens[0], NumberStyles.Float, inv, out float ox) ||
            !float.TryParse(tokens[1], NumberStyles.Float, inv, out float oy) ||
            !float.TryParse(tokens[2], NumberStyles.Float, inv, out float oz) ||
            !float.TryParse(tokens[4], NumberStyles.Float, inv, out float rx) ||
            !float.TryParse(tokens[5], NumberStyles.Float, inv, out float ry) ||
            !float.TryParse(tokens[6], NumberStyles.Float, inv, out float rz))
            return false;

        parsed = new AttachmentTemplate(name, bone, new Vector3(ox, oy, oz), new Vector3(rx, ry, rz));
        return true;
    }

    public static bool TryGetAttachmentMacro(string attachmentName, out string macroLine) =>
        AttachmentMacros.TryGetValue(attachmentName, out macroLine!);

    public static bool TryGetAttachmentMacro(SurvivorKind kind, string attachmentName, out string macroLine)
    {
        if (OfficialAttachmentMacros.TryGetValue(kind, out var official) &&
            official.TryGetValue(attachmentName, out macroLine!))
            return true;
        return AttachmentMacros.TryGetValue(attachmentName, out macroLine!);
    }

    private static Dictionary<string, string> OfficialAttachments(params string[] macroLines)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in macroLines)
            map[line.Split('"')[1]] = line;
        return map;
    }

    private static string[] BuildAttachments(SurvivorKind kind, params string[] names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(names.Length);
        foreach (var n in names)
        {
            if (seen.Add(n) && TryGetAttachmentMacro(kind, n, out var line))
                list.Add(line);
        }
        return list.ToArray();
    }

    public static SurvivorTemplateInfo Get(SurvivorKind kind) => Catalog[kind];

    public static IReadOnlyCollection<SurvivorTemplateInfo> All => Catalog.Values;

    public static string ReadDeclareSequencesQci(SurvivorKind kind)
    {
        var info = Get(kind);
        return ReadEmbeddedText($"Templates.DeclareSequences.{info.Codename}.qci");
    }

    public static string ReadReferenceSkeletonSmd(SurvivorKind kind)
    {
        var info = Get(kind);
        return ReadEmbeddedText($"Templates.ReferenceSkeletons.{info.Codename}.smd");
    }

    public static string ReadViewmodelSkeletonSmd(SurvivorKind kind)
    {
        var info = Get(kind);
        return ReadEmbeddedText($"Templates.ViewmodelSkeletons.{info.Codename}.smd");
    }

    private static readonly Lazy<float> CachedMedianReferenceHeadHeightZ = new(ComputeMedianReferenceHeadHeightZ);

    public static float GetMedianReferenceHeadHeightZ() => CachedMedianReferenceHeadHeightZ.Value;

    private static float ComputeMedianReferenceHeadHeightZ()
    {
        var heights = new List<float>();
        foreach (var kind in Enum.GetValues<SurvivorKind>())
        {
            var skeleton = LoadReferenceSkeleton(kind);
            var head = skeleton.FirstOrDefault(b =>
                string.Equals(b.Name, "ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase));
            if (head is not null && head.WorldPosition.Z > 1.0f)
                heights.Add(head.WorldPosition.Z);
        }

        if (heights.Count == 0)
            return 64.602209f;

        heights.Sort();
        int mid = heights.Count / 2;
        return heights.Count % 2 == 0
            ? (heights[mid - 1] + heights[mid]) * 0.5f
            : heights[mid];
    }

    public static List<SmdBone> LoadReferenceSkeleton(SurvivorKind kind) =>
        SmdSkeletonParser.Parse(ReadReferenceSkeletonSmd(kind));

    public static List<SmdBone> LoadViewmodelSkeleton(SurvivorKind kind) =>
        SmdSkeletonParser.Parse(ReadViewmodelSkeletonSmd(kind));

    private static string ReadEmbeddedText(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(logicalName)
            ?? throw new FileNotFoundException($"Embedded template resource not found: {logicalName}");
        using var sr = new StreamReader(stream);
        return sr.ReadToEnd();
    }
}
