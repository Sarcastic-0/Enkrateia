using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Enkrateia.Core.Configuration;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Enkrateia.UI.Audio;
using Enkrateia.UI.Guard;
using Enkrateia.UI.Styles;
using Enkrateia.UI.Tray;
using Enkrateia.UI.Usage;
using Enkrateia.UI.Web;
using Enkrateia.UI.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Enkrateia.UI;

public partial class MainWindow : Window
{
    private readonly NamedPipeIpcClient _ipcClient = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly Win32SystemTrayIcon _trayIcon;
    private readonly BreakWarningHudWindow _warningHud;
    private readonly DomainSuffixMatcher _urlGuardMatcher = new();
    private readonly PermanentDomainListParser _permanentParser = new();
    private readonly InstalledBrowserScanner _browserScanner = new();
    private readonly BrowserUrlGuard _browserUrlGuard;
    private readonly ForegroundUsageTracker _usageTracker;
    private readonly DormancyStateTracker _dormancyTracker = new();
    private readonly WindowsMediaPlaybackDetector _mediaDetector = new();
    private readonly WebUiBridge _bridge;

    private ServiceStatusDto? _lastStatus;
    private bool _wakeUpGateOpen;
    private bool _startupGateEvaluated;
    private DateTimeOffset _lastIdleSampleWallUtc = DateTimeOffset.UtcNow;
    private long _lastIdleSampleMonotonicMs = Environment.TickCount64;
    private int _latestIdleSeconds;
    private bool _latestMediaPlaying;
    private long _lastHandledAlertSequenceId = -1;
    private bool _onboardingPromptShown;
    private bool _explicitExitRequested;
    private bool _pollInFlight;
    private bool _serviceConnected;
    private bool _permanentSyncInFlight;
    private string? _loadedPermanentFolderPath;
    private int _lastSyncedPermanentDomainCount = -1;
    private int _pollTickCounter;
    private int _consecutivePollFailures;
    private int _monitoredBrowserCount;
    private int _detectedBrowserCount;
    private IReadOnlyList<string> _detectedBrowserNames = Array.Empty<string>();

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBarHelper.EnableDarkTitleBar(this);

        _warningHud = new BreakWarningHudWindow();
        _trayIcon = new Win32SystemTrayIcon(
            onRestoreRequested: RestoreFromTray,
            onExitUiRequested: ExitApplicationExplicitly);

        _browserUrlGuard = new BrowserUrlGuard(
            _urlGuardMatcher,
            new WindowsUiAutomationBrowserInspector(),
            new Win32CtrlWTabCloser(),
            OnBrowserTabBlocked);

        _usageTracker = new ForegroundUsageTracker(
            new Win32ForegroundActivitySampler(),
            onFlushAsync: FlushUsageBatchToServiceAsync,
            onUserIdleSampled: OnUserIdleSampled);

        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        SystemEvents.SessionSwitch += OnSystemSessionSwitch;

        _bridge = new WebUiBridge(this, _ipcClient);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += async (_, _) => await PollServiceStatusAsync();

        StateChanged += (_, _) =>
        {
            // Keep maximized frameless window inside the monitor work area (never covering taskbar)
            BorderThickness = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            _bridge.PostEvent("windowStateChanged", new { isMaximized = WindowState == WindowState.Maximized });
        };

        Loaded += OnMainWindowLoaded;
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        _trayIcon.Initialize();

        // Start Layer 2 VPN-proof BrowserUrlGuard & passive Vanguard-safe ForegroundUsageTracker
        string allowlistPath = new EnkrateiaPaths().AllowlistDomainsConfigPath;
        _urlGuardMatcher.UpdateAllowlistDomains(AllowlistDomainsLoader.Load(allowlistPath));
        RefreshMonitoredBrowsers();
        _browserUrlGuard.Start();
        _usageTracker.Start();

        _ = SyncPermanentDomainsForBrowserGuardAsync(ResolveInitialPermanentFolderPath());

        if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            Hide();
        }

        await InitializeWebViewAsync();
        await PollServiceStatusAsync();
        await SyncInitialRulesToGuardAsync();
        _pollTimer.Start();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            // Store WebView2 profile under %LOCALAPPDATA%\Enkrateia\WebView2\ (never inside C:\Program Files\)
            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Enkrateia",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            await AppWebView.EnsureCoreWebView2Async(env);

            CoreWebView2 core = AppWebView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = true;

            string webUiFolder = Path.Combine(AppContext.BaseDirectory, "WebUI");
            core.SetVirtualHostNameToFolderMapping(
                "enkrateia.local",
                webUiFolder,
                CoreWebView2HostResourceAccessKind.Allow);

            _bridge.Attach(core);
            core.NavigationCompleted += (_, _) =>
            {
                _bridge.PostEvent("stateUpdate", BuildStatePushPayload());
                _bridge.PostEvent("windowStateChanged", new { isMaximized = WindowState == WindowState.Maximized });
            };

            core.Navigate("https://enkrateia.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Enkrateia could not initialize Microsoft Edge WebView2 ({ex.Message}).\nPlease ensure the Microsoft Edge WebView2 Runtime is installed.",
                "Enkrateia UI Initialization Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_explicitExitRequested)
        {
            e.Cancel = true;
            HideToTrayWithToast();
            return;
        }

        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
        _pollTimer.Stop();
        _ = _usageTracker.FlushNowAsync();
        _usageTracker.Dispose();
        _browserUrlGuard.Dispose();
        _warningHud.Close();
        _trayIcon.Dispose();
        base.OnClosing(e);
    }

    public void HideToTrayWithToast()
    {
        Hide();
        _trayIcon.ShowToastNotification(
            "Enkrateia Minimized to Tray",
            "EnkrateiaService continues enforcing all session & 24/7 permanent blocks in the background.");
    }

    public void OpenSetupWizardDialog()
    {
        if (_lastStatus is not null && (_lastStatus.State != EnforcementState.Idle || _lastStatus.IsLockoutActive))
        {
            return;
        }

        var wizard = new SetupWizardWindow(_ipcClient, _lastStatus) { Owner = this };
        wizard.ShowDialog();
        _ = PollServiceStatusAsync();
        _ = SyncInitialRulesToGuardAsync();
    }

    public void OpenPermanentBlocklistsFolder()
    {
        string folder = _lastStatus?.PermanentBlocklistsFolderPath ?? @"C:\ProgramData\Enkrateia\blocklists\permanent";
        try
        {
            if (Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{folder}\"", UseShellExecute = true });
            }
        }
        catch
        {
        }
    }

    public Task FlushUsageTrackerNowAsync() => _usageTracker.FlushNowAsync();

    public Task PollServiceStatusNowAsync() => PollServiceStatusAsync();

    public void SyncSessionDomainsToGuard(IReadOnlyList<DomainRule>? domains)
    {
        if (domains is null) return;
        bool sessionBlocksActive = _lastStatus?.State is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
        _urlGuardMatcher.UpdateSessionDomains(domains.Where(d => d.IsEnabled).Select(d => d.Domain), sessionBlocksActive);
    }

    public object BuildStatePushPayload() =>
        new
        {
            connected = _serviceConnected,
            status = _lastStatus,
            browserGuard = new
            {
                monitoredCount = _monitoredBrowserCount,
                detectedCount = _detectedBrowserCount,
                detectedList = _detectedBrowserNames
            },
            idleTelemetry = new
            {
                idleSeconds = _latestIdleSeconds,
                isMediaPlaying = _latestMediaPlaying,
                phase = _dormancyTracker.CurrentPhase.ToString()
            }
        };

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private async void ExitApplicationExplicitly()
    {
        _explicitExitRequested = true;
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
        _pollTimer.Stop();
        try { await _usageTracker.FlushNowAsync(); } catch { }
        _usageTracker.Dispose();
        _browserUrlGuard.Dispose();
        _warningHud.Close();
        _trayIcon.Dispose();
        Application.Current.Shutdown();
    }

    private async Task FlushUsageBatchToServiceAsync(
        string localDate,
        IReadOnlyList<AppUsageDelta> usage,
        IReadOnlyList<BlockedAttemptDelta> blocked)
    {
        var batch = new UsageBatchSubmission(localDate, usage, blocked);
        await _ipcClient.SendAsync(
            new IpcRequestEnvelope(IpcCommandType.RecordUsageBatch, UsageBatch: batch),
            connectTimeoutMs: 1200).ConfigureAwait(false);
    }

    private void OnBrowserTabBlocked(string matchedHost, DomainBlockReason reason)
    {
        string kind = reason == DomainBlockReason.Permanent24x7Blocklist ? "PermanentUrl" : "SessionUrl";
        _usageTracker.RecordBlockedAttempt(matchedHost, kind);

        string title = reason == DomainBlockReason.Permanent24x7Blocklist
            ? "Blocked by Enkrateia (24/7 Permanent Blocklist)"
            : "Blocked by Enkrateia (Focus Mode Active)";

        string body = reason == DomainBlockReason.Permanent24x7Blocklist
            ? $"Closed restricted tab ({matchedHost}). Permanent 24/7 blocklist is active."
            : $"Closed distraction tab ({matchedHost}). Focus Mode is currently locked.";

        Dispatcher.BeginInvoke(() => _trayIcon.ShowToastNotification(title, body, isWarning: true));
    }

    private static string ResolveInitialPermanentFolderPath()
    {
        string programDataPermanent = new EnkrateiaPaths().PermanentBlocklistsDirectory;
        if (Directory.Exists(programDataPermanent) &&
            Directory.EnumerateFiles(programDataPermanent, "*.*").Any(f => !Path.GetFileName(f).Equals("README.txt", StringComparison.OrdinalIgnoreCase)))
        {
            return programDataPermanent;
        }

        string localFallback = Path.Combine(AppContext.BaseDirectory, "blocklists", "permanent");
        return Directory.Exists(localFallback) ? localFallback : programDataPermanent;
    }

    private async Task SyncPermanentDomainsForBrowserGuardAsync(string folderPath)
    {
        if (_permanentSyncInFlight || string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }

        _permanentSyncInFlight = true;
        try
        {
            DomainParseResult parsed = await _permanentParser.ParseDirectoryAsync(folderPath).ConfigureAwait(false);
            _urlGuardMatcher.UpdatePermanentDomains(parsed.Domains);
            _loadedPermanentFolderPath = folderPath;
            _lastSyncedPermanentDomainCount = parsed.Domains.Count;
        }
        catch
        {
        }
        finally
        {
            _permanentSyncInFlight = false;
        }
    }

    private async Task SyncInitialRulesToGuardAsync()
    {
        try
        {
            IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetRules), connectTimeoutMs: 1500);
            if (resp.Success)
            {
                SyncSessionDomainsToGuard(resp.DomainRules);
            }
        }
        catch
        {
        }
    }

    private async Task PollServiceStatusAsync()
    {
        if (_pollInFlight)
        {
            return;
        }

        _pollInFlight = true;
        _pollTickCounter++;
        if (_pollTickCounter % 1200 == 0)
        {
            RefreshMonitoredBrowsers();
        }

        try
        {
            IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                new IpcRequestEnvelope(IpcCommandType.GetStatus),
                connectTimeoutMs: 1500);

            if (!resp.Success || resp.Status is null)
            {
                HandlePollFailure();
                return;
            }

            _consecutivePollFailures = 0;
            _serviceConnected = true;
            ApplyStatusSnapshot(resp.Status);

            if (!resp.Status.IsOnboardingCompleted && !_onboardingPromptShown && resp.Status.State == EnforcementState.Idle)
            {
                _onboardingPromptShown = true;
                OpenSetupWizardDialog();
            }
        }
        catch
        {
            HandlePollFailure();
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private void HandlePollFailure()
    {
        _consecutivePollFailures++;
        if (_consecutivePollFailures >= 3)
        {
            _serviceConnected = false;
            _warningHud.Hide();
            _bridge.PostEvent("stateUpdate", BuildStatePushPayload());
        }
    }

    public void ApplyStatusSnapshot(ServiceStatusDto s)
    {
        _lastStatus = s;

        bool sessionBlocksActive = s.State is EnforcementState.StudyLocked or EnforcementState.MatchGracePeriod;
        _urlGuardMatcher.SetSessionBlockingActive(sessionBlocksActive);
        _trayIcon.SetAllowQuitUi(!sessionBlocksActive);
        if (s.WakeUpGateSettings is not null)
        {
            _dormancyTracker.ApplySettings(s.WakeUpGateSettings);
        }
        else
        {
            _dormancyTracker.DormancyThresholdMinutes = s.WakeUpDormancyMinutes;
        }

        // Trigger Wake-Up Intent Gate once on fresh boot/login (when auto-started --minimized in IDLE)
        if (!_startupGateEvaluated && s.IsOnboardingCompleted)
        {
            _startupGateEvaluated = true;
            bool launchedOnLogin = Environment.GetCommandLineArgs()
                .Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            if (launchedOnLogin && _dormancyTracker.EvaluateStartupTrigger(s.State))
            {
                Dispatcher.BeginInvoke(ShowWakeUpIntentGateOnUiThread);
            }
        }

        if (!string.IsNullOrWhiteSpace(s.PermanentBlocklistsFolderPath) &&
            (!string.Equals(_loadedPermanentFolderPath, s.PermanentBlocklistsFolderPath, StringComparison.OrdinalIgnoreCase) ||
             _lastSyncedPermanentDomainCount != s.PermanentBlockedDomainCount))
        {
            _ = SyncPermanentDomainsForBrowserGuardAsync(s.PermanentBlocklistsFolderPath);
        }

        // Update 5-minute floating HUD overlay & Valorant Grace corner badge
        if (s.ShowBreakEndingWarningHud)
        {
            _warningHud.UpdateBreakWarningState(s.BreakWarningCountdown);
        }
        else if (s.ShowValorantGraceBadge)
        {
            _warningHud.UpdateValorantGraceState(s.ValorantGraceRemaining);
        }
        else if (_warningHud.IsVisible)
        {
            _warningHud.Hide();
        }

        // Emit tray audio chimes & Windows Toast fallback once per service alert
        if (_lastHandledAlertSequenceId >= 0 && s.LastAlertSequenceId > _lastHandledAlertSequenceId)
        {
            HandleUserSessionAlert(s.LastAlertKind, s.LastAlertMessage);
        }
        _lastHandledAlertSequenceId = s.LastAlertSequenceId;

        string modeTag = s.ActiveSessionMode switch
        {
            SessionMode.Work => "WORK",
            SessionMode.Gaming => "GAMING",
            SessionMode.Study => "STUDY",
            _ => "IDLE"
        };
        TimeSpan displayTimer = s.State == EnforcementState.MatchGracePeriod ? s.ValorantGraceRemaining : s.RemainingInCurrentBlock;
        _trayIcon.UpdateTooltip($"Enkrateia — {modeTag} / {s.State} ({FormatDurationHhMmSs(displayTimer)})");

        _bridge.PostEvent("stateUpdate", BuildStatePushPayload());
    }

    private void HandleUserSessionAlert(UserAlertKind kind, string? message)
    {
        string text = message ?? "Enkrateia state updated.";
        switch (kind)
        {
            case UserAlertKind.BreakWarningFiveMinutes:
                ChimeAudioPlayer.PlayFiveMinuteWarningChime();
                _trayIcon.ShowToastNotification("Enkrateia — 5 Minutes Left", text, isWarning: true);
                break;

            case UserAlertKind.BreakWarningOneMinute:
                ChimeAudioPlayer.PlayOneMinuteFinalWarningChime();
                _trayIcon.ShowToastNotification("Enkrateia — FINAL 60 SECONDS", text, isWarning: true);
                break;

            case UserAlertKind.DopamineBreakStarted:
                ChimeAudioPlayer.PlayTransitionChime();
                _trayIcon.ShowToastNotification("Break / Gaming Unlocked", text);
                break;

            case UserAlertKind.ValorantMatchGraceStarted:
                ChimeAudioPlayer.PlayTransitionChime();
                _trayIcon.ShowToastNotification("Valorant Match Grace Active", text);
                break;

            case UserAlertKind.HardCutStudyLocked:
                ChimeAudioPlayer.PlayTransitionChime();
                _trayIcon.ShowToastNotification("Hard Cut Engaged", text);
                break;

            case UserAlertKind.SessionCompletedCleanly:
                ChimeAudioPlayer.PlayTransitionChime();
                _trayIcon.ShowToastNotification("Session Complete", text);
                break;

            case UserAlertKind.NewGameAutoBlocked:
                _trayIcon.ShowToastNotification("New Game Auto-Blocked", text, isWarning: true);
                RefreshMonitoredBrowsers();
                break;

            case UserAlertKind.NewAppDetectedForReview:
                _trayIcon.ShowToastNotification("New App Detected", text);
                RefreshMonitoredBrowsers();
                break;
        }
    }

    public void PreviewWakeUpIntentGate()
    {
        EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;
        if (currentState != EnforcementState.Idle)
        {
            return;
        }
        ShowWakeUpIntentGateOnUiThread();
    }

    private void OnUserIdleSampled(TimeSpan userIdleDuration)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        long nowMonoMs = Environment.TickCount64;
        TimeSpan wallStep = nowUtc - _lastIdleSampleWallUtc;
        TimeSpan monoStep = TimeSpan.FromMilliseconds(Math.Max(0, nowMonoMs - _lastIdleSampleMonotonicMs));
        _lastIdleSampleWallUtc = nowUtc;
        _lastIdleSampleMonotonicMs = nowMonoMs;

        bool isMediaPlaying = _dormancyTracker.Settings.PauseIdleDuringMediaPlayback && _mediaDetector.IsAudioPlaying();
        _latestIdleSeconds = (int)Math.Max(0, userIdleDuration.TotalSeconds);
        _latestMediaPlaying = isMediaPlaying;

        EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;
        DormancyTickResult res = _dormancyTracker.EvaluateSampleWithWallJump(
            userIdleDuration,
            wallStep,
            monoStep,
            currentState,
            nowUtc,
            isMediaPlaying);
        if (res.ShouldShowWakeUpGate)
        {
            Dispatcher.BeginInvoke(ShowWakeUpIntentGateOnUiThread);
        }
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _dormancyTracker.OnSystemSuspendOrLock(DateTimeOffset.UtcNow);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;
            if (_dormancyTracker.OnSystemResumeOrUnlock(currentState, DateTimeOffset.UtcNow))
            {
                Dispatcher.BeginInvoke(ShowWakeUpIntentGateOnUiThread);
            }
        }
    }

    private void OnSystemSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _dormancyTracker.OnSystemSuspendOrLock(DateTimeOffset.UtcNow);
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;
            if (_dormancyTracker.OnSystemResumeOrUnlock(currentState, DateTimeOffset.UtcNow))
            {
                Dispatcher.BeginInvoke(ShowWakeUpIntentGateOnUiThread);
            }
        }
    }

    private void ShowWakeUpIntentGateOnUiThread()
    {
        if (_wakeUpGateOpen)
        {
            return;
        }

        EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;
        if (currentState != EnforcementState.Idle)
        {
            _dormancyTracker.ConfirmSessionModeSelected();
            return;
        }

        _wakeUpGateOpen = true;
        try
        {
            var gate = new WakeUpIntentGateWindow(_lastStatus?.DailySkipQuota);
            gate.ShowDialog();

            if (gate.Outcome == WakeUpGateOutcome.SkipForNow)
            {
                int reqMins = Math.Clamp(gate.SelectedSkipMinutes, DormancyStateTracker.MinSkipMinutes, DormancyStateTracker.MaxSkipMinutes);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                            new IpcRequestEnvelope(IpcCommandType.ConsumeWakeUpSkip, RequestedSkipMinutes: reqMins),
                            connectTimeoutMs: 3000).ConfigureAwait(false);
                        if (resp.Status is not null)
                        {
                            _lastStatus = resp.Status;
                        }
                        if (resp.Success)
                        {
                            int clamped = _dormancyTracker.ConfirmSkip(reqMins, DateTimeOffset.UtcNow);
                            _ = Dispatcher.BeginInvoke(() => _trayIcon.ShowToastNotification(
                                "Temporary Free Use Active",
                                $"Skipped for {clamped} minutes (0/1 daily skips remaining). Wake-Up Gate will return if still in IDLE."));
                        }
                        else
                        {
                            _ = Dispatcher.BeginInvoke(ShowWakeUpIntentGateOnUiThread);
                        }
                    }
                    catch
                    {
                        int clamped = _dormancyTracker.ConfirmSkip(reqMins, DateTimeOffset.UtcNow);
                        _ = Dispatcher.BeginInvoke(() => _trayIcon.ShowToastNotification(
                            "Temporary Free Use Active",
                            $"Skipped for {clamped} minutes. Wake-Up Intent Gate will return if still in IDLE."));
                    }
                });
            }
            else
            {
                _dormancyTracker.ConfirmSessionModeSelected();
                string mode = gate.Outcome switch
                {
                    WakeUpGateOutcome.WorkMode => "work",
                    WakeUpGateOutcome.TimedGamingMode => "gaming",
                    _ => "study"
                };

                RestoreFromTray();
                _bridge.PostEvent("navigateToBuilder", new { mode });
            }
        }
        finally
        {
            _wakeUpGateOpen = false;
        }
    }

    public void RefreshMonitoredBrowsers()
    {
        try
        {
            BrowserDiscoveryResult result = _browserScanner.Discover();
            _browserUrlGuard.UpdateMonitoredBrowsers(result.AllMonitoredProcessNames);
            _monitoredBrowserCount = result.AllMonitoredProcessNames.Count;
            _detectedBrowserCount = result.DynamicallyDiscoveredBrowsers.Count;
            _detectedBrowserNames = result.DynamicallyDiscoveredBrowsers;
        }
        catch
        {
        }
    }

    private static string FormatDurationHhMmSs(TimeSpan ts)
    {
        if (ts <= TimeSpan.Zero) return "00:00:00";
        int hours = (int)ts.TotalHours;
        return $"{hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
