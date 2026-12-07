using System.Numerics;
using System.Runtime.InteropServices;
using Manikin.Core.Compiler;
using Manikin.Core.Formats;
using Manikin.Core.Models;
using Manikin.Core.SourceEngine;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Manikin.App;

/// <summary>
/// Direct3D 11 real-time 3D viewport renderer for retargeted VRChat avatars,
/// Source Engine 72-inch reference cage/skeleton, weapon_bone crosshair,
/// jigglebone anti-clip cone visualization, and offscreen VGUI portrait capture.
/// </summary>
internal sealed class Viewport3DRenderer : IDisposable
{
    private const string MeshShaderHlsl = """
        cbuffer MeshConstants : register(b0)
        {
            float4x4 WorldViewProj;
            float4x4 World;
            float4 CameraPos;
            float4 BaseColor;
            float4 Params;        // x = hasTexture, y = alphaTest, z = highlightMix, w = enableAnimeLightwarp
            float4 LightParams;   // x = outdoorSunlight2x, y = isWeaponMesh, z = unlitSelfIllum, w = alphaCutoff
            float4 MaterialFlags; // x = isCompiledVmt, y = hasLightwarpTex, z = isSelfIllum, w = isAdditive
        };

        Texture2D AlbedoTex : register(t0);
        Texture2D LightwarpTex : register(t1);
        SamplerState LinearSamp : register(s0);
        SamplerState ClampSamp : register(s1);

        struct VSIn
        {
            float3 Pos : POSITION;
            float3 Normal : NORMAL;
            float2 Uv : TEXCOORD0;
        };

        struct PSIn
        {
            float4 Pos : SV_POSITION;
            float3 WorldPos : TEXCOORD0;
            float3 WorldNormal : TEXCOORD1;
            float2 Uv : TEXCOORD2;
        };

        PSIn VSMain(VSIn input)
        {
            PSIn o;
            float4 wp = mul(float4(input.Pos, 1.0), World);
            o.Pos = mul(float4(input.Pos, 1.0), WorldViewProj);
            o.WorldPos = wp.xyz;
            o.WorldNormal = normalize(mul(input.Normal, (float3x3)World));
            // Core AvatarModels uses OpenGL UV (V=0 bottom), D3D11 textures are top-down
            o.Uv = float2(input.Uv.x, 1.0 - input.Uv.y);
            return o;
        }

        float3 SrgbToLinear(float3 c)
        {
            return pow(saturate(c), 2.2);
        }

        float3 LinearToSrgb(float3 c)
        {
            return pow(max(c, 0.0), 1.0 / 2.2);
        }

        float3 ApplyAlbedoHighlightRollOff(float3 srgb)
        {
            // Exact 1:1 match with VtfWriter.ApplyHighlightRollOffRgba:
            // Preserve darks/midtones (m <= 0.60) untouched; C1-smooth hue-preserving shoulder above 0.60 -> max ~0.765 (195/255).
            float3 sc = saturate(srgb);
            float m = max(sc.r, max(sc.g, sc.b));
            if (m <= 0.60)
            {
                return sc;
            }
            float x = (m - 0.60) / 0.40;
            float mOut = 0.60 + (0.40 * x) / (1.0 + 1.4242 * x);
            return sc * (mOut / m);
        }

        float3 SampleAnimeLightwarp2x(float halfLambert)
        {
            // Exact 1:1 match with VtfWriter.CreateAnimeLightwarpVtf():
            // t <= 0.18 -> RGB(58, 56, 60), smoothstep to RGB(66, 65, 64) at t = 1.0, scaled by Source 2.0x overbright.
            float t = saturate(halfLambert);
            float s = 0.0;
            if (t > 0.18)
            {
                float u = (t - 0.18) / (1.0 - 0.18);
                s = u * u * (3.0 - 2.0 * u);
            }
            float3 lwShadow = float3(58.0 / 255.0, 56.0 / 255.0, 60.0 / 255.0);
            float3 lwLit = float3(66.0 / 255.0, 65.0 / 255.0, 64.0 / 255.0);
            return lerp(lwShadow, lwLit, s) * 2.0;
        }

        float3 SampleMaterialLightwarp2x(float halfLambert)
        {
            if (MaterialFlags.y > 0.5)
            {
                return LightwarpTex.Sample(ClampSamp, float2(saturate(halfLambert), 0.5)).rgb * 2.0;
            }
            return SampleAnimeLightwarp2x(halfLambert);
        }

        float3 SoftShoulderRollOff(float3 lin)
        {
            // Gentle display tone-map preventing harsh display clipping while keeping [0..0.95] linear faithful.
            const float knee = 0.88;
            const float maxOut = 0.99;
            float3 over = max(lin - knee, 0.0);
            float3 span = maxOut - knee;
            float3 compressed = knee + span * (over / (over + span));
            return min(lin, knee) + (compressed - knee) * step(knee, lin);
        }

        float4 PSMain(PSIn input, bool isFrontFace : SV_IsFrontFace) : SV_TARGET
        {
            float4 albedo = BaseColor;
            if (Params.x > 0.5)
            {
                float4 tex = AlbedoTex.Sample(LinearSamp, input.Uv);
                albedo.rgb *= tex.rgb;
                albedo.a *= tex.a;
            }

            float cutoff = LightParams.w > 0.0005 ? LightParams.w : 0.42;
            if (Params.y > 0.5 && albedo.a < cutoff)
            {
                discard;
            }

            float3 n = normalize(input.WorldNormal);
            if (!isFrontFace) n = -n;

            float3 v = normalize(CameraPos.xyz - input.WorldPos);
            // Studio key light from front-upper-left (-Y is character forward, +Z is up)
            float3 keyDir = normalize(float3(-0.34, -0.82, 0.46));
            float3 fillDir = normalize(float3(0.58, 0.52, 0.62));
            bool isCompiledVmt = MaterialFlags.x > 0.5;
            bool useMaterialLightwarp = isCompiledVmt ? (MaterialFlags.y > 0.5) : (Params.w > 0.5);
            bool isSelfIllum = (MaterialFlags.z > 0.5) || (!isCompiledVmt && LightParams.z > 0.5);

            // Compiled VMT/VTF textures already have highlight roll-off baked into the VTF and $color2 baked into BaseColor.
            float3 effectiveAlbedoSrgb = (LightParams.y > 0.5 || isCompiledVmt) ? saturate(albedo.rgb) : ApplyAlbedoHighlightRollOff(albedo.rgb);
            float3 albedoLin = SrgbToLinear(effectiveAlbedoSrgb);
            float3 color2 = isCompiledVmt ? float3(1.0, 1.0, 1.0) : float3(0.94, 0.94, 0.94);

            float3 lit;
            if (LightParams.y > 0.5)
            {
                // Crisp metallic/gunmetal shading for mounted L4D2 weapon meshes
                float ndl = saturate(dot(n, keyDir));
                float3 h = normalize(keyDir + v);
                float spec = pow(saturate(dot(n, h)), 28.0) * 0.24;
                float rim = pow(1.0 - saturate(abs(dot(n, v))), 2.8) * 0.10;
                float fill = max(dot(n, fillDir), 0.0) * 0.16;
                float3 litLin = albedoLin * (0.28 + ndl * 0.62 + fill) + float3(0.75, 0.82, 0.92) * (spec + rim);
                lit = LinearToSrgb(SoftShoulderRollOff(litLin));
            }
            else if (isSelfIllum)
            {
                // Pure self-illuminated / UnlitGeneric output (BaseColor already carries VMT $color2 when compiled)
                lit = effectiveAlbedoSrgb * color2;
            }
            else if (LightParams.x > 0.5)
            {
                // Outdoor strong sunlight simulation matching L4D2 TUMTaRA sunny light_environment:
                // AmbientCube (~0.85) + Sun (~2.0) * 2x LightWarp (58..66), modulated by $color2
                float3 sunDir = normalize(float3(-0.38, -0.78, 0.50));
                float halfLambert = dot(n, sunDir) * 0.5 + 0.5;
                if (useMaterialLightwarp)
                {
                    float3 sourceLightwarp2x = SampleMaterialLightwarp2x(halfLambert);
                    float3 ambientCube = lerp(float3(0.76, 0.78, 0.84), float3(0.86, 0.88, 0.92), saturate(n.z * 0.5 + 0.5));
                    float3 sunContrib = float3(2.00, 1.97, 1.92) * sourceLightwarp2x;
                    float3 h = normalize(sunDir + v);
                    float phong = pow(saturate(dot(n, h)), 5.0) * 0.005;
                    float3 litLin = albedoLin * color2 * (ambientCube + sunContrib) + albedoLin * phong;
                    lit = LinearToSrgb(SoftShoulderRollOff(litLin));
                }
                else
                {
                    // Unclamped outdoor sun (for materials without $lightwarptexture)
                    float ndl = saturate(dot(n, sunDir));
                    lit = LinearToSrgb(SoftShoulderRollOff(albedoLin * color2 * (0.85 + ndl * 2.0)));
                }
            }
            else
            {
                // StudioIndoor: matches L4D2 indoor AmbientCube + gentle key light with per-material $lightwarptexture
                float halfLambert = dot(n, keyDir) * 0.5 + 0.5;
                float3 lighting;
                if (useMaterialLightwarp)
                {
                    float3 lightwarp2x = SampleMaterialLightwarp2x(halfLambert);
                    float3 ambientIndoor = lerp(float3(0.56, 0.58, 0.64), float3(0.64, 0.65, 0.68), saturate(n.z * 0.5 + 0.5));
                    float3 keyIndoor = float3(1.12, 1.11, 1.10) * lightwarp2x;
                    lighting = ambientIndoor + keyIndoor;
                }
                else
                {
                    lighting = lerp(float3(0.62, 0.64, 0.70), float3(1.08, 1.07, 1.06), halfLambert);
                }

                float fill = max(dot(n, fillDir), 0.0) * 0.07;
                float rim = pow(1.0 - saturate(abs(dot(n, v))), 3.8) * 0.025;

                float3 litLin = albedoLin * color2 * (lighting + float3(0.84, 0.90, 0.98) * fill) + float3(0.55, 0.78, 0.84) * rim;
                lit = LinearToSrgb(SoftShoulderRollOff(litLin));
            }
            if (Params.z > 0.001)
            {
                lit = lerp(lit, float3(0.18, 0.83, 0.75), Params.z * 0.18);
            }
            // Opaque & alpha-test passes write alpha=1.0 so transparent-background VGUI captures stay solid;
            // translucent pass (Params.y < -0.5) preserves albedo.a.
            float outAlpha = (Params.y < -0.5) ? albedo.a : 1.0;
            return float4(saturate(lit), outAlpha);
        }
        """;

    private const string LineShaderHlsl = """
        cbuffer LineConstants : register(b0)
        {
            float4x4 WorldViewProj;
        };

        struct VSIn
        {
            float3 Pos : POSITION;
            float4 Color : COLOR0;
        };

        struct PSIn
        {
            float4 Pos : SV_POSITION;
            float4 Color : COLOR0;
        };

        PSIn VSMain(VSIn input)
        {
            PSIn o;
            o.Pos = mul(float4(input.Pos, 1.0), WorldViewProj);
            o.Color = input.Color;
            return o;
        }

        float4 PSMain(PSIn input) : SV_TARGET
        {
            return input.Color;
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshConstantBuffer
    {
        public Matrix4x4 WorldViewProj;
        public Matrix4x4 World;
        public Vector4 CameraPos;
        public Vector4 BaseColor;
        public Vector4 Params;
        public Vector4 LightParams;
        public Vector4 MaterialFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LineConstantBuffer
    {
        public Matrix4x4 WorldViewProj;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LineVertex
    {
        public Vector3 Position;
        public Vector4 Color;

        public LineVertex(Vector3 pos, Vector4 color)
        {
            Position = pos;
            Color = color;
        }
    }

    private sealed class GpuMaterial : IDisposable
    {
        public string Name = string.Empty;
        public Vector4 BaseColor = Vector4.One;
        public bool HasTexture;
        public bool AlphaTest;
        public MaterialAlphaMode AlphaMode = MaterialAlphaMode.Opaque;
        public float AlphaCutoff = 0.5f;
        public int RenderQueue = -1;
        public MaterialCullMode CullMode = MaterialCullMode.Off;
        public bool IsTranslucent;
        public bool IsAdditive;
        public bool IsSelfIllum;
        public bool HasExplicitUnityMaterial;
        public bool IsCompiledVmt;
        public bool HasLightwarpTexture;
        public ID3D11Texture2D? Texture;
        public ID3D11ShaderResourceView? Srv;
        public ID3D11Texture2D? LightwarpTexture;
        public ID3D11ShaderResourceView? LightwarpSrv;

        public void Dispose()
        {
            LightwarpSrv?.Dispose();
            LightwarpTexture?.Dispose();
            Srv?.Dispose();
            Texture?.Dispose();
        }
    }

    private sealed class GpuAttachmentMesh : IDisposable
    {
        public ID3D11Buffer VertexBuffer = null!;
        public int VertexCount;
        public Vector4 TintColor = Vector4.One;

        public void Dispose()
        {
            VertexBuffer?.Dispose();
        }
    }

    private sealed class GpuMeshPart : IDisposable
    {
        public string Name = string.Empty;
        public int UploadedGeometryVersion;
        public PartExportMode DefaultExportMode = PartExportMode.AlwaysVisible;
        public ID3D11Buffer? VertexBuffer;
        public List<PreviewSubMesh> SubMeshes = [];
        public List<Vector3> SubMeshCentroids = [];

        public void Dispose()
        {
            VertexBuffer?.Dispose();
        }
    }

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;

    private readonly ID3D11VertexShader _meshVs;
    private readonly ID3D11PixelShader _meshPs;
    private readonly ID3D11InputLayout _meshLayout;
    private readonly ID3D11Buffer _meshCb;

    private readonly ID3D11VertexShader _lineVs;
    private readonly ID3D11PixelShader _linePs;
    private readonly ID3D11InputLayout _lineLayout;
    private readonly ID3D11Buffer _lineCb;

    private readonly ID3D11RasterizerState _meshRasterStateCullNone;
    private readonly ID3D11RasterizerState _meshRasterStateCullBack;
    private readonly ID3D11RasterizerState _meshRasterStateCullFront;
    private readonly ID3D11DepthStencilState _depthEnabledState;
    private readonly ID3D11DepthStencilState _depthReadOnlyState;
    private readonly ID3D11BlendState _alphaBlendState;
    private readonly ID3D11BlendState _additiveBlendState;
    private readonly ID3D11BlendState _opaqueBlendState;
    private readonly ID3D11SamplerState _linearSampler;
    private readonly ID3D11SamplerState _clampSampler;
    private readonly ID3D11Texture2D _whiteTexture;
    private readonly ID3D11ShaderResourceView _whiteSrv;

    // Main viewport MSAA -> resolved single-sample target
    private ID3D11Texture2D? _msaaColorTex;
    private ID3D11RenderTargetView? _msaaColorRtv;
    private ID3D11Texture2D? _depthTex;
    private ID3D11DepthStencilView? _depthDsv;
    private ID3D11Texture2D? _resolvedColorTex;
    private int _rtWidth;
    private int _rtHeight;
    private uint _msaaSamples = 1;

    // Uploaded avatar geometry
    private readonly List<GpuMeshPart> _gpuParts = [];
    private GpuMeshPart? _gpuViewmodelArms;
    private readonly Dictionary<int, GpuMaterial> _gpuMaterials = [];
    private int _uploadedMaterialRevision = -1;
    private int _uploadedGeometryRevision = -1;
    private int _uploadedPartGeometryRevision = -1;
    private int _uploadedPoseRevision = -1;
    private ID3D11Buffer? _weaponVb;
    private int _weaponVertexCount;
    private readonly List<GpuAttachmentMesh> _holsteredAttachments = [];

    // Dynamic line buffer
    private ID3D11Buffer? _lineVb;
    private int _lineVbCapacity;

    private static readonly Color4 ViewportBgColor = new(0x10 / 255f, 0x13 / 255f, 0x17 / 255f, 1.0f);
    private static readonly Color4 PortraitBgColor = new(0f, 0f, 0f, 0f);

    public ID3D11Texture2D? ResolvedColorTexture => _resolvedColorTex;
    public int RenderWidth => _rtWidth;
    public int RenderHeight => _rtHeight;

    public Viewport3DRenderer(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;

        uint quality = _device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, 4);
        _msaaSamples = quality > 0 ? 4u : 1u;

        byte[] meshVsBytes = ShaderCompiler.Compile(MeshShaderHlsl, "VSMain", "vs_5_0");
        byte[] meshPsBytes = ShaderCompiler.Compile(MeshShaderHlsl, "PSMain", "ps_5_0");
        _meshVs = _device.CreateVertexShader(meshVsBytes);
        _meshPs = _device.CreatePixelShader(meshPsBytes);
        _meshLayout = _device.CreateInputLayout(
            [
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
                new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0, InputClassification.PerVertexData, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0, InputClassification.PerVertexData, 0)
            ],
            meshVsBytes);
        _meshCb = _device.CreateBuffer((uint)Marshal.SizeOf<MeshConstantBuffer>(), BindFlags.ConstantBuffer);

        byte[] lineVsBytes = ShaderCompiler.Compile(LineShaderHlsl, "VSMain", "vs_5_0");
        byte[] linePsBytes = ShaderCompiler.Compile(LineShaderHlsl, "PSMain", "ps_5_0");
        _lineVs = _device.CreateVertexShader(lineVsBytes);
        _linePs = _device.CreatePixelShader(linePsBytes);
        _lineLayout = _device.CreateInputLayout(
            [
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0, InputClassification.PerVertexData, 0),
                new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 12, 0, InputClassification.PerVertexData, 0)
            ],
            lineVsBytes);
        _lineCb = _device.CreateBuffer((uint)Marshal.SizeOf<LineConstantBuffer>(), BindFlags.ConstantBuffer);

        // Source / RH preview triangles use CCW front-face winding under RH CreateLookAt * CreatePerspectiveFieldOfView.
        // Setting FrontCounterClockwise = true aligns D3D11 CullMode with Unity/Source semantics:
        //   MaterialCullMode.Off   -> CullNone  (double-sided)
        //   MaterialCullMode.Back  -> CullBack  (draw outer front faces only)
        //   MaterialCullMode.Front -> CullFront (inverted-hull outlines: cull front, draw back shell only)
        _meshRasterStateCullNone = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            FrontCounterClockwise = true,
            DepthClipEnable = true,
            MultisampleEnable = _msaaSamples > 1,
            AntialiasedLineEnable = true
        });
        _meshRasterStateCullBack = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.Back,
            FrontCounterClockwise = true,
            DepthClipEnable = true,
            MultisampleEnable = _msaaSamples > 1,
            AntialiasedLineEnable = true
        });
        _meshRasterStateCullFront = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.Front,
            FrontCounterClockwise = true,
            DepthClipEnable = true,
            MultisampleEnable = _msaaSamples > 1,
            AntialiasedLineEnable = true
        });

        _depthEnabledState = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = true,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc = ComparisonFunction.LessEqual
        });

        _depthReadOnlyState = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = true,
            DepthWriteMask = DepthWriteMask.Zero,
            DepthFunc = ComparisonFunction.LessEqual
        });

        var alphaBlendDesc = new BlendDescription();
        alphaBlendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _alphaBlendState = _device.CreateBlendState(alphaBlendDesc);

        var additiveBlendDesc = new BlendDescription();
        additiveBlendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha,
            DestinationBlend = Blend.One,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.One,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _additiveBlendState = _device.CreateBlendState(additiveBlendDesc);

        var opaqueDesc = new BlendDescription();
        opaqueDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = false,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        _opaqueBlendState = _device.CreateBlendState(opaqueDesc);

        _linearSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.Anisotropic,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            MaxAnisotropy = 8,
            MinLOD = 0,
            MaxLOD = float.MaxValue
        });

        _clampSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxAnisotropy = 1,
            MinLOD = 0,
            MaxLOD = float.MaxValue
        });

        // 1x1 white fallback texture
        uint whitePixel = 0xFFFFFFFFu;
        unsafe
        {
            var data = new SubresourceData(&whitePixel, 4, 4);
            _whiteTexture = _device.CreateTexture2D(
                new Texture2DDescription
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource
                },
                [data]);
        }
        _whiteSrv = _device.CreateShaderResourceView(_whiteTexture);
    }

    public void EnsureRenderTargetSize(int width, int height)
    {
        width = Math.Max(64, width);
        height = Math.Max(64, height);
        if (width == _rtWidth && height == _rtHeight && _resolvedColorTex is not null)
            return;

        DisposeRenderTargets();
        _rtWidth = width;
        _rtHeight = height;

        _msaaColorTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(_msaaSamples, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | (_msaaSamples == 1 ? BindFlags.ShaderResource : BindFlags.None)
        });
        _msaaColorRtv = _device.CreateRenderTargetView(_msaaColorTex);

        _depthTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D24_UNorm_S8_UInt,
            SampleDescription = new SampleDescription(_msaaSamples, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil
        });
        _depthDsv = _device.CreateDepthStencilView(_depthTex);

        if (_msaaSamples > 1)
        {
            _resolvedColorTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
            });
        }
        else
        {
            _resolvedColorTex = _msaaColorTex;
        }
    }

    public void SyncGeometryIfNeeded(WorkbenchState state)
    {
        if (state.PreviewData is null)
        {
            if (_gpuParts.Count > 0 || _gpuMaterials.Count > 0 || _weaponVb is not null) ClearUploadedGeometry();
            _uploadedMaterialRevision = -1;
            _uploadedGeometryRevision = -1;
            _uploadedPartGeometryRevision = -1;
            _uploadedPoseRevision = -1;
            return;
        }

        if (_uploadedMaterialRevision != state.MaterialRevision)
        {
            UploadMaterials(state.PreviewData.Materials);
            _uploadedMaterialRevision = state.MaterialRevision;
        }

        bool geometryChanged = _uploadedGeometryRevision != state.GeometryRevision;
        if (geometryChanged)
        {
            UploadAllParts(state.PreviewData);
            _uploadedGeometryRevision = state.GeometryRevision;
            _uploadedPartGeometryRevision = state.PartGeometryRevision;
            _uploadedPoseRevision = -1;
        }
        else if (_uploadedPartGeometryRevision != state.PartGeometryRevision)
        {
            SyncDirtyParts(state);
            _uploadedPartGeometryRevision = state.PartGeometryRevision;
        }

        if (_uploadedPoseRevision != state.PoseRevision)
        {
            SyncPosedVerticesAndWeapon(state);
            _uploadedPoseRevision = state.PoseRevision;
        }
    }

    public void RenderCustomView(
        WorkbenchState state,
        int pixelWidth,
        int pixelHeight,
        Vector3 target,
        float yaw,
        float pitch,
        float distance,
        float fovDeg = 36f,
        bool includeOverlays = false)
    {
        EnsureRenderTargetSize(pixelWidth, pixelHeight);
        SyncGeometryIfNeeded(state);

        float aspect = _rtWidth / (float)Math.Max(1, _rtHeight);
        Vector3 eye = ComputeOrbitCameraPosition(target, yaw, pitch, distance);
        Matrix4x4 view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitZ);
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * fovDeg / 180f, aspect, 0.5f, 1200.0f);
        Matrix4x4 viewProj = view * proj;

        RenderSceneToTarget(
            _msaaColorRtv!,
            _depthDsv!,
            _rtWidth,
            _rtHeight,
            ViewportBgColor,
            eye,
            viewProj,
            state,
            includeOverlays);

        if (_msaaSamples > 1 && _resolvedColorTex is not null && _msaaColorTex is not null)
        {
            _context.ResolveSubresource(_resolvedColorTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
        }
    }

    public void RenderViewport(WorkbenchState state, int pixelWidth, int pixelHeight)
    {
        EnsureRenderTargetSize(pixelWidth, pixelHeight);
        SyncGeometryIfNeeded(state);

        float aspect = _rtWidth / (float)Math.Max(1, _rtHeight);
        bool useGame1PCamera =
            state.ActivePreset == CameraPreset.FirstPersonArms &&
            state.UseGame1PCamera &&
            (state.IsCompiledVpkDirectMode || state.Options.GenerateFirstPersonArms) &&
            _gpuViewmodelArms is { VertexBuffer: not null };

        Vector3 eye;
        Matrix4x4 view;
        Matrix4x4 proj;
        if (useGame1PCamera)
        {
            var camSpec = state.ActiveViewmodelPreview?.CameraSpec ?? ViewmodelCameraSpec.DefaultL4d2;
            var (vmEye, vmTarget, vmUp) = camSpec.ToSourceCameraBasis();
            eye = vmEye;
            view = Matrix4x4.CreateLookAt(vmEye, vmTarget, vmUp);
            proj = Matrix4x4.CreatePerspectiveFieldOfView(
                MathF.PI * camSpec.VerticalFovDegrees / 180f,
                aspect,
                camSpec.NearPlane,
                camSpec.FarPlane);
        }
        else
        {
            eye = ComputeOrbitCameraPosition(state.CameraTarget, state.CameraYaw, state.CameraPitch, state.CameraDistance);
            view = Matrix4x4.CreateLookAt(eye, state.CameraTarget, Vector3.UnitZ);
            proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI * 38f / 180f, aspect, 0.5f, 1200.0f);
        }
        Matrix4x4 viewProj = view * proj;

        RenderSceneToTarget(
            _msaaColorRtv!,
            _depthDsv!,
            _rtWidth,
            _rtHeight,
            ViewportBgColor,
            eye,
            viewProj,
            state,
            includeOverlays: !useGame1PCamera,
            drawWeapon: true,
            forceFirstPersonArms: state.ActivePreset == CameraPreset.FirstPersonArms);

        if (_msaaSamples > 1 && _resolvedColorTex is not null && _msaaColorTex is not null)
        {
            _context.ResolveSubresource(_resolvedColorTex, 0, _msaaColorTex, 0, Format.B8G8R8A8_UNorm);
        }
    }

    /// <summary>
    /// Parameters for in-tool 3D Portrait Studio photography.
    /// </summary>
    internal readonly record struct Portrait3DCaptureRequest(
        PortraitCameraFramingPreset FramingPreset = PortraitCameraFramingPreset.StandardBust,
        bool IncludeCurrentPoseAndExpression = false,
        float YawOffsetDeg = 0f,
        float PitchOffsetDeg = 0f,
        float ExtraZoom = 1.0f);

    /// <summary>
    /// Renders a clean 512x512 1:1 transparent-background BindPose bust offscreen
    /// for automatic L4D2 VGUI panel (128x128), incap (256x128), lobby/select (256x256), and addonimage generation.
    /// </summary>
    public byte[]? RenderVguiPortraitPng(WorkbenchState state, int width = 512, int height = 512)
        => RenderVguiPortraitPng(state, new Portrait3DCaptureRequest(), width, height);

    /// <summary>
    /// Renders a 512x512 supersampled transparent-background 3D studio portrait with selectable
    /// framing preset (StandardBust / HeadCloseUp / ThreeQuarterPortrait / CurrentViewport)
    /// and optional live facial expression &amp; pose preservation.
    /// </summary>
    public byte[]? RenderVguiPortraitPng(WorkbenchState state, Portrait3DCaptureRequest request, int width = 512, int height = 512)
    {
        if (state.PreviewData is null) return null;
        SyncGeometryIfNeeded(state);

        using var msaaTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(_msaaSamples, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget
        });
        using var rtv = _device.CreateRenderTargetView(msaaTex);

        using var depthTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D24_UNorm_S8_UInt,
            SampleDescription = new SampleDescription(_msaaSamples, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil
        });
        using var dsv = _device.CreateDepthStencilView(depthTex);

        using var resolvedTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        });

        Vector3 target;
        float yaw;
        float pitch;
        float distance;
        float fovDeg;

        if (request.FramingPreset == PortraitCameraFramingPreset.CurrentViewport)
        {
            target = state.CameraTarget;
            yaw = state.CameraYaw;
            pitch = state.CameraPitch;
            distance = Math.Clamp(state.CameraDistance / Math.Clamp(request.ExtraZoom, 0.5f, 2.5f), 8f, 260f);
            fovDeg = 32f;
        }
        else
        {
            var frame = VguiPortraitFraming.ComputeBindPoseFrame(
                state.PreviewData,
                state.Options.PartModes,
                width,
                height,
                VguiPortraitFraming.DefaultFovDeg);
            fovDeg = frame.FovDeg;
            float extraZoom = Math.Clamp(request.ExtraZoom, 0.5f, 2.5f);
            float yawOffsetRad = request.YawOffsetDeg * (MathF.PI / 180f);
            float pitchOffsetRad = request.PitchOffsetDeg * (MathF.PI / 180f);

            switch (request.FramingPreset)
            {
                case PortraitCameraFramingPreset.HeadCloseUp:
                    target = frame.Target + new Vector3(0f, 0f, 1.35f);
                    yaw = 0.06f + yawOffsetRad;
                    pitch = 0.01f + pitchOffsetRad;
                    distance = (frame.Distance * 0.68f) / extraZoom;
                    break;

                case PortraitCameraFramingPreset.ThreeQuarterPortrait:
                    target = frame.Target;
                    yaw = 0.46f + yawOffsetRad;
                    pitch = 0.04f + pitchOffsetRad;
                    distance = (frame.Distance * 0.96f) / extraZoom;
                    break;

                default: // StandardBust
                    target = frame.Target;
                    yaw = 0.14f + yawOffsetRad;
                    pitch = 0.02f + pitchOffsetRad;
                    distance = frame.Distance / extraZoom;
                    break;
            }
        }

        float fovRad = MathF.PI * fovDeg / 180f;
        Vector3 eye = ComputeOrbitCameraPosition(target, yaw, pitch, distance);
        Matrix4x4 view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitZ);
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(fovRad, width / (float)height, 1.0f, 600.0f);
        Matrix4x4 viewProj = view * proj;

        bool temporarilySwappedToBindPose =
            !request.IncludeCurrentPoseAndExpression &&
            (state.ActiveEvaluatedPose is not null || state.ActiveExpression != FacialExpressionPreset.None);
        if (temporarilySwappedToBindPose)
        {
            UploadBindPoseVertices(state.PreviewData, applyExpression: false, state);
        }

        try
        {
            RenderSceneToTarget(
                rtv,
                dsv,
                width,
                height,
                PortraitBgColor,
                eye,
                viewProj,
                state,
                includeOverlays: false,
                drawWeapon: false);
        }
        finally
        {
            if (temporarilySwappedToBindPose)
            {
                SyncPosedVerticesAndWeapon(state);
            }
        }

        if (_msaaSamples > 1)
        {
            _context.ResolveSubresource(resolvedTex, 0, msaaTex, 0, Format.B8G8R8A8_UNorm);
        }
        else
        {
            _context.CopyResource(resolvedTex, msaaTex);
        }

        return WicPngCodec.EncodeTextureToPng(_device, _context, resolvedTex, premultipliedAlpha: true);
    }

    private void RenderSceneToTarget(
        ID3D11RenderTargetView rtv,
        ID3D11DepthStencilView dsv,
        int width,
        int height,
        Color4 clearColor,
        Vector3 cameraPos,
        Matrix4x4 viewProj,
        WorkbenchState state,
        bool includeOverlays,
        bool drawWeapon = true,
        bool? forceFirstPersonArms = null)
    {
        _context.OMSetRenderTargets(rtv, dsv);
        _context.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        _context.ClearRenderTargetView(rtv, clearColor);
        _context.ClearDepthStencilView(dsv, DepthStencilClearFlags.Depth | DepthStencilClearFlags.Stencil, 1.0f, 0);

        Matrix4x4 wvpT = Matrix4x4.Transpose(viewProj);

        // 1. Background grid & reference cage (drawn first with depth write disabled or enabled)
        if (includeOverlays)
        {
            var bgLines = BuildFloorAndReferenceLines(state);
            DrawLines(bgLines, wvpT, depthReadOnly: false);
        }

        // 2. Shaded textured avatar meshes (Source 3-pass: Pass 1 Opaque -> Pass 2 $alphatest -> Weapons -> Pass 3 $translucent / $additive)
        bool showViewmodelArms =
            (forceFirstPersonArms ?? (includeOverlays && state.ActivePreset == CameraPreset.FirstPersonArms)) &&
            (state.IsCompiledVpkDirectMode || state.Options.GenerateFirstPersonArms) &&
            _gpuViewmodelArms is { VertexBuffer: not null };

        if (_gpuParts.Count > 0 || showViewmodelArms)
        {
            _context.IASetInputLayout(_meshLayout);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_meshVs);
            _context.PSSetShader(_meshPs);
            _context.RSSetState(_meshRasterStateCullNone);
            _context.PSSetSampler(0, _linearSampler);
            _context.PSSetSampler(1, _clampSampler);

            // passKind: 0 = Opaque, 1 = AlphaTest ($alphatest), 2 = Translucent ($translucent / $additive)
            void DrawSubMesh(GpuMeshPart part, PreviewSubMesh sm, GpuMaterial? mat, int passKind)
            {
                // Exact 1:1 parity with ManikinConverter.cs VMT culling emission:
                // MaterialCullMode.Off (non-outline) -> double-sided ($nocull 1),
                // MaterialCullMode.Front -> front-face culled (inverted-hull outlines; skipped on SMD export),
                // MaterialCullMode.Back (or outline material) -> back-face culled.
                bool isOutline = mat is not null && mat.Name.Contains("outline", StringComparison.OrdinalIgnoreCase);
                ID3D11RasterizerState rasterState = (mat?.CullMode ?? MaterialCullMode.Off) switch
                {
                    MaterialCullMode.Back => _meshRasterStateCullBack,
                    MaterialCullMode.Front => _meshRasterStateCullFront,
                    _ => isOutline ? _meshRasterStateCullBack : _meshRasterStateCullNone
                };
                _context.RSSetState(rasterState);

                float alphaModeParam = passKind switch
                {
                    2 => -1f, // Translucent / Additive: preserve albedo.a
                    1 => 1f,  // AlphaTest: discard below cutoff, write alpha = 1.0
                    _ => 0f   // Opaque: no discard, write alpha = 1.0
                };

                var cb = new MeshConstantBuffer
                {
                    WorldViewProj = wvpT,
                    World = Matrix4x4.Identity,
                    CameraPos = new Vector4(cameraPos, 1f),
                    BaseColor = mat?.BaseColor ?? Vector4.One,
                    Params = new Vector4(
                        mat is { HasTexture: true } ? 1f : 0f,
                        alphaModeParam,
                        0f,
                        state.Options.EnableAnimeLightwarp ? 1f : 0f),
                    LightParams = new Vector4(
                        state.ActiveLighting == PreviewLightingMode.OutdoorSunlight ? 1f : 0f,
                        0f,
                        state.Options.UnlitSelfIllum ? 1f : 0f,
                        mat?.AlphaCutoff ?? 0.5f),
                    MaterialFlags = new Vector4(
                        mat is { IsCompiledVmt: true } ? 1f : 0f,
                        mat is { HasLightwarpTexture: true } ? 1f : 0f,
                        mat is { IsSelfIllum: true } ? 1f : 0f,
                        mat is { IsAdditive: true } ? 1f : 0f)
                };
                _context.UpdateSubresource(cb, _meshCb);
                _context.VSSetConstantBuffer(0, _meshCb);
                _context.PSSetConstantBuffer(0, _meshCb);
                _context.PSSetShaderResource(0, mat?.Srv ?? _whiteSrv);
                _context.PSSetShaderResource(1, mat?.LightwarpSrv ?? _whiteSrv);
                _context.Draw((uint)sm.VertexCount, (uint)sm.StartVertex);
            }

            void DrawMeshPass(int passKind)
            {
                bool translucentPass = passKind == 2;
                _context.OMSetDepthStencilState(translucentPass ? _depthReadOnlyState : _depthEnabledState);
                _context.OMSetBlendState(translucentPass ? _alphaBlendState : _opaqueBlendState);

                int partCount = showViewmodelArms ? 1 : _gpuParts.Count;

                if (translucentPass)
                {
                    var translucentDraws = new List<(GpuMeshPart Part, PreviewSubMesh SubMesh, GpuMaterial? Mat, int Queue, float ViewDepth, int PartIdx, int SubIdx)>();
                    for (int pIdx = 0; pIdx < partCount; pIdx++)
                    {
                        var part = showViewmodelArms ? _gpuViewmodelArms! : _gpuParts[pIdx];
                        if (!showViewmodelArms)
                        {
                            PartExportMode mode = part.DefaultExportMode;
                            if (state.Options.PartModes.TryGetValue(part.Name, out var configured))
                                mode = configured;

                            if (mode == PartExportMode.Hidden)
                                continue;
                        }

                        if (part.VertexBuffer is null)
                            continue;

                        for (int sIdx = 0; sIdx < part.SubMeshes.Count; sIdx++)
                        {
                            var sm = part.SubMeshes[sIdx];
                            if (sm.VertexCount <= 0) continue;

                            _gpuMaterials.TryGetValue(sm.MaterialIndex, out var mat);
                            bool isTranslucentOrAdditive = mat is not null && (mat.IsTranslucent || mat.IsAdditive);
                            if (!isTranslucentOrAdditive) continue;

                            int rq = mat!.RenderQueue >= 0 ? mat.RenderQueue : 3000;
                            Vector3 centroid = sIdx < part.SubMeshCentroids.Count ? part.SubMeshCentroids[sIdx] : Vector3.Zero;
                            Vector4 clip = Vector4.Transform(new Vector4(centroid, 1f), viewProj);
                            float viewDepth = clip.W > 1e-4f ? clip.W : Vector3.Distance(centroid, cameraPos);
                            translucentDraws.Add((part, sm, mat, rq, viewDepth, pIdx, sIdx));
                        }
                    }

                    // Sort translucent draws by RenderQueue ASC, then view-space depth DESC (back-to-front)
                    translucentDraws.Sort((a, b) =>
                    {
                        int cmp = a.Queue.CompareTo(b.Queue);
                        if (cmp != 0) return cmp;
                        cmp = b.ViewDepth.CompareTo(a.ViewDepth);
                        if (cmp != 0) return cmp;
                        cmp = a.PartIdx.CompareTo(b.PartIdx);
                        return cmp != 0 ? cmp : a.SubIdx.CompareTo(b.SubIdx);
                    });

                    ID3D11Buffer? lastVb = null;
                    bool? lastAdditive = null;
                    foreach (var item in translucentDraws)
                    {
                        bool isAdditive = item.Mat is { IsAdditive: true };
                        if (lastAdditive != isAdditive)
                        {
                            _context.OMSetBlendState(isAdditive ? _additiveBlendState : _alphaBlendState);
                            lastAdditive = isAdditive;
                        }
                        if (!ReferenceEquals(item.Part.VertexBuffer, lastVb))
                        {
                            _context.IASetVertexBuffer(0, item.Part.VertexBuffer!, (uint)Marshal.SizeOf<PreviewVertex>());
                            lastVb = item.Part.VertexBuffer;
                        }
                        DrawSubMesh(item.Part, item.SubMesh, item.Mat, passKind: 2);
                    }
                    return;
                }

                for (int pIdx = 0; pIdx < partCount; pIdx++)
                {
                    var part = showViewmodelArms ? _gpuViewmodelArms! : _gpuParts[pIdx];
                    if (!showViewmodelArms)
                    {
                        PartExportMode mode = part.DefaultExportMode;
                        if (state.Options.PartModes.TryGetValue(part.Name, out var configured))
                        {
                            mode = configured;
                        }

                        if (mode == PartExportMode.Hidden)
                            continue;
                    }

                    if (part.VertexBuffer is null)
                        continue;

                    bool vbBound = false;
                    foreach (var sm in part.SubMeshes)
                    {
                        if (sm.VertexCount <= 0) continue;

                        _gpuMaterials.TryGetValue(sm.MaterialIndex, out var mat);
                        bool isTranslucentOrAdditive = mat is not null && (mat.IsTranslucent || mat.IsAdditive);
                        if (isTranslucentOrAdditive) continue;

                        bool isAlphaTest = (mat is { IsCompiledVmt: true, AlphaTest: true }) ||
                                           (state.Options.EnableAlphaTestCutout && mat is { AlphaTest: true });
                        if ((passKind == 0 && isAlphaTest) || (passKind == 1 && !isAlphaTest))
                            continue;

                        if (!vbBound)
                        {
                            _context.IASetVertexBuffer(0, part.VertexBuffer, (uint)Marshal.SizeOf<PreviewVertex>());
                            vbBound = true;
                        }

                        DrawSubMesh(part, sm, mat, passKind);
                    }
                }
            }

            // Pass 1: Opaque (Blend OFF, DepthWrite ALL)
            DrawMeshPass(passKind: 0);
            // Pass 2: $alphatest Cutout (Blend OFF, DepthWrite ALL, clip(tex.a - ref))
            DrawMeshPass(passKind: 1);

            // 2b. Mounted L4D2 weapon mesh (3P held weapon OR 1P viewmodel weapon)
            if (drawWeapon && _weaponVb is not null && _weaponVertexCount > 0)
            {
                _context.RSSetState(_meshRasterStateCullNone);
                _context.OMSetDepthStencilState(_depthEnabledState);
                _context.OMSetBlendState(_opaqueBlendState);
                _context.IASetVertexBuffer(0, _weaponVb, (uint)Marshal.SizeOf<PreviewVertex>());
                var wcb = new MeshConstantBuffer
                {
                    WorldViewProj = wvpT,
                    World = Matrix4x4.Identity,
                    CameraPos = new Vector4(cameraPos, 1f),
                    BaseColor = state.ActiveWeaponTint,
                    Params = new Vector4(0f, 0f, 0f, 0f),
                    LightParams = new Vector4(
                        state.ActiveLighting == PreviewLightingMode.OutdoorSunlight ? 1f : 0f,
                        1f,
                        0f,
                        0f)
                };
                _context.UpdateSubresource(wcb, _meshCb);
                _context.VSSetConstantBuffer(0, _meshCb);
                _context.PSSetConstantBuffer(0, _meshCb);
                _context.PSSetShaderResource(0, _whiteSrv);
                _context.Draw((uint)_weaponVertexCount, 0);
            }

            // 2c. 3P holstered attachment props (pistol on R_Thigh, primary/medkit on Spine4, pills/molotov on waist)
            if (drawWeapon && !showViewmodelArms && state.ShowHolsteredAttachments && _holsteredAttachments.Count > 0)
            {
                _context.RSSetState(_meshRasterStateCullNone);
                _context.OMSetDepthStencilState(_depthEnabledState);
                _context.OMSetBlendState(_opaqueBlendState);
                _context.PSSetShaderResource(0, _whiteSrv);
                foreach (var att in _holsteredAttachments)
                {
                    if (att.VertexCount <= 0) continue;
                    _context.IASetVertexBuffer(0, att.VertexBuffer, (uint)Marshal.SizeOf<PreviewVertex>());
                    var acb = new MeshConstantBuffer
                    {
                        WorldViewProj = wvpT,
                        World = Matrix4x4.Identity,
                        CameraPos = new Vector4(cameraPos, 1f),
                        BaseColor = att.TintColor,
                        Params = new Vector4(0f, 0f, 0f, 0f),
                        LightParams = new Vector4(
                            state.ActiveLighting == PreviewLightingMode.OutdoorSunlight ? 1f : 0f,
                            1f,
                            0f,
                            0f)
                    };
                    _context.UpdateSubresource(acb, _meshCb);
                    _context.VSSetConstantBuffer(0, _meshCb);
                    _context.PSSetConstantBuffer(0, _meshCb);
                    _context.Draw((uint)att.VertexCount, 0);
                }
            }

            // Pass 3: $translucent (Blend SrcAlpha/InvSrcAlpha, DepthTest LessEqual, DepthWrite ZERO)
            DrawMeshPass(passKind: 2);
        }

        // 3. Foreground debug overlays (weapon_bone crosshair & jigglebone anti-clip cones)
        if (includeOverlays && state.ShowDebugOverlays && state.PreviewData is not null)
        {
            var fgLines = BuildForegroundGuideLines(state);
            if (fgLines.Count > 0)
            {
                DrawLines(fgLines, wvpT, depthReadOnly: true);
            }
        }

        _context.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);
    }

    private void DrawLines(List<LineVertex> lines, Matrix4x4 wvpTransposed, bool depthReadOnly)
    {
        if (lines.Count < 2) return;

        EnsureLineBufferCapacity(lines.Count);
        if (_lineVb is null) return;

        MappedSubresource mapped = _context.Map(_lineVb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            ReadOnlySpan<LineVertex> span = CollectionsMarshal.AsSpan(lines);
            unsafe
            {
                fixed (LineVertex* src = span)
                {
                    Buffer.MemoryCopy(src, (void*)mapped.DataPointer, _lineVbCapacity * Marshal.SizeOf<LineVertex>(), span.Length * Marshal.SizeOf<LineVertex>());
                }
            }
        }
        finally
        {
            _context.Unmap(_lineVb, 0);
        }

        var cb = new LineConstantBuffer { WorldViewProj = wvpTransposed };
        _context.UpdateSubresource(cb, _lineCb);

        _context.IASetInputLayout(_lineLayout);
        _context.IASetPrimitiveTopology(PrimitiveTopology.LineList);
        _context.IASetVertexBuffer(0, _lineVb, (uint)Marshal.SizeOf<LineVertex>());
        _context.VSSetShader(_lineVs);
        _context.PSSetShader(_linePs);
        _context.VSSetConstantBuffer(0, _lineCb);
        _context.RSSetState(_meshRasterStateCullNone);
        _context.OMSetDepthStencilState(depthReadOnly ? _depthReadOnlyState : _depthEnabledState);
        _context.OMSetBlendState(_alphaBlendState);
        _context.Draw((uint)lines.Count, 0);
    }

    private void EnsureLineBufferCapacity(int vertexCount)
    {
        if (_lineVb is not null && _lineVbCapacity >= vertexCount)
            return;

        _lineVb?.Dispose();
        _lineVbCapacity = Math.Max(vertexCount + 256, 2048);
        _lineVb = _device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(_lineVbCapacity * Marshal.SizeOf<LineVertex>()),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.VertexBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });
    }

    private static List<LineVertex> BuildFloorAndReferenceLines(WorkbenchState state)
    {
        var lines = new List<LineVertex>(1024);

        var minorGrid = new Vector4(0.14f, 0.18f, 0.24f, 0.65f);
        var majorGrid = new Vector4(0.20f, 0.26f, 0.35f, 0.85f);
        var axisX = new Vector4(0.55f, 0.26f, 0.28f, 0.75f);
        var axisY = new Vector4(0.20f, 0.62f, 0.56f, 0.75f);

        // Ground plane grid at Z = 0 (-48" .. +48", step 6")
        for (int i = -48; i <= 48; i += 6)
        {
            Vector4 cX = i == 0 ? axisY : (i % 24 == 0 ? majorGrid : minorGrid);
            Vector4 cY = i == 0 ? axisX : (i % 24 == 0 ? majorGrid : minorGrid);

            lines.Add(new LineVertex(new Vector3(i, -48f, 0f), cX));
            lines.Add(new LineVertex(new Vector3(i, 48f, 0f), cX));

            lines.Add(new LineVertex(new Vector3(-48f, i, 0f), cY));
            lines.Add(new LineVertex(new Vector3(48f, i, 0f), cY));
        }

        if (!state.ShowDebugOverlays)
            return lines;

        // Standard L4D2 72" Survivor BBox (-13..13, -13..13, 0..72)
        var cageColor = new Vector4(0.26f, 0.54f, 0.66f, 0.42f);
        var topRingColor = new Vector4(0.18f, 0.83f, 0.75f, 0.68f);
        AddWireBox(lines, new Vector3(-13f, -13f, 0f), new Vector3(13f, 13f, 72f), cageColor, topRingColor);

        // 64" Eye height subtle tick on left/right edges
        var eyeTickColor = new Vector4(0.26f, 0.54f, 0.66f, 0.55f);
        lines.Add(new LineVertex(new Vector3(-15f, 0f, 64f), eyeTickColor));
        lines.Add(new LineVertex(new Vector3(-13f, 0f, 64f), eyeTickColor));
        lines.Add(new LineVertex(new Vector3(13f, 0f, 64f), eyeTickColor));
        lines.Add(new LineVertex(new Vector3(15f, 0f, 64f), eyeTickColor));

        // 72" crown measurement tick
        lines.Add(new LineVertex(new Vector3(-16f, 0f, 72f), topRingColor));
        lines.Add(new LineVertex(new Vector3(-13f, 0f, 72f), topRingColor));
        lines.Add(new LineVertex(new Vector3(13f, 0f, 72f), topRingColor));
        lines.Add(new LineVertex(new Vector3(16f, 0f, 72f), topRingColor));

        // Target survivor reference skeleton (shoulders, spine, arms, legs)
        IReadOnlyList<PreviewBone> refBones = state.PreviewData is not null
            ? state.PreviewData.ReferenceBones
            : state.GetReferenceSkeletonForEmptyState();

        if (refBones.Count > 0)
        {
            var byId = new Dictionary<int, PreviewBone>(refBones.Count);
            foreach (var b in refBones) byId[b.Id] = b;

            var skelColor = new Vector4(0.28f, 0.66f, 0.82f, state.HasModel ? 0.46f : 0.65f);
            foreach (var b in refBones)
            {
                if (b.Name.Contains("Finger", StringComparison.OrdinalIgnoreCase) ||
                    b.Name.Contains("attachment", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (b.ParentId >= 0 && byId.TryGetValue(b.ParentId, out var parent))
                {
                    lines.Add(new LineVertex(parent.WorldPosition, skelColor));
                    lines.Add(new LineVertex(b.WorldPosition, skelColor));
                }
            }
        }

        return lines;
    }

    private static List<LineVertex> BuildForegroundGuideLines(WorkbenchState state)
    {
        var lines = new List<LineVertex>(512);
        var preview = state.PreviewData;
        if (preview is null) return lines;

        var byId = new Dictionary<int, PreviewBone>(preview.Bones.Count);
        foreach (var b in preview.Bones) byId[b.Id] = b;

        // 1. weapon_bone right-hand gun crosshair + aim vector (hidden while an actual weapon mesh is mounted)
        Vector3? weaponBonePos = state.ActiveWeaponMesh is null ? state.FindBonePos("ValveBiped.weapon_bone") : null;
        if (weaponBonePos.HasValue)
        {
            Vector3 p = weaponBonePos.Value;
            var amber = new Vector4(0.96f, 0.62f, 0.04f, 0.96f);
            var teal = new Vector4(0.18f, 0.83f, 0.75f, 0.92f);
            float r = 2.4f;

            // Crosshair axes
            lines.Add(new LineVertex(p - Vector3.UnitX * r, amber));
            lines.Add(new LineVertex(p + Vector3.UnitX * r, amber));
            lines.Add(new LineVertex(p - Vector3.UnitZ * r, amber));
            lines.Add(new LineVertex(p + Vector3.UnitZ * r, amber));
            lines.Add(new LineVertex(p - Vector3.UnitY * r, amber));
            lines.Add(new LineVertex(p + Vector3.UnitY * r, amber));

            // Forward barrel guide (-Y is character forward in Source)
            lines.Add(new LineVertex(p, teal));
            lines.Add(new LineVertex(p + new Vector3(0f, -8.5f, 0f), teal));
            // Small diamond around grip point
            lines.Add(new LineVertex(p + new Vector3(r * 0.7f, 0f, 0f), amber));
            lines.Add(new LineVertex(p + new Vector3(0f, 0f, r * 0.7f), amber));
            lines.Add(new LineVertex(p + new Vector3(0f, 0f, r * 0.7f), amber));
            lines.Add(new LineVertex(p + new Vector3(-r * 0.7f, 0f, 0f), amber));
            lines.Add(new LineVertex(p + new Vector3(-r * 0.7f, 0f, 0f), amber));
            lines.Add(new LineVertex(p + new Vector3(0f, 0f, -r * 0.7f), amber));
            lines.Add(new LineVertex(p + new Vector3(0f, 0f, -r * 0.7f), amber));
            lines.Add(new LineVertex(p + new Vector3(r * 0.7f, 0f, 0f), amber));
        }

        // 2. Jigglebone anti-clipping cones reflecting EnableJiggleBones & JiggleConeAngleDeg
        float coneDeg = state.Options.EnableJiggleBones ? state.Options.JiggleConeAngleDeg : 0f;
        if (coneDeg > 0.5f)
        {
            float coneRad = Math.Clamp(coneDeg, 1f, 35f) * MathF.PI / 180f;
            var coneColor = new Vector4(0.18f, 0.83f, 0.75f, 0.45f);
            int drawnCones = 0;

            foreach (var b in preview.Bones)
            {
                if (!b.IsJiggleBone) continue;
                // Only draw cones at chain roots (parent is not a jigglebone) so viewport stays clean
                if (b.ParentId >= 0 && byId.TryGetValue(b.ParentId, out var parent) && parent.IsJiggleBone)
                    continue;

                Vector3 axis = -Vector3.UnitZ;
                var child = preview.Bones.FirstOrDefault(c => c.ParentId == b.Id);
                if (child is not null)
                {
                    Vector3 d = child.WorldPosition - b.WorldPosition;
                    if (d.LengthSquared() > 0.05f) axis = Vector3.Normalize(d);
                }

                AddWireCone(lines, b.WorldPosition, axis, length: 6.5f, halfAngleRad: coneRad, segments: 8, coneColor);
                drawnCones++;
                if (drawnCones >= 14) break;
            }
        }

        return lines;
    }

    private static void AddWireBox(List<LineVertex> lines, Vector3 min, Vector3 max, Vector4 color, Vector4 topColor)
    {
        Vector3 p000 = new(min.X, min.Y, min.Z);
        Vector3 p100 = new(max.X, min.Y, min.Z);
        Vector3 p110 = new(max.X, max.Y, min.Z);
        Vector3 p010 = new(min.X, max.Y, min.Z);

        Vector3 p001 = new(min.X, min.Y, max.Z);
        Vector3 p101 = new(max.X, min.Y, max.Z);
        Vector3 p111 = new(max.X, max.Y, max.Z);
        Vector3 p011 = new(min.X, max.Y, max.Z);

        // Bottom ring
        AddSeg(lines, p000, p100, color);
        AddSeg(lines, p100, p110, color);
        AddSeg(lines, p110, p010, color);
        AddSeg(lines, p010, p000, color);

        // Top 72" ring
        AddSeg(lines, p001, p101, topColor);
        AddSeg(lines, p101, p111, topColor);
        AddSeg(lines, p111, p011, topColor);
        AddSeg(lines, p011, p001, topColor);

        // Vertical posts
        AddSeg(lines, p000, p001, color);
        AddSeg(lines, p100, p101, color);
        AddSeg(lines, p110, p111, color);
        AddSeg(lines, p010, p011, color);
    }

    private static void AddWireCone(
        List<LineVertex> lines,
        Vector3 apex,
        Vector3 axisDir,
        float length,
        float halfAngleRad,
        int segments,
        Vector4 color)
    {
        Vector3 up = MathF.Abs(Vector3.Dot(axisDir, Vector3.UnitZ)) > 0.92f ? Vector3.UnitX : Vector3.UnitZ;
        Vector3 u = Vector3.Normalize(Vector3.Cross(axisDir, up));
        Vector3 v = Vector3.Normalize(Vector3.Cross(axisDir, u));
        float radius = length * MathF.Tan(halfAngleRad);
        Vector3 baseCenter = apex + axisDir * length;

        Vector3 prev = Vector3.Zero;
        for (int i = 0; i <= segments; i++)
        {
            float a = i * (MathF.PI * 2f / segments);
            Vector3 rim = baseCenter + (u * MathF.Cos(a) + v * MathF.Sin(a)) * radius;
            if (i > 0)
            {
                AddSeg(lines, prev, rim, color);
            }
            if (i < segments && i % 2 == 0)
            {
                AddSeg(lines, apex, rim, color);
            }
            prev = rim;
        }
    }

    private static void AddSeg(List<LineVertex> lines, Vector3 a, Vector3 b, Vector4 color)
    {
        lines.Add(new LineVertex(a, color));
        lines.Add(new LineVertex(b, color));
    }

    private static Vector3 ComputeOrbitCameraPosition(Vector3 target, float yaw, float pitch, float distance)
    {
        float clampedPitch = Math.Clamp(pitch, -1.35f, 1.35f);
        float cosP = MathF.Cos(clampedPitch);
        float sinP = MathF.Sin(clampedPitch);
        // Avatar faces -Y, so yaw=0 places camera at (0, -distance, 0) looking towards +Y
        var offset = new Vector3(
            MathF.Sin(yaw) * cosP * distance,
            -MathF.Cos(yaw) * cosP * distance,
            sinP * distance);
        return target + offset;
    }

    private void UploadMaterials(IReadOnlyList<PreviewMaterial> materials)
    {
        ClearUploadedMaterials();

        foreach (var mat in materials)
        {
            Vector4 baseColor = mat.BaseColor;
            if (mat.HasExplicitUnityMaterial && mat.AlphaMode == MaterialAlphaMode.Opaque)
            {
                baseColor = new Vector4(baseColor.X, baseColor.Y, baseColor.Z, 1f);
            }
            else if (baseColor.W <= 0.005f)
            {
                // Explicit Translucent with alpha=0 (e.g. _Dummy) stays invisible;
                // legacy explicit Unity material falls back to clear glass (0.08);
                // uninitialized non-Unity colors fall back to opaque.
                float fallbackA = mat.HasExplicitUnityMaterial
                    ? (mat.AlphaMode == MaterialAlphaMode.Translucent ? 0f : 0.08f)
                    : 1f;
                baseColor = new Vector4(baseColor.X, baseColor.Y, baseColor.Z, fallbackA);
            }

            var vmt = mat.SourceVmt;
            bool isTranslucent = vmt is not null
                ? vmt.Translucent
                : (!(mat.HasExplicitUnityMaterial && mat.AlphaMode == MaterialAlphaMode.Opaque) &&
                   (mat.AlphaMode == MaterialAlphaMode.Translucent ||
                    baseColor.W < 0.98f ||
                    (!mat.HasExplicitUnityMaterial && mat.RenderQueue >= 2600)));

            bool alphaTest = vmt is not null
                ? (!isTranslucent && vmt.AlphaTest)
                : (!isTranslucent && (mat.AlphaMode == MaterialAlphaMode.Cutout || mat.ForceAlphaTest));

            float alphaCutoff = vmt is not null && vmt.AlphaTest
                ? Math.Clamp(vmt.AlphaTestReference <= 0.0005f ? 0.5f : vmt.AlphaTestReference, 0.005f, 0.98f)
                : (mat.AlphaCutoff <= 0.0005f ? 0.5f : Math.Clamp(mat.AlphaCutoff, 0.005f, 0.98f));

            MaterialCullMode cullMode = vmt is not null
                ? (vmt.NoCull ? MaterialCullMode.Off : MaterialCullMode.Back)
                : mat.CullMode;

            var gpuMat = new GpuMaterial
            {
                Name = mat.Name,
                BaseColor = baseColor,
                AlphaTest = alphaTest,
                AlphaMode = mat.AlphaMode,
                AlphaCutoff = alphaCutoff,
                RenderQueue = mat.RenderQueue,
                CullMode = cullMode,
                IsTranslucent = isTranslucent,
                IsAdditive = mat.IsAdditive || (vmt is not null && vmt.Additive),
                IsSelfIllum = mat.IsSelfIllum || (vmt is not null && (vmt.SelfIllum || vmt.Shader.Equals("UnlitGeneric", StringComparison.OrdinalIgnoreCase))),
                HasExplicitUnityMaterial = mat.HasExplicitUnityMaterial,
                IsCompiledVmt = mat.IsCompiledVmt || vmt is not null
            };

            byte[]? rgbaBytes = null;
            int texWidth = 0;
            int texHeight = 0;

            if (mat.DecodedRgbaBytes is { Length: > 0 } &&
                mat.TextureWidth > 0 &&
                mat.TextureHeight > 0 &&
                mat.DecodedRgbaBytes.Length >= mat.TextureWidth * mat.TextureHeight * 4)
            {
                rgbaBytes = mat.DecodedRgbaBytes;
                texWidth = mat.TextureWidth;
                texHeight = mat.TextureHeight;
            }
            else if (mat.EncodedTextureBytes is { Length: > 0 })
            {
                try
                {
                    var decoded = VtfWriter.DecodeToRgba(mat.EncodedTextureBytes);
                    if (decoded.Width > 0 && decoded.Height > 0 && decoded.RgbaBytes.Length >= decoded.Width * decoded.Height * 4)
                    {
                        rgbaBytes = decoded.RgbaBytes;
                        texWidth = decoded.Width;
                        texHeight = decoded.Height;
                    }
                }
                catch
                {
                    // Fall back to base color if an embedded texture is unreadable
                }
            }

            if (rgbaBytes is not null && texWidth > 0 && texHeight > 0)
            {
                try
                {
                    if (!gpuMat.IsTranslucent && !gpuMat.AlphaTest && !mat.HasExplicitUnityMaterial && vmt is null)
                    {
                        gpuMat.AlphaTest = DetectAlphaCutout(rgbaBytes);
                    }

                    var tex = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)texWidth,
                        Height = (uint)texHeight,
                        MipLevels = 0,
                        ArraySize = 1,
                        Format = Format.R8G8B8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                        MiscFlags = ResourceOptionFlags.GenerateMips
                    });

                    unsafe
                    {
                        fixed (byte* pData = rgbaBytes)
                        {
                            _context.UpdateSubresource(
                                tex,
                                0,
                                new Box(0, 0, 0, texWidth, texHeight, 1),
                                (nint)pData,
                                (uint)(texWidth * 4),
                                0);
                        }
                    }

                    var srv = _device.CreateShaderResourceView(tex);
                    _context.GenerateMips(srv);

                    gpuMat.Texture = tex;
                    gpuMat.Srv = srv;
                    gpuMat.HasTexture = true;
                }
                catch
                {
                    // Fall back to base color if an embedded texture is unreadable
                }
            }

            if (mat.LightwarpRgbaBytes is { Length: > 0 } lwBytes &&
                mat.LightwarpWidth > 0 &&
                mat.LightwarpHeight > 0 &&
                lwBytes.Length >= mat.LightwarpWidth * mat.LightwarpHeight * 4)
            {
                try
                {
                    unsafe
                    {
                        fixed (byte* pLw = lwBytes)
                        {
                            var lwData = new SubresourceData((nint)pLw, (uint)(mat.LightwarpWidth * 4), (uint)(mat.LightwarpWidth * mat.LightwarpHeight * 4));
                            var lwTex = _device.CreateTexture2D(
                                new Texture2DDescription
                                {
                                    Width = (uint)mat.LightwarpWidth,
                                    Height = (uint)mat.LightwarpHeight,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = Format.R8G8B8A8_UNorm,
                                    SampleDescription = new SampleDescription(1, 0),
                                    Usage = ResourceUsage.Immutable,
                                    BindFlags = BindFlags.ShaderResource
                                },
                                [lwData]);
                            gpuMat.LightwarpTexture = lwTex;
                            gpuMat.LightwarpSrv = _device.CreateShaderResourceView(lwTex);
                            gpuMat.HasLightwarpTexture = true;
                        }
                    }
                }
                catch
                {
                    // Fall back to analytic lightwarp if GPU upload fails
                }
            }

            _gpuMaterials[mat.Index] = gpuMat;
        }
    }

    private void UploadAllParts(AvatarPreviewData preview)
    {
        ClearUploadedPartsAndWeapon();

        foreach (var part in preview.Parts)
        {
            var gpuPart = new GpuMeshPart
            {
                Name = part.Name,
                UploadedGeometryVersion = part.GeometryVersion,
                DefaultExportMode = part.ExportMode,
                VertexBuffer = part.Vertices.Length > 0 ? CreateVertexBuffer(part.Vertices) : null
            };
            gpuPart.SubMeshes.AddRange(part.SubMeshes);
            PopulateSubMeshCentroids(gpuPart.SubMeshCentroids, part.Vertices, part.SubMeshes);
            _gpuParts.Add(gpuPart);
        }

        UploadViewmodelArmsPart(preview.ViewmodelArmsPart);
    }

    private void UploadViewmodelArmsPart(PreviewMeshPart? vmPart)
    {
        _gpuViewmodelArms?.Dispose();
        _gpuViewmodelArms = null;

        if (vmPart is null || vmPart.Vertices.Length == 0)
            return;

        var gpuVm = new GpuMeshPart
        {
            Name = vmPart.Name,
            UploadedGeometryVersion = vmPart.GeometryVersion,
            VertexBuffer = CreateVertexBuffer(vmPart.Vertices)
        };
        gpuVm.SubMeshes.AddRange(vmPart.SubMeshes);
        PopulateSubMeshCentroids(gpuVm.SubMeshCentroids, vmPart.Vertices, vmPart.SubMeshes);
        _gpuViewmodelArms = gpuVm;
    }

    private void SyncDirtyParts(WorkbenchState state)
    {
        var preview = state.PreviewData;
        if (preview is null) return;

        var gpuByName = new Dictionary<string, GpuMeshPart>(_gpuParts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var gp in _gpuParts)
            gpuByName.TryAdd(gp.Name, gp);

        var evaluated = state.ActiveEvaluatedPose;
        var retargeted = preview.RetargetedModel;
        Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>? retargetedByName = null;
        if (retargeted is not null &&
            (evaluated is not null || state.ActiveExpression != FacialExpressionPreset.None))
        {
            retargetedByName = new Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>(
                retargeted.MeshParts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var rp in retargeted.MeshParts)
                retargetedByName.TryAdd(rp.Name, rp);
        }

        foreach (var part in preview.Parts)
        {
            if (gpuByName.TryGetValue(part.Name, out var gpuPart))
            {
                if (gpuPart.UploadedGeometryVersion == part.GeometryVersion)
                    continue;

                gpuPart.VertexBuffer?.Dispose();
                gpuPart.VertexBuffer = BuildPartVertexBuffer(part, evaluated, retargetedByName, state, gpuPart.SubMeshCentroids);
                gpuPart.SubMeshes.Clear();
                gpuPart.SubMeshes.AddRange(part.SubMeshes);
                gpuPart.UploadedGeometryVersion = part.GeometryVersion;
            }
            else
            {
                var created = new GpuMeshPart
                {
                    Name = part.Name,
                    UploadedGeometryVersion = part.GeometryVersion
                };
                created.SubMeshes.AddRange(part.SubMeshes);
                created.VertexBuffer = BuildPartVertexBuffer(part, evaluated, retargetedByName, state, created.SubMeshCentroids);
                _gpuParts.Add(created);
            }
        }

        var vmPart = preview.ViewmodelArmsPart;
        if (vmPart is null || vmPart.Vertices.Length == 0)
        {
            _gpuViewmodelArms?.Dispose();
            _gpuViewmodelArms = null;
        }
        else if (_gpuViewmodelArms is null || _gpuViewmodelArms.UploadedGeometryVersion != vmPart.GeometryVersion)
        {
            UploadViewmodelArmsPart(vmPart);
        }
    }

    private ID3D11Buffer? BuildPartVertexBuffer(
        PreviewMeshPart part,
        EvaluatedSkeletonPose? evaluated,
        Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>? retargetedByName,
        WorkbenchState state,
        List<Vector3> outCentroids)
    {
        if (retargetedByName is not null &&
            retargetedByName.TryGetValue(part.Name, out var rp) &&
            rp.Vertices.Count > 0 &&
            (evaluated is not null || (state.ActiveExpression != FacialExpressionPreset.None && rp.FlexChannels.Count > 0)))
        {
            bool useLbs = state.PreviewData?.UseLinearBlendSkinning ?? false;
            var skinned = BuildDeformedAndSkinnedVertices(rp, evaluated, state.ActiveExpression, state.ExpressionWeight, useLbs);
            PopulateSubMeshCentroids(outCentroids, skinned, part.SubMeshes);
            return CreateVertexBuffer(skinned);
        }

        PopulateSubMeshCentroids(outCentroids, part.Vertices, part.SubMeshes);
        return part.Vertices.Length > 0 ? CreateVertexBuffer(part.Vertices) : null;
    }

    private static PreviewVertex[] BuildDeformedAndSkinnedVertices(
        Manikin.Core.Pipeline.RetargetedMeshPart rp,
        EvaluatedSkeletonPose? evaluated,
        FacialExpressionPreset expression,
        float expressionWeight,
        bool useLinearBlendSkinning = false)
    {
        DeformedFacialMesh? flex = (expression != FacialExpressionPreset.None && rp.FlexChannels.Count > 0)
            ? FacialFlexPreviewer.Evaluate(rp, expression, expressionWeight)
            : null;
        var skinMatrices = evaluated?.BoneSkinMatrices;
        var skinDqs = evaluated?.BoneSkinDualQuaternions;
        bool hasSkin = useLinearBlendSkinning
            ? skinMatrices is { Length: > 0 }
            : skinDqs is { Length: > 0 };
        var verts = new PreviewVertex[rp.Vertices.Count];

        for (int i = 0; i < rp.Vertices.Count; i++)
        {
            var rv = rp.Vertices[i];
            Vector3 basePos = flex is not null ? flex.Positions[i] : rv.Position;
            Vector3 baseNrm = flex is not null ? flex.Normals[i] : rv.Normal;

            if (hasSkin)
            {
                if (flex is not null)
                {
                    var tmp = new Manikin.Core.Pipeline.RetargetedVertex
                    {
                        Position = basePos,
                        Normal = baseNrm,
                        Uv = rv.Uv,
                        Bone0 = rv.Bone0,
                        Bone1 = rv.Bone1,
                        Bone2 = rv.Bone2,
                        Weight0 = rv.Weight0,
                        Weight1 = rv.Weight1,
                        Weight2 = rv.Weight2,
                        LinkCount = rv.LinkCount
                    };
                    var (pos, nrm) = SourcePoseEvaluator.SkinVertex(tmp, skinMatrices!, skinDqs!, useLinearBlendSkinning);
                    verts[i] = new PreviewVertex { Position = pos, Normal = nrm, Uv = rv.Uv };
                }
                else
                {
                    var (pos, nrm) = SourcePoseEvaluator.SkinVertex(rv, skinMatrices!, skinDqs!, useLinearBlendSkinning);
                    verts[i] = new PreviewVertex { Position = pos, Normal = nrm, Uv = rv.Uv };
                }
            }
            else
            {
                verts[i] = new PreviewVertex { Position = basePos, Normal = baseNrm, Uv = rv.Uv };
            }
        }

        return verts;
    }

    private static void PopulateSubMeshCentroids(
        List<Vector3> outCentroids,
        PreviewVertex[] vertices,
        IReadOnlyList<PreviewSubMesh> subMeshes)
    {
        outCentroids.Clear();
        for (int s = 0; s < subMeshes.Count; s++)
        {
            var sm = subMeshes[s];
            int start = Math.Clamp(sm.StartVertex, 0, vertices.Length);
            int end = Math.Clamp(start + sm.VertexCount, start, vertices.Length);
            int count = end - start;
            if (count <= 0)
            {
                outCentroids.Add(Vector3.Zero);
                continue;
            }

            Vector3 sum = Vector3.Zero;
            int step = Math.Max(1, count / 512);
            int sampled = 0;
            for (int i = start; i < end; i += step)
            {
                sum += vertices[i].Position;
                sampled++;
            }
            outCentroids.Add(sampled > 0 ? sum / sampled : Vector3.Zero);
        }
    }

    private static bool DetectAlphaCutout(byte[] rgba)
    {
        int total = rgba.Length / 4;
        if (total == 0) return false;
        int step = Math.Max(1, total / 8192);
        int transparent = 0;
        int sampled = 0;
        for (int i = 0; i < total; i += step)
        {
            sampled++;
            if (rgba[i * 4 + 3] < 180) transparent++;
        }
        return transparent > Math.Max(2, sampled / 250);
    }

    private void SyncPosedVerticesAndWeapon(WorkbenchState state)
    {
        _weaponVb?.Dispose();
        _weaponVb = null;
        _weaponVertexCount = 0;
        ClearHolsteredAttachments();

        var preview = state.PreviewData;
        if (preview is null) return;

        var retargeted = preview.RetargetedModel;

        // 1P Viewmodel mode: skin v_arms with Source Engine native 3-weight LBS (fallback DQS) + upload held 1P weapon mesh
        if (state.ActivePreset == CameraPreset.FirstPersonArms &&
            state.ActiveViewmodelPreview is { } vmEval)
        {
            if (_gpuViewmodelArms is not null &&
                retargeted?.ViewmodelArmsMesh is { Vertices.Count: > 0 } vmRetargeted &&
                (vmEval.ArmsBoneSkinMatrices.Length > 0 || vmEval.ArmsBoneSkinDualQuaternions.Length > 0))
            {
                bool useVmLbs = vmEval.ArmsBoneSkinMatrices.Length > 0;
                var skinMatrices = vmEval.ArmsBoneSkinMatrices;
                var skinDqs = vmEval.ArmsBoneSkinDualQuaternions;
                var skinnedVm = new PreviewVertex[vmRetargeted.Vertices.Count];
                for (int i = 0; i < vmRetargeted.Vertices.Count; i++)
                {
                    var rv = vmRetargeted.Vertices[i];
                    var (pos, nrm) = useVmLbs
                        ? SourcePoseEvaluator.SkinVertexLbs(rv, skinMatrices)
                        : SourcePoseEvaluator.SkinVertexDqs(rv, skinDqs);
                    skinnedVm[i] = new PreviewVertex
                    {
                        Position = pos,
                        Normal = nrm,
                        Uv = rv.Uv
                    };
                }

                _gpuViewmodelArms.VertexBuffer?.Dispose();
                _gpuViewmodelArms.VertexBuffer = CreateVertexBuffer(skinnedVm);
                PopulateSubMeshCentroids(_gpuViewmodelArms.SubMeshCentroids, skinnedVm, _gpuViewmodelArms.SubMeshes);
            }

            if (vmEval.WeaponMesh is { TriangleVertices.Count: > 0 })
            {
                var mounted1p = SourcePoseEvaluator.MountWeaponMesh(vmEval.WeaponMesh, vmEval.WeaponWorldTransform);
                if (mounted1p.Length > 0)
                {
                    _weaponVb = CreateWeaponVertexBuffer(mounted1p);
                    _weaponVertexCount = mounted1p.Length;
                }
            }
            return;
        }

        // 3P mode: skin avatar parts (with optional facial VTA flex deformation), held weapon, and holstered props
        var evaluated = state.ActiveEvaluatedPose;

        if (evaluated is not null && retargeted is not null)
        {
            var partByName = new Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>(
                retargeted.MeshParts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var rp in retargeted.MeshParts)
                partByName[rp.Name] = rp;

            bool useLbs = preview.UseLinearBlendSkinning;
            foreach (var gpuPart in _gpuParts)
            {
                if (!partByName.TryGetValue(gpuPart.Name, out var rp) || rp.Vertices.Count == 0)
                    continue;

                var skinned = BuildDeformedAndSkinnedVertices(rp, evaluated, state.ActiveExpression, state.ExpressionWeight, useLbs);
                gpuPart.VertexBuffer?.Dispose();
                gpuPart.VertexBuffer = CreateVertexBuffer(skinned);
                PopulateSubMeshCentroids(gpuPart.SubMeshCentroids, skinned, gpuPart.SubMeshes);
            }

            if (state.ActiveWeaponMesh is not null &&
                (evaluated.WorldByBoneName.TryGetValue(state.ActiveWeaponMesh.AttachmentBoneName, out var weaponWorld) ||
                 evaluated.TryGetWeaponBoneWorld(out weaponWorld)))
            {
                var mounted = SourcePoseEvaluator.MountWeaponMesh(state.ActiveWeaponMesh, weaponWorld);
                if (mounted.Length > 0)
                {
                    _weaponVb = CreateWeaponVertexBuffer(mounted);
                    _weaponVertexCount = mounted.Length;
                }
            }
        }
        else
        {
            // Restore bind-pose vertices (with active facial VTA expression if selected)
            UploadBindPoseVertices(preview, applyExpression: true, state);
        }

        // Upload holstered attachment meshes in 3P mode (both BindPose and animated poses)
        if (state.ShowHolsteredAttachments && state.ActiveHolsteredAttachments.Count > 0)
        {
            foreach (var att in state.ActiveHolsteredAttachments)
            {
                if (att.Mesh is not { TriangleVertices.Count: > 0 })
                    continue;

                var mounted = SourcePoseEvaluator.MountWeaponMesh(att.Mesh, att.WorldMatrix);
                if (mounted.Length == 0)
                    continue;

                _holsteredAttachments.Add(new GpuAttachmentMesh
                {
                    VertexBuffer = CreateWeaponVertexBuffer(mounted),
                    VertexCount = mounted.Length,
                    TintColor = GetAttachmentTint(att.Slot)
                });
            }
        }
    }

    private static Vector4 GetAttachmentTint(HolsteredAttachmentSlot slot) => slot switch
    {
        HolsteredAttachmentSlot.Pistol => new Vector4(0.36f, 0.39f, 0.45f, 1.0f),
        HolsteredAttachmentSlot.PrimaryRifle => new Vector4(0.28f, 0.31f, 0.36f, 1.0f),
        HolsteredAttachmentSlot.Medkit => new Vector4(0.84f, 0.24f, 0.22f, 1.0f),
        HolsteredAttachmentSlot.Pills => new Vector4(0.88f, 0.78f, 0.52f, 1.0f),
        HolsteredAttachmentSlot.Molotov => new Vector4(0.64f, 0.50f, 0.26f, 1.0f),
        _ => new Vector4(0.34f, 0.37f, 0.42f, 1.0f)
    };

    private ID3D11Buffer CreateWeaponVertexBuffer(SourceWeaponVertex[] mounted)
    {
        var weaponVerts = new PreviewVertex[mounted.Length];
        for (int i = 0; i < mounted.Length; i++)
        {
            weaponVerts[i] = new PreviewVertex
            {
                Position = mounted[i].Position,
                Normal = mounted[i].Normal,
                Uv = mounted[i].Uv
            };
        }
        return CreateVertexBuffer(weaponVerts);
    }

    private void ClearHolsteredAttachments()
    {
        foreach (var a in _holsteredAttachments) a.Dispose();
        _holsteredAttachments.Clear();
    }

    private void UploadBindPoseVertices(AvatarPreviewData preview, bool applyExpression = false, WorkbenchState? state = null)
    {
        var previewPartByName = new Dictionary<string, PreviewMeshPart>(
            preview.Parts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pp in preview.Parts)
            previewPartByName[pp.Name] = pp;

        Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>? retargetedByName = null;
        if (applyExpression &&
            state is not null &&
            state.ActiveExpression != FacialExpressionPreset.None &&
            preview.RetargetedModel is not null)
        {
            retargetedByName = new Dictionary<string, Manikin.Core.Pipeline.RetargetedMeshPart>(
                preview.RetargetedModel.MeshParts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var rp in preview.RetargetedModel.MeshParts)
                retargetedByName[rp.Name] = rp;
        }

        foreach (var gpuPart in _gpuParts)
        {
            if (retargetedByName is not null &&
                retargetedByName.TryGetValue(gpuPart.Name, out var rp) &&
                rp.Vertices.Count > 0 &&
                rp.FlexChannels.Count > 0)
            {
                var deformed = BuildDeformedAndSkinnedVertices(rp, null, state!.ActiveExpression, state.ExpressionWeight);
                gpuPart.VertexBuffer?.Dispose();
                gpuPart.VertexBuffer = CreateVertexBuffer(deformed);
                PopulateSubMeshCentroids(gpuPart.SubMeshCentroids, deformed, gpuPart.SubMeshes);
                continue;
            }

            if (!previewPartByName.TryGetValue(gpuPart.Name, out var pp) || pp.Vertices.Length == 0)
                continue;

            gpuPart.VertexBuffer?.Dispose();
            gpuPart.VertexBuffer = CreateVertexBuffer(pp.Vertices);
            PopulateSubMeshCentroids(gpuPart.SubMeshCentroids, pp.Vertices, gpuPart.SubMeshes);
        }
    }

    private ID3D11Buffer CreateVertexBuffer(PreviewVertex[] vertices)
    {
        unsafe
        {
            fixed (PreviewVertex* pVerts = vertices)
            {
                return _device.CreateBuffer(
                    new BufferDescription
                    {
                        ByteWidth = (uint)(vertices.Length * Marshal.SizeOf<PreviewVertex>()),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.VertexBuffer
                    },
                    new SubresourceData(pVerts));
            }
        }
    }

    private void ClearUploadedPartsAndWeapon()
    {
        foreach (var p in _gpuParts) p.Dispose();
        _gpuParts.Clear();
        _gpuViewmodelArms?.Dispose();
        _gpuViewmodelArms = null;
        _weaponVb?.Dispose();
        _weaponVb = null;
        _weaponVertexCount = 0;
        ClearHolsteredAttachments();
    }

    private void ClearUploadedMaterials()
    {
        foreach (var m in _gpuMaterials.Values) m.Dispose();
        _gpuMaterials.Clear();
    }

    private void ClearUploadedGeometry()
    {
        ClearUploadedPartsAndWeapon();
        ClearUploadedMaterials();
    }

    private void DisposeRenderTargets()
    {
        if (!ReferenceEquals(_resolvedColorTex, _msaaColorTex))
        {
            _resolvedColorTex?.Dispose();
        }
        _resolvedColorTex = null;
        _msaaColorRtv?.Dispose();
        _msaaColorRtv = null;
        _msaaColorTex?.Dispose();
        _msaaColorTex = null;
        _depthDsv?.Dispose();
        _depthDsv = null;
        _depthTex?.Dispose();
        _depthTex = null;
    }

    public void Dispose()
    {
        ClearUploadedGeometry();
        DisposeRenderTargets();
        _lineVb?.Dispose();
        _whiteSrv.Dispose();
        _whiteTexture.Dispose();
        _clampSampler.Dispose();
        _linearSampler.Dispose();
        _opaqueBlendState.Dispose();
        _additiveBlendState.Dispose();
        _alphaBlendState.Dispose();
        _depthReadOnlyState.Dispose();
        _depthEnabledState.Dispose();
        _meshRasterStateCullFront.Dispose();
        _meshRasterStateCullBack.Dispose();
        _meshRasterStateCullNone.Dispose();
        _lineCb.Dispose();
        _lineLayout.Dispose();
        _linePs.Dispose();
        _lineVs.Dispose();
        _meshCb.Dispose();
        _meshLayout.Dispose();
        _meshPs.Dispose();
        _meshVs.Dispose();
    }
}
