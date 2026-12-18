using MultiLAN.Core.Wfp;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class WfpRedirectSessionTests
{
    private static readonly WfpEngineStartContext Context = new()
    {
        RedirectOptions = new WfpRedirectOptions
        {
            RedirectAddress = "127.0.0.1",
            RedirectPort = 18080,
            TargetProcessPaths = new HashSet<string> { @"C:\Apps\Browser.exe" },
        },
    };

    private sealed class FakeEngine : IWfpRedirectEngine
    {
        private readonly Func<WfpEngineStartContext, WfpEngineStartResult> _onStart;
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public FakeEngine(Func<WfpEngineStartContext, WfpEngineStartResult>? onStart = null) =>
            _onStart = onStart ?? (_ => WfpEngineStartResult.Success());

        public WfpEngineStartResult Start(WfpEngineStartContext context)
        {
            StartCount++;
            return _onStart(context);
        }

        public void Stop() => StopCount++;
    }

    [Fact]
    public void StartsInStoppedFailOpenState()
    {
        using var session = new WfpRedirectSession(new FakeEngine());
        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.False(session.IsActive);
    }

    [Fact]
    public void SuccessfulStartBecomesActive()
    {
        var engine = new FakeEngine();
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult result = session.Start(Context);

        Assert.True(result.Armed);
        Assert.True(session.IsActive);
        Assert.Equal(1, engine.StartCount);
    }

    [Fact]
    public void StartIsIdempotentWhileActive()
    {
        var engine = new FakeEngine();
        using var session = new WfpRedirectSession(engine);

        session.Start(Context);
        session.Start(Context);

        Assert.True(session.IsActive);
        Assert.Equal(1, engine.StartCount); // the engine is armed only once
    }

    [Fact]
    public void FailedStartFaultsAndTearsDownForFailOpen()
    {
        var engine = new FakeEngine(_ => WfpEngineStartResult.Failure("cannot-arm"));
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult result = session.Start(Context);

        Assert.False(result.Armed);
        Assert.Equal("cannot-arm", result.FailureReason);
        Assert.Equal(WfpRedirectSessionState.Faulted, session.State);
        Assert.False(session.IsActive);
        Assert.Equal(1, engine.StopCount); // torn down so no partial filters remain (fail open)
    }

    [Fact]
    public void ThrowingEngineFaultsAndTearsDownWithoutPropagating()
    {
        var engine = new FakeEngine(_ => throw new InvalidOperationException("boom"));
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult result = session.Start(Context);

        Assert.False(result.Armed);
        Assert.Contains("engine-threw", result.FailureReason);
        Assert.Equal(WfpRedirectSessionState.Faulted, session.State);
        Assert.Equal(1, engine.StopCount);
    }

    [Fact]
    public void StopReturnsToStoppedAndRemovesFilters()
    {
        var engine = new FakeEngine();
        using var session = new WfpRedirectSession(engine);

        session.Start(Context);
        session.Stop();

        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.False(session.IsActive);
        Assert.Equal(1, engine.StopCount);
    }

    [Fact]
    public void StopIsSafeWhenNeverStartedAndRepeatable()
    {
        var engine = new FakeEngine();
        using var session = new WfpRedirectSession(engine);

        session.Stop();
        session.Stop();

        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.Equal(2, engine.StopCount);
    }

    [Fact]
    public void FaultedSessionCanBeRetried()
    {
        bool fail = true;
        // Arms only on the second attempt.
        var engine = new FakeEngine(_ => fail
            ? WfpEngineStartResult.Failure("transient")
            : WfpEngineStartResult.Success());
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult first = session.Start(Context);
        Assert.False(first.Armed);
        Assert.Equal(WfpRedirectSessionState.Faulted, session.State);

        fail = false;
        WfpEngineStartResult second = session.Start(Context);

        Assert.True(second.Armed);
        Assert.True(session.IsActive);
    }

    [Fact]
    public void ThrowingStopDoesNotPropagateFromSessionStop()
    {
        var engine = new ThrowingStopEngine();
        var session = new WfpRedirectSession(engine);

        session.Start(Context);
        session.Stop();   // must not throw
        session.Dispose(); // must not throw

        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
    }

    [Fact]
    public void StartAfterDisposeThrows()
    {
        var session = new WfpRedirectSession(new FakeEngine());
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Start(Context));
    }

    [Fact]
    public void NullEngineOrContextIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new WfpRedirectSession(null!));
        using var session = new WfpRedirectSession(new FakeEngine());
        Assert.Throws<ArgumentNullException>(() => session.Start(null!));
    }

    private sealed class ThrowingStopEngine : IWfpRedirectEngine
    {
        public WfpEngineStartResult Start(WfpEngineStartContext context) => WfpEngineStartResult.Success();
        public void Stop() => throw new InvalidOperationException("stop-failed");
    }
}
