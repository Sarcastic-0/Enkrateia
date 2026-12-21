using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Enkrateia.Core.Ipc;
using Enkrateia.Core.Models;
using Enkrateia.UI.Styles;
using Microsoft.Win32;

namespace Enkrateia.UI.Windows;

public partial class SetupWizardWindow : Window
{
    private sealed class SelectableEntry
    {
        public required CheckBox CheckBox { get; init; }
        public UpsertAppRuleRequest? AppRule { get; init; }
        public UpsertDomainRuleRequest? DomainRule { get; init; }
    }

    private readonly NamedPipeIpcClient _ipcClient;
    private readonly string _permanentFolderPath;
    private readonly List<SelectableEntry> _studyEntries = [];
    private readonly List<SelectableEntry> _gameEntries = [];
    private readonly List<SelectableEntry> _socialEntries = [];

    public SetupWizardWindow(NamedPipeIpcClient ipcClient, ServiceStatusDto? currentStatus)
    {
        InitializeComponent();
        DarkTitleBarHelper.EnableDarkTitleBar(this);
        _ipcClient = ipcClient;
        _permanentFolderPath = currentStatus?.PermanentBlocklistsFolderPath ?? @"C:\ProgramData\Enkrateia\blocklists\permanent";

        PermanentCountLabel.Text = currentStatus is not null
            ? $"Active 24/7 Domains: {currentStatus.PermanentBlockedDomainCount:N0}"
            : "Active 24/7 Domains: Managed by EnkrateiaService";
        PermanentPathLabel.Text = _permanentFolderPath;

        SeedDefaultPresets();
        Loaded += async (_, _) => await RunAutoGameScanAsync();
    }

    private void SeedDefaultPresets()
    {
        (string Name, string Exe)[] defaultStudyApps =
        [
            ("Visual Studio Code", "Code.exe"),
            ("Visual Studio IDE", "devenv.exe"),
            ("Windows Terminal", "WindowsTerminal.exe"),
            ("Obsidian Notes", "Obsidian.exe"),
            ("Adobe Acrobat / PDF", "Acrobat.exe"),
            ("Anki Flashcards", "anki.exe")
        ];

        foreach ((string name, string exe) in defaultStudyApps)
        {
            AddCheckEntry(
                StudyAppsList,
                _studyEntries,
                $"{name} ({exe})",
                isChecked: true,
                appRule: new UpsertAppRuleRequest(AppCategoryTier.StudyWhitelist, name, exe, null, "WizardPreset"));
        }

        // Common game launchers pre-listed before full scan completes
        (string Name, string Exe)[] defaultLaunchers =
        [
            ("VALORANT (Match-Aware Grace Enabled)", "VALORANT-Win64-Shipping.exe"),
            ("Riot Client", "RiotClientServices.exe"),
            ("Steam Client", "steam.exe"),
            ("Epic Games Launcher", "EpicGamesLauncher.exe"),
            ("Battle.net", "Battle.net.exe"),
            ("Ubisoft Connect", "UbisoftConnect.exe"),
            ("EA App", "EADesktop.exe")
        ];

        foreach ((string name, string exe) in defaultLaunchers)
        {
            AddCheckEntry(
                GamesList,
                _gameEntries,
                $"{name} [{exe}]",
                isChecked: true,
                appRule: new UpsertAppRuleRequest(AppCategoryTier.Game, name, exe, null, "LauncherPreset"));
        }

        (string Name, string Exe)[] socialApps =
        [
            ("Discord Desktop", "Discord.exe"),
            ("Telegram Desktop", "Telegram.exe")
        ];

        foreach ((string name, string exe) in socialApps)
        {
            AddCheckEntry(
                SocialItemsList,
                _socialEntries,
                $"[App] {name} ({exe})",
                isChecked: true,
                appRule: new UpsertAppRuleRequest(AppCategoryTier.SocialEntertainment, name, exe, null, "WizardPreset"));
        }

        string[] socialDomains =
        [
            "youtube.com", "x.com", "twitter.com", "reddit.com",
            "twitch.tv", "instagram.com", "tiktok.com", "netflix.com"
        ];

        foreach (string domain in socialDomains)
        {
            AddCheckEntry(
                SocialItemsList,
                _socialEntries,
                $"[Web] {domain} (+ www.{domain})",
                isChecked: true,
                domainRule: new UpsertDomainRuleRequest(AppCategoryTier.SocialEntertainment, domain, "Social/Entertainment"));
        }
    }

    private async Task RunAutoGameScanAsync()
    {
        try
        {
            RescanGamesButton.IsEnabled = false;
            WizardStatusText.Text = "Scanning Steam, Epic Games, and Riot Games manifests...";

            IpcResponseEnvelope resp = await _ipcClient.SendAsync(new IpcRequestEnvelope(IpcCommandType.ScanInstalledGames));
            if (resp.Success && resp.DetectedGames is not null)
            {
                int added = 0;
                foreach (DetectedGame g in resp.DetectedGames)
                {
                    if (_gameEntries.Any(e => string.Equals(e.AppRule?.ExecutableName, g.ExecutableName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    string tag = g.IsValorant ? " [Valorant Match-Aware Grace]" : $" [{g.PlatformSource}]";
                    AddCheckEntry(
                        GamesList,
                        _gameEntries,
                        $"{g.DisplayName} ({g.ExecutableName}){tag}",
                        isChecked: true,
                        appRule: new UpsertAppRuleRequest(
                            AppCategoryTier.Game,
                            g.DisplayName,
                            g.ExecutableName,
                            g.ExecutablePath,
                            g.PlatformSource));
                    added++;
                }

                WizardStatusText.Text = $"Auto-detected {resp.DetectedGames.Count} installed game(s)/launcher(s) ({added} new added).";
            }
            else
            {
                WizardStatusText.Text = "Service offline or no extra game manifests found; presets remain ready.";
            }
        }
        catch
        {
            WizardStatusText.Text = "EnkrateiaService not reachable yet — default presets loaded.";
        }
        finally
        {
            RescanGamesButton.IsEnabled = true;
        }
    }

    private static void AddCheckEntry(
        ListBox listBox,
        List<SelectableEntry> backingList,
        string label,
        bool isChecked,
        UpsertAppRuleRequest? appRule = null,
        UpsertDomainRuleRequest? domainRule = null)
    {
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
            Margin = new Thickness(4, 3, 4, 3)
        };

        listBox.Items.Add(cb);
        backingList.Add(new SelectableEntry
        {
            CheckBox = cb,
            AppRule = appRule,
            DomainRule = domainRule
        });
    }

    private async void OnScanGamesClicked(object sender, RoutedEventArgs e) =>
        await RunAutoGameScanAsync();

    private void OnAddStudyExeClicked(object sender, RoutedEventArgs e) =>
        BrowseAndAddExecutable(AppCategoryTier.StudyWhitelist, StudyAppsList, _studyEntries);

    private void OnAddGameExeClicked(object sender, RoutedEventArgs e) =>
        BrowseAndAddExecutable(AppCategoryTier.Game, GamesList, _gameEntries);

    private void BrowseAndAddExecutable(
        AppCategoryTier tier,
        ListBox targetList,
        List<SelectableEntry> backingList)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Executable Files (*.exe)|*.exe",
            Title = "Select Application Executable"
        };

        if (dlg.ShowDialog(this) == true)
        {
            string exeName = Path.GetFileName(dlg.FileName);
            string display = Path.GetFileNameWithoutExtension(dlg.FileName);
            AddCheckEntry(
                targetList,
                backingList,
                $"{display} ({exeName})",
                isChecked: true,
                appRule: new UpsertAppRuleRequest(tier, display, exeName, dlg.FileName, "Manual"));
        }
    }

    private void OnAddSocialDomainClicked(object sender, RoutedEventArgs e)
    {
        string raw = CustomDomainInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        AddCheckEntry(
            SocialItemsList,
            _socialEntries,
            $"[Web] {raw}",
            isChecked: true,
            domainRule: new UpsertDomainRuleRequest(AppCategoryTier.SocialEntertainment, raw, "Custom"));
        CustomDomainInput.Clear();
    }

    private void OnOpenPermanentFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(_permanentFolderPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{_permanentFolderPath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }
    }

    private async void OnFinishSetupClicked(object sender, RoutedEventArgs e)
    {
        FinishButton.IsEnabled = false;
        try
        {
            UpsertAppRuleRequest[] selectedApps = _studyEntries
                .Concat(_gameEntries)
                .Concat(_socialEntries)
                .Where(x => x.CheckBox.IsChecked == true && x.AppRule is not null)
                .Select(x => x.AppRule!)
                .ToArray();

            UpsertDomainRuleRequest[] selectedDomains = _socialEntries
                .Where(x => x.CheckBox.IsChecked == true && x.DomainRule is not null)
                .Select(x => x.DomainRule!)
                .ToArray();

            var submission = new OnboardingSubmission(selectedApps, selectedDomains);
            IpcResponseEnvelope resp = await _ipcClient.SendAsync(
                new IpcRequestEnvelope(IpcCommandType.CompleteOnboarding, Onboarding: submission));

            if (!resp.Success)
            {
                MessageBox.Show(this, resp.ErrorMessage ?? "Failed to save onboarding configuration.", "Enkrateia", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Could not connect to EnkrateiaService over Named Pipe ({ex.Message}).\nRun scripts\\install-enkrateia.ps1 as Administrator to start the privileged background service.",
                "Service Not Running",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        finally
        {
            FinishButton.IsEnabled = true;
        }
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
