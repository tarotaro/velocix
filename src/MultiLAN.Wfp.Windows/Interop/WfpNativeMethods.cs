using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// P/Invoke surface for the Windows Filtering Platform user-mode API (<c>fwpuclnt.dll</c>) and the app-ID
/// helper. This is the <b>only</b> place real WFP calls are declared; it is isolated in the Windows-only
/// <c>MultiLAN.Wfp.Windows</c> project and guarded by <see cref="SupportedOSPlatformAttribute"/>, so the
/// cross-platform core never takes a Windows dependency and non-Windows CI builds it against reference
/// assemblies without ever invoking it.
/// </summary>
/// <remarks>
/// <para><b>Layout note (x64).</b> The managed struct layouts below mirror the Windows SDK
/// (<c>fwpmtypes.h</c>/<c>fwptypes.h</c>) for the 64-bit service process VELOCIX ships. Pointer-sized and
/// <c>UINT64</c> fields are modelled with <see cref="IntPtr"/>/<see cref="ulong"/> so natural alignment
/// reproduces the native layout. The native engine refuses to run on a non-64-bit process rather than
/// risk a mismatched layout.</para>
/// <para><b>Verification gate (G3).</b> These signatures and layouts, and the live registration / rollback
/// / teardown behaviour that uses them, are exercised only on real Windows hardware with a signed callout
/// registered. That hardware gate (docs/adr/0012, G1/G2/G3) is NOT performed by this change and must not be
/// reported as verified; the GUID layer keys in particular must be confirmed against the installed Windows
/// SDK headers before trusting a live arm.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class WfpNativeMethods
{
    internal const string FwpuclntDll = "fwpuclnt.dll";

    /// <summary><c>FWPM_SESSION_FLAG_DYNAMIC</c> — objects auto-remove when the session handle closes.</summary>
    internal const uint FwpmSessionFlagDynamic = 0x00000001;

    /// <summary><c>RPC_C_AUTHN_WINNT</c> — the authentication service for the local FWPM RPC binding.</summary>
    internal const uint RpcCAuthnWinNt = 10;

    // FWP_DATA_TYPE values (fwptypes.h).
    internal const uint FwpEmpty = 0x00000000;
    internal const uint FwpByteBlobType = 0x0000000C;

    // FWP_MATCH_TYPE values (fwptypes.h).
    internal const uint FwpMatchEqual = 0x00000000;

    // FWP_ACTION_TYPE: FWP_ACTION_CALLOUT_TERMINATING = 0x3 | FWP_ACTION_FLAG_CALLOUT | FWP_ACTION_FLAG_TERMINATING.
    internal const uint FwpActionFlagTerminating = 0x00001000;
    internal const uint FwpActionFlagCallout = 0x00004000;
    internal const uint FwpActionCalloutTerminating = 0x00000003 | FwpActionFlagCallout | FwpActionFlagTerminating;

    // Well-known WFP GUIDs (fwpmu.h). MUST be confirmed against the installed Windows SDK headers in the
    // G3 hardware gate before trusting a live arm — they are latent until then.
    internal static readonly Guid FwpmLayerAleConnectRedirectV4 =
        new("c6e63c8c-b784-4562-903c-5f85c1d4ce95");
    internal static readonly Guid FwpmLayerAleConnectRedirectV6 =
        new("587e54b7-9a4e-4f72-a3b7-6d0f4e6d5d9b");
    internal static readonly Guid FwpmConditionAleAppId =
        new("d78e1e87-8644-4ea5-9437-d809ecefc971");

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmDisplayData0
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpByteBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmSession0
    {
        public Guid SessionKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public uint TxnWaitTimeoutInMSec;
        public uint ProcessId;
        public IntPtr Sid;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Username;
        public int KernelMode; // BOOL
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmProvider0
    {
        public Guid ProviderKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public FwpByteBlob ProviderData;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ServiceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmSubLayer0
    {
        public Guid SubLayerKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey; // GUID*
        public FwpByteBlob ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmCallout0
    {
        public Guid CalloutKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey; // GUID*
        public FwpByteBlob ProviderData;
        public Guid ApplicableLayer;
        public uint CalloutId;
    }

    // FWP_VALUE0 / FWP_CONDITION_VALUE0 share this shape: a 4-byte type, then an 8-byte-aligned union we
    // only ever populate with a pointer (byte-blob) or leave empty (weight auto-assigned by WFP).
    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpValue0
    {
        public uint Type;
        public IntPtr Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmFilterCondition0
    {
        public Guid FieldKey;
        public uint MatchType;
        public FwpValue0 ConditionValue; // FWP_CONDITION_VALUE0, same layout
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmAction0
    {
        public uint Type;
        public Guid CalloutKey; // union { GUID filterType; GUID calloutKey; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FwpmFilter0
    {
        public Guid FilterKey;
        public FwpmDisplayData0 DisplayData;
        public uint Flags;
        public IntPtr ProviderKey; // GUID*
        public FwpByteBlob ProviderData;
        public Guid LayerKey;
        public Guid SubLayerKey;
        public FwpValue0 Weight;
        public uint NumFilterConditions;
        public IntPtr FilterCondition; // FWPM_FILTER_CONDITION0*
        public FwpmAction0 Action;
        public ulong RawContextOrProviderContextKeyLow;  // union { UINT64 rawContext; GUID providerContextKey; }
        public ulong RawContextOrProviderContextKeyHigh;  // second half of the 16-byte union
        public IntPtr Reserved; // GUID*
        public ulong FilterId;
        public FwpValue0 EffectiveWeight;
    }

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmEngineOpen0(
        [MarshalAs(UnmanagedType.LPWStr)] string? serverName,
        uint authnService,
        IntPtr authIdentity,
        in FwpmSession0 session,
        out IntPtr engineHandle);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmProviderAdd0(IntPtr engineHandle, in FwpmProvider0 provider, IntPtr sd);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmSubLayerAdd0(IntPtr engineHandle, in FwpmSubLayer0 subLayer, IntPtr sd);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmCalloutAdd0(
        IntPtr engineHandle, in FwpmCallout0 callout, IntPtr sd, out uint id);

    [DllImport(FwpuclntDll)]
    internal static extern uint FwpmFilterAdd0(
        IntPtr engineHandle, in FwpmFilter0 filter, IntPtr sd, out ulong id);

    [DllImport(FwpuclntDll)]
    internal static extern void FwpmFreeMemory0(ref IntPtr p);

    [DllImport(FwpuclntDll, CharSet = CharSet.Unicode)]
    internal static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);
}
