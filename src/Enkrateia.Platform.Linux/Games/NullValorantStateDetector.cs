using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;

namespace Enkrateia.Platform.Linux.Games;

/// <summary>
/// Riot Valorant / Vanguard is Windows-only; on Linux this detector safely reports NotRunning.
/// </summary>
public sealed class NullValorantStateDetector : IValorantStateDetector
{
    public event EventHandler<ValorantActivityState>? StateChanged
    {
        add { }
        remove { }
    }

    public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(ValorantActivityState.NotRunning);
}
