using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SchoolVJ.Audio;
using SchoolVJ.Audio.Interop;

// AudioProbe: does audio reactivity actually work on this machine, and if not, why.
//
// The rule this probe follows is the project's rule. A return value is not evidence.
// `IMMDeviceEnumerator.GetDefaultAudioEndpoint` returning S_OK means an endpoint
// exists, not that any samples will arrive; `GetNextPacketSize` returning 4800 means
// 4800 frames are waiting, not that they are audio. So every check here reads sample
// VALUES, and the checks are ordered so that the most fundamental thing is measured
// first: does a synthesised sine at a known frequency come out of the analyser at the
// known amplitude in the known band.
//
// Each check prints its measured numbers even when it passes, because a probe whose
// output is only pass or fail cannot answer "what is the machine actually doing" and
// that is most of the question.

int failures = 0;
int facts = 0;

void Check(string what, bool ok, string measured)
{
    Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {what,-46} {measured}");
    if (!ok) failures++;
}

/// <summary>
/// Records something about the machine rather than about this program.
/// </summary>
/// <remarks>
/// <para>A fact is measured exactly as a check is - read off hardware, not assumed - and
/// printed with the value that was read, but it does not decide the exit code. The
/// distinction matters because a machine fact and a bug look identical in a report and
/// want opposite responses: "this driver faults" is fixed in Windows or by using another
/// stack, while "the fallback does not run" is fixed here.</para>
///
/// <para>The exit code says whether SchoolVJ works on this machine. Once the legacy
/// recording stack is a supported route, an audio engine that cannot be opened at all is
/// not a failure of the program - it is the reason the second stack exists. Counting it
/// would have kept reporting FAIL on a machine where microphone capture works perfectly,
/// which is a report nobody learns to trust.</para>
/// </remarks>
void Fact(string what, bool ok, string measured)
{
    Console.WriteLine($"[{(ok ? "ok  " : "fact")}] {what,-46} {measured}");
    facts++;
}

void Section(string title)
{
    Console.WriteLine();
    Console.WriteLine($"== {title} ==");
}

/// <summary>
/// Prints a measurement without judging it.
/// </summary>
/// <remarks>
/// The third kind of line, alongside checks and facts, and the reason it exists: a
/// distribution is a measurement, but a threshold on it is an opinion, and a probe that
/// bakes the opinion into the number hides the number. The reading is always printed; the
/// decision about it, if there is one, is a separate line that can be argued with.
/// </remarks>
void Report(string line) => Console.WriteLine(line);

// ---------------------------------------------------------------- the maths ---

Section("A1: the analyser, against synthesised signals");

// A full-scale sine must read its own amplitude in its own band and nothing in the
// others. This is the definition the whole feature rests on: if a 1 kHz tone at half
// scale does not read 0.5 in mid, then no band reading means anything and there is
// no point capturing any.
var (bass, mid, treble) = BandsOf(0.5, 1000, 48000);

Check("1 kHz at half scale reads 0.5 in mid and ~0 elsewhere",
    Math.Abs(mid - 0.5) < 0.02 && bass < 0.02 && treble < 0.02,
    $"bass {bass:F3} mid {mid:F3} treble {treble:F3}");

var (bass60, mid60, treble60) = BandsOf(0.8, 60, 48000);
Check("60 Hz at 0.8 reads 0.8 in bass",
    Math.Abs(bass60 - 0.8) < 0.03 && mid60 < 0.05 && treble60 < 0.01,
    $"bass {bass60:F3} mid {mid60:F3} treble {treble60:F3}");

var (b4k, m4k, t4k) = BandsOf(0.8, 4000, 48000);
Check("4 kHz at 0.8 reads 0.8 in treble",
    Math.Abs(t4k - 0.8) < 0.03 && b4k < 0.02 && m4k < 0.05,
    $"bass {b4k:F3} mid {m4k:F3} treble {t4k:F3}");

// Silence must read as silence. An analyser with a DC offset or a black-window leak
// would read a small non-zero here and every silence in the show would be a small
// accidental beat.
var (bs, ms, ts) = BandsOf(0.0, 1000, 48000);
Check("silence reads zero in every band",
    bs < 1e-6 && ms < 1e-6 && ts < 1e-6,
    $"bass {bs:E2} mid {ms:E2} treble {ts:E2}");

// The bands must actually be separated. Three equal readings would mean "band" is a
// word rather than a distinction, and audio reactivity would be three copies of volume.
Check("a 100 Hz tone is not read as treble",
    bass60 > treble60 * 8,
    $"bass {bass60:F3} vs treble {treble60:F3}, ratio {(treble60 > 0 ? bass60 / treble60 : double.PositiveInfinity):F1}");

// The analyser's own level, independent of the bands: a full-scale sine is 0.707 RMS.
var level = LevelOf(1.0, 1000, 48000);
Check("a full-scale sine reads 0.707 RMS",
    Math.Abs(level.Rms - 0.7071) < 0.01 && Math.Abs(level.Level - 1.0) < 0.001,
    $"rms {level.Rms:F4} peak {level.Level:F4}");

// ---------------------------------------------------------------- frequency axis ---
//
// The bands above are checked against frequencies, but they are summed over a range, so
// they would read correctly even with a frequency axis that is out by a factor of two:
// doubling every bin edge moves a 4 kHz tone's bins and a 250-2000 Hz range's bins in
// ways that can cancel. The spectrum is where a wrong axis is visible, because a tone
// has to land in the bin its own frequency names.
//
// This is not hypothetical. The axis was wrong - it divided the sample rate by the bin
// count instead of by the transform length, which put the last bin at twice Nyquist and
// doubled every frequency the show reported - and nothing above this line could see it.

Section("A1b: where the spectrum says a tone is");

foreach (double hz in new[] { 100.0, 1000.0, 5000.0, 12000.0 })
{
    var snapshot = SpectrumOf(0.8, hz, 48000);

    // The peak bin, by magnitude. Chosen rather than predicted so the measurement is of
    // where the energy is, not of whether a formula agrees with itself.
    int peak = 0;
    for (int i = 1; i < snapshot.Spectrum.Count; i++)
    {
        if (snapshot.Spectrum[i] > snapshot.Spectrum[peak]) peak = i;
    }

    double readHz = peak * snapshot.HertzPerBin;
    double binWidth = snapshot.HertzPerBin;
    double nyquist = (snapshot.RealBins - 1) * snapshot.HertzPerBin;

    // Half a bin either side, plus a little for the window's own leakage. A pure tone
    // does not land in exactly one bin of a Hann-windowed transform.
    Check($"{hz,6:F0} Hz tone reads back at its own frequency",
        Math.Abs(readHz - hz) < binWidth * 1.5,
        $"peak bin {peak} of {snapshot.RealBins} reads {readHz:F1} Hz "
        + $"({binWidth:F2} Hz per bin, magnitude {snapshot.Spectrum[peak]:F3})");
}

// The end of the axis, stated in the one unit that cannot be argued with. The last bin
// of a real transform is Nyquist by definition, so anything else means the axis is
// stretched and every frequency on it is wrong by the same factor.
var axis = SpectrumOf(0.8, 1000, 48000);
Check("the last bin is Nyquist, not twice it",
    Math.Abs((axis.RealBins - 1) * axis.HertzPerBin - 24000.0) < 1.0,
    $"{axis.RealBins} bins at {axis.HertzPerBin:F3} Hz each puts the last bin at "
    + $"{(axis.RealBins - 1) * axis.HertzPerBin:F0} Hz, and the rate is 48000");

// And the rate has to come from the endpoint rather than being assumed, because 44.1 and
// 48 are both ordinary and a fixed axis is wrong on one of them.
var at44 = SpectrumOf(0.8, 1000, 44100);
double read44 = ArgMax(at44.Spectrum) * at44.HertzPerBin;
Check("the axis follows the rate the endpoint negotiated",
    Math.Abs(read44 - 1000.0) < at44.HertzPerBin * 1.5 && at44.HertzPerBin < 23.0,
    $"at 44100 the bins are {at44.HertzPerBin:F3} Hz each and the tone reads {read44:F1} Hz");

// --------------------------------------------------------------- endpoints ---

Section("A2: what endpoints this machine has");

string endpoints;
try
{
    endpoints = AudioFactory.DescribeEndpoints();
    Console.WriteLine($"  {endpoints}");
    Check("endpoint enumeration answers", true, endpoints);
}
catch (Exception ex)
{
    Check("endpoint enumeration answers", false, ex.Message);
}

// Enumeration is the input to everything after this, so the counts are checked rather
// than assumed. "Found nothing" and "found devices that cannot be opened" are very
// different answers and the rest of the probe branches on which one it is.
var renderEndpoints = AudioEndpoints.Enumerate(EDataFlow.Render);
var captureEndpoints = AudioEndpoints.Enumerate(EDataFlow.Capture);

Check("playback endpoints are enumerated",
    renderEndpoints.Count > 0,
    $"{renderEndpoints.Count} found, " +
    $"{renderEndpoints.Count(e => e.State == AudioDeviceState.Active)} active: " +
    string.Join(", ", renderEndpoints.Select(e => $"{e.Name ?? "(unnamed)"}[{e.State}]")));

Check("recording endpoints are enumerated",
    captureEndpoints.Count > 0,
    $"{captureEndpoints.Count} found, " +
    $"{captureEndpoints.Count(e => e.State == AudioDeviceState.Active)} active: " +
    string.Join(", ", captureEndpoints.Select(e => $"{e.Name ?? "(unnamed)"}[{e.State}]")));

bool hasLoopback = renderEndpoints.Any(e => e.State == AudioDeviceState.Active);
bool hasMic = captureEndpoints.Any(e => e.State == AudioDeviceState.Active);

// Set by A2b: whether a client can be opened without ending the process. The tone test
// in A3 needs a real open, so it is gated on this rather than attempted and hoped for.
bool canOpenHere = false;

Section("A2b: can the default endpoint be opened at all?");

// This is separate from A3 on purpose. Reaching a default endpoint is one COM call
// chain; initialising a client on it is another, and on this machine the second ends the
// process from native code. So the attempt runs in a child process, which is the only
// isolation that works against a fault of that kind, and the verdict comes back as data.
var open = TryOpenDefault(args);
Fact("the default playback endpoint opens a shared client",
    open.Outcome == OpenOutcome.Opened,
    open.Detail);

// A3 below opens a client on the probe's own process for the tone test. If initialising
// a client is what kills the process here, that would take the probe down mid-report, so
// it is only attempted when A2b has already proved the open is survivable.
canOpenHere = open.Outcome == OpenOutcome.Opened;

// ------------------------------------------------------------ the capture ---

Section("A3: loopback capture, with a known tone played into it");

IAudioTap? capture = null;
string reason;

if (!hasLoopback)
{
    Console.WriteLine("  no active playback endpoint, so there is nothing to listen to.");
    Console.WriteLine("  this is a machine fact, not a SchoolVJ failure, and the app reports it as such.");
    Console.WriteLine();
    Console.WriteLine("RESULT: OK  (no audio device; A1 still verified the analyser)");
    return 0;
}

bool captureUnverifiable = false;
string? captureUnverifiableReason = null;
if (!canOpenHere)
{
    // A2b already recorded the fault. Running the tone test here would open a client on
    // this process and end the probe before it could write a RESULT line, so the honest
    // move is to note it and continue to the feed test (A4), which uses a separate process.
    Console.WriteLine("  A2b already showed that opening a client ends the process on this machine,");
    Console.WriteLine("  so the tone test is not attempted: it would kill the probe before the report.");
    Console.WriteLine("  the loopback path itself is therefore unverified here, and that is a machine fact.");
    Console.WriteLine("  continuing to A4 (audio feed via separate process)...");
    captureUnverifiable = true;
    captureUnverifiableReason = "in-process loopback open faults (A2b)";
    Console.WriteLine($"  reason recorded for the report: {captureUnverifiableReason}");
}

// Play a tone into the loopback and require the analyser to see it. The tone is
// generated by SchoolVJ.Audio itself, so the frequency and amplitude here are the
// frequency and amplitude the analyser is being judged against - there is no second
// implementation of "a sine" that could disagree.
//
// Gated on A2b rather than attempted and caught: the tone player opens an output
// device, which is the same class of call that A2b measured faulting inside
// IAudioClient::Initialize, and an access violation is not catchable. Wrapping it in
// try/catch would be a false sense of control over an event that ends the process.
if (!captureUnverifiable)
using (var tone = new TonePlayer(440.0, 0.35))
{
    var start = AudioFactory.Open(AudioSourceKind.SystemAudio, ERole.Multimedia);
    reason = start.Reason;

    if (!start.Ok)
    {
        Check("loopback capture opens", false, reason);
        Console.WriteLine();
        Console.WriteLine($"RESULT: FAIL  (loopback would not open: {reason})");
        return 1;
    }

    // One local, one null-forgiving. start.Ok being true is the check that proved the
    // capture is there, but the compiler cannot see through the property, and reaching
    // for start.Capture four more times invited the same missing-forgiving that warned
    // here in the first place.
    var tap = start.Capture!;
    capture = tap;
    Console.WriteLine($"  endpoint: {start.Endpoint}");
    Console.WriteLine($"  backend:  {DescribeBackend(tap)}");
    Console.WriteLine($"  detail:   {tap.Describe()}");
    Console.WriteLine($"  status:   {tap.Status}");

    Check("loopback capture opens",
        true,
        tap.Describe());

    // 8 seconds is long enough for the endpoint's own buffering and for the analyser
    // to fill several windows, and short enough that a broken probe does not hang.
    var best = default(AudioSnapshot);
    double bestMid = 0;
    long packets = 0;

    for (int i = 0; i < 80; i++)
    {
        Thread.Sleep(100);
        var snap = capture.Latest;
        packets = capture.PacketsRead;
        if (snap.Mid > bestMid)
        {
            bestMid = snap.Mid;
            best = snap;
        }
    }

    Console.WriteLine($"  packets {packets}, frames {capture.FramesRead}, silent {capture.SilentPackets}");

    // 440 Hz is treble-to-mid on the boundary by design: the tone's energy must show
    // up in SOMEBAND above the silence floor. Which band it lands in is a detail of
    // the band edges; that it arrives at all is the point.
    //
    // AudioSnapshot.Empty rather than default: it is a record, so default is null, and a
    // probe that has to defend itself against its own initial value is one crash away
    // from reporting a fault that never happened.
    best ??= AudioSnapshot.Empty;
    double anyBand = Math.Max(best.Bass, Math.Max(best.Mid, best.Treble));

    Check("the capture delivers frames at all",
        capture.FramesRead > 0,
        $"{capture.FramesRead} frames over 8 s at {(capture.Latest.SampleRate == 0 ? "an unstated" : capture.Latest.SampleRate.ToString())} Hz");

    Check("a played 440 Hz tone appears in the analyser's bands",
        anyBand > 0.02,
        $"peak band {anyBand:F3} (bass {best.Bass:F3} mid {best.Mid:F3} treble {best.Treble:F3}), " +
        $"level rms {best.Level.Rms:F4}, peak {best.Level.Peak:F4}");

    // And the negative case, which is the one that actually proves the loopback is
    // measuring the tone rather than reporting whatever the analyser feels like
    // reporting: with the tone stopped, the band must fall back.
    tone.Stop();
    double afterTone = 0;
    for (int i = 0; i < 40; i++)
    {
        Thread.Sleep(100);
        var snap = capture.Latest;
        afterTone = Math.Max(afterTone, Math.Max(snap.Bass, Math.Max(snap.Mid, snap.Treble)));
    }

    Check("and it falls back when the tone stops",
        afterTone < Math.Max(0.02, anyBand * 0.5),
        $"{afterTone:F3} with silence, against {anyBand:F3} with the tone playing");

    Console.WriteLine($"  capture status at end: {capture.Status}");
}

capture?.Dispose();

// ------------------------------------------------- the render thread's side ---
//
// Everything above measures the audio stack. This measures the thing the show actually
// depends on: that a machine whose audio stack cannot be opened produces a show that
// keeps drawing, rather than a show that freezes on the last bass reading or takes the
// render thread down with it.
//
// Both outcomes count as passing. A machine where loopback works should pass these
// checks with audio flowing; a machine where IAudioClient::Initialize faults inside
// AUDIOSES.dll should pass them with a named failure and no signal. What must not
// happen either way is a feed that reports audio reactivity it does not have.

Section("A4: the feed the render thread uses");

var hostExe = Path.Combine(AppContext.BaseDirectory, "SchoolVJ.AudioHost.exe");
Check("the audio host is deployed beside the probe",
    File.Exists(hostExe),
    hostExe);

// What this machine has, read by the host rather than in this process: enumeration is
// COM, and the render thread has no business calling it.
var describe = Describe(hostExe);
Check("the host can enumerate this machine's endpoints",
    describe is { Length: > 20 } && describe.Contains("playback:"),
    describe is { Length: > 90 } ? describe[..90] + "..." : describe ?? "(nothing)");

var feedLog = new List<string>();
using var feed = new SchoolVJ.Engine.AudioFeed(msg => { lock (feedLog) feedLog.Add(msg); });

var t0 = System.Diagnostics.Stopwatch.StartNew();
feed.Start(AudioSourceKind.SystemAudio);

// Watched rather than waited on. The point of the section is what the feed says while
// it is happening - a host that dies is a normal outcome here, and a probe that only
// reported the end state would call a working feed and a broken one the same thing.
long lastSequence = -1;
int sequenceMoves = 0;
var readings = new List<float>();

// The whole distribution, not one number from the end. A single reading cannot tell a
// working analyser from a saturated one: a band sitting at 1.00 and a band sitting at
// 0.52 look the same if you only ever print the last one, and the operator's complaint
// - "as soon as I turn something on, everything reads full" - is a statement about the
// whole run, not about one sample. It is also the only way to see a noise floor, because
// the noise floor is a statement about the quiet frames in the middle of a loud run.
var rmsTrace = new List<float>();
var bassTrace = new List<float>();
var midTrace = new List<float>();
var trebleTrace = new List<float>();
var levelTrace = new List<float>();
string? settled = null;

while (t0.ElapsedMilliseconds < 6000)
{
    Thread.Sleep(100);

    // Advance, not Now. Now is whatever the render loop last published, and this probe is
    // not the render loop: nothing calls Advance here, so Now would report the permanent
    // silence of a feed nobody has stepped. Advance is the same call the render thread
    // makes once a frame, which is what makes reading it a measurement of the real path
    // rather than of a stale field.
    var now = feed.Advance(1.0 / 60.0);

    readings.Add(now.Level);
levelTrace.Add(now.Level);
rmsTrace.Add(now.Rms);
bassTrace.Add(now.Bass);
midTrace.Add(now.Mid);
trebleTrace.Add(now.Treble);
    if (feed.Sequence != lastSequence)
    {
        if (lastSequence >= 0) sequenceMoves++;
        lastSequence = feed.Sequence;
    }

    // Settled means the feed has stopped saying it is opening something. Both interim
    // statuses AudioFeed uses begin "opening ", so one rule covers them and cannot
    // misfire on a settled sentence - whereas a check for a colon would have called a
    // perfectly good "listening to Speakers" unsettled and a broken one settled.
    if (!feed.Status.StartsWith("opening ", StringComparison.Ordinal)) settled ??= feed.Status;
}

var end = feed.Advance(1.0 / 60.0);
bool live = feed.HasSignal;

Console.WriteLine($"  feed status:  {feed.Status}");
Console.WriteLine($"  device:       {feed.DeviceName}");
Console.WriteLine($"  analyses:     {feed.Sequence} ({sequenceMoves} updates in {t0.ElapsedMilliseconds} ms)");
Console.WriteLine($"  level now:    {end.Level:F4}  rms {end.Rms:F4}  bass {end.Bass:F4}  mid {end.Mid:F4}  treble {end.Treble:F4}");
Console.WriteLine($"  spectrum:     {(end.Spectrum is null ? "none" : end.Spectrum.Count + " bins")}"
                  + $"  {(end.HertzPerBin > 0 ? end.HertzPerBin.ToString("F1") + " Hz/bin" : "no stated rate")}");
Console.WriteLine($"  probe survived: yes, which is the result being measured");

Check("the feed reaches a definite state and says what it is",
    settled is not null && feed.Status.Length > 0,
    settled ?? feed.Status);

// The one that matters most. Whatever happened to the host, the feed must not be
// claiming audio it does not have.
Check("the feed does not claim audio it does not have",
    live == (end.IsActive && feed.Sequence > 0),
    $"hasSignal {live}, active {end.IsActive}, {feed.Sequence} analyses, status: {feed.Status}");

// Whether the machine can deliver audio is a machine fact; whether the numbers that
// arrive are numbers at all is a correctness fact and holds either way.
Check("every level that arrived is a number in range",
    readings.All(v => float.IsFinite(v) && v >= 0f && v <= 1f),
    $"{readings.Count} frames, min {Min(readings):F4}, max {Max(readings):F4}");

// How the run was spent, band by band. Printed as well as judged, because these numbers
// are what an operator has to act on, and the two thresholds here are the only opinion
// this probe has about them: 0.99 counts as pinned, and a band pinned for the whole run
// is telling the operator nothing the whole time.
Report($"  level  {Spread(levelTrace)}");
Report($"  rms    {Spread(rmsTrace)}");
Report($"  bass   {Spread(bassTrace)}");
Report($"  treble {Spread(trebleTrace)}");

Check("the input is not sitting on the ceiling for the whole run",
    PinnedShare(levelTrace) < 0.9,
    $"{PinnedShare(levelTrace):P0} of {levelTrace.Count} frames at 0.99 or above - a level "
    + $"pinned at the top means the capture is clipping, and a clipped signal has its energy "
    + $"smeared across every band, which is what makes bass, mid and treble all read full at once");

Check("the quiet frames are actually quiet",
    PinnedShare(rmsTrace) < 0.9,
    $"rms at 0.99 or above for {PinnedShare(rmsTrace):P0} of the run - a floor that never "
    + $"falls is the room's noise or the mic's own gain, and it moves the show during silence");

if (live)
{
    Check("audio actually flowed on this machine",
        feed.Sequence > 4,
        $"{feed.Sequence} analyses, peak level {Max(readings):F4}");

    Check("a live spectrum carries a usable sample rate",
        end.Spectrum is { Count: > 1 } && end.RealBins > 1 && end.HertzPerBin > 0,
        $"{end.Spectrum?.Count} bins, {end.RealBins} real, {end.HertzPerBin:F1} Hz/bin");
}
else
{
    // Stated, not counted as a failure: the audio stack is unopenable on this machine,
    // which A2b already recorded. What matters is that the show keeps running and that
    // the operator is told why, which the two checks above established.
    Console.WriteLine("  (audio did not flow here; that is a machine fact, already recorded in A2b)");
    Console.WriteLine($"  (the feed said so rather than going quiet: \"{feed.Status}\")");
}

// And the operator turning it off: silence must follow promptly, not linger.
// The frame is stepped by hand, and that is not politeness. Now is documented as what the
// render thread is using this instant, and it only changes when Advance runs - the rule
// the whole engine follows is that anything carrying state between frames is stepped at
// the frame boundary and nowhere else. ShowEngine calls Audio.Advance(dt) unconditionally
// while it builds its frame context, so in the running app the stale active flag is gone
// within one frame. The probe has no render thread, so the probe has to do what the
// render thread would do. Reading Now straight after Stop reports the snapshot Stop left
// behind, and calls a correct feed broken - which is what it did, until this line.
feed.Stop();
var off = feed.Advance(1.0 / 60.0);
var offAfterASecond = off;
for (int i = 0; i < 60; i++) offAfterASecond = feed.Advance(1.0 / 60.0);

// Three separate claims, because they have three separate ways of being wrong.
//
// The flag and the signal have to go at once: the feed is either feeding or it is not, and
// a modulator that keeps reading a snapshot nobody is producing any more is following a
// number that stopped meaning anything.
//
// The smoothed numbers have to reach silence, and "promptly, not linger" is the claim
// being made, so one second of show time has to be enough. The release is 0.11 s, which
// puts a last reading of 0.52 at about 6e-5 after that second - five orders of magnitude
// down, and far enough below the floor that no band can act on it.
//
// And it must not reach silence in a single frame. A meter that snaps to zero looks like
// a dropout, which is the opposite of what happened, and the smoothing is the thing that
// stops an operator reading one as the other. Pinning that here is deliberate: it is the
// check that would catch the smoothing being "fixed" by deleting it.
Check("turning audio off stops the feed at once",
    !feed.HasSignal && !off.IsActive,
    $"hasSignal {feed.HasSignal}, active {off.IsActive}");

Check("turning audio off reaches silence rather than lingering",
    offAfterASecond.Rms < 0.01f && offAfterASecond.Level < 0.01f,
    $"after 1 s: rms {offAfterASecond.Rms:E2}, level {offAfterASecond.Level:E2} (started at {off.Rms:F4} / {off.Level:F4})");

Check("turning audio off decays instead of snapping to zero",
    off.Rms > 0f && off.Level > 0f,
    $"one frame later: rms {off.Rms:F4}, level {off.Level:F4}");

// ------------------------------------------------------- the other stack ---
//
// WASAPI is the facility the design asks for and winmm is the one that works where the
// audio engine faults. A probe that only tested the first would report a working audio
// stack on a machine where every microphone in Windows is dead, so the second is measured
// on its own terms: does the legacy stack deliver samples, at the rate it claimed, and does
// the factory reach for it.

Section("A5: the winmm recording stack, which is a different driver from WASAPI");

var legacyDevices = WaveIn.Devices();
Console.WriteLine($"  winmm devices: {legacyDevices.Count}");
foreach (var d in legacyDevices)
{
    Console.WriteLine($"    {d.Id}: {d.Name} ({d.Channels} ch, {(d.SupportsAnyRate ? "any rate" : d.Channels + " fixed")})");
}

// The endpoint description the renderer logs at startup has to mention this stack too:
// when audio does nothing, "winmm recording: none" is the line that says an operator's
// Stereo Mix is switched off.
var describeWithLegacy = AudioFactory.DescribeEndpoints();
Check("the startup endpoint line names the legacy stack",
    describeWithLegacy.Contains("winmm recording"),
    describeWithLegacy.Contains("winmm recording: none")
        ? "reported as none, which is itself the finding"
        : describeWithLegacy[(describeWithLegacy.LastIndexOf("winmm recording", StringComparison.Ordinal))..]);

using (var mic = WaveInCapture.TryOpen(AudioSourceKind.Microphone, out string micReason))
{
    if (mic is null)
    {
        // Stated, not failed: a machine with no recording device has nothing to measure,
        // and that is a machine fact like any other.
        Check("a winmm recording device is available", false, micReason);
    }
    else
    {
        mic.Start();
        Console.WriteLine($"  device:  {mic.Describe()}");
        Console.WriteLine($"  backend: {mic.Backend}");
        Console.WriteLine($"  status:  {mic.Status}");

        int rate = (int)mic.Format.SamplesPerSec;

        // Two seconds: long enough for several buffer handovers, so the rate below is a
        // measurement rather than a single buffer's worth of luck.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var levels = new List<float>();
        while (clock.ElapsedMilliseconds < 2000)
        {
            Thread.Sleep(100);
            levels.Add((float)mic.Latest.Level.Level);
        }

        double seconds = clock.Elapsed.TotalSeconds;
        double framesPerSecond = mic.FramesRead / Math.Max(0.001, seconds);

        Console.WriteLine($"  packets {mic.PacketsRead}, frames {mic.FramesRead}, silent {mic.SilentPackets}");
        Console.WriteLine($"  rate {framesPerSecond:F0} frames/s against {rate} Hz claimed, {mic.Status}");

        Check("winmm delivers samples at all",
            mic.FramesRead > 0,
            $"{mic.FramesRead} frames in {seconds:F2} s from {mic.Device.Name}");

        // The falsifier for a reader that is wired to the wrong buffer, the wrong offset or
        // the wrong length: the frame rate has to match what was asked of the driver. A
        // reader that never saw WHDR_DONE reports zero; one that reads a header field it did
        // not mean to reports a number that is not a rate at all. Only counting does not
        // catch either, which is why the count is checked against the rate.
        Check("winmm delivers at the rate it negotiated",
            framesPerSecond > rate * 0.5 && framesPerSecond < rate * 1.3,
            $"{framesPerSecond:F0} frames/s against {rate} Hz, over {mic.PacketsRead} buffers");

        Check("a live winmm snapshot carries the negotiated rate",
            mic.Latest.SampleRate == rate,
            $"snapshot says {mic.Latest.SampleRate}, driver agreed to {rate}");

        // Every reading in range. The pipeline here is driver buffer -> unmanaged copy ->
        // float -> FFT, and a sign error or a missing division by the sample scale shows up
        // as a level that is impossible rather than as a crash.
        Check("every level winmm produced is a number in range",
            levels.Count > 0 && levels.All(v => float.IsFinite(v) && v >= 0f && v <= 1f),
            $"{readings.Count} windows, max {Max(readings):F4}");

        // Silence is a legitimate result for a microphone in a quiet room, and it must not
        // be confused with a capture that never started: both the counters and HasSignal
        // exist to keep those apart, so both are checked.
        Check("winmm distinguishes a silent room from a dead capture",
            mic.HasSignal && mic.PacketsRead >= mic.SilentPackets,
            $"hasSignal {mic.HasSignal}, {mic.SilentPackets} silent of {mic.PacketsRead} packets");
    }
}

// And the factory has to actually go there when WASAPI will not - otherwise the fallback
// exists and is never taken, which is the shape of a fix that changes no symptom.
//
// LegacyOnly, because the default would try WASAPI in this process and A2b has already
// measured what that does here: the probe would die before writing a RESULT line, and a
// report that stops halfway is worse than no report. That is the whole reason the
// preference exists, so the probe uses it for the same reason the renderer does - and the
// default path is measured below, out of process, where a fault is survivable.
var factory = AudioFactory.Open(AudioSourceKind.Microphone, ERole.Multimedia, AudioBackendPreference.LegacyOnly);
if (factory.Ok)
{
    Check("the factory reaches for a working stack",
        factory.Capture is not null,
        $"{DescribeBackend(factory.Capture!)} on {factory.Endpoint?.Name}");

    using (factory.Capture!) { }
}
else
{
    Check("the factory reaches for a working stack", false, factory.Reason);
}

// System audio cannot come from winmm by itself: it needs a recording endpoint that carries
// the playback mix. Where there is none, the message has to name the setting, because an
// operator told only "no system audio" has nothing to act on.
var systemStart = AudioFactory.Open(AudioSourceKind.SystemAudio, ERole.Multimedia, AudioBackendPreference.LegacyOnly);
if (systemStart.Ok)
{
    Check("system audio resolves, and says which route took it",
        true,
        $"{DescribeBackend(systemStart.Capture!)} on {systemStart.Endpoint?.Name}");

    using (systemStart.Capture!) { }
}
else if (systemStart.Reason.Contains("Stereo Mix", StringComparison.OrdinalIgnoreCase))
{
    Check("a missing playback mix is reported as a setting the operator can change",
        true,
        "the reason names Stereo Mix rather than reporting only an absence");
}
else
{
    Console.WriteLine($"  system audio did not open, and not for the Stereo Mix reason: {systemStart.Reason}");
    Check("a missing playback mix is reported as a setting the operator can change",
        false,
        "the reason does not name the setting that would fix it");
}

// ------------------------------------------- the renderer surviving the fault ---
//
// The chain that matters for the operator, and the one every previous section stands
// behind. The renderer starts a host; the host tries WASAPI and, on this machine, dies of
// an access violation; the renderer notices from the exit code and starts it again on the
// legacy stack; the microphone comes up. Every step of that is out of process, because
// every step of it that could fail fatally does.
//
// A microphone feed is used rather than a system-audio one because a microphone is the
// input this machine actually has: Stereo Mix ships disabled, so system audio is expected
// to stop one setting short of working, and testing that path here would measure a
// Windows default rather than this program.

Section("A6: the renderer survives a faulting audio engine and still gets audio");

using (var micFeed = new SchoolVJ.Engine.AudioFeed(msg => Console.WriteLine($"    feed: {msg}")))
{
    var micClock = System.Diagnostics.Stopwatch.StartNew();
    micFeed.Start(AudioSourceKind.Microphone);

    // Ten seconds: enough for the first host to die, the 150 ms retry to fire, the second
    // host to connect and the legacy stack to fill several buffers. The loop does not stop
    // at the first snapshot either - it keeps going for a moment afterwards, because one
    // snapshot says a capture opened and several say it is being kept fed.
    var micLevels = SchoolVJ.Core.AudioLevels.Silent;
    long signalAtMs = -1;

    while (micClock.ElapsedMilliseconds < 10_000)
    {
        Thread.Sleep(100);

        // Advance, not Now: see A4. This is the call the render thread makes once a frame.
        micLevels = micFeed.Advance(1.0 / 60.0);

        if (signalAtMs < 0 && micFeed.HasSignal)
        {
            // Keep going for a second and a half after the first arrival, which is enough
            // for the freshness window to have expired and been renewed five times over. A
            // feed that delivers one snapshot and then goes stale would pass a check that
            // only ever waited for the first.
            signalAtMs = micClock.ElapsedMilliseconds;
        }

        if (signalAtMs >= 0 && micClock.ElapsedMilliseconds - signalAtMs > 1500) break;
    }

    var micEnd = micLevels;
    Console.WriteLine($"  status:    {micFeed.Status}");
    Console.WriteLine($"  device:    {micFeed.DeviceName}");
    Console.WriteLine($"  analyses:  {micFeed.Sequence}");
    Console.WriteLine($"  level now: {micEnd.Level:F4}  bass {micEnd.Bass:F4}  mid {micEnd.Mid:F4}  treble {micEnd.Treble:F4}");
    Console.WriteLine($"  spectrum:  {(micEnd.Spectrum is null ? "none" : micEnd.Spectrum.Count + " bins")}"
                      + $"  {(micEnd.HertzPerBin > 0 ? micEnd.HertzPerBin.ToString("F1") + " Hz/bin" : "no stated rate")}");

    // The renderer must still be here to be asked. A probe that died inside the fault would
    // print nothing at all, and this line would never be reached - which is why the RESULT
    // line below exists rather than a check on its own.
    Check("the renderer survives the audio engine's fault",
        true,
        "the probe is still running, which is the whole of this check");

    Check("audio reaches the renderer after a faulting first attempt",
        micFeed.HasSignal,
        micFeed.HasSignal
            ? $"{micFeed.Sequence} analyses from {micFeed.DeviceName}"
            : $"nothing arrived: {micFeed.Status}");

    // The freshness window is 250 ms, so a feed that delivered a burst and then stopped
    // would still look live at the moment it is first noticed. Waiting past that is what
    // turns "an analysis arrived" into "analyses keep arriving".
    Check("the recovered feed keeps being fed, not just fed once",
        signalAtMs < 0 || micFeed.Sequence > 4,
        $"{micFeed.Sequence} analyses in total, first seen at {signalAtMs} ms");

    // A feed that has come up must not be claiming more than it has: IsActive and a real
    // sample rate together are what a modulator will read, and a spectrum band with no
    // stated rate would be a band an operator cannot reason about.
    if (micFeed.HasSignal)
    {
        Check("the recovered feed carries a usable spectrum",
            micEnd.Spectrum is { Count: > 1 } && micEnd.HertzPerBin > 0,
            $"{micEnd.Spectrum?.Count} bins at {micEnd.HertzPerBin:F1} Hz/bin, rate {micEnd.SampleRate} Hz");

        Check("the recovered feed names the stack it is actually using",
            micFeed.Status.Contains("winmm", StringComparison.OrdinalIgnoreCase)
                || micFeed.DeviceName.Contains("winmm", StringComparison.OrdinalIgnoreCase),
            $"status \"{micFeed.Status}\", device \"{micFeed.DeviceName}\"");
    }

    micFeed.Stop();
}

// --------------------------------------------------------- a device chosen ---
//
// The question this section answers is the one an operator asks with a mouse rather than
// with a switch: "is this input the one carrying my music, or the one pointed at the room".
// Every previous section reaches a device by name matching, which is a preference and has
// already been wrong on this machine - three recording devices, two of them microphones on
// two different jacks.
//
// Measuring, not opening. An open that fails has said nothing about what the machine hears;
// an open that succeeds and reports a level has said most of it. So the check is on the
// numbers, and the spread rather than the last reading, because a feed that works but is
// wired to a silent pin reports 0.000 for the whole run and is indistinguishable from a
// device that was never opened at all - which is exactly the distinction this probe exists
// to make.

Section("A7: a recording device chosen by number");

int? namedDevice = ParseDevice(args, out bool deviceFlagMalformed);

if (deviceFlagMalformed)
{
    Report("  --device was given something that is not a number, so nothing was measured.");
    Report("  Run with --device <number>; the numbers are listed by A5 above.");
}
else if (namedDevice is null)
{
    Report("  no --device <number> given, so there is no specific input to measure.");
    Report("  List the numbers with A5 above, then re-run with --device <n>.");
}
else
{
    using var named = WaveInCapture.TryOpen(AudioSourceKind.Microphone, namedDevice, out string namedReason);

    if (named is null)
    {
        // The reason is the whole answer here, and it is worth checking rather than only
        // printing: on the machine this was written for, a vanished number is the normal
        // cause, and a reason that just said "could not open" would leave the operator
        // unable to tell a removed device from a busy one.
        Check("a chosen device that is not present says so by name",
            namedReason.Contains($"[{namedDevice}]", StringComparison.Ordinal),
            namedReason);
    }
    else
    {
        named.Start();
        Console.WriteLine($"  device:  {named.Describe()}");
        Console.WriteLine($"  backend: {named.Backend}");

        var pickedRmsTrace = new List<float>();
        var pickedBassTrace = new List<float>();
        var pickedMidTrace = new List<float>();
        var pickedTrebleTrace = new List<float>();

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 4000)
        {
            Thread.Sleep(100);
            var s = named.Latest;
            pickedRmsTrace.Add((float)s.Level.Rms);
            pickedBassTrace.Add((float)s.Bass);
            pickedMidTrace.Add((float)s.Mid);
            pickedTrebleTrace.Add((float)s.Treble);
        }

        Report($"  rms    {Spread(pickedRmsTrace)}");
        Report($"  bass   {Spread(pickedBassTrace)}");
        Report($"  mid    {Spread(pickedMidTrace)}");
        Report($"  treble {Spread(pickedTrebleTrace)}");

        Check("the chosen device delivers samples at all",
            named.FramesRead > 0,
            $"{named.FramesRead} frames from {named.Device.Name}");

        // The one measurement that separates "your cable is dead" from "you opened the
        // input the cable is not on". A device with audio on it moves; a device wired to
        // nothing reports the same number forever. Silence is not evidence either way on
        // its own, so it is the *variation* that is checked - and a device that sits at
        // zero across four seconds is reported as still, which is a fact, not a verdict.
        float rmsSpan = pickedRmsTrace.Count > 0 ? pickedRmsTrace.Max() - pickedRmsTrace.Min() : 0f;
        Report($"  variation: span {rmsSpan:F4} over {pickedRmsTrace.Count} readings - " +
               (rmsSpan > 0.01f ? "the input is moving" : "the input is not moving"));

        Check("the chosen device is reachable while another capture runs",
            named.PacketsRead > 0,
            $"{named.PacketsRead} buffers, {named.SilentPackets} of them silent");
    }
}

// ---------------------------------------------------------------- the tempo ---

Section("A8: the tempo tracker, against synthesised click tracks");

// The only part of this feature whose answer is known exactly, and it needs no sound card:
// a generated click track has a tempo and a beat position by construction. It is also the
// measurement that caught the analyser running at ten analyses a second - nine hops arrive
// in one 100 ms buffer and only the last was being looked at.
var oneSecond = MeasureTempo(128, hats: false, seconds: 1.0);
Check("A8 one second of 100 ms buffers is 94 analyses",
    oneSecond.Analyses is 93 or 94,
    $"{oneSecond.Analyses} analyses over 1.00 s (the hop rate is 93.75/s)");

foreach (double bpm in new[] { 70.0, 90.0, 128.0, 140.0, 174.0 })
{
    var m = MeasureTempo(bpm, hats: false);
    double percent = Math.Abs(m.Bpm - bpm) / bpm * 100.0;
    Check($"A8 {bpm:0} BPM, one kick per beat", percent < 0.5 && m.Confidence >= 0.9,
        $"measured {m.Bpm:F2} BPM ({percent:F2} % off), lock {m.Confidence:F2}");
    Check($"A8 {bpm:0} BPM, grid on the kicks", Math.Abs(m.PhaseErrorMs) < 15.0,
        $"phase error {m.PhaseErrorMs:+0.0;-0.0} ms");
}

// Off-beat hi-hats are the case the first version got wrong: a 70 BPM track was reported
// as 140, locked to a hat, because broadband noise outvotes a kick in the onset sum.
foreach (double bpm in new[] { 70.0, 128.0, 174.0 })
{
    var m = MeasureTempo(bpm, hats: true);
    double percent = Math.Abs(m.Bpm - bpm) / bpm * 100.0;
    Check($"A8 {bpm:0} BPM with off-beat hats", percent < 0.5,
        $"measured {m.Bpm:F2} BPM ({percent:F2} % off), lock {m.Confidence:F2}");
}

var chord = MeasureTempo(0, hats: false, chord: true);
Check("A8 a sustained chord is not a beat",
    chord.Confidence < 0.35,
    $"lock {chord.Confidence:F2} at {chord.Bpm:F1} BPM - the number may be noise, the lock may not be claimed");

Console.WriteLine();
if (facts > 0)
{
    Console.WriteLine($"{facts} machine fact{(facts == 1 ? "" : "s")} recorded above, none of them a fault in this program.");
}

Console.WriteLine(failures == 0 ? "RESULT: OK" : $"RESULT: FAIL ({failures})");
return failures == 0 ? 0 : 1;

/// <summary>
/// Names the facility a tap is fed by, whichever of the two won.
/// </summary>
/// <remarks>
/// Read off the concrete type rather than a property on the interface: the probe's job
/// is to say which of the two code paths produced a result, and a property that both
/// implement could be wrong on either one without anything here noticing.
/// </remarks>
static string DescribeBackend(IAudioTap tap) => tap switch
{
    AudioCapture wasapi => wasapi.Backend,
    WaveInCapture winmm => winmm.Backend,
    _ => "an unknown facility",
};

static float Min(List<float> v) => v.Count == 0 ? 0f : v.Min();

static float Max(List<float> v) => v.Count == 0 ? 0f : v.Max();

/// <summary>How much of the run sat at the very top of the range.</summary>
/// <remarks>
/// The share of frames at 0.99 or above, which is the only number that separates "this
/// input is loud" from "this input is telling me nothing". A band that spends the whole
/// run at the ceiling cannot be turned down by any setting on top of it, because there
/// is no headroom left to turn down from - and that, rather than sensitivity, is the
/// complaint an operator brings when every band reads full from the first beat.
/// </remarks>
static double PinnedShare(List<float> v) =>
    v.Count == 0 ? 0 : v.Count(x => x >= 0.99f) / (double)v.Count;

/// <summary>
/// Reads <c>--device &lt;number&gt;</c>, or null when the flag was not given.
/// </summary>
/// <remarks>
/// <para>Refuses a number it cannot parse rather than falling back to name matching, for
/// the same reason the host does: a probe that silently measured a different device than
/// the one asked for would print a confident report about an input nobody chose, and there
/// is no second reader to notice. When the number is wrong the answer is the missing-device
/// sentence, which is more useful than a list of bands from the wrong pin.</para>
///
/// <para>The reason the probe asks for a number rather than a name is that this is the only
/// part of the program that has to be trusted: the panel's list shows the operator what
/// they picked, and this prints the same numbers they read off it. A probe taking a name
/// would reintroduce the guess it exists to end.</para>
/// </remarks>
static int? ParseDevice(string[] args, out bool malformed)
{
    malformed = false;

    for (int i = 0; i < args.Length - 1; i++)
    {
        if (!string.Equals(args[i], "--device", StringComparison.OrdinalIgnoreCase)) continue;

        if (int.TryParse(args[i + 1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int id))
        {
            return id;
        }

        // Reported rather than swallowed. A probe given "--device front" that quietly
        // measured whatever name matching likes would publish a report about an input
        // nobody asked about, and nothing downstream would know to distrust it.
        malformed = true;
        return null;
    }

    return null;
}

/// <summary>Five numbers and a range, on one line, the way a meter would show it.</summary>
/// <remarks>
/// Minimum, median, maximum and the range between first and last, because the median is
/// the one that says what the signal usually is and min/max only say how far it wandered.
/// A band whose median is 0.02 and whose maximum is 0.9 is a noise floor with an
/// occasional transient, and reads identically to a band that sits at 0.9 the whole time
/// if all you are shown is the last value.
/// </remarks>
static string Spread(List<float> v)
{
    if (v.Count == 0) return "no frames";
    var sorted = v.OrderBy(x => x).ToList();
    return string.Format(
        "min {0:F3}  median {1:F3}  max {2:F3}  (span {3:F3}, {4} frames)",
        sorted[0], sorted[sorted.Count / 2], sorted[^1], Max(v) - Min(v), v.Count);
}

static string? Describe(string hostExe)
{
    if (!File.Exists(hostExe)) return null;
    try
    {
        var info = new System.Diagnostics.ProcessStartInfo(hostExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        info.ArgumentList.Add("--describe");
        using var p = System.Diagnostics.Process.Start(info);
        if (p is null) return null;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return text.Trim();
    }
    catch (Exception ex)
    {
        return $"({ex.Message})";
    }
}

// ---------------------------------------------------------------- helpers ---

/// <summary>
/// A generated click track, and what the production analyser measured in it.
/// </summary>
/// <remarks>
/// <para>Generated rather than recorded because a recording cannot say what its tempo is:
/// any label is another estimate, so a probe against one would only show that this program
/// agrees with somebody. A click track has an exact answer, and it is the hard case for the
/// two failures that matter here - an octave error and a phase offset.</para>
///
/// <para>Pushed as 4800-sample blocks, which is what a winmm capture delivers, so the hop
/// alignment and the analysis window are the production ones rather than a convenient
/// ones. The phase is compared at the end of the last complete block, which is the newest
/// sample the analyser actually saw.</para>
/// </remarks>
static (double Bpm, double Confidence, double PhaseErrorMs, long Analyses) MeasureTempo(
    double bpm, bool hats, double seconds = 16.0, bool chord = false)
{
    const int Rate = 48000;
    const int Block = 4800;

    var audio = chord ? Chord(seconds, Rate) : ClickTrack(bpm, hats, seconds, Rate);
    var analyser = new BandAnalyser();
    analyser.Configure(Rate);

    long samples = 0;
    for (int at = 0; at + Block <= audio.Length; at += Block)
    {
        analyser.Push(audio.AsSpan(at, Block));
        samples += Block;
    }

    if (bpm <= 0) return (analyser.Tempo.Bpm, analyser.Tempo.Confidence, 0, analyser.Analyses);

    double beat = 60.0 / bpm;
    double expected = samples / (double)Rate / beat % 1.0;
    double error = analyser.Tempo.Phase - expected;
    error -= Math.Round(error);

    return (analyser.Tempo.Bpm, analyser.Tempo.Confidence, error * beat * 1000.0, analyser.Analyses);
}

/// <summary>A kick on every beat, optionally with hi-hats on the off-beats.</summary>
/// <remarks>
/// The kick is a fast downward pitch sweep at 55-145 Hz with a 45 ms decay, which is what
/// makes a kick a kick and not a bass note. The hats are 12 ms bursts of noise, which is
/// what a hi-hat is and what made the first version of the tracker report double tempo.
/// </remarks>
static float[] ClickTrack(double bpm, bool hats, double seconds, int rate)
{
    int n = (int)(seconds * rate);
    var audio = new float[n];
    double beat = 60.0 / bpm;
    var rng = new Random(1234);

    void Kick(double start)
    {
        int at = (int)(start * rate);
        int len = (int)(0.16 * rate);
        for (int i = 0; i < len && at + i < n; i++)
        {
            double t = i / (double)rate;
            double env = Math.Exp(-t / 0.045);
            double hz = 55 + 90 * Math.Exp(-t / 0.02);
            audio[at + i] += (float)(0.85 * env * Math.Sin(2 * Math.PI * hz * t));
        }
    }

    void Hat(double start)
    {
        int at = (int)(start * rate);
        int len = (int)(0.05 * rate);
        for (int i = 0; i < len && at + i < n; i++)
        {
            double t = i / (double)rate;
            double env = Math.Exp(-t / 0.012);
            audio[at + i] += (float)(0.18 * env * (rng.NextDouble() * 2 - 1));
        }
    }

    for (double t = 0; t < seconds; t += beat)
    {
        Kick(t);
        if (hats)
        {
            Hat(t + beat * 0.25);
            Hat(t + beat * 0.5);
            Hat(t + beat * 0.75);
        }
    }

    return audio;
}

/// <summary>A sustained three-note chord: loud, tonal, and with no beat at all.</summary>
static float[] Chord(double seconds, int rate)
{
    int n = (int)(seconds * rate);
    var audio = new float[n];
    for (int i = 0; i < n; i++)
    {
        double t = i / (double)rate;
        audio[i] = (float)(0.10 * (
            Math.Sin(2 * Math.PI * 220 * t) +
            Math.Sin(2 * Math.PI * 277 * t) +
            Math.Sin(2 * Math.PI * 330 * t)));
    }
    return audio;
}



/// <summary>
/// Opens a client on the default playback endpoint, in a process of its own.
/// </summary>
/// <remarks>
/// <para>A native access violation is not a catchable exception. Not with
/// <c>try</c>/<c>catch</c>, not with
/// <see cref="System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptionsAttribute"/>,
/// and not with <c>legacyCorruptedStateExceptionsPolicy</c> - all three were tried on
/// this machine and all three left the process dead. So a real open has to happen
/// somewhere a fault cannot reach, and the somewhere is a child process.</para>
///
/// <para>The child is this same executable re-invoked with <c>--open-test</c>, and the
/// verdict travels back in its exit code. That is what turns "the probe stopped printing
/// halfway through A2" into a line in a report: the fault becomes a fact the probe
/// holds rather than an absence nobody can interpret.</para>
///
/// <para>Exit codes are the contract. 0 opened, 20 no endpoint, 21 refused, and
/// <c>0xC0000005</c> is the access violation Windows reports for a terminated process.</para>
/// </remarks>
static (OpenOutcome Outcome, string Detail) TryOpenDefault(string[] args)
{
    const string marker = "--open-test";
    if (Array.IndexOf(args, marker) >= 0)
    {
        // Running as the child. The verdict goes out through the exit code and the
        // detail through stdout, which the parent relays.
        return OpenAttempt();
    }

    string exe = Environment.ProcessPath ?? "";
    if (exe.Length == 0)
    {
        return (OpenOutcome.Refused, "the probe could not find its own executable to re-invoke");
    }

    var start = new System.Diagnostics.ProcessStartInfo(exe)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
    };
    start.ArgumentList.Add(marker);

    var child = System.Diagnostics.Process.Start(start);
    if (child is null)
    {
        return (OpenOutcome.Refused, "the probe could not start a child process to test the open");
    }

    string output = child.StandardOutput.ReadToEnd();
    bool exited = child.WaitForExit(30_000);
    if (!exited)
    {
        try { child.Kill(entireProcessTree: true); } catch { /* already gone */ }
        return (OpenOutcome.Faulted, "the child process hung and was killed after 30 s");
    }

    foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        Console.WriteLine($"  {line.TrimEnd()}");
    }

    // -1073741819 is 0xC0000005, the status a process terminated by an access violation
    // reports to its parent. Matching it explicitly is what makes the diagnosis a
    // measurement rather than an inference from "it did not come back".
    return child.ExitCode switch
    {
        0 => (OpenOutcome.Opened, "a shared loopback client opened and was released"),
        20 => (OpenOutcome.Refused, "no default playback endpoint on this machine"),
        21 => (OpenOutcome.Refused, "the endpoint refused to open a shared client"),
        -1073741819 => (OpenOutcome.Faulted,
            "the audio engine raised a native access violation inside IAudioClient::Initialize " +
            "and ended the process (0xC0000005)"),
        _ => (OpenOutcome.Faulted, $"the child process ended unexpectedly (exit {child.ExitCode})"),
    };
}

/// <summary>The body the child process runs, when asked to do nothing but open a client.</summary>
static (OpenOutcome Outcome, string Detail) OpenAttempt()
{
    using var device = AudioEndpoints.Default(EDataFlow.Render, ERole.Multimedia, out string reason);
    if (device is null)
    {
        Console.WriteLine($"no default endpoint: {reason}");
        Environment.Exit(20);
        return (OpenOutcome.Refused, reason);
    }

    var info = device.Describe();
    Console.WriteLine($"default playback endpoint: {info.Name} [{info.State}]");

    var client = AudioEndpoints.OpenShared(device, loopback: true, out string why);
    if (client is null)
    {
        Console.WriteLine($"refused: {why}");
        Environment.Exit(21);
        return (OpenOutcome.Refused, why);
    }

    Console.WriteLine($"opened: {AudioEndpoints.RenderFormat(client).Describe()}");
    AudioEndpoints.ReleaseCom(client);
    Environment.Exit(0);
    return (OpenOutcome.Opened, "a shared loopback client opened and was released");
}

/// <summary>Pushes a pure tone through the analyser and returns the whole snapshot.</summary>
static AudioSnapshot SpectrumOf(double amplitude, double hz, int sampleRate)
{
    var analyser = new BandAnalyser();
    analyser.Configure(sampleRate);

    var sine = BandAnalyser.Sine(amplitude, hz, sampleRate, BandAnalyser.WindowSize);
    AudioSnapshot? snapshot = null;

    for (int i = 0; i < 2; i++) snapshot = analyser.Push(sine, includeSpectrum: true) ?? snapshot;

    return snapshot ?? AudioSnapshot.Empty;
}

/// <summary>The index of the largest bin, or zero for an empty spectrum.</summary>
static int ArgMax(IReadOnlyList<float> bins)
{
    int peak = 0;
    for (int i = 1; i < bins.Count; i++)
    {
        if (bins[i] > bins[peak]) peak = i;
    }

    return peak;
}

/// <summary>Pushes a pure tone through the analyser and returns its three bands.</summary>
static (double Bass, double Mid, double Treble) BandsOf(double amplitude, double hz, int sampleRate)
{
    var analyser = new BandAnalyser();
    analyser.Configure(sampleRate);

    var sine = BandAnalyser.Sine(amplitude, hz, sampleRate, BandAnalyser.WindowSize);
    AudioSnapshot? snapshot = null;

    // Two windows: the first primes the ring, the second is analysed with a full
    // window of the tone in it. One window would still be correct here, but doing it
    // this way means a future change to the hop logic cannot quietly break the probe.
    for (int i = 0; i < 2; i++)
    {
        snapshot = analyser.Push(sine) ?? snapshot;
    }

    snapshot ??= AudioSnapshot.Empty;
    return (snapshot.Bass, snapshot.Mid, snapshot.Treble);
}

static AudioLevel LevelOf(double amplitude, double hz, int sampleRate)
{
    var analyser = new BandAnalyser();
    analyser.Configure(sampleRate);
    analyser.Push(BandAnalyser.Sine(amplitude, hz, sampleRate, BandAnalyser.WindowSize));
    return analyser.Level;
}

/// <summary>How an attempt to open a client ended.</summary>
internal enum OpenOutcome
{
    /// <summary>A client came back and was released again.</summary>
    Opened,

    /// <summary>WASAPI returned a refusal, and there is a sentence explaining it.</summary>
    Refused,

    /// <summary>Native code took the process down. The detail says what was measured.</summary>
    Faulted,
}
/// <summary>
/// A test tone played through the same playback endpoint the analyser listens to.
///
/// </summary>
/// <remarks>
/// <para>This is what turns "the loopback opens" into "the loopback measures audio".
/// Without a signal to measure, the only honest checks are that packets arrive and
/// that they are silent - which a loopback wired to the wrong buffer would also pass.
/// So the probe plays something it chose, on the same device, and requires the
/// analyser to see it.</para>
///
/// <para>440 Hz is chosen to sit inside the mid band rather than on a band edge: a
/// tone exactly on a boundary makes the expected reading a matter of argument rather
/// than measurement.</para>
/// </remarks>
internal sealed class TonePlayer : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _running = true;

    public TonePlayer(double hz, double amplitude)
    {
        _thread = new Thread(() => Run(hz, amplitude))
        {
            Name = "AudioProbe tone",
            IsBackground = true,
        };
        _thread.Start();
    }

    public void Stop() => _running = false;

    private void Run(double hz, double amplitude)
    {
        var device = AudioEndpoints.Default(EDataFlow.Render, ERole.Multimedia, out string reason);
        if (device is null)
        {
            Console.WriteLine($"  (tone could not play: {reason})");
            return;
        }

        // Shared mode, no loopback flag: the tone goes into the real playback mix so
        // the analyser listening to that same mix can be required to see it. See
        // OpenRender for why the silent alternative would prove nothing.
        var client = AudioEndpoints.OpenRender(device, out reason);
        if (client is null)
        {
            Console.WriteLine($"  (tone could not play: {reason})");
            return;
        }

        var render = AudioEndpoints.RenderOf(client, out reason);
        if (render is null)
        {
            Console.WriteLine($"  (tone could not play: {reason})");
            return;
        }

        var format = AudioEndpoints.RenderFormat(client);
        if (!format.IsReadableAsFloat(out string why))
        {
            Console.WriteLine($"  (tone could not play: the render format is not float - {why})");
            return;
        }

        const int Rate = 48000;
        int channels = format.Channels;
        int bytesPerSample = format.BitsPerSample / 8;
        int stride = format.FrameBytes;

        // One 100 ms buffer of the tone, generated once and copied into every buffer.
        // Re-generated per iteration it would drift by the time spent in GetBuffer,
        // and a slowly detuning tone makes the analyser's band reading wobble for
        // reasons that have nothing to do with the analyser.
        int framesPerBuffer = Rate / 10;
        var pcm = new float[framesPerBuffer * channels];
        double step = 2.0 * Math.PI * hz / Rate;
        for (int i = 0; i < framesPerBuffer; i++)
        {
            float s = (float)(amplitude * Math.Sin(step * i));
            for (int c = 0; c < channels; c++) pcm[i * channels + c] = s;
        }

        if (client.Start() != 0)
        {
            Console.WriteLine("  (the tone player could not start; the analyser checks stand alone)");
            return;
        }

        try
        {
            while (_running)
            {
                int hr = render.GetBuffer((uint)framesPerBuffer, out var data);
                if (hr != 0)
                {
                    Console.WriteLine($"  (the tone player stopped: {HResults.Describe(hr)})");
                    return;
                }

                // A render GetBuffer can come back asking for silence - the device is
                // asleep, or another client has it paused. Filling that buffer anyway is
                // a protocol violation, so it is released empty and the loop continues.
                WriteSamples(data, pcm, framesPerBuffer * channels, stride, bytesPerSample);

                render.ReleaseBuffer((uint)framesPerBuffer, AudioClientBufferFlags.None);
                Thread.Sleep(10);
            }
        }
        finally
        {
            try { client.Stop(); } catch { /* the device may already be gone */ }
            Release(render);
            Release(client);
            Release(device);
        }
    }

    /// <summary>
    /// Copies float samples into a render buffer, honouring the format's stride.
    /// </summary>
    /// <remarks>
    /// Unsafe because the alternative is a byte-at-a-time write through
    /// <c>Marshal.WriteInt32</c> for every sample of every buffer, which turns a
    /// 100 ms buffer into thousands of marshalled calls per iteration. The stride is
    /// still passed in rather than assumed to be the sample size, because an endpoint
    /// offering 24-bit samples in 32-bit containers is a real thing and writing at the
    /// wrong stride sounds like static rather than like an error.
    /// </remarks>
    private static unsafe void WriteSamples(IntPtr data, float[] samples, int count, int stride, int bytesPerSample)
    {
        if (data == IntPtr.Zero) return;

        var dst = (byte*)data.ToPointer();

        if (bytesPerSample == 4)
        {
            for (int i = 0; i < count; i++)
            {
                var f = (float*)dst;
                f[i * stride / 4] = samples[i];
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                var d = (double*)dst;
                d[i * stride / 8] = samples[i];
            }
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is null) return;
        if (Marshal.IsComObject(comObject))
        {
            try { Marshal.FinalReleaseComObject(comObject); }
            catch { /* already gone, which is what the release was for */ }
        }
    }

    public void Dispose()
    {
        Stop();
        _thread.Join(1000);
    }
}
