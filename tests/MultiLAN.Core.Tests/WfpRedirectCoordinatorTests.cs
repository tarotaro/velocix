using MultiLAN.Core.Wfp;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class WfpRedirectCoordinatorTests
{
    private static readonly WfpRedirectOptions Options = new()
    {
        RedirectAddress = "127.0.0.1",
        RedirectPort = 18080,
        TargetProcessPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Apps\Browser.exe" },
    };

    private static WfpFlow Flow() => new()
    {
        AddressFamily = WfpAddressFamily.IPv4,
        Protocol = WfpTransportProtocol.Tcp,
        LocalAddress = "192.0.2.10",
        LocalPort = 50000,
        RemoteAddress = "203.0.113.8",
        RemotePort = 443,
        ProcessId = 42,
        ProcessPath = @"C:\Apps\Browser.exe",
    };

    private static WfpRedirectCoordinator NewCoordinator(out WfpFlowRedirectTable table)
    {
        table = new WfpFlowRedirectTable();
        return new WfpRedirectCoordinator(new WfpRedirectPolicy(Options), table);
    }

    [Fact]
    public void TargetFlowIsRedirectedRetainedAndResolvable()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);

        WfpFlowHandling handling = coordinator.Handle(Flow());

        Assert.True(handling.IsRedirect);
        Assert.NotNull(handling.RetainedKey);
        Assert.NotNull(handling.DriverRequest);
        Assert.Equal("203.0.113.8", handling.DriverRequest!.OriginalAddress);
        Assert.Equal(443, handling.DriverRequest.OriginalPort);
        Assert.Equal("127.0.0.1", handling.DriverRequest.RedirectAddress);
        Assert.Equal(18080, handling.DriverRequest.RedirectPort);
        Assert.Equal(WfpDriverContract.Version, handling.DriverRequest.ContractVersion);

        // The proxy recovers the original destination the application asked for.
        WfpOriginalDestination? original = coordinator.ResolveOriginalDestination(handling.RetainedKey!.Value);
        Assert.NotNull(original);
        Assert.Equal("203.0.113.8", original!.Address);
        Assert.Equal(443, original.Port);
    }

    [Fact]
    public void BypassedFlowRetainsNothing()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out WfpFlowRedirectTable table);

        WfpFlowHandling handling = coordinator.Handle(Flow() with { ProcessPath = @"C:\Apps\Other.exe" });

        Assert.False(handling.IsRedirect);
        Assert.Equal(WfpBypassReason.NonTargetProcess, handling.Decision.BypassReason);
        Assert.Null(handling.RetainedKey);
        Assert.Null(handling.DriverRequest);
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void AcceptedRedirectResponseKeepsTheRedirect()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        WfpFlowHandling handling = coordinator.Handle(Flow());

        var response = new WfpRedirectResponse { FlowId = handling.DriverRequest!.FlowId, Accepted = true, FailOpen = false };
        Assert.True(coordinator.ApplyDriverResponse(handling.RetainedKey!.Value, response));

        Assert.NotNull(coordinator.ResolveOriginalDestination(handling.RetainedKey!.Value));
    }

    [Theory]
    [InlineData(false, true)]   // default fail-open response
    [InlineData(false, false)]  // explicitly rejected
    [InlineData(true, true)]    // accepted but still fail-open
    public void FailOpenOrRejectedResponseDropsTheRedirect(bool accepted, bool failOpen)
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        WfpFlowHandling handling = coordinator.Handle(Flow());

        var response = new WfpRedirectResponse { FlowId = handling.DriverRequest!.FlowId, Accepted = accepted, FailOpen = failOpen };
        Assert.False(coordinator.ApplyDriverResponse(handling.RetainedKey!.Value, response));

        // Dropped → proxy sees no redirect → ordinary Windows routing.
        Assert.Null(coordinator.ResolveOriginalDestination(handling.RetainedKey!.Value));
    }

    [Fact]
    public void ContractVersionMismatchDropsTheRedirect()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        WfpFlowHandling handling = coordinator.Handle(Flow());

        var response = new WfpRedirectResponse
        {
            ContractVersion = WfpDriverContract.Version + 1,
            FlowId = handling.DriverRequest!.FlowId,
            Accepted = true,
            FailOpen = false,
        };

        Assert.False(coordinator.ApplyDriverResponse(handling.RetainedKey!.Value, response));
        Assert.Null(coordinator.ResolveOriginalDestination(handling.RetainedKey!.Value));
    }

    [Fact]
    public void MismatchedFlowIdIsIgnoredAndDoesNotCancelTheRedirect()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        WfpFlowHandling handling = coordinator.Handle(Flow());

        // A response carrying a different flow id (stale / for another flow) must not be honoured…
        var wrong = new WfpRedirectResponse { FlowId = Guid.NewGuid(), Accepted = true, FailOpen = false };
        Assert.False(coordinator.ApplyDriverResponse(handling.RetainedKey!.Value, wrong));

        // …and must not drop this flow's live record: the correct response still works afterwards.
        var correct = new WfpRedirectResponse { FlowId = handling.DriverRequest!.FlowId, Accepted = true, FailOpen = false };
        Assert.True(coordinator.ApplyDriverResponse(handling.RetainedKey!.Value, correct));
        Assert.NotNull(coordinator.ResolveOriginalDestination(handling.RetainedKey!.Value));
    }

    [Fact]
    public void ResponseForUnknownFlowIsNotHonoured()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);

        WfpFlowKey unknown = WfpFlowKey.From(Flow());
        var response = new WfpRedirectResponse { FlowId = Guid.NewGuid(), Accepted = true, FailOpen = false };

        Assert.False(coordinator.ApplyDriverResponse(unknown, response));
    }

    [Fact]
    public void EachRedirectIssuesADistinctFlowId()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        WfpFlowHandling a = coordinator.Handle(Flow());
        WfpFlowHandling b = coordinator.Handle(Flow() with { LocalPort = 50001 });

        Assert.NotEqual(Guid.Empty, a.DriverRequest!.FlowId);
        Assert.NotEqual(a.DriverRequest!.FlowId, b.DriverRequest!.FlowId);
    }

    [Fact]
    public void IPv6FlowBypassesByDefaultAndRetainsNothing()
    {
        WfpRedirectCoordinator coordinator = NewCoordinator(out WfpFlowRedirectTable table);

        WfpFlowHandling handling = coordinator.Handle(Flow() with
        {
            AddressFamily = WfpAddressFamily.IPv6,
            RemoteAddress = "2001:db8::8",
        });

        Assert.False(handling.IsRedirect);
        Assert.Equal(WfpBypassReason.IPv6Disabled, handling.Decision.BypassReason);
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void NullArgumentsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new WfpRedirectCoordinator(null!, new WfpFlowRedirectTable()));
        Assert.Throws<ArgumentNullException>(() => new WfpRedirectCoordinator(new WfpRedirectPolicy(Options), null!));

        WfpRedirectCoordinator coordinator = NewCoordinator(out _);
        Assert.Throws<ArgumentNullException>(() => coordinator.Handle(null!));
        Assert.Throws<ArgumentNullException>(() => coordinator.ApplyDriverResponse(default, null!));
    }
}
