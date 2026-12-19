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

        /// <summary>When true, each <see cref="Stop"/> throws (simulating a failed teardown).</summary>
        public bool StopThrows { get; set; }

        public FakeEngine(Func<WfpEngineStartContext, WfpEngineStartResult>? onStart = null) =>
            _onStart = onStart ?? (_ => WfpEngineStartResult.Success());

        public WfpEngineStartResult Start(WfpEngineStartContext context)
        {
            StartCount++;
            return _onStart(context);
        }

        public void Stop()
        {
            StopCount++;
            if (StopThrows) throw new InvalidOperationException("stop-failed");
        }
    }

    [Fact]
    public void StartsInStoppedFailOpenState()
    {
        using var session = new WfpRedirectSession(new FakeEngine());
        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.False(session.IsActive);
        Assert.True(session.IsFailOpen);
    }

    [Fact]
    public void SuccessfulStartBecomesActive()
    {
        var engine = new FakeEngine();
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult result = session.Start(Context);

        Assert.True(result.Armed);
        Assert.True(session.IsActive);
        Assert.False(session.IsFailOpen); // active = filters installed, NOT fail open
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
        Assert.True(session.IsFailOpen);   // torn down cleanly, so no filters remain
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
        Assert.True(session.IsFailOpen);
        Assert.Equal(1, engine.StopCount);
    }

    [Fact]
    public void FailedStartWhoseTeardownAlsoFailsIsNotReportedFailOpen()
    {
        // The arm fails AND the cleanup teardown throws: filters may remain, so the session must NOT
        // claim fail open. It reports StopFailed and surfaces both reasons.
        var engine = new FakeEngine(_ => WfpEngineStartResult.Failure("cannot-arm")) { StopThrows = true };
        using var session = new WfpRedirectSession(engine);

        WfpEngineStartResult result = session.Start(Context);

        Assert.False(result.Armed);
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
        Assert.False(session.IsFailOpen);
        Assert.Contains("teardown-failed", session.LastError);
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
        Assert.True(session.IsFailOpen);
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
    public void FailedStopThrowsSetsStopFailedAndIsNotFailOpen()
    {
        var engine = new FakeEngine { StopThrows = true };
        var session = new WfpRedirectSession(engine);
        session.Start(Context);

        // Teardown failed → filters may remain → NOT fail open, and the caller is told via exception.
        WfpRedirectStopException ex = Assert.Throws<WfpRedirectStopException>(() => session.Stop());
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
        Assert.False(session.IsFailOpen);
        Assert.False(session.IsActive);
        Assert.Contains("teardown-failed", session.LastError);
    }

    [Fact]
    public void FailedStopCanBeRetriedToStopped()
    {
        var engine = new FakeEngine { StopThrows = true };
        var session = new WfpRedirectSession(engine);
        session.Start(Context);

        Assert.Throws<WfpRedirectStopException>(() => session.Stop());
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);

        // The teardown problem clears; a retry must succeed and restore the fail-open stopped state.
        engine.StopThrows = false;
        session.Stop();

        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.True(session.IsFailOpen);
    }

    [Fact]
    public void StartIsRejectedFromStopFailedUntilStopSucceeds()
    {
        var engine = new FakeEngine { StopThrows = true };
        var session = new WfpRedirectSession(engine);
        session.Start(Context);

        Assert.Throws<WfpRedirectStopException>(() => session.Stop());
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);

        // Re-arming while filters may still be installed is rejected outright (no engine.Start call)…
        int startsBefore = engine.StartCount;
        Assert.Throws<InvalidOperationException>(() => session.Start(Context));
        Assert.Equal(startsBefore, engine.StartCount);
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
        Assert.False(session.IsActive);

        // …and only becomes possible again after Stop() succeeds back to Stopped (re-synchronised).
        engine.StopThrows = false;
        session.Stop();
        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);

        WfpEngineStartResult result = session.Start(Context);
        Assert.True(result.Armed);
        Assert.True(session.IsActive);
    }

    [Fact]
    public void DisposeNeverThrowsButRecordsFailedTeardown()
    {
        var engine = new FakeEngine { StopThrows = true };
        var session = new WfpRedirectSession(engine);
        session.Start(Context);

        session.Dispose(); // IDisposable must not throw…

        // …but a failed teardown stays observable rather than being reported as stopped.
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
        Assert.False(session.IsFailOpen);
        Assert.Contains("teardown-failed", session.LastError);
    }

    [Fact]
    public void DisposeWithCleanTeardownIsStoppedAndFailOpen()
    {
        var engine = new FakeEngine();
        var session = new WfpRedirectSession(engine);
        session.Start(Context);

        session.Dispose();

        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.True(session.IsFailOpen);
        Assert.Equal(1, engine.StopCount);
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
}
