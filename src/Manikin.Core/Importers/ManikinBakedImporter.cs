using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;

namespace Manikin.Core.Importers;

/// <summary>
/// Native zero-dependency importer for Unity NDMF baked avatar bundles (.manikin / .manikin.zip)
/// exported by UnityBridge/ManikinBakedExporter.cs.
/// </summary>
public sealed class ManikinBakedImporter : IAvatarImporter
{
    public const string ManifestFormatTag = "manikin-baked";
    public const int BinaryMagic = 0x424D4B4D; // "MKMB"

    public bool CanImport(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        if (path.EndsWith(".manikin", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".manikin.zip", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;

        return IsBakedBundleZip(path);
    }

    public static bool IsBakedBundleZip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var manifest = zip.GetEntry("manifest.json");
            if (manifest is null) return false;
            using var sr = new StreamReader(manifest.Open(), Encoding.UTF8);
            string json = sr.ReadToEnd();
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("format", out var fmt) &&
                   string.Equals(fmt.GetString(), ManifestFormatTag, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public AvatarScene Import(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Manikin baked bundle not found: {path}", path);

        using var fs = File.OpenRead(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException($"Invalid Manikin baked bundle '{path}': missing manifest.json.");

        string manifestText;
        using (var sr = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
            manifestText = sr.ReadToEnd();

        using var doc = JsonDocument.Parse(manifestText);
        var root = doc.RootElement;

        if (!root.TryGetProperty("format", out var fmtProp) ||
            !string.Equals(fmtProp.GetString(), ManifestFormatTag, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsupported bundle format in '{path}'. Expected '{ManifestFormatTag}'.");
        }

        string avatarName = root.TryGetProperty("avatarName", out var nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString())
            ? nameProp.GetString()!
            : Path.GetFileNameWithoutExtension(path);
        int manifestVersion = root.TryGetProperty("version", out var verProp) && verProp.ValueKind == JsonValueKind.Number
            ? verProp.GetInt32()
            : 1;
        int bridgeVersion = root.TryGetProperty("bridgeVersion", out var bvProp) && bvProp.ValueKind == JsonValueKind.Number
            ? bvProp.GetInt32()
            : 0;
        bool ndmfProcessed = root.TryGetProperty("ndmfProcessed", out var ndmfProp) && ndmfProp.ValueKind == JsonValueKind.True;
        bool isUnityLh = !root.TryGetProperty("coordinateSystem", out var coordProp) ||
                         !string.Equals(coordProp.GetString(), "RightHandedYUp", StringComparison.OrdinalIgnoreCase);

        var scene = new AvatarScene
        {
            Name = avatarName,
            SourcePath = path,
            SourceFormat = ndmfProcessed ? "VRCSDK 角色预处理" : "Unity 已烘焙",
            BridgeVersion = bridgeVersion
        };
        scene.Diagnostics.Add($"Imported Unity baked bundle v{manifestVersion} (NDMF={ndmfProcessed}, coord={(isUnityLh ? "UnityLH" : "RH")}).");

        // 1. Bones (deterministic Unity HumanBodyBones mapping only, no name guessing)
        if (root.TryGetProperty("bones", out var bonesProp) && bonesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var bElem in bonesProp.EnumerateArray())
            {
                int index = bElem.TryGetProperty("index", out var idxP) ? idxP.GetInt32() : scene.Bones.Count;
                int parentIdx = bElem.TryGetProperty("parentIndex", out var parP) ? parP.GetInt32() : -1;
                string bName = bElem.TryGetProperty("name", out var bnP) ? (bnP.GetString() ?? $"Bone_{index}") : $"Bone_{index}";
                string hbStr = bElem.TryGetProperty("humanoidBone", out var hbP) ? (hbP.GetString() ?? string.Empty) : string.Empty;
                bool isSpring = bElem.TryGetProperty("isSpringBone", out var spP) && spP.ValueKind == JsonValueKind.True;

                Vector3 localPos = ReadVec3(bElem, "localPosition", Vector3.Zero);
                Quaternion localRot = ReadQuat(bElem, "localRotation", Quaternion.Identity);
                Vector3 localScale = ReadVec3(bElem, "localScale", Vector3.One);
                Vector3 worldPos = ReadVec3(bElem, "worldPosition", localPos);
                Quaternion worldRot = ReadQuat(bElem, "worldRotation", localRot);
                Vector3 worldScale = ReadVec3(bElem, "worldScale", Vector3.One);

                if (isUnityLh)
                {
                    localPos = SourceMath.UnityPositionToRh(localPos);
                    localRot = SourceMath.UnityRotationToRh(localRot);
                    worldPos = SourceMath.UnityPositionToRh(worldPos);
                    worldRot = SourceMath.UnityRotationToRh(worldRot);
                }

                Matrix4x4 worldMat =
                    Matrix4x4.CreateScale(worldScale) *
                    Matrix4x4.CreateFromQuaternion(worldRot) *
                    Matrix4x4.CreateTranslation(worldPos);

                HumanoidBone role = ParseUnityHumanoidBoneName(hbStr);

                scene.Bones.Add(new AvatarBone
                {
                    Index = index,
                    ParentIndex = parentIdx,
                    Name = bName,
                    LocalPosition = localPos,
                    LocalRotation = localRot,
                    LocalScale = localScale,
                    WorldMatrix = worldMat,
                    HumanoidRole = role,
                    IsSpringBone = isSpring
                });
            }
        }

        // 2. Materials
        if (root.TryGetProperty("materials", out var matsProp) && matsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var mElem in matsProp.EnumerateArray())
            {
                int idx = mElem.TryGetProperty("index", out var idxP) ? idxP.GetInt32() : scene.Materials.Count;
                string mName = mElem.TryGetProperty("name", out var mnP) ? (mnP.GetString() ?? $"Material_{idx}") : $"Material_{idx}";
                string? texFile = mElem.TryGetProperty("textureFile", out var tfP) && tfP.ValueKind == JsonValueKind.String
                    ? tfP.GetString()
                    : null;
                Vector4 baseColor = ReadVec4(mElem, "baseColor", Vector4.One);
                bool forceAlphaTest = mElem.TryGetProperty("forceAlphaTest", out var faP) && faP.ValueKind == JsonValueKind.True;
                string alphaModeStr = mElem.TryGetProperty("alphaMode", out var amP) && amP.ValueKind == JsonValueKind.String
                    ? (amP.GetString() ?? string.Empty)
                    : string.Empty;
                MaterialAlphaMode alphaMode = ParseAlphaMode(alphaModeStr, forceAlphaTest);
                float alphaCutoff = mElem.TryGetProperty("alphaCutoff", out var acP) && acP.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(acP.GetSingle(), 0f, 1f)
                    : 0.5f;
                int renderQueue = mElem.TryGetProperty("renderQueue", out var rqP) && rqP.ValueKind == JsonValueKind.Number
                    ? rqP.GetInt32()
                    : -1;
                MaterialCullMode cullMode = MaterialCullMode.Off;
                if (mElem.TryGetProperty("cullMode", out var cmP))
                {
                    if (cmP.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<MaterialCullMode>(cmP.GetString(), ignoreCase: true, out var parsedCull))
                    {
                        cullMode = parsedCull;
                    }
                    else if (cmP.ValueKind == JsonValueKind.Number)
                    {
                        int cmInt = cmP.GetInt32();
                        cullMode = cmInt switch
                        {
                            1 => MaterialCullMode.Front,
                            2 => MaterialCullMode.Back,
                            _ => MaterialCullMode.Off
                        };
                    }
                }

                AvatarTexture? mainTex = null;
                if (!string.IsNullOrWhiteSpace(texFile))
                {
                    var texEntry = zip.GetEntry(texFile);
                    if (texEntry is not null)
                    {
                        using var ms = new MemoryStream();
                        using (var es = texEntry.Open())
                            es.CopyTo(ms);
                        byte[] bytes = ms.ToArray();
                        if (bytes.Length > 0)
                        {
                            mainTex = new AvatarTexture
                            {
                                Name = Path.GetFileNameWithoutExtension(texFile),
                                SourcePath = texFile,
                                EncodedBytes = bytes
                            };
                        }
                    }
                }

                // v2 baked PNG already incorporates _Color RGBA + _AlphaMask/_ClippingMask;
                // v1 baked PNG only incorporated _Color RGB so preserve baseColor.W.
                Vector4 resolvedColor = mainTex is not null
                    ? (manifestVersion >= 2 ? Vector4.One : new Vector4(1f, 1f, 1f, baseColor.W))
                    : baseColor;

                scene.Materials.Add(new AvatarMaterial
                {
                    Index = idx,
                    Name = mName,
                    MainTexture = mainTex,
                    BaseColor = resolvedColor,
                    ForceAlphaTest = forceAlphaTest || alphaMode == MaterialAlphaMode.Cutout,
                    AlphaMode = alphaMode,
                    AlphaCutoff = alphaCutoff,
                    RenderQueue = renderQueue,
                    CullMode = cullMode,
                    HasExplicitUnityMaterial = true
                });
            }
        }

        // 3. Meshes
        if (root.TryGetProperty("meshes", out var meshesProp) && meshesProp.ValueKind == JsonValueKind.Array)
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int meshIdx = 0;
            foreach (var meshElem in meshesProp.EnumerateArray())
            {
                string rawName = meshElem.TryGetProperty("name", out var mnP) ? (mnP.GetString() ?? "Mesh") : "Mesh";
                string baseName = CleanPartDisplayName(rawName, $"Mesh_{meshIdx}");
                string mName = baseName;
                int suffix = 1;
                while (!usedNames.Add(mName))
                    mName = $"{baseName}_{suffix++}";
                meshIdx++;

                int srcNodeIdx = meshElem.TryGetProperty("sourceNodeIndex", out var snP) ? snP.GetInt32() : -1;
                bool defActive = !meshElem.TryGetProperty("defaultActive", out var daP) || daP.ValueKind != JsonValueKind.False;
                string? binFile = meshElem.TryGetProperty("binaryFile", out var bfP) ? bfP.GetString() : null;
                if (string.IsNullOrWhiteSpace(binFile)) continue;

                var binEntry = zip.GetEntry(binFile);
                if (binEntry is null) continue;

                var part = ReadMeshBinary(binEntry, mName, srcNodeIdx, defActive, isUnityLh);
                if (meshElem.TryGetProperty("intact1PMeshFile", out var intactProp) &&
                    intactProp.ValueKind == JsonValueKind.String)
                {
                    string? intactFile = intactProp.GetString();
                    if (!string.IsNullOrWhiteSpace(intactFile))
                    {
                        var intactEntry = zip.GetEntry(intactFile);
                        if (intactEntry is not null)
                        {
                            var intactPart = ReadMeshBinary(intactEntry, mName + "_intact1p", srcNodeIdx, defActive, isUnityLh);
                            if (intactPart.Vertices.Count > 0)
                                part.Intact1PMesh = intactPart;
                        }
                    }
                }
                if (part.Vertices.Count > 0)
                    scene.MeshParts.Add(part);
            }
        }

        // 4. PhysBone Colliders (v2)
        if (root.TryGetProperty("physBoneColliders", out var colsProp) && colsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var cElem in colsProp.EnumerateArray())
            {
                int idx = cElem.TryGetProperty("index", out var iP) ? iP.GetInt32() : scene.PhysBoneColliders.Count;
                int boneIdx = cElem.TryGetProperty("boneIndex", out var bP) ? bP.GetInt32() : -1;
                string hbStr = cElem.TryGetProperty("humanBone", out var hbP) ? (hbP.GetString() ?? string.Empty) : string.Empty;
                string shapeType = cElem.TryGetProperty("shapeType", out var sP) ? (sP.GetString() ?? "Sphere") : "Sphere";
                float radius = cElem.TryGetProperty("radius", out var rP) && rP.ValueKind == JsonValueKind.Number ? rP.GetSingle() : 0.05f;
                float height = cElem.TryGetProperty("height", out var hP) && hP.ValueKind == JsonValueKind.Number ? hP.GetSingle() : 0f;
                Vector3 pos = ReadVec3(cElem, "position", Vector3.Zero);
                Quaternion rot = ReadQuat(cElem, "rotation", Quaternion.Identity);
                bool insideBounds = cElem.TryGetProperty("insideBounds", out var ibP) && ibP.ValueKind == JsonValueKind.True;

                if (isUnityLh)
                {
                    pos = SourceMath.UnityPositionToRh(pos);
                    rot = SourceMath.UnityRotationToRh(rot);
                }

                scene.PhysBoneColliders.Add(new PhysBoneColliderSpec
                {
                    Index = idx,
                    BoneIndex = boneIdx,
                    HumanBone = ParseUnityHumanoidBoneName(hbStr),
                    ShapeType = shapeType,
                    Radius = radius,
                    Height = height,
                    Position = pos,
                    Rotation = rot,
                    InsideBounds = insideBounds
                });
            }
        }

        // 5. PhysBones (v2)
        if (root.TryGetProperty("physBones", out var pbsProp) && pbsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var pbElem in pbsProp.EnumerateArray())
            {
                int rootIdx = pbElem.TryGetProperty("rootBoneIndex", out var rP) ? rP.GetInt32() : -1;
                if (rootIdx < 0) continue;

                Vector3 endpoint = ReadVec3(pbElem, "endpointPosition", Vector3.Zero);
                if (isUnityLh)
                    endpoint = SourceMath.UnityPositionToRh(endpoint);

                var spec = new PhysBoneChainSpec
                {
                    RootBoneIndex = rootIdx,
                    EndpointPosition = endpoint,
                    LimitType = pbElem.TryGetProperty("limitType", out var ltP) ? (ltP.GetString() ?? "None") : "None",
                    MaxAngleX = pbElem.TryGetProperty("maxAngleX", out var mxP) && mxP.ValueKind == JsonValueKind.Number ? mxP.GetSingle() : 45f,
                    MaxAngleZ = pbElem.TryGetProperty("maxAngleZ", out var mzP) && mzP.ValueKind == JsonValueKind.Number ? mzP.GetSingle() : 0f,
                    LimitRotation = ReadVec3(pbElem, "limitRotation", Vector3.Zero),
                    Pull = pbElem.TryGetProperty("pull", out var puP) && puP.ValueKind == JsonValueKind.Number ? puP.GetSingle() : 0.2f,
                    Spring = pbElem.TryGetProperty("spring", out var spP) && spP.ValueKind == JsonValueKind.Number ? spP.GetSingle() : 0.2f,
                    Stiffness = pbElem.TryGetProperty("stiffness", out var stP) && stP.ValueKind == JsonValueKind.Number ? stP.GetSingle() : 0.2f,
                    Gravity = pbElem.TryGetProperty("gravity", out var grP) && grP.ValueKind == JsonValueKind.Number ? grP.GetSingle() : 0f,
                    GravityFalloff = pbElem.TryGetProperty("gravityFalloff", out var gfP) && gfP.ValueKind == JsonValueKind.Number ? gfP.GetSingle() : 0f,
                    Immobile = pbElem.TryGetProperty("immobile", out var imP) && imP.ValueKind == JsonValueKind.Number ? imP.GetSingle() : 0f,
                    Radius = pbElem.TryGetProperty("radius", out var radP) && radP.ValueKind == JsonValueKind.Number ? radP.GetSingle() : 0f
                };

                ReadIntList(pbElem, "ignoreBoneIndices", spec.IgnoreBoneIndices);
                ReadIntList(pbElem, "colliderIndices", spec.ColliderIndices);
                scene.PhysBones.Add(spec);
            }
        }

        // 6. Full Constraints (v3: Parent, Position, Rotation, Scale, Aim)
        if (root.TryGetProperty("constraints", out var consProp) && consProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var cElem in consProp.EnumerateArray())
            {
                int targetIdx = cElem.TryGetProperty("targetBoneIndex", out var tP) ? tP.GetInt32() : -1;
                if (targetIdx < 0) continue;

                string typeStr = cElem.TryGetProperty("type", out var typeP) ? (typeP.GetString() ?? "Rotation") : "Rotation";
                if (!Enum.TryParse<BoneConstraintType>(typeStr, ignoreCase: true, out var cType))
                    cType = BoneConstraintType.Rotation;

                ReadBool3(cElem, "affectsPositionAxes", cType is BoneConstraintType.Parent or BoneConstraintType.Position, out bool px, out bool py, out bool pz);
                ReadBool3(cElem, "affectsRotationAxes", cType is BoneConstraintType.Parent or BoneConstraintType.Rotation or BoneConstraintType.Aim, out bool rx, out bool ry, out bool rz);
                ReadBool3(cElem, "affectsScaleAxes", cType == BoneConstraintType.Scale, out bool sx, out bool sy, out bool sz);

                Vector3 restPos = ReadVec3(cElem, "translationAtRest", Vector3.Zero);
                Vector3 offPos = ReadVec3(cElem, "translationOffset", Vector3.Zero);
                if (isUnityLh)
                {
                    restPos = SourceMath.UnityPositionToRh(restPos);
                    offPos = SourceMath.UnityPositionToRh(offPos);
                }

                var spec = new BoneConstraintSpec
                {
                    Type = cType,
                    TargetBoneIndex = targetIdx,
                    GlobalWeight = cElem.TryGetProperty("globalWeight", out var gwP) && gwP.ValueKind == JsonValueKind.Number ? gwP.GetSingle() : 1f,
                    Locked = !cElem.TryGetProperty("locked", out var lkP) || lkP.ValueKind != JsonValueKind.False,
                    AffectsPositionX = px,
                    AffectsPositionY = py,
                    AffectsPositionZ = pz,
                    AffectsRotationX = rx,
                    AffectsRotationY = ry,
                    AffectsRotationZ = rz,
                    AffectsScaleX = sx,
                    AffectsScaleY = sy,
                    AffectsScaleZ = sz,
                    TranslationAtRest = restPos,
                    RotationAtRest = ReadVec3(cElem, "rotationAtRest", Vector3.Zero),
                    ScaleAtRest = ReadVec3(cElem, "scaleAtRest", Vector3.One),
                    TranslationOffset = offPos,
                    RotationOffset = ReadVec3(cElem, "rotationOffset", Vector3.Zero),
                    ScaleOffset = ReadVec3(cElem, "scaleOffset", Vector3.One),
                    AimVector = ReadVec3(cElem, "aimVector", Vector3.UnitZ),
                    UpVector = ReadVec3(cElem, "upVector", Vector3.UnitY)
                };

                if (cElem.TryGetProperty("sources", out var srcsP) && srcsP.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sElem in srcsP.EnumerateArray())
                    {
                        int sIdx = sElem.TryGetProperty("boneIndex", out var sbP) ? sbP.GetInt32() : -1;
                        float w = sElem.TryGetProperty("weight", out var swP) && swP.ValueKind == JsonValueKind.Number ? swP.GetSingle() : 1f;
                        if (sIdx < 0) continue;
                        Vector3 sPosOff = ReadVec3(sElem, "translationOffset", Vector3.Zero);
                        if (isUnityLh) sPosOff = SourceMath.UnityPositionToRh(sPosOff);
                        Vector3 sRotOff = ReadVec3(sElem, "rotationOffset", Vector3.Zero);
                        spec.Sources.Add(new BoneConstraintSourceSpec(sIdx, w, sPosOff, sRotOff));
                    }
                }

                if (spec.Sources.Count > 0)
                    scene.Constraints.Add(spec);
            }
        }

        // 7. Rotation Constraints (v2 legacy or mirrored from v3)
        if (root.TryGetProperty("rotationConstraints", out var rcsProp) && rcsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var rcElem in rcsProp.EnumerateArray())
            {
                int targetIdx = rcElem.TryGetProperty("targetBoneIndex", out var tP) ? tP.GetInt32() : -1;
                if (targetIdx < 0) continue;

                bool ax = true, ay = true, az = true;
                if (rcElem.TryGetProperty("affectsAxes", out var axesP) && axesP.ValueKind == JsonValueKind.Array && axesP.GetArrayLength() >= 3)
                {
                    ax = axesP[0].ValueKind == JsonValueKind.True;
                    ay = axesP[1].ValueKind == JsonValueKind.True;
                    az = axesP[2].ValueKind == JsonValueKind.True;
                }

                var rcSpec = new RotationConstraintSpec
                {
                    TargetBoneIndex = targetIdx,
                    GlobalWeight = rcElem.TryGetProperty("globalWeight", out var gwP) && gwP.ValueKind == JsonValueKind.Number ? gwP.GetSingle() : 1f,
                    AffectsX = ax,
                    AffectsY = ay,
                    AffectsZ = az
                };

                if (rcElem.TryGetProperty("sources", out var srcsP) && srcsP.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sElem in srcsP.EnumerateArray())
                    {
                        int sIdx = sElem.TryGetProperty("boneIndex", out var sbP) ? sbP.GetInt32() : -1;
                        float w = sElem.TryGetProperty("weight", out var swP) && swP.ValueKind == JsonValueKind.Number ? swP.GetSingle() : 1f;
                        if (sIdx >= 0)
                            rcSpec.Sources.Add(new RotationConstraintSourceSpec(sIdx, w));
                    }
                }

                if (rcSpec.Sources.Count > 0)
                    scene.RotationConstraints.Add(rcSpec);
            }
        }

        // Keep Constraints and RotationConstraints synchronized for both legacy v2 and v3 manifests
        if (scene.Constraints.Count == 0 && scene.RotationConstraints.Count > 0)
        {
            foreach (var rc in scene.RotationConstraints)
            {
                var c = new BoneConstraintSpec
                {
                    Type = BoneConstraintType.Rotation,
                    TargetBoneIndex = rc.TargetBoneIndex,
                    GlobalWeight = rc.GlobalWeight,
                    AffectsRotationX = rc.AffectsX,
                    AffectsRotationY = rc.AffectsY,
                    AffectsRotationZ = rc.AffectsZ
                };
                foreach (var src in rc.Sources)
                    c.Sources.Add(new BoneConstraintSourceSpec(src.BoneIndex, src.Weight));
                scene.Constraints.Add(c);
            }
        }
        else if (scene.RotationConstraints.Count == 0 && scene.Constraints.Count > 0)
        {
            foreach (var c in scene.Constraints)
            {
                if (c.Type is not (BoneConstraintType.Rotation or BoneConstraintType.Parent) || !c.AffectsAnyRotation)
                    continue;
                var rc = new RotationConstraintSpec
                {
                    TargetBoneIndex = c.TargetBoneIndex,
                    GlobalWeight = c.GlobalWeight,
                    AffectsX = c.AffectsRotationX,
                    AffectsY = c.AffectsRotationY,
                    AffectsZ = c.AffectsRotationZ
                };
                foreach (var src in c.Sources)
                    rc.Sources.Add(new RotationConstraintSourceSpec(src.BoneIndex, src.Weight));
                scene.RotationConstraints.Add(rc);
            }
        }

        // 8. Facial descriptor mapping (VRCAvatarDescriptor visemeBlendShapes & eyelidsBlendshapes)
        if (root.TryGetProperty("facial", out var facialProp) && facialProp.ValueKind == JsonValueKind.Object)
        {
            var mapping = new AvatarFacialMapping
            {
                VisemeMeshName = facialProp.TryGetProperty("visemeMeshName", out var vmP) && vmP.ValueKind == JsonValueKind.String
                    ? vmP.GetString()
                    : null,
                EyelidsMeshName = facialProp.TryGetProperty("eyelidsMeshName", out var emP) && emP.ValueKind == JsonValueKind.String
                    ? emP.GetString()
                    : null,
                BlinkBlendShape = facialProp.TryGetProperty("blinkBlendShape", out var blP) && blP.ValueKind == JsonValueKind.String
                    ? blP.GetString()
                    : null,
                LookUpBlendShape = facialProp.TryGetProperty("lookUpBlendShape", out var luP) && luP.ValueKind == JsonValueKind.String
                    ? luP.GetString()
                    : null,
                LookDownBlendShape = facialProp.TryGetProperty("lookDownBlendShape", out var ldP) && ldP.ValueKind == JsonValueKind.String
                    ? ldP.GetString()
                    : null
            };
            if (facialProp.TryGetProperty("visemeBlendShapes", out var vbP) && vbP.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>(15);
                foreach (var item in vbP.EnumerateArray())
                    list.Add(item.ValueKind == JsonValueKind.String ? (item.GetString() ?? string.Empty) : string.Empty);
                mapping.VisemeBlendShapes = list.ToArray();
            }
            scene.FacialMapping = mapping;
        }

        // 9. Portrait thumbnail (v3)
        var thumbEntry = zip.GetEntry("thumbnail.png");
        if (thumbEntry is not null)
        {
            using var ms = new MemoryStream();
            using (var es = thumbEntry.Open())
                es.CopyTo(ms);
            byte[] thumbBytes = ms.ToArray();
            if (thumbBytes.Length > 0)
                scene.ThumbnailImageBytes = thumbBytes;
        }

        return scene;
    }

    public static string CleanPartDisplayName(string? rawName, string fallback = "Mesh")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        string cleaned = rawName.Trim();
        while (cleaned.StartsWith('$'))
            cleaned = cleaned[1..];

        int lastDollar = cleaned.LastIndexOf('$');
        if (lastDollar > 0 && lastDollar < cleaned.Length - 1)
        {
            bool allDigits = true;
            for (int i = lastDollar + 1; i < cleaned.Length; i++)
            {
                if (!char.IsDigit(cleaned[i]))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
                cleaned = cleaned[..lastDollar];
        }

        cleaned = cleaned.Trim();
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static AvatarMeshPart ReadMeshBinary(
        ZipArchiveEntry entry,
        string name,
        int sourceNodeIndex,
        bool defaultActive,
        bool convertUnityLhToRh)
    {
        var part = new AvatarMeshPart
        {
            Name = name,
            SourceNodeIndex = sourceNodeIndex,
            DefaultActive = defaultActive
        };

        using var s = entry.Open();
        using var br = new BinaryReader(s, Encoding.UTF8, leaveOpen: false);

        int magic = br.ReadInt32();
        if (magic != BinaryMagic)
            throw new InvalidDataException($"Corrupt mesh binary '{entry.FullName}' (unexpected magic 0x{magic:X8}).");

        int version = br.ReadInt32();
        if (version != 1 && version != 2)
            throw new InvalidDataException($"Unsupported mesh binary version {version} in '{entry.FullName}'.");

        bool verticesPreBaked = true;
        bool hasNormalDeltas = false;
        if (version >= 2)
        {
            byte meshFlags = br.ReadByte();
            verticesPreBaked = (meshFlags & 0x01) != 0;
            hasNormalDeltas = (meshFlags & 0x02) != 0;
        }
        part.BlendShapesPreBakedIntoVertices = verticesPreBaked;

        int vertexCount = br.ReadInt32();
        part.Vertices.Capacity = vertexCount;
        for (int i = 0; i < vertexCount; i++)
        {
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var nrm = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var uv = new Vector2(br.ReadSingle(), br.ReadSingle());
            int b0 = br.ReadInt32();
            int b1 = br.ReadInt32();
            int b2 = br.ReadInt32();
            int b3 = br.ReadInt32();
            float w0 = br.ReadSingle();
            float w1 = br.ReadSingle();
            float w2 = br.ReadSingle();
            float w3 = br.ReadSingle();

            if (convertUnityLhToRh)
            {
                pos = SourceMath.UnityPositionToRh(pos);
                nrm = SourceMath.UnityPositionToRh(nrm);
            }

            part.Vertices.Add(new AvatarVertex
            {
                Position = pos,
                Normal = nrm,
                Uv = uv,
                Weights = new BoneWeight4
                {
                    Bone0 = b0, Bone1 = b1, Bone2 = b2, Bone3 = b3,
                    Weight0 = w0, Weight1 = w1, Weight2 = w2, Weight3 = w3
                }
            });
        }

        // Flip triangle winding when mirroring X from Unity LH -> RH
        if (convertUnityLhToRh)
        {
            for (int t = 0; t + 2 < part.Vertices.Count; t += 3)
            {
                (part.Vertices[t + 1], part.Vertices[t + 2]) = (part.Vertices[t + 2], part.Vertices[t + 1]);
            }
        }

        int subMeshCount = br.ReadInt32();
        for (int i = 0; i < subMeshCount; i++)
        {
            part.SubMeshes.Add(new AvatarSubMesh
            {
                MaterialIndex = br.ReadInt32(),
                StartVertex = br.ReadInt32(),
                VertexCount = br.ReadInt32()
            });
        }

        int bsCount = br.ReadInt32();
        for (int i = 0; i < bsCount; i++)
        {
            string bsName = br.ReadString();
            float appliedWeight = br.ReadSingle();
            int deltaCount = br.ReadInt32();
            int[] indices = new int[deltaCount];
            var deltas = new Vector3[deltaCount];
            var normalDeltas = hasNormalDeltas ? new Vector3[deltaCount] : [];
            for (int j = 0; j < deltaCount; j++)
            {
                int vi = br.ReadInt32();
                if (convertUnityLhToRh)
                {
                    int mod = vi % 3;
                    if (mod == 1) vi += 1;
                    else if (mod == 2) vi -= 1;
                }
                var d = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                if (convertUnityLhToRh)
                    d = SourceMath.UnityPositionToRh(d);
                indices[j] = vi;
                deltas[j] = d;

                if (hasNormalDeltas)
                {
                    var dn = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    if (convertUnityLhToRh)
                        dn = SourceMath.UnityPositionToRh(dn);
                    normalDeltas[j] = dn;
                }
            }

            part.BlendShapes.Add(new AvatarBlendShapeChannel
            {
                Name = bsName,
                AppliedWeight = appliedWeight,
                VertexIndices = indices,
                PositionDeltas = deltas,
                NormalDeltas = normalDeltas
            });
        }

        // If vertices were not already pre-baked by Unity BakeMesh, apply all non-zero AppliedWeight deltas now.
        if (!part.BlendShapesPreBakedIntoVertices)
        {
            part.BakeInitialBlendShapes();
        }

        return part;
    }

    private static HumanoidBone ParseUnityHumanoidBoneName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return HumanoidBone.None;
        return Enum.TryParse<HumanoidBone>(name, ignoreCase: true, out var role)
            ? role
            : HumanoidBone.None;
    }

    private static MaterialAlphaMode ParseAlphaMode(string alphaModeStr, bool forceAlphaTest)
    {
        if (!string.IsNullOrWhiteSpace(alphaModeStr))
        {
            if (string.Equals(alphaModeStr, "Cutout", StringComparison.OrdinalIgnoreCase))
                return MaterialAlphaMode.Cutout;
            if (string.Equals(alphaModeStr, "Translucent", StringComparison.OrdinalIgnoreCase))
                return MaterialAlphaMode.Translucent;
            if (string.Equals(alphaModeStr, "Opaque", StringComparison.OrdinalIgnoreCase))
                return MaterialAlphaMode.Opaque;
        }
        return forceAlphaTest ? MaterialAlphaMode.Cutout : MaterialAlphaMode.Opaque;
    }

    private static void ReadBool3(JsonElement elem, string propName, bool fallback, out bool x, out bool y, out bool z)
    {
        x = y = z = fallback;
        if (elem.TryGetProperty(propName, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() >= 3)
        {
            x = arr[0].ValueKind == JsonValueKind.True;
            y = arr[1].ValueKind == JsonValueKind.True;
            z = arr[2].ValueKind == JsonValueKind.True;
        }
    }

    private static void ReadIntList(JsonElement elem, string propName, List<int> target)
    {
        if (!elem.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number)
                target.Add(item.GetInt32());
        }
    }

    private static Vector3 ReadVec3(JsonElement elem, string propName, Vector3 fallback)
    {
        if (!elem.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 3)
            return fallback;
        return new Vector3(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle());
    }

    private static Vector4 ReadVec4(JsonElement elem, string propName, Vector4 fallback)
    {
        if (!elem.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 4)
            return fallback;
        return new Vector4(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), arr[3].GetSingle());
    }

    private static Quaternion ReadQuat(JsonElement elem, string propName, Quaternion fallback)
    {
        if (!elem.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 4)
            return fallback;
        var q = new Quaternion(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle(), arr[3].GetSingle());
        return q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : fallback;
    }
}
