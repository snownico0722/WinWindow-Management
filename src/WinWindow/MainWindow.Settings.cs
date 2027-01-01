using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NeatWin.App;
using NeatWin.Core;
using NeatWin.Recording;

namespace WinWindow;

public partial class MainWindow
{
    private LayoutPreferences? _layoutPreferences;
    private Task? _layoutLoad;
    private bool _displayingMode, _displayingLayoutChoices;
    private long _layoutEdit;

    private void Language_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton { Tag: string language, IsChecked: true }) return;
        _store.Preferences.Language = language;
        ApplyLanguage(language);
        foreach (var item in Manager.Items) item.NotifyLanguage();
        if (_lastRecorderStatus is { } recorder) DisplayRecorder(recorder);
        if (_behaviorSettings is { } behavior) DisplayBehavior(behavior);
        DisplaySuggestions(_suggestions, _coverage);
        DismissStatus();
        RefreshView();
        _store.SaveSoon();
    }

    private void SettingsNav_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) SelectSettingsSection();
    }

    private void SelectSettingsSection()
    {
        var page = (SettingsNav.SelectedItem as ListBoxItem)?.Tag as string;
        var pages = new[] { GeneralSection, WindowManagementSection, KeysSection, LayoutSection, PlacementSection, BehaviorSection, DataSection };
        foreach (var section in pages)
            section.Visibility = section.Name == page ? Visibility.Visible : Visibility.Collapsed;
        if (page is nameof(LayoutSection) or nameof(DataSection) or nameof(PlacementSection) or nameof(BehaviorSection) &&
            _layoutPreferences is null && _layoutLoad is null)
            _ = LoadLayoutSettingsAsync();
        else if (page is nameof(BehaviorSection) or nameof(PlacementSection) && _layoutLoad is null)
            _ = ReadBehaviorsAsync();
    }

    private async Task LoadLayoutSettingsAsync()
    {
        if (_layoutLoad is { } pending) { await pending; return; }
        _layoutLoad = ReadLayoutSettingsAsync();
        try { await _layoutLoad; }
        finally { _layoutLoad = null; }
    }

    private async Task ReadLayoutSettingsAsync()
    {
        LayoutSection.IsEnabled = ActivityRecordSettings.IsEnabled = PlacementSection.IsEnabled = BehaviorSection.IsEnabled = FooterModes.IsEnabled = false;
        try
        {
            var snapshot = await EnsureLayout().ReadSettingsAsync();
            if (_quitting) return;
            DisplayPreferences(snapshot.Preferences);
            DisplayRecorder(snapshot.Recorder);
            DisplayBehavior(snapshot.Behavior);
            DisplaySuggestions(snapshot.Suggestions, snapshot.Coverage);
        }
        catch (Exception ex) { ShowStatus(ex.Message); }
        finally
        {
            FooterModes.IsEnabled = true;
            LayoutSection.IsEnabled = ActivityRecordSettings.IsEnabled = PlacementSection.IsEnabled = BehaviorSection.IsEnabled = _layoutPreferences is not null;
        }
    }

    private static void Choose(Panel panel, Enum value)
    {
        foreach (var button in panel.Children.OfType<RadioButton>())
            button.IsChecked = (string)button.Tag == value.ToString();
    }

    private void DisplayPreferences(LayoutPreferences value)
    {
        _layoutPreferences = value;
        var o = value.Options;
        var b = value.Behavior;
        _displayingLayoutChoices = true;
        try
        {
            Choose(StrengthChoices, o.SmartStrength);
            Choose(VideoChoices, b.VideoBlackBarTendency);
        }
        finally { _displayingLayoutChoices = false; }
        VerticalFill.IsChecked = b.PreferReversibleVerticalFill;
        VideoBars.IsChecked = b.RemoveVideoBlackBars;
        ReferenceEnabled.IsChecked = value.UseReference;
        ImportedPlacementEnabled.IsChecked = value.UseImportedPlacement;
        VisualSampling.IsChecked = value.VisualSampling;
        UpdateLayoutFields(value);
    }

    private void UpdateLayoutFields(LayoutPreferences value)
    {
        LayoutModelNumber.Text = LayoutDispatch.ModelVersion;
        LearningModelNumber.Text = PlacementPreferences.ModelVersion;
        VideoChoices.Visibility = value.Behavior.RemoveVideoBlackBars ? Visibility.Visible : Visibility.Collapsed;
        DisplayMode(value.Mode);
    }

    private void DisplayMode(AutomaticLayoutMode mode)
    {
        _displayingMode = true;
        try { Choose(FooterModes, mode); }
        finally { _displayingMode = false; }
    }

    private async void FooterMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _quitting || _displayingMode) return;
        var mode = Enum.Parse<AutomaticLayoutMode>((string)((RadioButton)sender).Tag);
        if (_layoutPreferences is null) await LoadLayoutSettingsAsync();
        if (_layoutPreferences is { } current)
            await SaveLayoutPreferencesAsync(current with { Mode = mode });
        else
            DisplayMode(AutomaticLayoutMode.Off);
    }

    private async void LayoutChoice_Checked(object sender, RoutedEventArgs e)
    {
        if (_displayingLayoutChoices || _layoutPreferences is not { } v ||
            sender is not RadioButton { Tag: string tag, IsChecked: true } radio) return;
        var next = radio.GroupName switch
        {
            nameof(StrengthChoices) => v with { Options = v.Options with { SmartStrength = Enum.Parse<SmartTidyStrength>(tag) } },
            nameof(VideoChoices) => v with { Behavior = v.Behavior with { VideoBlackBarTendency = Enum.Parse<VideoBlackBarTendency>(tag) } },
            _ => v
        };
        await SaveLayoutPreferencesAsync(next);
    }

    private async void LayoutPreference_Click(object sender, RoutedEventArgs e)
    {
        if (_layoutPreferences is not { } v || sender is not CheckBox box) return;
        bool on = box.IsChecked == true;
        var next = box.Name switch
        {
            nameof(VerticalFill) => v with { Behavior = v.Behavior with { PreferReversibleVerticalFill = on } },
            nameof(VideoBars) => v with { Behavior = v.Behavior with { RemoveVideoBlackBars = on } },
            nameof(VisualSampling) => v with { VisualSampling = on },
            nameof(ReferenceEnabled) => v with { UseReference = on },
            nameof(ImportedPlacementEnabled) => v with { UseImportedPlacement = on },
            _ => v
        };
        await SaveLayoutPreferencesAsync(next);
        if (box == ReferenceEnabled) await ReadBehaviorsAsync();
    }

    private async Task SaveLayoutPreferencesAsync(LayoutPreferences next)
    {
        if (next == _layoutPreferences || _quitting) return;
        _layoutPreferences = next;
        long edit = ++_layoutEdit;
        UpdateLayoutFields(next);
        try { await EnsureLayout().ApplyAsync(next); }
        catch (Exception ex)
        {
            if (edit == _layoutEdit) await LoadLayoutSettingsAsync();
            ShowStatus(ex.Message);
        }
    }

    private async void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_layoutPreferences is not { } v) return;
        var defaults = v with { Options = new(), Behavior = new() };
        await SaveLayoutPreferencesAsync(defaults);
        if (_layoutPreferences is { } current) DisplayPreferences(current);
    }

    private LayoutScene[] _suggestions = [];
    private LearningCoverage? _coverage;
    private void DisplaySuggestions(LayoutScene[] scenes, LearningCoverage? coverage)
    {
        _coverage = coverage;
        _suggestions = scenes;
        string Summary(LayoutScene scene)
        {
            var label = scene.Weights switch
            {
                { Intervention: < 1 } => "AdviceLessOften",
                { Intervention: > 1 } => "AdviceMoreOften",
                { Information: > 1 } => "AdviceJointView",
                { Switching: > 1 } => "AdviceSwitchBack",
                { Continuity: > 1 } => "AdviceLessMotion",
                { Continuity: < 1 } => "AdviceMoreMotion",
                { Reflow: > 1 } => "AdviceKeepSize",
                _ => "AdviceResize",
            };
            var scope = scene.SessionSize switch { 2 => "AdvicePair", 3 => "AdviceGroup", _ => "AdviceSolo" };
            return UiText.Get(scope) + " · " + UiText.Format(scene.WorkspaceEvent == "opening" ? "AdviceOpening" : "AdviceSwitch", UiText.Get(label));
        }
        LearningCounts.Visibility = Visibility.Collapsed;
        if (coverage != null && ReferenceEnabled.IsChecked == true && (coverage.Requests > 0 || coverage.Gestures > 0))
        {
            var lines = new System.Collections.Generic.List<string>();
            if (coverage.Requests > 0)
                lines.Add(UiText.Format("FitCounts", coverage.Requests, coverage.Verified, coverage.Corrections, coverage.Votes));
            if (coverage.Corrections > coverage.Votes)
                lines.Add(UiText.Format("FitSkipped", coverage.Excluded, coverage.SameChoice, coverage.Unmatched));
            if (coverage.Gestures > 0)
                lines.Add(UiText.Format("ReturnCounts", coverage.Gestures, coverage.Ambiguous, coverage.Confirmations, coverage.Proposals, coverage.Applied));
            LearningCounts.Text = string.Join(Environment.NewLine, lines);
            LearningCounts.Visibility = Visibility.Visible;
        }
        LearnedChoices.Text = string.Join(Environment.NewLine, scenes.Select(Summary));
        LearnedChoices.Visibility = scenes.Length > 0 && ReferenceEnabled.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        // 这里只统计可展示的本机学习建议，不把空列表等同于没有任何位置或尺寸样本。
        PlacementEmpty.Text = UiText.Get(ReferenceEnabled.IsChecked == true ? "PlacementNoResults" : "PlacementLearningOff");
        PlacementEmpty.Visibility = LearnedChoices.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private BehaviorSettings? _behaviorSettings;

    private void DisplayBehavior(BehaviorSettings settings)
    {
        _behaviorSettings = settings;
        LearnBehaviorSwitch.IsChecked = settings.Learn;
        AutoEnableBehaviorSwitch.IsChecked = settings.AutoEnableNewRules;
        AutoEnableBehaviorSwitch.IsEnabled = settings.Learn;
        BehaviorRulesPanel.Children.Clear();
        if (settings.Rules.Length == 0)
        {
            var empty = new TextBlock { Text = UiText.Get("BehaviorNoRules"), TextWrapping = TextWrapping.Wrap };
            empty.SetResourceReference(TextBlock.StyleProperty, "MutedText");
            BehaviorRulesPanel.Children.Add(empty);
        }
        bool first = true;
        foreach (var item in settings.Rules)
        {
            // 分隔相邻规则的说明与状态；保留引擎返回的原有顺序和勾选状态。
            if (!first)
            {
                var separator = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 4) };
                separator.SetResourceReference(Border.BackgroundProperty, "Line");
                BehaviorRulesPanel.Children.Add(separator);
            }
            first = false;
            var rule = item.Rule;
            var title = rule.Name;
            var action = rule.Action == WindowBehaviorAction.Close ? "BehaviorClose" : "BehaviorMinimize";
            var target = rule.NextApps is { Length: > 0 } ? string.Join(", ", rule.NextApps) : UiText.Get("BehaviorNextApp");
            var hint = UiText.Format(rule.RequireNewProcess ? "BehaviorNewProcessHint" : "BehaviorImportedHint",
                rule.SourceApp, target, UiText.Get(action));
            var check = new CheckBox
            {
                Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
                Tag = rule.Id,
                IsChecked = item.Enabled,
            };
            System.Windows.Automation.AutomationProperties.SetName(check, title);
            check.Click += BehaviorRule_Click;
            BehaviorRulesPanel.Children.Add(check);
            var caption = new TextBlock
            {
                Text = hint,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(27, 2, 0, 6),
            };
            caption.SetResourceReference(TextBlock.StyleProperty, "MutedText");
            BehaviorRulesPanel.Children.Add(caption);
            double seconds = item.Fit.DelayFor(rule) / 1000.0;
            var fitText = new TextBlock
            {
                Text = item.Fit.Suppressed ? UiText.Get("BehaviorPausedAfterReopen")
                    : item.NeedsEvidence ? UiText.Get("BehaviorNeedsEvidence")
                    : item.Fit.Observations > 0 ? UiText.Format("BehaviorFit", item.Fit.Observations, seconds)
                    : UiText.Format("BehaviorWait", seconds),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(27, 0, 0, 8),
            };
            if (item.Evidence is { Recent.Length: > 0 } evidence)
            {
                int matched = evidence.Recent.Count(c => c == (rule.Action == WindowBehaviorAction.Close ? 'c' : 'm'));
                fitText.Text += Environment.NewLine + UiText.Format("BehaviorEvidence", evidence.Recent.Length, matched);
            }
            fitText.SetResourceReference(TextBlock.StyleProperty, "MutedText");
            BehaviorRulesPanel.Children.Add(fitText);
        }
    }

    private async Task ReadBehaviorsAsync()
    {
        try
        {
            var snapshot = await EnsureLayout().ReadSettingsAsync();
            if (_quitting) return;
            DisplayBehavior(snapshot.Behavior);
            DisplaySuggestions(snapshot.Suggestions, snapshot.Coverage);
        }
        catch (Exception ex) { ShowStatus(ex.Message); }
    }

    private async Task ApplyBehaviorAsync(Func<Task> action)
    {
        BehaviorSection.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { ShowStatus(ex.Message); }
        finally
        {
            await ReadBehaviorsAsync();
            BehaviorSection.IsEnabled = true;
        }
    }

    private async void LearnBehavior_Click(object sender, RoutedEventArgs e)
    {
        var enabled = LearnBehaviorSwitch.IsChecked == true;
        await ApplyBehaviorAsync(() => EnsureLayout().SetBehaviorLearningAsync(enabled));
    }

    private async void AutoEnableBehavior_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AutoEnableBehaviorSwitch.IsChecked == true;
        await ApplyBehaviorAsync(() => EnsureLayout().SetAutoEnableBehaviorAsync(enabled));
    }

    private async void BehaviorRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string id } check) return;
        var enabled = check.IsChecked == true;
        await ApplyBehaviorAsync(() => EnsureLayout().SetBehaviorEnabledAsync(id, enabled));
    }

    private string? PickRulesFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = UiText.Get("JsonFilter"), CheckFileExists = true };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async void ImportPlacement_Click(object sender, RoutedEventArgs e)
    {
        if (PickRulesFile() is not { } path) return;
        try
        {
            await EnsureLayout().ImportPlacementRulesAsync(path);
            await LoadLayoutSettingsAsync();
            ShowStatus(UiText.Get("PlacementRulesImported"));
        }
        catch (Exception ex) { ShowStatus(UiText.Format("RuleImportFailed", ex.Message)); }
    }

    private async void ImportBehavior_Click(object sender, RoutedEventArgs e)
    {
        if (PickRulesFile() is not { } path) return;
        await ApplyBehaviorAsync(async () =>
        {
            try
            {
                await EnsureLayout().ImportBehaviorRulesAsync(path);
                ShowStatus(UiText.Get("BehaviorRulesImported"));
            }
            catch (Exception ex) { ShowStatus(UiText.Format("RuleImportFailed", ex.Message)); }
        });
    }

    private WindowBehaviorRule[]? PickBehaviorExportRules(WindowBehaviorRule[] rules)
    {
        if (rules.Length <= WindowBehaviorRules.MaxRules) return rules;
        // 现有规则文件仍最多 32 条。只在超过上限时让用户选择，本次导出不修改规则列表或任何勾选。
        var dialog = new Window
        {
            Owner = this, Title = UiText.Get("ExportBehaviorRules"), Width = 480, Height = 480,
            MinWidth = 320, MinHeight = 260, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        if (TryFindResource("Surface") is Brush background) dialog.Background = background;
        if (TryFindResource("Ink") is Brush foreground) dialog.Foreground = foreground;
        var panel = new DockPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        var hint = new TextBlock
        {
            Text = UiText.Format("BehaviorExportChooseHint", rules.Length, WindowBehaviorRules.MaxRules),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(hint, Dock.Top); panel.Children.Add(hint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        var export = new Button { Content = UiText.Get("ExportSelection"), IsDefault = true, Padding = new Thickness(12, 5, 12, 5) };
        var cancel = new Button { Content = UiText.Get("Cancel"), IsCancel = true, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(export); buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        var list = new ListBox { SelectionMode = SelectionMode.Multiple };
        panel.Children.Add(list);
        foreach (var rule in rules)
        {
            string action = UiText.Get(rule.Action == WindowBehaviorAction.Close ? "BehaviorClose" : "BehaviorMinimize");
            string target = rule.NextApps is { Length: > 0 } ? string.Join(", ", rule.NextApps) : UiText.Get("BehaviorNextApp");
            list.Items.Add(new ListBoxItem
            {
                Tag = rule,
                Content = new TextBlock { Text = UiText.Format(rule.RequireNewProcess ? "BehaviorNewProcessHint" : "BehaviorImportedHint",
                    rule.SourceApp, target, action), TextWrapping = TextWrapping.Wrap }
            });
        }
        WindowBehaviorRule[]? selected = null;
        export.Click += (_, _) =>
        {
            if (list.SelectedItems.Count is < 1 or > WindowBehaviorRules.MaxRules)
            {
                MessageBox.Show(dialog, UiText.Format("BehaviorExportLimit", WindowBehaviorRules.MaxRules), dialog.Title,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            selected = list.SelectedItems.Cast<ListBoxItem>().Select(item => (WindowBehaviorRule)item.Tag).ToArray();
            dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? selected : null;
    }

    private async void ExportBehavior_Click(object sender, RoutedEventArgs e)
    {
        await ApplyBehaviorAsync(async () =>
        {
            try
            {
                var available = await EnsureLayout().ReadBehaviorExportAsync();
                if (available.Rules.Length == 0) { ShowStatus(UiText.Get("BehaviorExportNone")); return; }
                if (PickBehaviorExportRules(available.Rules) is not { } selected) return;
                var dialog = new Microsoft.Win32.SaveFileDialog { Filter = UiText.Get("JsonFilter"),
                    FileName = UiText.Get("BehaviorExportFile") };
                if (dialog.ShowDialog(this) != true) return;
                await EnsureLayout().ExportBehaviorRulesAsync(dialog.FileName, selected);
                ShowStatus(UiText.Format("BehaviorRulesExported", selected.Length) +
                    (available.Skipped > 0 ? UiText.Format("BehaviorExportSkipped", available.Skipped) : ""));
            }
            catch (Exception ex) { ShowStatus(ex.Message); }
        });
    }

    private RecorderStatus? _lastRecorderStatus;

    private void DisplayRecorder(RecorderStatus status)
    {
        _lastRecorderStatus = status;
        RecordSwitch.IsEnabled = status.IsAvailable;
        RecordSwitch.IsChecked = status.IsAvailable && !status.IsPaused;
        RecordStatus.Text = status.Error ?? UiText.Format("RecorderCounts", status.StateText, status.RecordedGestures, status.ContextRecords);
    }

    private async void RecordSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool on = RecordSwitch.IsChecked == true;
        try { await EnsureLayout().SetRecordingAsync(on); }
        catch (Exception ex) { await LoadLayoutSettingsAsync(); ShowStatus(ex.Message); }
    }

    private void UpdateSnapshotLookback()
    {
        bool enabled = _store.Preferences.SnapshotLookbackEnabled;
        SnapshotHistory.SetEnabled(enabled, _hwnd, () => System.Threading.Volatile.Read(ref _snapshotManaged));
        if (_hwnd != 0 && (enabled || _layout != null)) _ = EnsureLayout().RefreshPointerObservationAsync();
    }

    private void SnapshotLookback_Click(object sender, RoutedEventArgs e)
    {
        _store.Preferences.SnapshotLookbackEnabled = SnapshotLookbackSwitch.IsChecked == true;
        UpdateSnapshotLookback();
        _store.SaveSoon();
    }

    private async void OpenData_Click(object sender, RoutedEventArgs e) => await RunAsync(() => EnsureLayout().OpenDataAsync());
    private async void ExportData_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = UiText.Get("ZipFilter"), FileName = UiText.Format("ExportFile", DateTime.Now) };
        if (dialog.ShowDialog(this) == true) await RunAsync(async () => { await EnsureLayout().ExportAsync(dialog.FileName); ShowStatus(UiText.Get("Exported")); });
    }
    private async void ClearData_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiText.Get("ClearQuestion"), UiText.Get("ClearRecords"), MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            await RunAsync(async () => { await EnsureLayout().ClearRecordsAsync(); SnapshotHistory.Clear(); ShowStatus(UiText.Get("RecordsCleared")); });
    }
    private async void ClearPersonalization_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiText.Get("ClearPersonalizationQuestion"), UiText.Get("ClearPersonalization"),
            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            await RunAsync(async () =>
            {
                await EnsureLayout().ClearPersonalizationAsync();
                await ReadBehaviorsAsync();
                ShowStatus(UiText.Get("PersonalizationCleared"));
            });
    }
}
