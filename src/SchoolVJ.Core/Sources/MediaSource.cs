using System.Numerics;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core.Sources;

/// <summary>How a clip's own aspect ratio is reconciled with the generator quad.</summary>
public enum MediaFit
{
    /// <summary>Fill the quad exactly; the clip is squashed if the ratios differ.</summary>
    Stretch,
    /// <summary>Whole clip visible, black bars on the short axis. Never crops.</summary>
    Fit,
    /// <summary>Quad filled, the long axis cropped. Never letterboxes.</summary>
    Cover,
    /// <summary>Whole clip visible, and the bars are treated as transparent so the
    /// layers underneath show through instead of black.</summary>
    FitTransparent,
}

/// <summary>
/// A decoded video, still image or animation, sampled as a texture.
///
/// MediaSource is deliberately almost empty. It holds the *intent* - which file, at
/// what speed, fitted how - and none of the decoder. The decoder is a live D3D and
/// COM object owned by the graphics layer, it needs a device, and putting it on the
/// model would make a project file depend on it. That split is also why this class
/// has no way to report whether its file actually opened: the answer lives in
/// <c>MediaAtlas</c> and is logged there, because a model that could not open a file
/// but could not say so is how a show ends up silently dark.
///
/// The UV rect of the clip's current frame is not stored here either. It is
/// resolved per frame by the renderer, because the atlas layout depends on which
/// other clips are on stage and would not survive being saved into a show.
///
/// A clip with no file is not an error. It is the state a source is in between being
/// added and having a file chosen, and it draws nothing.
/// </summary>
public sealed class MediaSource : SourceNode
{
    public MediaSource()
    {
        Name = "Clip";
        // White: a clip is imagery, not a light. The operator tints it from here the
        // same way they would a gradient, and a default of white means an untinted
        // clip is the clip.
        Color.SetRgb(1f, 1f, 1f);
        Intensity = new AnimatedParam(1f, 0f, 4f);
    }

    // ---- the clip -----------------------------------------------------------

    /// <summary>
    /// Absolute path to the clip. Empty means no clip, which is a legal state.
    ///
    /// Absolute because a project file is opened from somewhere else on a different
    /// day. A relative path here resolves against whatever directory the process
    /// happens to be in, and the failure is a black rectangle rather than an error.
    /// <see cref="SchoolVJJson"/> is where a relative path from a hand-edited file
    /// is resolved against the project; it is the only place that knows where the
    /// project lives.
    /// </summary>
    public string FilePath { get; set; } = "";

    /// <summary>Restart at the end instead of holding the last frame.</summary>
    public bool Loop { get; set; } = true;

    /// <summary>Playback rate. 1 = real time, 0 = held, negative = reversed.</summary>
    public AnimatedParam Speed { get; set; } = new(1f, -4f, 4f);

    /// <summary>Holds the current frame and ignores time. The clip's own transport.</summary>
    public bool Paused { get; set; }

    /// <summary>How the clip's aspect ratio is reconciled with the quad.</summary>
    public MediaFit Fit { get; set; } = MediaFit.FitTransparent;

    /// <summary>Start offset into the clip in seconds, for lining a beat up.</summary>
    public AnimatedParam Offset { get; set; } = new(0f, -3600f, 3600f);

    // ---- look --------------------------------------------------------------

    /// <summary>Extra brightness on top of the clip's own levels.</summary>
    public AnimatedParam Gain { get; set; } = new(1f, 0f, 8f);

    /// <summary>Contrast around mid grey, 1 = unchanged.</summary>
    public AnimatedParam Contrast { get; set; } = new(1f, 0f, 4f);

    // Deliberately no Opacity here. Every source already has Color.Alpha, and a Layer has
    // its own Opacity in the LAYERS panel - a third alpha control on the clip panel would
    // be one more thing that reads as meaningful and multiplies twice. Two is enough.

    /// <summary>
    /// Sobel edge strength. 0 is the clip as decoded, which is the right default -
    /// a video is its own image and over-sharpening it is the operator's choice, not the
    /// engine's. This exists because a projector throws away most of the apparent
    /// resolution a clip has, and a soft clip goes to mush on a wall while a bitmapped
    /// logo needs exactly the opposite treatment.
    /// </summary>
    public AnimatedParam Sharpen { get; set; } = new(0f, 0f, 4f);

    /// <summary>Rotation of the clip inside its quad, in degrees.</summary>
    public AnimatedParam SpinClip { get; set; } = new(0f, -360f, 360f);

    public override ShaderKind Shader => ShaderKind.Media;

    /// <summary>
    /// The quad is the whole frame. A clip has no natural size in frame units - it
    /// has a pixel size, and <see cref="Fit"/> reconciles the two - so the quad is
    /// the frame and the transform positions it.
    ///
    /// </summary>
    [JsonIgnore]
    public override Vector2 LocalHalfSize => new(0.5f, 0.5f);

    protected override float LocalPadding => 0f;

    /// <summary>
    /// Everything about the clip that the show decides.
    ///
    /// <para>Four slots are written here and four by
    /// <c>FrameRenderer.WriteMediaParams</c> immediately afterwards. The split is
    /// deliberate: the clip's aspect ratio, its rectangle in the atlas, whether it has
    /// decoded anything yet and how big the atlas is are all facts about the machine and
    /// the moment, which the model cannot know and must not pretend to.</para>
    ///
    /// <para>Filling those in here instead would mean a model type reaching into the
    /// renderer, and the alternative - leaving them at zero - is worse: the shader would
    /// read a clip's aspect of 1.0 and draw a 16:9 clip as a square.</para>
    /// </summary>
    protected override void WriteShapeParams(ref InstanceData d, in FrameContext f, Vector2 halfSize)
    {
        // A.x is left for the renderer: the clip's own aspect ratio.
        // A.y is the quad's, which is the output's - the quad is the whole frame.
        d.A = new Vector4(1f, f.Aspect, (float)Fit, 1f);

        // B: sharpen, gain, contrast, and whether the letterbox is transparent rather
        // than black. The last one is the difference between "the clip fits" and "the
        // clip fits and you can see the layer under it through the bars".
        d.B = new Vector4(
            Sharpen.Evaluate(f.Time, f),
            Gain.Evaluate(f.Time, f),
            Contrast.Evaluate(f.Time, f),
            Fit == MediaFit.FitTransparent ? 1f : 0f);

        // C.x: clip spin. C.y and C.zw are the renderer's - "has a frame" and the atlas
        // texel size.
        d.C = new Vector4(MathUtil.DegToRad(SpinClip.Evaluate(f.Time, f)), 0f, 0f, 0f);

        // D is entirely the renderer's: the clip's rectangle in the atlas.

        // Alpha comes from Color.Alpha, which every source has and every shader already
        // resolves through ResolveColor. E, F and G are unused: they are not forwarded to
        // the fragment stage, so a parameter written there would be a control that moves
        // and changes nothing.
    }
}
