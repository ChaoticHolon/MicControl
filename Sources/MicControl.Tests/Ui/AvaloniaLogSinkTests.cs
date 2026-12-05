using Avalonia.Logging;
using MicControl.Services;
using Microsoft.Extensions.Logging;

namespace MicControl.Tests.Ui;

public sealed class AvaloniaLogSinkTests
{
    [Fact]
    public void ForwardsWarningsAndErrors_NotBindingsOrDebug()
    {
        var logger = new ListLogger();
        var sink = new AvaloniaLogSink(logger, () => TimeSpan.Zero);

        sink.Log(LogEventLevel.Warning, LogArea.Win32Platform, this, "Device lost: {Reason}", "DXGI_ERROR_DEVICE_REMOVED");
        sink.Log(LogEventLevel.Error, LogArea.Visual, null, "Render failed");
        sink.Log(LogEventLevel.Warning, LogArea.Binding, null, "Could not convert");
        sink.Log(LogEventLevel.Debug, LogArea.Visual, null, "Frame");

        Assert.Equal(
            [
                (LogLevel.Warning, "Avalonia Win32Platform (AvaloniaLogSinkTests): Device lost: DXGI_ERROR_DEVICE_REMOVED"),
                (LogLevel.Error, "Avalonia Visual (-): Render failed"),
            ],
            logger.Entries);
    }

    [Fact]
    public void CapsLinesPerMinute_AndReportsWhatWasLeftOut()
    {
        var logger = new ListLogger();
        var now = TimeSpan.Zero;
        var sink = new AvaloniaLogSink(logger, () => now);

        for (var i = 0; i < AvaloniaLogSink.MaxPerMinute + 25; i++)
        {
            sink.Log(LogEventLevel.Error, LogArea.Visual, null, "Render failed {N}", i);
        }

        Assert.Equal(AvaloniaLogSink.MaxPerMinute, logger.Entries.Count);

        now = TimeSpan.FromMinutes(1);
        sink.Log(LogEventLevel.Error, LogArea.Visual, null, "Render failed again");

        Assert.Equal((LogLevel.Warning, "Left out 25 more Avalonia messages in the last minute"), logger.Entries[^2]);
        Assert.Equal((LogLevel.Error, "Avalonia Visual (-): Render failed again"), logger.Entries[^1]);
    }

    [Theory]
    [InlineData("A {X} b {Y}", "A 1 b 2")]
    [InlineData("No values", "No values")]
    [InlineData("Extra {X} {Y} {Z}", "Extra 1 2 {Z}")]
    [InlineData("Unclosed {X", "Unclosed {X")]
    public void Format_FillsPlaceholdersInOrder(string template, string expected) =>
        Assert.Equal(expected, AvaloniaLogSink.Format(template, [1, 2]));

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel, string)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
