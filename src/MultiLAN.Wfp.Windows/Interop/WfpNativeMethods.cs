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

    // Well-known WFP GUIDs, transcribed from the Windows SDK DEFINE_GUIDs in fwpmu.h. The exact values are
    // pinned by WfpNativeConstantsTests so an accidental edit is caught; live registration against the
    // matching layers is still the G3 hardware gate. The DEFINE_GUID byte groups map to the string form as
    // {Data1}-{Data2}-{Data3}-{Data4[0..1]}-{Data4[2..7]}.
    //
    //   DEFINE_GUID(FWPM_LAYER_ALE_CONNECT_REDIRECT_V4,
    //       0xc6e63c8c, 0xb784, 0x4562, 0xaa, 0x7d, 0x0a, 0x67, 0xcf, 0xca, 0xf9, 0xa3);
    internal static readonly Guid FwpmLayerAleConnectRedirectV4 =
        new("c6e63c8c-b784-4562-aa7d-0a67cfcaf9a3");
    //   DEFINE_GUID(FWPM_LAYER_ALE_CONNECT_REDIRECT_V6,
    //       0x587e54a7, 0x8046, 0x42ba, 0xa0, 0xaa, 0xb7, 0x16, 0x25, 0x0f, 0xc7, 0xfd);
    internal static readonly Guid FwpmLayerAleConnectRedirectV6 =
        new("587e54a7-8046-42ba-a0aa-b716250fc7fd");
    //   DEFINE_GUID(FWPM_CONDITION_ALE_APP_ID,
    //       0xd78e1e87, 0x8644, 0x4ea5, 0x94, 0x37, 0xd8, 0x09, 0xec, 0xef, 0xc9, 0x71);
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
