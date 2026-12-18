namespace MicControl.Platform;

/// <summary>Reads autostart command lines (Run key values, scheduled task actions).</summary>
public static class AutostartCommand
{
    /// <summary>The executable a command line starts: the quoted first token, or everything up to the first ".exe" that ends a name.</summary>
    public static string? GetExecutable(string? command)
    {
        var text = command?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        // ".exe" ends the path only where the name ends: C:\Users\alex.exeter\…\MicSwitch.exe isn't C:\Users\alex.exe.
        for (var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); exe >= 0;
            exe = text.IndexOf(".exe", exe + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = exe + ".exe".Length;
            if (end == text.Length || char.IsWhiteSpace(text[end]))
            {
                return text[..end];
            }
        }

        var space = text.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? text : text[..space];
    }

    /// <summary>
    /// True when an entry starts a program that no longer exists, so it can be replaced.
    /// Missing or unreadable commands count as not stale, so nothing is removed by guesswork.
    /// </summary>
    public static bool IsStale(string? command, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        var exe = GetExecutable(command);
        return exe is not null && !fileExists(Environment.ExpandEnvironmentVariables(exe));
    }

    /// <summary>True when the entry starts <paramref name="executable"/> (paths compared case-insensitively, as on Windows).</summary>
    public static bool Starts(string? command, string executable) =>
        string.Equals(GetExecutable(command), executable, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether an installed copy should take over this user's own MicControl entry: it starts something other than
    /// this copy and other than any installed copy, such as a development build, a portable copy or a deleted program.
    /// An entry that starts another installed copy (both scopes installed) is left to that copy; an unreadable or
    /// missing command is left alone.
    /// </summary>
    public static bool ShouldTakeOver(string? command, string thisExecutable, IEnumerable<string> installedExecutables)
    {
        ArgumentNullException.ThrowIfNull(installedExecutables);
        var exe = GetExecutable(command);
        return exe is not null
            && !string.Equals(exe, thisExecutable, StringComparison.OrdinalIgnoreCase)
            && !installedExecutables.Any(installed => string.Equals(exe, installed, StringComparison.OrdinalIgnoreCase));
    }
}
