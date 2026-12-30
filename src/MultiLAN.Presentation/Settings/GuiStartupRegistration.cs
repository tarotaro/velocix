namespace MultiLAN.Presentation.Settings;

public enum GuiStartupState
{
    Off,
    Registered,
    DifferentTarget
}

/// <summary>Reads and changes the application's startup command through a platform-specific store.</summary>
public sealed class GuiStartupRegistration(string executablePath, Func<object?> read, Action<string?> write)
{
    private readonly string _command = $"\"{executablePath}\"";

    public GuiStartupState ReadState() => read() switch
    {
        null => GuiStartupState.Off,
        string command when string.Equals(command, _command, StringComparison.OrdinalIgnoreCase)
            => GuiStartupState.Registered,
        _ => GuiStartupState.DifferentTarget
    };

    public void SetEnabled(bool enabled)
    {
        GuiStartupState desired = enabled ? GuiStartupState.Registered : GuiStartupState.Off;
        if (ReadState() == desired)
            return;

        write(enabled ? _command : null);
    }
}
