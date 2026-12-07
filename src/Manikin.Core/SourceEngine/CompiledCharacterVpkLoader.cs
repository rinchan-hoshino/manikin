using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Manikin.Core.Compiler;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Manikin.Core.Templates;

namespace Manikin.Core.SourceEngine;

public sealed record CompiledSurvivorEntry(
    string MdlRelativePath,
    SurvivorKind? SurvivorKind,
    string DisplayName);

/// <summary>
/// Loads compiled Source Engine L4D2 survivor character packages (.vpk or loose directory)
/// directly from .mdl + .vvd + .dx90.vtx + .vmt + .vtf + optional $proportiontrick companion .mdl
/// into an <see cref="AvatarPreviewData"/> with 3-weight LBS skinning, procedural bones
/// (QuatInterp/AxisInterp/JiggleBone), VTF-decoded RGBA textures, and embedded MDL facial flexes.
/// </summary>
public static class CompiledCharacterVpkLoader
{
    private readonly struct VvdSkinnedVertex
    {
        public readonly Vector3 Position;
        public readonly Vector3 Normal;
        public readonly Vector2 Uv;
        public readonly byte Bone0;
        public readonly byte Bone1;
        public readonly byte Bone2;
        public readonly byte NumBones;
        public readonly float Weight0;
        public readonly float Weight1;
        public readonly float Weight2;

        public VvdSkinnedVertex(
            Vector3 pos, Vector3 nrm, Vector2 uv,
            byte b0, byte b1, byte b2, byte numBones,
            float w0, float w1, float w2)
        {
            Position = pos;
            Normal = nrm;
            Uv = uv;
            Bone0 = b0;
            Bone1 = b1;
            Bone2 = b2;
            NumBones = numBones;
            Weight0 = w0;
            Weight1 = w1;
            Weight2 = w2;
        }
    }

    private sealed class MdlMeshDesc
    {
        public int MaterialIndex;
        public int NumVertices;
        public int BaseVertexOffset;
        public List<MdlFlexBlock> FlexBlocks = [];
    }

    private sealed class MdlFlexBlock
    {
        public int FlexDescIndex;
        public string FlexName = string.Empty;
        public (ushort LocalVertexIndex, Vector3 PosDelta, Vector3 NormalDelta)[] VertAnims = [];
    }

    private sealed class MdlModelDesc
    {
        public string Name = string.Empty;
        public List<MdlMeshDesc> Meshes = [];
    }

    private sealed class MdlBodyPartDesc
    {
        public string Name = string.Empty;
        public List<MdlModelDesc> Models = [];
    }

    public static IReadOnlyList<CompiledSurvivorEntry> ListSurvivorsInVpk(string vpkPath)
    {
        if (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
            return [];

        var entries = SourceVpkReader.ListEntries(vpkPath);
        var result = new List<CompiledSurvivorEntry>();
        foreach (string entry in entries)
        {
            if (!IsSurvivorCharacterMdl(entry))
                continue;

            var kind = InferSurvivorKindFromPath(entry);
            string display = kind.HasValue
                ? $"{SurvivorTemplateCatalog.Get(kind.Value).DisplayName} ({Path.GetFileName(entry)})"
                : Path.GetFileName(entry);
            result.Add(new CompiledSurvivorEntry(entry, kind, display));
        }

        return result;
    }

    public static AvatarPreviewData LoadFromVpk(
        string vpkPath,
        string? mdlRelativePath = null,
        string? externalMaterialsVpkPath = null)
    {
        if (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
            throw new FileNotFoundException($"Compiled VPK not found: '{vpkPath}'.", vpkPath);

        var survivors = ListSurvivorsInVpk(vpkPath);
        string targetMdl;
        if (!string.IsNullOrWhiteSpace(mdlRelativePath))
        {
            targetMdl = mdlRelativePath.Replace('\\', '/').TrimStart('/');
        }
        else if (survivors.Count > 0)
        {
            targetMdl = survivors[0].MdlRelativePath;
        }
        else
        {
            // Fallback: pick first non-prop, non-v_arms .mdl inside models/
            var allEntries = SourceVpkReader.ListEntries(vpkPath);
            targetMdl = allEntries.FirstOrDefault(e =>
                e.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) &&
                !e.Contains("manikin_prop_", StringComparison.OrdinalIgnoreCase) &&
                !e.Contains("v_arms", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"No character .mdl found inside VPK '{vpkPath}'.");
        }

        var vpkSearchList = new List<string> { vpkPath };
        if (!string.IsNullOrWhiteSpace(externalMaterialsVpkPath) && File.Exists(externalMaterialsVpkPath))
        {
            vpkSearchList.Add(externalMaterialsVpkPath);
        }
        else
        {
            // Support paired *_materials.vpk sitting beside a model VPK if present
            string? dir = Path.GetDirectoryName(vpkPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                foreach (string sibling in Directory.EnumerateFiles(dir, "*materials*.vpk"))
                {
                    if (!string.Equals(sibling, vpkPath, StringComparison.OrdinalIgnoreCase))
                        vpkSearchList.Add(sibling);
                }
            }
        }

        byte[]? ResolveFromVpks(string relPath)
        {
            string norm = relPath.Replace('\\', '/').TrimStart('/');
            foreach (string vp in vpkSearchList)
            {
                if (SourceVpkReader.TryReadFromVpk(vp, norm, out byte[] bytes))
                    return bytes;
            }
            return null;
        }

        if (ResolveFromVpks(targetMdl) is null &&
            !targetMdl.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
            ResolveFromVpks("models/" + targetMdl) is not null)
        {
            targetMdl = "models/" + targetMdl;
        }

        string stem = targetMdl[..^4];
        byte[] mdlBytes = ResolveFromVpks(targetMdl)
            ?? throw new FileNotFoundException($"MDL '{targetMdl}' not found inside '{vpkPath}'.");
        byte[] vvdBytes = ResolveFromVpks(stem + ".vvd")
            ?? throw new FileNotFoundException($"VVD '{stem}.vvd' not found inside '{vpkPath}'.");
        byte[] vtxBytes = ResolveFromVpks(stem + ".dx90.vtx")
            ?? ResolveFromVpks(stem + ".dx80.vtx")
            ?? ResolveFromVpks(stem + ".sw.vtx")
            ?? throw new FileNotFoundException($"VTX '{stem}.dx90.vtx' not found inside '{vpkPath}'.");

        var allVpkEntries = SourceVpkReader.ListEntries(vpkPath);
        var kind = InferSurvivorKindFromPath(targetMdl);
        string avatarName = Path.GetFileNameWithoutExtension(vpkPath);

        return ParseCompiledCharacter(
            avatarName,
            mdlBytes,
            vvdBytes,
            vtxBytes,
            ResolveFromVpks,
            kind,
            vpkPath,
            targetMdl,
            allVpkEntries);
    }

    public static AvatarPreviewData LoadFromDirectory(string rootDir, string? mdlRelativePath = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            throw new DirectoryNotFoundException($"Compiled character directory not found: '{rootDir}'.");

        var allRelFiles = Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(rootDir, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string targetMdl;
        if (!string.IsNullOrWhiteSpace(mdlRelativePath))
        {
            targetMdl = mdlRelativePath.Replace('\\', '/').TrimStart('/');
        }
        else
        {
            targetMdl = allRelFiles.FirstOrDefault(IsSurvivorCharacterMdl)
                ?? allRelFiles.FirstOrDefault(e =>
                    e.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) &&
                    !e.Contains("manikin_prop_", StringComparison.OrdinalIgnoreCase) &&
                    !e.Contains("v_arms", StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException($"No character .mdl found under '{rootDir}'.");
        }

        byte[]? ResolveFromDir(string relPath)
        {
            string norm = relPath.Replace('\\', '/').TrimStart('/');
            string full = Path.Combine(rootDir, norm.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                return File.ReadAllBytes(full);

            // Case-insensitive lookup for macOS/Linux
            string? match = allRelFiles.FirstOrDefault(f => f.Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                string matchFull = Path.Combine(rootDir, match.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(matchFull))
                    return File.ReadAllBytes(matchFull);
            }
            return null;
        }

        if (ResolveFromDir(targetMdl) is null &&
            !targetMdl.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
            ResolveFromDir("models/" + targetMdl) is not null)
        {
            targetMdl = "models/" + targetMdl;
        }

        string stem = targetMdl[..^4];
        byte[] mdlBytes = ResolveFromDir(targetMdl)
            ?? throw new FileNotFoundException($"MDL '{targetMdl}' not found under '{rootDir}'.");
        byte[] vvdBytes = ResolveFromDir(stem + ".vvd")
            ?? throw new FileNotFoundException($"VVD '{stem}.vvd' not found under '{rootDir}'.");
        byte[] vtxBytes = ResolveFromDir(stem + ".dx90.vtx")
            ?? ResolveFromDir(stem + ".dx80.vtx")
            ?? ResolveFromDir(stem + ".sw.vtx")
            ?? throw new FileNotFoundException($"VTX '{stem}.dx90.vtx' not found under '{rootDir}'.");

        var kind = InferSurvivorKindFromPath(targetMdl);
        return ParseCompiledCharacter(
            Path.GetFileNameWithoutExtension(targetMdl),
            mdlBytes,
            vvdBytes,
            vtxBytes,
            ResolveFromDir,
            kind,
            vpkPath: null,
            mdlRelativePath: targetMdl,
            knownArchivePaths: allRelFiles);
    }

    public static AvatarPreviewData ParseCompiledCharacter(
        string displayName,
        byte[] mdlBytes,
        byte[] vvdBytes,
        byte[] vtxBytes,
        Func<string, byte[]?> assetResolver,
        SurvivorKind? survivorKind = null,
        string? vpkPath = null,
        string? mdlRelativePath = null,
        IReadOnlyList<string>? knownArchivePaths = null)
    {
        var mdl = SourceMdlArchive.Parse(mdlBytes);
        var resolvedSurvivorKind = survivorKind
            ?? InferSurvivorKindFromPath(mdlRelativePath ?? mdl.Name)
            ?? SurvivorKind.Zoey;
        var survivorInfo = SurvivorTemplateCatalog.Get(resolvedSurvivorKind);

        // 1. Parse VVD LOD0 vertices (full 16B mstudioboneweight_t + pos + normal + uv)
        var vvdVerts = ParseVvdLod0Vertices(vvdBytes);

        // 2. Parse MDL skin family 0 table, bodyparts -> models -> meshes + flexes
        short[] skinRefTable = ParseSkinRefTable(mdlBytes, mdl.TextureNames.Count);
        var bodyParts = ParseMdlBodyParts(mdlBytes, mdl.FlexDescriptions);

        // 3. Resolve materials (.vmt + .vtf -> DecodedRgbaBytes)
        var warnings = new List<string>();
        var previewMaterials = new List<PreviewMaterial>(mdl.TextureNames.Count);
        var avatarMaterials = new List<AvatarMaterial>(mdl.TextureNames.Count);
        for (int t = 0; t < mdl.TextureNames.Count; t++)
        {
            var (pm, am, warn) = ResolveMaterial(t, mdl.TextureNames[t], mdl.CdTextures, assetResolver);
            previewMaterials.Add(pm);
            avatarMaterials.Add(am);
            if (!string.IsNullOrWhiteSpace(warn))
                warnings.Add(warn);
        }

        // 4. Parse VTX LOD0 strips and build RetargetedMeshParts + PreviewMeshParts
        var retargetedParts = new List<RetargetedMeshPart>();
        var previewParts = new List<PreviewMeshPart>();
        var boundsMin = new Vector3(float.PositiveInfinity);
        var boundsMax = new Vector3(float.NegativeInfinity);
        int totalTriangles = 0;

        ParseVtxGeometry(
            vtxBytes,
            bodyParts,
            vvdVerts,
            skinRefTable,
            retargetedParts,
            previewParts,
            ref boundsMin,
            ref boundsMax,
            ref totalTriangles);

        if (float.IsInfinity(boundsMin.X))
        {
            boundsMin = Vector3.Zero;
            boundsMax = new Vector3(16f, 16f, 64f);
        }

        // 5. Build SmdBone skeleton from MDL bones (with exact local/world matrices and JiggleBone specs)
        var propSkeleton = BuildSmdBonesFromMdl(mdl.Bones);
        var refSkeleton = SurvivorTemplateCatalog.LoadReferenceSkeleton(resolvedSurvivorKind);

        // 6. Resolve optional $proportiontrick companion MDL (manikin_prop_shim_* -> manikin_prop_*)
        var proportionDeltas = TryResolveProportionPredeltas(mdl, assetResolver, knownArchivePaths, warnings);

        // 7. Resolve compiled 1P first-person arms (models/weapons/arms/v_arms_*.mdl or models/v_models/arms/v_arms_*.mdl)
        var (viewmodelArmsMesh, viewmodelArmsPreviewPart, viewmodelSkeleton) = TryLoadCompiledViewmodelArms(
            survivorInfo,
            assetResolver,
            knownArchivePaths,
            previewMaterials,
            avatarMaterials,
            warnings);

        var retargetedModel = new RetargetedModel(viewmodelArmsMesh)
        {
            Survivor = survivorInfo,
            OriginalBoneCount = mdl.Bones.Count,
            CollapsedBoneCount = mdl.Bones.Count
        };
        retargetedModel.ReferenceSkeleton.AddRange(refSkeleton);
        retargetedModel.ProportionSkeleton.AddRange(propSkeleton);
        if (viewmodelSkeleton is { Count: > 0 })
            retargetedModel.ViewmodelSkeleton.AddRange(viewmodelSkeleton);
        retargetedModel.MeshParts.AddRange(retargetedParts);
        retargetedModel.Materials.AddRange(avatarMaterials);
        retargetedModel.ProceduralBones.AddRange(mdl.Bones);
        foreach (var kv in proportionDeltas)
            retargetedModel.CompiledProportionDeltas[kv.Key] = kv.Value;
        retargetedModel.Warnings.AddRange(warnings);

        var preview = new AvatarPreviewData
        {
            AvatarName = displayName,
            TargetSurvivor = resolvedSurvivorKind,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
            OriginalBoneCount = mdl.Bones.Count,
            FinalBoneCount = mdl.Bones.Count,
            TotalTriangles = totalTriangles,
            UseLinearBlendSkinning = true,
            IsCompiledMdlPreview = true,
            CompiledVpkPath = vpkPath,
            CompiledMdlRelativePath = mdlRelativePath ?? mdl.Name,
            CompiledMdlBones = mdl.Bones,
            ProportionPredeltaMap = proportionDeltas.Count > 0 ? proportionDeltas : null,
            RetargetedModel = retargetedModel,
            ViewmodelArmsPart = viewmodelArmsPreviewPart
        };
        preview.Parts.AddRange(previewParts);
        preview.Materials.AddRange(previewMaterials);
        preview.Warnings.AddRange(warnings);

        var refNames = new HashSet<string>(refSkeleton.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var b in propSkeleton)
        {
            preview.Bones.Add(new PreviewBone
            {
                Id = b.Id,
                ParentId = b.ParentId,
                Name = b.Name,
                WorldPosition = b.WorldPosition,
                IsJiggleBone = b.IsJiggleBone,
                IsCoreValveBone = refNames.Contains(b.Name)
            });
        }
        foreach (var rb in refSkeleton)
        {
            preview.ReferenceBones.Add(new PreviewBone
            {
                Id = rb.Id,
                ParentId = rb.ParentId,
                Name = rb.Name,
                WorldPosition = rb.WorldPosition,
                IsJiggleBone = false,
                IsCoreValveBone = true
            });
        }

        return preview;
    }

    private static VvdSkinnedVertex[] ParseVvdLod0Vertices(byte[] vvd)
    {
        if (vvd.Length < 64 || Encoding.ASCII.GetString(vvd, 0, 4) != "IDSV")
            throw new InvalidDataException("Invalid VVD header (expected IDSV).");

        int lod0VertCount = ReadInt32(vvd, 16);
        int numFixups = ReadInt32(vvd, 48);
        int fixupStart = ReadInt32(vvd, 52);
        int vertDataStart = ReadInt32(vvd, 56);

        if (lod0VertCount < 0)
            throw new InvalidDataException($"Negative VVD LOD0 vertex count: {lod0VertCount}.");

        var verts = new VvdSkinnedVertex[lod0VertCount];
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
                for (int k = 0; k < count && dst < verts.Length; k++)
                {
                    verts[dst++] = ReadVvdVertex(vvd, vertDataStart + (srcId + k) * 48);
                }
            }
        }
        else
        {
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i] = ReadVvdVertex(vvd, vertDataStart + i * 48);
            }
        }

        return verts;
    }

    private static VvdSkinnedVertex ReadVvdVertex(byte[] vvd, int offset)
    {
        if (offset < 0 || offset + 48 > vvd.Length)
            return new VvdSkinnedVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, 0, 0, 0, 1, 1f, 0f, 0f);

        // mstudioboneweight_t (16 bytes): float weight[3], byte bone[3], byte numbones
        float w0 = ReadSingle(vvd, offset);
        float w1 = ReadSingle(vvd, offset + 4);
        float w2 = ReadSingle(vvd, offset + 8);
        byte b0 = vvd[offset + 12];
        byte b1 = vvd[offset + 13];
        byte b2 = vvd[offset + 14];
        byte numBones = Math.Clamp(vvd[offset + 15], (byte)1, (byte)3);

        // mstudiovertex_t remaining 32 bytes: vecPosition (12), vecNormal (12), vecTexCoord (8)
        var pos = new Vector3(
            ReadSingle(vvd, offset + 16),
            ReadSingle(vvd, offset + 20),
            ReadSingle(vvd, offset + 24));
        var nrm = new Vector3(
            ReadSingle(vvd, offset + 28),
            ReadSingle(vvd, offset + 32),
            ReadSingle(vvd, offset + 36));
        if (nrm.LengthSquared() > 1e-8f)
            nrm = Vector3.Normalize(nrm);
        else
            nrm = Vector3.UnitZ;

        // VVD stores DirectX V-down; convert to OpenGL V-up to match PreviewVertex/Viewport3DRenderer convention
        float u = ReadSingle(vvd, offset + 40);
        float v = 1.0f - ReadSingle(vvd, offset + 44);
        return new VvdSkinnedVertex(pos, nrm, new Vector2(u, v), b0, b1, b2, numBones, w0, w1, w2);
    }

    private static short[] ParseSkinRefTable(byte[] mdl, int textureCount)
    {
        int numSkinRef = ReadInt32(mdl, 220);
        int skinIndex = ReadInt32(mdl, 228);
        if (numSkinRef > 0 && skinIndex > 0 && skinIndex + numSkinRef * 2 <= mdl.Length)
        {
            var table = new short[numSkinRef];
            for (int i = 0; i < numSkinRef; i++)
                table[i] = ReadInt16(mdl, skinIndex + i * 2);
            return table;
        }

        var identity = new short[textureCount];
        for (int i = 0; i < textureCount; i++)
            identity[i] = (short)i;
        return identity;
    }

    private static List<MdlBodyPartDesc> ParseMdlBodyParts(byte[] mdl, IReadOnlyList<string> flexDescs)
    {
        var result = new List<MdlBodyPartDesc>();
        int bpCount = ReadInt32(mdl, 232);
        int bpOffset = ReadInt32(mdl, 236);
        if (bpCount <= 0 || bpOffset <= 0) return result;

        for (int bp = 0; bp < bpCount; bp++)
        {
            int bpo = bpOffset + bp * 16;
            if (bpo + 16 > mdl.Length) break;

            int szNameIdx = ReadInt32(mdl, bpo);
            int numModels = ReadInt32(mdl, bpo + 4);
            int modelIdx = ReadInt32(mdl, bpo + 12);
            string bpName = szNameIdx > 0 && bpo + szNameIdx < mdl.Length
                ? ReadNullTerminatedUtf8(mdl, bpo + szNameIdx, 128)
                : $"bodypart_{bp}";

            var bpDesc = new MdlBodyPartDesc { Name = bpName };
            for (int mIdx = 0; mIdx < numModels; mIdx++)
            {
                int mo = bpo + modelIdx + mIdx * 148;
                if (mo + 148 > mdl.Length) break;

                string modelName = ReadNullTerminatedUtf8(mdl, mo, 64);
                int numMeshes = ReadInt32(mdl, mo + 72);
                int meshIdx = ReadInt32(mdl, mo + 76);
                int modelVertBase = ReadInt32(mdl, mo + 84) / 48;

                var modelDesc = new MdlModelDesc { Name = string.IsNullOrWhiteSpace(modelName) ? bpName : modelName };
                for (int m = 0; m < numMeshes; m++)
                {
                    int meo = mo + meshIdx + m * 116;
                    if (meo + 32 > mdl.Length) break;

                    int material = ReadInt32(mdl, meo);
                    int numVertices = ReadInt32(mdl, meo + 8);
                    int vertexOffset = ReadInt32(mdl, meo + 12);
                    int numFlexes = ReadInt32(mdl, meo + 16);
                    int flexIndex = ReadInt32(mdl, meo + 20);

                    var meshDesc = new MdlMeshDesc
                    {
                        MaterialIndex = material,
                        NumVertices = numVertices,
                        BaseVertexOffset = modelVertBase + vertexOffset
                    };

                    if (numFlexes > 0 && flexIndex != 0)
                    {
                        for (int f = 0; f < numFlexes; f++)
                        {
                            int fo = meo + flexIndex + f * 60;
                            if (fo + 36 > mdl.Length) break;
                            int flexDescId = ReadInt32(mdl, fo);
                            int numFlexVerts = ReadInt32(mdl, fo + 20);
                            int vertIndex = ReadInt32(mdl, fo + 24);
                            byte vertAnimType = mdl[fo + 32];
                            int stride = vertAnimType == 1 ? 18 : 16; // STUDIO_VERT_ANIM_WRINKLE vs NORMAL
                            int vaStart = fo + vertIndex;
                            if (numFlexVerts <= 0 || vaStart < 0 || vaStart + numFlexVerts * stride > mdl.Length)
                                continue;

                            var anims = new (ushort, Vector3, Vector3)[numFlexVerts];
                            for (int k = 0; k < numFlexVerts; k++)
                            {
                                int vao = vaStart + k * stride;
                                ushort localIdx = ReadUInt16(mdl, vao);
                                var dp = new Vector3(
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 4)),
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 6)),
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 8)));
                                var dn = new Vector3(
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 10)),
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 12)),
                                    (float)BitConverter.UInt16BitsToHalf(ReadUInt16(mdl, vao + 14)));
                                anims[k] = (localIdx, dp, dn);
                            }

                            string fName = (uint)flexDescId < (uint)flexDescs.Count
                                ? flexDescs[flexDescId]
                                : $"flex_{flexDescId}";
                            meshDesc.FlexBlocks.Add(new MdlFlexBlock
                            {
                                FlexDescIndex = flexDescId,
                                FlexName = fName,
                                VertAnims = anims
                            });
                        }
                    }

                    modelDesc.Meshes.Add(meshDesc);
                }

                bpDesc.Models.Add(modelDesc);
            }

            result.Add(bpDesc);
        }

        return result;
    }

    private static void ParseVtxGeometry(
        byte[] vtx,
        List<MdlBodyPartDesc> mdlBodyParts,
        VvdSkinnedVertex[] vvdVerts,
        short[] skinRefTable,
        List<RetargetedMeshPart> retargetedParts,
        List<PreviewMeshPart> previewParts,
        ref Vector3 boundsMin,
        ref Vector3 boundsMax,
        ref int totalTriangles)
    {
        if (vtx.Length < 36)
            throw new InvalidDataException("VTX file too small.");

        int vtxBpCount = ReadInt32(vtx, 28);
        int vtxBpOffset = ReadInt32(vtx, 32);
        var usedPartNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int bp = 0; bp < vtxBpCount; bp++)
        {
            int vbo = vtxBpOffset + bp * 8;
            if (vbo + 8 > vtx.Length) break;
            int numModels = ReadInt32(vtx, vbo);
            int modelOff = ReadInt32(vtx, vbo + 4);
            if (numModels <= 0) continue;

            var mdlBp = bp < mdlBodyParts.Count ? mdlBodyParts[bp] : null;
            string bpName = mdlBp is not null && !string.IsNullOrWhiteSpace(mdlBp.Name)
                ? mdlBp.Name
                : $"bodypart_{bp}";
            bool isToggleBodygroup = numModels > 1;

            // Default body = 0: ONLY SubModelIndex == 0 is active/visible; alternate submodels (mIdx > 0)
            // start Hidden so they never render simultaneously over submodel 0 (matching L4D2 in-game default).
            for (int mIdx = 0; mIdx < numModels; mIdx++)
            {
                int vmo = vbo + modelOff + mIdx * 8;
                if (vmo + 8 > vtx.Length) break;
                int numLods = ReadInt32(vtx, vmo);
                int lodOff = ReadInt32(vtx, vmo + 4);
                if (numLods <= 0) continue;

                // LOD 0
                int vlo = vmo + lodOff;
                if (vlo + 12 > vtx.Length) continue;
                int numMeshes = ReadInt32(vtx, vlo);
                int meshOff = ReadInt32(vtx, vlo + 4);
                if (numMeshes <= 0) continue;

                var mdlModel = mdlBp is not null && mIdx < mdlBp.Models.Count ? mdlBp.Models[mIdx] : null;
                string subModelName = mdlModel is not null && !string.IsNullOrWhiteSpace(mdlModel.Name)
                    ? Path.GetFileNameWithoutExtension(mdlModel.Name)
                    : (isToggleBodygroup ? $"{bpName}_opt{mIdx}" : bpName);
                string partName = subModelName;
                if (!usedPartNames.Add(partName))
                {
                    partName = $"{subModelName}_bp{bp}_{mIdx}";
                    usedPartNames.Add(partName);
                }

                var part = new RetargetedMeshPart
                {
                    Name = partName,
                    ExportMode = mIdx == 0 ? PartExportMode.AlwaysVisible : PartExportMode.Hidden,
                    BodygroupGroup = isToggleBodygroup ? bpName : null,
                    BodygroupOptionIndex = mIdx,
                    BodyPartIndex = bp,
                    BodyPartName = bpName,
                    SubModelIndex = mIdx,
                    SubModelName = subModelName,
                    DefaultActive = mIdx == 0
                };

                // Track mapping from (meshIndex, meshLocalVertId) -> list of flat triangle vertex indices in this part
                var meshLocalToPartVerts = new Dictionary<(int MeshIdx, int LocalVertIdx), List<int>>();

                for (int m = 0; m < numMeshes; m++)
                {
                    int vmeo = vlo + meshOff + m * 9;
                    if (vmeo + 9 > vtx.Length) break;
                    int numStripGroups = ReadInt32(vtx, vmeo);
                    int sgOff = ReadInt32(vtx, vmeo + 4);
                    if (numStripGroups <= 0) continue;

                    var mdlMesh = mdlModel is not null && m < mdlModel.Meshes.Count ? mdlModel.Meshes[m] : null;
                    int meshBaseVert = mdlMesh?.BaseVertexOffset ?? 0;
                    int rawMat = mdlMesh?.MaterialIndex ?? 0;
                    int matIdx = (uint)rawMat < (uint)skinRefTable.Length ? skinRefTable[rawMat] : rawMat;

                    int sgStride = DetectStripGroupStride(vtx, vmeo, sgOff, numStripGroups);
                    int subMeshStart = part.Vertices.Count;

                    for (int sg = 0; sg < numStripGroups; sg++)
                    {
                        int sgo = vmeo + sgOff + sg * sgStride;
                        if (sgo + 25 > vtx.Length) break;

                        int numVerts = ReadInt32(vtx, sgo);
                        int vertOff = ReadInt32(vtx, sgo + 4);
                        int numIndices = ReadInt32(vtx, sgo + 8);
                        int idxOff = ReadInt32(vtx, sgo + 12);
                        int numStrips = ReadInt32(vtx, sgo + 16);
                        int stripOff = ReadInt32(vtx, sgo + 20);

                        int vertsStart = sgo + vertOff;
                        int indicesStart = sgo + idxOff;
                        if (numVerts <= 0 || numIndices < 3 ||
                            vertsStart < 0 || vertsStart + numVerts * 9 > vtx.Length ||
                            indicesStart < 0 || indicesStart + numIndices * 2 > vtx.Length)
                            continue;

                        bool hasFlexes = mdlMesh is { FlexBlocks.Count: > 0 };

                        void EmitTriangle(ushort i0, ushort i1, ushort i2)
                        {
                            if (i0 >= numVerts || i1 >= numVerts || i2 >= numVerts) return;
                            ushort orig0 = ReadUInt16(vtx, vertsStart + i0 * 9 + 4);
                            ushort orig1 = ReadUInt16(vtx, vertsStart + i1 * 9 + 4);
                            ushort orig2 = ReadUInt16(vtx, vertsStart + i2 * 9 + 4);

                            int v0 = meshBaseVert + orig0;
                            int v1 = meshBaseVert + orig1;
                            int v2 = meshBaseVert + orig2;
                            if ((uint)v0 >= (uint)vvdVerts.Length ||
                                (uint)v1 >= (uint)vvdVerts.Length ||
                                (uint)v2 >= (uint)vvdVerts.Length)
                                return;

                            int p0 = part.Vertices.Count;
                            // Valve Source .dx90.vtx stores Direct3D9 clockwise (CW) front-face winding,
                            // whereas Manikin's RH D3D11 renderer uses FrontCounterClockwise = true (CCW).
                            // Flip (v0, v1, v2) -> (v0, v2, v1) so all front faces wind CCW with outward normals,
                            // and keep flex vertex-index mapping synchronized with the swapped vertex order.
                            part.Vertices.Add(ToRetargetedVertex(vvdVerts[v0]));
                            part.Vertices.Add(ToRetargetedVertex(vvdVerts[v2]));
                            part.Vertices.Add(ToRetargetedVertex(vvdVerts[v1]));

                            if (hasFlexes)
                            {
                                AddVertMap(meshLocalToPartVerts, (m, orig0), p0);
                                AddVertMap(meshLocalToPartVerts, (m, orig2), p0 + 1);
                                AddVertMap(meshLocalToPartVerts, (m, orig1), p0 + 2);
                            }
                        }

                        bool parsedStrips = false;
                        if (numStrips > 0 && stripOff > 0)
                        {
                            int stripStride = sgStride == 33 ? 35 : 27;
                            int firstStrip = sgo + stripOff;
                            if (firstStrip >= 0 && firstStrip + numStrips * stripStride <= vtx.Length)
                            {
                                bool allValid = true;
                                for (int st = 0; st < numStrips; st++)
                                {
                                    int sto = firstStrip + st * stripStride;
                                    int sNumIdx = ReadInt32(vtx, sto);
                                    int sIdxOff = ReadInt32(vtx, sto + 4);
                                    if (sNumIdx < 3 || sIdxOff < 0 || sIdxOff + sNumIdx > numIndices)
                                    {
                                        allValid = false;
                                        break;
                                    }
                                }

                                if (allValid)
                                {
                                    parsedStrips = true;
                                    for (int st = 0; st < numStrips; st++)
                                    {
                                        int sto = firstStrip + st * stripStride;
                                        int sNumIdx = ReadInt32(vtx, sto);
                                        int sIdxOff = ReadInt32(vtx, sto + 4);
                                        byte sFlags = vtx[sto + 18];
                                        bool isTriStrip = (sFlags & 0x02) != 0 && (sFlags & 0x01) == 0;

                                        if (isTriStrip)
                                        {
                                            for (int k = 0; k + 2 < sNumIdx; k++)
                                            {
                                                ushort a = ReadUInt16(vtx, indicesStart + (sIdxOff + k) * 2);
                                                ushort b = ReadUInt16(vtx, indicesStart + (sIdxOff + k + 1) * 2);
                                                ushort c = ReadUInt16(vtx, indicesStart + (sIdxOff + k + 2) * 2);
                                                if (a == b || b == c || a == c) continue;
                                                if ((k & 1) == 0) EmitTriangle(a, b, c);
                                                else EmitTriangle(a, c, b);
                                            }
                                        }
                                        else
                                        {
                                            for (int k = 0; k + 2 < sNumIdx; k += 3)
                                            {
                                                ushort a = ReadUInt16(vtx, indicesStart + (sIdxOff + k) * 2);
                                                ushort b = ReadUInt16(vtx, indicesStart + (sIdxOff + k + 1) * 2);
                                                ushort c = ReadUInt16(vtx, indicesStart + (sIdxOff + k + 2) * 2);
                                                EmitTriangle(a, b, c);
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (!parsedStrips)
                        {
                            for (int idx = 0; idx + 2 < numIndices; idx += 3)
                            {
                                ushort i0 = ReadUInt16(vtx, indicesStart + idx * 2);
                                ushort i1 = ReadUInt16(vtx, indicesStart + (idx + 1) * 2);
                                ushort i2 = ReadUInt16(vtx, indicesStart + (idx + 2) * 2);
                                EmitTriangle(i0, i1, i2);
                            }
                        }
                    }

                    int subVertCount = part.Vertices.Count - subMeshStart;
                    if (subVertCount > 0)
                    {
                        part.SubMeshes.Add(new RetargetedSubMesh
                        {
                            MaterialIndex = matIdx,
                            StartVertex = subMeshStart,
                            VertexCount = subVertCount
                        });
                    }
                }

                if (part.Vertices.Count == 0)
                    continue;

                // Assemble MDL embedded facial flex channels onto this RetargetedMeshPart
                if (mdlModel is not null && meshLocalToPartVerts.Count > 0)
                {
                    var flexAccum = new Dictionary<string, (List<int> Indices, List<Vector3> Dp, List<Vector3> Dn)>(StringComparer.OrdinalIgnoreCase);
                    for (int m = 0; m < mdlModel.Meshes.Count; m++)
                    {
                        foreach (var fb in mdlModel.Meshes[m].FlexBlocks)
                        {
                            if (!flexAccum.TryGetValue(fb.FlexName, out var bucket))
                            {
                                bucket = ([], [], []);
                                flexAccum[fb.FlexName] = bucket;
                            }

                            foreach (var (localIdx, dp, dn) in fb.VertAnims)
                            {
                                if (!meshLocalToPartVerts.TryGetValue((m, localIdx), out var flatIndices))
                                    continue;
                                foreach (int flatIdx in flatIndices)
                                {
                                    bucket.Indices.Add(flatIdx);
                                    bucket.Dp.Add(dp);
                                    bucket.Dn.Add(dn);
                                }
                            }
                        }
                    }

                    foreach (var (fName, bucket) in flexAccum)
                    {
                        if (bucket.Indices.Count == 0) continue;
                        part.FlexChannels.Add(new RetargetedFlexChannel
                        {
                            Name = fName,
                            SourceBlendShapeName = fName,
                            VertexIndices = bucket.Indices.ToArray(),
                            PositionDeltas = bucket.Dp.ToArray(),
                            NormalDeltas = bucket.Dn.ToArray()
                        });
                    }
                }

                var pPart = ManikinConverter.BuildPreviewMeshPart(part, geometryVersion: 1);
                retargetedParts.Add(part);
                previewParts.Add(pPart);

                if (part.DefaultActive)
                {
                    for (int vi = 0; vi < pPart.Vertices.Length; vi++)
                    {
                        var p = pPart.Vertices[vi].Position;
                        boundsMin = Vector3.Min(boundsMin, p);
                        boundsMax = Vector3.Max(boundsMax, p);
                    }
                    totalTriangles += pPart.TriangleCount;
                }
            }
        }
    }

    private static int DetectStripGroupStride(byte[] vtx, int vmeo, int sgOff, int numStripGroups)
    {
        if (numStripGroups <= 1)
            return 25;

        bool IsValidAtStride(int stride)
        {
            for (int sg = 0; sg < numStripGroups; sg++)
            {
                int sgo = vmeo + sgOff + sg * stride;
                if (sgo + 25 > vtx.Length) return false;
                int nv = ReadInt32(vtx, sgo);
                int vo = ReadInt32(vtx, sgo + 4);
                int ni = ReadInt32(vtx, sgo + 8);
                int io = ReadInt32(vtx, sgo + 12);
                if (nv <= 0 || nv > 65536 || ni <= 0 || ni > 1_000_000) return false;
                if (sgo + vo < 0 || sgo + vo + nv * 9 > vtx.Length) return false;
                if (sgo + io < 0 || sgo + io + ni * 2 > vtx.Length) return false;
            }
            return true;
        }

        if (IsValidAtStride(25)) return 25;
        if (IsValidAtStride(33)) return 33;
        return 25;
    }

    private static RetargetedVertex ToRetargetedVertex(VvdSkinnedVertex v)
    {
        float w0 = v.Weight0;
        float w1 = v.NumBones >= 2 ? v.Weight1 : 0f;
        float w2 = v.NumBones >= 3 ? v.Weight2 : 0f;
        float sum = w0 + w1 + w2;
        if (sum > 1e-6f && MathF.Abs(sum - 1f) > 1e-3f)
        {
            w0 /= sum;
            w1 /= sum;
            w2 /= sum;
        }

        return new RetargetedVertex
        {
            Position = v.Position,
            Normal = v.Normal,
            Uv = v.Uv,
            Bone0 = v.Bone0,
            Bone1 = v.Bone1,
            Bone2 = v.Bone2,
            Weight0 = w0,
            Weight1 = w1,
            Weight2 = w2,
            LinkCount = v.NumBones
        };
    }

    private static (PreviewMaterial PreviewMat, AvatarMaterial AvatarMat, string? Warning) ResolveMaterial(
        int index,
        string textureName,
        IReadOnlyList<string> cdTextures,
        Func<string, byte[]?> assetResolver)
    {
        byte[]? vmtBytes = null;
        string cleanTex = textureName.Replace('\\', '/').TrimStart('/');
        if (cleanTex.EndsWith(".vmt", StringComparison.OrdinalIgnoreCase))
            cleanTex = cleanTex[..^4];

        foreach (string cd in cdTextures)
        {
            string cleanCd = cd.Replace('\\', '/').Trim('/');
            string candidate = string.IsNullOrEmpty(cleanCd)
                ? $"materials/{cleanTex}.vmt"
                : $"materials/{cleanCd}/{cleanTex}.vmt";
            vmtBytes = assetResolver(candidate);
            if (vmtBytes is not null) break;
        }
        vmtBytes ??= assetResolver($"materials/{cleanTex}.vmt");

        SourceVmtMaterial? vmt = vmtBytes is not null ? SourceVmtParser.ParseBytes(vmtBytes) : null;
        DecodedVtfTexture? vtf = null;
        string? warn = null;

        if (vmt is not null && !string.IsNullOrWhiteSpace(vmt.BaseTexture))
        {
            byte[]? vtfBytes = assetResolver($"materials/{vmt.BaseTexture}.vtf");
            if (vtfBytes is not null)
            {
                try
                {
                    vtf = SourceVtfReader.Decode(vtfBytes);
                }
                catch (Exception ex)
                {
                    warn = $"Failed to decode VTF '{vmt.BaseTexture}.vtf': {ex.Message}";
                }
            }
            else
            {
                warn = $"VTF texture 'materials/{vmt.BaseTexture}.vtf' not found in package.";
            }
        }
        else if (vmt is null)
        {
            // Try direct VTF match by material name if VMT is missing
            foreach (string cd in cdTextures)
            {
                string cleanCd = cd.Replace('\\', '/').Trim('/');
                string candidate = string.IsNullOrEmpty(cleanCd)
                    ? $"materials/{cleanTex}.vtf"
                    : $"materials/{cleanCd}/{cleanTex}.vtf";
                byte[]? vtfBytes = assetResolver(candidate);
                if (vtfBytes is not null)
                {
                    vtf = SourceVtfReader.Decode(vtfBytes);
                    break;
                }
            }
        }

        var alphaMode = vmt is null
            ? MaterialAlphaMode.Opaque
            : (vmt.Translucent ? MaterialAlphaMode.Translucent : (vmt.AlphaTest ? MaterialAlphaMode.Cutout : MaterialAlphaMode.Opaque));
        var cullMode = vmt is not null && vmt.NoCull ? MaterialCullMode.Off : MaterialCullMode.Back;
        var baseColor = vmt is not null ? new Vector4(vmt.Color2, vmt.Alpha) : Vector4.One;
        bool isSelfIllum = vmt is not null &&
            (vmt.SelfIllum || vmt.Shader.Equals("UnlitGeneric", StringComparison.OrdinalIgnoreCase));

        DecodedVtfTexture? lightwarpVtf = null;
        if (vmt is not null && !string.IsNullOrWhiteSpace(vmt.LightwarpTexture))
        {
            byte[]? lwBytes = assetResolver($"materials/{vmt.LightwarpTexture}.vtf");
            if (lwBytes is not null)
            {
                try
                {
                    lightwarpVtf = SourceVtfReader.Decode(lwBytes);
                }
                catch
                {
                    // Non-fatal: renderer falls back to neutral lightwarp if a custom lightwarp VTF is unreadable.
                }
            }
        }

        var pm = new PreviewMaterial
        {
            Index = index,
            Name = textureName,
            BaseColor = baseColor,
            DecodedRgbaBytes = vtf?.RgbaBytes,
            TextureWidth = vtf?.Width ?? 0,
            TextureHeight = vtf?.Height ?? 0,
            ForceAlphaTest = vmt?.AlphaTest ?? false,
            AlphaMode = alphaMode,
            AlphaCutoff = vmt?.AlphaTestReference ?? 0.5f,
            CullMode = cullMode,
            IsAdditive = vmt?.Additive ?? false,
            IsSelfIllum = isSelfIllum,
            IsCompiledVmt = true,
            LightwarpTexturePath = vmt?.LightwarpTexture,
            LightwarpRgbaBytes = lightwarpVtf?.RgbaBytes,
            LightwarpWidth = lightwarpVtf?.Width ?? 0,
            LightwarpHeight = lightwarpVtf?.Height ?? 0,
            BumpMapTexturePath = vmt?.BumpMap,
            SourceVmt = vmt,
            HasExplicitUnityMaterial = vmt is not null
        };

        var am = new AvatarMaterial
        {
            Index = index,
            Name = textureName,
            BaseColor = baseColor,
            AlphaMode = alphaMode,
            AlphaCutoff = pm.AlphaCutoff,
            CullMode = cullMode,
            ForceAlphaTest = pm.ForceAlphaTest
        };

        return (pm, am, warn);
    }

    private static List<SmdBone> BuildSmdBonesFromMdl(IReadOnlyList<SourceMdlBone> mdlBones)
    {
        var result = new List<SmdBone>(mdlBones.Count);
        for (int i = 0; i < mdlBones.Count; i++)
        {
            var mb = mdlBones[i];
            Matrix4x4 local = Matrix4x4.CreateFromQuaternion(mb.LocalQuaternion);
            local.M41 = mb.LocalPosition.X;
            local.M42 = mb.LocalPosition.Y;
            local.M43 = mb.LocalPosition.Z;
            local.M44 = 1.0f;

            Matrix4x4 world = (mb.ParentId >= 0 && mb.ParentId < i)
                ? local * result[mb.ParentId].WorldMatrix
                : local;

            var jb = mb.JiggleBone;
            const float RadToDeg = 180f / MathF.PI;
            bool hasAsymPitch = jb is not null && (jb.Flags & StudioJiggleFlags.HasPitchConstraint) != 0;
            result.Add(new SmdBone
            {
                Id = mb.Id,
                Name = mb.Name,
                ParentId = mb.ParentId,
                LocalPosition = mb.LocalPosition,
                LocalRotationEuler = mb.LocalEuler,
                LocalMatrix = local,
                WorldMatrix = world,
                IsJiggleBone = jb is not null,
                HasPhysBoneSpec = jb is not null,
                JiggleLengthInches = jb is not null && jb.Length > 0.1f ? jb.Length : 6.0f,
                PhysBoneStiffness = jb?.YawStiffness ?? 80f,
                PhysBoneDamping = jb?.YawDamping ?? 10f,
                PhysBoneAngleLimitDeg = jb is not null ? jb.AngleLimit * RadToDeg : 18f,
                PhysBoneYawLimitDeg = jb is not null ? MathF.Max(MathF.Abs(jb.MinYaw), MathF.Abs(jb.MaxYaw)) * RadToDeg : 18f,
                PhysBoneTipMass = jb?.TipMass ?? 10f,
                HasAsymmetricPitchConstraint = hasAsymPitch,
                PhysBoneMinPitchDeg = jb is not null ? jb.MinPitch * RadToDeg : -18f,
                PhysBoneMaxPitchDeg = jb is not null ? jb.MaxPitch * RadToDeg : 18f,
                PhysBonePitchBounce = jb?.PitchBounce ?? 0f,
                PhysBoneYawBounce = jb?.YawBounce ?? 0f,
                PhysBonePitchFriction = jb?.PitchFriction ?? 0f,
                PhysBoneYawFriction = jb?.YawFriction ?? 0f
            });
        }
        return result;
    }

    private static Dictionary<string, SourceBonePose> TryResolveProportionPredeltas(
        SourceMdlArchive rootMdl,
        Func<string, byte[]?> assetResolver,
        IReadOnlyList<string>? knownArchivePaths,
        List<string> warnings)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (string inc in rootMdl.IncludeModels)
        {
            string norm = NormalizeModelRelPath(inc);
            if (norm.Contains("manikin_prop_", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("prop_", StringComparison.OrdinalIgnoreCase))
            {
                queue.Enqueue(norm);
            }
        }

        if (knownArchivePaths is not null)
        {
            foreach (string p in knownArchivePaths)
            {
                if (p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) &&
                    p.Contains("manikin_prop_", StringComparison.OrdinalIgnoreCase) &&
                    !p.Contains("manikin_prop_shim_", StringComparison.OrdinalIgnoreCase))
                {
                    queue.Enqueue(p);
                }
            }
        }

        // Also check rootMdl itself for an autoplay/predelta proportions sequence (legacy single-MDL compilation)
        if (TryExtractProportionDeltaFromArchive(rootMdl, out var rootDelta))
            return rootDelta;

        while (queue.Count > 0)
        {
            string rel = queue.Dequeue();
            if (!visited.Add(rel)) continue;
            byte[]? bytes = assetResolver(rel);
            if (bytes is null) continue;

            try
            {
                var compMdl = SourceMdlArchive.Parse(bytes);
                if (TryExtractProportionDeltaFromArchive(compMdl, out var delta))
                    return delta;

                foreach (string childInc in compMdl.IncludeModels)
                {
                    string childNorm = NormalizeModelRelPath(childInc);
                    if (!visited.Contains(childNorm))
                        queue.Enqueue(childNorm);
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Failed to parse proportion companion '{rel}': {ex.Message}");
            }
        }

        return new Dictionary<string, SourceBonePose>(StringComparer.OrdinalIgnoreCase);
    }

    private static (RetargetedMeshPart? ArmsMesh, PreviewMeshPart? PreviewPart, List<SmdBone>? Skeleton) TryLoadCompiledViewmodelArms(
        SurvivorTemplateInfo survivorInfo,
        Func<string, byte[]?> assetResolver,
        IReadOnlyList<string>? knownArchivePaths,
        List<PreviewMaterial> previewMaterials,
        List<AvatarMaterial> avatarMaterials,
        List<string> warnings)
    {
        // Build ordered candidate paths for 1P v_arms_*.mdl
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(survivorInfo.VArmsModelPath))
        {
            string normVm = NormalizeModelRelPath(survivorInfo.VArmsModelPath);
            candidates.Add(normVm);
            // Also check models/v_models/arms/<file> alias used by some community packs
            string fileName = Path.GetFileName(normVm);
            candidates.Add($"models/v_models/arms/{fileName}");
        }
        if (knownArchivePaths is not null)
        {
            foreach (string p in knownArchivePaths)
            {
                if (p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) &&
                    p.Contains("v_arms", StringComparison.OrdinalIgnoreCase) &&
                    !candidates.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(p);
                }
            }
        }

        string? foundMdlPath = null;
        byte[]? vmMdlBytes = null;
        foreach (string cand in candidates)
        {
            byte[]? b = assetResolver(cand);
            if (b is { Length: >= 408 })
            {
                foundMdlPath = cand;
                vmMdlBytes = b;
                break;
            }
        }

        if (foundMdlPath is null || vmMdlBytes is null)
            return (null, null, null);

        string stem = foundMdlPath[..^4];
        byte[]? vmVvdBytes = assetResolver(stem + ".vvd");
        byte[]? vmVtxBytes = assetResolver(stem + ".dx90.vtx")
            ?? assetResolver(stem + ".dx80.vtx")
            ?? assetResolver(stem + ".sw.vtx");
        if (vmVvdBytes is null || vmVtxBytes is null)
            return (null, null, null);

        try
        {
            var vmMdl = SourceMdlArchive.Parse(vmMdlBytes);
            var vmVvdVerts = ParseVvdLod0Vertices(vmVvdBytes);
            short[] vmSkinRef = ParseSkinRefTable(vmMdlBytes, vmMdl.TextureNames.Count);
            var vmBodyParts = ParseMdlBodyParts(vmMdlBytes, vmMdl.FlexDescriptions);

            int matBaseOffset = previewMaterials.Count;
            for (int t = 0; t < vmMdl.TextureNames.Count; t++)
            {
                var (pm, am, warn) = ResolveMaterial(matBaseOffset + t, vmMdl.TextureNames[t], vmMdl.CdTextures, assetResolver);
                previewMaterials.Add(pm);
                avatarMaterials.Add(am);
                if (!string.IsNullOrWhiteSpace(warn))
                    warnings.Add($"[v_arms] {warn}");
            }

            var vmRetargetedParts = new List<RetargetedMeshPart>();
            var vmPreviewParts = new List<PreviewMeshPart>();
            var dummyMin = new Vector3(float.PositiveInfinity);
            var dummyMax = new Vector3(float.NegativeInfinity);
            int dummyTris = 0;
            ParseVtxGeometry(
                vmVtxBytes,
                vmBodyParts,
                vmVvdVerts,
                vmSkinRef,
                vmRetargetedParts,
                vmPreviewParts,
                ref dummyMin,
                ref dummyMax,
                ref dummyTris);

            // Merge active LOD0 submodels into a single RetargetedMeshPart ("v_arms") with offset MaterialIndices
            var merged = new RetargetedMeshPart
            {
                Name = "v_arms",
                ExportMode = PartExportMode.AlwaysVisible,
                DefaultActive = true
            };
            foreach (var rp in vmRetargetedParts)
            {
                if (!rp.DefaultActive || rp.Vertices.Count == 0) continue;
                int vBase = merged.Vertices.Count;
                merged.Vertices.AddRange(rp.Vertices);
                foreach (var sm in rp.SubMeshes)
                {
                    merged.SubMeshes.Add(new RetargetedSubMesh
                    {
                        MaterialIndex = matBaseOffset + sm.MaterialIndex,
                        StartVertex = vBase + sm.StartVertex,
                        VertexCount = sm.VertexCount
                    });
                }
            }

            if (merged.Vertices.Count == 0)
                return (null, null, null);

            var vmSkeleton = BuildSmdBonesFromMdl(vmMdl.Bones);
            var vmPreview = ManikinConverter.BuildPreviewMeshPart(merged, geometryVersion: 1);
            return (merged, vmPreview, vmSkeleton);
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to load compiled 1P viewmodel arms '{foundMdlPath}': {ex.Message}");
            return (null, null, null);
        }
    }

    private static bool TryExtractProportionDeltaFromArchive(
        SourceMdlArchive mdl,
        out Dictionary<string, SourceBonePose> deltaMap)
    {
        deltaMap = new Dictionary<string, SourceBonePose>(StringComparer.OrdinalIgnoreCase);
        var propSeq = mdl.Sequences.FirstOrDefault(s =>
            (s.IsAutoplay && s.IsDelta) ||
            (s.Label.Contains("proportion", StringComparison.OrdinalIgnoreCase) && s.IsDelta));
        if (propSeq is null)
            return false;

        deltaMap = mdl.EvaluateSequencePoseBlended(
            propSeq,
            normalizedCycleOrFrame: 0f,
            isNormalizedCycle: false,
            poseParams: null,
            returnRawDelta: true);
        return deltaMap.Count > 0;
    }

    private static string NormalizeModelRelPath(string raw)
    {
        string s = raw.Replace('\\', '/').TrimStart('/');
        if (!s.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            s = "models/" + s;
        return s;
    }

    private static bool IsSurvivorCharacterMdl(string relPath)
    {
        string norm = relPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (!norm.StartsWith("models/survivors/survivor_", StringComparison.Ordinal))
            return false;
        if (!norm.EndsWith(".mdl", StringComparison.Ordinal))
            return false;
        if (norm.EndsWith("_light.mdl", StringComparison.Ordinal))
            return false;
        return true;
    }

    public static SurvivorKind? InferSurvivorKindFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string lower = path.ToLowerInvariant();
        if (lower.Contains("teenangst") || lower.Contains("zoey")) return SurvivorKind.Zoey;
        if (lower.Contains("producer") || lower.Contains("rochelle")) return SurvivorKind.Rochelle;
        if (lower.Contains("gambler") || lower.Contains("nick")) return SurvivorKind.Nick;
        if (lower.Contains("mechanic") || lower.Contains("ellis")) return SurvivorKind.Ellis;
        if (lower.Contains("coach")) return SurvivorKind.Coach;
        if (lower.Contains("namvet") || lower.Contains("bill")) return SurvivorKind.Bill;
        if (lower.Contains("biker") || lower.Contains("francis")) return SurvivorKind.Francis;
        if (lower.Contains("manager") || lower.Contains("louis")) return SurvivorKind.Louis;
        return null;
    }

    private static void AddVertMap(Dictionary<(int, int), List<int>> map, (int, int) key, int flatVertIdx)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(flatVertIdx);
    }

    private static int ReadInt32(byte[] buf, int offset) => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
    private static short ReadInt16(byte[] buf, int offset) => BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset, 2));
    private static ushort ReadUInt16(byte[] buf, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2));
    private static float ReadSingle(byte[] buf, int offset) => BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(offset, 4));

    private static string ReadNullTerminatedAscii(byte[] buf, int offset, int maxLen)
    {
        if (offset < 0 || offset >= buf.Length) return string.Empty;
        int end = Math.Min(buf.Length, offset + maxLen);
        int len = 0;
        while (offset + len < end && buf[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(buf, offset, len);
    }

    private static string ReadNullTerminatedUtf8(byte[] buf, int offset, int maxLen)
    {
        if (offset < 0 || offset >= buf.Length) return string.Empty;
        int end = Math.Min(buf.Length, offset + maxLen);
        int len = 0;
        while (offset + len < end && buf[offset + len] != 0) len++;
        return Encoding.UTF8.GetString(buf, offset, len);
    }
}
