using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Manikin.Core.SourceEngine;

public readonly struct SourceWeaponVertex
{
    public readonly Vector3 Position;
    public readonly Vector3 Normal;
    public readonly Vector2 Uv;

    public SourceWeaponVertex(Vector3 pos, Vector3 nrm, Vector2 uv)
    {
        Position = pos;
        Normal = nrm;
        Uv = uv;
    }
}

public sealed class SourceWeaponMesh
{
    public string Name { get; init; } = string.Empty;
    public string AttachmentBoneName { get; set; } = "ValveBiped.weapon_bone";
    public List<SourceWeaponVertex> TriangleVertices { get; } = [];
    public Vector3 BoundsMin { get; set; }
    public Vector3 BoundsMax { get; set; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;
}

/// <summary>
/// Loads Source Engine world weapon meshes (.mdl + .vvd + .dx90.vtx) at LOD 0 into flat triangle lists
/// in ValveBiped.weapon_bone local space (inches), ready to mount rigidly onto any posed survivor.
/// </summary>
public static class SourceWeaponMeshLoader
{
    public static SourceWeaponMesh Load(string mdlPath)
    {
        string dir = Path.GetDirectoryName(mdlPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(mdlPath);
        string vvdPath = Path.Combine(dir, stem + ".vvd");
        string vtxPath = Path.Combine(dir, stem + ".dx90.vtx");
        if (!File.Exists(vtxPath))
            vtxPath = Path.Combine(dir, stem + ".dx80.vtx");
        if (!File.Exists(vtxPath))
            vtxPath = Path.Combine(dir, stem + ".sw.vtx");

        if (!File.Exists(mdlPath) || !File.Exists(vvdPath) || !File.Exists(vtxPath))
            throw new FileNotFoundException($"Missing companion VVD/VTX files for '{mdlPath}'.");

        return Parse(
            stem,
            File.ReadAllBytes(mdlPath),
            File.ReadAllBytes(vvdPath),
            File.ReadAllBytes(vtxPath));
    }

    public static SourceWeaponMesh Parse(string name, byte[] mdl, byte[] vvd, byte[] vtx, bool keepModelSpace = false)
    {
        // 1. Parse VVD (IDSV v4)
        if (vvd.Length < 64 || Encoding.ASCII.GetString(vvd, 0, 4) != "IDSV")
            throw new InvalidDataException($"Invalid VVD header for '{name}'.");

        int lod0VertCount = ReadInt32(vvd, 16);
        int numFixups = ReadInt32(vvd, 48);
        int fixupStart = ReadInt32(vvd, 52);
        int vertDataStart = ReadInt32(vvd, 56);

        var rawVerts = new SourceWeaponVertex[Math.Max(0, lod0VertCount)];
        if (numFixups > 0 && fixupStart > 0)
        {
            int dst = 0;
            for (int f = 0; f < numFixups; f++)
            {
                int fo = fixupStart + f * 12;
                if (fo + 12 > vvd.Length) break;
                int lod = ReadInt32(vvd, fo);
                int srcId = ReadInt32(vvd, fo + 4);
                int count = ReadInt32(vvd, fo + 8);
                if (lod < 0) continue;
                for (int k = 0; k < count && dst < rawVerts.Length; k++)
                {
                    rawVerts[dst++] = ReadVvdVertex(vvd, vertDataStart + (srcId + k) * 48);
                }
            }
        }
        else
        {
            for (int i = 0; i < rawVerts.Length; i++)
            {
                rawVerts[i] = ReadVvdVertex(vvd, vertDataStart + i * 48);
            }
        }

        // 1b. Parse MDL bones to compute EF_BONEMERGE inverse bind transform for weapon attachment bone
        // (VVD vertices are stored in weapon model bind-pose world space; transforming by Inv(weaponBoneBindWorld)
        // brings them into ValveBiped.weapon_bone / ValveBiped.L_weapon_bone local space.)
        var (attachBoneName, invAttachBind) = keepModelSpace
            ? ("ValveBiped.weapon_bone", Matrix4x4.Identity)
            : ResolveWeaponAttachmentInverseBind(mdl);
        if (invAttachBind != Matrix4x4.Identity)
        {
            for (int i = 0; i < rawVerts.Length; i++)
            {
                var v = rawVerts[i];
                Vector3 p = Vector3.Transform(v.Position, invAttachBind);
                Vector3 n = Vector3.TransformNormal(v.Normal, invAttachBind);
                if (n.LengthSquared() > 1e-8f) n = Vector3.Normalize(n);
                rawVerts[i] = new SourceWeaponVertex(p, n, v.Uv);
            }
        }

        // 2. Parse MDL bodyparts -> models -> meshes to get per-mesh vertexoffset
        var mdlMeshVertOffsets = new List<List<int>>();
        int bpCount = ReadInt32(mdl, 232);
        int bpOffset = ReadInt32(mdl, 236);
        for (int bp = 0; bp < bpCount; bp++)
        {
            int bpo = bpOffset + bp * 16;
            if (bpo + 16 > mdl.Length) break;
            int numModels = ReadInt32(mdl, bpo + 4);
            int modelIdx = ReadInt32(mdl, bpo + 12);
            var modelOffsets = new List<int>();
            if (numModels > 0)
            {
                // First model (default bodygroup 0)
                int mo = bpo + modelIdx;
                if (mo + 148 <= mdl.Length)
                {
                    int numMeshes = ReadInt32(mdl, mo + 72);
                    int meshIdx = ReadInt32(mdl, mo + 76);
                    int modelVertIndex = ReadInt32(mdl, mo + 84) / 48;
                    for (int m = 0; m < numMeshes; m++)
                    {
                        int meo = mo + meshIdx + m * 116;
                        if (meo + 24 > mdl.Length) break;
                        int meshVertOffset = ReadInt32(mdl, meo + 16);
                        modelOffsets.Add(modelVertIndex + meshVertOffset);
                    }
                }
            }
            mdlMeshVertOffsets.Add(modelOffsets);
        }

        // 3. Parse VTX (v7) triangle indices at LOD 0
        var mesh = new SourceWeaponMesh { Name = name, AttachmentBoneName = attachBoneName };
        Vector3 minB = new(float.PositiveInfinity);
        Vector3 maxB = new(float.NegativeInfinity);

        int vtxBpCount = ReadInt32(vtx, 28);
        int vtxBpOffset = ReadInt32(vtx, 32);

        for (int bp = 0; bp < vtxBpCount; bp++)
        {
            int vbo = vtxBpOffset + bp * 8;
            if (vbo + 8 > vtx.Length) break;
            int numModels = ReadInt32(vtx, vbo);
            int modelOff = ReadInt32(vtx, vbo + 4);
            if (numModels <= 0) continue;

            // Default model 0
            int vmo = vbo + modelOff;
            if (vmo + 8 > vtx.Length) continue;
            int numLods = ReadInt32(vtx, vmo);
            int lodOff = ReadInt32(vtx, vmo + 4);
            if (numLods <= 0) continue;

            // LOD 0
            int vlo = vmo + lodOff;
            if (vlo + 12 > vtx.Length) continue;
            int numMeshes = ReadInt32(vtx, vlo);
            int meshOff = ReadInt32(vtx, vlo + 4);

            for (int m = 0; m < numMeshes; m++)
            {
                int vmeo = vlo + meshOff + m * 9;
                if (vmeo + 9 > vtx.Length) break;
                int numStripGroups = ReadInt32(vtx, vmeo);
                int sgOff = ReadInt32(vtx, vmeo + 4);

                int meshBaseVert = (bp < mdlMeshVertOffsets.Count && m < mdlMeshVertOffsets[bp].Count)
                    ? mdlMeshVertOffsets[bp][m]
                    : 0;

                for (int sg = 0; sg < numStripGroups; sg++)
                {
                    // VTX v7 StripGroupHeader_t = 25 bytes (or 33 bytes in v49 with topology; detect stride safely)
                    int sgo = vmeo + sgOff + sg * 25;
                    if (sgo + 25 > vtx.Length) break;

                    int numVerts = ReadInt32(vtx, sgo);
                    int vertOff = ReadInt32(vtx, sgo + 4);
                    int numIndices = ReadInt32(vtx, sgo + 8);
                    int idxOff = ReadInt32(vtx, sgo + 12);

                    int vertsStart = sgo + vertOff;
                    int indicesStart = sgo + idxOff;
                    if (numVerts <= 0 || numIndices < 3 ||
                        vertsStart < 0 || vertsStart + numVerts * 9 > vtx.Length ||
                        indicesStart < 0 || indicesStart + numIndices * 2 > vtx.Length)
                        continue;

                    for (int idx = 0; idx + 2 < numIndices; idx += 3)
                    {
                        ushort i0 = ReadUInt16(vtx, indicesStart + idx * 2);
                        ushort i1 = ReadUInt16(vtx, indicesStart + (idx + 1) * 2);
                        ushort i2 = ReadUInt16(vtx, indicesStart + (idx + 2) * 2);
                        if (i0 >= numVerts || i1 >= numVerts || i2 >= numVerts) continue;

                        int v0 = meshBaseVert + ReadUInt16(vtx, vertsStart + i0 * 9 + 4);
                        int v1 = meshBaseVert + ReadUInt16(vtx, vertsStart + i1 * 9 + 4);
                        int v2 = meshBaseVert + ReadUInt16(vtx, vertsStart + i2 * 9 + 4);
                        if ((uint)v0 >= (uint)rawVerts.Length ||
                            (uint)v1 >= (uint)rawVerts.Length ||
                            (uint)v2 >= (uint)rawVerts.Length)
                            continue;

                        // Source .dx90.vtx stores Direct3D9 clockwise (CW) front-face winding;
                        // flip (v0, v1, v2) -> (v0, v2, v1) to match Manikin's CCW front-face convention.
                        AddTriVertex(mesh, rawVerts[v0], ref minB, ref maxB);
                        AddTriVertex(mesh, rawVerts[v2], ref minB, ref maxB);
                        AddTriVertex(mesh, rawVerts[v1], ref minB, ref maxB);
                    }
                }
            }
        }

        mesh.BoundsMin = float.IsInfinity(minB.X) ? Vector3.Zero : minB;
        mesh.BoundsMax = float.IsInfinity(maxB.X) ? Vector3.Zero : maxB;
        return mesh;
    }

    private static void AddTriVertex(SourceWeaponMesh mesh, SourceWeaponVertex v, ref Vector3 minB, ref Vector3 maxB)
    {
        mesh.TriangleVertices.Add(v);
        minB = Vector3.Min(minB, v.Position);
        maxB = Vector3.Max(maxB, v.Position);
    }

    private static SourceWeaponVertex ReadVvdVertex(byte[] vvd, int offset)
    {
        if (offset < 0 || offset + 48 > vvd.Length)
            return new SourceWeaponVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero);

        // mstudiovertex_t: 16B mstudioboneweight_t, 12B vecPosition, 12B vecNormal, 8B vecTexCoord
        var pos = new Vector3(
            ReadSingle(vvd, offset + 16),
            ReadSingle(vvd, offset + 20),
            ReadSingle(vvd, offset + 24));
        var nrm = new Vector3(
            ReadSingle(vvd, offset + 28),
            ReadSingle(vvd, offset + 32),
            ReadSingle(vvd, offset + 36));
        var uv = new Vector2(
            ReadSingle(vvd, offset + 40),
            ReadSingle(vvd, offset + 44));
        return new SourceWeaponVertex(pos, nrm.LengthSquared() > 1e-8f ? Vector3.Normalize(nrm) : Vector3.UnitZ, uv);
    }

    private static (string BoneName, Matrix4x4 InvBindWorld) ResolveWeaponAttachmentInverseBind(byte[] mdl)
    {
        if (mdl.Length < 164)
            return ("ValveBiped.weapon_bone", Matrix4x4.Identity);

        int boneCount = ReadInt32(mdl, 156);
        int boneOffset = ReadInt32(mdl, 160);
        if (boneCount <= 0 || boneOffset <= 0 || boneOffset + 216 > mdl.Length)
            return ("ValveBiped.weapon_bone", Matrix4x4.Identity);

        int count = Math.Min(boneCount, 128);
        var names = new string[count];
        var worldMats = new Matrix4x4[count];

        for (int i = 0; i < count; i++)
        {
            int bo = boneOffset + i * 216;
            if (bo + 216 > mdl.Length) break;

            int szNameIdx = ReadInt32(mdl, bo);
            int parent = ReadInt32(mdl, bo + 4);
            names[i] = ReadNullTerminatedAscii(mdl, bo + szNameIdx, 128);

            var pos = new Vector3(ReadSingle(mdl, bo + 32), ReadSingle(mdl, bo + 36), ReadSingle(mdl, bo + 40));
            var quat = new Quaternion(
                ReadSingle(mdl, bo + 44),
                ReadSingle(mdl, bo + 48),
                ReadSingle(mdl, bo + 52),
                ReadSingle(mdl, bo + 56));
            if (quat.LengthSquared() > 1e-8f) quat = Quaternion.Normalize(quat);
            else quat = Quaternion.Identity;

            var local = Matrix4x4.CreateFromQuaternion(quat);
            local.M41 = pos.X;
            local.M42 = pos.Y;
            local.M43 = pos.Z;
            local.M44 = 1.0f;

            worldMats[i] = (parent >= 0 && parent < i) ? local * worldMats[parent] : local;
        }

        // Priority: ValveBiped.weapon_bone -> ValveBiped.L_weapon_bone -> ValveBiped.Bip01_R_Hand -> bone 0
        int chosen = -1;
        string[] preferred = ["ValveBiped.weapon_bone", "ValveBiped.L_weapon_bone", "ValveBiped.Bip01_R_Hand"];
        foreach (string pref in preferred)
        {
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(names[i], pref, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = i;
                    break;
                }
            }
            if (chosen >= 0) break;
        }

        if (chosen < 0) chosen = 0;

        string chosenName = string.IsNullOrWhiteSpace(names[chosen]) ? "ValveBiped.weapon_bone" : names[chosen];
        return Matrix4x4.Invert(worldMats[chosen], out var invBind)
            ? (chosenName, invBind)
            : (chosenName, Matrix4x4.Identity);
    }

    private static string ReadNullTerminatedAscii(byte[] buf, int offset, int maxLen)
    {
        if (offset < 0 || offset >= buf.Length) return string.Empty;
        int end = Math.Min(buf.Length, offset + maxLen);
        int len = 0;
        while (offset + len < end && buf[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(buf, offset, len);
    }

    private static int ReadInt32(byte[] buf, int offset) => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
    private static ushort ReadUInt16(byte[] buf, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2));
    private static float ReadSingle(byte[] buf, int offset) => BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(offset, 4));
}
