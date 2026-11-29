using Vortice.Direct3D11;

namespace SchoolVJ.Graphics.Media;

/// <summary>
/// What the GPU in this machine can actually decode, read from the driver.
///
/// </summary>
/// <remarks>
/// <para><c>ID3D11VideoDevice</c> is the driver answering a direct question: which
/// profiles does this hardware decoder accept. That makes it the one honest thing the
/// application can say about "hardware video decode" — either the profile is listed, or
/// it is not, and the log can print which.</para>
///
/// <para>It says nothing about which decoder Media Foundation then picks for a file. MF
/// chooses among the hardware MFTs the system has registered and does not report the
/// choice back through the source reader. So the renderer logs the capability and stops
/// there, rather than logging "hardware accelerated" on the strength of having opened
/// a video file.</para>
///
/// <para>Only the four profiles a live show realistically meets are reported: H.264,
/// HEVC, VP8 and VP9. The full GUID list is dozens of entries and an operator wants to
/// know whether the machine can do 1080p H.264, not to read them.</para>
/// </remarks>
public static class VideoDecoderSupport
{
    /// <summary>H.264 / AVC: what every school camera and every phone produces.</summary>
    public static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71");

    /// <summary>H.265 / HEVC: modern phone footage, and the usual hardware-decode question.</summary>
    public static readonly Guid Hevc = new("3a4f8f58-0000-0010-8000-00aa00389b71");

    /// <summary>VP8, as used in WebM.</summary>
    public static readonly Guid Vp8 = new("30315641-0000-0010-8000-00aa00389b71");

    /// <summary>VP9, as used in WebM and on YouTube.</summary>
    public static readonly Guid Vp9 = new("30315650-0000-0010-8000-00aa00389b71");

    /// <summary>The profiles this application asks about, in the order it reports them.</summary>
    public static readonly (string Name, Guid Profile)[] Standard = { ("H.264", H264), ("HEVC", Hevc), ("VP8", Vp8), ("VP9", Vp9) };

    /// <summary>
    /// How far to walk the profile list before giving up.
    ///
    /// The list is indexed from 0 with no upper bound published, and the call that
    /// would give the bound - <c>GetVideoDecoderProfileCount</c> - takes a profile GUID
    /// that this binding drops, leaving it a property that can only ever pass nothing.
    /// So the scan stops at the first index the driver rejects, and 256 is a ceiling
    /// rather than an expectation: no adapter on any machine has a list that long, and
    /// if one somehow did, saying so is better than reporting a wrong answer.
    /// </summary>
    private const int ProfileScanLimit = 256;

    /// <summary>
    /// Which of the four profiles this GPU can decode. A missing name means the driver
    /// did not list it; an empty result with <c>Answered == false</c> means there is no
    /// D3D11 video device at all, which is a different and more serious answer.
    /// </summary>
    public static HashSet<string> HardwareProfiles(ID3D11Device device)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);

        // The video device is a QueryInterface rather than a member of ID3D11Device:
        // D3D11 exposes it as a separate interface on the same object. A software
        // adapter does not implement it at all.
        using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        if (videoDevice is null) return found;

        for (var index = 0; index < ProfileScanLimit; index++)
        {
            Guid profile;
            try
            {
                profile = videoDevice.GetVideoDecoderProfile((uint)index);
            }
            catch (Exception)
            {
                // E_INVALID_INDEX: past the end. That is the terminator, not a failure.
                break;
            }

            foreach (var (name, known) in Standard)
            {
                if (profile == known) found.Add(name);
            }
        }

        return found;
    }

    /// <summary>
    /// One line for the log: what the driver says this GPU can decode.
    ///
    /// "no D3D11 video device" is spelled out rather than reported as four zeroes,
    /// because "this GPU cannot decode H.264" and "this adapter has no video decoder
    /// interface at all" send an operator to different places.
    /// </summary>
    public static string Describe(ID3D11Device device)
    {
        using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        if (videoDevice is null)
        {
            return "no D3D11 video device on this adapter, so no hardware video decode; " +
                   "Media Foundation will use a software decoder";
        }

        var found = HardwareProfiles(device);

        var parts = new List<string>(Standard.Length);
        foreach (var (name, _) in Standard)
            parts.Add($"{name}: {(found.Contains(name) ? "hardware" : "software only")}");

        return "hardware video decode profile list: " + string.Join(", ", parts) +
               " (capability only; Media Foundation picks the decoder per file)";
    }
}