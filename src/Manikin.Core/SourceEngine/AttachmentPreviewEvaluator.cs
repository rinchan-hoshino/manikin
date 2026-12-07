using System.Numerics;
using Manikin.Core.Exporters;
using Manikin.Core.Pipeline;

namespace Manikin.Core.SourceEngine;

public enum HolsteredAttachmentSlot
{
    Pistol = 0,
    PrimaryRifle = 1,
    Medkit = 2,
    Pills = 3,
    Molotov = 4
}

public sealed class EvaluatedAttachmentItem
{
    public HolsteredAttachmentSlot Slot { get; init; }
    public string AttachmentName { get; init; } = string.Empty;
    public string ParentBoneName { get; init; } = string.Empty;
    public Vector3 LocalOffset { get; init; }
    public Vector3 RotateAnglesDegrees { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public Vector3 WorldPosition => WorldMatrix.Translation;
    public SourceWeaponMesh? Mesh { get; init; }
}

/// <summary>
/// Evaluates exact in-game holstered weapon/item attachment world transforms and meshes
/// using SurvivorTemplateCatalog's per-survivor OfficialAttachmentMacros, QcGenerator's
/// adaptive attachment scaling rules, and the current posed 3P skeleton matrices.
/// </summary>
public static class AttachmentPreviewEvaluator
{
    private static readonly HolsteredAttachmentSlot[] DefaultSlots =
    [
        HolsteredAttachmentSlot.Pistol,
        HolsteredAttachmentSlot.PrimaryRifle,
        HolsteredAttachmentSlot.Medkit,
        HolsteredAttachmentSlot.Pills,
        HolsteredAttachmentSlot.Molotov
    ];

    public static string GetAttachmentName(HolsteredAttachmentSlot slot) => slot switch
    {
        HolsteredAttachmentSlot.Pistol => "pistol",
        HolsteredAttachmentSlot.PrimaryRifle => "primary",
        HolsteredAttachmentSlot.Medkit => "medkit",
        HolsteredAttachmentSlot.Pills => "pills",
        HolsteredAttachmentSlot.Molotov => "molotov",
        _ => "pistol"
    };

    /// <summary>
    /// Exact Source Engine world-weapon idle rotation (<c>RAWROT2 quat=(0.5, 0.5, 0.5, 0.5)</c>
    /// verified directly from L4D2 <c>w_pistol_a.mdl</c>, <c>w_rifle_m16a2.mdl</c>, and
    /// <c>w_eq_medkit.mdl</c>): maps <c>ValveBiped.weapon_bone</c> local axes (+Z barrel, +Y top, +X right)
    /// into holstered <c>$Attachment</c> space (+X barrel/down-thigh, +Z top, +Y outward/side).
    /// </summary>
    public static readonly Matrix4x4 WeaponBoneToAttachmentRotation =
        Matrix4x4.CreateFromQuaternion(new Quaternion(0.5f, 0.5f, 0.5f, 0.5f));

    public static List<EvaluatedAttachmentItem> EvaluateHolsteredAttachments(
        RetargetedModel model,
        EvaluatedSkeletonPose posedSkeleton,
        string? l4d2Dir = null,
        IReadOnlyCollection<HolsteredAttachmentSlot>? slots = null)
    {
        var resolved = QcGenerator.ResolveAdaptiveAttachments(model);
        var byName = new Dictionary<string, QcGenerator.ResolvedAttachment>(resolved.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var att in resolved)
            byName[att.Name] = att;

        var requested = slots is { Count: > 0 } ? slots : DefaultSlots;
        var results = new List<EvaluatedAttachmentItem>(requested.Count);

        foreach (var slot in requested)
        {
            string attName = GetAttachmentName(slot);
            if (!byName.TryGetValue(attName, out var att))
                continue;

            if (!posedSkeleton.WorldByBoneName.TryGetValue(att.BoneName, out var boneWorld))
                continue;

            Matrix4x4 localAttMat = CreateSourceAttachmentLocalMatrix(att.LocalOffset, att.RotateAngles);
            bool isWeaponBoneMesh = slot is HolsteredAttachmentSlot.Pistol
                or HolsteredAttachmentSlot.PrimaryRifle
                or HolsteredAttachmentSlot.Medkit;
            Matrix4x4 worldMat = isWeaponBoneMesh
                ? WeaponBoneToAttachmentRotation * localAttMat * boneWorld
                : localAttMat * boneWorld;

            results.Add(new EvaluatedAttachmentItem
            {
                Slot = slot,
                AttachmentName = att.Name,
                ParentBoneName = att.BoneName,
                LocalOffset = att.LocalOffset,
                RotateAnglesDegrees = att.RotateAngles,
                WorldMatrix = worldMat,
                Mesh = ResolveSlotMesh(slot, l4d2Dir)
            });
        }

        return results;
    }

    /// <summary>
    /// Converts Source QC $Attachment local offset + "rotate pitch yaw roll" (degrees)
    /// into a row-vector local transform matrix (matching Valve AngleMatrix(QAngle) + SetOrigin).
    /// </summary>
    public static Matrix4x4 CreateSourceAttachmentLocalMatrix(Vector3 localOffset, Vector3 rotateDegrees)
    {
        // Source QC rotate is QAngle(pitch=Y, yaw=Z, roll=X) in degrees
        float degToRad = MathF.PI / 180f;
        float pitch = rotateDegrees.X * degToRad;
        float yaw = rotateDegrees.Y * degToRad;
        float roll = rotateDegrees.Z * degToRad;

        // Valve AngleMatrix: R = Rz(yaw) * Ry(pitch) * Rx(roll) in column-vector math
        // -> in System.Numerics row-vector math: Rx(roll) * Ry(pitch) * Rz(yaw)
        Matrix4x4 rot =
            Matrix4x4.CreateRotationX(roll) *
            Matrix4x4.CreateRotationY(pitch) *
            Matrix4x4.CreateRotationZ(yaw);

        rot.M41 = localOffset.X;
        rot.M42 = localOffset.Y;
        rot.M43 = localOffset.Z;
        rot.M44 = 1f;
        return rot;
    }

    private static SourceWeaponMesh? ResolveSlotMesh(HolsteredAttachmentSlot slot, string? l4d2Dir)
    {
        return slot switch
        {
            HolsteredAttachmentSlot.Pistol => BuiltinPoseLibrary.GetWeaponMesh(PreviewPoseKind.Pistol, l4d2Dir),
            HolsteredAttachmentSlot.PrimaryRifle => BuiltinPoseLibrary.GetWeaponMesh(PreviewPoseKind.Rifle, l4d2Dir),
            HolsteredAttachmentSlot.Medkit => BuiltinPoseLibrary.GetWeaponMesh(PreviewPoseKind.Medkit, l4d2Dir),
            HolsteredAttachmentSlot.Pills => BuildProceduralPropBox("pills", new Vector3(1.6f, 1.6f, 3.6f)),
            HolsteredAttachmentSlot.Molotov => BuildProceduralPropBox("molotov", new Vector3(2.2f, 2.2f, 8.0f)),
            _ => null
        };
    }

    private static SourceWeaponMesh BuildProceduralPropBox(string name, Vector3 size)
    {
        Vector3 h = size * 0.5f;
        var mesh = new SourceWeaponMesh
        {
            Name = name,
            BoundsMin = -h,
            BoundsMax = h
        };

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            mesh.TriangleVertices.Add(new SourceWeaponVertex(a, n, Vector2.Zero));
            mesh.TriangleVertices.Add(new SourceWeaponVertex(b, n, Vector2.UnitX));
            mesh.TriangleVertices.Add(new SourceWeaponVertex(c, n, Vector2.One));
            mesh.TriangleVertices.Add(new SourceWeaponVertex(a, n, Vector2.Zero));
            mesh.TriangleVertices.Add(new SourceWeaponVertex(c, n, Vector2.One));
            mesh.TriangleVertices.Add(new SourceWeaponVertex(d, n, Vector2.UnitY));
        }

        Vector3 p000 = new(-h.X, -h.Y, -h.Z), p100 = new(h.X, -h.Y, -h.Z);
        Vector3 p110 = new(h.X, h.Y, -h.Z), p010 = new(-h.X, h.Y, -h.Z);
        Vector3 p001 = new(-h.X, -h.Y, h.Z), p101 = new(h.X, -h.Y, h.Z);
        Vector3 p111 = new(h.X, h.Y, h.Z), p011 = new(-h.X, h.Y, h.Z);

        AddQuad(p001, p101, p111, p011, Vector3.UnitZ);
        AddQuad(p000, p010, p110, p100, -Vector3.UnitZ);
        AddQuad(p100, p110, p111, p101, Vector3.UnitX);
        AddQuad(p000, p001, p011, p010, -Vector3.UnitX);
        AddQuad(p010, p011, p111, p110, Vector3.UnitY);
        AddQuad(p000, p100, p101, p001, -Vector3.UnitY);
        return mesh;
    }
}
