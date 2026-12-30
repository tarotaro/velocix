using System.Diagnostics;
using System.Reflection;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// The working set in the <c>status</c> payload must not include the cost of reading it (VELO-281).
/// Runs alone: it changes a process-wide size hint inside the .NET runtime, and restores it.
/// </summary>
[Collection(Collection)]
public class ServiceWorkingSetTests
{
    private const string Collection = "Service working set (process-wide state)";
    private const uint BufferBytes = 8u << 20;
    private const long LimitBytes = 512 * 1024;

    [CollectionDefinition(Collection, DisableParallelization = true)]
    public class NonParallelCollection;

    [Fact]
    public async Task Status_WorkingSet_DoesNotIncludeTheCostOfReadingIt()
    {
        if (!OperatingSystem.IsWindows()) return; // the inflated reading is specific to Windows

        await using var host = new MultiLANServiceHost(new MultiLANServiceOptions
        {
            PipeName = $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}",
        });

        // Process.WorkingSet64 fills a process-list buffer in this very process and counts it.
        // The buffer follows the number of processes and threads on the machine, so enlarge the
        // runtime's size hint to make the effect just as visible on a small CI runner.
        FieldInfo? field = typeof(Process).Assembly
            .GetType("System.Diagnostics.NtProcessInfoHelper")?
            .GetField("MostRecentSize", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? sizeHint = field?.FieldType == typeof(uint) ? field : null;
        object? original = sizeHint?.GetValue(null);
        try
        {
            // Control: the reading this test guards against must be visible here and now,
            // otherwise a pass would prove nothing.
            long control = MedianExcess(sizeHint, () =>
            {
                using Process process = Process.GetCurrentProcess();
                return process.WorkingSet64;
            });
            Assert.True(control > LimitBytes,
                $"Precondition not met: Process.WorkingSet64 exceeds the Win32 reading by only {control} bytes, " +
                $"so this test cannot detect the regression (runtime size hint {(sizeHint is null ? "not found" : "set")}, " +
                $".NET {Environment.Version}).");

            long reported = MedianExcess(sizeHint, () => host.BuildStatus().Process!.WorkingSetBytes);
            Assert.True(reported <= LimitBytes,
                $"The reported working set exceeds the Win32 reading by {reported} bytes (control: {control}).");
        }
        finally
        {
            sizeHint?.SetValue(null, original);
        }
    }

    /// <summary>Median of (reading - larger of the Win32 readings around it), in bytes.</summary>
    private static long MedianExcess(FieldInfo? sizeHint, Func<long> read)
    {
        var excess = new long[15];
        for (int i = 0; i < excess.Length; i++)
        {
            sizeHint?.SetValue(null, BufferBytes);
            long before = Environment.WorkingSet;
            long value = read();
            excess[i] = value - Math.Max(before, Environment.WorkingSet);
        }
        Array.Sort(excess);
        return excess[excess.Length / 2];
    }
}
