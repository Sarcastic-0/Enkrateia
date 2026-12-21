using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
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

    private static long _lastAlertSeq = -1;
    private static ServiceStatusDto? _lastStatus;
    private static bool _connected;

    [STAThread]
    public static void Main(string[] args)
    {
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
                _ = HandleWebMessageAsync(w, rawMessage);
            }
        });

        using var pollCts = new CancellationTokenSource();
        _ = Task.Run(() => PollDaemonLoopAsync(window, pollCts.Token));

        window.Load(indexPath);
        window.WaitForClose();
        pollCts.Cancel();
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
                    if (_lastAlertSeq >= 0 && resp.Status.LastAlertSequenceId > _lastAlertSeq && !string.IsNullOrWhiteSpace(resp.Status.LastAlertMessage))
                    {
                        SendLinuxDesktopNotification("Enkrateia", resp.Status.LastAlertMessage);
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
            }
        };

    private static void PostEvent(PhotinoWindow window, string type, object payload)
    {
        try
        {
            string json = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
            window.SendWebMessage(json);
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
                window.SendWebMessage(JsonSerializer.Serialize(new { type = "rpcResponse", id = requestId, ok = true, data, error = (string?)null }, JsonOptions));
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(requestId))
            {
                window.SendWebMessage(JsonSerializer.Serialize(new { type = "rpcResponse", id = requestId, ok = false, data = (object?)null, error = ex.Message }, JsonOptions));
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
            case "window.previewWakeUpGate":
                return new { done = true };

            case "window.openPermanentFolder":
                OpenXdg(_lastStatus?.PermanentBlocklistsFolderPath ?? "/var/lib/enkrateia/blocklists/permanent");
                return new { done = true };

            case "window.openExternalUrl":
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("url", out JsonElement u))
                {
                    OpenXdg(u.GetString());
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

    private static void SendLinuxDesktopNotification(string title, string body)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "notify-send",
                ArgumentList = { title, body },
                UseShellExecute = false
            });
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
            var psi = new ProcessStartInfo { FileName = command, RedirectStandardOutput = true, UseShellExecute = false };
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
