namespace MultiLAN.Core.Wfp;

/// <summary>Versioned, fail-open contract between a future signed callout and the service.</summary>
public static class WfpDriverContract
{
    public const int Version = 1;
    public const int MaxPathLength = 512;
}

public sealed record WfpDriverHello
{
    public int ContractVersion { get; init; } = WfpDriverContract.Version;
    public required string DriverBuildId { get; init; }
}

public sealed record WfpRedirectRequest
{
    public int ContractVersion { get; init; } = WfpDriverContract.Version;
    public required Guid FlowId { get; init; }
    public required string OriginalAddress { get; init; }
    public required int OriginalPort { get; init; }
    public required string RedirectAddress { get; init; }
    public required int RedirectPort { get; init; }
}

public sealed record WfpRedirectResponse
{
    public int ContractVersion { get; init; } = WfpDriverContract.Version;
    public required Guid FlowId { get; init; }
    public bool Accepted { get; init; }
    public bool FailOpen { get; init; } = true;
    public string? ErrorCode { get; init; }
}
