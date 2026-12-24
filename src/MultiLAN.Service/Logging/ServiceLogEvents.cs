using Microsoft.Extensions.Logging;

namespace MultiLAN.Service.Logging;

/// <summary>Event ids that log providers use to tell service log lines apart.</summary>
internal static class ServiceLogEvents
{
    /// <summary>
    /// A successful read-only IPC request. The GUI polls these continuously, so the bounded
    /// file log leaves them out: otherwise polling alone would rotate the evidence away.
    /// </summary>
    public static readonly EventId ReadRequestCompleted = new(1001, nameof(ReadRequestCompleted));
}
