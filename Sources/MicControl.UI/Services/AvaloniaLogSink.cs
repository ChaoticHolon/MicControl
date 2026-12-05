using System.Text;
using Avalonia.Logging;
using Microsoft.Extensions.Logging;

namespace MicControl.Services;

/// <summary>
/// Puts Avalonia's own warnings and errors (rendering, platform, windows) into MicControl's log file, where they
/// used to go only to the debugger trace. Binding and property messages are left out, and at most
/// <see cref="MaxPerMinute"/> lines a minute are written, so a failing render loop can't flood the log.
/// </summary>
public sealed partial class AvaloniaLogSink(ILogger logger, Func<TimeSpan>? clock = null) : ILogSink
{
    public const int MaxPerMinute = 30;
    private readonly Func<TimeSpan> clock = clock ?? StopwatchClock();
    private readonly Lock gate = new();
    private TimeSpan windowStart;
    private int written;
    private int suppressed;

    public bool IsEnabled(LogEventLevel level, string area) =>
        level >= LogEventLevel.Warning && area is not (LogArea.Binding or LogArea.Property);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (!IsEnabled(level, area))
        {
            return;
        }

        int dropped;
        lock (gate)
        {
            var now = clock();
            dropped = 0;
            if (now - windowStart >= TimeSpan.FromMinutes(1))
            {
                dropped = suppressed;
                windowStart = now;
                written = 0;
                suppressed = 0;
            }

            if (written >= MaxPerMinute)
            {
                suppressed++;
                return;
            }

            written++;
        }

        if (dropped > 0)
        {
            LogSuppressed(logger, dropped);
        }

        var message = Format(messageTemplate, propertyValues);
        var sourceName = source?.GetType().Name ?? "-";
        if (level >= LogEventLevel.Error)
        {
            LogAvaloniaError(logger, area, sourceName, message);
        }
        else
        {
            LogAvaloniaWarning(logger, area, sourceName, message);
        }
    }

    /// <summary>Fills each <c>{Name}</c> placeholder of Avalonia's template with the next value, in order.</summary>
    internal static string Format(string template, object?[] values)
    {
        var text = new StringBuilder(template.Length + 32);
        var next = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var end = template[i] == '{' ? template.IndexOf('}', i + 1) : -1;
            if (end > i && next < values.Length)
            {
                text.Append(values[next++] ?? "null");
                i = end;
            }
            else
            {
                text.Append(template[i]);
            }
        }

        return text.ToString();
    }

    private static Func<TimeSpan> StopwatchClock()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        return () => stopwatch.Elapsed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Avalonia {Area} ({Source}): {Message}")]
    private static partial void LogAvaloniaWarning(ILogger logger, string area, string source, string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "Avalonia {Area} ({Source}): {Message}")]
    private static partial void LogAvaloniaError(ILogger logger, string area, string source, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Left out {Count} more Avalonia messages in the last minute")]
    private static partial void LogSuppressed(ILogger logger, int count);
}
