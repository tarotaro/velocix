using MultiLAN.Wfp.Windows;

namespace MultiLAN.Wfp.Windows.Tests;

/// <summary>A fully controllable <see cref="IWfpEnvironment"/> so every installability branch is testable off-Windows.</summary>
internal sealed class FakeWfpEnvironment : IWfpEnvironment
{
    public bool IsWindows { get; init; }
    public bool IsElevated { get; init; }
    public bool IsCalloutRegistered { get; init; }

    /// <summary>The ideal, fully-installable environment (every precondition met).</summary>
    public static FakeWfpEnvironment Installable => new()
    {
        IsWindows = true,
        IsElevated = true,
        IsCalloutRegistered = true,
    };
}
