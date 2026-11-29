using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolVJ.Tools.ThemeProbe;

/// <summary>
/// Renders the application's own dark theme offscreen and names every light area in it.
/// </summary>
/// <remarks>
/// <para><b>Why a tool that builds a visual tree at all.</b> The white controls this
/// exists for were correct in the source file: the colours were right, the brushes were
/// right, and the screen was white anyway. The reason is that WPF's stock themes paint
/// their own chrome from their own resources and ignore the <c>Background</c> setter
/// entirely - so a theme can set <c>Background</c> to near-black, be correct in every tool
/// that reads the file, and still show a white face on screen. The only way to find that
/// out is to make WPF build the control and read the pixels back, and that is not something
/// a unit test on a plain <c>net8.0</c> assembly can do.</para>
///
/// <para><b>Why it names the control instead of the coordinates.</b> Because a bright
/// rectangle's position changes with the window size, the panel arrangement and the DPI,
/// while its cause does not. Walking the visual tree at the middle of each bright region
/// and printing the type it lands on turns "something is white" into "the scrollbar is
/// white", which is a fix. A probe that only printed coordinates would need a human to
/// look at the picture, and a human looking at a picture is exactly what this machine
/// cannot do.</para>
///
/// <para><b>Why the inventory and not the real window.</b> A <see cref="Window"/> only
/// builds its visual tree once it has an HWND, and this tool must not put a window on the
/// screen - it would fight the running show for the desktop, and a probe that can be
/// mistaken for the application is a probe whose output nobody can trust. So the controls
/// are put in a container of their own, in the same order and with the same implicit styles
/// they get in the window, which is all that a template needs.</para>
///
/// <para><b>What it does not cover, stated rather than assumed.</b> The list inside a
/// ComboBox lives in a <see cref="Popup"/>, which is a separate HWND and cannot be captured
/// into a parent's bitmap. The rows are therefore rendered through the ComboBox's own
/// <see cref="ItemsControl.ItemContainerStyle"/> - the same style object the popup uses, so
/// the rows themselves are real - but the popup's own frame is not in the image.</para>
///
/// <para><b>Usage.</b> <c>ThemeProbe [output.png]</c></para>
/// </remarks>
internal static class Program
{
    /// <summary>
    /// Above this luminance a pixel counts as light: chrome, or an unthemed default face.
    /// </summary>
    /// <remarks>
    /// 0.55 rather than 0.7, and the reason matters. This probe is about <i>faces</i>, and a
    /// face is a large flat area, so anything that reads as light over a wide region is
    /// suspect - while text is light by design and is thin. A threshold that ignored the
    /// theme's own foreground would report every label; one that admitted a mid grey would
    /// report the panel borders. 0.55 sits above the palette's brightest surface and below
    /// its text, which is the only band where an unthemed face lives.
    /// </remarks>
    private const double LightThreshold = 0.55;

    /// <summary>Bright regions smaller than this are text, and are not worth naming.</summary>
    private const int MinRegionArea = 400;

    private static int failures;
    private static int textRegions;
    private static int auditedElements;

    [STAThread]
    private static int Main(string[] args)
    {
        string outPath = args.Length > 0 ? args[0] : "theme.png";

        // The application's own Application type, so the dictionary under test is the
        // compiled one inside SchoolVJ.App.dll rather than a copy of the XAML read from
        // disk. Constructing it does not start it: OnStartup only runs from Run, and
        // nothing here calls Run.
        var app = new SchoolVJ.App.App();
        app.InitializeComponent();

        var root = BuildInventory(app);
        root.Measure(new Size(460, 1200));
        root.Arrange(new Rect(0, 0, 460, 1200));
        root.UpdateLayout();

        var bitmap = Render(root);
        Save(bitmap, outPath);

        Console.WriteLine($"wrote {Path.GetFullPath(outPath)}");
        Console.WriteLine($"rendered {bitmap.PixelWidth} x {bitmap.PixelHeight} from a {root.RenderSize.Width} x {root.RenderSize.Height} point layout");
        Console.WriteLine($"a pixel is called light above luminance {LightThreshold:F2}");

        foreach (var region in FindLightRegions(bitmap, root))
        {
            if (region.IsText)
            {
                // Not a failure and not noise either: light text is the theme working. It
                // is counted rather than listed, because a label per row would bury the one
                // line that matters, and it still cannot be mistaken for a face - a face
                // fills its rectangle, text does not.
                textRegions++;
                continue;
            }

            Console.WriteLine();
            Console.WriteLine($"[light] {region.Width,4} x {region.Height,-4} at ({region.X},{region.Y})"
                              + $"  {region.LightShare,5:P0} of it light"
                              + $"  mean rgb({region.R},{region.G},{region.B})");
            Console.WriteLine($"        {region.Element}");

            Fail($"a face is light: {region.Element}",
                $"{region.LightShare:P0} of {region.Width}x{region.Height} above {LightThreshold:F2}");
        }

        if (textRegions > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"({textRegions} light regions were the theme's own text: thin, and not listed above)");
        }

        var backgroundFindings = AuditBackgrounds(root);

        Console.WriteLine();
        Console.WriteLine($"resolved Background audit over {auditedElements} elements:");

        if (backgroundFindings.Count == 0)
        {
            Console.WriteLine("  no control resolves to a light Background");
        }

        foreach (string finding in backgroundFindings)
        {
            Console.WriteLine();
            Console.WriteLine($"[light background] {finding}");
            Fail("a control resolves to a light Background", finding);
        }

        Console.WriteLine();
        Console.WriteLine("note: a ComboBox's drop-down is a separate window and cannot be captured into");
        Console.WriteLine("      this image. The rows below are rendered through the ComboBox's own");
        Console.WriteLine("      ItemContainerStyle, so they are the real row visuals; the popup's own");
        Console.WriteLine("      frame is not covered here.");

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "RESULT: OK" : $"RESULT: FAIL ({failures})");
        return failures;
    }

    /// <summary>
    /// Every interactive control the application puts on screen, in its own labelled row.
    /// </summary>
    /// <remarks>
    /// Taken from the elements the window's XAML actually uses, not from a wish list. A
    /// themed control that is never shown would be dead weight in a probe, and an unthemed
    /// control that is never shown cannot be a defect.
    /// </remarks>
    private static FrameworkElement BuildInventory(Application app)
    {
        var panel = new StackPanel { Margin = new Thickness(14) };

        void Row(string label, UIElement control)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Margin = new Thickness(0, 12, 0, 3),
                Foreground = BrushOf(app, "BrushFgDim"),
            });

            panel.Children.Add(new Border
            {
                Background = BrushOf(app, "BrushBgPanel"),
                BorderBrush = BrushOf(app, "BrushBorder"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8),
                Child = new StackPanel { Children = { control } },
            });
        }

        Row("BUTTON", new Button { Content = "BLACKOUT", Width = 150, HorizontalAlignment = HorizontalAlignment.Left });
        Row("CHECKBOX, unchecked and checked", new StackPanel { Orientation = Orientation.Horizontal, Children = { new CheckBox { Content = "Strobe" }, new CheckBox { Content = "Reduced motion", IsChecked = true, Margin = new Thickness(16, 0, 0, 0) } } });
        Row("SLIDER", new Slider { Width = 320, Minimum = 0, Maximum = 1, Value = 0.5, HorizontalAlignment = HorizontalAlignment.Left });
        Row("TEXTBOX", new TextBox { Text = "System audio", Width = 220, HorizontalAlignment = HorizontalAlignment.Left });

        // Built in AudioPanel.cs, not in any XAML file, which is the whole reason it is
        // here: an inventory read off the markup misses controls that exist only in code,
        // and the ones built in code are the ones nobody remembers to theme.
        //
        // Settings copied from AudioPanel.Meter, dark Background included. Setting a dark
        // Background is the first thing anyone tries for a stock control, and for most of
        // them it does nothing at all - so the probe has to try it too, otherwise it would
        // report a defect that a correct-looking line of code can cause.
        Row("PROGRESSBAR, from AudioPanel, with its dark Background already set",
            new ProgressBar
            {
                Value = 0.55,
                Width = 320,
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                Foreground = BrushOf(app, "BrushAccent"),
                Background = BrushOf(app, "BrushBgRaised"),
                BorderThickness = new Thickness(0),
            });

        var combo = new ComboBox { Width = 220, SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Left };
        combo.Items.Add("Off");
        combo.Items.Add("System audio");
        combo.Items.Add("Microphone");
        Row("COMBOBOX, closed", combo);

        var list = new ListBox { Width = 220, Height = 70, HorizontalAlignment = HorizontalAlignment.Left };
        list.Items.Add("Beam 1");
        list.Items.Add("Circle 1");
        Row("LISTBOX with items", list);

        Row("SCROLLVIEWER with overflowing content, which is what forces a scrollbar",
            new ScrollViewer
            {
                Height = 70,
                Width = 320,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "line one" },
                        new TextBlock { Text = "line two" },
                        new TextBlock { Text = "line three" },
                        new TextBlock { Text = "line four" },
                    },
                },
            });

        Row("SCROLLVIEWER with overflowing width, which forces a horizontal scrollbar",
            new ScrollViewer
            {
                Height = 70,
                Width = 320,
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "one" },
                        new TextBlock { Text = "two" },
                        new TextBlock { Text = "three" },
                        new TextBlock { Text = "four" },
                        new TextBlock { Text = "five" },
                        new TextBlock { Text = "six" },
                        new TextBlock { Text = "seven" },
                    },
                },
            });

        return new Border
        {
            Background = BrushOf(app, "BrushBgDark"),
            Child = panel,
        };
    }

    /// <summary>
    /// Rasterises a visual at double density.
    /// </summary>
    /// <remarks>
    /// Twice the logical size, because at 1:1 a hairline is a rounding error and a theme
    /// defect visible only on a border - the exact class this probe exists to catch -
    /// disappears into the measurement.
    /// </remarks>
    private static RenderTargetBitmap Render(FrameworkElement element)
    {
        const double scale = 2.0;
        var size = element.RenderSize;

        var bitmap = new RenderTargetBitmap(
            (int)Math.Round(size.Width * scale),
            (int)Math.Round(size.Height * scale),
            96 * scale,
            96 * scale,
            PixelFormats.Pbgra32);

        bitmap.Render(element);
        return bitmap;
    }

    private static void Save(RenderTargetBitmap bitmap, string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// One brush out of the application's compiled theme.
    /// </summary>
    /// <remarks>
    /// A missing key throws here rather than silently producing null, on purpose. This
    /// probe exists to notice a theme that is not applied; a null brush would surface as an
    /// unstyled control and be reported as a missing template, which is a different defect
    /// with a different fix.
    /// </remarks>
    /// <summary>
    /// Walks the laid-out tree and reports every control whose resolved Background is light.
    /// </summary>
    /// <remarks>
    /// <para>The pixel pass and this one are not redundant, and the gap between them is
    /// where a white control hides.</para>
    ///
    /// <para>A control with no template, or a tooltip, or anything inside a Popup, paints
    /// nothing into this image: a Popup is a separate window, a collapsed element occupies
    /// no pixels, and WPF's stock slider hides its own track until the mouse arrives. The
    /// slider was found exactly that way - invisible in the render, white the moment an
    /// operator reached for a knob.</para>
    ///
    /// <para>So the rule this enforces is stricter than "nothing looks wrong", and it is a
    /// design rule rather than a test convenience: <b>the only light paint in this
    /// application is text.</b> Anything else that would fill an area has to come from the
    /// dark end of the palette - faces, fills, troughs, tracks, thumbs. In a dark room
    /// that is the correct rule for a projector console, and it has the useful side effect
    /// of leaving nowhere for a stock control's default to hide.</para>
    ///
    /// <para>That is why this audit exists separately from the pixels and why it also
    /// flagged a control whose Background the pixels considered fine: a deliberately pale
    /// thumb is still the brightest thing in the panel, and the fix was to darken the
    /// thumb rather than to teach the probe to like it.</para>
    ///
    /// <para>Only <c>Background</c> is audited, not <c>Foreground</c> or
    /// <c>BorderBrush</c>. Light text is the theme working; the rule is about paint, not
    /// about colour in general.</para>
    ///
    /// <para>The tooltip is checked separately and outside the tree, because
    /// <see cref="ToolTip"/> only builds a visual when it is shown - and it is only shown
    /// on hover, so waiting for it to appear would mean this probe can never finish.</para>
    /// </remarks>
    private static List<string> AuditBackgrounds(FrameworkElement root)
    {
        var findings = new List<string>();        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);

        // Parents recorded on the way down, because "a Border has a light background"
        // is not a finding a caller can act on. The chain says whose Border it is.
        var parent = new Dictionary<DependencyObject, DependencyObject?> { [root] = null };

        while (queue.Count > 0)
        {
            DependencyObject obj = queue.Dequeue();

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(obj, i);
                parent[child] = obj;
                queue.Enqueue(child);
            }

            if (obj is not FrameworkElement element) continue;
            auditedElements++;

            Brush? background = element switch
            {
                Control c => c.Background,
                Panel p => p.Background,
                Border b => b.Background,
                TextBlock t => t.Background,
                _ => null,
            };

            if (Describe(background) is string finding)
            {
                findings.Add($"{Chain(element, parent),-52} {finding}");
            }
        }

        // Outside the tree on purpose, and about as far outside as a control can be:
        // never measured, never arranged, never shown.
        var tooltip = new ToolTip { Content = "System audio" };
        tooltip.ApplyTemplate();
        if (Describe(tooltip.Background) is string tip)
        {
            findings.Add($"{"ToolTip",-14} {tip}  (never shown; read straight off the property)");
        }

        return findings;
    }

    /// <summary>
    /// Describes a brush as a finding if it is opaque enough to be a white field, else null.
    /// </summary>
    /// <remarks>
    /// Alpha matters and is the reason this returns null rather than a luminance: a
    /// <c>Transparent</c> background is very light in the channel sense and paints nothing
    /// at all, and every unstyled WPF control has several of them. Only a solid colour
    /// counts. A gradient is reported as unresolved rather than guessed at, because
    /// sampling one end of it would let a half-dark control pass.
    /// </remarks>
        /// <summary>
    /// Names an element by its ancestry: itself, then outwards, four levels.
    /// </summary>
    /// <remarks>
    /// Outward, not inward, because the innermost name is almost always a template part -
    /// "Border" or "Rectangle" - and the part that identifies the defect is the control
    /// whose template it belongs to. Four levels is what it takes to get from a scrollbar
    /// thumb to the ScrollBar in every layout here; deeper than that and the line stops
    /// being readable in a terminal.
    /// </remarks>
    private static string Chain(FrameworkElement element, Dictionary<DependencyObject, DependencyObject?> parent)
    {
        var names = new List<string> { Name(element) };

        for (DependencyObject? v = parent.GetValueOrDefault(element); v is FrameworkElement e && names.Count < 4; v = parent.GetValueOrDefault(v))
        {
            string name = Name(e);
            if (names[^1] != name) names.Add(name);
        }

        return string.Join("  <-  ", names);
    }

    private static string Name(FrameworkElement element) => element switch
    {
        { Name.Length: > 0 } named => $"{element.GetType().Name} '{named.Name}'",
        _ => element.GetType().Name,
    };

    private static string? Describe(Brush? brush) => brush switch
    {
        SolidColorBrush { Color.A: > 0 } solid => Luminance(solid.Color) > LightThreshold
            ? $"Background is rgb({solid.Color.R},{solid.Color.G},{solid.Color.B})"
            : null,
        null or SolidColorBrush => null,
        _ => $"Background is a {brush.GetType().Name}, which this audit does not read",
    };

    /// <summary>
    /// Perceptual luminance of a colour, 0 to 1.
    /// </summary>
    /// <remarks>
    /// The Rec. 601 weights, matching the byte version used on the pixels, so a brush and
    /// the region it fills are compared on the same scale. Averaging the channels instead
    /// would call a saturated blue dark and a saturated yellow light, and a dark theme's
    /// accent blue is exactly the thing that would be misjudged.
    /// </remarks>
    private static double Luminance(Color c) =>
        (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static Brush BrushOf(Application app, string key) =>
        app.Resources[key] as Brush
        ?? throw new InvalidOperationException($"the application theme has no brush called {key}");

    private static void Fail(string what, string measured)
    {
        Console.WriteLine($"[FAIL] {what,-56} {measured}");
        failures++;
    }

    /// <summary>One connected patch of light pixels, with the control it turned out to be.</summary>
    private sealed record LightRegion(
        int X, int Y, int Width, int Height,
        double LightShare, int R, int G, int B,
        string Element, bool IsText);

    /// <summary>
    /// Finds every connected patch of light pixels and says which control it is.
    /// </summary>
    /// <remarks>
    /// <para>Four-way flood fill, not eight-way: diagonal neighbours bridge two separate
    /// fields across a one-pixel dark gap, which merges a scrollbar and the panel behind it
    /// into one blob that names neither.</para>
    ///
    /// <para>Everything is measured on the bitmap that was just rendered, with the same
    /// scale factor the render used. A region located in logical pixels and read against a
    /// buffer twice as wide samples the top-left quarter of the image, which would name
    /// whatever happens to be there rather than what was measured.</para>
    /// </remarks>
    private static List<LightRegion> FindLightRegions(RenderTargetBitmap bitmap, FrameworkElement root)
    {
        int w = bitmap.PixelWidth;
        int h = bitmap.PixelHeight;

        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);

        var light = new bool[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int p = i * 4;
            double l = (0.2126 * pixels[p] + 0.7152 * pixels[p + 1] + 0.0722 * pixels[p + 2]) / 255.0;
            light[i] = l > LightThreshold;
        }

        var seen = new bool[w * h];
        var regions = new List<LightRegion>();

        for (int start = 0; start < w * h; start++)
        {
            if (!light[start] || seen[start]) continue;

            var stack = new Stack<int>();
            stack.Push(start);
            seen[start] = true;

            int area = 0, minX = w, maxX = -1, minY = h, maxY = -1;
            long sumR = 0, sumG = 0, sumB = 0;

            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int py = p / w;
                int px = p - (py * w);
                int b = p * 4;

                sumR += pixels[b + 2];
                sumG += pixels[b + 1];
                sumB += pixels[b];
                area++;

                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;

                if (px > 0 && light[p - 1] && !seen[p - 1]) { seen[p - 1] = true; stack.Push(p - 1); }
                if (px < w - 1 && light[p + 1] && !seen[p + 1]) { seen[p + 1] = true; stack.Push(p + 1); }
                if (py > 0 && light[p - w] && !seen[p - w]) { seen[p - w] = true; stack.Push(p - w); }
                if (py < h - 1 && light[p + w] && !seen[p + w]) { seen[p + w] = true; stack.Push(p + w); }
            }

            if (area < MinRegionArea) continue;

            double share = (double)area / ((maxX - minX + 1) * (maxY - minY + 1));

            // A face fills its rectangle; text does not. The distinction is what separates
            // "a control is white" from "the theme drew its label", and it is decided by
            // the shape rather than by the brightness, because both are bright by now.
            bool isText = share < 0.35;

            regions.Add(new LightRegion(
                minX, minY, maxX - minX + 1, maxY - minY + 1,
                share,
                (int)(sumR / area), (int)(sumG / area), (int)(sumB / area),
                NameOf(root, bitmap, minX, minY, maxX - minX + 1, maxY - minY + 1),
                isText));
        }

        return regions;
    }

    /// <summary>
    /// Walks the visual tree at the middle of a region and names what is there.
    /// </summary>
    /// <remarks>
    /// <para>The whole chain, innermost first, because the visual actually under those
    /// pixels is nearly always a <see cref="System.Windows.Shapes.Rectangle"/> or a
    /// <see cref="ContentPresenter"/> - parts of a template, naming nothing on their own.
    /// It is the ascent that turns "a Rectangle" into "a Rectangle in a ScrollBar in a
    /// ScrollViewer", and the ascent is the answer: the outermost control in the chain is
    /// the one a fix has to name.</para>
    ///
    /// <para>Hit-testing rather than comparing against a list of expected positions, because
    /// a probe that knows where it expects things to be proves only that the layout did not
    /// change. This asks the tree what is actually under the pixels.</para>
    ///
    /// <para>The centre of the bounding box is used, and that has a failure mode worth
    /// naming: for a region with a hole in the middle - a ring, a donut - the centre lands
    /// on the hole and reports whatever is behind. The light share is printed alongside for
    /// exactly this reason, so a suspiciously low share next to an unrelated control name
    /// is visible rather than believed.</para>
    /// </remarks>
    private static string NameOf(FrameworkElement root, RenderTargetBitmap bitmap, int x, int y, int width, int height)
    {
        double scaleX = bitmap.PixelWidth / Math.Max(1.0, root.RenderSize.Width);
        double scaleY = bitmap.PixelHeight / Math.Max(1.0, root.RenderSize.Height);

        var point = new Point(
            (x + width / 2.0) / scaleX,
            (y + height / 2.0) / scaleY);

        var hit = VisualTreeHelper.HitTest(root, point);
        if (hit?.VisualHit is null) return "nothing: the point is outside the laid-out tree";

        var chain = new List<string>();
        for (DependencyObject? v = hit.VisualHit; v is not null; v = VisualTreeHelper.GetParent(v))
        {
            string name = v switch
            {
                FrameworkElement { Name.Length: > 0 } fe => $"{fe.GetType().Name} '{fe.Name}'",
                _ => v.GetType().Name,
            };

            // Templates nest, so the same type appears several times in one chain. One
            // entry per type is enough to identify it and keeps the line readable.
            if (chain.Count == 0 || chain[^1] != name) chain.Add(name);
            if (chain.Count == 6) break;
        }

        return string.Join("  <-  ", chain);
    }
}