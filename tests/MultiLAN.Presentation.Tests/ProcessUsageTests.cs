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
    public void Cpu_FromANegativeClock_IsNotMeasured()
        => Assert.Null(Cpu(At(-1000, 0, processors: 1), At(0, 500, processors: 1)));

    [Theory]
    [InlineData(-1000, 1)]
    [InlineData(-0.5, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(2000, 0)]
    [InlineData(2000, -1)]
    public void Cpu_InvalidClockOrProcessId_DropsTheBaseline_UntilTwoValidReadings(double clock, int pid)
    {
        var sampler = new ProcessUsageSampler();
        sampler.Add(At(0, 0));
        sampler.Add(At(1000, 1000));
        Assert.Equal(25, sampler.CpuPercent);

        sampler.Add(At(clock, 2000, pid));
        Assert.Null(sampler.CpuPercent);
        Assert.Equal(50 << 20, sampler.WorkingSetBytes); // memory needs no baseline

        sampler.Add(At(3000, 3000));
        Assert.Null(sampler.CpuPercent);

        sampler.Add(At(4000, 5000));
        Assert.Equal(50, sampler.CpuPercent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Cpu_SameInvalidProcessIdTwice_IsNotMeasured(int pid)
        => Assert.Null(Cpu(At(1000, 0, pid), At(2000, 500, pid)));

    [Theory]
    [InlineData(4, 8, 2000)]
    [InlineData(8, 4, 2000)]
    [InlineData(4, 8, 1010)] // even within the short-refresh window
    public void Cpu_ProcessorCountChange_StartsANewBaseline(int before, int after, double changedAt)
    {
        ServiceSnapshot[] changed =
        [
            At(0, 0, processors: before), At(1000, 1000, processors: before), At(changedAt, 2000, processors: after),
        ];
        Assert.Null(Cpu(changed));
        Assert.Equal(100.0 / after, Cpu([.. changed, At(changedAt + 1000, 3000, processors: after)]));
    }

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
