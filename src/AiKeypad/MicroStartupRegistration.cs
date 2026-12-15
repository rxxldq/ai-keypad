using Microsoft.Win32;

namespace AiKeypad;

internal enum StartupRegistrationState { Off, Current, Elsewhere }

// Original unpackaged registry branch only. Reads never create the Run key.
internal sealed class MicroStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AiKeypad";
    internal StartupRegistrationState State()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return CommandState(key?.GetValue(ValueName) as string, Environment.ProcessPath);
    }
    internal static StartupRegistrationState CommandState(string? value, string? executable)
    {
        if (string.IsNullOrWhiteSpace(value)) return StartupRegistrationState.Off;
        var command = value.TrimStart().AsSpan();
        var quoted = command[0] == '"';
        var end = quoted ? command[1..].IndexOf('"') : command.IndexOfAny(' ', '\t');
        if (quoted && end < 0) return StartupRegistrationState.Elsewhere;
        var registered = quoted ? command.Slice(1, end).ToString() : (end < 0 ? command : command[..end]).ToString();
        try
        {
            if (executable is not null && Path.IsPathFullyQualified(registered) &&
                string.Equals(Path.GetFullPath(registered), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
                return StartupRegistrationState.Current;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { }
        return StartupRegistrationState.Elsewhere;
    }
    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath) ??
            throw new InvalidOperationException("无法打开当前用户启动项");
        if (!enabled) { key.DeleteValue(ValueName, false); return; }
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("无法定位程序");
        key.SetValue(ValueName, StartupOptions.RunCommand(executable), RegistryValueKind.String);
    }
}
