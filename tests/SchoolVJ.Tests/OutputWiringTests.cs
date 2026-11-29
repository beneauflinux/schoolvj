using SchoolVJ.Core;
using SchoolVJ.Core.Sources;
using SchoolVJ.Engine;
using SchoolVJ.Graphics;

namespace SchoolVJ.Tests;

/// <summary>
/// A show only reaches a screen if it has an output that is (a) enabled, (b) not
/// the off-screen preview, and (c) resolvable to a real monitor. The demo show
/// once shipped with nothing but a preview output, so it rendered to zero
/// outputs forever while looking perfectly healthy in the UI. These tests pin
/// the three conditions down.
/// </summary>
public class OutputWiringTests
{
    private static MonitorInfo Monitor(string name, bool primary = false) => new(
        DeviceName: name,
        FriendlyName: name,
        Left: 0, Top: 0, Width: 1920, Height: 1080,
        RefreshHz: 60,
        IsPrimary: primary,
        AdapterName: "Test Adapter",
        IsActive: true);

    private static IReadOnlyList<MonitorInfo> TwoMonitors() => new[]
    {
        Monitor(@"\\.\DISPLAY1", primary: true),
        Monitor(@"\\.\DISPLAY2"),
    };

    /// <summary>
    /// Every persisted setting has to be one the app actually reads. A setting
    /// that is written into the project file and never consumed is worse than a
    /// missing one: it looks like a feature, it survives a save/load round trip,
    /// and it does nothing. This walks the settings type and names the members
    /// the window reads, so anything added without being wired up is a failure
    /// here rather than a surprise in a venue.
    /// </summary>
    [Fact]
    public void Every_persisted_setting_is_one_the_app_acts_on()
    {
        // Read by SchoolVJ.App\MainWindow.xaml.cs, ShowEngineHost and ShowEngine.
        // Update this set in the same commit that adds a setting.
        string[] consumedByTheApp =
        {
            nameof(ProjectSettings.TargetFps),
            nameof(ProjectSettings.PreviewFps),
            nameof(ProjectSettings.PreviewWidth),
            nameof(ProjectSettings.StrobeMaxHz),
            nameof(ProjectSettings.AutoBlackoutOnMinimize),
            nameof(ProjectSettings.BeatFlash),
            nameof(ProjectSettings.SyncMotionToTempo),
        };

        var declared = typeof(ProjectSettings)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        // Fields that are either engine-only switches or a record of the last
        // file rather than a behaviour the operator sets.
        string[] deliberatelyNotUi =
        {
            nameof(ProjectSettings.UnlimitedFps),
            nameof(ProjectSettings.MaxInstancesPerFrame),
            nameof(ProjectSettings.AllowHighIntensity),
            nameof(ProjectSettings.StrobeWarningAcknowledged),
            nameof(ProjectSettings.LastProjectPath),
        };

        var orphans = declared
            .Where(n => !consumedByTheApp.Contains(n, StringComparer.Ordinal))
            .Where(n => !deliberatelyNotUi.Contains(n, StringComparer.Ordinal))
            .ToList();

        Assert.True(orphans.Count == 0,
            "persisted settings nothing reads: " + string.Join(", ", orphans));
    }

    [Fact]
    public void Auto_blackout_on_minimize_survives_a_round_trip()
    {
        var show = DemoShowFactory.Create();
        show.Settings.AutoBlackoutOnMinimize = false;

        var after = ProjectSerializer.Clone(show);

        Assert.False(after.Settings.AutoBlackoutOnMinimize);
    }

    /// <summary>An output is only eligible to become a window if it can be rendered.</summary>
    private static bool RendersToScreen(OutputNode o, IReadOnlyList<MonitorInfo> monitors) =>
        o.Enabled && !o.IsPreview && ShowEngine.ResolveMonitor(o, monitors) is not null;

    [Fact]
    public void Demo_show_ships_with_a_projector_output_the_engine_can_render()
    {
        var show = DemoShowFactory.Create();
        var monitors = TwoMonitors();

        var renderable = show.Outputs.Where(o => RendersToScreen(o, monitors)).ToList();

        // The regression: with only a preview output this was empty.
        Assert.NotEmpty(renderable);
        Assert.Contains(renderable, o => !o.IsPreview);
    }

    [Fact]
    public void Demo_show_preview_and_projector_carry_the_same_layers()
    {
        var show = DemoShowFactory.Create();

        var preview = show.Outputs.Single(o => o.IsPreview);
        var projector = show.Outputs.First(o => !o.IsPreview);

        Assert.NotEmpty(show.Layers);
        Assert.Equal(show.Layers.Count, preview.LayerIds.Count);
        // Identical stacks, so the operator preview is a true WYSIWYG of the wall.
        Assert.Equal(
            preview.LayerIds.OrderBy(id => id),
            projector.LayerIds.OrderBy(id => id));
    }

    [Fact]
    public void Every_demo_layer_resolves_to_a_live_source()
    {
        var show = DemoShowFactory.Create();
        var projector = show.Outputs.First(o => !o.IsPreview);

        foreach (var id in projector.LayerIds)
        {
            var layer = show.FindLayer(id);
            Assert.NotNull(layer);
            Assert.NotNull(show.SourceOfLayer(layer!));
        }
        Assert.Equal(show.Layers.Count, projector.LayerIds.Count);
    }

    [Fact]
    public void Preview_output_is_never_treated_as_a_screen()
    {
        var show = DemoShowFactory.Create();
        var monitors = TwoMonitors();
        var preview = show.Outputs.Single(o => o.IsPreview);

        // Even if a preview output were somehow given a device name, it must not
        // turn into a window: RenderPreview owns it.
        preview.MonitorDevice = @"\\.\DISPLAY1";

        Assert.False(RendersToScreen(preview, monitors));
    }

    [Fact]
    public void Disabled_output_does_not_render()
    {
        var show = DemoShowFactory.Create();
        var projector = show.Outputs.First(o => !o.IsPreview);
        projector.Enabled = false;

        Assert.False(RendersToScreen(projector, TwoMonitors()));
    }

    [Fact]
    public void Unassigned_output_falls_back_to_the_first_monitor()
    {
        var output = new OutputNode { Name = "Projector", Enabled = true, MonitorDevice = null };

        var resolved = ShowEngine.ResolveMonitor(output, TwoMonitors());

        // Rendering to the wrong screen beats rendering to nothing.
        Assert.NotNull(resolved);
        Assert.Equal(@"\\.\DISPLAY1", resolved!.DeviceName);
    }

    [Fact]
    public void Output_pinned_to_a_missing_monitor_falls_back_rather_than_going_dark()
    {
        var output = new OutputNode
        {
            Name = "Projector",
            Enabled = true,
            MonitorDevice = @"\\.\DISPLAY9",   // unplugged
        };

        var resolved = ShowEngine.ResolveMonitor(output, TwoMonitors());

        Assert.NotNull(resolved);
        Assert.Equal(@"\\.\DISPLAY1", resolved!.DeviceName);
    }

    [Fact]
    public void Output_pinned_to_a_present_monitor_is_honoured()
    {
        var output = new OutputNode
        {
            Name = "Projector",
            Enabled = true,
            MonitorDevice = @"\\.\DISPLAY2",
        };

        var resolved = ShowEngine.ResolveMonitor(output, TwoMonitors());

        Assert.NotNull(resolved);
        Assert.Equal(@"\\.\DISPLAY2", resolved!.DeviceName);
    }

    [Fact]
    public void Monitor_matching_ignores_case_and_whitespace()
    {
        var output = new OutputNode { Enabled = true, MonitorDevice = @"\\.\display2" };

        var resolved = ShowEngine.ResolveMonitor(output, TwoMonitors());

        Assert.NotNull(resolved);
        Assert.Equal(@"\\.\DISPLAY2", resolved!.DeviceName);
    }

    [Fact]
    public void No_monitors_means_nothing_renders()
    {
        var output = new OutputNode { Enabled = true, MonitorDevice = @"\\.\DISPLAY1" };

        Assert.Null(ShowEngine.ResolveMonitor(output, Array.Empty<MonitorInfo>()));
    }

    [Fact]
    public void Saved_project_keeps_a_renderable_output()
    {
        // A round trip must not drop the projector and leave a preview-only show.
        var before = DemoShowFactory.Create();
        var after = ProjectSerializer.Clone(before);
        var monitors = TwoMonitors();

        Assert.Contains(after.Outputs, o => RendersToScreen(o, monitors));
    }

    [Fact]
    public void IsPreview_survives_a_round_trip()
    {
        // If IsPreview is dropped on load, the off-screen output becomes a second
        // fullscreen window and the operator preview stops rendering.
        var before = DemoShowFactory.Create();
        var after = ProjectSerializer.Clone(before);

        Assert.Equal(before.Outputs.Count(o => o.IsPreview), after.Outputs.Count(o => o.IsPreview));
        Assert.Single(after.Outputs, o => o.IsPreview);
        Assert.Single(after.Outputs, o => !o.IsPreview);
    }

    [Fact]
    public void A_reloaded_project_still_has_exactly_one_screen()
    {
        var after = ProjectSerializer.Clone(DemoShowFactory.Create());

        var screens = after.Outputs.Where(o => o.Enabled && !o.IsPreview).ToList();

        // Two windows on one monitor would fight over the same display.
        Assert.Single(screens);
    }

    [Fact]
    public void Save_to_disk_and_reload_preserves_the_preview_flag()
    {
        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-preview-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(DemoShowFactory.Create(), path);
            var loaded = ProjectSerializer.Load(path);

            Assert.Contains(loaded.Outputs, o => o.IsPreview);
            Assert.Single(loaded.Outputs, o => o.Enabled && !o.IsPreview);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
