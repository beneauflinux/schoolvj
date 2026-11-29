using SchoolVJ.Core;
using Vortice.DXGI;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace SchoolVJ.Graphics;

/// <summary>A projector / monitor reported by DXGI.</summary>
public sealed record MonitorInfo(
    string DeviceName,
    string FriendlyName,
    int Left, int Top, int Width, int Height,
    int RefreshHz,
    bool IsPrimary,
    string AdapterName,
    bool IsActive)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public override string ToString() =>
        $"{FriendlyName}  {DeviceName}  {Width}x{Height}@{RefreshHz}Hz" +
        (IsPrimary ? "  [primary]" : string.Empty) + (IsActive ? string.Empty : "  [inactive]");
}

/// <summary>
/// Owns the D3D11 device and enumerates monitors through DXGI. Falls back to the
/// WARP software rasteriser if there is no usable GPU driver, so the app always
/// starts, even on a locked-down school machine.
/// </summary>
public sealed class GraphicsDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public FeatureLevel FeatureLevel { get; }
    public bool IsSoftwareFallback { get; }
    public string AdapterName { get; }
    public IDXGIFactory4 Factory { get; }

    public GraphicsDevice()
    {
        var levels = new[]
        {
            FeatureLevel.Level_11_1, FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1, FeatureLevel.Level_10_0,
        };

        ID3D11Device device;
        try
        {
            device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.None, levels);
            IsSoftwareFallback = false;
        }
        catch
        {
            // No usable GPU driver (locked-down school machines, remote desktop,
            // broken vendor drivers). WARP keeps the app usable.
            device = D3D11.D3D11CreateDevice(DriverType.Warp, DeviceCreationFlags.None, levels);
            IsSoftwareFallback = true;
        }

        Device = device;
        Factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
        Context = Device.ImmediateContext;
        FeatureLevel = Device.FeatureLevel;
        AdapterName = ReadAdapterName();
    }

    /// <summary>Detects every attached monitor. Robust against drivers that report no outputs.</summary>
    public IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var result = new List<MonitorInfo>();

        try
        {
            for (uint a = 0; Factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
            {
                using (adapter)
                {
                    string adapterName = adapter.Description1.Description;
                    for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                    {
                        using (output)
                        {
                            var desc = output.Description;
                            var rc = desc.DesktopCoordinates;
                            int w = rc.Right - rc.Left;
                            int h = rc.Bottom - rc.Top;
                            if (w <= 0 || h <= 0) continue;

                            int hz = ReadRefreshRate(output);

                            result.Add(new MonitorInfo(
                                DeviceName: desc.DeviceName,
                                FriendlyName: MakeFriendlyName(desc.DeviceName, w, h),
                                Left: rc.Left, Top: rc.Top, Width: w, Height: h,
                                RefreshHz: hz,
                                IsPrimary: rc.Left == 0 && rc.Top == 0,
                                AdapterName: adapterName,
                                IsActive: desc.AttachedToDesktop));
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to the WinForms enumeration below.
        }

        if (result.Count == 0) result.AddRange(FallbackMonitors());
        return result;
    }

    /// <summary>Highest refresh rate the output advertises, or 60 if it will not say.</summary>
    private static int ReadRefreshRate(IDXGIOutput output)
    {
        try
        {
            var modes = output.GetDisplayModeList(Format.R8G8B8A8_UNorm, DisplayModeEnumerationFlags.Interlaced);
            var best = modes
                .Where(m => m.RefreshRate.Denominator > 0)
                .OrderByDescending(m => m.RefreshRate.Numerator / (double)m.RefreshRate.Denominator)
                .FirstOrDefault();
            if (best.RefreshRate.Denominator == 0) return 60;
            return (int)Math.Round(best.RefreshRate.Numerator / (double)best.RefreshRate.Denominator);
        }
        catch
        {
            return 60;
        }
    }

    /// <summary>Secondary path if DXGI enumeration yields nothing.</summary>
    private static IEnumerable<MonitorInfo> FallbackMonitors()
    {
        var list = new List<MonitorInfo>();
        try
        {
            AddType.AssemblyLoad();
            foreach (var s in System.Windows.Forms.Screen.AllScreens)
            {
                list.Add(new MonitorInfo(
                    DeviceName: @"\\.\DISPLAY" + (list.Count + 1),
                    FriendlyName: s.DeviceName,
                    Left: s.Bounds.Left, Top: s.Bounds.Top,
                    Width: s.Bounds.Width, Height: s.Bounds.Height,
                    RefreshHz: 60,
                    IsPrimary: s.Primary,
                    AdapterName: "unknown",
                    IsActive: true));
            }
        }
        catch { /* no displays found at all - return an empty list */ }
        return list;
    }

    private string ReadAdapterName()
    {
        try
        {
            using var dxgi = Device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            return adapter.Description.Description;
        }
        catch
        {
            return IsSoftwareFallback ? "WARP (software)" : "unknown";
        }
    }

    private static string MakeFriendlyName(string deviceName, int w, int h)
    {
        int index = 1;
        foreach (var c in deviceName)
            if (char.IsDigit(c)) { int.TryParse(deviceName[deviceName.IndexOf(c)..], out index); break; }
        return $"Display {index} ({w}x{h})";
    }

    public void Dispose()
    {
        Factory?.Dispose();
        Context?.Dispose();
        Device?.Dispose();
    }
}

/// <summary>Loads WinForms just for the fallback monitor path.</summary>
internal static class AddType
{
    public static void AssemblyLoad()
    {
        try { _ = System.Windows.Forms.Screen.PrimaryScreen; }
        catch { /* optional dependency */ }
    }
}
