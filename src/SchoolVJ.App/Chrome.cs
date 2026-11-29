using System.Windows;
using System.Windows.Media;

namespace SchoolVJ.App;

/// <summary>
/// Carries the drop-down face colour on a <see cref="System.Windows.Controls.ComboBox"/>.
/// </summary>
/// <remarks>
/// <para>A ComboBox's drop-down is a <c>Popup</c> in a separate window, and a Popup
/// does not inherit anything from the control that opened it. The stock theme therefore
/// paints it in the system window colour, which on a dark console is a white rectangle
/// behind the items - readable, but blinding at 2 a.m. in a dark room, and the reason
/// the panels looked broken.</para>
///
/// <para>ComboBox has no <c>PopupBackground</c> property to set, so a template has no
/// TemplateBinding to bind and no way to be told. This attached property is that way
/// in: it is set once on the app-wide style, and the ComboBox template in App.xaml reads
/// it back with <c>(controls:Chrome.PanelBackground)</c>. A control that wants a
/// different one overrides the setter without needing its own template.</para>
/// </remarks>
public static class Chrome
{
    /// <summary>The face the drop-down list is painted in.</summary>
    public static readonly DependencyProperty PanelBackgroundProperty =
        DependencyProperty.RegisterAttached(
            "PanelBackground",
            typeof(Brush),
            typeof(Chrome),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits));

    public static Brush? GetPanelBackground(DependencyObject o) =>
        (Brush?)o.GetValue(PanelBackgroundProperty);

    public static void SetPanelBackground(DependencyObject o, Brush? value) =>
        o.SetValue(PanelBackgroundProperty, value);
}