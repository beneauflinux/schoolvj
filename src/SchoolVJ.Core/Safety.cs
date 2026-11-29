namespace SchoolVJ.Core;

/// <summary>
/// Photo-sensitivity safety. SchoolVJ drives real projectors pointed at an audience,
/// so the strobe path is rate limited in one place and every caller goes through it.
/// </summary>
public sealed class StrobeLimiter
{
    /// <summary>Hard ceiling on flash frequency, in flashes per second.</summary>
    public const double AbsoluteMaxHz = 20.0;

    public double MaxHz { get; set; } = 12.0;
    public double MinOnSeconds { get; set; } = 1.0 / 20.0;
    public double MinOffSeconds { get; set; } = 1.0 / 20.0;

    /// <summary>Set while the operator has reduced-motion mode is on: strobes are clamped, never blocked.</summary>
    public bool ReducedMotion { get; set; }

    private double _lastToggle = double.NegativeInfinity;
    private bool _state;

    public void Configure(double maxHz)
    {
        MaxHz = Math.Clamp(maxHz, 1.0, AbsoluteMaxHz);
        MinOnSeconds = 1.0 / AbsoluteMaxHz;
        MinOffSeconds = 1.0 / AbsoluteMaxHz;
    }

    /// <summary>
    /// Requests a flash. Returns true only if the transition is allowed at this
    /// instant; otherwise the previous state is held. The interval between granted
    /// transitions can never be shorter than 1/MaxHz.
    /// </summary>
    public bool Step(bool requested, double now)
    {
        if (requested == _state)
        {
            _lastToggle = Math.Max(_lastToggle, now);
            return true;
        }

        double minGap = ReducedMotion ? Math.Max(1.0 / MaxHz, 1.0 / AbsoluteMaxHz)
                                      : 1.0 / MaxHz;
        if (now - _lastToggle < minGap)
            return false;

        _lastToggle = now;
        _state = requested;
        return true;
    }

    public void Reset()
    {
        _state = false;
        _lastToggle = double.NegativeInfinity;
    }
}

/// <summary>Warning text shown before the first strobe of a session.</summary>
public static class SafetyNotice
{
    public const string StrobeWarning =
        "Achtung: Schnelle Lichtwechsel (Strobe/Blitz) können bei empfindlichen Menschen " +
        "Photosensitivität auslösen und Unwohlsein oder Krampfanfälle verursachen. " +
        "Beschränken Sie die Blitzfrequenz auf maximal 12 Blitze pro Sekunde, vermeiden Sie " +
        "Stroboskop-Effekte direkt vor den Augen des Publikums und bieten Sie an, " +
        "dass betroffene Personen den Bereich verlassen können.";

    public const string NoLaserWarning =
        "SchoolVJ erzeugt ausschließlich projizierte Bilder. Es wird keine Laserhardware " +
        "angesteuert und es findet keine Kommunikation mit echten Lasern statt.";

    /// <summary>Blocks per second considered risky. Above this the strobe is throttled.</summary>
    public const double RiskyHz = 8.0;
}
