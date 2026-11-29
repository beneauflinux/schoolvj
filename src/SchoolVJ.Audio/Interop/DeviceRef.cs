using System.Runtime.InteropServices;

namespace SchoolVJ.Audio.Interop;

/// <summary>
/// A reference to one audio endpoint, held as a raw COM interface pointer.
/// </summary>
/// <remarks>
/// <para><b>Why this exists instead of a <c>[ComImport]</c> interface.</b> The obvious
/// way to talk to an endpoint is to declare <c>IMMDevice</c> as a
/// <c>[ComImport]</c> interface and let the runtime wrap it. That works on most
/// machines. It does not work on all of them, and the way it fails is the kind that
/// looks like a bug in this code.</para>
///
/// <para>Measured on this machine, on every one of 24 endpoints - including the single
/// Active one: <c>QueryInterface</c> for <c>IID_IMMDevice</c>, for
/// <c>IID_IMMEndpoint</c>, for <c>IID_IAudioClient</c> and for the enumerator's own
/// IID all return <c>E_NOINTERFACE</c>. <c>QueryInterface</c> for
/// <c>IID_IUnknown</c> succeeds. The vtable is <c>MMDevApi.dll</c>'s own - not a CLR
/// trampoline - and the objects answer <c>GetId</c>, <c>GetState</c> and
/// <c>Activate</c> correctly when those slots are called directly. So the objects are
/// genuine and functional; they simply refuse to be <i>named</i>.</para>
///
/// <para>An endpoint is something this code is <i>given</i> by the enumerator, never
/// something it goes looking for, so a refusal to be re-identified is not information
/// worth losing the endpoint over. Holding the pointer and calling the documented
/// slots is both the route that works everywhere and the honest description of what
/// the API is doing here.</para>
///
/// <para>The slot numbers are the <c>IMMDevice</c> layout, which is the same layout the
/// <c>[ComImport]</c> declaration beside this file relies on - a COM interface's
/// vtable is its ABI, and a wrong slot number produces a wrong return value rather
/// than a crash, so they are named and commented rather than written as bare numbers
/// at the call sites.</para>
///
/// <para>Ownership: this type owns exactly one reference, the one it was handed, and
/// <see cref="Dispose"/> gives it back. Callers that receive a pointer from
/// <c>Item</c>, <c>GetDefaultAudioEndpoint</c> or <c>GetDevice</c> have taken that
/// reference and must dispose of it.</para>
/// </remarks>
public sealed class DeviceRef : IDisposable
{
    // IMMDevice: 0 QueryInterface, 1 AddRef, 2 Release, 3 Activate,
    //             4 OpenPropertyStore, 5 GetId, 6 GetState.
    private const int SlotActivate = 3;
    private const int SlotOpenPropertyStore = 4;
    private const int SlotGetId = 5;
    private const int SlotGetState = 6;

    // IPropertyStore, after IUnknown: 3 GetCount, 4 GetAt, 5 GetValue.
    private const int SlotGetValue = 5;

    // PKEY_Device_FriendlyName: fmtid A45C254E-DF1C-4EFD-8020-67D146A850E0, pid 14.
    private static readonly Guid PkeyDeviceFriendlyName =
        new("A45C254E-DF1C-4EFD-8020-67D146A850E0");

    private const uint PidDeviceFriendlyName = 14;

    // STGM_READ. A scan must never be able to write, so the access mask is a named
    // constant rather than a literal at the call site.
    private const uint StgmRead = 0;

    private readonly IntPtr _self;
    private readonly IntPtr _vtable;
    private bool _disposed;

    private DeviceRef(IntPtr owned)
    {
        _self = owned;
        _vtable = Marshal.ReadIntPtr(owned);
    }

    /// <summary>Takes ownership of a reference, or null when there was nothing to take.</summary>
    public static DeviceRef? Take(IntPtr raw) => raw == IntPtr.Zero ? null : new DeviceRef(raw);

    /// <summary>The endpoint's system-unique id, or "" when the call failed.</summary>
    public string Id()
    {
        var getId = Fn<GetIdFn>(SlotGetId);
        int hr = getId(_self, out IntPtr block);
        if (hr != 0 || block == IntPtr.Zero) return "";

        try
        {
            return Marshal.PtrToStringUni(block) ?? "";
        }
        finally
        {
            // GetId hands back a CoTaskMemAlloc'd string whether or not the id is
            // wanted. Reading it without freeing it leaks once per endpoint per scan,
            // and scans happen on every device-list refresh.
            NativeMethods.CoTaskMemFree(block);
        }
    }

    /// <summary>The endpoint's state. Unplugged is a real answer, not a failure.</summary>
    public AudioDeviceState State()
    {
        var getState = Fn<GetStateFn>(SlotGetState);
        int hr = getState(_self, out uint state);
        return hr == 0 ? (AudioDeviceState)state : AudioDeviceState.Unreadable;
    }

    /// <summary>
    /// Activates the endpoint as an <see cref="IAudioClient"/>, or null with the reason.
    /// </summary>
    /// <remarks>
    /// <para>The activated object is one of the few that <i>does</i> answer
    /// <c>QueryInterface</c> - measured, <c>QI(IAudioClient)</c> returns <c>S_OK</c>
    /// while <c>QI(IAudioRenderClient)</c> on the same object returns
    /// <c>E_NOINTERFACE</c>, which is expected because that interface is not available
    /// until the client has been initialised. So the client is wrapped as a normal
    /// typed <c>[ComImport]</c> interface and the rest of this project needs no
    /// hand-rolled calls at all.</para>
    ///
    /// <para>Reference bookkeeping, which is the part that is easy to get wrong:
    /// <c>Activate</c> hands over one reference, <c>QueryInterface</c> hands over a
    /// second, and the runtime call call wrapper takes ownership of the second. The
    /// first is released here; the second is released when the caller disposes the
    /// returned client.</para>
    /// </remarks>
    public IAudioClient? ActivateClient(out string reason)
    {
        reason = "";

        var activate = Fn<ActivateFn>(SlotActivate);
        var iid = typeof(IAudioClient).GUID;
        int hr = activate(_self, ref iid, NativeMethods.ClsctxAll, IntPtr.Zero, out IntPtr raw);
        if (hr != 0 || raw == IntPtr.Zero)
        {
            reason = $"the endpoint would not produce an audio client: {HResults.Describe(hr)}";
            if (raw != IntPtr.Zero) Marshal.Release(raw);
            return null;
        }

        try
        {
            int qiHr = Marshal.QueryInterface(raw, ref iid, out IntPtr typed);
            if (qiHr != 0 || typed == IntPtr.Zero)
            {
                reason = $"the activated audio client could not be wrapped: {HResults.Describe(qiHr)}";
                if (typed != IntPtr.Zero) Marshal.Release(typed);
                return null;
            }

            return (IAudioClient)Marshal.GetObjectForIUnknown(typed);
        }
        catch (InvalidCastException)
        {
            // The activation succeeded but the object is not an IAudioClient, which is
            // a different fault from the one above and worth its own sentence.
            reason = "the endpoint produced an object that is not an audio client";
            return null;
        }
        finally
        {
            Marshal.Release(raw);
        }
    }

    /// <summary>
    /// The endpoint's friendly name, or "" when the property store has nothing to say.
    /// </summary>
    /// <remarks>
    /// <para>This has to ask, because the id does not contain it. An endpoint id looks
    /// like <c>{0.0.0.00000000}.{2e48ea89-7f20-4383-9ffb-3be7afe1b395}</c>, and the
    /// segment before the GUID reads like a name - it is not. It is a placeholder that
    /// is <c>0.0.0.00000000</c> for every playback endpoint and <c>0.0.1.00000000</c>
    /// for every recording one. Measured across all 24 endpoints on this machine, the
    /// name that assumption produces is the eight characters <c>00000000</c>.</para>
    ///
    /// <para>The real name is <c>PKEY_Device_FriendlyName</c> in the property store, so
    /// reaching it is <c>OpenPropertyStore</c> and then <c>IPropertyStore::GetValue</c>.
    /// The result is a <c>PROPVARIANT</c> that owns whatever it holds, so it is cleared
    /// rather than merely freed - a property store that leaks a string per endpoint per
    /// device-list refresh is a slow leak with no symptom until the process is much
    /// larger than it should be.</para>
    ///
    /// <para>Failure is not worth throwing over. The id is always available and always
    /// unique, and an operator choosing a microphone is better served by a GUID in the
    /// list than by an empty row.</para>
    /// </remarks>
    public string FriendlyName()
    {
        IntPtr store = IntPtr.Zero;
        IntPtr variant = IntPtr.Zero;

        try
        {
            var openStore = Fn<OpenPropertyStoreFn>(SlotOpenPropertyStore);
            int hr = openStore(_self, StgmRead, out store);
            if (hr != 0 || store == IntPtr.Zero) return "";

            IntPtr vtable = Marshal.ReadIntPtr(store);
            var getValue = Marshal.GetDelegateForFunctionPointer<GetValueFn>(
                Marshal.ReadIntPtr(vtable, SlotGetValue * IntPtr.Size));

            // PROPERTYKEY is {fmtid, pid}: a 16-byte GUID and a 4-byte id, the id padded
            // out to the struct's 8-byte alignment. Allocated rather than pinned so the
            // address is stable for the duration of the call.
            IntPtr key = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.Copy(PkeyDeviceFriendlyName.ToByteArray(), 0, key, 16);
                Marshal.WriteInt32(key, 16, unchecked((int)PidDeviceFriendlyName));
                Marshal.WriteInt32(key, 20, 0);

                // A PROPVARIANT is 16 bytes on x86 and 24 on x64, because it ends in a
                // pointer-sized union. Computed rather than written down, since a buffer
                // one word short is one the engine writes past.
                variant = Marshal.AllocHGlobal(PropVariantSize);
                int valueHr = getValue(store, key, variant);
                return valueHr == 0 ? ReadVariantString(variant) : "";
            }
            finally
            {
                Marshal.FreeHGlobal(key);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            return "";
        }
        finally
        {
            if (variant != IntPtr.Zero)
            {
                // PropVariantClear is the only thing that knows what the value union
                // holds, so it has to be the one to let it go.
                PropVariantClear(variant);
                Marshal.FreeHGlobal(variant);
            }

            if (store != IntPtr.Zero) Marshal.Release(store);
        }
    }

    /// <summary>
    /// Reads a string out of a PROPVARIANT, whichever of the two string shapes it holds.
    /// </summary>
    /// <remarks>
    /// <c>VT_LPSTR</c> and <c>VT_LPWSTR</c> are the two a friendly name arrives as, and
    /// they are laid out differently: the wide one holds a pointer, the narrow one holds
    /// the bytes inline. Reading the wide case as the narrow one yields a name made of
    /// the low half of a pointer, which is a string that looks almost right and is not,
    /// so the tag is checked rather than assumed.
    /// </remarks>
    private static string ReadVariantString(IntPtr variant)
    {
        ushort kind = unchecked((ushort)(Marshal.ReadInt16(variant) & 0x0FFF));

        // VT_LPSTR: characters inline, 8 bytes in, NUL-terminated.
        if (kind == 30) return Marshal.PtrToStringAnsi(variant + 8) ?? "";

        // VT_LPWSTR: a pointer to characters, at the same offset on both bitnesses.
        if (kind == 31) return Marshal.PtrToStringUni(Marshal.ReadIntPtr(variant + 8)) ?? "";

        return "";
    }

    private static int PropVariantSize => 8 + (2 * IntPtr.Size);

    /// <summary>Everything this endpoint can say about itself, for the device list.</summary>
    public AudioEndpointInfo Describe()
    {
        string id = Id();

        // The property store is the only place a real name lives, so it is asked first.
        // The id is the fallback rather than the other way round, because a GUID in a
        // device list is ugly but a row that cannot be told apart from another empty
        // row is worse.
        string name = FriendlyName();
        if (name.Length == 0) name = AudioEndpoints.ShortName(id);

        return new AudioEndpointInfo(id, name, State());
    }

    private T Fn<T>(int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(_vtable, slot * IntPtr.Size));

    /// <summary>Gives back the reference this object owns. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Marshal.Release(_self);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ActivateFn(IntPtr self, ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OpenPropertyStoreFn(IntPtr self, uint access, out IntPtr properties);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIdFn(IntPtr self, out IntPtr id);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStateFn(IntPtr self, out uint state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetValueFn(IntPtr self, IntPtr key, IntPtr value);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr variant);
}
