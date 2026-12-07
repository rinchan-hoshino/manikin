using System.Diagnostics;
using System.Numerics;
using Manikin.Core.Importers;
using Manikin.Core.Models;
using Manikin.Core.Pipeline;
using Xunit;

namespace Manikin.Tests;

public class ManikinV9CoreFixTests
{
    [Fact]
    public void MaterialClassification_PlumFaceRenderQueue2000_ClassifiesAsCutout_AndOyGlassAsTranslucent()
    {
        // 1. Plum_Face.mat: Hidden/lilToonTransparentOutline, renderQueue = 2000, _ZWrite = 1,
        //    _TransparentMode = 0, _AlphaMaskMode = 1, _Cutoff = 0.001, _DstBlend = 10, baseColor.a = 1.0
        //    Baked texture: 92.7% solid skin (1.0), 5.4% eye holes (0.0), 1.67% AA border (0.5)
        float[] faceAlphas = new float[10000];
        for (int i = 0; i < 9270; i++) faceAlphas[i] = 1.0f;
        for (int i = 9270; i < 9810; i++) faceAlphas[i] = 0.0f;
        for (int i = 9810; i < 10000; i++) faceAlphas[i] = 0.5f;

        var plumFace = new UnityMaterialAlphaClassifier.MaterialClassificationInput(
            ShaderName: "Hidden/lilToonTransparentOutline",
            RenderType: "TransparentCutout",
            RenderQueue: 2000,
            BaseColorAlpha: 1.0f,
            HasZWrite: true,
            ZWriteOn: true,
            HasTransparentMode: true,
            TransparentMode: 0f,
            DstBlend: 10,
            StdMode: -1,
            AlphaClip: false,
            Surface: -1,
            HasAlphaMask: true,
            ForceTranslucentSpecial: false,
            IsExplicitOpaqueShader: false);

        float faceCutoff = 0.001f;
        string faceMode = UnityMaterialAlphaClassifier.Classify(plumFace, faceAlphas, ref faceCutoff);
        Assert.Equal("Cutout", faceMode);
        Assert.True(faceCutoff >= 0.15f, $"Expected effective alphaCutoff >= 0.15 on _AlphaMask cutout, got {faceCutoff}");

        // 2. Even at renderQueue = 3000, opaque baseColor with _ZWrite = 1 & >=80% opaque OR _TransparentMode = 0
        //    classifies as Cutout (not Translucent)
        var rq3000ZWriteFace = plumFace with { RenderQueue = 3000 };
        float faceCutoff3000 = 0.001f;
        string faceMode3000 = UnityMaterialAlphaClassifier.Classify(rq3000ZWriteFace, faceAlphas, ref faceCutoff3000);
        Assert.Equal("Cutout", faceMode3000);
        Assert.True(faceCutoff3000 >= 0.15f);

        // 3. oy_Glass (NYAHOLIC_Glasses): renderQueue = 3000, baseColor.a = 0.22, forceTranslucentSpecial = true
        var oyGlass = new UnityMaterialAlphaClassifier.MaterialClassificationInput(
            ShaderName: "Shader Forge/oy_Glass",
            RenderType: "Transparent",
            RenderQueue: 3000,
            BaseColorAlpha: 0.22f,
            HasZWrite: true,
            ZWriteOn: false,
            HasTransparentMode: false,
            TransparentMode: -1f,
            DstBlend: 10,
            StdMode: -1,
            AlphaClip: false,
            Surface: -1,
            HasAlphaMask: false,
            ForceTranslucentSpecial: true,
            IsExplicitOpaqueShader: false);

        float glassCutoff = 0.5f;
        string glassMode = UnityMaterialAlphaClassifier.Classify(oyGlass, [], ref glassCutoff);
        Assert.Equal("Translucent", glassMode);

        // 4. Genuine semi-transparent non-special material at renderQueue = 3000, baseColor.a = 0.22
        var semiOverlay = oyGlass with { ShaderName = "Hidden/lilToonTransparent", ForceTranslucentSpecial = false };
        float semiCutoff = 0.5f;
        string semiMode = UnityMaterialAlphaClassifier.Classify(semiOverlay, [], ref semiCutoff);
        Assert.Equal("Translucent", semiMode);

        // 5. Bridge script contract check for v14
        Assert.Equal(23, UnityAutoBakeService.ExpectedBridgeVersion);
        string code = UnityAutoBakeService.LoadEmbeddedBridgeScript();
        Assert.Contains("public const int BridgeVersion = 23;", code);
        Assert.Contains("renderQueue < 2500", code);
        Assert.Contains("\"_ZWrite\"", code);
        Assert.Contains("\"_TransparentMode\"", code);
        Assert.Contains("\"_AlphaMaskMode\"", code);
    }
}
