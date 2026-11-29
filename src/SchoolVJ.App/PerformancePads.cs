using SchoolVJ.Core;
using SchoolVJ.Core.Sources;

namespace SchoolVJ.App;

/// <summary>
/// The performance pads.
///
/// Every one of these must take effect on the next rendered frame. They write
/// through to the live <see cref="Core.Show"/> that the render thread is already
/// reading, and set engine-level volatile flags where appropriate - nothing here
/// waits for the UI to settle or for an animation to finish.
/// </summary>
public sealed class PerformancePads
{
    private readonly ShowEngineHost _host;

    public PerformancePads(ShowEngineHost host) => _host = host;

    /// <summary>Master blackout. Sticky until the operator clears it.</summary>
    public void Blackout()
    {
        _host.Engine.Blackout = true;
        _host.SetStatus("BLACKOUT", danger: true);
    }

    public void ClearBlackout()
    {
        _host.Engine.Blackout = false;
        _host.SetStatus("blackout off", danger: false);
    }

    public void ToggleBlackout()
    {
        if (_host.Engine.Blackout) ClearBlackout();
        else Blackout();
    }

    /// <summary>One-shot white flash, rate limited by the engine's strobe limiter.</summary>
    public void WhiteFlash() => _host.TriggerFlash();

    public void AllBeams()
    {
        var beams = _host.Show.Sources.OfType<BeamSource>().ToList();
        if (beams.Count == 0) { _host.SetStatus("no beams in this scene"); return; }
        foreach (var b in beams)
        {
            b.Enabled = true;
            b.Intensity = new AnimatedParam(1.4f, 0f, 8f);
        }
        _host.PushShow();
        _host.SetStatus($"all beams on ({beams.Count})");
    }

    public void BeamsRedWhite()
    {
        var beams = _host.Show.Sources.OfType<BeamSource>().ToList();
        if (beams.Count == 0) { _host.SetStatus("no beams in this scene"); return; }
        for (int i = 0; i < beams.Count; i++)
        {
            // Alternate red and white so the group reads as a pair under stage light.
            bool white = i % 2 == 1;
            beams[i].Color.SetRgb(1f, white ? 1f : 0.12f, white ? 1f : 0.16f);
            beams[i].Enabled = true;
        }
        _host.PushShow();
        _host.SetStatus("beams red / white");
    }

    public void Strobe()
    {
        var beams = _host.Show.Sources.OfType<BeamSource>().ToList();
        if (beams.Count == 0) { _host.SetStatus("no beams in this scene"); return; }

        // Toggle: the pad is a performance control, so a second press must always
        // be able to turn it back off without navigating anywhere.
        if (beams.Any(b => b.StrobeDepth.Base > 0.01f)) { StrobeOff(); return; }

        double cap = _host.Engine.StrobeMaxHz;
        foreach (var b in beams)
        {
            b.Enabled = true;
            b.Intensity = new AnimatedParam(2.2f, 0f, 8f);
            // Ask for twice the cap. The engine clamps the effective rate to the cap
            // every frame (SourceNode.StrobeFactor), so the operator always gets the
            // ceiling they set and never more, whatever the project file asks for.
            b.StrobeShape = StrobeWave.Square;
            b.StrobeHz = new AnimatedParam((float)(cap * 2.0), 0f, 60f);
            b.StrobeDepth = new AnimatedParam(1f, 0f, 1f);
            // A slow breath underneath keeps the beam from looking like a dead LED.
            b.PulseSpeed = new AnimatedParam(0.6f, 0f, 16f);
            b.PulseDepth = new AnimatedParam(0.25f, 0f, 1f);
        }
        _host.PushShow();
        _host.SetStatus($"strobe @ {cap:0.#} Hz (capped)", warn: true);
    }

    /// <summary>Stops the strobe, leaving the beams on at their normal intensity.</summary>
    public void StrobeOff()
    {
        foreach (var b in _host.Show.Sources.OfType<BeamSource>())
        {
            b.StrobeDepth = new AnimatedParam(0f, 0f, 1f);
            b.PulseDepth = new AnimatedParam(0f, 0f, 1f);
        }
        _host.Engine.ClearFlash();
        _host.PushShow();
        _host.SetStatus("strobe off");
    }

    public void Spin()
    {
        var beams = _host.Show.Sources.OfType<BeamSource>().ToList();
        if (beams.Count == 0) { _host.SetStatus("no beams in this scene"); return; }
        for (int i = 0; i < beams.Count; i++)
        {
            // Alternating direction so the group crosses rather than moving as a block.
            float dir = i % 2 == 0 ? 1f : -1f;
            float speed = 90f + i * 25f;
            beams[i].SpinSpeed = new AnimatedParam(speed * dir, -1440f, 1440f);
        }
        _host.PushShow();
        _host.SetStatus("spin");
    }

    /// <summary>What one press of the EFFECTS pad did.</summary>
    public enum EffectPadResult
    {
        /// <summary>Nothing to act on - no layers in the show, or none selected.</summary>
        NoLayers,
        /// <summary>The look is now on the target layers.</summary>
        TurnedOn,
        /// <summary>The look's own links were removed again.</summary>
        TurnedOff,
        /// <summary>
        /// The pad thought the look was on, but the links were gone - the show was
        /// edited underneath it. Reported separately from TurnedOn so the operator
        /// is not told "instant look on" when nothing was added.
        /// </summary>
        NotPresent,
    }

    /// <summary>
    /// Ids of the links the EFFECTS pad added, so the next press can take exactly
    /// those back off again.
    ///
    /// The alternative - clearing every chain on the way out - would destroy an
    /// operator's own work from a pad that is supposed to be a shortcut, and the
    /// usual way this goes wrong is the reverse: pressing twice adds two chains
    /// and the pad can never be turned off. Tracking the links it owns is the
    /// only version of "toggle" that is really a toggle.
    /// </summary>
    private readonly List<Guid> _padEffectIds = new();

    /// <summary>
    /// The EFFECTS pad: a one-tap look on the layer stack.
    ///
    /// It is a toggle, not a cycle, so that pressing it twice is always a way back -
    /// the same contract the strobe pad keeps, and the reason a VJ can rely on it
    /// under pressure. The look is trails plus a halo, because those are the two
    /// effects that read as "more light" rather than as a filter, and because
    /// together they are the cheapest way to make a beam look like it is moving
    /// through air.
    /// </summary>
    public void ToggleEffects(IEnumerable<Layer>? targets = null) =>
        Report(ToggleEffectPad(targets ?? _host.Show.Layers, _padEffectIds, out _));

    /// <summary>
    /// The pad's whole behaviour, as a pure function of the layers and the set of
    /// links it owns.
    ///
    /// Split out from the pad so it can be tested without an engine: the property
    /// that matters - press, press again, and the operator's own work is exactly
    /// as it was - is a statement about the layers, not about D3D, and testing it
    /// through a running engine would only prove the engine starts.
    /// </summary>
    public static EffectPadResult ToggleEffectPad(
        IEnumerable<Layer> targets, List<Guid> owned, out int linkCount)
    {
        var layers = targets.ToList();
        linkCount = 0;
        if (layers.Count == 0) return EffectPadResult.NoLayers;

        if (owned.Count > 0)
        {
            int removed = 0;
            foreach (var l in layers) removed += l.Effects.RemoveAll(e => owned.Contains(e.Id));
            owned.Clear();
            linkCount = removed;
            return removed > 0 ? EffectPadResult.TurnedOff : EffectPadResult.NotPresent;
        }

        foreach (var l in layers)
        {
            foreach (var fx in InstantLook())
            {
                l.Effects.Add(fx);
                owned.Add(fx.Id);
            }
        }
        linkCount = layers.Count * 2;
        return EffectPadResult.TurnedOn;
    }

    private void Report(EffectPadResult result)
    {
        switch (result)
        {
            case EffectPadResult.NoLayers:
                _host.SetStatus("no layers to effect", warn: true);
                return;
            case EffectPadResult.TurnedOn:
                _host.PushShow();
                _host.SetStatus("instant look: trails + halo");
                return;
            case EffectPadResult.TurnedOff:
                _host.PushShow();
                _host.SetStatus("instant look off");
                return;
            default:
                // The links were removed by something else. Say so and re-apply
                // rather than reporting a change that did not happen.
                _host.SetStatus("instant look was removed by hand - re-applying");
                Report(ToggleEffectPad(_host.Show.Layers, _padEffectIds, out _));
                return;
        }
    }

    /// <summary>
    /// The chain the pad applies. Feedback decays at 0.86 per frame with a slight
    /// zoom and a degree and a half of spin, which is what turns a still beam into
    /// a streak instead of a smear; the glow is kept modest because it is additive
    /// and a feedback chain already accumulates.
    /// </summary>
    private static IEnumerable<LayerEffect> InstantLook()
    {
        var trails = LayerEffect.Create(EffectKind.Feedback);
        trails.Amount = new AnimatedParam(0.86f, 0f, 0.98f);
        trails.Amount2 = new AnimatedParam(0.996f, 0.98f, 1.02f);
        trails.Amount3 = new AnimatedParam(1.5f, -45f, 45f);
        trails.Mix = new AnimatedParam(1f, 0f, 1f);
        yield return trails;

        var halo = LayerEffect.Create(EffectKind.Glow);
        halo.Amount = new AnimatedParam(14f, 0f, 96f);
        halo.Amount2 = new AnimatedParam(4f, 1f, 12f);
        halo.Amount3 = new AnimatedParam(0.5f, 0f, 4f);
        halo.Threshold = new AnimatedParam(0.2f, 0f, 2f);
        yield return halo;
    }

    /// <summary>
    /// Forgets which links the pad owns. The show has been replaced, so those ids
    /// refer to effects that no longer exist: keeping them would make the next
    /// press report "instant look is not on any of these layers" instead of
    /// applying it.
    /// </summary>
    public void ForgetPadEffects() => _padEffectIds.Clear();

    /// <summary>
    /// Returns the show to the demo state. This is the RESET pad: it must always
    /// leave the operator with something they can run, even mid-performance.
    /// </summary>
    public void Reset()
    {
        _host.LoadDemo();
        _host.SetStatus("reset to demo show");
    }

    public void TogglePlay() => _host.Engine.Playing = !_host.Engine.Playing;
}
