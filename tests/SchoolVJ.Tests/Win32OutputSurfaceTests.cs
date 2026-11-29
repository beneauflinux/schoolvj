using SchoolVJ.Graphics;

namespace SchoolVJ.Tests;

/// <summary>
/// The output windows are plain Win32, created on the render thread. Every one of
/// these calls has a silent failure mode that returns a null handle and leaves the
/// show rendering nowhere, so each step is asserted rather than assumed.
/// </summary>
public class Win32OutputSurfaceTests
{
    private const string ClassName = "SchoolVJTestWindow";

    private static IntPtr MakeWindow()
    {
        Win32.RegisterWindowClassOnce(ClassName, Win32.DefWindowProcPtr);
        return Win32.CreateWindow(
            unchecked((int)0x80000000),    // WS_POPUP
            ClassName, "SchoolVJ test", 40, 40, 320, 240);
    }

    [Fact]
    public void DefWindowProc_resolves_to_a_real_function_pointer()
    {
        // It lives in user32.dll. Resolving it against the executable's module
        // returns NULL and every window created afterwards fails.
        Assert.NotEqual(IntPtr.Zero, Win32.DefWindowProcPtr);
    }

    [Fact]
    public void Output_window_class_registers()
    {
        var ex = Record.Exception(() => Win32.RegisterWindowClassOnce(ClassName, Win32.DefWindowProcPtr));

        Assert.Null(ex);
    }

    [Fact]
    public void Output_window_creates_and_has_the_requested_geometry()
    {
        var h = MakeWindow();
        try
        {
            Assert.True(h != IntPtr.Zero, $"CreateWindowEx failed, Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            Assert.True(Win32.GetClientRect(h, out var r));
            Assert.Equal(320, r.Right - r.Left);
            Assert.Equal(240, r.Bottom - r.Top);
        }
        finally
        {
            if (h != IntPtr.Zero) Win32.Destroy(h);
        }
    }

    [Fact]
    public void Window_can_be_shown_hidden_and_destroyed()
    {
        var h = MakeWindow();
        try
        {
            Assert.True(h != IntPtr.Zero);
            Win32.Show(h);
            Win32.Hide(h);
            Win32.SetWindowTitle(h, "renamed");
        }
        finally
        {
            if (h != IntPtr.Zero) Win32.Destroy(h);
        }
    }

    [Fact]
    public void Move_actually_changes_the_window_position()
    {
        var h = MakeWindow();
        try
        {
            Assert.True(h != IntPtr.Zero);
            // A stray SWP_NOMOVE in the flags makes this a silent no-op.
            Win32.Move(h, 120, 90);
            Assert.True(Win32.GetWindowRect(h, out var r));
            Assert.Equal(120, r.Left);
            Assert.Equal(90, r.Top);
        }
        finally
        {
            if (h != IntPtr.Zero) Win32.Destroy(h);
        }
    }

    [Fact]
    public void Destroying_twice_is_harmless()
    {
        var h = MakeWindow();
        Assert.True(h != IntPtr.Zero);
        Win32.Destroy(h);
        Win32.Destroy(h);
    }
}
