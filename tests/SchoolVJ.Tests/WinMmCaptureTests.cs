using SchoolVJ.Audio;
using SchoolVJ.Audio.Interop;
using SchoolVJ.Engine;
using System.Runtime.InteropServices;

namespace SchoolVJ.Tests;

/// <summary>
/// The second recording stack: the legacy winmm path that exists because the modern one
/// cannot be opened on some machines at all.
/// </summary>
/// <remarks>
/// <para><b>What these tests can and cannot cover.</b> Everything that can be decided
/// without a sound card is decided here - which device a request resolves to, what a
/// format descriptor claims, where each field of a driver-owned header lives, and when a
/// faulted host is worth restarting. Whether samples actually arrive is a property of the
/// machine, so it is measured by <c>AudioProbe</c> on hardware and not asserted here; a
/// unit test that opened a microphone would be a test that fails in a quiet room.</para>
///
/// <para><b>Why the offset tests exist.</b> Because the one bug in this code that looked
/// like a hardware fault was reading a driver-written header at the wrong offset. A header
/// read at the wrong place does not throw: it returns another field's value, so the
/// capture reports buffers that never finished and frames that were never counted, which
/// is indistinguishable from a machine where the microphone is dead.</para>
/// </remarks>
public sealed class WinMmCaptureTests
{
    // ------------------------------------------- two adapters, one identical name ---

    [Fact]
    public void Two_stereo_mixes_with_the_same_name_are_reported_as_ambiguous()
    {
        // The machine this exists for: a laptop with its own Realtek plus a USB dongle
        // plugged in for a show. Both publish "Stereo Mix (Realtek(R) Audio)", because the
        // name comes from the driver and the driver does not know the other one exists.
        // winmm has no adapter identity and no endpoint GUID, so name is all there is - and
        // a request that silently took the wrong one produces silence with a healthy
        // status line, which is the hardest kind of fault to report from a stage.
        var devices = new[]
        {
            new WaveInDevice(1, "Microphone (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Stereo Mix (Realtek(R) Audio)", 2, false),
            new WaveInDevice(3, "Stereo Mix (Realtek(R) Audio)", 2, false),
        };

        var taken = WaveInCapture.SelectFor(devices, AudioSourceKind.SystemAudio, out var alsoMatching);

        // 2u and .Value both, and neither is decoration. Id is a uint, so Assert.Equal(2, ...)
        // has to unify int against uint and picks an overload that does not exist; and
        // Nullable<T> does not lift property access, so the .Value is required too.
        Assert.NotNull(taken);
        Assert.Equal(2u, taken!.Value.Id);
        Assert.Equal(new[] { "Stereo Mix (Realtek(R) Audio) [3]" }, alsoMatching);
    }

    [Fact]
    public void The_ambiguity_message_names_the_adapter_taken_and_the_one_left_out()
    {
        var message = WaveInCapture.DescribeAmbiguity(
            new WaveInDevice(2, "Stereo Mix (Realtek(R) Audio)", 2, false),
            new List<string> { "Stereo Mix (Realtek(R) Audio) [3]" });

        // Both ids have to be in the text. Two devices with the same name cannot be told
        // apart by the name, so a message that omits the ids is not actionable - and the
        // operator reading it has no other way of telling the two rows apart.
        Assert.Contains("[2]", message);
        Assert.Contains("[3]", message);
        Assert.Contains("level stays at zero", message);
    }

    [Fact]
    public void A_single_stereo_mix_is_not_reported_as_ambiguous()
    {
        var devices = new[]
        {
            new WaveInDevice(1, "Microphone (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Stereo Mix (Realtek(R) Audio)", 2, false),
        };

        var taken = WaveInCapture.SelectFor(devices, AudioSourceKind.SystemAudio, out var alsoMatching);

        Assert.NotNull(taken);
        Assert.Empty(alsoMatching);
    }

    [Fact]
    public void A_request_for_the_playback_mix_still_finds_the_microphone_device_undesirable()
    {
        // The first candidate for "mix" must be a real mix. With two microphones and no
        // mix present, selecting the first microphone would be the bug the hand-written
        // loop exists to prevent, and it must not reappear now that the loop counts.
        var devices = new[]
        {
            new WaveInDevice(1, "Microphone (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Microphone (Realtek(R) Audio)", 2, false),
        };

        var taken = WaveInCapture.SelectFor(devices, AudioSourceKind.SystemAudio, out var alsoMatching);

        Assert.Null(taken);
        Assert.Empty(alsoMatching);
    }

    [Fact]
    public void A_microphone_request_ignores_a_stereo_mix_even_when_it_comes_first()
    {
        // The mirror image of the above: ordering must not decide, the kind must.
        var devices = new[]
        {
            new WaveInDevice(1, "Stereo Mix (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Microphone (Realtek(R) Audio)", 2, false),
        };

        var taken = WaveInCapture.SelectFor(devices, AudioSourceKind.Microphone, out var alsoMatching);

        Assert.NotNull(taken);
        Assert.Equal(2u, taken!.Value.Id);
        Assert.Empty(alsoMatching);
    }

    // ------------------------------------------------------ which device, and why ---

    [Theory]
    [InlineData("Stereo Mix (Realtek(R) Audio)")]
    [InlineData("WAVE Out Mix")]
    [InlineData("VB-Audio Virtual Cable Output")]
    [InlineData("CABLE Output (2- Virtual Audio Device)")]
    [InlineData("What U Hear")]
    [InlineData("WAV_OUT Loopback")]
    public void Devices_that_carry_the_playback_mix_are_recognised(string name)
    {
        Assert.True(MixDeviceNames.IsMixDevice(name), $"\"{name}\" was not recognised as a mix device");
    }

    [Theory]
    [InlineData("Microphone (Realtek(R) Audio)")]
    [InlineData("Headset Microphone")]
    [InlineData("Line In")]
    [InlineData("Digital Audio (HDMI)")]
    [InlineData("")]
    public void Devices_that_do_not_carry_the_playback_mix_are_not(string name)
    {
        Assert.False(MixDeviceNames.IsMixDevice(name), $"\"{name}\" was mistaken for a mix device");
    }

    [Fact]
    public void A_microphone_is_never_mistaken_for_the_playback_mix()
    {
        // The specific failure this guards, and it is worth a test of its own rather than
        // as one case among many: a request for system audio that quietly opens a
        // microphone reports a mix capture which is listening to a room. The show then
        // reacts to whoever is standing near the speakers, and nothing anywhere says so.
        foreach (var name in new[] { "Microphone", "Mikrofon", "Mic", "Line In", "Audio Input" })
        {
            Assert.False(MixDeviceNames.IsMixDevice(name),
                $"a request for system audio would have opened \"{name}\" and called it the mix");
        }
    }

    [Fact]
    public void Mix_detection_does_not_depend_on_the_case_of_the_driver_name()
    {
        // Driver names come from the vendor, and "STEREO MIX" is as plausible as
        // "Stereo Mix". A case-sensitive compare would miss half of them silently.
        Assert.True(MixDeviceNames.IsMixDevice("STEREO MIX"));
        Assert.True(MixDeviceNames.IsMixDevice("stereo mix"));
    }

    // --------------------------------------------------------------- the format ---

    [Fact]
    public void A_pcm_format_fills_in_the_fields_a_driver_trusts()
    {
        // nBlockAlign and nAvgBytesPerSec are not bookkeeping in winmm: the driver sizes
        // its transfers from them and does not recompute from the rate and bit depth.
        // Leaving them zero opens a device successfully and then delivers nothing.
        var format = WinMmWaveFormat.Pcm(48000, 2, 16);

        Assert.Equal(WinMmWaveFormat.WaveFormatPcm, format.FormatTag);
        Assert.Equal((ushort)2, format.Channels);
        Assert.Equal(48000u, format.SamplesPerSec);
        Assert.Equal((ushort)16, format.BitsPerSample);
        Assert.Equal((ushort)4, format.BlockAlign);
        Assert.Equal(192000u, format.AvgBytesPerSec);
        Assert.Equal((ushort)0, format.CbSize);
    }

    [Theory]
    [InlineData(48000u, (ushort)1, (ushort)2)]
    [InlineData(44100u, (ushort)2, (ushort)4)]
    [InlineData(16000u, (ushort)1, (ushort)2)]
    public void A_frame_is_all_its_channels_and_not_its_samples(uint rate, ushort channels, int expectedBytes)
    {
        // The distinction that decides how loud a stereo signal reads. Summing channels
        // doubles a stereo signal, so a loud track reads louder than an equally loud mono
        // one and the calibration stops meaning anything.
        var format = WinMmWaveFormat.Pcm(rate, channels, 16);

        Assert.Equal(expectedBytes, format.FrameBytes);
        Assert.Equal(rate * expectedBytes, format.AvgBytesPerSec);
    }

    [Fact]
    public void A_format_describes_itself_with_the_stack_that_produced_it()
    {
        // The line an operator reads when comparing two machines, so the backend has to be
        // in it: "48 kHz" alone cannot be told apart from the WASAPI path's.
        string text = WinMmWaveFormat.Pcm(48000, 1, 16).Describe();

        Assert.Contains("48000", text);
        Assert.Contains("mono", text);
        Assert.Contains("16-bit", text);
        Assert.Contains("winmm", text);
    }

    // -------------------------------------------------------- the header layout ---

    [Fact]
    public void Header_offsets_are_the_layout_the_runtime_agrees_with()
    {
        // Not a tautology in practice: these constants are computed once, at type
        // initialisation, from the struct declaration. If the declaration changed and the
        // computation did not - or the reverse - this is the check that says so, before a
        // capture reads dwFlags out of dwUser and decides nothing ever finished.
        Assert.Equal(Marshal.SizeOf<WinMmWaveHeader>(), WaveIn.HeaderSize);

        Assert.Equal(Marshal.OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.Data)).ToInt32(),
            WaveIn.DataOffset);
        Assert.Equal(Marshal.OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.BufferLength)).ToInt32(),
            WaveIn.BufferLengthOffset);
        Assert.Equal(Marshal.OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.BytesRecorded)).ToInt32(),
            WaveIn.BytesRecordedOffset);
        Assert.Equal(Marshal.OffsetOf<WinMmWaveHeader>(nameof(WinMmWaveHeader.Flags)).ToInt32(),
            WaveIn.FlagsOffset);
    }

    [Fact]
    public void The_flags_are_the_ones_the_driver_actually_sets()
    {
        // WHDR_DONE is the bit the poll reads and the bit that is cleared before a buffer
        // is re-queued. A different constant here does not throw: it reads another field
        // and the capture either never collects a buffer or collects the same one forever.
        Assert.Equal(0x00000001u, (uint)WaveIn.WhdrDone);
        Assert.Equal(0x00000002u, (uint)WaveIn.WhdrPrepared);
        Assert.Equal(0x00000004u, (uint)WaveIn.WhdrInQueue);
    }

    [Fact]
    public void The_default_device_is_requested_by_name_and_not_by_index()
    {
        // WAVE_MAPPER is what asks Windows for whatever the user has chosen. Using 0 here
        // would silently bind to whatever the driver listed first, which is not the same
        // device and is not what the Sound dialog is showing.
        Assert.Equal(0xFFFFFFFFu, WaveIn.WaveMapper);
    }

    [Theory]
    [InlineData(4, "format")]
    [InlineData(5, "in use")]
    [InlineData(6, "recording")]
    [InlineData(8, "no recording device")]
    public void The_winmm_codes_that_mean_something_are_named(int code, string expected)
    {
        // These four are the ones an operator can act on, and they call for different next
        // moves: "no recording device" is a machine setting, "the device does not support
        // that format" is the next rate in the list to try, and "already in use" is another
        // program holding the microphone.
        string text = WaveIn.Describe(code);

        Assert.NotEmpty(text);
        Assert.Contains(expected, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unrecognised_winmm_code_still_says_which_code_it_was()
    {
        // The rest collapse to the number on purpose. An invented description of an
        // MMSYSERR constant nobody has looked up is worse than the code in a log, because
        // it sounds like something and gets believed.
        string text = WaveIn.Describe(999);

        Assert.Contains("999", text);
        Assert.Contains("winmm", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_successful_call_is_not_described_as_a_failure()
    {
        Assert.Equal("ok", WaveIn.Describe(0));
    }

    [Fact]
    public void Audio_being_off_is_reported_as_such()
    {
        Assert.Equal("audio reactivity is off", AudioFactory.Open(AudioSourceKind.Off).Reason);
    }

    // ------------------------------------------------- the machine, if it has one ---

    [Fact]
    public void The_legacy_stack_reports_its_devices_with_names()
    {
        // A machine with no winmm recording device at all is a legitimate machine - that
        // is what a fresh Windows with only a disabled Stereo Mix looks like - so this
        // asserts nothing about how many there are. What it does assert is that the ones
        // that exist are named: an unnamed device was the bug where a sentinel value
        // instead of a real one was opened, and the panel then said it was listening to
        // nothing at all.
        foreach (var device in WaveIn.Devices())
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Name),
                $"winmm device {device.Id} came back with no name");
        }
    }

    [Fact]
    public void Enumerating_the_legacy_stack_agrees_with_counting_it()
    {
        // The count and the list are two different calls into the driver, and a capture
        // that enumerated one and opened another would open an index it never saw.
        var devices = WaveIn.Devices();

        Assert.Equal((int)WaveIn.DeviceCount(), devices.Count);
        Assert.Equal(devices.Count, devices.Select(d => d.Id).Distinct().Count());
    }

    // ---------------------------------------------------------- the preference ---

    [Fact]
    public void Audio_off_never_opens_anything_however_it_is_asked()
    {
        // Every preference, including the legacy-only one. "Off" is the operator saying no,
        // and a backend flag that overrode it would open a device the show was told not to
        // use - which is also a microphone, on a machine where that means an indicator
        // light comes on for no stated reason.
        foreach (var preference in new[]
                 {
                     AudioBackendPreference.Any,
                     AudioBackendPreference.WasapiOnly,
                     AudioBackendPreference.LegacyOnly,
                 })
        {
            var start = AudioFactory.Open(AudioSourceKind.Off, SchoolVJ.Audio.Interop.ERole.Multimedia, preference);

            Assert.False(start.Ok, $"{preference} opened a capture for audio that is off");
            Assert.Equal("audio reactivity is off", start.Reason);
            Assert.Null(start.Capture);
        }
    }

    // ------------------------------------------------------------- the retry -----

    [Fact]
    public void A_faulted_host_is_retried_on_the_legacy_stack()
    {
        // The access-violation code is the only evidence a process killed inside the audio
        // engine leaves behind, so it is the only thing this decision can be made from.
        Assert.True(AudioFeed.ShouldRetryOnLegacyStack(unchecked((int)0xC0000005), alreadyRetried: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(1)]
    public void An_ordinary_exit_is_not_retried_on_the_legacy_stack(int exitCode)
    {
        // The direction this is most likely to get wrong. A host that refuses to open - no
        // microphone, no playback device, nothing will take the format - would be refused
        // identically by the second stack, and retrying would double the time an operator
        // waits for a message that says the same thing either way.
        Assert.False(AudioFeed.ShouldRetryOnLegacyStack(exitCode, alreadyRetried: false));
    }

    [Fact]
    public void A_host_is_never_retried_twice()
    {
        // A machine that faults on both stacks has already said everything a second
        // attempt would say, and a show is the wrong place to spawn processes.
        Assert.False(AudioFeed.ShouldRetryOnLegacyStack(unchecked((int)0xC0000005), alreadyRetried: true));
    }

    // ------------------------------------------- the device the operator names ---

    [Fact]
    public void The_device_an_operator_names_is_the_one_that_is_opened()
    {
        // The machine this exists for, exactly as it reported itself: three recording
        // devices, of which two are microphones. "Microphone" matches both, and which one
        // is taken comes down to the order the driver enumerated them in. An operator who
        // means the jack in the front and is given the one in the lid gets a capture that
        // works perfectly and measures the wrong room.
        var devices = new[]
        {
            new WaveInDevice(0, "Externes Mikrofon (Realtek(R) Audio)", 2, false),
            new WaveInDevice(1, "Stereo Mix (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Microphone (Realtek(R) Audio)", 2, false),
        };

        var picked = WaveInCapture.PickNamed(devices, 0, out string reason);

        Assert.True(picked is { }, $"device 0 is on the machine, not for this reason: {reason}");
        Assert.Equal("Externes Mikrofon (Realtek(R) Audio)", picked!.Value.Name);
        Assert.Equal("", reason);
    }

    [Fact]
    public void A_named_device_wins_even_when_it_contradicts_the_source()
    {
        // The point of naming a device is to stop the name matching from overruling it. If
        // "Microphone" could still filter the result, then choosing Stereo Mix while the
        // source reads Microphone would be quietly ignored - and the operator would have no
        // way back except changing the source, which is the thing they were trying to avoid.
        var devices = new[]
        {
            new WaveInDevice(0, "Stereo Mix (Realtek(R) Audio)", 2, false),
            new WaveInDevice(1, "Microphone (Realtek(R) Audio)", 2, false),
        };

        // Which device would the microphone kind have picked, had it been asked?
        var guessed = WaveInCapture.SelectFor(devices, AudioSourceKind.Microphone, out _);
        Assert.Equal(1u, guessed!.Value.Id);

        // And the named one, which is not that - reached through PickNamed, which is what
        // TryOpen calls, so the answer here is the answer the app gets rather than a
        // restatement of it.
        var named = WaveInCapture.PickNamed(devices, 0, out _);
        Assert.True(named is { });
        Assert.NotEqual(guessed!.Value.Id, named!.Value.Id);
    }

    [Fact]
    public void A_device_that_is_no_longer_there_is_not_replaced_by_the_guess()
    {
        // winmm numbers are driver-local indices that move when a device is plugged in or
        // Windows restarts, so a remembered number can name a different jack than it did.
        // Falling back to the guess would produce levels from the wrong input and report
        // them as working, which is the one outcome the explicit choice existed to end -
        // and this is the recovery path, the place where the mistake would be hardest to
        // see, because it arrives looking like a working capture.
        var devices = new[]
        {
            new WaveInDevice(0, "Microphone (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Stereo Mix (Realtek(R) Audio)", 2, false),
        };

        var picked = WaveInCapture.PickNamed(devices, 1, out string why);

        Assert.Null(picked);
        Assert.NotEqual("", why);
    }

    [Fact]
    public void A_missing_device_is_named_along_with_what_the_machine_has()
    {
        // "Device 1 is gone" is a dead end. The operator is one click from a working
        // capture and needs to know which row to click, which means the numbers have to be
        // in the sentence - including that 1 is absent while 0 and 2 are present, since a
        // shifted list is the normal shape of this fault.
        var devices = new[]
        {
            new WaveInDevice(0, "Externes Mikrofon (Realtek(R) Audio)", 2, false),
            new WaveInDevice(2, "Stereo Mix (Realtek(R) Audio)", 2, false),
        };

        Assert.Null(WaveInCapture.PickNamed(devices, 1, out string why));

        Assert.Contains("[1]", why);
        Assert.Contains("[0]", why);
        Assert.Contains("[2]", why);
        Assert.Contains("Externes Mikrofon", why);
        Assert.Contains("Stereo Mix", why);
    }

    [Fact]
    public void A_named_device_is_served_by_the_stack_that_can_open_it()
    {
        // A winmm device number is a driver-local index; a WASAPI endpoint id is a GUID.
        // Matching one against the other would be guessing again, and less visibly so -
        // which is why a named device skips WASAPI rather than being translated.
        Assert.Equal(
            AudioBackendPreference.LegacyOnly,
            AudioFactory.EffectivePreference(AudioSourceKind.Microphone, 0, AudioBackendPreference.Any));

        // Without a name, nothing changes: the usual order still applies.
        Assert.Equal(
            AudioBackendPreference.Any,
            AudioFactory.EffectivePreference(AudioSourceKind.Microphone, null, AudioBackendPreference.Any));
    }

    [Fact]
    public void An_explicit_wasapi_only_is_not_overruled_by_a_named_device()
    {
        // Somebody asked for one stack specifically. Answering with the other one is the
        // same error pointing the other way, so the request fails instead - and says why.
        Assert.Equal(
            AudioBackendPreference.WasapiOnly,
            AudioFactory.EffectivePreference(AudioSourceKind.Microphone, 0, AudioBackendPreference.WasapiOnly));
    }

    [Fact]
    public void Changing_the_device_restarts_the_host_even_with_the_same_source()
    {
        // The fault this guards is invisible: the host keeps running, reports success, and
        // measures the microphone the operator just moved away from. Restarting on the
        // source alone looks fine until the moment the source is right and the device is not.
        Assert.True(AudioFeed.NeedsRestart(
            running: true, AudioSourceKind.Microphone, currentDevice: 0,
            AudioSourceKind.Microphone, wantedDevice: 2));
    }

    [Fact]
    public void The_same_device_and_source_leaves_a_running_host_alone()
    {
        // The other direction, and the reason this is a predicate rather than a restart:
        // the panel writes its combo back on every refresh, and a restart per refresh would
        // spawn a process several times a second.
        Assert.False(AudioFeed.NeedsRestart(
            running: true, AudioSourceKind.SystemAudio, currentDevice: 1,
            AudioSourceKind.SystemAudio, wantedDevice: 1));
    }

    [Fact]
    public void A_stopped_host_is_restarted_for_any_request()
    {
        Assert.True(AudioFeed.NeedsRestart(
            running: false, AudioSourceKind.Off, currentDevice: null,
            AudioSourceKind.Microphone, wantedDevice: null));
    }

    }