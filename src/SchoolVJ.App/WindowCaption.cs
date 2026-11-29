using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SchoolVJ.App;

/// <summary>
/// Paints the window's title bar, its text and its border in the console's own colours.
/// </summary>
/// <remarks>
/// <para><b>Why this file exists at all.</b> A standard WPF window has a title bar, and the
/// title bar is not WPF's - it is drawn by DWM, in the colours the Windows theme says a
/// title bar should be. On a machine set to the light theme that is a solid white band
/// thirty pixels deep across the top of an otherwise near-black console, and no amount of
/// styling reaches it. It is not cosmetic either: in a dark room it is the brightest thing
/// on the operator's desk, and the operator is trying to keep their eyes on the preview.</para>
///
/// <para><b>Why it does not replace the caption.</b> The alternative is a custom title bar -
/// <c>WindowStyle="None"</c> plus a <see cref="System.Windows.Shell.WindowChrome"/>, or
/// hand-drawn buttons for minimise, maximise and close. That gives complete control and
/// costs the window manager's own behaviour: no snapping preview, no Aero shake, no
/// keyboard resize, no system menu on the title bar, and a new set of ways for the window to
/// end up with no close button at all. Repainting the existing caption gets most of the
/// effect and none of that cost.</para>
///
/// <para><b>Why success is judged by the setter alone.</b> The obvious way to verify this is
/// to set each colour and read it back, and that does not work:
/// <c>DwmGetWindowAttribute</c> answers <c>E_INVALIDARG</c> (0x80070057) for
/// <see cref="CaptionColorAttribute"/>, <see cref="TextColorAttribute"/> and
/// <see cref="BorderColorAttribute"/> - measured on this machine, not assumed - while
/// <c>DwmSetWindowAttribute</c> returns <c>S_OK</c> for all three. The colour attributes
/// are settable and not gettable; only a handful of DWMWA attributes can be read. So there
/// is no read-back to compare, and a probe that tries one will report a failure for a window
/// that was coloured correctly.</para>
///
/// <para>That makes the setter's status code the whole of the evidence, which is worth
/// stating plainly rather than dressing up: this can confirm that DWM accepted the call and
/// cannot confirm what is on screen. The screenshot is the only thing that can do that.</para>
///
/// <para>None of it is load-bearing. If the attributes are refused the application still
/// runs, the operator still gets a working console, and the only cost is a light title
/// bar. So every path here is non-throwing, and every failure says what happened.</para>
///
/// <para>The pack order is BGR, not RGB - the low byte is red. It is GDI's historical
/// COLORREF layout and it has not changed. Getting it wrong does not fail: it silently
/// swaps red and blue, which turns a near-black caption into a slightly warm dark grey and
/// is very hard to see as a byte-order bug.</para>
/// </remarks>
internal static class WindowCaption
{
    /// <summary>DWMWA_BORDER_COLOR. The resize frame, including the corner grip.</summary>
    private const int BorderColorAttribute = 34;

    /// <summary>DWMWA_CAPTION_COLOR. The title bar itself.</summary>
    private const int CaptionColorAttribute = 35;

    /// <summary>DWMWA_TEXT_COLOR. The title and the buttons drawn on the caption.</summary>
    private const int TextColorAttribute = 36;

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Repaints the caption of a window that has just been given a handle.
    /// </summary>
    /// <param name="window">
    /// Must already have a native handle, which in practice means this runs from
    /// <c>OnSourceInitialized</c> and not from the constructor. Before the handle exists
    /// there is nothing to talk to, and doing nothing quietly is the only option available -
    /// so the caller has to be the one that knows the timing.
    /// </param>
    /// <returns>A one-line description of what DWM reported, for the log.</returns>
    public static string Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return "caption: no window handle yet, nothing applied";

        int caption = ColorRef(window, "BrushBgPanel");
        int text = ColorRef(window, "BrushFg");
        int border = ColorRef(window, "BrushBgDark");

        int captionStatus = Set(handle, CaptionColorAttribute, caption);
        int textStatus = Set(handle, TextColorAttribute, text);
        int borderStatus = Set(handle, BorderColorAttribute, border);

        bool all = captionStatus == 0 && textStatus == 0 && borderStatus == 0;

        return all
            ? $"caption: DWM accepted caption {Show(caption)}, text {Show(text)}, border {Show(border)}"
                + " (not gettable, so this is DWM's receipt and not a confirmation)"
            : "caption: DWM refused at least one attribute -"
              + $" caption 0x{captionStatus:X8}, text 0x{textStatus:X8}, border 0x{borderStatus:X8};"
              + " the system title bar stays";
    }

    private static int Set(IntPtr hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));

    /// <summary>
    /// Resolves a brush from the window's own resources into a COLORREF.
    /// </summary>
    /// <remarks>
    /// Falls back to leaving the system default in place rather than substituting black
    /// when a brush is missing. A missing brush is a theme bug worth seeing; a black caption
    /// would be the same bug in disguise.
    /// </remarks>
    private static int ColorRef(Window window, string key) =>
        window.TryFindResource(key) is SolidColorBrush brush ? ColorRef(brush.Color) : Skip;

    /// <summary>Ask DWM for the system default, by asking for an impossible colour.</summary>
    private const int Skip = unchecked((int)0xFFFFFFFF);

    /// <summary>Packs a colour into the COLORREF layout DWM expects: 0x00BBGGRR.</summary>
    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    /// <summary>
    /// Formats a COLORREF the way a person reads a colour, undoing the byte swap that
    /// <see cref="ColorRef(Color)"/> applied.
    /// </summary>
    /// <remarks>
    /// Undoing it matters because this string goes in the log, and a log is read by people.
    /// <c>#1C1714</c> in a file about colour would be read as a mistake.
    /// </remarks>
    private static string Show(int colorRef) =>
        $"#{colorRef & 0xFF:X2}{colorRef >> 8 & 0xFF:X2}{colorRef >> 16 & 0xFF:X2}";
}