using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Device = Vortice.Direct3D11.ID3D11Device;
using D3DTex = Vortice.Direct3D11.ID3D11Texture2D;
using RTV = Vortice.Direct3D11.ID3D11RenderTargetView;

namespace SchoolVJ.Graphics;

/// <summary>
/// A fullscreen presentation window for one projector.
///
/// The window is a borderless popup placed exactly over the monitor's desktop
/// rectangle, with a flip-model swap chain (lowest latency, no tearing from the
/// desktop compositor). Each surface owns its own swap chain, so four projectors
/// are four independent outputs.
/// </summary>
public sealed class OutputSurface : IDisposable
{
    private readonly GraphicsDevice _gfx;
    private readonly Device _device;

    public IDXGISwapChain1? SwapChain { get; private set; }
    public RTV? BackBufferView { get; private set; }
    public IntPtr Handle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsVisible => Handle != IntPtr.Zero;

    private const int WS_POPUP = unchecked((int)0x80000000);

    public OutputSurface(GraphicsDevice gfx, string title)
    {
        _gfx = gfx;
        _device = gfx.Device;
        Title = title;
        Win32.RegisterWindowClassOnce(WindowClassName, Win32.DefWindowProcPtr);
    }

    /// <summary>All output windows share one window class, created exactly once.</summary>
    private const string WindowClassName = "SchoolVJOutputWindow";

    public string Title { get; }

    /// <summary>Creates (or re-creates) the window and swap chain at the given geometry.</summary>
    public void Create(int left, int top, int width, int height)
    {
        width = Math.Max(64, width);
        height = Math.Max(64, height);

        if (SwapChain != null && Width == width && Height == height && IsVisible)
        {
            Move(left, top);
            return;
        }

        DestroySwapChain();
        DestroyWindow();

        Handle = Win32.CreateWindow(WS_POPUP, WindowClassName, Title, left, top, width, height);
        if (Handle == IntPtr.Zero)
            throw new InvalidOperationException(
                $"Could not create the output window '{Title}' " +
                $"(Win32 error {Marshal.GetLastWin32Error()}).");

        Win32.Show(Handle);

        var desc = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            // R16G16B16A16_Float, to match the engine's output target exactly.
            //
            // A UNorm swap chain cannot take a copy from the float compositing
            // target: CopyResource requires identical formats, and
            // CopySubresourceRegion's format conversion does not apply to a
            // swap chain back buffer. Both calls return success and copy
            // nothing, so the projector shows a frozen or black frame while the
            // render loop reports no error at all. Matching the formats is the
            // only combination that actually delivers pixels.
            Format = Format.R16G16B16A16_Float,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Vortice.DXGI.Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = Vortice.DXGI.AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };

        var factory = _gfx.Factory;
        SwapChain = factory.CreateSwapChainForHwnd(_device, Handle, desc, null, null);
        var back = SwapChain.GetBuffer<D3DTex>(0);
        BackBufferView = _device.CreateRenderTargetView(back, null);
        back.Dispose();

        Width = width;
        Height = height;
    }

    public void Move(int left, int top)
    {
        if (Handle == IntPtr.Zero) return;
        Win32.Move(Handle, left, top);
    }

    public void Show() => Win32.Show(Handle);
    public void Hide() => Win32.Hide(Handle);

    /// <summary>Presents one frame. syncInterval 0 lets the flip model run free.</summary>
    public void Present(uint syncInterval = 0)
    {
        if (SwapChain is null) return;
        SwapChain.Present(syncInterval, PresentFlags.None);
    }

    private void DestroySwapChain()
    {
        BackBufferView?.Dispose();
        BackBufferView = null;
        // Let Windows tear the window down cleanly before the swap chain goes away.
        if (Handle != IntPtr.Zero) { _device.ImmediateContext.ClearState(); }
        SwapChain?.Dispose();
        SwapChain = null;
    }

    private void DestroyWindow()
    {
        if (Handle == IntPtr.Zero) return;
        Win32.Destroy(Handle);
        Handle = IntPtr.Zero;
    }

    public void Dispose()
    {
        DestroySwapChain();
        DestroyWindow();
    }
}

/// <summary>The small slice of Win32 that the output windows need.</summary>
internal static class Win32
{
    private static readonly HashSet<string> RegisteredClasses = new();

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowClassInfo
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        // hbrBackground sits between hCursor and lpszMenuName. Leaving it out
        // makes the struct 8 bytes short, so cbSize is wrong, the class name is
        // read out of the wrong slot, and RegisterClassExW fails with
        // ERROR_INVALID_PARAMETER (87) for every call.
        public IntPtr BackgroundBrush;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ClassName;
        public IntPtr IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    public const int SW_HIDE = 0;
    public const int SW_SHOWNOACTIVATE = 4;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    public static void RegisterWindowClassOnce(string name, IntPtr wndProc)
    {
        lock (RegisteredClasses)
        {
            if (!RegisteredClasses.Add(name)) return;
            var wc = new WindowClassInfo
            {
                Size = (uint)Marshal.SizeOf<WindowClassInfo>(),
                WndProc = wndProc,
                ClassName = name,
            };
            if (RegisterClassExW(ref wc) == 0)
            {
                RegisteredClasses.Remove(name);
                throw new InvalidOperationException(
                    $"RegisterClassEx('{name}') failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }
        }
    }

    /// <summary>Pointer to the real DefWindowProcW, resolved from user32.</summary>
    public static IntPtr DefWindowProcPtr => DefProc.Value;

    // DefWindowProcW lives in user32.dll, not in the executable. Resolving it
    // against GetModuleHandle(null) - the exe's own module - silently returns
    // NULL, the class is registered with a null window procedure, and every
    // CreateWindowEx for the class then fails with ERROR_CLASS_DOES_NOT_EXIST.
    private static readonly Lazy<IntPtr> DefProc = new(
        () =>
        {
            var user32 = LoadLibraryW("user32.dll");
            if (user32 == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"LoadLibrary('user32.dll') failed with Win32 error {Marshal.GetLastWin32Error()}.");
            var proc = GetProcAddress(user32, "DefWindowProcW");
            if (proc == IntPtr.Zero)
                throw new InvalidOperationException("DefWindowProcW not found in user32.dll.");
            return proc;
        },
        isThreadSafe: true);

    public static IntPtr CreateWindow(int style, string cls, string title, int x, int y, int w, int h) =>
        CreateWindowExW(0, cls, title, (uint)style, x, y, w, h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    public static void Show(IntPtr h) => ShowWindow(h, SW_SHOWNOACTIVATE);
    public static void Hide(IntPtr h) => ShowWindow(h, SW_HIDE);
    public static void Destroy(IntPtr h) => DestroyWindow(h);

    public static void Move(IntPtr h, int x, int y) =>
        SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

    public static bool GetClientRect(IntPtr h, out Rect r) => GetClientRectW(h, out r);

    public static bool GetWindowRect(IntPtr h, out Rect r) => GetWindowRectW(h, out r);

    public static void SetWindowTitle(IntPtr h, string title) => SetWindowTextW(h, title);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WindowClassInfo wc);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int ex, string cls, string? title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr h, int cmd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr h);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowTextW(IntPtr h, string text);

    [DllImport("user32.dll", EntryPoint = "GetClientRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRectW(IntPtr h, out Rect r);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRectW(IntPtr h, out Rect r);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string name);

    // GetProcAddress is the one kernel32 export that takes an ANSI LPCSTR even
// though it lives in the Unicode-flavoured module. Declaring it CharSet.Unicode
// hands it a wide string, which it then reads as "D\0e\0f\0W\0..." and looks up
// under the name "D" - so the lookup silently fails.
[DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, [MarshalAs(UnmanagedType.LPStr)] string name);
}
