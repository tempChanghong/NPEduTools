using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public sealed partial class StudyExitWarningWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Func<Task<StudyExitState?>> _read;
    private readonly Guid _attempt;
    private readonly long _origin = Stopwatch.GetTimestamp();
    private double _deadline;
    private bool _done, _reading;

    internal static bool AppliesTo(StudyExitState state) =>
        state is { State: "Failed", Reason: not "ProcessRecovery", WarningRemainingSeconds: > 0 };

    public StudyExitWarningWindow(Window owner, StudyExitState state, Func<Task<StudyExitState?>> read)
    {
        InitializeComponent();
        Owner = owner;
        _attempt = state.AttemptId;
        _deadline = Math.Clamp(state.WarningRemainingSeconds, 0, TimeBar.Maximum);
        _read = read;

        // Keep the ten source strings verbatim. Only the Chinese line changes position.
        var lines = StudyExitNotice.Translations.Split('\n');
        const int chinese = 4;
        Headline.Text = lines[chinese];
        Translations.Text = string.Join("\n", lines.Where((_, index) => index != chinese));
        Privacy.Text = StudyExitNotice.Privacy;
        RenderDetails(state);
        RenderTime(_deadline);
        FitScreen();
        SizeChanged += (_, e) => ArrangeSheet(e.NewSize);
        _timer.Tick += Tick;
        Loaded += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
            _timer.Stop();
        };
        Closing += (_, e) => { if (!_done) e.Cancel = true; };
    }

    private void DisplaySettingsChanged(object? sender, EventArgs args) =>
        Dispatcher.InvokeAsync(() => { if (!_done) FitScreen(); });

    private void FitScreen()
    {
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
    }

    private void ArrangeSheet(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        bool portrait = size.Height > size.Width;
        Sheet.Width = portrait ? 1120 : 1920;
        Sheet.Height = Math.Clamp(Sheet.Width * size.Height / size.Width,
            portrait ? 1760 : 1080, portrait ? 2040 : 1320);
        int span = portrait ? 2 : 1;
        Grid.SetColumnSpan(Languages, span);
        Grid.SetColumnSpan(Divider, span);
        Grid.SetColumnSpan(Details, span);
        Grid.SetColumn(Details, portrait ? 0 : 1);
        Grid.SetRow(Details, portrait ? 1 : 0);
        Body.RowDefinitions[1].Height = portrait ? new GridLength(0.9, GridUnitType.Star) : new GridLength(0);
        Details.Margin = portrait ? default : new Thickness(80, 0, 0, 0);
        Divider.Margin = portrait ? default : new Thickness(0, 56, 0, 56);
        Divider.BorderThickness = portrait ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 2, 0);
    }

    private void RenderDetails(StudyExitState state)
    {
        (ReasonTitle.Text, ReasonDetail.Text) = StudyExitNotice.Reason(state);
        PhotoStatus.Text = StudyExitNotice.Photo(state);
        AuditStatus.Text = StudyExitNotice.Audit(state);
        AutomationProperties.SetHelpText(this, StudyExitNotice.Explanation(state));
    }

    private double Elapsed => Stopwatch.GetElapsedTime(_origin).TotalSeconds;

    private void RenderTime(double remaining)
    {
        if (remaining <= 0) { Finish(); return; }
        Seconds.Text = Math.Ceiling(remaining).ToString("0");
        TimeBar.Value = remaining;
    }

    private async void Tick(object? sender, EventArgs args)
    {
        // The local deadline still applies while a status read is slow or unavailable.
        RenderTime(_deadline - Elapsed);
        if (_done || _reading) return;
        _reading = true;
        try
        {
            var state = await _read();
            if (_done || state is null || state.Reason == "ProcessRecovery") return;
            if (state.AttemptId != _attempt || !AppliesTo(state)) { Finish(); return; }
            _deadline = Math.Min(_deadline, Elapsed + state.WarningRemainingSeconds);
            RenderTime(_deadline - Elapsed);
            if (!_done) RenderDetails(state);
        }
        finally { _reading = false; }
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        _timer.Stop();
        Close();
    }

    public void Shutdown() => Finish();
}
