using Enkrateia.Core.Abstractions;

namespace Enkrateia.Core.Scheduling;

/// <summary>
/// Production monotonic uptime clock backed by Environment.TickCount64 (OS monotonic boot counter).
/// Completely immune to user edits of the Windows system date/time or NTP wall-clock jumps.
/// </summary>
public sealed class SystemMonotonicClock : IMonotonicClock
{
    public long ElapsedMilliseconds => Environment.TickCount64;

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
