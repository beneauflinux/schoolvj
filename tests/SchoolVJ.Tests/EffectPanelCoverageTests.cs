using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SchoolVJ.App;
using SchoolVJ.Core;

namespace SchoolVJ.Tests;

/// <summary>
/// The EFFECTS panel is a hand-written table, and a hand-written table is exactly
/// where a control goes missing.
///
/// The generators get their panel by reflection, so a new generator cannot ship
/// without sliders. Effects cannot work that way: the renderer packs all fourteen
/// into the same four instance slots and dispatches on a kind, so there is nothing
/// to reflect over - "Amount" means a radius for Blur, a strength for Bloom and an
/// axis for Mirror. <see cref="EffectLabels"/> is therefore the single place that
/// knows which slot each effect reads, and these tests are what keep it honest in
/// both directions: nothing offered that the shader ignores, and nothing read by
/// the shader that the operator cannot reach.
/// </summary>
public class EffectPanelCoverageTests
{
    /// <summary>Every effect the renderer can dispatch, from the enum itself.</summary>
    public static IEnumerable<object[]> EveryEffect() =>
        Enum.GetValues<EffectKind>().Select(k => new object[] { k });

    /// <summary>The animated parameters on a <see cref="LayerEffect"/>.</summary>
    private static readonly string[] Slots =
    {
        nameof(LayerEffect.Mix),
        nameof(LayerEffect.Amount),
        nameof(LayerEffect.Amount2),
        nameof(LayerEffect.Amount3),
        nameof(LayerEffect.Threshold),
    };

    /// <summary>
    /// Every effect needs a title the operator can read.
    ///
    /// A title that differs from the enum name is a deliberate rewording, and one
    /// that matches is fine when the enum name is already a single word an
    /// operator would type - "Blur" is the right label for the blur effect. What
    /// is never acceptable is the identifier itself: "RgbShift" in the add bar and
    /// "3. RgbShift" on a chain strip is the code leaking into the one surface the
    /// operator reads while performing.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Every_effect_has_an_operator_facing_title(EffectKind kind)
    {
        var title = EffectLabels.Title(kind);

        Assert.False(string.IsNullOrWhiteSpace(title));

        if (title == kind.ToString())
            Assert.DoesNotMatch("[a-z][A-Z]", title);
    }

    /// <summary>
    /// The table must not name a property that does not exist. A stale name fails
    /// silently at runtime: the panel skips it, the operator loses a control, and
    /// nothing anywhere reports an error.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Every_knob_name_resolves_to_a_real_parameter(EffectKind kind)
    {
        var fx = LayerEffect.Create(kind);
        var names = EffectLabels.Knobs(kind).Select(k => k.Property).ToList();

        foreach (var name in names)
        {
            var prop = typeof(LayerEffect).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            Assert.True(prop is not null, $"{kind}: no LayerEffect property named {name}");
            Assert.True(names.Count(n => n == name) == 1, $"{kind}: {name} is listed twice");
        }

        Assert.NotNull(fx);
    }

    /// <summary>
    /// A label is not decoration. Two knobs on one strip with the same label are
    /// two controls the operator cannot tell apart, and moving one silently moves
    /// whichever was edited first.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void No_two_knobs_on_a_link_share_a_label(EffectKind kind)
    {
        var labels = EffectLabels.Knobs(kind).Select(k => k.Label).ToList();

        var dupes = labels.GroupBy(l => l, StringComparer.OrdinalIgnoreCase)
                          .Where(g => g.Count() > 1)
                          .Select(g => g.Key)
                          .ToList();

        Assert.True(dupes.Count == 0, $"{kind}: duplicate knob labels {string.Join(", ", dupes)}");
    }

    /// <summary>
    /// Mix is the per-link blend between the effect and the untouched layer, and it
    /// applies to every effect - it is applied in PSEffect after the kind switch,
    /// not inside it. A link without it cannot be dialled back without removing it.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Every_link_can_be_dialled_back_with_mix(EffectKind kind)
    {
        var knobs = EffectLabels.Knobs(kind).ToList();

        Assert.Equal(nameof(LayerEffect.Mix), knobs[0].Property);
        Assert.Contains(knobs, k => k.Property == nameof(LayerEffect.Mix));
    }

    /// <summary>
    /// An effect that is always at full strength cannot be softened. A kind whose
    /// table offers nothing but Mix would render identically to itself at any
    /// setting, which is a control that does nothing.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Every_effect_has_at_least_one_own_knob(EffectKind kind)
    {
        var own = EffectLabels.Knobs(kind)
            .Where(k => k.Property != nameof(LayerEffect.Mix))
            .ToList();

        Assert.True(own.Count > 0, $"{kind} offers no knob of its own");
    }

    /// <summary>
    /// A default is only usable if it is inside the range the slider offers. If
    /// <see cref="LayerEffect.Create"/> returned a value outside the parameter's
    /// own Min/Max, the panel would clamp it on first render and the shipped
    /// default would never be seen.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Every_default_is_inside_its_own_range(EffectKind kind)
    {
        var fx = LayerEffect.Create(kind);

        foreach (var (_, name) in EffectLabels.Knobs(kind))
        {
            var p = (AnimatedParam)typeof(LayerEffect)
                .GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!
                .GetValue(fx)!;

            Assert.InRange(p.Base, Math.Min(p.Min, p.Max), Math.Max(p.Min, p.Max));
        }
    }

    /// <summary>
    /// Colourise is the one effect that reads the tint. A second effect starting to
    /// use it without the table saying so would leave a tint the operator can move
    /// and the shader ignores - so this pins the mapping in both directions.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void Only_the_effects_that_paint_through_the_tint_offer_it(EffectKind kind)
    {
        Assert.Equal(kind == EffectKind.Colorize, EffectLabels.UsesTint(kind));
    }

    /// <summary>
    /// Mirror's first knob is a choice, not a magnitude. If the table ever offers it
    /// as a plain slider the operator has to guess which end of 0..1 is which, so
    /// the two have to be kept in step.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void The_axis_selector_matches_the_effect_that_has_one(EffectKind kind)
    {
        Assert.Equal(kind == EffectKind.Mirror, EffectLabels.UsesAxisSelector(kind));
    }

    /// <summary>
    /// The add bar is filled from the enum, so a kind added to
    /// <see cref="EffectKind"/> but not to <see cref="LayerEffect.Create"/> would be
    /// offered and then throw.
    /// </summary>
    [Fact]
    public void Every_effect_kind_can_be_instantiated_with_its_own_defaults()
    {
        foreach (var kind in Enum.GetValues<EffectKind>())
        {
            var fx = LayerEffect.Create(kind);

            Assert.Equal(kind, fx.Kind);
            Assert.True(fx.Enabled);
            Assert.NotEqual(Guid.Empty, fx.Id);
        }
    }

    /// <summary>
    /// Two effects created in the same session must not share an id. The id keys
    /// the feedback history and the pad's own link tracking, so a collision would
    /// make one layer's trails bleed into another's.
    /// </summary>
    [Fact]
    public void Two_links_of_the_same_kind_have_different_ids()
    {
        Assert.NotEqual(LayerEffect.Create(EffectKind.Feedback).Id,
                        LayerEffect.Create(EffectKind.Feedback).Id);
    }

    /// <summary>
    /// A chain has to survive being copied into a scene and back out again. Scenes
    /// snapshot the whole show, and an effect chain is part of the look: losing it
    /// on a scene change would mean the operator's carefully built stack silently
    /// resets every time they press a number key.
    /// </summary>
    [Fact]
    public void A_cloned_layer_keeps_its_effect_chain_independently()
    {
        var layer = new Layer { Name = "beams", Blend = BlendMode.Add };
        layer.Effects.Add(LayerEffect.Create(EffectKind.Feedback));
        layer.Effects.Add(LayerEffect.Create(EffectKind.Glow));

        var copy = layer.Clone();

        Assert.Equal(2, copy.Effects.Count);
        Assert.NotSame(layer.Effects[0], copy.Effects[0]);

        // Editing the copy must not reach back into the original, or a scene load
        // would change the show it was loaded from.
        copy.Effects.Clear();
        Assert.Equal(2, layer.Effects.Count);

        copy.Effects.Add(LayerEffect.Create(EffectKind.Pixelate));
        Assert.Equal(2, layer.Effects.Count);
    }

    /// <summary>
    /// Bypassing a link has to keep it in the chain. That is the whole point of
    /// the checkbox: an operator switching a look off and on again should not have
    /// to rebuild it, and removing the entry would also lose its parameter values.
    /// </summary>
    [Fact]
    public void A_disabled_link_still_counts_as_part_of_the_chain()
    {
        var layer = new Layer { Name = "beams" };
        var fx = LayerEffect.Create(EffectKind.Blur);
        fx.Amount = new AnimatedParam(9f, 0f, 32f);
        layer.Effects.Add(fx);
        fx.Enabled = false;

        Assert.Single(layer.Effects);
        Assert.Equal(9f, fx.Amount.Base);
        Assert.Empty(layer.ActiveEffects);
    }
}

/// <summary>
/// The EFFECTS panel, built for real and inspected as a visual tree.
/// <para>
/// <see cref="EffectPanelCoverageTests"/> proves the label table agrees with the
/// model. This proves the table is actually wired to controls, which is a different
/// failure: a row can be listed, resolve to a real parameter, and still never reach
/// the screen because the row builder skipped it. The panel is built headlessly
/// here - no window, no engine, no dispatcher loop - because the chain strips are
/// plain WPF elements and the only thing a running app would add is a way to look
/// at them.
/// </para>
/// </summary>
public class EffectPanelStructureTests
{
    /// <summary>
    /// Runs a body on a single-threaded-apartment thread and re-throws whatever
    /// it threw on the test's own thread.
    /// <para>
    /// WPF insists on STA as soon as a <see cref="Slider"/> exists - constructing
    /// one touches the input manager, which is a hard failure rather than a
    /// degraded mode. The panel's elements are never shown or measured here, so a
    /// dedicated STA thread with no dispatcher loop is enough; the exception has to
    /// be carried back by hand because xUnit only watches its own thread.
    /// </para>
    /// </summary>
    private static void Sta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("on the STA thread", failure);
    }

    /// <summary>
    /// Stand-in for the window's resource dictionary. The panel casts whatever
    /// comes back to a <see cref="System.Windows.Media.Brush"/>, so the stub has to
    /// be one - returning the key would only prove the panel is untypeable.
    /// </summary>
    private static object Brush(object key) => Brushes.White;

    private static EffectPanel Build(out StackPanel host, Layer? layer)
    {
        host = new StackPanel();
        var panel = new EffectPanel(host, Brush, () => { }, action => action());
        panel.Rebuild(layer);
        return panel;
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var d in Walk(child)) yield return d;
    }

    private static List<Slider> Sliders(StackPanel host) =>
        Walk(host).OfType<Slider>().ToList();

    [Fact]
    public void A_layer_with_no_selection_explains_itself_rather_than_showing_nothing() => Sta(() =>
    {
        var panel = Build(out var host, null);

        Assert.Equal(0, panel.Count);
        Assert.Single(host.Children);
        var text = Assert.IsType<TextBlock>(host.Children[0]);
        Assert.Contains("Select a layer", text.Text);
        Assert.Empty(Sliders(host));
    });

    /// <summary>
    /// The empty chain is the common case - most layers have no effects, and the
    /// panel is pointed at one every time the selection moves. It has to say what
    /// an empty chain costs, because "nothing here" reads as "the feature is
    /// broken" and an operator should not have to open the docs to find out.
    /// </summary>
    [Fact]
    public void An_empty_chain_says_that_it_is_the_fast_path() => Sta(() =>
    {
        var layer = new Layer { Name = "beams" };
        Build(out var host, layer);

        var text = Assert.IsType<TextBlock>(host.Children[0]);
        Assert.Contains("No effects", text.Text);
        Assert.Contains("blend state", text.Text);
        Assert.Empty(Sliders(host));
    });

    [Fact]
    public void Each_link_becomes_one_strip_with_a_control_for_every_knob() => Sta(() =>
    {
        var layer = new Layer { Name = "beams" };
        layer.Effects.Add(LayerEffect.Create(EffectKind.Blur));
        layer.Effects.Add(LayerEffect.Create(EffectKind.Colorize));
        layer.Effects.Add(LayerEffect.Create(EffectKind.Mirror));

        var panel = Build(out var host, layer);
        Assert.Equal(3, panel.Count);

        // One strip per link.
        var strips = host.Children.Cast<UIElement>().OfType<Border>().ToList();
        Assert.Equal(3, strips.Count);

        // Every knob the table lists is a control, with two substitutions: the
        // three tint channels are sliders even though the table does not list them
        // (they are one colour, not three numbers), and Mirror's axis is a combo
        // box rather than a slider. Counted from the table so a knob added to an
        // effect and forgotten in the panel fails here rather than nowhere.
        int expected = EffectLabels.Knobs(EffectKind.Blur).Count()          // 3
                     + EffectLabels.Knobs(EffectKind.Colorize).Count() + 3  // 2 + tint
                     + EffectLabels.Knobs(EffectKind.Mirror).Count() - 1;    // 3 - axis
        Assert.Equal(10, expected);
        Assert.Equal(expected, Sliders(host).Count);
    });

    [Fact]
    public void Mirror_gets_an_axis_choice_and_no_axis_slider() => Sta(() =>
    {
        var layer = new Layer { Name = "beams" };
        layer.Effects.Add(LayerEffect.Create(EffectKind.Mirror));

        Build(out var host, layer);

        var combo = Assert.Single(Walk(host).OfType<ComboBox>());
        Assert.Equal(2, combo.ItemsSource.Cast<object>().Count());
    });

    /// <summary>
    /// A control with the wrong range is worse than no control: the operator drags
    /// it to the end and the shader receives a value the panel said was impossible.
    /// The slider's own Minimum/Maximum have to be the parameter's.
    /// </summary>
    [Fact]
    public void Every_slider_spans_its_own_parameter_and_starts_at_its_value() => Sta(() =>
    {
        var layer = new Layer { Name = "beams" };
        var fx = LayerEffect.Create(EffectKind.Blur);
        fx.Amount = new AnimatedParam(20f, 0f, 48f);
        layer.Effects.Add(fx);

        Build(out var host, layer);

        var slider = Sliders(host).First(s => s.Minimum == 0 && s.Maximum == 48);
        Assert.Equal(20d, slider.Value);
    });

    /// <summary>
    /// Building the panel must not edit the show. WPF raises ValueChanged and
    /// Click while controls are being initialised, so an unguarded handler writes
    /// every value back - harmless for a slider, but it marks the project dirty and
    /// pushes a show on every rebuild, which is every time the layer selection moves.
    /// </summary>
    [Fact]
    public void Building_the_panel_does_not_touch_the_show() => Sta(() =>
    {
        var layer = new Layer { Name = "beams" };
        var fx = LayerEffect.Create(EffectKind.Blur);
        fx.Amount = new AnimatedParam(20f, 0f, 48f);
        layer.Effects.Add(fx);

        var host = new StackPanel();
        int pushes = 0;
        var panel = new EffectPanel(host, Brush, () => pushes++, action => action());
        panel.Rebuild(layer);

        Assert.Equal(0, pushes);
        Assert.False(fx.Amount.IsAnimated);
        Assert.Equal(20f, fx.Amount.Base);
    });

    [Fact]
    public void Repointing_the_panel_at_another_layer_replaces_the_chain_it_shows() => Sta(() =>
    {
        var a = new Layer { Name = "a" };
        a.Effects.Add(LayerEffect.Create(EffectKind.Blur));
        var b = new Layer { Name = "b" };
        b.Effects.Add(LayerEffect.Create(EffectKind.Kaleidoscope));
        b.Effects.Add(LayerEffect.Create(EffectKind.Wave));

        var host = new StackPanel();
        var panel = new EffectPanel(host, Brush, () => { }, action => action());

        panel.Rebuild(a);
        Assert.Equal(1, panel.Count);

        panel.Rebuild(b);
        Assert.Equal(2, panel.Count);

        panel.Rebuild(null);
        Assert.Equal(0, panel.Count);
    });

    /// <summary>
    /// RefreshLive is called from the status timer with the engine's clock. It has
    /// to be safe to call when there is nothing to refresh, and safe to call on a
    /// layer that has been deleted underneath it.
    /// </summary>
    [Fact]
    public void Live_refresh_is_safe_with_nothing_selected() => Sta(() =>
    {
        var panel = Build(out _, null);

        panel.RefreshLive(1.25);
        panel.RefreshLive(2.5);
    });
}

/// <summary>
/// The EFFECTS performance pad.
///
/// A pad is the one control a VJ reaches for without looking, so its contract is
/// narrow and absolute: one press changes the look, the next press puts it back.
/// A pad that cycles, or that clears the operator's own chain on the way out, is
/// not a shortcut - it is a trap, and the trap only gets sprung during a show.
/// </summary>
public class EffectPadTests
{
    private static Layer LayerWithOwnWork() => new()
    {
        Name = "beams",
        Effects =
        {
            LayerEffect.Create(EffectKind.Pixelate),
        },
    };

    [Fact]
    public void A_press_adds_a_look_and_the_next_press_removes_exactly_it()
    {
        var layer = LayerWithOwnWork();
        var owned = new List<Guid>();

        Assert.Equal(PerformancePads.EffectPadResult.TurnedOn,
            PerformancePads.ToggleEffectPad(new[] { layer }, owned, out int on));
        Assert.Equal(2, on);
        Assert.Equal(3, layer.Effects.Count);

        Assert.Equal(PerformancePads.EffectPadResult.TurnedOff,
            PerformancePads.ToggleEffectPad(new[] { layer }, owned, out int off));
        Assert.Equal(2, off);

        // The operator's own link is still there, in its original position, and
        // untouched - the pad came and went without moving anything they did.
        Assert.Single(layer.Effects);
        Assert.Equal(EffectKind.Pixelate, layer.Effects[0].Kind);
    }

    [Fact]
    public void Pressing_twice_leaves_the_layer_byte_for_byte_as_it_was()
    {
        var layer = LayerWithOwnWork();
        var before = layer.Effects.Select(e => (e.Kind, e.Amount.Base, e.Amount2.Base)).ToList();
        var owned = new List<Guid>();

        PerformancePads.ToggleEffectPad(new[] { layer }, owned, out _);
        PerformancePads.ToggleEffectPad(new[] { layer }, owned, out _);

        var after = layer.Effects.Select(e => (e.Kind, e.Amount.Base, e.Amount2.Base)).ToList();
        Assert.Equal(before, after);
    }

    [Fact]
    public void The_look_is_applied_to_every_target_layer()
    {
        var a = new Layer { Name = "a" };
        var b = new Layer { Name = "b" };
        var owned = new List<Guid>();

        PerformancePads.ToggleEffectPad(new[] { a, b }, owned, out int on);

        Assert.Equal(4, on);
        Assert.Equal(2, a.Effects.Count);
        Assert.Equal(2, b.Effects.Count);

        // And the two layers' links are distinct, or the feedback history keyed on
        // the effect's own identity would be shared between them.
        Assert.Empty(a.Effects.Select(e => e.Id).Intersect(b.Effects.Select(e => e.Id)));
    }

    [Fact]
    public void An_empty_stack_is_reported_rather_than_silently_doing_nothing()
    {
        var owned = new List<Guid>();

        Assert.Equal(PerformancePads.EffectPadResult.NoLayers,
            PerformancePads.ToggleEffectPad(Array.Empty<Layer>(), owned, out int n));

        Assert.Equal(0, n);
        Assert.Empty(owned);
    }

    /// <summary>
    /// If the show is edited underneath the pad - a scene load, a project open, a
    /// chain cleared by hand - the links it remembers no longer exist. The pad has
    /// to say so rather than claim it switched something off that was not there,
    /// and it must not get stuck reporting that state forever.
    /// </summary>
    [Fact]
    public void Links_removed_behind_the_pad_s_back_are_reported_not_swallowed()
    {
        var layer = LayerWithOwnWork();
        var owned = new List<Guid>();

        PerformancePads.ToggleEffectPad(new[] { layer }, owned, out _);
        layer.Effects.Clear();

        Assert.Equal(PerformancePads.EffectPadResult.NotPresent,
            PerformancePads.ToggleEffectPad(new[] { layer }, owned, out int n));

        Assert.Equal(0, n);
        Assert.Empty(owned);
    }

    [Fact]
    public void Forgetting_the_owned_links_lets_the_pad_be_pressed_again()
    {
        var layer = LayerWithOwnWork();
        var owned = new List<Guid>();

        PerformancePads.ToggleEffectPad(new[] { layer }, owned, out _);
        owned.Clear();          // what ForgetPadEffects does after a scene load

        Assert.Equal(PerformancePads.EffectPadResult.TurnedOn,
            PerformancePads.ToggleEffectPad(new[] { layer }, owned, out int on));

        Assert.Equal(2, on);
    }

    /// <summary>
    /// The look has to be made of effects the panel can show, or the operator
    /// presses a pad, sees the picture change, and finds no chain to undo it with.
    /// </summary>
    [Fact]
    public void Every_link_the_pad_adds_is_one_the_panel_can_edit()
    {
        var layer = new Layer { Name = "beams" };
        PerformancePads.ToggleEffectPad(new[] { layer }, new List<Guid>(), out _);

        Assert.NotEmpty(layer.Effects);
        foreach (var fx in layer.Effects)
        {
            var title = EffectLabels.Title(fx.Kind);
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.NotEmpty(EffectLabels.Knobs(fx.Kind));
        }

        // Feedback needs a history texture, which is keyed on the layer. Two
        // trails links on one layer would fight over the same history slot, so the
        // look has to contain exactly one.
        Assert.Single(layer.Effects, e => e.Kind == EffectKind.Feedback);
    }
}
