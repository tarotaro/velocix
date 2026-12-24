using System.IO.Pipes;

namespace MultiLAN.Service.Tests;

internal static class TestPipes
{
    /// <summary>
    /// ACL-free server pipe for in-process hosts. Asynchronous like the production pipe: on
    /// Windows every idle host with a synchronous pipe blocks a thread-pool thread of the test
    /// process, which starves the clients of tests running in parallel (VELO-105).
    /// </summary>
    public static NamedPipeServerStream CreateServer(string pipeName)
        => new(pipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
}
