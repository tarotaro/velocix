using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Service.Ipc;
using MultiLAN.Service.Proxy;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-31 write-path validation in the IPC request processor: consent gate, port range,
/// malformed parameters, error mapping and backward compatibility (no proxy → UnknownMethod).
/// </summary>
public class ProxyIpcRequestTests
{
    private sealed class FakeProxy : IProxyControl
    {
        public List<int> Starts { get; } = new();
        public int Stops { get; private set; }
        public Exception? ThrowOnStart { get; set; }

        public IpcProxyStatusResult GetStatus() => new() { State = IpcProxyState.Disabled };

        public Task<IpcProxyStatusResult> StartAsync(int port, CancellationToken cancellationToken = default)
        {
            if (ThrowOnStart is { } ex) throw ex;
            Starts.Add(port);
            return Task.FromResult(new IpcProxyStatusResult
            {
                State = IpcProxyState.Running, Enabled = true, Port = port, ListenEndPoint = $"127.0.0.1:{port}",
            });
        }

        public Task<IpcProxyStatusResult> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            return Task.FromResult(new IpcProxyStatusResult { State = IpcProxyState.Disabled });
        }
    }

    private static IpcRequestProcessor Processor(IProxyControl? proxy) => new(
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
        proxy);

    private static IpcRequest Request(string method, object? parameters = null) => new()
    {
        Id = 9,
        Method = method,
        Protocol = IpcProtocol.Version,
        Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, IpcJson.Options),
    };

    [Theory]
    [InlineData(IpcMethods.ProxyStatus)]
    [InlineData(IpcMethods.ProxyStart)]
    [InlineData(IpcMethods.ProxyStop)]
    public async Task WithoutProxyControl_ProxyMethodsAreUnknown(string method)
    {
        IpcResponse response = await Processor(null).ProcessAsync(Request(method, new { userConsent = true }));

        Assert.Equal(IpcErrorCode.UnknownMethod, response.Error!.Code);
    }

    [Fact]
    public async Task Start_WithoutConsent_IsRejected_AndChangesNothing()
    {
        var proxy = new FakeProxy();

        IpcResponse noParams = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart));
        IpcResponse declined = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { port = 18080, userConsent = false }));

        Assert.Equal(IpcErrorCode.ConsentRequired, noParams.Error!.Code);
        Assert.Equal(IpcErrorCode.ConsentRequired, declined.Error!.Code);
        Assert.Empty(proxy.Starts);
    }

    [Fact]
    public async Task Start_WithConsent_DefaultsToPort18080()
    {
        var proxy = new FakeProxy();

        IpcResponse response = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { userConsent = true }));

        Assert.True(response.Ok);
        Assert.Equal(18080, Assert.Single(proxy.Starts));
        IpcProxyStatusResult status = response.Result!.Value.Deserialize<IpcProxyStatusResult>(IpcJson.Options)!;
        Assert.Equal(IpcProxyState.Running, status.State);
        Assert.False(status.SystemProxyModified);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(1023)]
    [InlineData(65536)]
    [InlineData(-1)]
    public async Task Start_OutOfRangePort_IsInvalidParams(int port)
    {
        var proxy = new FakeProxy();

        IpcResponse response = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { port, userConsent = true }));

        Assert.Equal(IpcErrorCode.InvalidParams, response.Error!.Code);
        Assert.Empty(proxy.Starts);
    }

    [Fact]
    public async Task Start_MalformedParams_IsInvalidParams()
    {
        var proxy = new FakeProxy();

        IpcResponse response = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { port = "abc", userConsent = true }));

        Assert.Equal(IpcErrorCode.InvalidParams, response.Error!.Code);
        Assert.Empty(proxy.Starts);
    }

    [Fact]
    public async Task Start_ListenFailure_IsOperationFailedWithReason()
    {
        var proxy = new FakeProxy { ThrowOnStart = new ProxyControlException("cannot listen on loopback port 18080: in use") };

        IpcResponse response = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { userConsent = true }));

        Assert.Equal(IpcErrorCode.OperationFailed, response.Error!.Code);
        Assert.Contains("in use", response.Error.Message);
    }

    [Fact]
    public async Task Start_UnexpectedFailure_IsGenericInternalError()
    {
        var proxy = new FakeProxy { ThrowOnStart = new InvalidOperationException("secret internal detail") };

        IpcResponse response = await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStart, new { userConsent = true }));

        Assert.Equal(IpcErrorCode.InternalError, response.Error!.Code);
        Assert.DoesNotContain("secret", response.Error.Message);
    }

    [Fact]
    public async Task StopAndStatus_Dispatch()
    {
        var proxy = new FakeProxy();

        Assert.True((await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStop))).Ok);
        Assert.True((await Processor(proxy).ProcessAsync(Request(IpcMethods.ProxyStatus))).Ok);
        Assert.Equal(1, proxy.Stops);
    }
}
