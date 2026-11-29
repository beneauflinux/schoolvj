using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SchoolVJ.Core;

namespace SchoolVJ.App;

/// <summary>
/// The EFFECTS panel: the selected layer's chain, one strip per link.
///
/// Effects belong to layers rather than to the show, so the panel is driven by the
/// layer selection and is rebuilt whenever it changes. Each link carries its own
/// knobs inline instead of filling a separate editor, because a chain is read as a
/// stack - "a little blur on the beams, then a hue shift" - and making the operator
/// select a link and then hunt for its sliders somewhere else breaks that reading.
/// The cost is width, which is why the strips use narrow rows.
///
/// The panel holds no state of its own. Every control writes straight into the
/// live <see cref="LayerEffect"/> the render thread is already reading and then
/// pushes the show, so an edit is on screen on the next frame - the same contract
/// the performance pads keep.
/// </summary>
public sealed class EffectPanel
{
    private readonly StackPanel _host;
    private readonly Func<string, object> _resource;
    private readonly Action _pushShow;
    private readonly Action<Action> _post;
    private readonly List<ParamRow> _rows = new();

    private Layer? _layer;

    /// <summary>
    /// True while controls are being constructed. The WPF setters used to
    /// initialise a slider or a checkbox raise their change event, and without this
    /// flag building the panel would write every value back - which is harmless for
    /// the sliders but would mark the show dirty and push it on every rebuild.
    /// </summary>
    private bool _building;

    public EffectPanel(StackPanel host, Func<string, object> resource, Action pushShow, Action<Action> post)
    {
        _host = host;
        _resource = resource;
        _pushShow = pushShow;
        _post = post;
    }

    public Layer? Layer => _layer;

    /// <summary>Number of links in the shown chain, enabled or not.</summary>
    public int Count => _layer?.Effects.Count ?? 0;

    /// <summary>Points the panel at a layer, or at nothing, and rebuilds.</summary>
    public void Rebuild(Layer? layer)
    {
        _layer = layer;
        Build();
    }

    /// <summary>Pushes animated values into the readouts at the status-timer rate.</summary>
    public void RefreshLive(double time)
    {
        foreach (var row in _rows) row.Param.RefreshLive(time);
    }

    /// <summary>
    /// Applies a structural change and rebuilds. Separated from the value path so
    /// that a value edit - the common case, every slider drag - does not tear the
    /// panel down and steal focus from the control being dragged.
    /// </summary>
    public void Mutate(Action<Layer> change)
    {
        if (_layer is null) return;
        change(_layer);
        _pushShow();
        Build();
    }

    private void Build()
    {
        _building = true;
        try
        {
            _host.Children.Clear();
            _rows.Clear();

            if (_layer is null)
            {
                _host.Children.Add(Placeholder("Select a layer to give it an effect chain."));
                return;
            }
            if (_layer.Effects.Count == 0)
            {
                _host.Children.Add(Placeholder(
                    "No effects on this layer. A layer with an empty chain is drawn straight into the " +
                    "output with its own blend state - one instanced draw, no offscreen target at all - " +
                    "so a chain costs nothing until a link is added."));
                return;
            }

            for (int i = 0; i < _layer.Effects.Count; i++)
                _host.Children.Add(BuildStrip(_layer, _layer.Effects[i], i));
        }
        finally
        {
            _building = false;
        }
    }

    private TextBlock Placeholder(string text) => new()
    {
        Text = text,
        Foreground = (Brush)_resource("BrushFgDim"),
        FontSize = 10,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 6, 0, 0),
    };

    private UIElement BuildStrip(Layer layer, LayerEffect fx, int index)
    {
        var panel = new StackPanel();

        // ---- header: bypass, name, reorder, remove --------------------------
        var enabled = new CheckBox
        {
            IsChecked = fx.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Bypass this link without removing it from the chain",
        };
        enabled.Click += (_, _) =>
        {
            if (_building) return;
            fx.Enabled = enabled.IsChecked == true;
            // No rebuild: a bypass changes what the chain does, not what the
            // panel shows, and the checkbox already reflects the new state.
            _pushShow();
        };

        var name = new TextBlock
        {
            Text = $"{index + 1}.  {EffectLabels.Title(fx.Kind)}",
            Foreground = (Brush)_resource("BrushFg"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        Grid.SetColumn(enabled, 0);
        Grid.SetColumn(name, 1);
        header.Children.Add(enabled);
        header.Children.Add(name);

        // Reorder and remove live on the link rather than in the add bar, because
        // order is a property of a link: which link is "next" only means anything
        // once you can see the one you mean.
        header.Children.Add(HeaderButton("▲", "Move earlier in the chain", index > 0, () =>
            Mutate(l => { var e = l.Effects[index]; l.Effects.RemoveAt(index); l.Effects.Insert(index - 1, e); })));
        header.Children.Add(HeaderButton("▼", "Move later in the chain", index < layer.Effects.Count - 1, () =>
            Mutate(l => { var e = l.Effects[index]; l.Effects.RemoveAt(index); l.Effects.Insert(index + 1, e); })));
        header.Children.Add(HeaderButton("✕", "Remove this link", true, () =>
            Mutate(l => l.Effects.Remove(fx))));

        panel.Children.Add(header);

        // ---- knobs ------------------------------------------------------------
        foreach (var (label, property) in EffectLabels.Knobs(fx.Kind))
        {
            if (EffectLabels.UsesAxisSelector(fx.Kind) && property == nameof(LayerEffect.Amount))
            {
                panel.Children.Add(BuildAxisRow(fx));
                continue;
            }
            if (ParamInspector.Resolve(fx, property) is not AnimatedParam p) continue;
            var row = new ParamRow(label, new ParamViewModel(property, p));
            _rows.Add(row);
            panel.Children.Add(BuildKnobRow(row));
        }

        if (EffectLabels.UsesTint(fx.Kind)) BuildTintRows(fx, panel);

        return new Border
        {
            BorderBrush = (Brush)_resource("BrushBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 3, 6, 5),
            Margin = new Thickness(0, 0, 0, 6),
            Opacity = fx.Enabled ? 1.0 : 0.55,
            Child = panel,
        };
    }

    private Button HeaderButton(string glyph, string tip, bool enabled, Action action)
    {
        var b = new Button
        {
            Content = glyph,
            ToolTip = tip,
            IsEnabled = enabled,
            Padding = new Thickness(6, 0, 6, 0),
            MinHeight = 20,
            FontSize = 10,
            Margin = new Thickness(2, 0, 0, 0),
        };
        b.Click += (_, _) => { if (!_building) action(); };
        Grid.SetColumn(b, 2);
        return b;
    }

    /// <summary>
    /// A compact label / slider / readout row. Narrower than the source panel's,
    /// because the effects column shares its width with the add bar and the
    /// generator buttons below it.
    /// </summary>
    /// <param name="onValue">
    /// What to do with a new slider value. Null writes it into the row's own
    /// parameter, which is the right thing for every knob except the tint
    /// channels, where three sliders are one colour and each write has to
    /// recombine all three.
    /// </param>
    private UIElement BuildKnobRow(ParamRow row, Action<double>? onValue = null)
    {
        var label = new TextBlock
        {
            Text = row.Label,
            Foreground = (Brush)_resource("BrushFg"),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = row.Hint ?? row.Label,
        };

        var readout = new TextBlock
        {
            Text = row.Param.Readout,
            Foreground = (Brush)_resource("BrushFgDim"),
            FontSize = 10,
            Width = 74,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Param.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ParamViewModel.Readout))
                _post(() => readout.Text = row.Param.Readout);
        };

        var slider = new Slider
        {
            Minimum = row.SliderMin,
            Maximum = row.SliderMax,
            Value = row.Value,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        slider.ValueChanged += (_, e) =>
        {
            if (_building) return;
            if (onValue is null) row.Value = (float)e.NewValue;
            else onValue(e.NewValue);
            _pushShow();
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        Grid.SetColumn(label, 0);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(readout, 2);
        grid.Children.Add(label);
        grid.Children.Add(slider);
        grid.Children.Add(readout);

        // A StackPanel rather than a bare grid: the rows are stacked in a column,
        // and the extra element costs nothing while keeping BuildKnobRow's return
        // type a single UIElement for both it and the axis row below.
        return new StackPanel { Margin = new Thickness(0, 1, 0, 1), Children = { grid } };
    }

    /// <summary>
    /// Mirror's first knob is a choice between two axes, not a magnitude: the
    /// shader reads it as `axis &lt; 0.5`. A 0..1 slider would technically reach
    /// both settings and would leave the operator to guess which end is which, so
    /// this is the one control in the panel that is a combo box.
    /// </summary>
    private UIElement BuildAxisRow(LayerEffect fx)
    {
        var combo = new ComboBox
        {
            ItemsSource = new[] { "Vertical (left/right)", "Horizontal (up/down)" },
            SelectedIndex = fx.Amount.Base < 0.5f ? 0 : 1,
            FontSize = 10,
            MinHeight = 22,
            Margin = new Thickness(6, 1, 0, 1),
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (_building || combo.SelectedIndex < 0) return;
            fx.Amount = new AnimatedParam(combo.SelectedIndex, fx.Amount.Min, fx.Amount.Max);
            _pushShow();
        };
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = "Axis",
            Foreground = (Brush)_resource("BrushFg"),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(combo, 1);
        grid.Children.Add(combo);
        return grid;
    }

    /// <summary>
    /// Three channels rather than a colour dialog. A dialog is a modal window in the
    /// middle of a live show, and the three channels also make the point the
    /// shader's behaviour makes: the tint multiplies the layer, so a channel below
    /// 1 darkens and none of them can add light the generator did not draw.
    /// </summary>
    private void BuildTintRows(LayerEffect fx, StackPanel panel)
    {
        double r = fx.Tint.R, g = fx.Tint.G, b = fx.Tint.B;
        var channels = new (string Label, double Value, Action<double> Set)[]
        {
            ("Tint R", r, v => r = v),
            ("Tint G", g, v => g = v),
            ("Tint B", b, v => b = v),
        };

        foreach (var (label, value, set) in channels)
        {
            var row = new ParamRow(label, new ParamViewModel("Tint", new AnimatedParam((float)value, 0f, 2f)));
            _rows.Add(row);
            panel.Children.Add(BuildKnobRow(row, v =>
            {
                set(v);
                fx.Tint = new Color3((float)r, (float)g, (float)b);
            }));
        }
    }
}
