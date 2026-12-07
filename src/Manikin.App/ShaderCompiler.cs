using System.Runtime.InteropServices;
using System.Text;

namespace Manikin.App;

/// <summary>
/// Minimal native HLSL compiler bridge using Windows built-in d3dcompiler_47.dll.
/// </summary>
internal static unsafe class ShaderCompiler
{
    private const uint D3DCompileOptimizationLevel3 = 1u << 15;

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int D3DCompile(
        byte* pSrcData,
        nuint srcDataSize,
        sbyte* pSourceName,
        void* pDefines,
        void* pInclude,
        sbyte* pEntrypoint,
        sbyte* pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    public static byte[] Compile(string hlslSource, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlslSource);
        byte[] entryBytes = Encoding.ASCII.GetBytes(entryPoint + "\0");
        byte[] targetBytes = Encoding.ASCII.GetBytes(target + "\0");
        byte[] nameBytes = Encoding.ASCII.GetBytes("manikin_shader.hlsl\0");

        nint codeBlob = nint.Zero;
        nint errorBlob = nint.Zero;
        try
        {
            int hr;
            fixed (byte* pSrc = srcBytes)
            fixed (byte* pEntry = entryBytes)
            fixed (byte* pTarget = targetBytes)
            fixed (byte* pName = nameBytes)
            {
                hr = D3DCompile(
                    pSrc,
                    (nuint)srcBytes.Length,
                    (sbyte*)pName,
                    null,
                    null,
                    (sbyte*)pEntry,
                    (sbyte*)pTarget,
                    D3DCompileOptimizationLevel3,
                    0,
                    out codeBlob,
                    out errorBlob);
            }

            if (hr < 0 || codeBlob == nint.Zero)
            {
                string errMsg = errorBlob != nint.Zero ? ReadBlobString(errorBlob) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({entryPoint} / {target}): {errMsg}");
            }

            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (codeBlob != nint.Zero) Marshal.Release(codeBlob);
            if (errorBlob != nint.Zero) Marshal.Release(errorBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blobPtr)
    {
        void** vtbl = *(void***)blobPtr;
        var getBufferPointer = (delegate* unmanaged[Stdcall]<nint, void*>)vtbl[3];
        var getBufferSize = (delegate* unmanaged[Stdcall]<nint, nuint>)vtbl[4];

        void* data = getBufferPointer(blobPtr);
        nuint size = getBufferSize(blobPtr);
        byte[] result = new byte[(int)size];
        Marshal.Copy((nint)data, result, 0, result.Length);
        return result;
    }

    private static string ReadBlobString(nint blobPtr)
    {
        byte[] bytes = ReadBlobBytes(blobPtr);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0', '\r', '\n');
    }
}
