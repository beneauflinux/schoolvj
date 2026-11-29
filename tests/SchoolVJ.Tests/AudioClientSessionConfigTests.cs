using System.Runtime.InteropServices;
using SchoolVJ.Audio.Interop;

namespace SchoolVJ.Tests;

/// <summary>
/// The layout contract of <see cref="AudioClientSessionConfig"/>.
/// </summary>
/// <remarks>
/// <para>Sixteen bytes of C# guarding a 664-byte block of native memory that WASAPI
/// walks from the inside out. Nothing in the language connects the two, and nothing
/// downstream checks either: a structure that is one field short is a structure whose
/// <c>strSessionName</c> is read from unallocated memory, and the call returns an
/// HRESULT that names nothing useful. So the size is computed from the declared field
/// lengths rather than copied from a header, and the tests here check that the
/// computation and the marshaler agree.</para>
///
/// <para>These are the tests that would have caught a <c>MarshalAs</c> string in place
/// of the two inline arrays. That declaration compiles, marshals, and produces a
/// structure whose size depends on the string it was handed - so two calls to
/// <c>Initialize</c> can disagree about the size of the same value, and the second
/// one is the one that faults.</para>
/// </remarks>
public class AudioClientSessionConfigTests
{
    /// <summary>
    /// The structure is 664 bytes, and 664 is the sum of its declared fields.
    /// </summary>
    /// <remarks>
    /// <c>CbSize</c> 4, <c>SessionFlags</c> 4, <c>SessionId</c> 16, <c>ClientId</c>
    /// 64 chars, <c>SessionName</c> 256 chars - 640 bytes of UTF-16 for the two
    /// arrays, because <c>CharSet.Unicode</c> is on the struct and a char is two
    /// bytes. Both facts are load-bearing and neither is visible at the call site.
    /// </remarks>
    [Fact]
    public void The_size_is_664_bytes()
    {
        Assert.Equal(664, AudioClientSessionConfig.Size);
        Assert.Equal(
            4 + 4 + 16 + (AudioClientSessionConfig.SessionIdMaxChars * 2) +
            (AudioClientSessionConfig.SessionNameMaxChars * 2),
            AudioClientSessionConfig.Size);
    }

    /// <summary>
    /// The marshaler agrees with <see cref="AudioClientSessionConfig.Size"/>, so the
    /// number handed to the native side is the number the native side will produce.
    /// </summary>
    /// <remarks>
    /// <para><c>Size</c> is an expression over the field declarations, and this is the
    /// check that it is the right expression. The two can disagree without either
    /// being wrong in isolation: add a field, or change the char set to
    /// <c>CharSet.Ansi</c>, and the declaration-based computation keeps answering 664
    /// while the layout becomes something else entirely.</para>
    ///
    /// <para>Asserted on a default instance as well, because the marshaler sizes
    /// <c>ByValArray</c> fields from their declared <c>SizeConst</c> and not from the
    /// array that happens to be in them. A structure that marshalled to 664 when
    /// populated and 152 when not would be the same class of bug as a null array: the
    /// native side is about to read 664 bytes and the managed side has only
    /// materialised 152 of them.</para>
    /// </remarks>
    [Fact]
    public void The_marshaler_agrees_with_the_computed_size()
    {
        Assert.Equal(AudioClientSessionConfig.Size, Marshal.SizeOf<AudioClientSessionConfig>());
        Assert.Equal(AudioClientSessionConfig.Size, Marshal.SizeOf(default(AudioClientSessionConfig)));
    }

    /// <summary>
    /// Each field sits where the native declaration puts it.
    /// </summary>
    /// <remarks>
    /// WASAPI reads the structure sequentially from <c>CbSize</c> onwards, so the
    /// offsets are the contract and the field order is only a convention that happens
    /// to match it. The 8-byte gap at offset 12 to 20 is the padding before the
    /// <see cref="Guid"/>'s alignment; the gap between 152 and 664 is the 256
    /// characters of session name, and a structure that ended at 152 would have a
    /// <c>strSessionName</c> that is not there at all.
    /// </remarks>
    [Fact]
    public void The_fields_are_at_the_offsets_wasapi_reads_them_from()
    {
        Assert.Equal(0, Marshal.OffsetOf<AudioClientSessionConfig>(nameof(AudioClientSessionConfig.CbSize)));
        Assert.Equal(4, Marshal.OffsetOf<AudioClientSessionConfig>(nameof(AudioClientSessionConfig.SessionFlags)));
        Assert.Equal(8, Marshal.OffsetOf<AudioClientSessionConfig>(nameof(AudioClientSessionConfig.SessionId)));
        Assert.Equal(24, Marshal.OffsetOf<AudioClientSessionConfig>(nameof(AudioClientSessionConfig.ClientId)));
        Assert.Equal(152, Marshal.OffsetOf<AudioClientSessionConfig>(nameof(AudioClientSessionConfig.SessionName)));
    }

    /// <summary>
    /// <c>Empty()</c> fills in <c>CbSize</c>, which is the one field the native side
    /// reads first.
    /// </summary>
    [Fact]
    public void Empty_fills_in_its_own_size()
    {
        AudioClientSessionConfig config = AudioClientSessionConfig.Empty();

        Assert.Equal((uint)AudioClientSessionConfig.Size, config.CbSize);
        Assert.Equal(664u, config.CbSize);
    }

    /// <summary>
    /// <c>Empty()</c> allocates both name arrays at their declared lengths, even
    /// though their contents are empty.
    /// </summary>
    /// <remarks>
    /// The failure this prevents is not subtle but it is unrecoverable from the
    /// symptom. The arrays are declared inline with a <c>SizeConst</c>, so a null one
    /// is a structure that is not the size the native side is about to read - and the
    /// native side reads 512 bytes of session name out of a block that does not have
    /// them. A test asserting the lengths catches it here; without one it is a garbage
    /// session name on stage.
    /// </remarks>
    [Fact]
    public void Empty_allocates_both_name_arrays_at_their_declared_lengths()
    {
        AudioClientSessionConfig config = AudioClientSessionConfig.Empty();

        Assert.NotNull(config.ClientId);
        Assert.NotNull(config.SessionName);
        Assert.Equal(64, config.ClientId.Length);
        Assert.Equal(256, config.SessionName.Length);

        // Allocated and zeroed: no session flags, no session id, and two empty strings.
        Assert.Equal(0u, config.SessionFlags);
        Assert.Equal(Guid.Empty, config.SessionId);
        Assert.All(config.ClientId, c => Assert.Equal('\0', c));
        Assert.All(config.SessionName, c => Assert.Equal('\0', c));
    }

    /// <summary>
    /// A default-constructed structure has <c>CbSize == 0</c>, which is the whole
    /// reason <c>Empty()</c> exists.
    /// </summary>
    /// <remarks>
    /// <c>default</c> is the natural way to write this struct and it is the one way
    /// that cannot work: <c>CbSize</c> is what WASAPI reads to decide how much of the
    /// structure is present, and a zero says none of it is. <c>Empty()</c> exists
    /// because there is no language feature that stops a struct literal from being
    /// left at zero - the size has to be filled in by hand, every time, so the factory
    /// is where it gets filled in.
    ///
    /// <para>This is the negative half of the test above, and the reason the test above
    /// is worth having: both facts are true at once, and either one alone would be
    /// satisfied by an implementation that had lost the other.</para>
    /// </remarks>
    [Fact]
    public void A_default_constructed_config_declares_no_size_at_all()
    {
        var config = default(AudioClientSessionConfig);

        Assert.Equal(0u, config.CbSize);
        Assert.Null(config.ClientId);
        Assert.Null(config.SessionName);
    }
}
