using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Service.Ipc;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Pure dispatch/validation tests for the IPC request processor: the read-only method
/// surface, the strict protocol gate and the error-hygiene rules (generic messages to the
/// client, no internals or payloads leak).
/// </summary>
public class IpcRequestProcessorTests
{
    private static readonly IpcStatusResult SampleStatus = new()
    {
        State = IpcServiceState.Running,
        Version = "1.0.0.0",
        UptimeSeconds = 3,
        AccelerationActive = false,
        CandidateNicCount = 2,
    };

    private static IpcRequestProcessor CreateProcessor(
        Func<IpcStatusResult>? status = null,
        Func<IpcNicListResult>? nics = null,
        Func<EngineStatistics>? statistics = null)
        => new(
            status ?? (() => SampleStatus),
            nics ?? (() => new IpcNicListResult { Nics = Array.Empty<IpcNicInfo>() }),
            statistics ?? (() => new EngineStatistics
            {
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                Strategy = "LeastConnections",
                PerNic = Array.Empty<NicStatistics>(),
                Failures = Array.Empty<ConnectionFailureInfo>(),
            }),
            NullLogger.Instance);

    private static IpcRequest Request(string? method = IpcMethods.Status, int protocol = IpcProtocol.Version, int id = 1)
        => new() { Id = id, Method = method, Protocol = protocol };

    [Theory]
    [InlineData(IpcMethods.Status)]
    [InlineData(IpcMethods.Nics)]
    [InlineData(IpcMethods.Statistics)]
    public void KnownMethods_DispatchSuccess(string method)
    {
        IpcResponse response = CreateProcessor().Process(Request(method));

        Assert.True(response.Ok);
        Assert.Null(response.Error);
        Assert.NotNull(response.Result);
        Assert.Equal(IpcProtocol.Version, response.Protocol);
    }

    [Fact]
    public void StatusResult_SerializedPayloadRoundTrips()
    {
        IpcResponse response = CreateProcessor().Process(Request(IpcMethods.Status));

        IpcStatusResult? status = response.Result!.Value.Deserialize<IpcStatusResult>(IpcJson.Options);
        Assert.Equal(IpcServiceState.Running, status!.State);
        Assert.Equal(2, status.CandidateNicCount);
        Assert.False(status.AccelerationActive); // Phase 4 honesty: never claims active steering
    }

    [Fact]
    public void NullRequest_IsInvalidRequest()
    {
        IpcResponse response = CreateProcessor().Process(null);

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.InvalidRequest, response.Error!.Code);
    }

    [Fact]
    public void MissingOrEmptyMethod_IsInvalidRequest()
    {
        Assert.Equal(IpcErrorCode.InvalidRequest,
            CreateProcessor().Process(Request(method: null)).Error!.Code);
        Assert.Equal(IpcErrorCode.InvalidRequest,
            CreateProcessor().Process(Request(method: "")).Error!.Code);
    }

    [Theory]
    [InlineData("Status")]  // case-sensitive
    [InlineData("shutdown")]
    [InlineData("restart")]
    public void UnknownMethod_IsRejected(string method)
    {
        IpcResponse response = CreateProcessor().Process(Request(method));

        Assert.Equal(IpcErrorCode.UnknownMethod, response.Error!.Code);
    }

    [Fact]
    public void ProtocolMismatch_IsRejectedWithBothVersions()
    {
        IpcResponse response = CreateProcessor().Process(Request(protocol: 99));

        Assert.Equal(IpcErrorCode.ProtocolMismatch, response.Error!.Code);
        Assert.Contains("99", response.Error.Message);
        Assert.Contains("1", response.Error.Message);
    }

    [Fact]
    public void ProviderException_IsGenericInternalError_NoLeak()
    {
        const string secret = "SENSITIVE-INTERNAL-Detail-42";
        IpcRequestProcessor processor = CreateProcessor(
            status: () => throw new InvalidOperationException(secret));

        IpcResponse response = processor.Process(Request(IpcMethods.Status));

        Assert.Equal(IpcErrorCode.InternalError, response.Error!.Code);
        Assert.DoesNotContain(secret, response.Error.Message);
        Assert.Contains("Internal service error", response.Error.Message);
    }

    [Fact]
    public void ErrorResponses_CarryServerProtocolVersion()
    {
        IpcResponse response = CreateProcessor().Process(Request(protocol: 0));
        Assert.Equal(IpcProtocol.Version, response.Protocol);
    }
}