using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static MultiLAN.Wfp.Windows.WfpNativeMethods;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// Production <see cref="IWfpFwpmEngine"/>: opens a real, <b>dynamic</b> FWPM user-mode session. A dynamic
/// session removes every object it added when its handle closes or the hosting process exits, which is the
/// fail-open guarantee the redirect lifecycle relies on. All real WFP calls are isolated here and in
/// <see cref="WfpNativeMethods"/>; nothing in <c>MultiLAN.Core</c> depends on them.
/// </summary>
/// <remarks>
/// Live FWPM registration / rollback / teardown behaviour is validated only on real Windows hardware with
/// a signed callout registered (docs/adr/0012, gate G3) and is NOT verified by this change. In every build
/// shipped here the production <see cref="WfpEnvironment"/> reports <c>IsCalloutRegistered == false</c>, so
/// <see cref="WindowsWfpRedirectEngine"/> never reaches the arm step on a real host and this engine stays
/// dormant until the signed-callout gate lands.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class FwpmNativeEngine : IWfpFwpmEngine
{
    public IWfpFwpmSession OpenDynamicSession()
    {
        // The struct layouts in WfpNativeMethods mirror the 64-bit SDK; refuse a non-64-bit process rather
        // than risk a mismatched marshalling layout. Reported as a fail-open "cannot arm" condition.
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException("VELOCIX WFP arm requires a 64-bit process.");

        var session = new FwpmSession0
        {
            DisplayData = new FwpmDisplayData0
            {
                Name = WfpObjectIdentity.ProviderName,
                Description = WfpObjectIdentity.ProviderDescription,
            },
            Flags = FwpmSessionFlagDynamic,
        };

        uint status = FwpmEngineOpen0(null, RpcCAuthnWinNt, IntPtr.Zero, in session, out IntPtr handle);
        if (status != 0)
            throw new WfpInteropException("FwpmEngineOpen0", status);

        return new FwpmNativeSession(handle);
    }
}

/// <summary>
/// A single open FWPM session handle. Each method is one FWPM user-mode call; the engine orchestrates the
/// transaction, add ordering, rollback, and teardown around them.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FwpmNativeSession : IWfpFwpmSession
{
    private IntPtr _handle;
    private IntPtr _providerKeyPtr; // persistent GUID* referenced by sublayer/callout/filter adds

    internal FwpmNativeSession(IntPtr handle)
    {
        _handle = handle;
        _providerKeyPtr = AllocGuid(WfpObjectIdentity.Provider);
    }

    public void BeginTransaction()
    {
        uint status = FwpmTransactionBegin0(_handle, 0);
        if (status != 0) throw new WfpInteropException("FwpmTransactionBegin0", status);
    }

    public void CommitTransaction()
    {
        uint status = FwpmTransactionCommit0(_handle);
        if (status != 0) throw new WfpInteropException("FwpmTransactionCommit0", status);
    }

    public void AbortTransaction()
    {
        uint status = FwpmTransactionAbort0(_handle);
        if (status != 0) throw new WfpInteropException("FwpmTransactionAbort0", status);
    }

    public void AddProvider(WfpProviderSpec provider)
    {
        var native = new FwpmProvider0
        {
            ProviderKey = provider.Key,
            DisplayData = new FwpmDisplayData0 { Name = provider.Name, Description = provider.Description },
            // Persistent so the provider (and the objects under it) survive a service restart and can be
            // cleaned up deterministically; the dynamic session still removes them on handle close.
            Flags = 0,
            ServiceName = null,
        };
        uint status = FwpmProviderAdd0(_handle, in native, IntPtr.Zero);
        if (status != 0) throw new WfpInteropException("FwpmProviderAdd0", status);
    }

    public void AddSubLayer(WfpSubLayerSpec subLayer)
    {
        var native = new FwpmSubLayer0
        {
            SubLayerKey = subLayer.Key,
            DisplayData = new FwpmDisplayData0 { Name = subLayer.Name, Description = subLayer.Description },
            ProviderKey = _providerKeyPtr,
            Weight = subLayer.Weight,
        };
        uint status = FwpmSubLayerAdd0(_handle, in native, IntPtr.Zero);
        if (status != 0) throw new WfpInteropException("FwpmSubLayerAdd0", status);
    }

    public void AddCallout(WfpCalloutSpec callout)
    {
        var native = new FwpmCallout0
        {
            CalloutKey = callout.Key,
            DisplayData = new FwpmDisplayData0 { Name = callout.Name, Description = callout.Name },
            ProviderKey = _providerKeyPtr,
            ApplicableLayer = LayerGuid(callout.Layer),
        };
        uint status = FwpmCalloutAdd0(_handle, in native, IntPtr.Zero, out _);
        if (status != 0) throw new WfpInteropException("FwpmCalloutAdd0", status);
    }

    public void AddFilter(WfpFilterSpec filter)
    {
        // The ALE_APP_ID condition is a native app-ID blob built from the image path by WFP, not a raw
        // string. Allocate it, reference it in the condition, add the filter (WFP copies the data), then
        // free both the condition memory and the blob — matching the arm acceptance criterion in ADR 0012.
        string appIdPath = AppIdPath(filter);
        uint appStatus = FwpmGetAppIdFromFileName0(appIdPath, out IntPtr appIdBlob);
        if (appStatus != 0) throw new WfpInteropException("FwpmGetAppIdFromFileName0", appStatus);

        IntPtr conditionPtr = IntPtr.Zero;
        try
        {
            var condition = new FwpmFilterCondition0
            {
                FieldKey = FwpmConditionAleAppId,
                MatchType = FwpMatchEqual,
                ConditionValue = new FwpValue0 { Type = FwpByteBlobType, Value = appIdBlob },
            };
            conditionPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FwpmFilterCondition0>());
            Marshal.StructureToPtr(condition, conditionPtr, fDeleteOld: false);

            var native = new FwpmFilter0
            {
                DisplayData = new FwpmDisplayData0 { Name = filter.Name, Description = filter.Name },
                ProviderKey = _providerKeyPtr,
                LayerKey = LayerGuid(filter.Layer),
                SubLayerKey = filter.SubLayerKey,
                Weight = new FwpValue0 { Type = FwpEmpty, Value = IntPtr.Zero }, // WFP auto-assigns weight
                NumFilterConditions = 1,
                FilterCondition = conditionPtr,
                Action = new FwpmAction0 { Type = FwpActionCalloutTerminating, CalloutKey = filter.CalloutKey },
                EffectiveWeight = new FwpValue0 { Type = FwpEmpty, Value = IntPtr.Zero },
            };

            uint status = FwpmFilterAdd0(_handle, in native, IntPtr.Zero, out _);
            if (status != 0) throw new WfpInteropException("FwpmFilterAdd0", status);
        }
        finally
        {
            if (conditionPtr != IntPtr.Zero) Marshal.FreeHGlobal(conditionPtr);
            if (appIdBlob != IntPtr.Zero) FwpmFreeMemory0(ref appIdBlob);
        }
    }

    public void Dispose()
    {
        // Reentrant and fail-open: closing a dynamic session handle removes every object it added. If the
        // close fails the handle (and native state) are kept so a retried teardown tries again, rather than
        // falsely claiming ordinary routing was restored (ADR 0012 StopFailed contract).
        if (_handle != IntPtr.Zero)
        {
            uint status = FwpmEngineClose0(_handle);
            if (status != 0) throw new WfpInteropException("FwpmEngineClose0", status);
            _handle = IntPtr.Zero;
        }

        if (_providerKeyPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_providerKeyPtr);
            _providerKeyPtr = IntPtr.Zero;
        }
    }

    private static Guid LayerGuid(WfpLayer layer) => layer switch
    {
        WfpLayer.AleConnectRedirectV4 => FwpmLayerAleConnectRedirectV4,
        WfpLayer.AleConnectRedirectV6 => FwpmLayerAleConnectRedirectV6,
        _ => throw new ArgumentOutOfRangeException(nameof(layer), layer, "Unknown WFP layer."),
    };

    private static string AppIdPath(WfpFilterSpec filter)
    {
        foreach (WfpFilterCondition condition in filter.Conditions)
        {
            if (condition.Field == WfpConditionField.AleAppId)
                return condition.Value;
        }
        throw new WfpInteropException("FwpmGetAppIdFromFileName0", 0x80320035); // FWP_E_INCOMPATIBLE_LAYER-ish guard
    }

    private static IntPtr AllocGuid(Guid value)
    {
        byte[] bytes = value.ToByteArray();
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }
}
