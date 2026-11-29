using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.Tests;

/// <summary>The document model: sources, layers, outputs, scenes.</summary>
public class ShowModelTests
{
    private static Show BuildShow(int beams = 3)
    {
        var show = new Show { Name = "Test" };
        for (int i = 0; i < beams; i++)
            show.AddSource(new BeamSource { Name = $"Beam {i}" }, show.Outputs);
        return show;
    }

    [Fact]
    public void AddSource_creates_a_layer_and_wires_the_outputs()
    {
        var show = new Show();
        show.Outputs.Add(new OutputNode { Name = "Front", Enabled = true });

        var layer = show.AddSource(new BeamSource { Name = "B1" }, show.Outputs);

        Assert.Single(show.Sources);
        Assert.Single(show.Layers);
        Assert.Contains(layer.Id, show.Outputs[0].LayerIds);
    }

    [Fact]
    public void AddSource_skips_disabled_outputs()
    {
        var show = new Show();
        show.Outputs.Add(new OutputNode { Name = "Front", Enabled = false });
        show.AddSource(new BeamSource(), show.Outputs);
        Assert.Empty(show.Outputs[0].LayerIds);
    }

    [Fact]
    public void A_beam_layer_defaults_to_additive()
    {
        var show = new Show();
        // Beams are light: they must add, not paint over what is behind them.
        Assert.Equal(BlendMode.Add, show.AddSource(new BeamSource()).Blend);
        Assert.Equal(BlendMode.Normal, show.AddSource(new SolidSource()).Blend);
    }

    [Fact]
    public void RemoveSource_removes_its_layers_and_its_output_wiring()
    {
        var show = BuildShow();
        show.Outputs.Add(new OutputNode { Name = "Front", Enabled = true });
        var doomed = show.Sources[1];
        // Wire every existing layer to the output first.
        foreach (var l in show.Layers) show.Outputs[0].LayerIds.Add(l.Id);
        int layerCount = show.Layers.Count;
        var doomedLayers = show.Layers.Where(l => l.SourceId == doomed.Id).Select(l => l.Id).ToList();

        Assert.True(show.RemoveSource(doomed.Id));

        Assert.Equal(layerCount - doomedLayers.Count, show.Layers.Count);
        Assert.Null(show.FindSource(doomed.Id));
        // No dangling reference may be left in any output.
        Assert.DoesNotContain(show.Outputs[0].LayerIds, id => show.FindLayer(id) is null);
        foreach (var id in doomedLayers)
            Assert.DoesNotContain(id, show.Outputs[0].LayerIds);
    }

    [Fact]
    public void RemoveSource_of_an_unknown_id_is_a_no_op()
    {
        var show = BuildShow();
        int before = show.Sources.Count;
        Assert.False(show.RemoveSource(Guid.NewGuid()));
        Assert.Equal(before, show.Sources.Count);
    }

    [Fact]
    public void MoveLayer_moves_the_requested_layer_up()
    {
        var show = BuildShow(3);
        var a = show.Layers[0];
        var b = show.Layers[1];
        var c = show.Layers[2];

        show.MoveLayer(b.Id, -1);

        Assert.Equal(
            new[] { b.Id, a.Id, c.Id },
            show.Layers.Select(l => l.Id));
    }

    [Fact]
    public void MoveLayer_moves_the_requested_layer_down()
    {
        var show = BuildShow(3);
        var a = show.Layers[0];
        var b = show.Layers[1];
        var c = show.Layers[2];

        show.MoveLayer(b.Id, +1);

        Assert.Equal(
            new[] { a.Id, c.Id, b.Id },
            show.Layers.Select(l => l.Id));
    }

    [Fact]
    public void MoveLayer_clamps_at_the_ends()
    {
        var show = BuildShow(3);
        var first = show.Layers[0].Id;
        var last = show.Layers[2].Id;

        show.MoveLayer(first, -1);
        show.MoveLayer(last, +1);

        Assert.Equal(first, show.Layers[0].Id);
        Assert.Equal(last, show.Layers[2].Id);
    }

    [Fact]
    public void MoveLayer_by_more_than_one_overshoot_clamps()
    {
        var show = BuildShow(4);
        var target = show.Layers[0].Id;
        show.MoveLayer(target, +99);
        Assert.Equal(target, show.Layers[^1].Id);
    }

    [Fact]
    public void MoveLayer_of_an_unknown_id_changes_nothing()
    {
        var show = BuildShow(3);
        var before = show.Layers.Select(l => l.Id).ToList();
        show.MoveLayer(Guid.NewGuid(), 1);
        Assert.Equal(before, show.Layers.Select(l => l.Id));
    }

    [Fact]
    public void MoveLayer_is_a_permutation()
    {
        // Whatever the delta, no layer may be lost or duplicated.
        var show = BuildShow(5);
        var before = show.Layers.Select(l => l.Id).OrderBy(x => x).ToList();
        foreach (var l in show.Layers.ToList())
            show.MoveLayer(l.Id, +1);
        var after = show.Layers.Select(l => l.Id).OrderBy(x => x).ToList();
        Assert.Equal(before, after);
    }

    [Fact]
    public void MoveLayer_on_an_empty_show_does_not_throw()
    {
        var show = new Show();
        show.MoveLayer(Guid.NewGuid(), 1);
        Assert.Empty(show.Layers);
    }

    [Fact]
    public void RemoveLayer_unwires_it_from_every_output()
    {
        var show = BuildShow(2);
        show.Outputs.Add(new OutputNode { Name = "Front", Enabled = true });
        var layer = show.Layers[0];
        show.Outputs[0].LayerIds.Add(layer.Id);

        Assert.True(show.RemoveLayer(layer.Id));
        Assert.DoesNotContain(layer.Id, show.Outputs[0].LayerIds);
    }

    // ---- scenes ------------------------------------------------------------

    [Fact]
    public void CaptureScene_snapshots_the_whole_show()
    {
        var show = BuildShow(2);
        show.Outputs.Add(new OutputNode { Name = "Front", Enabled = true, MonitorDevice = @"\\.\DISPLAY1" });

        var scene = show.CaptureScene("Blinder");

        Assert.Equal("Blinder", scene.Name);
        Assert.Equal(scene.Id, show.Scenes.ActiveScene);
        Assert.Equal(show.Sources.Count, scene.State.Sources.Count);
        Assert.Equal(show.Layers.Count, scene.State.Layers.Count);
        Assert.Equal(show.Outputs.Count, scene.State.Outputs.Count);
    }

    [Fact]
    public void CaptureScene_is_a_snapshot_not_a_live_reference()
    {
        var show = BuildShow(2);
        var scene = show.CaptureScene("Before");
        int captured = scene.State.Sources.Count;

        show.AddSource(new CircleSource(), show.Outputs);

        // The scene must still show the world as it was.
        Assert.Equal(captured, scene.State.Sources.Count);
    }

    [Fact]
    public void LoadScene_restores_the_captured_state()
    {
        var show = BuildShow(2);
        var scene = show.CaptureScene("Two beams");
        var sceneSources = scene.State.Sources.Select(s => s.Name).ToList();

        show.RemoveSource(show.Sources[0].Id);
        Assert.Single(show.Sources);

        Assert.True(show.LoadScene(scene.Id));
        Assert.Equal(sceneSources, show.Sources.Select(s => s.Name));
    }

    [Fact]
    public void LoadScene_reports_an_unknown_id_instead_of_throwing()
    {
        var show = BuildShow();
        int before = show.Sources.Count;
        Assert.False(show.LoadScene(Guid.NewGuid()));
        Assert.Equal(before, show.Sources.Count);
    }

    [Fact]
    public void Scenes_do_not_alias_each_other()
    {
        var show = BuildShow(2);
        var a = show.CaptureScene("A");
        var b = show.CaptureScene("B");

        show.Sources[0].Name = "renamed";
        show.LoadScene(a.Id);

        var other = show.Scenes.Scenes.First(s => s.Id == b.Id);
        Assert.NotEqual("renamed", other.State.Sources[0].Name);
    }

    [Fact]
    public void Editing_marks_the_show_dirty()
    {
        var show = new Show { Dirty = false };
        show.AddSource(new BeamSource());
        Assert.True(show.Dirty);
    }
}

/// <summary>Project files must survive a save/load round trip unchanged.</summary>
public class SerializationTests
{
    private static Show RichShow()
    {
        var show = DemoShowFactory.Create();
        show.Settings.StrobeMaxHz = 9.5;
        show.Settings.PreviewWidth = 800;

        var beam = show.Sources.OfType<BeamSource>().First();
        beam.StrobeHz = new AnimatedParam(6f, 0f, 60f);
        beam.StrobeDepth = new AnimatedParam(0.8f, 0f, 1f);
        beam.StrobeShape = StrobeWave.Sine;
        beam.Color.SetRgb(0.25f, 0.5f, 0.75f);
        beam.Transform.RotationDeg = new AnimatedParam(33f, -360f, 360f);

        var layer = show.Layers[0];
        layer.Blend = BlendMode.Overlay;
        layer.Opacity = new AnimatedParam(0.65f, 0f, 1f);

        show.CaptureScene("Test scene");
        return show;
    }

    [Fact]
    public void Round_trip_preserves_source_identity_and_wiring()
    {
        var before = RichShow();
        var after = ProjectSerializer.Clone(before);

        Assert.Equal(before.Sources.Count, after.Sources.Count);
        Assert.Equal(before.Layers.Count, after.Layers.Count);
        Assert.Equal(before.Outputs.Count, after.Outputs.Count);

        for (int i = 0; i < before.Sources.Count; i++)
        {
            Assert.Equal(before.Sources[i].Id, after.Sources[i].Id);
            Assert.Equal(before.Sources[i].GetType(), after.Sources[i].GetType());
            Assert.Equal(before.Sources[i].Name, after.Sources[i].Name);
        }
        for (int i = 0; i < before.Layers.Count; i++)
        {
            Assert.Equal(before.Layers[i].Id, after.Layers[i].Id);
            Assert.Equal(before.Layers[i].SourceId, after.Layers[i].SourceId);
            Assert.Equal(before.Layers[i].Blend, after.Layers[i].Blend);
        }
    }

    [Fact]
    public void Round_trip_preserves_settings_and_scenes()
    {
        var before = RichShow();
        var after = ProjectSerializer.Clone(before);

        Assert.Equal(9.5, after.Settings.StrobeMaxHz, 4);
        Assert.Equal(800, after.Settings.PreviewWidth);
        Assert.Equal(before.Scenes.Scenes.Count, after.Scenes.Scenes.Count);
        Assert.Equal(before.Scenes.Scenes[0].Name, after.Scenes.Scenes[0].Name);
        Assert.Equal(
            before.Scenes.Scenes[0].State.Sources.Count,
            after.Scenes.Scenes[0].State.Sources.Count);
    }

    [Fact]
    public void Round_trip_preserves_colour_and_transform()
    {
        var before = RichShow();
        var after = ProjectSerializer.Clone(before);
        var b0 = before.Sources.OfType<BeamSource>().First();
        var a0 = after.Sources.OfType<BeamSource>().First();

        Assert.Equal(b0.Color.R, a0.Color.R, 4);
        Assert.Equal(b0.Color.G, a0.Color.G, 4);
        Assert.Equal(b0.Color.B, a0.Color.B, 4);
        Assert.Equal(b0.Transform.RotationDeg.Base, a0.Transform.RotationDeg.Base, 4);
        Assert.Equal(b0.StrobeShape, a0.StrobeShape);
        Assert.Equal(b0.StrobeHz.Base, a0.StrobeHz.Base, 4);
    }

    [Fact]
    public void Round_trip_preserves_modulators_and_tracks()
    {
        var before = new Show();
        var beam = new BeamSource { Name = "Animated" };
        beam.Intensity.Modulators.Add(new OscillatorModulator
        {
            Kind = ModulatorKind.Triangle, Rate = 0.25f, Amount = 0.4f, Phase = 30f,
        });
        beam.Intensity.Track = new AnimationTrack
        {
            Loop = true, Duration = 8,
            Keys = { new Keyframe(0, 0f), new Keyframe(4, 1f, EasingKind.Linear) },
        };
        before.AddSource(beam, before.Outputs);

        var after = ProjectSerializer.Clone(before);
        var b0 = after.Sources.OfType<BeamSource>().Single();

        Assert.True(b0.Intensity.IsAnimated);
        var osc = Assert.IsType<OscillatorModulator>(b0.Intensity.Modulators.Single());
        Assert.Equal(ModulatorKind.Triangle, osc.Kind);
        Assert.Equal(0.25f, osc.Rate, 4);
        Assert.Equal(30f, osc.Phase, 4);

        Assert.NotNull(b0.Intensity.Track);
        Assert.Equal(8, b0.Intensity.Track!.Duration, 4);
        Assert.Equal(2, b0.Intensity.Track.Keys.Count);
    }

    [Theory]
    [InlineData(@"C:\shows\Demo.schoolvj.json", "Demo")]
    [InlineData(@"C:\shows\Demo.SCHOOLVJ.JSON", "Demo")]
    [InlineData(@"C:\shows\plain.json", "plain.json")]
    [InlineData(@"C:\shows\noextension", "noextension")]
    [InlineData(@"C:\shows\a.b.schoolvj.json", "a.b")]
    public void Project_name_comes_from_the_path(string path, string expected) =>
        Assert.Equal(expected, ProjectSerializer.NameFromPath(path));

    [Fact]
    public void Every_generator_type_survives_the_round_trip()
    {
        var before = new Show();
        before.AddSource(new SolidSource(), before.Outputs);
        before.AddSource(new GradientSource(), before.Outputs);
        before.AddSource(new RectangleSource(), before.Outputs);
        before.AddSource(new CircleSource(), before.Outputs);
        before.AddSource(new BeamSource(), before.Outputs);

        var after = ProjectSerializer.Clone(before);

        Assert.Equal(
            new[] { "solid", "gradient", "rectangle", "circle", "beam" },
            after.Sources.Select(s => s.GetType().Name.Replace("Source", string.Empty).ToLowerInvariant()));
    }

    [Fact]
    public void Save_and_load_are_stable()
    {
        var show = RichShow();
        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(show, path);
            string first = File.ReadAllText(path);

            var loaded = ProjectSerializer.Load(path);
            ProjectSerializer.Save(loaded, path);
            string second = File.ReadAllText(path);

            Assert.False(show.Dirty);
            Assert.Equal(path, loaded.FilePath);

            // The name must come back clean, not with a leftover ".schoolvj".
            Assert.DoesNotContain(".schoolvj", show.Name);
            Assert.Equal(Path.GetFileName(path), loaded.Name + ProjectSerializer.FileExtension);

            // A save/load/save cycle must be a fixed point: no timestamps, no
            // reordering, no values drifting on each round trip.
            Assert.Equal(first, second);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Save_replaces_the_previous_file_in_full()
    {
        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            var first = new Show { Name = "first" };
            first.AddSource(new BeamSource(), first.Outputs);
            first.AddSource(new CircleSource(), first.Outputs);
            ProjectSerializer.Save(first, path);

            var second = new Show { Name = "second" };
            second.AddSource(new SolidSource(), second.Outputs);
            ProjectSerializer.Save(second, path);

            var loaded = ProjectSerializer.Load(path);

            // Saving derives the show name from the file name, so compare content.
            Assert.Single(loaded.Sources);
            Assert.IsType<SolidSource>(loaded.Sources[0]);
            // The temp file used for the atomic replace must not be left behind.
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Loading_a_corrupt_file_throws_rather_than_returning_an_empty_show()
    {
        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            File.WriteAllText(path, "{ this is not json");
            Assert.ThrowsAny<Exception>(() => ProjectSerializer.Load(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Non_finite_bounds_are_written_as_named_literals()
    {
        // Every built-in generator parameter is bounded, but a parameter the
        // operator (or a future generator) creates unbounded still has to
        // round-trip. Plain JSON has no literal for infinity, so silently losing
        // the limit would clamp the parameter to a range nobody asked for.
        var show = new Show();
        var beam = new BeamSource();
        beam.Length = new AnimatedParam { Base = 0.5f };   // unbounded by default
        show.AddSource(beam, show.Outputs);

        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(show, path);
            string json = File.ReadAllText(path);
            Assert.Contains("Infinity", json);

            var back = ProjectSerializer.Load(path);
            var loaded = back.Sources.OfType<BeamSource>().Single();
            Assert.True(float.IsPositiveInfinity(loaded.Length.Max));
            Assert.True(float.IsNegativeInfinity(loaded.Length.Min));
            Assert.Equal(0.5f, loaded.Length.Base, 4);

            // A bounded parameter must come back bounded, and stay numeric.
            Assert.Equal(0.0005f, loaded.Width.Min, 4);
            Assert.Equal(2f, loaded.Width.Max, 4);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Bounded_parameters_stay_plain_numbers_in_the_file()
    {
        // Readability of the project file is a feature; the converter must only
        // reach for strings where JSON has no other option.
        var show = new Show();
        show.AddSource(new BeamSource(), show.Outputs);
        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(show, path);
            string json = File.ReadAllText(path);
            Assert.DoesNotContain("Infinity", json);
            Assert.Contains("\"max\": 8", json.Replace("\r\n", "\n"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void NaN_bounds_also_round_trip()
    {
        var show = new Show();
        var beam = new BeamSource();
        beam.Length = new AnimatedParam { Base = 1f, Min = float.NaN, Max = float.NaN };
        show.AddSource(beam, show.Outputs);

        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(show, path);
            var back = ProjectSerializer.Load(path);
            var loaded = back.Sources.OfType<BeamSource>().Single();
            Assert.True(float.IsNaN(loaded.Length.Min));
            Assert.True(float.IsNaN(loaded.Length.Max));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// An effect's tint is three channels with no alpha and no setters.
    ///
    /// That shape is the one System.Text.Json handles through a constructor rather
    /// than through property setters, and it failed silently: a saved project came
    /// back with a black tint, so a colourised layer reopened as a black rectangle
    /// and nothing anywhere reported a problem. It only surfaced once the demo show
    /// grew an effect, because until then no project on disk had ever contained a
    /// tint. Pinned here so the next value type added to the model is checked
    /// against the same thing.
    /// </summary>
    [Fact]
    public void An_effect_tint_survives_the_round_trip()
    {
        var layer = new Layer { Name = "tinted" };
        var fx = LayerEffect.Create(EffectKind.Colorize);
        fx.Tint = new Color3(0.25f, 0.5f, 0.75f);
        layer.Effects.Add(fx);

        var show = new Show { Name = "tint" };
        show.AddSource(new CircleSource(), show.Outputs);
        show.Layers.Add(layer);

        string path = Path.Combine(Path.GetTempPath(), $"schoolvj-test-{Guid.NewGuid():N}.schoolvj.json");
        try
        {
            ProjectSerializer.Save(show, path);
            var back = ProjectSerializer.Load(path);
            var loaded = back.Layers.Single(l => l.Name == "tinted").Effects.Single();

            Assert.Equal(EffectKind.Colorize, loaded.Kind);
            Assert.Equal(0.25f, loaded.Tint.R);
            Assert.Equal(0.5f, loaded.Tint.G);
            Assert.Equal(0.75f, loaded.Tint.B);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
