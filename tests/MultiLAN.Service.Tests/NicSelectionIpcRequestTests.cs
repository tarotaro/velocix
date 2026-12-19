using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Service.Ipc;
using MultiLAN.Service.Nics;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-56 write-path validation in the IPC request processor: consent gate, parameter
/// bounds, malformed parameters, rejection mapping and backward compatibility
/// (no selection control → UnknownMethod) — the same contract shape as VELO-31's
/// proxy.start.
/// </summary>
public class NicSelectionIpcRequestTests
{
    private sealed class FakeSelection : INicSelectionControl
    {
        public List<IpcNicSelectParams> Calls { get; } = new();
        public IpcNicSelection? RejectWith { get; set; }

        public IpcNicSelection GetSelection() => new() { Mode = IpcNicSelectionMode.Auto };

        public Task<IpcNicSelection> SelectAsync(IpcNicSelectParams parameters, CancellationToken cancellationToken = default)
        {
            Calls.Add(parameters);
            if (RejectWith is not null) throw new NicSelectionRejectedException("Not a current candidate NIC: fake.");
            return Task.FromResult(new IpcNicSelection
            {
                Mode = parameters.NicNames is { Count: > 0 } ? IpcNicSelectionMode.Explicit : IpcNicSelectionMode.Auto,
                Names = parameters.NicNames ?? (IReadOnlyList<string>)Array.Empty<string>(),
                ActiveNames = parameters.NicNames ?? (IReadOnlyList<string>)Array.Empty<string>(),
            });
        }
    }

    private static IpcRequestProcessor Processor(INicSelectionControl? selection) => new(
        () => new IpcStatusResult
        {
            State = IpcServiceState.Running, Version = "1", UptimeSeconds = 0, AccelerationActive = false, CandidateNicCount = 0,
        },
        () => new IpcNicListResult { Nics = Array.Empty<IpcNicInfo>() },
        () => new EngineStatistics
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Strategy = "LeastConnections",
            PerNic = Array.Empty<NicStatistics>(),
            Failures = Array.Empty<ConnectionFailureInfo>(),
        },
        NullLogger.Instance,
        proxy: null,
        nicSelection: selection);

    private static IpcRequest Request(object? parameters = null, int id = 9) => new()
    {
        Id = id,
        Method = IpcMethods.NicsSelect,
        Protocol = IpcProtocol.Version,
        Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, IpcJson.Options),
    };

    [Fact]
    public async Task WithoutSelectionControl_NicsSelect_IsUnknownMethod()
    {
        IpcResponse response = await Processor(null).ProcessAsync(Request(new IpcNicSelectParams { UserConsent = true }));

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.UnknownMethod, response.Error!.Code);
    }

    [Fact]
    public async Task WithoutConsent_IsRejected_AndNothingChanges()
    {
        var control = new FakeSelection();
        IpcResponse response = await Processor(control).ProcessAsync(Request(new IpcNicSelectParams { NicNames = new[] { "ether-a" } }));

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.ConsentRequired, response.Error!.Code);
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task MissingParams_DefaultsToAutomatic_StillNeedsConsent()
    {
        var control = new FakeSelection();
        IpcResponse response = await Processor(control).ProcessAsync(Request(new IpcNicSelectParams { UserConsent = true }));

        Assert.True(response.Ok);
        IpcNicSelection selection = response.Result!.Value.Deserialize<IpcNicSelection>(IpcJson.Options)!;
        Assert.Equal(IpcNicSelectionMode.Auto, selection.Mode);
        Assert.Single(control.Calls);
        Assert.Null(control.Calls[0].NicNames);
    }

    [Fact]
    public async Task ExplicitSelection_RoundTripsThroughTheResponse()
    {
        var control = new FakeSelection();
        IpcResponse response = await Processor(control).ProcessAsync(
            Request(new IpcNicSelectParams { NicNames = new[] { "ether-a", "ether-b" }, UserConsent = true }));

        Assert.True(response.Ok);
        IpcNicSelection selection = response.Result!.Value.Deserialize<IpcNicSelection>(IpcJson.Options)!;
        Assert.Equal(IpcNicSelectionMode.Explicit, selection.Mode);
        Assert.Equal(new[] { "ether-a", "ether-b" }, selection.Names);
        Assert.Equal(new[] { "ether-a", "ether-b" }, control.Calls[0].NicNames);
    }

    [Fact]
    public async Task MalformedParams_IsInvalidParams()
    {
        var control = new FakeSelection();
        // An object whose fields cannot deserialize into IpcNicSelectParams.
        var request = new IpcRequest
        {
            Id = 3,
            Method = IpcMethods.NicsSelect,
            Protocol = IpcProtocol.Version,
            Params = JsonDocument.Parse("""{"nicNames": 5, "userConsent": true}""").RootElement.Clone(),
        };

        IpcResponse response = await Processor(control).ProcessAsync(request);

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.InvalidParams, response.Error!.Code);
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task NonObjectParams_FallsBackToDefaults_AndStillRequiresConsent()
    {
        // A scalar/null params body behaves like "no parameters given": automatic mode is the
        // default, but the consent gate still applies (consent is never assumed).
        var control = new FakeSelection();
        var request = new IpcRequest
        {
            Id = 4,
            Method = IpcMethods.NicsSelect,
            Protocol = IpcProtocol.Version,
            Params = JsonSerializer.SerializeToElement("nope", IpcJson.Options),
        };

        IpcResponse response = await Processor(control).ProcessAsync(request);

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.ConsentRequired, response.Error!.Code);
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task TooManyNames_IsInvalidParams()
    {
        var control = new FakeSelection();
        var names = Enumerable.Range(0, IpcRequestProcessor.MaxSelectedNics + 1).Select(i => $"nic-{i}").ToArray();

        IpcResponse response = await Processor(control).ProcessAsync(
            Request(new IpcNicSelectParams { NicNames = names, UserConsent = true }));

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.InvalidParams, response.Error!.Code);
        Assert.Empty(control.Calls);
    }

    [Fact]
    public async Task NonCandidateNames_MapToInvalidParams()
    {
        var control = new FakeSelection { RejectWith = new IpcNicSelection { Mode = IpcNicSelectionMode.Auto } };

        IpcResponse response = await Processor(control).ProcessAsync(
            Request(new IpcNicSelectParams { NicNames = new[] { "Tailscale" }, UserConsent = true }));

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.InvalidParams, response.Error!.Code);
        Assert.Contains("candidate", response.Error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownMethodMessage_ListsNicsSelect_WhenSupported()
    {
        IpcResponse response = await Processor(new FakeSelection()).ProcessAsync(
            new IpcRequest { Id = 1, Method = "nope", Protocol = IpcProtocol.Version });

        Assert.Equal(IpcErrorCode.UnknownMethod, response.Error!.Code);
        Assert.Contains("nics.select", response.Error!.Message, StringComparison.Ordinal);
    }
}
