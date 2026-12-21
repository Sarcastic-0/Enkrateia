using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.Core.Updating;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Enkrateia.UI.Web;

/// <summary>
/// Bidirectional JSON RPC + event bridge between the embedded offline WebView2 UI (enkrateia.local)
/// and the native WPF host (NamedPipeIpcClient, Win32 window chrome, native file picker, tray &amp; guards).
/// </summary>
public sealed class WebUiBridge
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly MainWindow _window;
    private readonly NamedPipeIpcClient _ipcClient;
    private CoreWebView2? _webView;

    public WebUiBridge(MainWindow window, NamedPipeIpcClient ipcClient)
    {
        _window = window;
        _ipcClient = ipcClient;
    }

    public void Attach(CoreWebView2 coreWebView)
    {
        _webView = coreWebView;
        _webView.WebMessageReceived += OnWebMessageReceived;
    }

    public void PostEvent(string eventType, object payload)
    {
        if (_webView is null)
        {
            return;
        }

        string json = JsonSerializer.Serialize(new { type = eventType, payload }, JsonOptions);
        _window.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                _webView?.PostWebMessageAsJson(json);
            }
            catch
            {
            }
        });
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? requestId = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = doc.RootElement;

            requestId = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
            string action = root.TryGetProperty("action", out JsonElement actEl) ? (actEl.GetString() ?? string.Empty) : string.Empty;
            JsonElement payload = root.TryGetProperty("payload", out JsonElement pEl) ? pEl : default;

            object? result = await DispatchAsync(action, payload);
            if (!string.IsNullOrEmpty(requestId))
            {
                PostRpcResponse(requestId, ok: true, data: result, error: null);
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(requestId))
            {
                PostRpcResponse(requestId, ok: false, data: null, error: ex.Message);
            }
        }
    }

    private void PostRpcResponse(string id, bool ok, object? data, string? error)
    {
        if (_webView is null) return;
        string json = JsonSerializer.Serialize(new { type = "rpcResponse", id, ok, data, error }, JsonOptions);
        _window.Dispatcher.BeginInvoke(() =>
        {
            try { _webView?.PostWebMessageAsJson(json); } catch { }
        });
    }

    private async Task<object?> DispatchAsync(string action, JsonElement payload)
    {
        switch (action)
        {
            // ---- Native Window Chrome Controls ----
            case "window.minimize":
                _window.WindowState = WindowState.Minimized;
                return new { done = true };

            case "window.toggleMaximize":
                _window.WindowState = _window.WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized;
                return new { isMaximized = _window.WindowState == WindowState.Maximized };

            case "window.closeToTray":
                _window.HideToTrayWithToast();
                return new { done = true };

            case "window.startDrag":
                try
                {
                    if (_window.WindowState == WindowState.Maximized)
                    {
                        _window.WindowState = WindowState.Normal;
                    }
                    _window.DragMove();
                }
                catch { }
                return new { done = true };

            case "window.openWizard":
                _window.OpenSetupWizardDialog();
                return new { done = true };

            case "window.openPermanentFolder":
                _window.OpenPermanentBlocklistsFolder();
                return new { done = true };

            case "window.previewWakeUpGate":
                _window.PreviewWakeUpIntentGate();
                return new { done = true };

            case "window.openExternalUrl":
            {
                string? url = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url) &&
                    (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                {
                    Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                }
                return new { done = true };
            }

            case "dialog.pickExe":
            {
                var dlg = new OpenFileDialog
                {
                    Title = "Select Application Executable",
                    Filter = "Executable Files (*.exe)|*.exe|All Files (*.*)|*.*",
                    CheckFileExists = true
                };
                if (dlg.ShowDialog(_window) != true)
                {
                    return new { cancelled = true };
                }
                string exeName = Path.GetFileName(dlg.FileName);
                string displayName = Path.GetFileNameWithoutExtension(dlg.FileName);
                return new { cancelled = false, displayName, executableName = exeName, executablePath = dlg.FileName };
            }

            // ---- Named Pipe IPC Commands ----
            case "ipc.getStatus":
            {
                await _window.PollServiceStatusNowAsync();
                return _window.BuildStatePushPayload();
            }

            case "ipc.getRules":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetRules), connectTimeoutMs: 2500);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to load rules.");
                _window.SyncSessionDomainsToGuard(resp.DomainRules);
                return new { appRules = resp.AppRules ?? [], domainRules = resp.DomainRules ?? [] };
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

                if (payload.TryGetProperty("blocks", out JsonElement bArr) && bArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (JsonElement item in bArr.EnumerateArray())
                    {
                        string kindStr = item.TryGetProperty("kind", out JsonElement kEl) ? (kEl.GetString() ?? "study") : "study";
                        int mins = item.TryGetProperty("minutes", out JsonElement minEl) ? Math.Clamp(minEl.GetInt32(), 1, 480) : 30;
                        SessionBlockKind kind = kindStr.Equals("dopamineBreak", StringComparison.OrdinalIgnoreCase) ||
                                                kindStr.Equals("break", StringComparison.OrdinalIgnoreCase) ||
                                                kindStr.Equals("gaming", StringComparison.OrdinalIgnoreCase)
                            ? SessionBlockKind.DopamineBreak
                            : SessionBlockKind.Study;
                        blocks.Add(new SessionBlock(idx++, kind, TimeSpan.FromMinutes(mins)));
                    }
                }

                if (blocks.Count == 0)
                {
                    throw new InvalidOperationException("At least one session block is required.");
                }

                var plan = new SessionPlan(blocks, TimeSpan.FromMinutes(graceMin), mode: mode);
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.StartSession, SessionPlan: plan),
                    connectTimeoutMs: 4000);

                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Could not start session.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.addAppRule":
            {
                AppCategoryTier tier = ParseTier(payload.GetProperty("tier").GetString());
                string displayName = payload.GetProperty("displayName").GetString() ?? string.Empty;
                string exeName = payload.GetProperty("executableName").GetString() ?? string.Empty;
                string? exePath = payload.TryGetProperty("executablePath", out JsonElement ep) ? ep.GetString() : null;

                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.UpsertAppRule, AppRuleToUpsert: new UpsertAppRuleRequest(tier, displayName, exeName, exePath)));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to add app rule.");
                return new { appRules = resp.AppRules ?? [] };
            }

            case "ipc.deleteAppRule":
            {
                long id = payload.GetProperty("id").GetInt64();
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.DeleteAppRule, RuleIdToDelete: id));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to remove app rule.");
                return new { appRules = resp.AppRules ?? [] };
            }

            case "ipc.addDomainRule":
            {
                string rawDomain = payload.GetProperty("domain").GetString() ?? string.Empty;
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.UpsertDomainRule, DomainRuleToUpsert: new UpsertDomainRuleRequest(AppCategoryTier.SocialEntertainment, rawDomain, "Social")));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to add domain rule.");
                _window.SyncSessionDomainsToGuard(resp.DomainRules);
                return new { domainRules = resp.DomainRules ?? [] };
            }

            case "ipc.deleteDomainRule":
            {
                long id = payload.GetProperty("id").GetInt64();
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.DeleteDomainRule, RuleIdToDelete: id));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to remove domain rule.");
                _window.SyncSessionDomainsToGuard(resp.DomainRules);
                return new { domainRules = resp.DomainRules ?? [] };
            }

            case "ipc.scanGames":
            {
                IpcResponseEnvelope scanResp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ScanInstalledGames), connectTimeoutMs: 8000);
                if (!scanResp.Success) throw new InvalidOperationException(scanResp.ErrorMessage ?? "Game scan failed.");
                int added = 0;
                if (scanResp.DetectedGames is not null)
                {
                    foreach (DetectedGame g in scanResp.DetectedGames)
                    {
                        IpcResponseEnvelope up = await _ipcClient.SendAsync(new IpcRequestEnvelope(
                            IpcCommandType.UpsertAppRule,
                            AppRuleToUpsert: new UpsertAppRuleRequest(AppCategoryTier.Game, g.DisplayName, g.ExecutableName, g.ExecutablePath, g.PlatformSource)));
                        if (up.Success) added++;
                    }
                }
                IpcResponseEnvelope rulesResp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetRules), connectTimeoutMs: 2500);
                return new { detectedCount = scanResp.DetectedGames?.Count ?? 0, addedCount = added, appRules = rulesResp.AppRules ?? [] };
            }

            case "ipc.reloadPermanent":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ReloadPermanentBlocklist), connectTimeoutMs: 8000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Reload failed.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.getPendingNewApps":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetPendingNewApps), connectTimeoutMs: 2500);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to load pending apps.");
                return new { pendingNewApps = resp.PendingNewApps ?? [] };
            }

            case "ipc.classifyPendingApp":
            {
                long knownAppId = payload.GetProperty("knownAppId").GetInt64();
                bool ignore = payload.TryGetProperty("ignore", out JsonElement ig) && ig.GetBoolean();
                AppCategoryTier? tier = ignore ? null : ParseTier(payload.GetProperty("targetTier").GetString());

                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(
                    IpcCommandType.ClassifyPendingApp,
                    ClassifyPendingApp: new ClassifyPendingAppRequest(knownAppId, tier, ignore)));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Could not classify app.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { pendingNewApps = resp.PendingNewApps ?? [], appRules = resp.AppRules ?? [] };
            }

            case "ipc.scanNewInstalls":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ScanNewInstallsNow), connectTimeoutMs: 8000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "New install scan failed.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                _window.RefreshMonitoredBrowsers();
                return new { pendingNewApps = resp.PendingNewApps ?? [], appRules = resp.AppRules ?? [] };
            }

            case "ipc.getUsageAnalytics":
            {
                int periodDays = payload.TryGetProperty("periodDays", out JsonElement pd) ? pd.GetInt32() : 1;
                await _window.FlushUsageTrackerNowAsync();
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.GetUsageAnalytics, AnalyticsPeriodDays: periodDays),
                    connectTimeoutMs: 2500);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to load analytics.");
                return new { analytics = resp.UsageAnalytics };
            }

            case "ipc.setMaintenanceInterval":
            {
                int intervalDays = payload.GetProperty("intervalDays").GetInt32();
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.SetMaintenanceInterval, MaintenanceIntervalDays: intervalDays));
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Failed to update maintenance interval.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.runMaintenanceNow":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.RunMaintenanceNow), connectTimeoutMs: 10000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Maintenance can only run in IDLE.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { report = resp.MaintenanceReport, status = resp.Status };
            }

            case "ipc.runSelfHealDiagnostics":
            {
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.RunSelfHealDiagnostics), connectTimeoutMs: 20000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Self-Heal diagnostics failed.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { report = resp.DiagnosticsReport, status = resp.Status };
            }

            case "ipc.setUpdateRepoUrl":
            {
                string repoUrl = payload.TryGetProperty("repoUrl", out JsonElement r) ? (r.GetString() ?? string.Empty) : string.Empty;
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.SetUpdateRepoUrl, UpdateRepoUrl: repoUrl),
                    connectTimeoutMs: 3000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Could not save repository URL.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.checkForUpdates":
            {
                string? repoUrl = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("repoUrl", out JsonElement r) ? r.GetString() : null;
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.CheckForUpdates, UpdateRepoUrl: string.IsNullOrWhiteSpace(repoUrl) ? null : repoUrl),
                    connectTimeoutMs: 12000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Update check failed.");
                return new { updateCheck = resp.UpdateCheck };
            }

            case "ipc.setWakeUpDormancy":
            {
                int mins = payload.GetProperty("minutes").GetInt32();
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.SetWakeUpDormancyMinutes, WakeUpDormancyMinutes: mins),
                    connectTimeoutMs: 3000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Could not update Wake-Up Gate threshold.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.setWakeUpGateSettings":
            {
                int mins = payload.TryGetProperty("inactivityThresholdMinutes", out JsonElement mEl) ? mEl.GetInt32() : 60;
                bool onStartup = !payload.TryGetProperty("triggerOnStartup", out JsonElement sEl) || sEl.GetBoolean();
                bool onSleep = !payload.TryGetProperty("triggerOnSleepResume", out JsonElement slEl) || slEl.GetBoolean();
                bool onIdle = !payload.TryGetProperty("triggerOnInactivity", out JsonElement iEl) || iEl.GetBoolean();
                bool pauseMedia = !payload.TryGetProperty("pauseIdleDuringMediaPlayback", out JsonElement pEl) || pEl.GetBoolean();

                var settings = new WakeUpGateSettings(mins, onStartup, onSleep, onIdle, pauseMedia);
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.SetWakeUpGateSettings, WakeUpGateSettings: settings),
                    connectTimeoutMs: 3000);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Could not save Wake-Up & Idle settings.");
                if (resp.Status is not null) _window.ApplyStatusSnapshot(resp.Status);
                return new { status = resp.Status };
            }

            case "ipc.checkDomain":
            {
                string raw = payload.TryGetProperty("domain", out JsonElement dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                    new IpcRequestEnvelope(IpcCommandType.CheckDomainBlocked, RawDomainOrUrlToCheck: raw),
                    connectTimeoutMs: 2500);
                if (!resp.Success) throw new InvalidOperationException(resp.ErrorMessage ?? "Domain check failed.");
                return new { lookup = resp.DomainLookup };
            }

            case "updater.downloadAndInstall":
            {
                string downloadUrl = payload.GetProperty("downloadUrl").GetString() ?? string.Empty;
                if (!GitHubReleaseUpdater.IsTrustedReleaseDownloadUrl(downloadUrl))
                {
                    throw new InvalidOperationException("Valid HTTPS GitHub release .zip URL is required.");
                }

                IpcResponseEnvelope stateResp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.GetStatus), connectTimeoutMs: 3000);
                if (stateResp.Status?.State != EnforcementState.Idle)
                {
                    throw new InvalidOperationException("Updates can only be installed while Enkrateia is in IDLE.");
                }

                await DownloadAndLaunchInPlaceUpdateAsync(downloadUrl);
                return new { started = true };
            }

            default:
                throw new InvalidOperationException($"Unknown bridge action: {action}");
        }
    }

    private async Task DownloadAndLaunchInPlaceUpdateAsync(string downloadUrl)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EnkrateiaUpdate");
        Directory.CreateDirectory(tempDir);
        string zipPath = Path.Combine(tempDir, "enkrateia-release.zip");

        PostEvent("updateDownloadProgress", new { percent = 5, status = "Connecting to GitHub Releases..." });

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Enkrateia", GitHubReleaseUpdater.CurrentAppVersion));

        using (HttpResponseMessage response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            long? totalBytes = response.Content.Headers.ContentLength;

            await using Stream remoteStream = await response.Content.ReadAsStreamAsync();
            await using FileStream localStream = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            long downloaded = 0;
            int lastPercent = 5;
            int read;
            while ((read = await remoteStream.ReadAsync(buffer)) > 0)
            {
                await localStream.WriteAsync(buffer.AsMemory(0, read));
                downloaded += read;
                int pct = totalBytes.HasValue && totalBytes.Value > 0
                    ? Math.Clamp((int)((downloaded * 85L) / totalBytes.Value) + 5, 5, 90)
                    : Math.Min(85, lastPercent + 2);
                if (pct > lastPercent)
                {
                    lastPercent = pct;
                    PostEvent("updateDownloadProgress", new { percent = pct, status = $"Downloading update ({downloaded / 1024.0 / 1024.0:F1} MB)..." });
                }
            }
        }

        PostEvent("updateDownloadProgress", new { percent = 94, status = "Verifying downloaded release archive..." });
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            bool hasServiceExe = archive.Entries.Any(e =>
                e.FullName.Equals("Enkrateia.Service.exe", StringComparison.OrdinalIgnoreCase));
            if (!hasServiceExe)
            {
                throw new InvalidOperationException("Downloaded archive is missing Enkrateia.Service.exe at root. Update aborted safely.");
            }
        }

        string scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "update-enkrateia.ps1");
        if (!File.Exists(scriptPath))
        {
            scriptPath = Path.Combine(@"C:\Program Files\Enkrateia\scripts", "update-enkrateia.ps1");
        }
        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException("Could not locate update-enkrateia.ps1 in installation folder.", scriptPath);
        }

        PostEvent("updateDownloadProgress", new { percent = 100, status = "Launching elevated in-place updater (C:\\ProgramData\\Enkrateia\\ preserved)..." });

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-ExecutionPolicy Bypass -File \"{scriptPath}\" -LocalZipPath \"{zipPath}\"",
            UseShellExecute = true,
            Verb = "runas"
        });
    }

    private static AppCategoryTier ParseTier(string? tierStr) =>
        (tierStr ?? string.Empty).ToLowerInvariant() switch
        {
            "study" or "studywhitelist" => AppCategoryTier.StudyWhitelist,
            "work" or "workwhitelist" => AppCategoryTier.WorkWhitelist,
            "game" or "games" => AppCategoryTier.Game,
            "social" or "socialentertainment" => AppCategoryTier.SocialEntertainment,
            _ => AppCategoryTier.StudyWhitelist
        };
}
