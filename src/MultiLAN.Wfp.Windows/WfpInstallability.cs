using System.Runtime.Versioning;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// The ambient facts that decide whether the VELOCIX WFP redirect <em>could</em> be installed, abstracted
/// so installability can be evaluated and unit-tested without a real Windows host or a signed driver.
/// </summary>
public interface IWfpEnvironment
{
    /// <summary>True on a Windows host (WFP exists only on Windows).</summary>
    bool IsWindows { get; }

    /// <summary>True when the current process is elevated (filter registration needs administrator rights).</summary>
    bool IsElevated { get; }

    /// <summary>
    /// True when a signed VELOCIX callout is registered and ready to classify flows. This ships as
    /// <c>false</c> in every build: no <c>.sys</c>/callout is produced, signed, or installed by VELO-43
    /// (the G3 gate, docs/adr/0012). It is a seam a future signed-callout build sets to <c>true</c>.
    /// </summary>
    bool IsCalloutRegistered { get; }
}

/// <summary>Whether the redirect can be installed in the current environment, with a machine-readable reason.</summary>
public sealed record WfpInstallability
{
    public required bool CanInstall { get; init; }

    /// <summary>Short machine-readable reason (never a payload). <c>"installable"</c> when it can install.</summary>
    public required string Reason { get; init; }

    public required bool IsWindows { get; init; }
    public required bool IsElevated { get; init; }
    public required bool IsCalloutRegistered { get; init; }

    /// <summary>
    /// Evaluates installability from the ambient environment, fail-open by construction: it never installs
    /// anything and never throws — it reports the first unmet precondition so the caller stays on ordinary
    /// Windows networking. Order: not Windows → not elevated → callout not registered → installable.
    /// </summary>
    public static WfpInstallability Evaluate(IWfpEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        bool isWindows = environment.IsWindows;
        bool isElevated = environment.IsElevated;
        bool calloutRegistered = environment.IsCalloutRegistered;

        string reason =
            !isWindows ? "not-windows" :
            !isElevated ? "not-elevated" :
            !calloutRegistered ? "wfp-callout-not-installed" :
            "installable";

        return new WfpInstallability
        {
            CanInstall = reason == "installable",
            Reason = reason,
            IsWindows = isWindows,
            IsElevated = isElevated,
            IsCalloutRegistered = calloutRegistered,
        };
    }
}

/// <summary>
/// The production <see cref="IWfpEnvironment"/>: real OS and elevation checks, and <c>IsCalloutRegistered
/// == false</c> because no signed VELOCIX callout is shipped or installed by this change (G3 gate).
/// </summary>
public sealed class WfpEnvironment : IWfpEnvironment
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsElevated => IsWindows && IsProcessElevated();

    // No signed callout/driver is produced, signed, or installed by VELO-43. This stays false until the
    // G3 signed-callout gate lands; a real build that installs the callout flips this to true.
    public bool IsCalloutRegistered => false;

    [SupportedOSPlatform("windows")]
    private static bool IsProcessElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
