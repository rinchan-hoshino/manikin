using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Manikin.App;

/// <summary>
/// Standalone offscreen D3D11 rendering session used for headless VGUI portrait capture
/// and silent --verify-ui screenshot generation (zero visible windows, zero focus theft).
/// </summary>
internal sealed class OffscreenD3D11Session : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly Viewport3DRenderer _viewport;

    public OffscreenD3D11Session()
    {
        (_device, _context) = D3D11DeviceHelper.CreateDevice();
        _viewport = new Viewport3DRenderer(_device, _context);
    }

    public BitmapSource RenderViewportBitmap(WorkbenchState state, int pixelWidth, int pixelHeight, double dpi = 96.0)
    {
        int w = Math.Max(64, pixelWidth);
        int h = Math.Max(64, pixelHeight);
        _viewport.RenderViewport(state, w, h);
        return WicPngCodec.CreateBitmapSourceFromTexture(_device, _context, _viewport.ResolvedColorTexture!, dpi);
    }

    public BitmapSource RenderCustomViewBitmap(
        WorkbenchState state,
        int pixelWidth,
        int pixelHeight,
        Vector3 target,
        float yaw,
        float pitch,
        float distance,
        float fovDeg = 36f,
        bool includeOverlays = false,
        double dpi = 96.0)
    {
        int w = Math.Max(64, pixelWidth);
        int h = Math.Max(64, pixelHeight);
        _viewport.RenderCustomView(state, w, h, target, yaw, pitch, distance, fovDeg, includeOverlays);
        return WicPngCodec.CreateBitmapSourceFromTexture(_device, _context, _viewport.ResolvedColorTexture!, dpi);
    }

    public byte[]? CaptureVguiPortraitPng(WorkbenchState state)
    {
        return _viewport.RenderVguiPortraitPng(state);
    }

    public byte[]? CaptureCustomPortraitPng(WorkbenchState state, Viewport3DRenderer.Portrait3DCaptureRequest request)
    {
        return _viewport.RenderVguiPortraitPng(state, request);
    }

    public void Dispose()
    {
        _viewport.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}

internal static class D3D11DeviceHelper
{
    private static readonly FeatureLevel[] FeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0,
        FeatureLevel.Level_10_1,
        FeatureLevel.Level_10_0
    ];

    public static (ID3D11Device Device, ID3D11DeviceContext Context) CreateDevice()
    {
        const DeviceCreationFlags flags = DeviceCreationFlags.BgraSupport;
        if (D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                flags,
                FeatureLevels,
                out ID3D11Device? device,
                out ID3D11DeviceContext? context).Success &&
            device is not null &&
            context is not null)
        {
            return (device, context);
        }

        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Warp,
            flags,
            FeatureLevels,
            out device,
            out context);
        if (hr.Failure || device is null || context is null)
        {
            throw new InvalidOperationException($"Failed to create Direct3D 11 device (HRESULT 0x{hr.Code:X8}).");
        }

        return (device, context);
    }
}

/// <summary>
/// Native Win32 HwndHost child window hosting a Direct3D 11 MSAA 3D viewport with PerMonitorV2 DPI scaling,
/// on-demand CompositionTarget.Rendering presentation, orbit/pan/zoom input, and Win32 file drag-and-drop.
/// </summary>
internal sealed class D3D11ViewportHost : HwndHost
{
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_PAINT = 0x000F;
    private const int WM_SIZE = 0x0005;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_DROPFILES = 0x0233;

    private const string HostClassName = "Manikin_D3D11Host";
    private static bool _classRegistered;
    private static readonly WndProcDelegate DefProcRef = DefWindowProcW;

    private readonly WorkbenchState _state;
    private nint _hwnd;
    private int _pixelWidth = 640;
    private int _pixelHeight = 480;
    private double _dpiScale = 1.0;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private Viewport3DRenderer? _viewport;

    private bool _dirty = true;
    private bool _isSubscribed;
    private int _lastMatRev = -1;
    private int _lastGeomRev = -1;
    private int _lastPartGeomRev = -1;
    private int _lastPoseRev = -1;
    private int _lastVisRev = -1;
    private const long VguiPortraitDebounceMs = 250;
    private bool _orbitDragging;
    private bool _panDragging;
    private int _lastMouseX;
    private int _lastMouseY;

    public event Action<string>? FileDropped;
    public event Action? VguiPortraitUpdated;

    public D3D11ViewportHost(WorkbenchState state)
    {
        _state = state;
    }

    public void RequestRender()
    {
        _dirty = true;
    }

    public byte[]? CaptureVguiPortraitPng()
    {
        if (_viewport is null || !_state.HasModel) return null;
        return _viewport.RenderVguiPortraitPng(_state);
    }

    public byte[]? CaptureCustomPortraitPng(Viewport3DRenderer.Portrait3DCaptureRequest request)
    {
        if (_viewport is null || !_state.HasModel) return null;
        return _viewport.RenderVguiPortraitPng(_state, request);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClassRegistered();

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        _dpiScale = Math.Max(1.0, dpi.DpiScaleX);
        int initW = Math.Max(64, (int)Math.Round(Math.Max(ActualWidth, 640) * _dpiScale));
        int initH = Math.Max(64, (int)Math.Round(Math.Max(ActualHeight, 480) * _dpiScale));

        _hwnd = CreateWindowExW(
            0,
            HostClassName,
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0,
            0,
            initW,
            initH,
            hwndParent.Handle,
            nint.Zero,
            GetModuleHandleW(null),
            nint.Zero);

        if (_hwnd == nint.Zero)
        {
            throw new InvalidOperationException($"CreateWindowExW failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        DragAcceptFiles(_hwnd, true);
        InitializeD3D(_hwnd, initW, initH);

        if (!_isSubscribed)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _isSubscribed = true;
        }

        _dirty = true;
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_isSubscribed)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _isSubscribed = false;
        }

        DisposeD3D();

        if (hwnd.Handle != nint.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }
        _hwnd = nint.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = Math.Max(1.0, newDpi.DpiScaleX);
        SyncClientPixelSize();
        _dirty = true;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        SyncClientPixelSize();
        _dirty = true;
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return (nint)1;

            case WM_PAINT:
                _ = ValidateRect(hwnd, nint.Zero);
                _dirty = true;
                RenderIfNeeded(force: true);
                handled = true;
                return nint.Zero;

            case WM_SIZE:
                SyncClientPixelSize();
                _dirty = true;
                break;

            case WM_LBUTTONDOWN:
                if (_state.IsFirstPersonMode && _state.UseGame1PCamera)
                {
                    handled = true;
                    return nint.Zero;
                }
                _lastMouseX = GetLoWord(lParam);
                _lastMouseY = GetHiWord(lParam);
                _orbitDragging = true;
                SetFocus(hwnd);
                SetCapture(hwnd);
                handled = true;
                return nint.Zero;

            case WM_LBUTTONUP:
                if (_orbitDragging)
                {
                    _orbitDragging = false;
                    ReleaseCapture();
                    handled = true;
                    return nint.Zero;
                }
                break;

            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
                if (_state.IsFirstPersonMode && _state.UseGame1PCamera)
                {
                    handled = true;
                    return nint.Zero;
                }
                _lastMouseX = GetLoWord(lParam);
                _lastMouseY = GetHiWord(lParam);
                _panDragging = true;
                SetFocus(hwnd);
                SetCapture(hwnd);
                handled = true;
                return nint.Zero;

            case WM_RBUTTONUP:
            case WM_MBUTTONUP:
                if (_panDragging)
                {
                    _panDragging = false;
                    ReleaseCapture();
                    handled = true;
                    return nint.Zero;
                }
                break;

            case WM_MOUSEMOVE:
                if (_orbitDragging || _panDragging)
                {
                    int x = GetLoWord(lParam);
                    int y = GetHiWord(lParam);
                    float dx = (float)((x - _lastMouseX) / _dpiScale);
                    float dy = (float)((y - _lastMouseY) / _dpiScale);
                    _lastMouseX = x;
                    _lastMouseY = y;

                    if (_orbitDragging)
                    {
                        _state.CameraYaw -= dx * 0.0085f;
                        _state.CameraPitch = Math.Clamp(_state.CameraPitch + dy * 0.0075f, -1.25f, 1.25f);
                    }
                    else if (_panDragging)
                    {
                        float panScale = _state.CameraDistance * 0.0014f;
                        Vector3 right = new(MathF.Cos(_state.CameraYaw), MathF.Sin(_state.CameraYaw), 0f);
                        _state.CameraTarget -= right * (dx * panScale);
                        _state.CameraTarget += new Vector3(0f, 0f, dy * panScale);
                    }

                    _dirty = true;
                    handled = true;
                    return nint.Zero;
                }
                break;

            case WM_MOUSEWHEEL:
            {
                if (_state.IsFirstPersonMode && _state.UseGame1PCamera)
                {
                    handled = true;
                    return nint.Zero;
                }
                short wheelDelta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                if (wheelDelta != 0)
                {
                    float factor = wheelDelta > 0 ? 0.90f : 1.11f;
                    _state.CameraDistance = Math.Clamp(_state.CameraDistance * factor, 14f, 260f);
                    _dirty = true;
                }
                handled = true;
                return nint.Zero;
            }

            case WM_DROPFILES:
            {
                string? path = ExtractFirstDroppedFile(wParam);
                DragFinish(wParam);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    FileDropped?.Invoke(path);
                }
                handled = true;
                return nint.Zero;
            }
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        RenderIfNeeded(force: false);
    }

    private void RenderIfNeeded(bool force)
    {
        if (_device is null || _context is null || _swapChain is null || _viewport is null)
            return;

        if (_lastMatRev != _state.MaterialRevision ||
            _lastGeomRev != _state.GeometryRevision ||
            _lastPartGeomRev != _state.PartGeometryRevision ||
            _lastPoseRev != _state.PoseRevision ||
            _lastVisRev != _state.VisibilityRevision)
        {
            _lastMatRev = _state.MaterialRevision;
            _lastGeomRev = _state.GeometryRevision;
            _lastPartGeomRev = _state.PartGeometryRevision;
            _lastPoseRev = _state.PoseRevision;
            _lastVisRev = _state.VisibilityRevision;
            _dirty = true;
        }

        bool vguiDue = _state.VguiThumbnailDirty && _state.HasModel &&
                       (_state.AutoVguiPortraitPng is null ||
                        Environment.TickCount64 - _state.VguiThumbnailDirtyTicks >= VguiPortraitDebounceMs);

        if (!force && !_dirty && !vguiDue)
            return;

        bool renderMain = force || _dirty;
        _dirty = false;

        if (renderMain)
        {
            int w = Math.Max(64, _pixelWidth);
            int h = Math.Max(64, _pixelHeight);

            _viewport.RenderViewport(_state, w, h);

            using (ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0))
            {
                var resolved = _viewport.ResolvedColorTexture;
                if (resolved is not null)
                {
                    var bbDesc = backBuffer.Description;
                    var resDesc = resolved.Description;
                    if (bbDesc.Width == resDesc.Width && bbDesc.Height == resDesc.Height)
                    {
                        _context.CopyResource(backBuffer, resolved);
                    }
                    else
                    {
                        int copyW = (int)Math.Min(bbDesc.Width, resDesc.Width);
                        int copyH = (int)Math.Min(bbDesc.Height, resDesc.Height);
                        _context.CopySubresourceRegion(backBuffer, 0, 0, 0, 0, resolved, 0, new Vortice.Mathematics.Box(0, 0, 0, copyW, copyH, 1));
                    }
                }
            }

            _swapChain.Present(1, PresentFlags.None);
        }

        if (vguiDue)
        {
            _state.VguiThumbnailDirty = false;
            _state.AutoVguiPortraitPng = _viewport.RenderVguiPortraitPng(_state);
            VguiPortraitUpdated?.Invoke();
        }
    }

    private void InitializeD3D(nint hwnd, int width, int height)
    {
        (_device, _context) = D3D11DeviceHelper.CreateDevice();

        _pixelWidth = Math.Max(64, width);
        _pixelHeight = Math.Max(64, height);

        using IDXGIDevice dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        using IDXGIFactory2 factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_pixelWidth,
            Height = (uint)_pixelHeight,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore
        };

        try
        {
            _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, desc);
        }
        catch
        {
            desc.SwapEffect = SwapEffect.Discard;
            _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, desc);
        }

        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
        _viewport = new Viewport3DRenderer(_device, _context);
    }

    private void SyncClientPixelSize()
    {
        if (_hwnd == nint.Zero || _swapChain is null || _context is null)
            return;

        if (!GetClientRect(_hwnd, out RECT rc))
            return;

        int w = Math.Max(64, rc.Right - rc.Left);
        int h = Math.Max(64, rc.Bottom - rc.Top);
        if (w == _pixelWidth && h == _pixelHeight)
            return;

        _pixelWidth = w;
        _pixelHeight = h;
        _context.ClearState();
        _swapChain.ResizeBuffers(0, (uint)_pixelWidth, (uint)_pixelHeight, Format.Unknown, SwapChainFlags.None);
    }

    private void DisposeD3D()
    {
        _viewport?.Dispose();
        _viewport = null;
        _swapChain?.Dispose();
        _swapChain = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered) return;

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0x0003, // CS_HREDRAW | CS_VREDRAW
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DefProcRef),
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(nint.Zero, (nint)32512), // IDC_ARROW
            hbrBackground = nint.Zero,
            lpszClassName = HostClassName
        };

        RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private static unsafe string? ExtractFirstDroppedFile(nint hDrop)
    {
        uint count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
        if (count == 0) return null;

        uint len = DragQueryFileW(hDrop, 0, null, 0);
        if (len == 0) return null;

        char[] buf = new char[len + 1];
        fixed (char* p = buf)
        {
            DragQueryFileW(hDrop, 0, p, len + 1);
        }
        return new string(buf, 0, (int)len);
    }

    private static int GetLoWord(nint value) => unchecked((short)(value.ToInt64() & 0xFFFF));
    private static int GetHiWord(nint value) => unchecked((short)((value.ToInt64() >> 16) & 0xFFFF));

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ValidateRect(nint hWnd, nint lpRect);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(nint hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAccept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe uint DragQueryFileW(nint hDrop, uint iFile, char* lpszFile, uint cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(nint hDrop);
}
