using SchoolVJ.Core;
using SchoolVJ.Engine;

namespace SchoolVJ.Tests;

/// <summary>
/// The automatic white flash on a beat: how much of the frame it may take, and what the
/// settings do to it.
/// </summary>
/// <remarks>
/// <para><b>Why the cap is tested harder than the amount.</b> The flash is the one part of
/// the beat feature that can hurt somebody. A fraction is a look; a full-frame white flash
/// on every beat is a strobe with a tempo, and the photosensitivity argument this
/// application makes rests on the cap being real rather than on a slider's maximum being
/// respected by the UI. A hand-edited project file is exactly the case a UI clamp does not
/// cover.</para>
/// </remarks>
public sealed class BeatFlashTests
{
    private static Show ShowWith(float amount)
    {
        var show = new Show();
        show.Settings.BeatFlash = amount;
        return show;
    }

    private static AudioLevels Beat(float pulse) => new() { Beat = pulse, IsActive = true };

    [Fact]
    public void A_new_show_flashes_lightly_on_the_beat()
    {
        // On by default: a beat tracker that appears to do nothing is the failure this
        // default exists to prevent. Small: a school projector showing a quarter-frame
        // white flash every beat is already a lot of light.
        var amount = new Show().BeatFlashAmount;

        Assert.InRange(amount, 0.05f, 0.25f);
    }

    [Fact]
    public void A_hand_edited_project_file_cannot_exceed_the_cap()
    {
        Assert.Equal(0.35f, ShowWith(0.9f).BeatFlashAmount);
        Assert.Equal(0.35f, ShowWith(50f).BeatFlashAmount);

        // Infinity is a big number and clamps like one. NaN cannot be clamped at all, so it
        // reads as nothing rather than reaching the shader.
        Assert.Equal(0.35f, ShowWith(float.PositiveInfinity).BeatFlashAmount);
        Assert.Equal(0f, ShowWith(float.NaN).BeatFlashAmount);
    }

    [Fact]
    public void A_negative_setting_flashes_nothing()
    {
        Assert.Equal(0f, ShowWith(-1f).BeatFlashAmount);
        Assert.Equal(0f, ShowWith(float.NegativeInfinity).BeatFlashAmount);
    }

    [Fact]
    public void A_full_pulse_flashes_the_set_amount()
    {
        Assert.Equal(0.2f, ShowEngine.BeatFlashFor(ShowWith(0.2f), Beat(1f), reducedMotion: false), 3);
    }

    [Fact]
    public void The_flash_follows_the_pulse_shape()
    {
        // The pulse decays between beats; the flash has to decay with it, or the frame
        // would sit washed out for the whole beat instead of accenting its start.
        Assert.Equal(0.1f, ShowEngine.BeatFlashFor(ShowWith(0.2f), Beat(0.5f), reducedMotion: false), 3);
        Assert.Equal(0f, ShowEngine.BeatFlashFor(ShowWith(0.2f), Beat(0f), reducedMotion: false), 3);
    }

    [Fact]
    public void Reduced_motion_softens_the_flash_rather_than_removing_it()
    {
        // Removing it would make the accessibility switch look like a broken feature, and
        // the point of reduced motion is a gentler flash, not a dark stage.
        Assert.Equal(0.08f, ShowEngine.BeatFlashFor(ShowWith(0.2f), Beat(1f), reducedMotion: true), 3);
    }

    [Fact]
    public void A_show_with_the_flash_switched_off_never_flashes()
    {
        Assert.Equal(0f, ShowEngine.BeatFlashFor(ShowWith(0f), Beat(1f), reducedMotion: false), 3);
    }

    [Fact]
    public void The_flash_never_exceeds_the_cap_even_when_the_setting_is_at_it()
    {
        Assert.Equal(0.35f, ShowEngine.BeatFlashFor(ShowWith(0.35f), Beat(1f), reducedMotion: false), 3);
    }

    [Fact]
    public void The_setting_is_saved_with_the_project()
    {
        var show = ShowWith(0.22f);
        show.Settings.SyncMotionToTempo = false;

        var after = ProjectSerializer.Clone(show);

        Assert.Equal(0.22f, after.Settings.BeatFlash, 3);
        Assert.False(after.Settings.SyncMotionToTempo);
    }

    [Fact]
    public void The_flash_quad_reaches_every_edge_of_the_frame()
    {
        // The vertex shader multiplies the quad by Xform.yz, and a default InstanceData
        // carries (0,0): the four corners collapse onto the centre, the quad has no area,
        // and both the beat flash and the operator's WHITE FLASH draw nothing. Every other
        // number in this feature stayed healthy while the wall stayed dark, so the geometry
        // is the thing to pin.
        var quad = ShowEngine.FlashQuad(0.18f, 16f / 9f);

        Assert.Equal(1f, quad.Xform.Y);
        Assert.Equal(1f, quad.Xform.Z);

        Assert.Equal(0f, quad.Rect.X);
        Assert.Equal(0f, quad.Rect.Y);
        Assert.Equal(16f / 9f * 0.5f, quad.Rect.Z * quad.Xform.Y, 4);
        Assert.Equal(0.5f, quad.Rect.W * quad.Xform.Z, 4);
    }

    [Fact]
    public void The_flash_quad_is_white_at_the_requested_fraction()
    {
        var quad = ShowEngine.FlashQuad(0.35f, 16f / 9f);

        // White at full brightness, with the amount carried in the alpha the shader
        // premultiplies by: 35 % alpha is 35 % of white on the wall, not a dimmer white.
        Assert.Equal(1f, quad.Color0.X);
        Assert.Equal(1f, quad.Color0.Y);
        Assert.Equal(1f, quad.Color0.Z);
        Assert.Equal(1f, quad.ColorMod.Z);
        Assert.Equal(0.35f, quad.ColorMod.W, 4);
    }

    [Fact]
    public void The_flash_quad_alpha_is_clamped_and_never_negative()
    {
        Assert.Equal(1f, ShowEngine.FlashQuad(5f, 1f).ColorMod.W);
        Assert.Equal(0f, ShowEngine.FlashQuad(-1f, 1f).ColorMod.W);
    }

    [Fact]
    public void A_beat_reaches_the_frame_even_with_no_one_shot_latched()
    {
        // The hop this covers: BeatFlashFor's number has to become the frame's Flash, or
        // the whole feature is a calculation nothing draws.
        Assert.Equal(0.18f, ShowEngine.ComposeFlash(latched: false, peak: 0f, beat: 0.18f), 3);
    }

    [Fact]
    public void A_one_shot_outranks_a_small_beat()
    {
        // The operator's WHITE FLASH is a full frame; adding a beat fraction on top of it
        // would ask the HDR buffer to clip rather than look brighter.
        Assert.Equal(1f, ShowEngine.ComposeFlash(latched: true, peak: 1f, beat: 0.18f), 3);
        Assert.Equal(0.5f, ShowEngine.ComposeFlash(latched: true, peak: 0.5f, beat: 0.18f), 3);
    }

    [Fact]
    public void The_beat_half_is_capped_where_it_meets_the_frame()
    {
        Assert.Equal(0.35f, ShowEngine.ComposeFlash(latched: false, peak: 0f, beat: 5f), 3);
        Assert.Equal(0f, ShowEngine.ComposeFlash(latched: false, peak: 0f, beat: -5f), 3);
        Assert.Equal(0f, ShowEngine.ComposeFlash(latched: false, peak: 0f, beat: 0f), 3);
    }
}
