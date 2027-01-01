using System.Text;
using System.Text.Json;
using MultiLAN.Core.Ipc;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Framing and JSON contract tests for the Phase 4 IPC channel (VELO-7): frame codec
/// round-trips, size-limit enforcement BEFORE buffering, truncation/EOF handling and the
/// wire shape of the shared messages.
/// </summary>
public class IpcProtocolTests
{
    private static MemoryStream Stream(params byte[][] chunks)
    {
        var ms = new MemoryStream();
        foreach (byte[] c in chunks) ms.Write(c, 0, c.Length);
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public async Task Frame_RoundTrips_WithLittleEndianLengthPrefix()
    {
        byte[] body = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");

        var ms = new MemoryStream();
        await IpcFraming.WriteFrameAsync(ms, body);
        ms.Position = 0;

        // The first four bytes are the little-endian body length.
        byte[] header = new byte[4];
        int prefixBytes = await ms.ReadAsync(header);
        Assert.Equal(4, prefixBytes);
        Assert.Equal(body.Length, header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24));

        ms.Position = 0; // re-read the whole frame through the production codec
        byte[]? frame = await IpcFraming.ReadFrameAsync(ms, 1024);
        Assert.Equal(body, frame);
    }

    [Fact]
    public async Task Frame_MultipleFramesRoundTripInOrder()
    {
        var ms = new MemoryStream();
        await IpcFraming.WriteFrameAsync(ms, new byte[] { 1 });
        await IpcFraming.WriteFrameAsync(ms, new byte[] { 2, 2 });
        await IpcFraming.WriteFrameAsync(ms, new byte[] { 3, 3, 3 });
        ms.Position = 0;

        Assert.Equal(new byte[] { 1 }, await IpcFraming.ReadFrameAsync(ms, 1024));
        Assert.Equal(new byte[] { 2, 2 }, await IpcFraming.ReadFrameAsync(ms, 1024));
        Assert.Equal(new byte[] { 3, 3, 3 }, await IpcFraming.ReadFrameAsync(ms, 1024));
        Assert.Null(await IpcFraming.ReadFrameAsync(ms, 1024)); // clean EOF after the last frame
    }

    [Fact]
    public async Task Frame_OversizedPrefix_IsRejectedBeforeReadingBody()
    {
        // Declare a 10-byte body while the limit is 4 — rejection must happen on the
        // prefix alone (no body is buffered), which the tiny stream proves implicitly.
        using var ms = Stream(new byte[] { 10, 0, 0, 0 }, new byte[] { 1, 2, 3 });

        IpcProtocolException ex = await Assert.ThrowsAsync<IpcProtocolException>(
            async () => { await IpcFraming.ReadFrameAsync(ms, 4); });
        Assert.Equal(IpcErrorCode.PayloadTooLarge, ex.Code);
    }

    [Fact]
    public async Task Frame_TruncatedBody_IsInvalidRequest()
    {
        using var ms = Stream(new byte[] { 100, 0, 0, 0 }, new byte[] { 1, 2, 3 }); // declares 100, sends 3

        IpcProtocolException ex = await Assert.ThrowsAsync<IpcProtocolException>(
            async () => { await IpcFraming.ReadFrameAsync(ms, 1024); });
        Assert.Equal(IpcErrorCode.InvalidRequest, ex.Code);
    }

    [Fact]
    public async Task Frame_TruncatedPrefix_IsInvalidRequest()
    {
        using var ms = Stream(new byte[] { 5, 0 }); // only two prefix bytes, then EOF

        IpcProtocolException ex = await Assert.ThrowsAsync<IpcProtocolException>(
            async () => { await IpcFraming.ReadFrameAsync(ms, 1024); });
        Assert.Equal(IpcErrorCode.InvalidRequest, ex.Code);
    }

    [Fact]
    public async Task Frame_EmptyStream_ReturnsNullNotException()
    {
        using var ms = Stream();
        Assert.Null(await IpcFraming.ReadFrameAsync(ms, 1024));
        Assert.Null(await IpcFraming.ReadJsonFrameAsync<IpcRequest>(ms, 1024));
    }

    [Fact]
    public async Task Frame_NegativeLength_IsInvalidRequest()
    {
        using var ms = Stream(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, new byte[] { 1 });

        IpcProtocolException ex = await Assert.ThrowsAsync<IpcProtocolException>(
            async () => { await IpcFraming.ReadFrameAsync(ms, 1024); });
        Assert.Equal(IpcErrorCode.InvalidRequest, ex.Code);
    }

    [Fact]
    public async Task Frame_MalformedJson_IsInvalidRequest()
    {
        byte[] body = Encoding.UTF8.GetBytes("{not json");
        var ms = new MemoryStream();
        await IpcFraming.WriteFrameAsync(ms, body);
        ms.Position = 0;

        IpcProtocolException ex = await Assert.ThrowsAsync<IpcProtocolException>(
            async () => { await IpcFraming.ReadJsonFrameAsync<IpcRequest>(ms, 1024); });
        Assert.Equal(IpcErrorCode.InvalidRequest, ex.Code);
    }

    [Fact]
    public async Task JsonFrame_Request_RoundTripsAndUsesCamelCaseWireNames()
    {
        IpcRequest request = new() { Id = 42, Method = "status", Protocol = IpcProtocol.Version };

        var ms = new MemoryStream();
        await IpcFraming.WriteJsonFrameAsync(ms, request);
        string json = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("\"id\":42", json);
        Assert.Contains("\"method\":\"status\"", json);

        ms.Position = 0;
        IpcRequest? read = await IpcFraming.ReadJsonFrameAsync<IpcRequest>(ms, 4096);
        Assert.NotNull(read);
        Assert.Equal(42, read!.Id);
        Assert.Equal("status", read.Method);
        Assert.Equal(IpcProtocol.Version, read.Protocol);
    }

    [Fact]
    public void JsonOptions_EnumValuesTravelAsStrings()
    {
        IpcResponse response = IpcResponse.Failure(7, IpcErrorCode.UnknownMethod, "nope");
        string json = JsonSerializer.Serialize(response, IpcJson.Options);

        Assert.Contains("\"ok\":false", json);
        Assert.Contains("\"code\":\"UnknownMethod\"", json);
        Assert.Contains("\"protocol\":1", json);
    }

    [Fact]
    public void Success_Factories_SerializeResultPayload()
    {
        IpcStatusResult status = new()
        {
            State = IpcServiceState.Running,
            Version = "1.0.0",
            UptimeSeconds = 12,
            AccelerationActive = false,
            CandidateNicCount = 2,
        };

        IpcResponse response = IpcResponse.Success(1, status);
        Assert.True(response.Ok);
        Assert.Equal(1, response.Protocol);

        string json = JsonSerializer.Serialize(response, IpcJson.Options);
        Assert.Contains("\"state\":\"Running\"", json);
        Assert.Contains("\"candidateNicCount\":2", json);

        // Deserialization of the nested result payload works (the GUI does exactly this).
        IpcResponse? back = JsonSerializer.Deserialize<IpcResponse>(json, IpcJson.Options);
        Assert.NotNull(back?.Result);
        IpcStatusResult? round = back!.Result!.Value.Deserialize<IpcStatusResult>(IpcJson.Options);
        Assert.Equal(IpcServiceState.Running, round!.State);
        Assert.Equal(2, round.CandidateNicCount);
    }

    [Fact]
    public void MethodGate_IsOrdinalAndExact()
    {
        Assert.True(IpcMethods.IsKnown("status"));
        Assert.True(IpcMethods.IsKnown("nics"));
        Assert.True(IpcMethods.IsKnown("statistics"));
        Assert.False(IpcMethods.IsKnown("Status")); // case-sensitive
        Assert.False(IpcMethods.IsKnown("restart"));
        Assert.False(IpcMethods.IsKnown(null));
    }

    [Fact]
    public void ProxyMethods_AreKnown_AndOnlyStartStopAreWrites()
    {
        // VELO-31: additive extension of protocol v1 (docs/adr/0011).
        Assert.True(IpcMethods.IsKnown("proxy.status"));
        Assert.True(IpcMethods.IsKnown("proxy.start"));
        Assert.True(IpcMethods.IsKnown("proxy.stop"));
        Assert.False(IpcMethods.IsKnown("Proxy.Start"));
        Assert.False(IpcMethods.IsWrite("proxy.status"));
        Assert.True(IpcMethods.IsWrite("proxy.start"));
        Assert.True(IpcMethods.IsWrite("proxy.stop"));
        Assert.False(IpcMethods.IsWrite("status"));
        Assert.Equal(1, IpcProtocol.Version); // no version bump: old clients are unaffected
    }

    [Fact]
    public void EngineStrategyMethods_AreKnown_AndOnlySetIsAWrite()
    {
        Assert.True(IpcMethods.IsKnown("engine.strategy"));
        Assert.True(IpcMethods.IsKnown("engine.strategy.set"));
        Assert.False(IpcMethods.IsWrite("engine.strategy"));
        Assert.True(IpcMethods.IsWrite("engine.strategy.set"));
    }

    [Fact]
    public void Request_Params_AreOptional_AndRoundTrip()
    {
        // A Phase 4 client frame (no params) still deserializes.
        IpcRequest legacy = JsonSerializer.Deserialize<IpcRequest>(
            "{\"id\":1,\"method\":\"status\",\"protocol\":1}", IpcJson.Options)!;
        Assert.Null(legacy.Params);

        var request = new IpcRequest
        {
            Id = 2,
            Method = IpcMethods.ProxyStart,
            Protocol = IpcProtocol.Version,
            Params = JsonSerializer.SerializeToElement(new IpcProxyStartParams { Port = 18080, UserConsent = true }, IpcJson.Options),
        };
        string json = JsonSerializer.Serialize(request, IpcJson.Options);
        Assert.Contains("\"userConsent\":true", json);
        IpcRequest round = JsonSerializer.Deserialize<IpcRequest>(json, IpcJson.Options)!;
        IpcProxyStartParams p = round.Params!.Value.Deserialize<IpcProxyStartParams>(IpcJson.Options)!;
        Assert.Equal(18080, p.Port);
        Assert.True(p.UserConsent);
    }

    [Fact]
    public void ProxyStatus_SerializesStateAsString()
    {
        string json = JsonSerializer.Serialize(new IpcProxyStatusResult
        {
            State = IpcProxyState.WaitingForNics,
            Enabled = true,
            Port = 18080,
        }, IpcJson.Options);

        Assert.Contains("\"state\":\"WaitingForNics\"", json);
        Assert.Contains("\"systemProxyModified\":false", json);
    }

    [Fact]
    public void NicInfo_HealthFields_SerializeAsAdditiveWireContract()
    {
        // VELO-15: per-NIC health travels in the existing nics payload as additive,
        // string-enum fields — no protocol version bump, old clients ignore unknown
        // fields, and the reason text is diagnostics only (no secrets by contract).
        IpcNicListResult result = new()
        {
            Nics = new[]
            {
                new IpcNicInfo
                {
                    Name = "ether-a",
                    Description = "Intel 2.5G Ethernet",
                    IsCandidate = true,
                    HealthState = MultiLAN.Core.Health.NicHealthState.Revalidating,
                    HealthReason = "cooldown elapsed; rejoin requires a successful probe",
                },
                new IpcNicInfo
                {
                    Name = "Tailscale",
                    Description = "Tailscale Tunnel",
                    IsCandidate = false,
                    ExclusionReason = "virtual/VPN adapter",
                },
            },
        };

        string json = JsonSerializer.Serialize(result, IpcJson.Options);
        Assert.Contains("\"healthState\":\"Revalidating\"", json);
        Assert.Contains("\"healthReason\":\"cooldown elapsed; rejoin requires a successful probe\"", json);

        // Untracked adapter (excluded/virtual): explicit null = "no health information".
        string untrackedSection = json[json.IndexOf("\"Tailscale\"", StringComparison.Ordinal)..];
        Assert.Contains("\"healthState\":null", untrackedSection);

        // Round-trip: a new client reads the state; a NIC without health deserializes to null.
        IpcNicListResult? back = JsonSerializer.Deserialize<IpcNicListResult>(json, IpcJson.Options);
        Assert.NotNull(back);
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Revalidating, back!.Nics[0].HealthState);
        Assert.Equal("cooldown elapsed; rejoin requires a successful probe", back.Nics[0].HealthReason);
        Assert.Null(back.Nics[1].HealthState);
        Assert.Equal(string.Empty, back.Nics[1].HealthReason);
    }

    [Fact]
    public void NicInfo_HealthFields_OldServerPayloads_StillDeserialize()
    {
        // Backward compatibility: a payload from a pre-VELO-15 service (no health fields)
        // deserializes cleanly — HealthState null means "no health information".
        const string oldPayload = """
            {"nics":[{"name":"ether-a","description":"Intel 2.5G Ethernet","isCandidate":true,
            "exclusionReason":"","isVirtual":false,"linkSpeedBitsPerSecond":2500000000,
            "address":"192.168.1.10","interfaceIndex":5}]}
            """;

        IpcNicListResult? result = JsonSerializer.Deserialize<IpcNicListResult>(oldPayload, IpcJson.Options);

        Assert.NotNull(result);
        IpcNicInfo nic = Assert.Single(result!.Nics);
        Assert.Equal("ether-a", nic.Name);
        Assert.Null(nic.HealthState);
        Assert.Equal(string.Empty, nic.HealthReason);
    }
}