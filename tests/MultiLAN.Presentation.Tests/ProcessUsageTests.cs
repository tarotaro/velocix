using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>CPU and memory of the service process: measured, or explicitly not (VELO-103).</summary>
public sealed class ProcessUsageTests
{
    private static ServiceSnapshot At(double clock, double cpu, int pid = 1, int processors = 4, long memory = 50 << 20) => new()
    {
        Availability = ServiceAvailability.Connected,
        Statistics = MockServiceConnection.SampleStatistics(),
        ProcessUsage = new IpcProcessUsage
        {
            ProcessId = pid, CpuTimeMilliseconds = cpu, ClockMilliseconds = clock, ProcessorCount = processors, WorkingSetBytes = memory,
        },
    };

    private static double? Cpu(params ServiceSnapshot[] snapshots)
    {
        var sampler = new ProcessUsageSampler();
        foreach (ServiceSnapshot s in snapshots) sampler.Add(s);
        return sampler.CpuPercent;
    }

    [Fact]
    public void Cpu_IsTheShareOfAllProcessorsBetweenTwoReadings()
        => Assert.Equal(12.5, Cpu(At(1000, 9000), At(3000, 10000)));

    [Fact]
    public void Cpu_Idle_IsAMeasuredZero() => Assert.Equal(0, Cpu(At(1000, 9000), At(2000, 9000)));

    [Fact]
    public void Cpu_NeverExceedsOneHundred() => Assert.Equal(100, Cpu(At(0, 0), At(1000, 4010)));

    [Fact]
    public void Cpu_FirstReading_IsNotMeasured() => Assert.Null(Cpu(At(1000, 9000)));

    [Fact]
    public void Cpu_AcrossARestart_IsNotMeasured_EvenWithLargerCounters_ThenRecovers()
    {
        Assert.Null(Cpu(At(1000, 100), At(2000, 5000, pid: 2)));
        Assert.Equal(25, Cpu(At(1000, 100), At(2000, 5000, pid: 2), At(3000, 6000, pid: 2)));
    }

    [Fact]
    public void Cpu_CounterOrClockDecrease_IsNotMeasured()
    {
        Assert.Null(Cpu(At(1000, 100), At(2000, 50)));
        Assert.Null(Cpu(At(1000, 100), At(500, 200)));
    }

    [Theory]
    [InlineData(1000, -1, 4)]
    [InlineData(1000, double.NaN, 4)]
    [InlineData(double.PositiveInfinity, 1, 4)]
    [InlineData(1000, 1, 0)]
    public void Cpu_ImplausibleReading_IsNotMeasured(double clock, double cpu, int processors)
        => Assert.Null(Cpu(At(0, 0), At(clock, cpu, processors: processors)));

    [Fact]
    public void RefreshRacingThePoll_KeepsTheValue_AndTheNextReadingCoversTheWholeSpan()
    {
        Assert.Equal(25, Cpu(At(0, 0), At(1000, 1000), At(1010, 1040)));
        Assert.Equal(50, Cpu(At(0, 0), At(1000, 1000), At(1010, 1040), At(2000, 3000)));
    }

    [Fact]
    public void Dashboard_DistinguishesNotMeasured_NotConnected_AndMeasured()
    {
        var service = new MockServiceConnection(ServiceSnapshot.Unavailable());
        var loc = new LocalizationManager(AppLanguage.English);
        using var vm = new DashboardViewModel(new MockNicInventory(), service, loc);
        Assert.Equal(loc.Get("Stats.Unavailable"), vm.CpuUsageText);
        Assert.Equal(loc.Get("Stats.Unavailable"), vm.MemoryUsageText);

        service.Push(new ServiceSnapshot { Availability = ServiceAvailability.Connected, Statistics = MockServiceConnection.SampleStatistics() });
        Assert.Equal("Not measured", vm.CpuUsageText); // an older service
        Assert.Equal("Not measured", vm.MemoryUsageText);

        service.Push(At(0, 0));
        Assert.Equal("Not measured", vm.CpuUsageText);
        Assert.Equal("50.00 MB", vm.MemoryUsageText);

        service.Push(At(1000, 120));
        Assert.Equal("3.0 %", vm.CpuUsageText);

        service.Push(ServiceSnapshot.Unavailable());
        Assert.Equal(loc.Get("Stats.Unavailable"), vm.CpuUsageText); // no stale value
        Assert.Equal(loc.Get("Stats.Unavailable"), vm.MemoryUsageText);

        service.Push(At(9000, 9000));
        Assert.Equal("Not measured", vm.CpuUsageText); // the outage is not averaged in
    }
}
