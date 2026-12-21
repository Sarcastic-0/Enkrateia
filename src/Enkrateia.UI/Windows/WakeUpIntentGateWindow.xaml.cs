using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Enkrateia.Core.Scheduling;

namespace Enkrateia.UI.Windows;

public enum WakeUpGateOutcome
{
    StudyMode,
    WorkMode,
    TimedGamingMode,
    SkipForNow
}

public partial class WakeUpIntentGateWindow : Window
{
    private bool _allowClose;

    public WakeUpGateOutcome Outcome { get; private set; } = WakeUpGateOutcome.SkipForNow;
    public int SelectedSkipMinutes { get; private set; } = 30;

    public WakeUpIntentGateWindow()
    {
        InitializeComponent();
        PreviewKeyDown += OnGatePreviewKeyDown;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Prevent Alt+F4 or external close bypass until the user explicitly chooses a mode or confirms a skip
        if (!_allowClose)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnGatePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape || (e.Key == Key.System && e.SystemKey == Key.F4))
        {
            e.Handled = true;
        }
    }

    private void OnStudyModeClicked(object sender, RoutedEventArgs e) =>
        CompleteWith(WakeUpGateOutcome.StudyMode);

    private void OnWorkModeClicked(object sender, RoutedEventArgs e) =>
        CompleteWith(WakeUpGateOutcome.WorkMode);

    private void OnGamingModeClicked(object sender, RoutedEventArgs e) =>
        CompleteWith(WakeUpGateOutcome.TimedGamingMode);

    private void OnSkipToggleClicked(object sender, RoutedEventArgs e)
    {
        SkipSliderPanel.Visibility = SkipSliderPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnSkipSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SkipDurationValueText is null) return;
        int mins = Math.Clamp((int)Math.Round(e.NewValue), DormancyStateTracker.MinSkipMinutes, DormancyStateTracker.MaxSkipMinutes);
        SelectedSkipMinutes = mins;
        SkipDurationValueText.Text = mins >= 60 ? $"1h {mins - 60:D2}m" : $"{mins}m";
    }

    private void OnConfirmSkipClicked(object sender, RoutedEventArgs e)
    {
        SelectedSkipMinutes = Math.Clamp((int)Math.Round(SkipMinutesSlider.Value), DormancyStateTracker.MinSkipMinutes, DormancyStateTracker.MaxSkipMinutes);
        CompleteWith(WakeUpGateOutcome.SkipForNow);
    }

    private void CompleteWith(WakeUpGateOutcome outcome)
    {
        Outcome = outcome;
        _allowClose = true;
        DialogResult = true;
        Close();
    }
}
