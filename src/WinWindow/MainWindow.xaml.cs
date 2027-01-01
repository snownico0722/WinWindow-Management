using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NeatWin.App;

namespace WinWindow;

public partial class MainWindow : Window
{
    private const string PinActiveGeometry = "M5.2,2.2 L10.8,2.2 M6,2.2 L6,6.8 L3.6,9.5 L12.4,9.5 L10,6.8 L10,2.2 M8,9.5 L8,14.5";
    private const string PinInactiveGeometry = "M5.2,2.2 L10.8,2.2 M10,2.2 L10,6.8 L12.4,9.5 L9.6,9.5 M6,2.2 L6,4.4 M3.6,9.5 L6.8,9.5 M8,11.2 L8,14.5 M2.5,2.5 L13.5,13.5";

    private readonly StateStore _store;
    private readonly bool _canConfigureStartup;
    internal WindowManager Manager { get; }
    private readonly bool _testMode;
    private readonly ListCollectionView _view, _pickView;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly DispatcherTimer _aggressiveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _pinReinforceTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _opacityTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    private readonly Dictionary<WindowItem, (int Value, bool Temporary, int? Baseline)> _pendingOpacity = new();
    private readonly Dictionary<string, TextBox> _keyEditors;
    private DesktopIntegration? _desktop;
    private DesktopLayout? _layout;
    internal DesktopSnapshotHistory SnapshotHistory { get; } = new();
    private IReadOnlySet<nint> _snapshotManaged = new HashSet<nint>();
    private FlashOverlay? _flash;
    private FlashOverlay? _hoverOutline;
    private WindowItem? _hoverPreviewItem;
    private string LayoutDirectory => Path.Combine(_store.DirectoryPath, "Layout");
    private HwndSource? _source;
    private nint _hwnd;
    private bool _ready, _picking, _pickerDragged, _compact, _quitting, _allowClose, _searchPinnedOpen;
    private Point? _brandDown, _pickerStart;
    private UIElement? _pickerOwner;
    private readonly DispatcherTimer _pickerTimer = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private Rect _expandedBounds;
    private WindowState _expandedState = WindowState.Normal, _lastState = WindowState.Normal;
    private Task? _initialization;

    internal WindowItem? Selected => WindowList.SelectedItem as WindowItem;
    internal bool IsEditingHotkey => _keyEditors.Values.Any(x => x.IsKeyboardFocusWithin);

    internal MainWindow(StateStore store, bool testMode = false, bool canConfigureStartup = true)
    {
        _canConfigureStartup = canConfigureStartup;
        _store = store; _testMode = testMode; Manager = new(store);
        ApplyLanguage(store.Preferences.Language);
        InitializeComponent();
        foreach (var choice in LanguageChoices.Children.OfType<RadioButton>())
            choice.IsChecked = (string)choice.Tag == store.Preferences.Language;
        _view = new ListCollectionView(Manager.Items) { Filter = FilterManaged };
        _pickView = new ListCollectionView(Manager.Items) { Filter = FilterAvailable };
        WindowList.ItemsSource = _view; PickList.ItemsSource = _pickView;
        _keyEditors = new()
        {
            ["arrange"] = ArrangeKeyBox, ["show"] = ShowKeyBox, ["pin"] = PinKeyBox,
            ["park"] = ParkKeyBox, ["recover"] = RecoverKeyBox,
            ["opacityUp"] = UpKeyBox, ["opacityDown"] = DownKeyBox
        };
        var p = store.Preferences;
        if (double.IsFinite(p.Width)) Width = Math.Max(MinWidth, p.Width);
        if (double.IsFinite(p.Height)) Height = Math.Max(MinHeight, p.Height);
        if (p.Left is double left && p.Top is double top && double.IsFinite(left) && double.IsFinite(top))
        {
            WindowStartupLocation = WindowStartupLocation.Manual; Left = left; Top = top;
        }
        OwnPinBox.IsChecked = p.ManualTopmost;
        SyncOwnPinGlyph();
        DarkBox.IsChecked = p.Dark; TrayBox.IsChecked = !p.CloseToTray; StartupBox.IsChecked = p.StartWithWindows;
        AdministratorStartupBox.IsChecked = p.RunAsAdministrator;
        FocusPinBox.IsChecked = p.PinWhenFocused; AbsoluteBox.IsChecked = p.AbsoluteTopmost; AggressiveBox.IsChecked = p.AggressiveTopmost;
        SoundBox.IsChecked = p.EnablePinSound; NotificationBox.IsChecked = p.ShowPinNotifications;
        ShowTitleToolbarsBox.IsChecked = p.ShowTitleToolbars;
        QuickOpacityBox.Text = p.QuickOpacity.ToString();
        EnhancedBackgroundBox.IsChecked = p.EnhancedBackgroundKeep;
        LockCursorPosBox.IsChecked = p.LockBackgroundCursorPos;
        SnapshotLookbackSwitch.IsChecked = p.SnapshotLookbackEnabled;
        AggressiveBox.IsEnabled = p.AbsoluteTopmost;
        LockCursorPosBox.IsEnabled = p.EnhancedBackgroundKeep;
        foreach (var pair in _keyEditors) pair.Value.Text = p.Hotkeys.GetValueOrDefault(pair.Key, "");
        Palette.Apply(p.Dark);
        Manager.Changed += RefreshView; Manager.Notice += ShowStatus; store.Error += ShowStatus;
        _refreshTimer.Tick += async (_, _) => { _refreshTimer.Stop(); await RunAsync(Manager.RefreshAsync); };
        _aggressiveTimer.Tick += (_, _) => { if (CanEnforceOwn() && Native.OverlappingTopmostAbove(_hwnd)) Native.Raise(_hwnd); };
        _pinReinforceTimer.Tick += async (_, _) => await RunAsync(Manager.ReinforcePinnedAsync);
        _opacityTimer.Tick += (_, _) => DrainOpacity();
        _pickerTimer.Tick += (_, _) => UpdatePickerOutline();
        _statusTimer.Tick += (_, _) => DismissStatus();
        InitializeOverlays();
        SourceInitialized += OnSourceInitialized;
        Loaded += async (_, _) => await InitializeAsync();
        Activated += (_, _) =>
        {
            ApplyOwnPolicy();
            if (BehaviorSection.IsVisible && BehaviorSection.IsEnabled && _layoutPreferences is not null)
                _ = ReadBehaviorsAsync();
        };
        Deactivated += (_, _) => { if (!_picking) _flash?.Hide(); ApplyOwnPolicy(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { AddPopup.IsOpen = false; _flash?.Hide(); HideHoverPreview(); } ApplyOwnPolicy(); if (_ready) SyncManagedOverlays(); };
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) _lastState = WindowState;
            else { AddPopup.IsOpen = false; _flash?.Hide(); HideHoverPreview(); }
            ApplyOwnPolicy();
            if (_ready && !_quitting) SyncLaunchAvailabilityTimer();
        };
        Closing += OnClosing;
        _ready = true; RefreshView();
    }

    private void SyncOwnPinGlyph()
    {
        OwnPinIcon.Data = Geometry.Parse(OwnPinBox.IsChecked == true ? PinActiveGeometry : PinInactiveGeometry);
    }

    private FlashOverlay Outline => _flash ??= new FlashOverlay();

    internal bool IsHoverPreviewVisible => _hoverOutline?.IsVisible == true;
    internal nint HoverPreviewHandle => _hoverOutline?.Handle ?? 0;

    internal void ShowHoverPreview(WindowItem item)
    {
        // Hover is a pointer affordance, not a focus action; it also works over an inactive workbench.
        if (_quitting || !_ready || !IsVisible || WindowState == WindowState.Minimized || _compact || WindowPage.Visibility != Visibility.Visible ||
            !item.IsAvailable || item.IsBusy || item.IsHidden || item.IsMinimized || item.IsIconCollapsed ||
            item.Identity is not { } identity ||
            !Native.Matches(identity) || !Native.IsWindowVisible(identity.Hwnd) || Native.IsIconic(identity.Hwnd) || Native.IsCloaked(identity.Hwnd) ||
            !Native.TryGetFrameBounds(identity.Hwnd, out _))
        {
            HideHoverPreview(item);
            return;
        }

        _hoverPreviewItem = item;
        (_hoverOutline ??= new FlashOverlay()).Show(identity.Hwnd, transient: false);
    }

    internal void HideHoverPreview(WindowItem item)
    {
        if (ReferenceEquals(_hoverPreviewItem, item)) HideHoverPreview();
    }

    private void HideHoverPreview()
    {
        _hoverPreviewItem = null;
        _hoverOutline?.Hide();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd); _source?.AddHook(WindowMessage);
        int corners = 2; Native.DwmSetWindowAttribute(_hwnd, 33, ref corners, 4);
        Native.FitToWorkArea(_hwnd);
        UpdateSnapshotLookback();
        if (_testMode) return;
        _desktop = new(this, Manager);
        _desktop.ActionRequested += async action => await OnDesktopActionAsync(action);
        _desktop.RecoveryRequested += async item => await ExecuteRowAsync(item, "reset");
        _desktop.WindowsChanged += OnDesktopWindowsChanged;
        Run(() => _desktop.ApplyHotkeys(_store.Preferences.Hotkeys));
    }

    internal void OnDesktopWindowsChanged(bool foreground)
    {
        if (_quitting || !_ready) return;
        _unpinClickHandoff?.Refresh();
        if (foreground)
        {
            ApplyOwnPolicy();
            if (CanEnforceOwn()) Native.Raise(_hwnd);
            // 切前台只改层级时可能没有位置事件，直接校正可见浮条。
            foreach (var overlay in _titleOverlays.Values)
                overlay.SyncLayer();
        }
        if ((IsVisible && WindowState != WindowState.Minimized) || Manager.HasRules || Manager.HasManagedWindows) QueueRefresh();
    }

    private nint WindowMessage(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if (msg == 0x0024)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            Native.ConstrainMaximize(hwnd, lp, (int)Math.Ceiling(MinWidth * dpi.DpiScaleX), (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));
            handled = true;
        }
        return 0;
    }

    internal Task InitializeAsync() => _initialization ??= InitializeCoreAsync();
    private Task InitializeCoreAsync() => RunAsync(async () =>
    {
        if (!_testMode) await Manager.RecoverPreviousSessionAsync();
        await Manager.RefreshAsync();
        if (_quitting) return;
        if (DesktopLayout.NeedsBackgroundSession(LayoutDirectory)) await LoadLayoutSettingsAsync();
        if (_store.Preferences.Maximized && !_compact) WindowState = WindowState.Maximized;
        if (_store.LoadWarning.Length != 0) ShowStatus(_store.LoadWarning);
    });

    private void QueueRefresh() { if (!_quitting && !_refreshTimer.IsEnabled) _refreshTimer.Start(); }

    internal void ShowStatus(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || _quitting) return;
        StatusText.Text = message;
        if (!_compact) StatusBar.Visibility = Visibility.Visible;
        _statusTimer.Stop(); _statusTimer.Start();
    }

    private void DismissStatus() { _statusTimer.Stop(); StatusText.Text = ""; StatusBar.Visibility = Visibility.Collapsed; }
    private void DismissStatus_Click(object sender, MouseButtonEventArgs e) => DismissStatus();
    private bool FilterManaged(object value) => value is WindowItem item && (item.IsManaged || item.Remembered) && MatchesSearch(item, SearchBox.Text);
    private bool FilterAvailable(object value) => value is WindowItem { IsAvailable: true, Identity: not null } item && !item.IsHidden && MatchesSearch(item, PickSearch.Text);
    private static bool MatchesSearch(WindowItem item, string query) => query.Trim().Length == 0 || item.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) || item.ProcessName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    private void RefreshView()
    {
        if (!_ready || _quitting) return;
        if (!_view.Cast<WindowItem>().SequenceEqual(Manager.Items.Where(x => FilterManaged(x)))) _view.Refresh();
        if (AddPopup.IsOpen && !_pickView.Cast<WindowItem>().SequenceEqual(Manager.Items.Where(x => FilterAvailable(x)))) _pickView.Refresh();

        var managedAll = Manager.Items.Where(x => x.IsManaged || x.Remembered).ToArray();
        Volatile.Write(ref _snapshotManaged, managedAll.Where(item => item.IsManaged && item.Hwnd != 0).Select(item => item.Hwnd).ToHashSet());
        _pinReinforceTimer.IsEnabled = managedAll.Any(x => x.WantsPin);
        int totalManaged = managedAll.Length;
        int pinnedCount = managedAll.Count(x => x.Pinned);
        int parkedCount = managedAll.Count(x => x.IsHidden || x.IsMinimized || x.IsIconCollapsed || x.Opacity == 0);

        EmptyStatePanel.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyListText.Text = SearchBox.Text.Length == 0 ? UiText.Get("NoManagedWindows") : UiText.Get("NoMatches");
        EmptyHintText.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        bool anyCanUnpin = managedAll.Any(x => x.Pinned && !x.IsBusy);
        UnpinAllButton.IsEnabled = anyCanUnpin;

        bool shouldShowSearch = _searchPinnedOpen || SearchBox.Text.Length != 0;
        SearchBox.Visibility = shouldShowSearch ? Visibility.Visible : Visibility.Collapsed;
        SearchToggleButton.IsChecked = shouldShowSearch;
        ManagedSummaryText.Visibility = shouldShowSearch ? Visibility.Collapsed : Visibility.Visible;
        ManagedSummaryText.Text = totalManaged == 0 ? "" : pinnedCount > 0 ? UiText.Format("ManagedAndPinned", totalManaged, pinnedCount) : UiText.Format("ManagedCount", totalManaged);

        if (_compact)
        {
            BrandTitleText.Text = totalManaged == 0 ? "WinWindow"
                : parkedCount > 0 ? UiText.Format("PinnedAndHidden", pinnedCount, parkedCount)
                : pinnedCount > 0 ? UiText.Format("PinnedCount", pinnedCount)
                : UiText.Format("ManagedCount", totalManaged);
        }
        else
        {
            BrandTitleText.Text = "WinWindow";
        }

        if (_pendingOpacity.Count != 0) _opacityTimer.Start();
        SyncManagedOverlays();
    }

    private void SearchToggle_Click(object sender, RoutedEventArgs e)
    {
        _searchPinnedOpen = SearchToggleButton.IsChecked == true;
        if (!_searchPinnedOpen) SearchBox.Clear();
        RefreshView();
        if (SearchBox.Visibility == Visibility.Visible) SearchBox.Focus();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        _searchPinnedOpen = false;
        SearchBox.Clear();
        RefreshView();
        e.Handled = true;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) { if (_ready) RefreshView(); }
    internal void SelectForTest(WindowItem item) { WindowList.SelectedItem = item; WindowList.ScrollIntoView(item); }

    private void Run(Action action)
    {
        if (_quitting) return;
        try { action(); } catch (Exception e) { ShowStatus(e.Message); }
        finally { RefreshView(); }
    }

    internal async Task RunAsync(Func<Task> action)
    {
        if (_quitting) return;
        try { await action(); } catch (Exception e) { ShowStatus(e.Message); }
        finally { RefreshView(); }
    }

    internal Task ExecuteRowAsync(WindowItem item, string action) => RunAsync(async () =>
    {
        WindowList.SelectedItem = item;
        switch (action)
        {
            case "activate":
                if (item.IsIconCollapsed) await ExpandManagedWindowAsync(item);
                else await Manager.ActivateAsync(item);
                break;
            case "pin":
                await ToggleManagedPinAsync(item);
                break;
            case "through": await Manager.SetClickThroughAsync(item, !item.ClickThrough); break;
            case "mute": await Manager.SetMuteAsync(item, !item.Muted); break;
            case "background": await Manager.SetBackgroundEnabledAsync(item, !item.BackgroundEnabled); break;
            case "launch":
                await Manager.LaunchAsync(item);
                break;
            case "collapseIcon":
                _flash?.Hide();
                HideHoverPreview(item);
                await CollapseManagedWindowAsync(item);
                break;
            case "expandIcon":
                await ExpandManagedWindowAsync(item);
                break;
            case "quickOpacity":
                ToggleQuickOpacity(item);
                break;
            case "park":
                if (item.IsIconCollapsed)
                    await ExpandManagedWindowAsync(item);
                else if (item.IsMinimized || item.IsHidden)
                {
                    await Manager.RestoreParkingAsync(item);
                }
                else
                {
                    _flash?.Hide();
                    ShowStatus(await Manager.ParkAsync(item));
                }
                break;
            case "reset": _pendingOpacity.Remove(item); await Manager.ReleaseAsync(item); break;
            case "remove": _flash?.Hide(); _pendingOpacity.Remove(item); await Manager.RemoveAsync(item); break;
            case "remember": Manager.SetRemembered(item, !item.Remembered); break;
            case "copy": Clipboard.SetText($"{item.Title}\n{item.Details}\n{item.ProcessPath}"); ShowStatus(UiText.Get("InfoCopied")); break;
        }
    });

    private async Task ToggleManagedPinAsync(WindowItem item)
    {
        var handoff = item.Identity is { } identity ? (_unpinClickHandoff ??= new(this)).Begin(identity) : null;
        bool? pinned = null;
        try { pinned = await Manager.TogglePinAsync(item); }
        finally { if (handoff is not null) _unpinClickHandoff?.Complete(handoff, unpinned: pinned == false); }
        if (pinned is not bool value) return;
        if (item.Hwnd != 0)
        {
            if (value) Outline.Show(item.Hwnd, transient: true);
            // 取消置顶时一并收起仍在置顶层的反馈描边。
            else _flash?.Hide();
        }
        PinFeedback(item, value);
    }

    private void PinFeedback(WindowItem item, bool pinned)
    {
        if (_store.Preferences.EnablePinSound) _desktop?.PlayPinSound();
        if (_store.Preferences.ShowPinNotifications)
            _desktop?.NotifyInfo(UiText.Format(pinned ? "PinnedNotice" : "UnpinnedNotice", item.Title));
    }

    internal int DesiredOpacity(WindowItem item) =>
        _pendingOpacity.TryGetValue(item, out var request) ? request.Value : item.Opacity;

    internal void QueueOpacity(WindowItem item, int value, bool temporary = false, int? baseline = null)
    {
        if (_quitting || !Manager.Items.Contains(item)) return;
        _pendingOpacity[item] = (Math.Clamp(value, 0, 100), temporary, baseline);
        _opacityTimer.Start();
    }

    private void DrainOpacity()
    {
        _opacityTimer.Stop();
        if (_quitting) return;
        foreach (var pair in _pendingOpacity.ToArray())
            if (!pair.Key.IsBusy) _ = ApplyOpacityAsync(pair.Key, pair.Value);
    }

    private async Task ApplyOpacityAsync(WindowItem item, (int Value, bool Temporary, int? Baseline) request)
    {
        await RunAsync(() => Manager.SetOpacityAsync(item, request.Value,
            updateRule: !request.Temporary, quickBaseline: request.Baseline));
        if (_pendingOpacity.TryGetValue(item, out var latest) && latest == request) _pendingOpacity.Remove(item);
        item.Changed(nameof(item.Opacity));
        if (!_quitting && _pendingOpacity.Count != 0) _opacityTimer.Start();
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        AddPopup.IsOpen = !AddPopup.IsOpen;
        if (AddPopup.IsOpen) await RunAsync(Manager.RefreshAsync);
    }

    private void AddPopup_Opened(object? sender, EventArgs e)
    {
        PickSearch.Clear(); _pickView.Refresh(); PickSearch.Focus();
    }

    private void PickSearch_Changed(object sender, TextChangedEventArgs e) { if (_ready) _pickView.Refresh(); }

    private async void Pick_Click(object sender, RoutedEventArgs e)
    { if ((sender as FrameworkElement)?.DataContext is WindowItem item) await AddTargetAsync(item.Hwnd, pin: false); }

    private async void AddPopup_Key(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { AddPopup.IsOpen = false; AddButton.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && (PickList.SelectedItem as WindowItem ?? _pickView.Cast<WindowItem>().FirstOrDefault()) is { } item)
        { e.Handled = true; await AddTargetAsync(item.Hwnd, pin: false); }
    }

    private async void PickPinned_Click(object sender, RoutedEventArgs e)
    { if ((sender as FrameworkElement)?.DataContext is WindowItem item) await AddTargetAsync(item.Hwnd); }

    internal Task AddTargetAsync(nint hwnd, bool pin = true) => RunAsync(async () =>
    {
        AddPopup.IsOpen = false;
        var item = Manager.SelectTarget(hwnd);
        if (pin)
        {
            await Manager.SetPinAsync(item, true);
            Outline.Show(item.Hwnd, transient: true);
            PinFeedback(item, true);
        }
        else Manager.AddToList(item);
        SearchBox.Clear(); RefreshView(); WindowList.ScrollIntoView(item);
    });

    private void Picker_Down(object sender, MouseButtonEventArgs e)
    {
        AddPopup.IsOpen = false;
        e.Handled = true;
        if (sender is not UIElement owner || !owner.CaptureMouse()) return;
        _picking = true;
        _pickerDragged = false;
        _pickerStart = e.GetPosition(owner);
        _pickerOwner = owner;
    }

    private void Picker_Move(object sender, MouseEventArgs e)
    {
        if (!_picking || _pickerDragged || _pickerOwner is null || _pickerStart is not Point start ||
            !PastDragThreshold(start, e.GetPosition(_pickerOwner))) return;
        e.Handled = true;
        _pickerDragged = true;
        Mouse.OverrideCursor = Cursors.Cross;
        UpdatePickerOutline();
        _pickerTimer.Start();
    }

    private void UpdatePickerOutline() => PreviewPickerTarget(Native.TargetUnderPointer());

    internal void PreviewPickerTarget(nint target)
    {
        HideHoverPreview();
        _pickerPreviewActive = target != 0;
        SyncManagedOverlays();
        if (target == 0) _flash?.Hide();
        else Outline.Show(target, transient: false);
    }

    private void CancelPicker()
    {
        _pickerTimer.Stop();
        _picking = false;
        _pickerDragged = false;
        _pickerStart = null;
        Mouse.OverrideCursor = null;
        if (_pickerOwner is { IsMouseCaptured: true } owner) owner.ReleaseMouseCapture();
        _pickerOwner = null;
        _pickerPreviewActive = false;
        _flash?.Hide();
        SyncManagedOverlays();
    }

    private void Picker_LostCapture(object sender, MouseEventArgs e) { if (_picking) CancelPicker(); }

    private async void Picker_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_picking) return;
        // A quick drag can deliver mouse-up before the first routed move. The release point is
        // still enough to distinguish it from a click on the captured button.
        bool dragged = _pickerDragged || (_pickerOwner != null && _pickerStart is Point start &&
            PastDragThreshold(start, e.GetPosition(_pickerOwner)));
        nint target = dragged ? Native.TargetUnderPointer() : 0;
        CancelPicker();
        e.Handled = true;
        if (!dragged)
        {
            ShowStatus(UiText.Get("DragInstructions"));
            return;
        }
        if (target != 0) await AddTargetAsync(target, pin: true);
    }

    private void DragPicker_Click(object sender, RoutedEventArgs e) => ShowStatus(UiText.Get("DragInstructions"));
    private async void UnpinAll_Click(object sender, RoutedEventArgs e) => await RunAsync(Manager.UnpinAllAsync);
    private async void RecoverAll_Click(object sender, RoutedEventArgs e) => await RecoverAllAsync();

    private Task RecoverAllAsync()
    {
        _pendingOpacity.Clear();
        return RunAsync(async () => { int failures = await Manager.RestoreAllAsync(); ShowStatus(failures == 0 ? UiText.Get("AllRestored") : UiText.Format("RestoreIncomplete", failures)); });
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(Manager.RefreshAsync);

    internal NeatWin.Core.ForegroundHistory LayoutFocus { get; } = new();

    private DesktopLayout EnsureLayout() => _layout ??= new DesktopLayout(LayoutDirectory, message =>
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => ShowStatus(message)));
    }, status =>
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => { if (!_quitting) DisplayRecorder(status); }));
    }, available =>
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() =>
        {
            UndoArrangeButton.IsEnabled = available;
            _desktop?.SetUndoAvailable(available);
        }));
    }, LayoutFocus, SnapshotHistory.Observe, SnapshotHistory.ObserveGesture, SnapshotHistory.WantsGestures, Manager.KeepsRunning,
        SnapshotHistory.ObserveSurface, SnapshotHistory.WantsSurfaces, SnapshotHistory.ObserveInteraction, SnapshotHistory.ObserveFeedback, SnapshotHistory.ObserveDiagnostic);

    private async void Arrange_Click(object sender, RoutedEventArgs e) => await RunAsync(() => EnsureLayout().ArrangeAsync());
    private async void UndoLayout_Click(object sender, RoutedEventArgs e) => await RunAsync(() => EnsureLayout().UndoAsync());

    private void More_Click(object sender, RoutedEventArgs e)
    { var button = (Button)sender; button.ContextMenu.PlacementTarget = button; button.ContextMenu.Placement = PlacementMode.Bottom; button.ContextMenu.IsOpen = true; }

    private void DesktopFooter_SizeChanged(object sender, SizeChangedEventArgs e) =>
        DesktopScopeLabel.Visibility = e.NewSize.Width < 515 ? Visibility.Collapsed : Visibility.Visible;

    private async void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        SnapshotButton.IsEnabled = false;
        var capture = SnapshotHistory.BeginCapture();
        try
        {
            await EnsureLayout().RefreshPointerObservationAsync();
            ShowStatus(UiText.Get("SnapshotCapturing"));
            var mode = FooterModes.Children.OfType<RadioButton>().FirstOrDefault(choice => choice.IsChecked == true)?.Tag as string ?? "Off";
            var output = await DesktopSnapshot.ExportAsync(Volatile.Read(ref _snapshotManaged), _hwnd,
                _desktop?.LastExternalForeground ?? 0, mode, capture: capture);
            ShowStatus(UiText.Format("SnapshotSaved", Path.GetFileName(output)));
        }
        catch (Exception ex) { ShowStatus(ex.Message); }
        finally
        {
            SnapshotHistory.EndCapture(capture);
            if (!_quitting && _layout != null) _ = _layout.RefreshPointerObservationAsync();
            SnapshotButton.IsEnabled = true;
        }
    }

    private void ShowSettings(bool show)
    {
        AddPopup.IsOpen = false;
        _flash?.Hide();
        if (show) HideHoverPreview();
        WindowPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.IsChecked = show;
        if (show) SelectSettingsSection();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowSettings(SettingsPage.Visibility != Visibility.Visible);
    private void Back_Click(object sender, RoutedEventArgs e) => ShowSettings(false);
    private void CompactSettings_Click(object sender, RoutedEventArgs e) { if (_compact) ToggleCompact(); ShowSettings(true); }
    private async void Quit_Click(object sender, RoutedEventArgs e) => await QuitAsync();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !_compact && SettingsPage.Visibility != Visibility.Visible)
        {
            _searchPinnedOpen = true;
            RefreshView();
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (_picking) { CancelPicker(); e.Handled = true; }
        else if (SettingsPage.Visibility == Visibility.Visible && !IsEditingHotkey)
        {
            string savedOpacity = _store.Preferences.QuickOpacity.ToString();
            if (QuickOpacityBox.IsKeyboardFocusWithin && QuickOpacityBox.Text != savedOpacity)
                QuickOpacityBox.Text = savedOpacity;
            else
                ShowSettings(false);
            e.Handled = true;
        }
    }

    private void Brand_Click(object sender, RoutedEventArgs e) => ToggleCompact();

    private static bool PastDragThreshold(Point start, Point current) =>
        Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private void Brand_Down(object sender, MouseButtonEventArgs e)
    {
        if (!BrandArea.CaptureMouse()) return;
        _brandDown = e.GetPosition(BrandArea);
        e.Handled = true;
    }

    private void Brand_Move(object sender, MouseEventArgs e)
    {
        if (_brandDown is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        if (!PastDragThreshold(start, e.GetPosition(BrandArea))) return;
        _brandDown = null; BrandArea.ReleaseMouseCapture(); e.Handled = true;
        if (Mouse.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Brand_Up(object sender, MouseButtonEventArgs e)
    {
        bool click = _brandDown is Point start && BrandArea.IsMouseOver &&
            !PastDragThreshold(start, e.GetPosition(BrandArea));
        _brandDown = null; BrandArea.ReleaseMouseCapture(); e.Handled = true;
        if (click) ToggleCompact();
    }

    private void Brand_LostCapture(object sender, MouseEventArgs e) => _brandDown = null;

    private bool CanEnforceOwn() => !_quitting && _hwnd != 0 && OwnWindowPolicy.Enforce(IsVisible, WindowState == WindowState.Minimized, _store.Preferences.ManualTopmost, _compact, _store.Preferences.AbsoluteTopmost);

    internal void ApplyOwnPolicy()
    {
        if (!_ready || _hwnd == 0) return;
        bool showing = !_quitting && IsVisible && WindowState != WindowState.Minimized;
        bool focused = showing && IsActive && Native.GetForegroundWindow() == _hwnd;
        bool wanted = showing && OwnWindowPolicy.Topmost(_store.Preferences.ManualTopmost, _compact, _store.Preferences.PinWhenFocused, focused);
        Native.SetOwnTopmost(_hwnd, wanted);
        bool aggressive = CanEnforceOwn() && _store.Preferences.AggressiveTopmost;
        if (aggressive && !_aggressiveTimer.IsEnabled) _aggressiveTimer.Start();
        else if (!aggressive) _aggressiveTimer.Stop();
    }

    internal void ShowShell()
    {
        if (_quitting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = _compact ? WindowState.Normal : _lastState;
        try { Native.Raise(_hwnd); Activate(); Native.SetForegroundWindow(_hwnd); }
        finally { ApplyOwnPolicy(); }
        QueueRefresh();
    }

    private void OwnPin_Click(object sender, RoutedEventArgs e)
    {
        _store.Preferences.ManualTopmost = OwnPinBox.IsChecked == true;
        SyncOwnPinGlyph();
        _store.SaveSoon();
        ApplyOwnPolicy();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) { if (!_compact) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    internal void ToggleCompact()
    {
        if (_quitting) return;
        HideHoverPreview();
        AddPopup.IsOpen = false; CancelPicker(); _flash?.Hide();
        if (!_compact)
        {
            _expandedBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _expandedState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            _compact = true; WindowState = WindowState.Normal;
            MinWidth = 216; MinHeight = 36; Width = MinWidth; Height = MinHeight;
            HeaderRow.Height = new GridLength(34);
            Header.Margin = new Thickness(4, 0, 4, 0);
            Workspace.Visibility = HeaderActions.Visibility = Visibility.Collapsed;
            CompactActions.Visibility = Visibility.Visible;
            BrandArea.SetResourceReference(ToolTipProperty, "Text.ExpandHint");
            ShellFrame.CornerRadius = new CornerRadius(14);
            ResizeMode = ResizeMode.NoResize; DismissStatus();
        }
        else
        {
            var bounds = ExpandedBoundsAtCapsule();
            _compact = false; ResizeMode = ResizeMode.CanResize;
            MinWidth = 600; MinHeight = 380;
            Left = bounds.Left; Top = bounds.Top;
            Width = bounds.Width; Height = bounds.Height;
            Workspace.Visibility = HeaderActions.Visibility = Visibility.Visible;
            CompactActions.Visibility = Visibility.Collapsed;
            HeaderRow.Height = new GridLength(44);
            Header.Margin = new Thickness(10, 0, 8, 0);
            BrandArea.SetResourceReference(ToolTipProperty, "Text.CollapseHint");
            ShellFrame.CornerRadius = new CornerRadius(12);
            WindowState = _expandedState;
        }
        RefreshView();
        Native.FitToWorkArea(_hwnd); ApplyOwnPolicy();
    }

    private Rect ExpandedBoundsAtCapsule()
    {
        // Keep the capsule as the anchor and move only as far as needed to fit the old full size.
        var bounds = new Rect(Left, Top, Math.Max(600, _expandedBounds.Width), Math.Max(380, _expandedBounds.Height));
        if (Native.GetWindowRect(_hwnd, out var current) && Native.TryGetOverlayWorkArea(_hwnd, out var work, out double scale))
        {
            double x = Math.Clamp(current.Left, work.Left, Math.Max(work.Left, work.Right - bounds.Width * scale));
            double y = Math.Clamp(current.Top, work.Top, Math.Max(work.Top, work.Bottom - bounds.Height * scale));
            bounds.Offset((x - current.Left) / scale, (y - current.Top) / scale);
        }
        return bounds;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var p = _store.Preferences;
        bool nextEnhanced = EnhancedBackgroundBox.IsChecked == true;
        bool nextLockCursor = LockCursorPosBox.IsChecked == true;
        bool backgroundChanged = p.EnhancedBackgroundKeep != nextEnhanced || p.LockBackgroundCursorPos != nextLockCursor;
        p.Dark = DarkBox.IsChecked == true; p.CloseToTray = TrayBox.IsChecked != true;
        p.PinWhenFocused = FocusPinBox.IsChecked == true; p.AbsoluteTopmost = AbsoluteBox.IsChecked == true;
        p.AggressiveTopmost = AggressiveBox.IsChecked == true; AggressiveBox.IsEnabled = p.AbsoluteTopmost;
        p.EnablePinSound = SoundBox.IsChecked == true; p.ShowPinNotifications = NotificationBox.IsChecked == true;
        p.EnhancedBackgroundKeep = nextEnhanced;
        p.LockBackgroundCursorPos = nextLockCursor;
        LockCursorPosBox.IsEnabled = p.EnhancedBackgroundKeep;
        Palette.Apply(p.Dark); SyncManagedOverlays(); ApplyOwnPolicy(); _store.SaveSoon();
        if (backgroundChanged) _ = RunAsync(Manager.ApplyBackgroundPreferencesAsync);
    }

    private void Startup_Click(object sender, RoutedEventArgs e)
    {
        Run(() => UpdateStartupPreferences(StartupBox.IsChecked == true, _store.Preferences.RunAsAdministrator));
        StartupBox.IsChecked = _store.Preferences.StartWithWindows;
    }

    private void AdministratorStartup_Click(object sender, RoutedEventArgs e)
    {
        Run(() => UpdateStartupPreferences(_store.Preferences.StartWithWindows, AdministratorStartupBox.IsChecked == true));
        AdministratorStartupBox.IsChecked = _store.Preferences.RunAsAdministrator;
    }

    private void UpdateStartupPreferences(bool enabled, bool administrator)
    {
        var preferences = _store.Preferences;
        if (enabled || preferences.StartWithWindows)
        {
            if (!_canConfigureStartup)
                throw new InvalidOperationException(UiText.Get("StartupIdentityUnavailable"));
            DesktopIntegration.SetAutostart(enabled, administrator, App.IsAdministrator());
        }
        preferences.StartWithWindows = enabled;
        preferences.RunAsAdministrator = administrator;
        _store.SavePreferences();
    }

    private void Hotkey_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return;
        e.Handled = true;
        var box = (TextBox)sender;
        string action = _keyEditors.First(x => x.Value == box).Key;
        string previous = _store.Preferences.Hotkeys.GetValueOrDefault(action, "");
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { box.Text = previous; return; }
        if ((key is Key.Back or Key.Delete) && Keyboard.Modifiers == ModifierKeys.None)
        {
            box.Clear();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        ModifierKeys mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None) return;
        string text = "";
        if (mods.HasFlag(ModifierKeys.Windows)) text += "Win+";
        if (mods.HasFlag(ModifierKeys.Control)) text += "Ctrl+";
        if (mods.HasFlag(ModifierKeys.Alt)) text += "Alt+";
        if (mods.HasFlag(ModifierKeys.Shift)) text += "Shift+";
        box.Text = text + key;
    }

    internal bool CaptureRegisteredHotkey(string chord)
    {
        var editor = _keyEditors.Values.FirstOrDefault(box => box.IsKeyboardFocusWithin);
        if (editor is null) return false;
        editor.Text = chord;
        return true;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var defaults = Preferences.DefaultHotkeys();
        foreach (var pair in _keyEditors) pair.Value.Text = defaults.GetValueOrDefault(pair.Key, "");
    }

    private void ApplyHotkeys_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        var keys = _keyEditors.ToDictionary(x => x.Key, x => x.Value.Text.Trim());
        var used = new HashSet<(uint Modifiers, uint Key)>();
        foreach (string value in keys.Values)
        {
            var chord = DesktopIntegration.ParseHotkey(value);
            if (chord.Key != 0 && !used.Add(chord))
                throw new ArgumentException(UiText.Format("ShortcutConflict", value));
        }
        _desktop?.ApplyHotkeys(keys);
        _store.Preferences.Hotkeys = keys;
        _store.SavePreferences();
        ShowStatus(UiText.Get("ShortcutsApplied"));
    });

    internal async Task OnDesktopActionAsync(string action)
    {
        if (_quitting) return;
        if (action == "show") { ShowShell(); return; }
        if (action == "togglePanel")
        {
            if (IsVisible && Native.GetForegroundWindow() == _hwnd) Hide();
            else ShowShell();
            return;
        }
        if (action == "unpinAll") { await RunAsync(Manager.UnpinAllAsync); return; }
        if (action == "pickWindow")
        {
            ShowShell();
            if (_compact) ToggleCompact();
            ShowSettings(false);
            AddPopup.IsOpen = true;
            await RunAsync(Manager.RefreshAsync);
            return;
        }
        if (action == "compact") { ShowShell(); ToggleCompact(); return; }
        if (action == "quit") { await QuitAsync(); return; }
        if (action == "arrange") { await RunAsync(() => EnsureLayout().ArrangeAsync()); return; }
        if (action == "undoLayout") { await RunAsync(() => EnsureLayout().UndoAsync()); return; }
        if (action == "recover") { await RecoverAllAsync(); return; }
        await RunAsync(async () =>
        {
            nint foreground = Native.GetForegroundWindow();
            var item = Native.IsTarget(foreground) ? Manager.SelectTarget(foreground) : Selected;
            if (item is null || !item.IsAvailable) return;
            switch (action)
            {
                case "pin":
                    await ToggleManagedPinAsync(item);
                    break;
                case "park":
                    _flash?.Hide();
                    ShowStatus(await Manager.ParkAsync(item));
                    break;
                case "opacityUp": QueueOpacity(item, DesiredOpacity(item) + 10); break;
                case "opacityDown": QueueOpacity(item, DesiredOpacity(item) - 10); break;
            }
        });
    }

    internal void SaveGeometry()
    {
        Rect bounds = _compact ? ExpandedBoundsAtCapsule() : WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var p = _store.Preferences;
        if (!bounds.IsEmpty) { p.Left = bounds.Left; p.Top = bounds.Top; p.Width = bounds.Width; p.Height = bounds.Height; }
        p.Maximized = (_compact ? _expandedState : WindowState == WindowState.Minimized ? _lastState : WindowState) == WindowState.Maximized;
        _store.SavePreferences();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || _testMode) return;
        e.Cancel = true; HideHoverPreview(); SaveGeometry(); CancelPicker(); AddPopup.IsOpen = false; _flash?.Hide();
        if (!_quitting && _store.Preferences.CloseToTray && _desktop is not null) { Hide(); ApplyOwnPolicy(); return; }
        await QuitAsync();
    }

    internal async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true; HideHoverPreview(); DisposeManagedOverlays(); SnapshotHistory.Dispose(); _layout?.Dispose(); AddPopup.IsOpen = false; _flash?.Dispose(); _flash = null;
        _unpinClickHandoff?.Dispose();
        _refreshTimer.Stop(); _aggressiveTimer.Stop(); _pinReinforceTimer.Stop(); _opacityTimer.Stop(); _pendingOpacity.Clear();
        CancelPicker(); SaveGeometry(); ApplyOwnPolicy();
        int failures = await Manager.ShutdownAsync();
        if (failures != 0) _desktop?.Notify(UiText.Format("RetryNextLaunch", failures));
        _allowClose = true; Cleanup(); Application.Current.Shutdown();
    }

    internal void Cleanup()
    {
        _ready = false;
        _unpinClickHandoff?.Dispose();
        _pickerTimer.Stop(); _refreshTimer.Stop(); _aggressiveTimer.Stop(); _pinReinforceTimer.Stop(); _opacityTimer.Stop(); _statusTimer.Stop();
        _flash?.Dispose(); _flash = null;
        HideHoverPreview(); _hoverOutline?.Dispose(); _hoverOutline = null;
        DisposeManagedOverlays();
        SnapshotHistory.Dispose();
        _layout?.Dispose(); _layout = null;
        _desktop?.Dispose(); _desktop = null;
        _source?.RemoveHook(WindowMessage); _source = null;
        _store.Error -= ShowStatus; Manager.Notice -= ShowStatus; Manager.Changed -= RefreshView;
    }

    // The drag picker and completed pin actions share one non-activating outline.
    private sealed class FlashOverlay : IDisposable
    {
        private readonly Window _window;
        private readonly Border _frame;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
        private nint _hwnd;
        private nint _target;
        private long _expires;
        private bool _disposed;

        public nint Handle => _hwnd;
        public bool IsVisible => _window.IsVisible;

        public FlashOverlay()
        {
            _frame = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(3), Margin = new Thickness(2), IsHitTestVisible = false };
            _frame.SetResourceReference(Border.BorderBrushProperty, "Accent");
            _window = new Window
            {
                Title = "",
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                Focusable = false,
                IsHitTestVisible = false,
                Width = 32,
                Height = 32,
                Content = _frame
            };
            _window.SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(_window).Handle;
                Native.ConfigureOverlay(_hwnd);
            };
            _timer.Tick += (_, _) =>
            {
                if (Environment.TickCount64 >= _expires || !Native.IsWindowVisible(_target) || Native.IsCloaked(_target))
                    Hide();
            };
        }

        public void Show(nint targetHwnd, bool transient)
        {
            if (_disposed || targetHwnd == 0 || Native.IsCloaked(targetHwnd) || !Native.TryGetFrameBounds(targetHwnd, out var rect))
            {
                Hide();
                return;
            }
            _target = targetHwnd;
            _expires = transient ? Environment.TickCount64 + 460 : long.MaxValue;
            if (_hwnd == 0) new WindowInteropHelper(_window).EnsureHandle();
            const int inset = 5;
            var bounds = new Native.Rect { Left = rect.Left - inset, Top = rect.Top - inset, Right = rect.Right + inset, Bottom = rect.Bottom + inset };
            // Both DWM and SetWindowPos use desktop pixels in our per-monitor-aware process.
            if (!_window.IsVisible)
            {
                Native.PositionOutline(_hwnd, bounds);
                _window.Show();
            }
            if (!Native.GetWindowRect(_hwnd, out var current) || !bounds.Equals(current) || !Native.IsTopmost(_hwnd))
                Native.PositionOutline(_hwnd, bounds);
            _timer.Start();
        }

        public void Hide()
        {
            _timer.Stop();
            _target = 0;
            if (!_disposed && _window.IsVisible) _window.Hide();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            try { _window.Close(); } catch (InvalidOperationException) { }
        }
    }
}
