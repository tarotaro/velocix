using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MultiLAN.Wfp.Windows;
using Xunit;

namespace MultiLAN.Wfp.Windows.Tests;

/// <summary>
/// Pins the FWPM P/Invoke constants and 64-bit struct layouts to their documented Windows SDK values so an
/// accidental edit (like a mistyped layer GUID) is caught in CI. These assertions are a <b>source-constant
/// SDK cross-check</b>, not proof of live behaviour: real registration against the matching layers, and the
/// runtime marshalling on a real host, remain the Windows hardware gate (docs/adr/0012, G3). The fake-based
/// orchestration tests cannot catch a wrong P/Invoke constant, which is why these are separate.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WfpNativeConstantsTests
{
    // Transcribed from the Windows SDK DEFINE_GUIDs in fwpmu.h. If the SDK ever changes these, that is a
    // deliberate, reviewed event — update the literal here and in WfpNativeMethods together.
    [Fact]
    public void Ale_connect_redirect_layer_guids_match_the_sdk()
    {
        Assert.Equal(
            new Guid("c6e63c8c-b784-4562-aa7d-0a67cfcaf9a3"),
            WfpNativeMethods.FwpmLayerAleConnectRedirectV4);
        Assert.Equal(
            new Guid("587e54a7-8046-42ba-a0aa-b716250fc7fd"),
            WfpNativeMethods.FwpmLayerAleConnectRedirectV6);
    }

    [Fact]
    public void Ale_app_id_condition_guid_matches_the_sdk()
    {
        Assert.Equal(
            new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971"),
            WfpNativeMethods.FwpmConditionAleAppId);
    }

    [Fact]
    public void Object_identity_callout_keys_resolve_per_family()
    {
        // The plan's callout key must select the active family deterministically; a swapped mapping would
        // register the callout on the wrong family.
        Assert.Equal(
            WfpObjectIdentity.CalloutConnectRedirectV4,
            WfpObjectIdentity.CalloutFor(WfpLayer.AleConnectRedirectV4));
        Assert.Equal(
            WfpObjectIdentity.CalloutConnectRedirectV6,
            WfpObjectIdentity.CalloutFor(WfpLayer.AleConnectRedirectV6));
    }

    [Fact]
    public void Action_and_data_type_constants_match_the_sdk()
    {
        // FWP_ACTION_CALLOUT_TERMINATING = 0x3 | FWP_ACTION_FLAG_CALLOUT (0x4000) | FWP_ACTION_FLAG_TERMINATING (0x1000).
        Assert.Equal(0x00005003u, WfpNativeMethods.FwpActionCalloutTerminating);
        Assert.Equal(0x00000000u, WfpNativeMethods.FwpEmpty);
        Assert.Equal(0x0000000Cu, WfpNativeMethods.FwpByteBlobType); // FWP_BYTE_BLOB_TYPE
        Assert.Equal(0x00000000u, WfpNativeMethods.FwpMatchEqual);   // FWP_MATCH_EQUAL
        Assert.Equal(0x00000001u, WfpNativeMethods.FwpmSessionFlagDynamic);
    }

    // The service process is 64-bit; pin the marshalled layout so a field reorder or type change is caught.
    // Pointer-sized fields are 8 bytes, matching the x64 Windows target (and the arm64/x64 test host).
    [Fact]
    public void Native_struct_layouts_match_the_x64_abi()
    {
        Assert.Equal(8, IntPtr.Size); // guard: these sizes are only meaningful on a 64-bit host
        Assert.Equal(16, Marshal.SizeOf<WfpNativeMethods.FwpmDisplayData0>());
        Assert.Equal(16, Marshal.SizeOf<WfpNativeMethods.FwpByteBlob>());
        Assert.Equal(16, Marshal.SizeOf<WfpNativeMethods.FwpValue0>());
        Assert.Equal(20, Marshal.SizeOf<WfpNativeMethods.FwpmAction0>());
        Assert.Equal(40, Marshal.SizeOf<WfpNativeMethods.FwpmFilterCondition0>());
        Assert.Equal(64, Marshal.SizeOf<WfpNativeMethods.FwpmProvider0>());
        Assert.Equal(72, Marshal.SizeOf<WfpNativeMethods.FwpmSubLayer0>());
        Assert.Equal(72, Marshal.SizeOf<WfpNativeMethods.FwpmSession0>());
        Assert.Equal(88, Marshal.SizeOf<WfpNativeMethods.FwpmCallout0>());
        Assert.Equal(200, Marshal.SizeOf<WfpNativeMethods.FwpmFilter0>());
    }
}
