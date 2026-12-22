using System;
using Microsoft.Extensions.Logging;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Drops what a failing log provider throws. A logger rethrows it, and on the ring's thread that would end every connection of the
/// ring, or the process.
/// </summary>
internal sealed class ContainedLogger(ILogger logger) : ILogger
{
    public bool IsEnabled(LogLevel logLevel)
    {
        try { return logger.IsEnabled(logLevel); }
        catch { return false; }
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try { logger.Log(logLevel, eventId, state, exception, formatter); }
        catch { }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logger.BeginScope(state);
}
