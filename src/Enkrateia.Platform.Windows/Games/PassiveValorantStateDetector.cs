using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.Models;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Games;

public sealed class ValorantUdpHeuristicConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("activeGameMinRemoteUdpEndpoints")]
    public int ActiveGameMinRemoteUdpEndpoints { get; set; } = 1;

    [JsonPropertyName("excludedPorts")]
    public int[] ExcludedPorts { get; set; } = [53, 123, 1900, 5353, 5355];
}

public sealed class ValorantPatternConfig
{
    public const int CurrentSchemaVersion = 2;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("logRelativePath")]
    public string LogRelativePath { get; set; } = @"VALORANT\Saved\Logs\ShooterGame.log";

    [JsonPropertyName("inMatchPatterns")]
    public string[] InMatchPatterns { get; set; } =
    [
        @"LogPlatformSessionManager:\s*Loopstate changed from .* to (PREGAME|INGAME)\b",
        @"LogGameFlowStateManager:.*Transitioning from .* to (TransitionToPregame|Pregame|TransitionToInGame|InGame)\b",
        @"LogGameFlowStateManager:.*Broadcasting state changed to (TransitionToPregame|Pregame|TransitionToInGame|InGame)\b",
        @"LogMapLoadModel: Update: \[Map Name:\s*CharacterSelectPersistentLevel\b",
        @"LogMapLoadModel: Update: \[Map Name:\s*(?!Init\b|MainMenu\w*\b|Frontend\w*\b|Menu\w*\b)[A-Za-z0-9_]+\s*\|\s*Changed:\s*TRUE\]",
        "LogGameState: Match State Changed from .* to InProgress",
        "Gameplay started",
        "Pregame -> Ingame",
        "MapLoaded.*Pregame",
        "TransitionToState.*INGAME",
        "Matchmaking.*MatchFound",
        "LoadingScreen.*Map:/Game/Maps/(?!Menu|Init|Frontend)"
    ];

    [JsonPropertyName("lobbyOrMenuPatterns")]
    public string[] LobbyOrMenuPatterns { get; set; } =
    [
        @"LogPlatformSessionManager:\s*Loopstate changed from (INGAME|PREGAME|INVALID) to MENUS\b",
        @"LogGameFlowStateManager:.*Transitioning from .* to (TransitionToMainMenu|MainMenu)\b",
        @"LogGameFlowStateManager:.*Broadcasting state changed to (TransitionToMainMenu|MainMenu)\b",
        @"LogMapLoadModel: Update: \[Map Name:\s*MainMenu\w*\s*\|\s*Changed:\s*TRUE\]",
        "LogGameState: Match State Changed from .* to (WaitingPostMatch|LeavingMap|Aborted)",
        "Returning to frontend",
        "TransitionToState.*MAIN_MENU",
        "TransitionToState.*LOBBY",
        "LoadingScreen.*Map:/Game/Maps/(Menu|Frontend|Init)",
        "OnMatchEnded",
        "SessionEnd"
    ];

    [JsonPropertyName("exitPatterns")]
    public string[] ExitPatterns { get; set; } =
    [
        "LogExit: Preparing to exit",
        "EngineExit"
    ];

    [JsonPropertyName("udpHeuristic")]
    public ValorantUdpHeuristicConfig UdpHeuristic { get; set; } = new();
}

/// <summary>
/// 100% Passive, Vanguard-Safe Valorant Match State Detector.
///
/// ANTI-CHEAT SAFETY INVARIANTS:
/// - NEVER calls OpenProcess or ReadProcessMemory on VALORANT-Win64-Shipping.exe.
/// - NEVER inspects Process.MainModule or injects/hooks any DLL, window, or graphics API.
/// - Primary detection: shared read-only (FileShare.ReadWrite | FileShare.Delete) tailing of ShooterGame.log.
/// - Secondary fallback: passive OS-wide GetExtendedUdpTable (iphlpapi.dll) socket ownership table inspection.
/// </summary>
public sealed class PassiveValorantStateDetector : IValorantStateDetector
{
    private const int AfInet = 2;
    private const int UdpTableOwnerPid = 1;
    private const int ErrorInsufficientBuffer = 122;

    private readonly string? _explicitLogFilePath;
    private readonly string? _usersRootOverride;
    private readonly Func<IReadOnlyList<int>> _valorantPidProvider;
    private readonly Func<IReadOnlyCollection<int>, int>? _udpSocketCountOverride;
    private readonly ILogger? _logger;

    private static readonly HashSet<string> IgnoredUserProfileFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public",
        "Default",
        "Default User",
        "All Users"
    };

    private readonly Regex[] _inMatchRegexes;
    private readonly Regex[] _lobbyRegexes;
    private readonly Regex[] _exitRegexes;
    private readonly ValorantUdpHeuristicConfig _udpConfig;
    private readonly string _logRelativePath;

    private readonly object _sync = new();
    private string? _trackedLogPath;
    private long _lastReadByteOffset;
    private ValorantActivityState _lastLogObservedState = ValorantActivityState.Unknown;
    private ValorantActivityState _lastEmittedState = ValorantActivityState.NotRunning;

    public event EventHandler<ValorantActivityState>? StateChanged;

    public PassiveValorantStateDetector(
        string? patternConfigJsonPath = null,
        string? explicitLogFilePath = null,
        Func<IReadOnlyList<int>>? valorantPidProvider = null,
        Func<IReadOnlyCollection<int>, int>? udpSocketCountOverride = null,
        ILogger? logger = null,
        string? usersRootOverride = null)
    {
        _explicitLogFilePath = explicitLogFilePath;
        _usersRootOverride = usersRootOverride;
        _valorantPidProvider = valorantPidProvider ?? GetRunningValorantPidsPassively;
        _udpSocketCountOverride = udpSocketCountOverride;
        _logger = logger;

        ValorantPatternConfig config = LoadPatternConfig(patternConfigJsonPath);
        _logRelativePath = config.LogRelativePath;
        _udpConfig = config.UdpHeuristic;

        _inMatchRegexes = CompilePatterns(config.InMatchPatterns);
        _lobbyRegexes = CompilePatterns(config.LobbyOrMenuPatterns);
        _exitRegexes = CompilePatterns(config.ExitPatterns);
    }

    public Task<ValorantActivityState> GetCurrentStateAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<int> runningPids = _valorantPidProvider();
        if (runningPids.Count == 0)
        {
            return Task.FromResult(UpdateAndPublishIfChanged(ValorantActivityState.NotRunning));
        }

        // 1. Primary signal: passive shared-access ShooterGame.log tailing
        ValorantActivityState logState = TailShooterGameLogPassively();
        if (logState is ValorantActivityState.InMatch or ValorantActivityState.LobbyOrMenu)
        {
            return Task.FromResult(UpdateAndPublishIfChanged(logState));
        }

        if (logState == ValorantActivityState.NotRunning)
        {
            // Log recorded shutdown preparation while process is exiting
            return Task.FromResult(UpdateAndPublishIfChanged(ValorantActivityState.LobbyOrMenu));
        }

        // 2. Secondary fallback: passive GetExtendedUdpTable socket heuristic
        if (_udpConfig.Enabled)
        {
            int activeUdpEndpoints = _udpSocketCountOverride is not null
                ? _udpSocketCountOverride(runningPids)
                : CountValorantUdpSocketsPassively(runningPids, _udpConfig.ExcludedPorts);

            ValorantActivityState udpInferred = activeUdpEndpoints >= _udpConfig.ActiveGameMinRemoteUdpEndpoints
                ? ValorantActivityState.InMatch
                : ValorantActivityState.LobbyOrMenu;

            _logger?.LogDebug("Valorant log state Unknown; UDP fallback endpoints={Count} -> {State}.", activeUdpEndpoints, udpInferred);
            return Task.FromResult(UpdateAndPublishIfChanged(udpInferred));
        }

        return Task.FromResult(UpdateAndPublishIfChanged(ValorantActivityState.Unknown));
    }

    private ValorantActivityState TailShooterGameLogPassively()
    {
        string? logPath = ResolveShooterGameLogPath();
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
        {
            return ValorantActivityState.Unknown;
        }

        lock (_sync)
        {
            try
            {
                if (!string.Equals(_trackedLogPath, logPath, StringComparison.OrdinalIgnoreCase))
                {
                    _trackedLogPath = logPath;
                    _lastReadByteOffset = 0L;
                    _lastLogObservedState = ValorantActivityState.Unknown;
                    _logger?.LogInformation("PassiveValorantStateDetector attached to ShooterGame.log: {LogPath}", logPath);
                }

                using var fs = new FileStream(
                    logPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                // Detect log truncation when Valorant starts a fresh client session
                if (fs.Length < _lastReadByteOffset)
                {
                    _lastReadByteOffset = 0L;
                    _lastLogObservedState = ValorantActivityState.Unknown;
                }

                fs.Seek(_lastReadByteOffset, SeekOrigin.Begin);
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);

                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    EvaluateLogLine(line);
                }

                _lastReadByteOffset = fs.Position;
                return _lastLogObservedState;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Passive read of ShooterGame.log temporarily deferred.");
                return _lastLogObservedState;
            }
        }
    }

    private void EvaluateLogLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (MatchesAny(_exitRegexes, line))
        {
            _lastLogObservedState = ValorantActivityState.NotRunning;
            return;
        }

        if (MatchesAny(_lobbyRegexes, line))
        {
            _lastLogObservedState = ValorantActivityState.LobbyOrMenu;
            return;
        }

        if (MatchesAny(_inMatchRegexes, line))
        {
            _lastLogObservedState = ValorantActivityState.InMatch;
        }
    }

    private ValorantActivityState UpdateAndPublishIfChanged(ValorantActivityState newState)
    {
        bool changed = false;
        lock (_sync)
        {
            if (_lastEmittedState != newState)
            {
                _lastEmittedState = newState;
                changed = true;
            }

            if (newState == ValorantActivityState.NotRunning)
            {
                _lastLogObservedState = ValorantActivityState.Unknown;
            }
        }

        if (changed)
        {
            _logger?.LogInformation(
                "Valorant state changed -> {NewState} (trackedLog={LogPath}).",
                newState,
                _trackedLogPath ?? "none");
            try
            {
                StateChanged?.Invoke(this, newState);
            }
            catch
            {
            }
        }

        return newState;
    }

    public string? ResolveShooterGameLogPath()
    {
        if (!string.IsNullOrWhiteSpace(_explicitLogFilePath))
        {
            return _explicitLogFilePath;
        }

        // 1. Always scan all real user profiles under C:\Users\*\AppData\Local\VALORANT\Saved\Logs\ShooterGame.log
        //    picking the most recently written log. This works identically under NT AUTHORITY\SYSTEM (where %LOCALAPPDATA%
        //    wrongly resolves to C:\Windows\System32\config\systemprofile\AppData\Local) AND interactive user accounts.
        FileInfo? mostRecent = null;
        try
        {
            string usersRoot = !string.IsNullOrWhiteSpace(_usersRootOverride)
                ? _usersRootOverride
                : Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");

            if (Directory.Exists(usersRoot))
            {
                foreach (string userDir in Directory.EnumerateDirectories(usersRoot))
                {
                    string folderName = Path.GetFileName(userDir);
                    if (IgnoredUserProfileFolders.Contains(folderName))
                    {
                        continue;
                    }

                    string candidate = Path.Combine(userDir, "AppData", "Local", _logRelativePath);
                    if (File.Exists(candidate))
                    {
                        var info = new FileInfo(candidate);
                        if (mostRecent is null || info.LastWriteTimeUtc > mostRecent.LastWriteTimeUtc)
                        {
                            mostRecent = info;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        if (mostRecent is not null)
        {
            return mostRecent.FullName;
        }

        // 2. Fallback to current user's %LOCALAPPDATA% ONLY if it is NOT systemprofile
        if (string.IsNullOrWhiteSpace(_usersRootOverride))
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData) &&
                !localAppData.Contains("systemprofile", StringComparison.OrdinalIgnoreCase))
            {
                string direct = Path.Combine(localAppData, _logRelativePath);
                if (File.Exists(direct))
                {
                    return direct;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Enumerates PIDs by process name via NtQuerySystemInformation (Process.GetProcessesByName) without opening
    /// any VM_READ handle to VALORANT-Win64-Shipping.exe.
    /// </summary>
    private static IReadOnlyList<int> GetRunningValorantPidsPassively()
    {
        string stem = Path.GetFileNameWithoutExtension(EnkrateiaPaths.ValorantExecutableName);
        Process[] procs = Process.GetProcessesByName(stem);
        if (procs.Length == 0)
        {
            return Array.Empty<int>();
        }

        var pids = new int[procs.Length];
        for (int i = 0; i < procs.Length; i++)
        {
            using Process p = procs[i];
            pids[i] = p.Id;
        }
        return pids;
    }

    /// <summary>
    /// Passively queries Windows IP Helper API GetExtendedUdpTable (UDP_TABLE_OWNER_PID) for IPv4 UDP sockets
    /// owned by Valorant's PID. Never touches the Valorant process itself.
    /// </summary>
    public static int CountValorantUdpSocketsPassively(
        IReadOnlyCollection<int> valorantPids,
        IReadOnlyCollection<int> excludedLocalOrWellKnownPorts)
    {
        if (valorantPids.Count == 0 || !OperatingSystem.IsWindows())
        {
            return 0;
        }

        var pidSet = new HashSet<int>(valorantPids);
        var excludedPorts = new HashSet<int>(excludedLocalOrWellKnownPorts);

        uint bufferSize = 0;
        uint result = GetExtendedUdpTable(IntPtr.Zero, ref bufferSize, sort: false, AfInet, UdpTableOwnerPid, 0);
        if (result != ErrorInsufficientBuffer || bufferSize == 0)
        {
            return 0;
        }

        IntPtr tablePtr = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            result = GetExtendedUdpTable(tablePtr, ref bufferSize, sort: false, AfInet, UdpTableOwnerPid, 0);
            if (result != 0)
            {
                return 0;
            }

            int numEntries = Marshal.ReadInt32(tablePtr);
            IntPtr rowPtr = IntPtr.Add(tablePtr, 4);
            int rowSize = Marshal.SizeOf<MibUdpRowOwnerPid>();
            int matchingSockets = 0;

            for (int i = 0; i < numEntries; i++)
            {
                MibUdpRowOwnerPid row = Marshal.PtrToStructure<MibUdpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);

                if (!pidSet.Contains((int)row.OwningPid))
                {
                    continue;
                }

                // Ignore loopback-only binds (127.0.0.1) and excluded service ports
                if (row.LocalAddr == 0x0100007Fu) // 127.0.0.1 in network byte order on little-endian
                {
                    continue;
                }

                int localPort = IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF)) & 0xFFFF;
                if (excludedPorts.Contains(localPort))
                {
                    continue;
                }

                matchingSockets++;
            }

            return matchingSockets;
        }
        finally
        {
            Marshal.FreeHGlobal(tablePtr);
        }
    }

    private static ValorantPatternConfig LoadPatternConfig(string? jsonPath)
    {
        var defaults = new ValorantPatternConfig();
        if (!string.IsNullOrWhiteSpace(jsonPath) && File.Exists(jsonPath))
        {
            try
            {
                string json = File.ReadAllText(jsonPath);
                ValorantPatternConfig? parsed = JsonSerializer.Deserialize<ValorantPatternConfig>(json);
                if (parsed is not null)
                {
                    // Auto-upgrade legacy schemaVersion < 2 configs on disk by merging built-in v2 Riot patterns
                    if (parsed.SchemaVersion < ValorantPatternConfig.CurrentSchemaVersion)
                    {
                        parsed.InMatchPatterns = defaults.InMatchPatterns
                            .Concat(parsed.InMatchPatterns ?? Array.Empty<string>())
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();
                        parsed.LobbyOrMenuPatterns = defaults.LobbyOrMenuPatterns
                            .Concat(parsed.LobbyOrMenuPatterns ?? Array.Empty<string>())
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();
                        parsed.SchemaVersion = ValorantPatternConfig.CurrentSchemaVersion;
                    }
                    return parsed;
                }
            }
            catch
            {
            }
        }
        return defaults;
    }

    private static Regex[] CompilePatterns(IEnumerable<string> patterns) =>
        patterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => new Regex(p, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            .ToArray();

    private static bool MatchesAny(Regex[] regexes, string line)
    {
        for (int i = 0; i < regexes.Length; i++)
        {
            try
            {
                if (regexes[i].IsMatch(line))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpRowOwnerPid
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref uint pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ulAf,
        int tableClass,
        uint reserved);
}
