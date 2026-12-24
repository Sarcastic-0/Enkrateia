using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Enkrateia.Core.DomainParsing;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Enkrateia.Core.Updating;
using Enkrateia.Platform.Linux.Desktop;
using Enkrateia.Platform.Linux.Ipc;
using Photino.NET;

namespace Enkrateia.UI.Linux;

/// <summary>
/// Native lightweight Linux desktop UI hosting Enkrateia's shared offline Antigravity WebUI inside Photino.NET (WebKitGTK),
/// communicating with the privileged Enkrateia.Daemon over /run/enkrateia/enkrateia.sock.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly UnixDomainSocketIpcClient IpcClient = new(
        Environment.GetEnvironmentVariable("ENKRATEIA_SOCKET_PATH") ?? UnixDomainSocketIpcServer.DefaultSocketPath);

    private static readonly DormancyStateTracker DormancyTracker = new();
    private static readonly LinuxDesktopMonitor DesktopMonitor = new();
    private static readonly object UsageLock = new();
    private static readonly object WebMessageSendLock = new();
    private static readonly Dictionary<string, (string Display, int Seconds)> PendingUsage = new(StringComparer.OrdinalIgnoreCase);

    private static volatile bool _windowClosing;

    private static long _lastAlertSeq = -1;
    private static ServiceStatusDto? _lastStatus;
    private static bool _connected;
    private static bool _startupGateEvaluated;
    private static bool _launchedOnAutostart;
    private static DateTimeOffset _lastSampleWallUtc = DateTimeOffset.UtcNow;
    private static long _lastSampleMonoMs = Environment.TickCount64;
    private static int _latestIdleSeconds;
    private static bool _latestMediaPlaying;
    private static string? _lastCheckedLinuxTitleKey;

    [STAThread]
    public static void Main(string[] args)
    {
        _launchedOnAutostart = args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        string indexPath = Path.Combine(AppContext.BaseDirectory, "WebUI", "index.html");
        string iconPath = Path.Combine(AppContext.BaseDirectory, "WebUI", "enkrateia-logo.png");

        var window = new PhotinoWindow()
            .SetTitle("Enkrateia — Strict Focus & Dopamine Break Enforcer")
            .SetUseOsDefaultSize(false)
            .SetSize(1220, 800)
            .Center()
            .SetResizable(true)
            .SetContextMenuEnabled(false)
            .SetDevToolsEnabled(false);

        if (File.Exists(iconPath))
        {
            window.SetIconFile(iconPath);
        }

        window.RegisterWebMessageReceivedHandler((sender, rawMessage) =>
        {
            if (sender is PhotinoWindow w)
            {
                // Return immediately to the GTK/Photino UI thread; run all JSON/IPC/dialog work off-thread.
                _ = Task.Run(() => HandleWebMessageAsync(w, rawMessage));
            }
        });

        using var pollCts = new CancellationTokenSource();
        _ = Task.Run(() => PollDaemonLoopAsync(window, pollCts.Token));
        _ = Task.Run(() => RunDesktopActivityAndDormancyLoopAsync(window, pollCts.Token));

        window.Load(indexPath);
        window.WaitForClose();
        _windowClosing = true;
        pollCts.Cancel();
    }

    private static async Task RunDesktopActivityAndDormancyLoopAsync(PhotinoWindow window, CancellationToken ct)
    {
        int secondsSinceFlush = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
                long nowMono = Environment.TickCount64;
                TimeSpan wallStep = nowUtc - _lastSampleWallUtc;
                TimeSpan monoStep = TimeSpan.FromMilliseconds(Math.Max(0, nowMono - _lastSampleMonoMs));
                _lastSampleWallUtc = nowUtc;
                _lastSampleMonoMs = nowMono;

                TimeSpan idle = DesktopMonitor.GetUserIdleDuration();
                // Only probe pactl/wpctl when the user has actually paused input (>=10s), avoiding 1Hz process forks during active clicks.
                bool isMediaPlaying = DormancyTracker.Settings.PauseIdleDuringMediaPlayback &&
                                      idle >= TimeSpan.FromSeconds(10) &&
                                      DesktopMonitor.IsMediaPlaying();
                _latestIdleSeconds = (int)Math.Max(0, idle.TotalSeconds);
                _latestMediaPlaying = isMediaPlaying;
                EnforcementState currentState = _lastStatus?.State ?? EnforcementState.Idle;

                DormancyTickResult res = DormancyTracker.EvaluateSampleWithWallJump(
                    idle,
                    wallStep,
                    monoStep,
                    currentState,
                    nowUtc,
                    isMediaPlaying);

                if (res.ShouldShowWakeUpGate)
                {
                    TriggerLinuxWakeUpGate(window);
                }

                // Passive foreground usage tracking (pauses after 3m AFK, identical to Windows)
                if (idle < TimeSpan.FromMinutes(3))
                {
                    (string? exe, string? display) = DesktopMonitor.CaptureForegroundApp();
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        lock (UsageLock)
                        {
                            if (PendingUsage.TryGetValue(exe, out var prev))
                                PendingUsage[exe] = (display ?? exe, prev.Seconds + 1);
                            else
                                PendingUsage[exe] = (display ?? exe, 1);
                        }
                    }

                    // Linux Browser Window-Title Fallback Guard (catches portable / UIA-disabled browsers)
                    (string? winId, string? winTitle) = DesktopMonitor.CaptureForegroundWindowTitle();
                    if (!string.IsNullOrWhiteSpace(winId) &&
                        !string.IsNullOrWhiteSpace(winTitle) &&
                        DomainSuffixMatcher.IsLikelyBrowserWindowTitle(winTitle))
                    {
                        string titleKey = winId + "|" + winTitle;
                        if (!string.Equals(titleKey, _lastCheckedLinuxTitleKey, StringComparison.Ordinal))
                        {
                            _lastCheckedLinuxTitleKey = titleKey;
                            try
                            {
                                IpcResponseEnvelope chk = await IpcClient.SendAsync(
                                    new IpcRequestEnvelope(IpcCommandType.CheckWindowTitleBlocked, WindowTitleToCheck: winTitle),
                                    connectTimeoutMs: 1000,
                                    cancellationToken: ct).ConfigureAwait(false);
                                if (chk.Success && chk.DomainLookup is { IsBlocked: true } hit)
                                {
                                    _lastCheckedLinuxTitleKey = null;
                                    if (DesktopMonitor.TryCloseActiveTabForWindow(winId))
                                    {
                                        SendLinuxDesktopNotification(
                                            "Blocked by Enkrateia (24/7 Shield)",
                                            $"Closed restricted tab: {hit.NormalizedDomain}");
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                secondsSinceFlush++;
                if (secondsSinceFlush >= 30)
                {
                    secondsSinceFlush = 0;
                    await FlushLinuxUsageAsync(ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task FlushLinuxUsageAsync(CancellationToken ct)
    {
        AppUsageDelta[] deltas;
        lock (UsageLock)
        {
            if (PendingUsage.Count == 0) return;
            deltas = PendingUsage.Select(kvp => new AppUsageDelta(kvp.Key, kvp.Value.Display, kvp.Value.Seconds)).ToArray();
            PendingUsage.Clear();
        }

        string today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            await IpcClient.SendAsync(
                new IpcRequestEnvelope(IpcCommandType.RecordUsageBatch, UsageBatch: new UsageBatchSubmission(today, deltas)),
                connectTimeoutMs: 1500,
                cancellationToken: ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void TriggerLinuxWakeUpGate(PhotinoWindow window)
    {
        try
        {
            window.SetMinimized(false);
            window.SetTopMost(true);
            PostEvent(window, "showWakeUpGate", new
            {
                minSkipMinutes = DormancyStateTracker.MinSkipMinutes,
                maxSkipMinutes = DormancyStateTracker.MaxSkipMinutes,
                dailySkipQuota = _lastStatus?.DailySkipQuota
            });
        }
        catch
        {
        }
    }

    private static async Task PollDaemonLoopAsync(PhotinoWindow window, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                IpcResponseEnvelope resp = await IpcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.GetStatus),
                    connectTimeoutMs: 1200,
                    cancellationToken: ct).ConfigureAwait(false);

                _connected = resp.Success && resp.Status is not null;
                if (resp.Status is not null)
                {
                    _lastStatus = resp.Status;
                    if (resp.Status.WakeUpGateSettings is not null)
                    {
                        DormancyTracker.ApplySettings(resp.Status.WakeUpGateSettings);
                    }
                    else
                    {
                        DormancyTracker.DormancyThresholdMinutes = resp.Status.WakeUpDormancyMinutes;
                    }

                    if (!_startupGateEvaluated && _launchedOnAutostart)
                    {
                        _startupGateEvaluated = true;
                        if (DormancyTracker.EvaluateStartupTrigger(resp.Status.State))
                        {
                            TriggerLinuxWakeUpGate(window);
                        }
                    }

                    if (_lastAlertSeq >= 0 && resp.Status.LastAlertSequenceId > _lastAlertSeq && !string.IsNullOrWhiteSpace(resp.Status.LastAlertMessage))
                    {
                        bool isWarning = resp.Status.LastAlertKind is UserAlertKind.BreakWarningFiveMinutes or UserAlertKind.BreakWarningOneMinute;
                        SendLinuxDesktopNotification(
                            isWarning ? "Enkrateia — Break Ending Warning" : "Enkrateia",
                            resp.Status.LastAlertMessage,
                            playChime: isWarning);
                    }
                    _lastAlertSeq = resp.Status.LastAlertSequenceId;
                }
            }
            catch
            {
                _connected = false;
            }

            PostEvent(window, "stateUpdate", BuildStatePayload());
        }
    }

    private static object BuildStatePayload() =>
        new
        {
            connected = _connected,
            status = _lastStatus,
            browserGuard = new
            {
                monitoredCount = 0,
                detectedCount = 0,
                detectedList = Array.Empty<string>()
            },
            idleTelemetry = new
            {
                idleSeconds = _latestIdleSeconds,
                isMediaPlaying = _latestMediaPlaying,
                phase = DormancyTracker.CurrentPhase.ToString()
            }
        };

    private static void SafeSendWebMessage(PhotinoWindow window, string json)
    {
        if (_windowClosing) return;
        lock (WebMessageSendLock)
        {
            if (_windowClosing) return;
            try
            {
                window.SendWebMessage(json);
            }
            catch
            {
            }
        }
    }

    private static void PostEvent(PhotinoWindow window, string type, object payload)
    {
        try
        {
            string json = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
            SafeSendWebMessage(window, json);
        }
        catch
        {
        }
    }

    private static async Task HandleWebMessageAsync(PhotinoWindow window, string rawMessage)
    {
        string? requestId = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawMessage);
            JsonElement root = doc.RootElement;
            requestId = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
            string action = root.TryGetProperty("action", out JsonElement actEl) ? (actEl.GetString() ?? string.Empty) : string.Empty;
            JsonElement payload = root.TryGetProperty("payload", out JsonElement pEl) ? pEl : default;

            object? data = await DispatchAsync(window, action, payload).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(requestId))
            {
                SafeSendWebMessage(window, JsonSerializer.Serialize(new { type = "rpcResponse", id = requestId, ok = true, data, error = (string?)null }, JsonOptions));
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(requestId))
            {
                SafeSendWebMessage(window, JsonSerializer.Serialize(new { type = "rpcResponse", id = requestId, ok = false, data = (object?)null, error = ex.Message }, JsonOptions));
            }
        }
    }

    private static async Task<object?> DispatchAsync(PhotinoWindow window, string action, JsonElement payload)
    {
        switch (action)
        {
            case "window.minimize":
                window.SetMinimized(true);
                return new { done = true };

            case "window.toggleMaximize":
                window.SetMaximized(!window.Maximized);
                return new { isMaximized = window.Maximized };

            case "window.closeToTray":
                window.Close();
                return new { done = true };

            case "window.startDrag":
            case "window.openWizard":
                return new { done = true };

            case "window.previewWakeUpGate":
                if ((_lastStatus?.State ?? EnforcementState.Idle) == EnforcementState.Idle)
                {
                    TriggerLinuxWakeUpGate(window);
                }
                return new { done = true };

            case "gate.resolve":
            {
                string choice = payload.TryGetProperty("choice", out JsonElement cEl) ? (cEl.GetString() ?? "study") : "study";
                window.SetTopMost(false);
                if (choice.Equals("skip", StringComparison.OrdinalIgnoreCase))
                {
                    int reqMins = payload.TryGetProperty("skipMinutes", out JsonElement sEl) ? sEl.GetInt32() : 30;
                    IpcResponseEnvelope skipResp = await IpcClient.SendAsync(
                        new IpcRequestEnvelope(IpcCommandType.ConsumeWakeUpSkip, RequestedSkipMinutes: reqMins),
                        connectTimeoutMs: 3000).ConfigureAwait(false);
                    if (skipResp.Status is not null) _lastStatus = skipResp.Status;
                    if (!skipResp.Success)
                    {
                        window.SetTopMost(true);
                        PostEvent(window, "showWakeUpGate", new
                        {
                            minSkipMinutes = DormancyStateTracker.MinSkipMinutes,
                            maxSkipMinutes = DormancyStateTracker.MaxSkipMinutes,
                            dailySkipQuota = _lastStatus?.DailySkipQuota
                        });
                        throw new InvalidOperationException(skipResp.ErrorMessage ?? "Daily skip already used — choose Study, Work, or Timed Gaming to continue.");
                    }

                    int clamped = DormancyTracker.ConfirmSkip(reqMins, DateTimeOffset.UtcNow);
                    SendLinuxDesktopNotification("Temporary Free Use Active", $"Skipped for {clamped} minutes (0/1 daily skips remaining). Wake-Up Gate will return if still in IDLE.");
                    return new { clampedSkipMinutes = clamped, status = _lastStatus };
                }

                DormancyTracker.ConfirmSessionModeSelected();
                PostEvent(window, "navigateToBuilder", new { mode = choice });
                return new { mode = choice };
            }

            case "updater.downloadAndInstall":
            {
                string downloadUrl = payload.GetProperty("downloadUrl").GetString() ?? string.Empty;
                if (!GitHubReleaseUpdater.IsTrustedReleaseDownloadUrl(downloadUrl))
                {
                    throw new InvalidOperationException("Valid HTTPS GitHub release .tar.gz URL is required.");
                }

                if ((_lastStatus?.State ?? EnforcementState.Idle) != EnforcementState.Idle)
                {
                    throw new InvalidOperationException("Updates can only be installed while Enkrateia is in IDLE.");
                }

                await DownloadAndLaunchLinuxUpdateAsync(window, downloadUrl).ConfigureAwait(false);
                return new { started = true };
            }

            case "window.openPermanentFolder":
                OpenXdg(_lastStatus?.PermanentBlocklistsFolderPath ?? "/var/lib/enkrateia/blocklists/permanent");
                return new { done = true };

            case "window.openExternalUrl":
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("url", out JsonElement u))
                {
                    string? ext = u.GetString();
                    if (ext is not null &&
                        (ext.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || ext.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                    {
                        OpenXdg(ext);
                    }
                }
                return new { done = true };

            case "dialog.pickExe":
                return PickLinuxExecutableDialog();

            case "ipc.addAppRule":
            {
                string tierStr = payload.GetProperty("tier").GetString() ?? "study";
                AppCategoryTier tier = tierStr.ToLowerInvariant() switch
                {
                    "work" or "workwhitelist" => AppCategoryTier.WorkWhitelist,
                    "game" or "games" => AppCategoryTier.Game,
                    "social" or "socialentertainment" => AppCategoryTier.SocialEntertainment,
                    _ => AppCategoryTier.StudyWhitelist
                };
                string displayName = payload.GetProperty("displayName").GetString() ?? string.Empty;
                string exeName = payload.GetProperty("executableName").GetString() ?? string.Empty;
                string? exePath = payload.TryGetProperty("executablePath", out JsonElement ep) ? ep.GetString() : null;
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(
                    IpcCommandType.UpsertAppRule,
                    AppRuleToUpsert: new UpsertAppRuleRequest(tier, displayName, exeName, exePath))).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Failed to add app rule.");
                return new { appRules = r.AppRules ?? [] };
            }

            case "ipc.classifyPendingApp":
            {
                long knownAppId = payload.GetProperty("knownAppId").GetInt64();
                bool ignore = payload.TryGetProperty("ignore", out JsonElement ig) && ig.GetBoolean();
                AppCategoryTier? tier = ignore ? null : (payload.GetProperty("targetTier").GetString() ?? "").ToLowerInvariant() switch
                {
                    "work" or "workwhitelist" => AppCategoryTier.WorkWhitelist,
                    "game" or "games" => AppCategoryTier.Game,
                    "social" or "socialentertainment" => AppCategoryTier.SocialEntertainment,
                    _ => AppCategoryTier.StudyWhitelist
                };
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(
                    IpcCommandType.ClassifyPendingApp,
                    ClassifyPendingApp: new ClassifyPendingAppRequest(knownAppId, tier, ignore))).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Could not classify app.");
                return new { pendingNewApps = r.PendingNewApps ?? [], appRules = r.AppRules ?? [] };
            }

            case "ipc.scanNewInstalls":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ScanNewInstallsNow), 8000).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Scan failed.");
                return new { pendingNewApps = r.PendingNewApps ?? [], appRules = r.AppRules ?? [] };
            }

            case "ipc.getStatus":
                return BuildStatePayload();

            case "ipc.getRules":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetRules)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Failed to load rules.");
                return new { appRules = r.AppRules ?? [], domainRules = r.DomainRules ?? [] };
            }

            case "ipc.checkDomain":
            {
                string raw = payload.TryGetProperty("domain", out JsonElement dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.CheckDomainBlocked, RawDomainOrUrlToCheck: raw)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Domain check failed.");
                return new { lookup = r.DomainLookup };
            }

            case "ipc.startSession":
            {
                string modeStr = payload.TryGetProperty("mode", out JsonElement mEl) ? (mEl.GetString() ?? "study") : "study";
                SessionMode mode = modeStr.ToLowerInvariant() switch
                {
                    "work" => SessionMode.Work,
                    "gaming" => SessionMode.Gaming,
                    _ => SessionMode.Study
                };
                int graceMin = payload.TryGetProperty("valorantGraceMinutes", out JsonElement gEl) ? Math.Clamp(gEl.GetInt32(), 5, 120) : 45;
                var blocks = new List<SessionBlock>();
                if (payload.TryGetProperty("blocks", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        string ks = item.TryGetProperty("kind", out JsonElement k) ? (k.GetString() ?? "study") : "study";
                        int mins = item.TryGetProperty("minutes", out JsonElement m) ? Math.Clamp(m.GetInt32(), 1, 480) : 30;
                        SessionBlockKind kind = ks.Equals("dopamineBreak", StringComparison.OrdinalIgnoreCase) || ks.Equals("break", StringComparison.OrdinalIgnoreCase)
                            ? SessionBlockKind.DopamineBreak
                            : SessionBlockKind.Study;
                        blocks.Add(new SessionBlock(idx++, kind, TimeSpan.FromMinutes(mins)));
                    }
                }
                var plan = new SessionPlan(blocks, TimeSpan.FromMinutes(graceMin), mode: mode);
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.StartSession, SessionPlan: plan)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Could not start session.");
                return new { status = r.Status };
            }

            case "ipc.addDomainRule":
            {
                string dom = payload.GetProperty("domain").GetString() ?? string.Empty;
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.UpsertDomainRule, DomainRuleToUpsert: new UpsertDomainRuleRequest(AppCategoryTier.SocialEntertainment, dom, "Social"))).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Failed to add domain.");
                return new { domainRules = r.DomainRules ?? [] };
            }

            case "ipc.deleteDomainRule":
            {
                long id = payload.GetProperty("id").GetInt64();
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.DeleteDomainRule, RuleIdToDelete: id)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Failed to delete domain.");
                return new { domainRules = r.DomainRules ?? [] };
            }

            case "ipc.deleteAppRule":
            {
                long id = payload.GetProperty("id").GetInt64();
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.DeleteAppRule, RuleIdToDelete: id)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Failed to delete app.");
                return new { appRules = r.AppRules ?? [] };
            }

            case "ipc.scanGames":
            {
                IpcResponseEnvelope scan = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ScanInstalledGames), 8000).ConfigureAwait(false);
                int added = 0;
                if (scan.Success && scan.DetectedGames is not null)
                {
                    foreach (DetectedGame g in scan.DetectedGames)
                    {
                        IpcResponseEnvelope up = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.UpsertAppRule, AppRuleToUpsert: new UpsertAppRuleRequest(AppCategoryTier.Game, g.DisplayName, g.ExecutableName, g.ExecutablePath, g.PlatformSource))).ConfigureAwait(false);
                        if (up.Success) added++;
                    }
                }
                IpcResponseEnvelope rules = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetRules)).ConfigureAwait(false);
                return new { detectedCount = scan.DetectedGames?.Count ?? 0, addedCount = added, appRules = rules.AppRules ?? [] };
            }

            case "ipc.reloadPermanent":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ReloadPermanentBlocklist), 8000).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? "Reload failed.");
                return new { status = r.Status };
            }

            case "ipc.getPendingNewApps":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetPendingNewApps)).ConfigureAwait(false);
                return new { pendingNewApps = r.PendingNewApps ?? [] };
            }

            case "ipc.getUsageAnalytics":
            {
                int days = payload.TryGetProperty("periodDays", out JsonElement pd) ? pd.GetInt32() : 1;
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetUsageAnalytics, AnalyticsPeriodDays: days)).ConfigureAwait(false);
                return new { analytics = r.UsageAnalytics };
            }

            case "ipc.setMaintenanceInterval":
            {
                int days = payload.GetProperty("intervalDays").GetInt32();
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.SetMaintenanceInterval, MaintenanceIntervalDays: days)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { status = r.Status };
            }

            case "ipc.runMaintenanceNow":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.RunMaintenanceNow), 10000).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { report = r.MaintenanceReport, status = r.Status };
            }

            case "ipc.runSelfHealDiagnostics":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.RunSelfHealDiagnostics), 12000).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { report = r.DiagnosticsReport, status = r.Status };
            }

            case "ipc.setWakeUpDormancy":
            {
                int mins = payload.GetProperty("minutes").GetInt32();
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.SetWakeUpDormancyMinutes, WakeUpDormancyMinutes: mins)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { status = r.Status };
            }

            case "ipc.setWakeUpGateSettings":
            {
                int mins = payload.TryGetProperty("inactivityThresholdMinutes", out JsonElement mEl) ? mEl.GetInt32() : 60;
                bool onStartup = !payload.TryGetProperty("triggerOnStartup", out JsonElement sEl) || sEl.GetBoolean();
                bool onSleep = !payload.TryGetProperty("triggerOnSleepResume", out JsonElement slEl) || slEl.GetBoolean();
                bool onIdle = !payload.TryGetProperty("triggerOnInactivity", out JsonElement iEl) || iEl.GetBoolean();
                bool pauseMedia = !payload.TryGetProperty("pauseIdleDuringMediaPlayback", out JsonElement pEl) || pEl.GetBoolean();

                var settings = new WakeUpGateSettings(mins, onStartup, onSleep, onIdle, pauseMedia);
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.SetWakeUpGateSettings, WakeUpGateSettings: settings)).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { status = r.Status };
            }

            case "ipc.checkForUpdates":
            {
                IpcResponseEnvelope r = await IpcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.CheckForUpdates), 12000).ConfigureAwait(false);
                if (!r.Success) throw new InvalidOperationException(r.ErrorMessage);
                return new { updateCheck = r.UpdateCheck };
            }

            default:
                throw new InvalidOperationException($"Unsupported Linux UI action: {action}");
        }
    }

    private static async Task DownloadAndLaunchLinuxUpdateAsync(PhotinoWindow window, string downloadUrl)
    {
        // Private per-user staging dir (0700) so no other local user can swap the tarball before the root updater runs.
        string tempDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "enkrateia-update");
        Directory.CreateDirectory(tempDir);
        if (OperatingSystem.IsLinux()) try { File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        string tarPath = Path.Combine(tempDir, "enkrateia-linux.tar.gz");

        PostEvent(window, "updateDownloadProgress", new { percent = 5, status = "Connecting to GitHub Releases..." });

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Enkrateia", GitHubReleaseUpdater.CurrentAppVersion));

        using (HttpResponseMessage response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using Stream remote = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            await using FileStream local = new(tarPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buf = new byte[81920];
            long done = 0;
            int lastPct = 5;
            int read;
            while ((read = await remote.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                await local.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false);
                done += read;
                int pct = total.HasValue && total.Value > 0 ? Math.Clamp((int)((done * 85L) / total.Value) + 5, 5, 92) : Math.Min(88, lastPct + 2);
                if (pct > lastPct)
                {
                    lastPct = pct;
                    PostEvent(window, "updateDownloadProgress", new { percent = pct, status = $"Downloading Linux release ({done / 1024.0 / 1024.0:F1} MB)..." });
                }
            }
        }

        string scriptPath = File.Exists("/opt/enkrateia/scripts/linux/update-enkrateia.sh")
            ? "/opt/enkrateia/scripts/linux/update-enkrateia.sh"
            : Path.Combine(AppContext.BaseDirectory, "scripts", "linux", "update-enkrateia.sh");

        PostEvent(window, "updateDownloadProgress", new { percent = 100, status = "Launching privileged Linux updater (/var/lib/enkrateia/ preserved)..." });
        Process.Start(new ProcessStartInfo
        {
            FileName = "pkexec",
            ArgumentList = { "bash", scriptPath, "--local-tarball", tarPath },
            UseShellExecute = false
        });
    }

    private static void SendLinuxDesktopNotification(string title, string body, bool playChime = false)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = "notify-send", UseShellExecute = false };
            if (playChime)
            {
                psi.ArgumentList.Add("-u");
                psi.ArgumentList.Add("critical");
            }
            psi.ArgumentList.Add(title);
            psi.ArgumentList.Add(body);
            Process.Start(psi);

            if (playChime)
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "paplay",
                        ArgumentList = { "/usr/share/sounds/freedesktop/stereo/bell.oga" },
                        UseShellExecute = false
                    });
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static object PickLinuxExecutableDialog()
    {
        string? picked = TryRunFilePicker("zenity", "--file-selection", "--title=Select Application Executable")
                         ?? TryRunFilePicker("kdialog", "--getopenfilename", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
        {
            return new { cancelled = true };
        }

        string exeName = Path.GetFileName(picked);
        string displayName = Path.GetFileNameWithoutExtension(picked);
        return new { cancelled = false, displayName, executableName = exeName, executablePath = picked };
    }

    private static string? TryRunFilePicker(string command, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = command, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using Process? p = Process.Start(psi);
            if (p is null) return null;
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(60000);
            return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OpenXdg(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "xdg-open", ArgumentList = { target }, UseShellExecute = false });
        }
        catch
        {
        }
    }
}
