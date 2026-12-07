using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Manikin.App;

/// <summary>
/// Encodes D3D11 textures to WPF BitmapSource or PNG bytes using WPF's built-in WIC imaging stack.
/// </summary>
internal static class WicPngCodec
{
    public static BitmapSource CreateBitmapSourceFromTexture(
        ID3D11Device device,
        ID3D11DeviceContext context,
        ID3D11Texture2D source,
        double dpi = 96.0,
        bool premultipliedAlpha = false)
    {
        Texture2DDescription desc = source.Description;
        var stagingDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        using ID3D11Texture2D staging = device.CreateTexture2D(stagingDesc);
        context.CopyResource(staging, source);

        MappedSubresource mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int w = (int)desc.Width;
            int h = (int)desc.Height;
            int srcStride = (int)mapped.RowPitch;
            int dstStride = w * 4;
            bool isBgra = desc.Format is Format.B8G8R8A8_UNorm or Format.B8G8R8A8_UNorm_SRgb or Format.B8G8R8A8_Typeless;

            byte[] pixels = new byte[dstStride * h];
            unsafe
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                fixed (byte* dstBase = pixels)
                {
                    if (isBgra)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + (nint)(y * srcStride),
                                dstBase + (nint)(y * dstStride),
                                dstStride,
                                dstStride);
                        }
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            byte* srcRow = srcBase + (nint)(y * srcStride);
                            byte* dstRow = dstBase + (nint)(y * dstStride);
                            for (int x = 0; x < w; x++)
                            {
                                int i = x * 4;
                                dstRow[i] = srcRow[i + 2];
                                dstRow[i + 1] = srcRow[i + 1];
                                dstRow[i + 2] = srcRow[i];
                                dstRow[i + 3] = srcRow[i + 3];
                            }
                        }
                    }
                }
            }

            var bmp = BitmapSource.Create(
                w,
                h,
                dpi,
                dpi,
                premultipliedAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgra32,
                null,
                pixels,
                dstStride);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    public static byte[] EncodeTextureToPng(
        ID3D11Device device,
        ID3D11DeviceContext context,
        ID3D11Texture2D source,
        bool premultipliedAlpha = false)
    {
        BitmapSource bmp = CreateBitmapSourceFromTexture(device, context, source, premultipliedAlpha: premultipliedAlpha);
        return EncodeBitmapSourceToPng(bmp);
    }

    public static byte[] EncodeBitmapSourceToPng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static BitmapSource? DecodePngToBitmapSource(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Converts an RGBA8888 pixel buffer directly into a frozen WPF <see cref="BitmapSource"/>
    /// (BGRA32) for zero-latency Portrait Studio 4-slot live previews.
    /// </summary>
    public static BitmapSource CreateBitmapSourceFromRgba(byte[] rgba, int width, int height, double dpi = 96.0)
    {
        byte[] bgra = new byte[width * height * 4];
        for (int i = 0; i + 3 < bgra.Length && i + 3 < rgba.Length; i += 4)
        {
            bgra[i + 0] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i + 0];
            bgra[i + 3] = rgba[i + 3];
        }

        var bmp = BitmapSource.Create(
            width,
            height,
            dpi,
            dpi,
            PixelFormats.Bgra32,
            null,
            bgra,
            width * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Decodes any WIC-supported local image file (.png, .jpg, .jpeg, .webp, .bmp, .gif)
    /// and returns normalized PNG bytes consumable by Core <see cref="Manikin.Core.Formats.VtfWriter"/>.
    /// </summary>
    public static byte[]? ConvertImageFileToPngBytes(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            using var fs = File.OpenRead(filePath);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;
            return EncodeBitmapSourceToPng(decoder.Frames[0]);
        }
        catch
        {
            return null;
        }
    }
}
