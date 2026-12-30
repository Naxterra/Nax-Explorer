using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NaxExplorer.Controls;
using NaxExplorer.Core;
using NaxExplorer.Search;
using NaxExplorer.Services;
using NaxExplorer.Shell;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Graphics;
using Windows.System;

namespace NaxExplorer;

/// <summary>An entry of the sidebar.</summary>
public sealed class SidebarEntry
{
    public required string Glyph { get; init; }

    public required string Label { get; init; }

    public required string Location { get; init; }

    public Brush? Brush { get; init; }

    public double Used { get; init; }

    public Brush? UsageBrush { get; init; }

    public string Detail { get; init; } = "";

    public Visibility UsageVisibility => UsageBrush is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Entries for places Windows lists itself, such as the Recycle Bin or Network. They open in the app like folders,
    /// but nothing can be copied into them, and they are no target in the folder chooser.
    /// </summary>
    public bool IsShellPlace { get; init; }

    /// <summary>For quick access entries: the entry as the settings store it, a key such as "::Downloads" or a path.</summary>
    public string? QuickKey { get; init; }
}

public sealed partial class MainWindow : Window
{
    private readonly Native.SubclassProc _subclass;
    private readonly DispatcherQueueTimerWrapper _messageTimer;
    private readonly DispatcherQueueTimerWrapper _previewTimer;
    private readonly DispatcherQueueTimerWrapper _deviceChangeTimer;
    private uint _lastDriveMask;
    private int _cloudLoadGeneration;
    private int _drivesLoadGeneration;
    private FilePane _active;
    private HashSet<string> _cut = new(StringComparer.OrdinalIgnoreCase);
    private WindowPlacement? _normalPlacement;
    private bool _settingsOpen;
    private bool _closed;
    private readonly Dictionary<TreeViewNode, Task> _treeLoads = [];
    private List<CloudFolder> _lastCloudFolders = [];
    private List<FileEntry> _lastDrives = [];
    private CancellationTokenSource? _treeLifetimeCts;
    private CancellationTokenSource? _treeSyncCts;
    private int _treeGeneration;

    public MainWindow(string? startPath)
    {
        InitializeComponent();
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        RestorePlacement();
        AppWindow.Changed += (_, args) =>
        {
            if ((args.DidPositionChange || args.DidSizeChange)
                && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }
                && AppWindow.Size.Width > 400 && AppWindow.Size.Height > 300)
            {
                _normalPlacement = new WindowPlacement { X = AppWindow.Position.X, Y = AppWindow.Position.Y, Width = AppWindow.Size.Width, Height = AppWindow.Size.Height };
            }
        };
        _messageTimer = new DispatcherQueueTimerWrapper(DispatcherQueue, TimeSpan.FromSeconds(5), () => Message.IsOpen = false);
        _previewTimer = new DispatcherQueueTimerWrapper(DispatcherQueue, TimeSpan.FromMilliseconds(120), UpdatePreview);
        _deviceChangeTimer = new DispatcherQueueTimerWrapper(DispatcherQueue, TimeSpan.FromMilliseconds(400), RefreshDrivesAndCloud);
        _lastDriveMask = Native.GetLogicalDrives();

        // Shell submenus such as "Send to" are filled only when the window passes menu messages to the shell menu.
        // Device arrival/removal refreshes mounted drives and cloud mounts such as Google Drive when they appear after startup.
        _subclass = (hwnd, message, wParam, lParam, _, _) =>
        {
            if (message == Native.WM_DEVICECHANGE)
            {
                nuint eventType = unchecked((nuint)wParam.ToInt64());
                bool relevant = eventType is Native.DBT_DEVICEARRIVAL or Native.DBT_DEVICEREMOVECOMPLETE
                    || (eventType == Native.DBT_DEVNODES_CHANGED && Native.GetLogicalDrives() != _lastDriveMask);
                if (relevant)
                {
                    DispatcherQueue.SafeEnqueue(() =>
                    {
                        if (!_closed) _deviceChangeTimer.Restart();
                    });
                }
            }
            return ShellContextMenu.TryHandleMessage(message, wParam, lParam, out IntPtr result) ? result : Native.DefSubclassProc(hwnd, message, wParam, lParam);
        };
        Native.SetWindowSubclass(Hwnd, _subclass, 1, 0);
        Root.Loaded += (_, _) =>
        {
            ObserveRasterizationScale();
            _ = PromptArchiveEngineIfNeededAsync();
        };
        ApplyTheme();
        Root.ActualThemeChanged += (_, _) =>
        {
            LeftPane.ApplyDisplaySettings(reload: false);
            RightPane.ApplyDisplaySettings(reload: false);
            BuildSidebar();
        };

        AppSettings settings = Settings;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LeftPane.Initialize(this, StartTabs(settings.LeftStart, settings.Left, home), startPath, home);
        RightPane.Initialize(this, StartTabs(settings.RightStart, settings.Right, home), null, PathTools.ThisPc);
        _active = LeftPane;
        SetActivePane(LeftPane);
        UpdateTitle();
        SidebarColumn.Width = new GridLength(Math.Clamp(settings.SidebarWidth, 160, 480));
        PreviewColumn.Width = new GridLength(Math.Clamp(settings.PreviewWidth, 220, 900));
        ApplyLayout();
        BuildSidebar();
        UpdateAiCard();
        Preview.Attach(this);
        Viewer.Attach(this);

        Action<IndexerStatus> statusChanged = _ => DispatcherQueue.SafeEnqueue(UpdateAiCard);
        Action availabilityChanged = () => DispatcherQueue.SafeEnqueue(UpdateAiCard);
        App.Instance!.Search.StatusChanged += statusChanged;
        App.Instance.Search.AvailabilityChanged += availabilityChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            CancelTreeSync();
            ResetTreeLifetime(recreate: false);
            SaveState();
            App.Instance.Search.StatusChanged -= statusChanged;
            App.Instance.Search.AvailabilityChanged -= availabilityChanged;
            _messageTimer.Stop();
            _previewTimer.Stop();
            _deviceChangeTimer.Stop();
            if (_observedRoot is not null) _observedRoot.Changed -= XamlRoot_Changed;
            _observedRoot = null;
            Preview.StopBackgroundWork();
            LeftPane.StopBackgroundWork();
            RightPane.StopBackgroundWork();
            Native.RemoveWindowSubclass(Hwnd, _subclass, 1);
        };
        // Listed with Windows' open folder windows, so "Show in folder" in other programs finds this window and the
        // file it names gets selected here.
        _shellWindow = new ShellWindowRegistration(Hwnd, (name, only) => DispatcherQueue.SafeEnqueue(() =>
        {
            _active.SelectFromShell(name, only);
            BringToFront();
        }));
        Closed += (_, _) => _shellWindow.Dispose();
        bool firstActivation = true;
        Activated += (_, args) =>
        {
            // Switching to another window keeps the selection, as in Explorer, so the user finds it again on return.
            bool active = args.WindowActivationState != WindowActivationState.Deactivated;
            _windowActive = active;
            _shellWindow.Activated(active);
            if (!active) return;
            uint currentDrives = Native.GetLogicalDrives();
            if (currentDrives != _lastDriveMask)
            {
                _lastDriveMask = currentDrives;
                _deviceChangeTimer.Restart();
            }
            _active.UpdateCutMarks();
            // On its first activation the window gives the focus to its first control; the list takes it back, so
            // typing works right away.
            if (firstActivation) _active.FocusListSoon();
            firstActivation = false;
        };
        LeftPane.FocusAfterFirstLoad = true;
        KeyboardHook.Install(App.OnHookedKey);
    }

    /// <summary>F7 from the keyboard hook: copy to the other pane, unless a modal dialog, text box, or the viewer has the focus.</summary>
    internal bool HandleHookedKey(int virtualKey)
    {
        if (virtualKey != 0x76 || Viewer.Visibility == Visibility.Visible || Root.XamlRoot is null || HasOpenDialog()) return false;
        if (IsTextInput(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject)) return false;
        if (Native.IsKeyDown(0x11) || Native.IsKeyDown(0x12)) return false;
        DispatcherQueue.SafeEnqueue(() => _active.TransferToOtherPane(move: false));
        return true;
    }

    private bool HasOpenDialog()
    {
        if (_settingsOpen || Root.XamlRoot is null) return _settingsOpen;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot))
        {
            if (popup.Child is ContentDialog) return true;
        }
        for (var node = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ContentDialog) return true;
        }
        return false;
    }

    internal IntPtr Hwnd { get; }

    private XamlRoot? _observedRoot;
    private double _rasterizationScale = 1;

    private void ObserveRasterizationScale()
    {
        if (_observedRoot == Root.XamlRoot) return;
        if (_observedRoot is not null) _observedRoot.Changed -= XamlRoot_Changed;
        _observedRoot = Root.XamlRoot;
        if (_observedRoot is null) return;
        _rasterizationScale = _observedRoot.RasterizationScale;
        _observedRoot.Changed += XamlRoot_Changed;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double scale = sender.RasterizationScale;
        if (scale == _rasterizationScale) return;
        _rasterizationScale = scale;
        DispatcherQueue.SafeEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_observedRoot is null || scale != _observedRoot.RasterizationScale) return;
            LeftPane.RefreshImagesForDpi();
            RightPane.RefreshImagesForDpi();
            _previewTimer.Restart();
            Viewer.OnRasterizationScaleChanged();
        });
    }

    internal AppSettings Settings => App.Instance!.Settings;

    internal bool IsDark => Root.ActualTheme == ElementTheme.Dark;

    internal FilePane ActivePane => _active;
    private bool _windowActive;
    internal bool IsWindowActive => _windowActive || Native.GetForegroundWindow() == Hwnd;

    internal HashSet<string> CutPaths => _cut;

    // ---------------------------------------------------------------- window

    private void RestorePlacement()
    {
        if (Settings.Window is { Width: > 400, Height: > 300 } placement && App.Instance!.Windows.Count == 0)
        {
            var area = DisplayArea.GetFromRect(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height), DisplayAreaFallback.Nearest);
            RectInt32 work = area.WorkArea;
            int width = Math.Min(placement.Width, work.Width), height = Math.Min(placement.Height, work.Height);
            int x = Math.Clamp(placement.X, work.X, work.X + work.Width - width), y = Math.Clamp(placement.Y, work.Y, work.Y + work.Height - height);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            _normalPlacement = new WindowPlacement { X = x, Y = y, Width = width, Height = height };
            if (placement.Maximized && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        }
        else
        {
            AppWindow.Resize(new SizeInt32(1600, 960));
        }
    }

    private void SaveState()
    {
        AppSettings settings = Settings;
        settings.Left = LeftPane.Save();
        settings.Right = RightPane.Save();
        settings.SidebarWidth = SidebarColumn.ActualWidth;
        if (settings.ShowPreview) settings.PreviewWidth = PreviewColumn.ActualWidth;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Restored)
            {
                settings.Window = new WindowPlacement { X = AppWindow.Position.X, Y = AppWindow.Position.Y, Width = AppWindow.Size.Width, Height = AppWindow.Size.Height, Maximized = false };
            }
            else if (presenter.State == OverlappedPresenterState.Maximized)
            {
                WindowPlacement baseBounds = _normalPlacement ?? settings.Window ?? new WindowPlacement { X = AppWindow.Position.X, Y = AppWindow.Position.Y, Width = AppWindow.Size.Width, Height = AppWindow.Size.Height };
                settings.Window = new WindowPlacement { X = baseBounds.X, Y = baseBounds.Y, Width = baseBounds.Width, Height = baseBounds.Height, Maximized = true };
            }
        }
        App.Instance!.SaveSettings();
    }

    internal void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        Native.SetForegroundWindow(Hwnd);
    }

    internal void OpenInNewTab(string path)
    {
        _active.OpenTab(path);
        _active.FocusList();
    }

    /// <summary>Selects items in the active pane, as soon as its folder is shown.</summary>
    internal void SelectInActivePane(IReadOnlyList<string> paths)
    {
        for (int i = 0; i < paths.Count; i++) _active.SelectFromShell(paths[i], only: i == 0);
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = Settings.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        AppWindow.TitleBar.PreferredTheme = Settings.Theme switch
        {
            "light" => TitleBarTheme.Light,
            "dark" => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode,
        };
    }

    private void ApplyLayout()
    {
        bool dual = Settings.DualPane;
        RightPane.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        PaneSplitter.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        PaneGapColumn.Width = new GridLength(dual ? 6 : 0);
        RightColumn.Width = dual ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        if (!dual) LeftColumn.Width = new GridLength(1, GridUnitType.Star);
        if (!dual && _active == RightPane) SetActivePane(LeftPane);
        DualToggle.IsChecked = dual;
        // With one pane, copy and move ask for the folder instead of using the other pane, so they stay available.
        CopyOtherButton.IsEnabled = MoveOtherButton.IsEnabled = true;
        bool preview = Settings.ShowPreview;
        Preview.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        PreviewGapColumn.Width = new GridLength(preview ? 6 : 0);
        PreviewColumn.Width = preview ? new GridLength(Math.Clamp(Settings.PreviewWidth, 220, 900)) : new GridLength(0);
        PreviewToggle.IsChecked = preview;
        if (preview) UpdatePreview();
        bool tree = Settings.ShowFolderTree;
        FlatSidebar.Visibility = tree ? Visibility.Collapsed : Visibility.Visible;
        TreeSidebar.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        if (tree)
        {
            if (_treeLifetimeCts is null) _treeLifetimeCts = new CancellationTokenSource();
            if (FolderTree.RootNodes.Count == 0 && (_lastCloudFolders.Count > 0 || _lastDrives.Count > 0)) RebuildFolderTree(reset: false, sync: true);
            else if (Settings.SyncFolderTree) _ = SyncTreeToLocationAsync(_active.Location);
            else CancelTreeSync();
        }
        else
        {
            CancelTreeSync();
            if (FolderTree.RootNodes.Count > 0 || _treeLifetimeCts is not null)
            {
                ResetTreeLifetime(recreate: false);
                FolderTree.RootNodes.Clear();
            }
        }
    }

    // ---------------------------------------------------------------- panes

    internal void SetActivePane(FilePane pane)
    {
        if (pane.Visibility != Visibility.Visible) return;
        bool changed = _active != pane;
        _active = pane;
        LeftPane.SetActive(pane == LeftPane && Settings.DualPane);
        RightPane.SetActive(pane == RightPane);
        if (changed)
        {
            UpdateTitle();
            if (pane.IsSelectingWithMouse) OnPaneMouseSelectionStarted(pane);
            else
            {
                Preview.PrepareSelection(pane.SelectedItems, pane.PreviewLocation);
                _previewTimer.Restart();
            }
            _shellWindow?.Navigated(pane.Location);
            if (Settings.ShowFolderTree && Settings.SyncFolderTree) _ = SyncTreeToLocationAsync(pane.Location);
        }
    }

    /// <summary>The tabs a pane opens with: the last session's, or one tab at the start folder chosen in the settings.</summary>
    private static PaneSettings StartTabs(string startSetting, PaneSettings saved, string home)
    {
        string? start = AppSettings.StartPlace(startSetting, home);
        if (start is null) return saved;
        return new PaneSettings { Tabs = [start], ActiveTab = 0, View = saved.View, Sort = saved.Sort, Descending = saved.Descending };
    }

    /// <summary>
    /// The last tab of a pane was closed. In dual-pane mode that pane closes: the right one simply disappears, and when
    /// the left one is closed it takes over the right pane's tabs. With a single pane the window closes, as in Explorer.
    /// </summary>
    internal void CloseLastTab(FilePane pane)
    {
        if (!Settings.DualPane)
        {
            Close();
            return;
        }
        if (pane == LeftPane)
        {
            var (locations, active) = RightPane.TabLocations();
            LeftPane.ResetTabs(locations, active);
        }
        Settings.DualPane = false;
        ApplyLayout();
        SetActivePane(LeftPane);
        LeftPane.FocusListSoon();
        App.Instance!.SaveSettings();
    }

    internal FilePane? OtherPane(FilePane pane) => !Settings.DualPane ? null : pane == LeftPane ? RightPane : LeftPane;

    internal async void OpenInOtherPane(FilePane pane, string location)
    {
        if (!Settings.DualPane)
        {
            Settings.DualPane = true;
            ApplyLayout();
        }
        FilePane other = OtherPane(pane)!;
        await other.NavigateAsync(location);
    }

    private readonly ShellWindowRegistration _shellWindow;

    internal void OnPaneLocationChanged(FilePane pane)
    {
        if (pane != _active) return;
        Preview.PrepareSelection(pane.SelectedItems, pane.PreviewLocation);
        UpdateTitle();
        _shellWindow?.Navigated(pane.Location);
        // Another tab or folder in the active pane: the details panel shows that folder now. The address bar reports
        // the same folder again when its names arrive. Shell names can arrive after the first preview, so refresh
        // those too rather than leaving a parsing GUID in the heading.
        if (PathTools.IsShellPlace(pane.Location) || !string.Equals(pane.PreviewLocation, _previewFolder, StringComparison.OrdinalIgnoreCase)) _previewTimer.Restart();
        if (Settings.ShowFolderTree && Settings.SyncFolderTree) _ = SyncTreeToLocationAsync(pane.Location);
    }

    /// <summary>The folder the details panel was last filled for.</summary>
    private string? _previewFolder;

    internal void OnPaneSelectionChanged(FilePane pane)
    {
        if (pane != _active || pane.IsSelectingWithMouse || LeftPane.IsDraggingItems || RightPane.IsDraggingItems) return;
        // Retire the old read now, before the debounce timer can fire. Its text or
        // bitmap must not land during the user's next click and block that paint.
        Preview.PrepareSelection(pane.SelectedItems, pane.PreviewLocation);
        _previewTimer.Restart();
    }

    internal void OnPaneMouseSelectionStarted(FilePane pane)
    {
        if (pane != _active) return;
        _previewTimer.Stop();
        Preview.StopBackgroundWork();
    }

    internal void OnFolderSortChanged(FilePane source, string location, SortColumn column, bool descending) =>
        App.Instance?.SyncFolderSort(source, location, column, descending);

    internal void ApplyExternalSort(FilePane source, string location, SortColumn column, bool descending)
    {
        if (LeftPane != source) LeftPane.ApplyExternalSort(location, column, descending);
        if (RightPane != source) RightPane.ApplyExternalSort(location, column, descending);
    }

    private void UpdateTitle()
    {
        string location = _active.Location;
        string name = _active.IsSearchOpen ? Loc.T("SearchResults") : FilePane.PlaceName(location);
        Title = $"{name} - Nax-Explorer";
        // Written with the names Windows shows, as C:\Benutzer\Anna; the names come from the cache the address bar fills.
        TitleLocation.Text = PathTools.IsThisPc(location) ? Loc.T("ThisPC") : ShellNames.KnownPath(CompressedFolders.LogicalLocation(location));
    }

    /// <summary>Refreshes every pane that shows a folder, for example after files were copied into it.</summary>
    internal void RefreshPanesShowing(string folder)
    {
        foreach (MainWindow window in App.Instance!.Windows)
        {
            window.InvalidatePreviewTotals(folder);
            if (window.Settings.ShowFolderTree) _ = window.RefreshTreeFolderAsync(folder);
            foreach (FilePane pane in new[] { window.LeftPane, window.RightPane })
            {
                if ((pane.Folder is { } shown && PathTools.SameLocation(shown, folder))
                    || (PathTools.IsShellPlace(pane.Location) && PathTools.SameLocation(pane.Location, folder))) pane.ScheduleRefresh();
            }
        }
    }

    internal void OnPaneContentsChanged(string folder, FolderChanges changes)
    {
        bool folderChanged = changes.Added.Any(e => e.Kind == EntryKind.Folder)
            || changes.Removed.Any(e => e.Kind == EntryKind.Folder)
            || changes.Changed.Any(e => e.Kind == EntryKind.Folder);
        // Recursive totals can describe an ancestor of the changed folder, including in another window.
        foreach (MainWindow window in App.Instance!.Windows)
        {
            window.InvalidatePreviewTotals(folder, changes);
            if (folderChanged && window.Settings.ShowFolderTree) _ = window.RefreshTreeFolderAsync(folder);
        }
    }

    internal void OnPaneReloaded(FilePane pane)
    {
        // Opening or reloading another pane is not a change to this window's selected file.
        if (pane != _active) return;
        Preview.Reload();
        _previewTimer.Restart();
    }

    private void InvalidatePreviewTotals(string folder, FolderChanges? changes = null)
    {
        if (Preview.InvalidateTotals(folder, changes)) _previewTimer.Restart();
    }

    internal void RefreshPreviewSoon() => _previewTimer.Restart();

    internal void SetCutPaths(IReadOnlyList<string> paths)
    {
        _cut = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        LeftPane.UpdateCutMarks();
        RightPane.UpdateCutMarks();
    }

    private static readonly ActiveMutationTracker ActiveMutations = new();

    internal static bool OverlapsActiveMutation(string? path) => ActiveMutations.Overlaps(path);

    internal static bool TryBeginActiveMutation(
        IReadOnlyList<string> writePaths,
        out ActiveMutationLease? lease,
        IReadOnlyList<string>? readPaths = null,
        string? targetContainer = null)
    {
        if (!ActiveMutations.TryBegin(writePaths, out lease, readPaths, targetContainer)) return false;
        if (lease is null || lease.WritePaths.Length == 0) return true;
        string[] fsWrites = FilesystemWritePaths(lease);
        foreach (MainWindow window in App.Instance!.Windows)
        {
            if (fsWrites.Length > 0)
            {
                window.LeftPane.CancelFolderSizesFor(fsWrites);
                window.RightPane.CancelFolderSizesFor(fsWrites);
            }
            if (OverlapsActiveMutation(window._active.PreviewLocation)
                || window._active.SelectedItems.Any(i => OverlapsActiveMutation(i.Entry.FullPath)))
            {
                window._previewTimer.Stop();
                window.Preview.StopBackgroundWork();
            }
        }
        return true;
    }

    internal static void EndActiveMutation(ActiveMutationLease? lease)
    {
        if (lease is null || lease.IsEmpty) return;
        ActiveMutations.End(lease);
        if (lease.WritePaths.Length == 0) return;
        bool hasFsWrites = FilesystemWritePaths(lease).Length > 0;
        foreach (MainWindow window in App.Instance!.Windows)
        {
            if (hasFsWrites)
            {
                window.LeftPane.ResumeFolderSizesAfterMutation();
                window.RightPane.ResumeFolderSizesAfterMutation();
            }
            window._previewTimer.Restart();
        }
    }

    private static string[] FilesystemWritePaths(ActiveMutationLease? lease)
    {
        if (lease is null || lease.WritePaths.Length == 0) return [];
        var result = new List<string>(lease.WritePaths.Length);
        foreach (string path in lease.WritePaths)
        {
            if (CompressedFolders.TrySplit(path, out string archive, out _)) result.Add(archive);
            else if (!PathTools.IsShellPlace(path)) result.Add(path);
        }
        return [.. result];
    }

    private void UpdatePreview()
    {
        if (!Settings.ShowPreview || _active.IsSelectingWithMouse || LeftPane.IsDraggingItems || RightPane.IsDraggingItems || IsViewerOpen) return;
        if (OverlapsActiveMutation(_active.PreviewLocation) || _active.SelectedItems.Any(i => OverlapsActiveMutation(i.Entry.FullPath))) return;
        _previewFolder = _active.PreviewLocation;
        Preview.Show(_active.SelectedItems, _previewFolder);
    }

    internal void ShowViewer(IReadOnlyList<string> pictures, int index, FilePane source)
    {
        _previewTimer.Stop();
        Preview.StopBackgroundWork();
        LeftPane.IsEnabled = RightPane.IsEnabled = false;
        Viewer.Open(pictures, index, source);
    }

    internal bool IsViewerOpen => Viewer.Visibility == Visibility.Visible;

    internal void OnViewerClosed()
    {
        LeftPane.IsEnabled = RightPane.IsEnabled = true;
        _previewTimer.Restart();
    }

    // ---------------------------------------------------------------- messages

    internal void ShowMessage(string text, InfoBarSeverity severity)
    {
        Message.Severity = severity;
        Message.Message = text;
        Message.IsOpen = true;
        _messageTimer.Restart();
    }

    // ---------------------------------------------------------------- sidebar

    private void BuildSidebar()
    {
        BuildQuickAccess();
        _ = LoadCloudAsync();
        _ = LoadDrivesAsync();
    }

    private void BuildQuickAccess()
    {
        bool dark = IsDark;
        Brush Color(byte r, byte g, byte b) => new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var specials = new Dictionary<string, SidebarEntry>
        {
            [QuickAccessList.Home] = new() { QuickKey = QuickAccessList.Home, Glyph = "", Label = Loc.T("Home"), Location = profile, Brush = Color(0x3B, 0x82, 0xF6) },
            [QuickAccessList.Desktop] = new() { QuickKey = QuickAccessList.Desktop, Glyph = "", Label = Loc.T("Desktop"), Location = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Brush = Color(0x06, 0xB6, 0xD4) },
            [QuickAccessList.Downloads] = new() { QuickKey = QuickAccessList.Downloads, Glyph = "", Label = Loc.T("Downloads"), Location = Path.Combine(profile, "Downloads"), Brush = Color(0x10, 0xB9, 0x81) },
            [QuickAccessList.Documents] = new() { QuickKey = QuickAccessList.Documents, Glyph = "", Label = Loc.T("Documents"), Location = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Brush = Color(0x63, 0x66, 0xF1) },
            [QuickAccessList.Pictures] = new() { QuickKey = QuickAccessList.Pictures, Glyph = "", Label = Loc.T("Pictures"), Location = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Brush = Color(0xEC, 0x48, 0x99) },
            [QuickAccessList.Music] = new() { QuickKey = QuickAccessList.Music, Glyph = "", Label = Loc.T("Music"), Location = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Brush = Color(0xF5, 0x9E, 0x0B) },
            [QuickAccessList.Videos] = new() { QuickKey = QuickAccessList.Videos, Glyph = "", Label = Loc.T("Videos"), Location = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Brush = Color(0x8B, 0x5C, 0xF6) },
            [QuickAccessList.RecycleBin] = new() { QuickKey = QuickAccessList.RecycleBin, Glyph = "", Label = Loc.T("RecycleBin"), Location = PathTools.ShellPlace(ShellFolderReader.RecycleBin), Brush = Color(0x94, 0xA3, 0xB8), IsShellPlace = true },
        };
        Brush folderBrush = new SolidColorBrush(Palette.Of(FileCategory.Folder, dark));
        var quick = new List<SidebarEntry>();
        foreach (string key in QuickAccessList.Current(Settings))
        {
            if (specials.TryGetValue(key, out SidebarEntry? special))
            {
                if (special.IsShellPlace || Directory.Exists(special.Location)) quick.Add(special);
                continue;
            }
            // The stored name shows at once; Windows is asked in the background, because a folder on a share that does
            // not answer can take seconds and must not freeze the window.
            quick.Add(new SidebarEntry { Glyph = "", Label = ShellNames.Known(key), Location = key, Brush = folderBrush, QuickKey = key });
        }
        QuickList.ItemsSource = quick;
        TreeQuickList.ItemsSource = quick;
        if (quick.Any(e => !QuickAccessList.IsKey(e.QuickKey!))) _ = NameQuickFoldersAsync(quick);
    }

    private async Task NameQuickFoldersAsync(List<SidebarEntry> quick)
    {
        string[] names = await Task.Run(() => quick.Select(e => QuickAccessList.IsKey(e.QuickKey!) ? e.Label : ShellNames.OfFolder(e.Location)).ToArray());
        if (!ReferenceEquals(QuickList.ItemsSource, quick) || quick.Select(e => e.Label).SequenceEqual(names)) return;
        List<SidebarEntry> named = quick.Select((e, i) => e.QuickKey is { } key && QuickAccessList.IsKey(key) ? e
            : new SidebarEntry { Glyph = e.Glyph, Label = names[i], Location = e.Location, Brush = e.Brush, QuickKey = e.QuickKey }).ToList();
        QuickList.ItemsSource = named;
        TreeQuickList.ItemsSource = named;
    }

    /// <summary>
    /// Shows the folders of cloud sync apps, such as Nextcloud, OneDrive or Proton Drive, in their own section. Drives
    /// are asked in the background to find Google Drive; the result is shared with the lists for the status marks.
    /// </summary>
    private void RefreshDrivesAndCloud()
    {
        if (_closed) return;
        _lastDriveMask = Native.GetLogicalDrives();
        _ = LoadCloudAsync();
        _ = LoadDrivesAsync();
        if (PathTools.IsThisPc(LeftPane.Location)) LeftPane.ScheduleRefresh();
        if (PathTools.IsThisPc(RightPane.Location)) RightPane.ScheduleRefresh();
    }

    private async Task LoadCloudAsync()
    {
        int generation = ++_cloudLoadGeneration;
        _lastDriveMask = Native.GetLogicalDrives();
        try
        {
            if (_lastCloudFolders.Count == 0 && CloudRoots.Folders.Count > 0) ShowCloud(CloudRoots.Folders);
            List<CloudFolder> found = await Task.Run(() => CloudFolders.Find(withDrives: true));
            if (_closed || generation != _cloudLoadGeneration) return;
            CloudRoots.Set(found);
            if (!found.SequenceEqual(_lastCloudFolders))
            {
                ShowCloud(found);
                LeftPane.RefreshCloudMarks();
                RightPane.RefreshCloudMarks();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write(ex);
        }
    }

    private void ShowCloud(IReadOnlyList<CloudFolder> folders)
    {
        _lastCloudFolders = [.. folders];
        CloudList.ItemsSource = folders.Select(f => new SidebarEntry
        {
            Glyph = "",
            Label = f.Name,
            Location = f.Path,
            Brush = new SolidColorBrush(ProviderColor(f.Provider)),
        }).ToList();
        CloudHeader.Visibility = CloudList.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.ShowFolderTree) RebuildFolderTree(reset: false, sync: FolderTree.RootNodes.Count == 0);
    }

    /// <summary>The colour each cloud app is known by, so its entry is found at a glance.</summary>
    private static Windows.UI.Color ProviderColor(string provider)
    {
        string id = provider.ToLowerInvariant();
        (byte r, byte g, byte b) = id switch
        {
            _ when id.StartsWith("nextcloud") => ((byte)0x00, (byte)0x82, (byte)0xC9),
            _ when id.StartsWith("onedrive") => ((byte)0x00, (byte)0x78, (byte)0xD4),
            _ when id.StartsWith("dropbox") => ((byte)0x00, (byte)0x61, (byte)0xFF),
            _ when id.StartsWith("proton") => ((byte)0x6D, (byte)0x4A, (byte)0xFF),
            _ when id.StartsWith("google") || id.StartsWith("drivefs") => ((byte)0x34, (byte)0xA8, (byte)0x53),
            _ when id.StartsWith("icloud") => ((byte)0x36, (byte)0x93, (byte)0xF3),
            _ => ((byte)0x38, (byte)0xBD, (byte)0xF8),
        };
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private async Task LoadDrivesAsync()
    {
        int generation = ++_drivesLoadGeneration;
        _lastDriveMask = Native.GetLogicalDrives();
        try
        {
            List<FileEntry> drives = await Task.Run(DirectoryReader.ReadDrives);
            if (_closed || generation != _drivesLoadGeneration) return;
            _lastDrives = drives;
            DriveList.ItemsSource = drives.Select(d =>
            {
                double used = d.Size > 0 ? 1 - (double)d.FreeBytes / d.Size : 0;
                string label = d.Label.Length > 0 ? d.Label : Loc.Drive(d.DriveType);
                return new SidebarEntry
                {
                    Glyph = d.DriveType switch { DriveType.Network => "", DriveType.Removable => "", DriveType.CDRom => "", _ => "" },
                    Label = $"{label} ({d.Name})",
                    Location = d.FullPath,
                    Brush = new SolidColorBrush(Palette.Of(FileCategory.DiskImage, IsDark)),
                    Used = used,
                    UsageBrush = d.Size > 0 ? new SolidColorBrush(Palette.Usage(used)) : null,
                    Detail = d.Size > 0 ? Loc.F("DriveFree", SizeFormat.Format(d.FreeBytes), SizeFormat.Format(d.Size)) : "",
                };
            }).Append(new SidebarEntry
            {
                // The computers and shares of the local network, as under "Netzwerk" in Explorer.
                Glyph = "",
                Label = Loc.T("Network"),
                Location = PathTools.ShellPlace(NetworkPlace),
                Brush = new SolidColorBrush(Palette.Of(FileCategory.DiskImage, IsDark)),
                IsShellPlace = true,
            }).ToList();
            if (Settings.ShowFolderTree) RebuildFolderTree(reset: false, sync: FolderTree.RootNodes.Count == 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write(ex);
        }
    }

    // ---------------------------------------------------------------- folder tree

    private void ResetTreeLifetime(bool recreate)
    {
        _treeGeneration++;
        _treeLoads.Clear();
        if (_treeLifetimeCts is { } old)
        {
            _treeLifetimeCts = null;
            try { old.Cancel(); }
            catch (ObjectDisposedException) { }
            old.Dispose();
        }
        if (recreate && !_closed) _treeLifetimeCts = new CancellationTokenSource();
    }

    private CancellationToken CurrentTreeToken()
    {
        _treeLifetimeCts ??= new CancellationTokenSource();
        return _treeLifetimeCts.Token;
    }

    private void CancelTreeSync()
    {
        if (_treeSyncCts is not { } cts) return;
        _treeSyncCts = null;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static Models.FolderTreeNode? PayloadOf(TreeViewNode? node) => node?.Content as Models.FolderTreeNode;

    private static TreeViewNode CreateTreeViewNode(Models.FolderTreeNode payload, bool hasUnrealizedChildren) => new()
    {
        Content = payload,
        HasUnrealizedChildren = hasUnrealizedChildren,
    };

    private void RebuildFolderTree(bool reset, bool sync)
    {
        if (_closed || !Settings.ShowFolderTree) return;
        bool hadZeroRoots = FolderTree.RootNodes.Count == 0;
        string? previousBestRoot = FolderTreeReader.BestRoot(FolderTree.RootNodes.Select(r => PayloadOf(r)?.Location).OfType<string>(), _active.Location);
        bool dark = IsDark;
        Brush diskBrush = new SolidColorBrush(Palette.Of(FileCategory.DiskImage, dark));
        Brush folderBrush = new SolidColorBrush(Palette.Of(FileCategory.Folder, dark));
        var existingByLocation = new Dictionary<string, TreeViewNode>(StringComparer.OrdinalIgnoreCase);
        if (reset)
        {
            ResetTreeLifetime(recreate: true);
            FolderTree.SelectedNode = null;
            FolderTree.RootNodes.Clear();
        }
        else
        {
            if (_treeLifetimeCts is null) _treeLifetimeCts = new CancellationTokenSource();
            foreach (TreeViewNode node in FolderTree.RootNodes)
            {
                if (PayloadOf(node) is { } payload) existingByLocation.TryAdd(payload.Location, node);
            }
        }

        var desired = new List<TreeViewNode>();
        var seenLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CloudFolder cloud in _lastCloudFolders)
        {
            if (!seenLocations.Add(cloud.Path)) continue;
            Brush cloudBrush = new SolidColorBrush(ProviderColor(cloud.Provider));
            if (existingByLocation.TryGetValue(cloud.Path, out TreeViewNode? existing) && PayloadOf(existing) is { } existingPayload)
            {
                existingPayload.Label = cloud.Name;
                existingPayload.Glyph = "";
                existingPayload.Brush = cloudBrush;
                existingPayload.Detail = null;
                UpdateTreeFolderBrushes(existing.Children, folderBrush);
                desired.Add(existing);
            }
            else
            {
                desired.Add(CreateTreeViewNode(new Models.FolderTreeNode(cloud.Name, cloud.Path, "", cloudBrush, isRoot: true), hasUnrealizedChildren: true));
            }
        }
        foreach (FileEntry drive in _lastDrives)
        {
            if (!seenLocations.Add(drive.FullPath)) continue;
            string label = drive.Label.Length > 0 ? drive.Label : Loc.Drive(drive.DriveType);
            string fullLabel = $"{label} ({drive.Name})";
            string? detail = drive.Size > 0 ? Loc.F("DriveFree", SizeFormat.Format(drive.FreeBytes), SizeFormat.Format(drive.Size)) : null;
            string glyph = drive.DriveType switch { DriveType.Network => "", DriveType.Removable => "", DriveType.CDRom => "", _ => "" };
            if (existingByLocation.TryGetValue(drive.FullPath, out TreeViewNode? existing) && PayloadOf(existing) is { } existingPayload)
            {
                existingPayload.Label = fullLabel;
                existingPayload.Glyph = glyph;
                existingPayload.Brush = diskBrush;
                existingPayload.Detail = detail;
                UpdateTreeFolderBrushes(existing.Children, folderBrush);
                desired.Add(existing);
            }
            else
            {
                desired.Add(CreateTreeViewNode(new Models.FolderTreeNode(fullLabel, drive.FullPath, glyph, diskBrush, isRoot: true, detail: detail), hasUnrealizedChildren: true));
            }
        }
        string networkLocation = PathTools.ShellPlace(NetworkPlace);
        if (existingByLocation.TryGetValue(networkLocation, out TreeViewNode? existingNetwork) && PayloadOf(existingNetwork) is { } networkPayload)
        {
            networkPayload.Label = Loc.T("Network");
            networkPayload.Glyph = "";
            networkPayload.Brush = diskBrush;
            networkPayload.Detail = null;
            desired.Add(existingNetwork);
        }
        else
        {
            desired.Add(CreateTreeViewNode(new Models.FolderTreeNode(Loc.T("Network"), networkLocation, "", diskBrush, isShellPlace: true, isRoot: true), hasUnrealizedChildren: false));
        }

        ReconcileNodeList(FolderTree.RootNodes, desired);
        string? newBestRoot = FolderTreeReader.BestRoot(FolderTree.RootNodes.Select(r => PayloadOf(r)?.Location).OfType<string>(), _active.Location);
        bool rootChanged = !string.Equals(previousBestRoot, newBestRoot, StringComparison.OrdinalIgnoreCase);
        if (Settings.SyncFolderTree && (sync || hadZeroRoots || rootChanged || (FolderTree.SelectedNode is null && newBestRoot is not null)))
            _ = SyncTreeToLocationAsync(_active.Location);
    }

    private static void ReconcileNodeList(IList<TreeViewNode> target, List<TreeViewNode> desired)
    {
        var desiredSet = new HashSet<TreeViewNode>(desired);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i])) target.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            TreeViewNode wanted = desired[i];
            if (i < target.Count && ReferenceEquals(target[i], wanted)) continue;
            int existingIndex = -1;
            for (int j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], wanted))
                {
                    existingIndex = j;
                    break;
                }
            }
            if (existingIndex >= 0) target.RemoveAt(existingIndex);
            target.Insert(i, wanted);
        }
    }

    private static void UpdateTreeFolderBrushes(IEnumerable<TreeViewNode> nodes, Brush folderBrush)
    {
        foreach (TreeViewNode node in nodes)
        {
            if (PayloadOf(node) is { } payload) payload.Brush = folderBrush;
            if (node.Children.Count > 0) UpdateTreeFolderBrushes(node.Children, folderBrush);
        }
    }

    private void FolderTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Node is { } treeNode) _ = EnsureTreeChildrenLoadedAsync(treeNode, CancellationToken.None);
    }

    private Task EnsureTreeChildrenLoadedAsync(TreeViewNode treeNode, CancellationToken token)
    {
        if (_closed || PayloadOf(treeNode) is not { IsShellPlace: false } payload || payload.ChildrenLoaded) return Task.CompletedTask;
        if (_treeLoads.TryGetValue(treeNode, out Task? existing)) return token.CanBeCanceled ? existing.WaitAsync(token) : existing;
        Task load = LoadOrRefreshTreeNodeAsync(treeNode, _treeGeneration, CurrentTreeToken());
        _treeLoads[treeNode] = load;
        return token.CanBeCanceled ? load.WaitAsync(token) : load;
    }

    private async Task LoadOrRefreshTreeNodeAsync(TreeViewNode treeNode, int generation, CancellationToken lifetimeToken)
    {
        if (_closed || PayloadOf(treeNode) is not { IsShellPlace: false } payload) return;
        int refreshVersion = ++payload.RefreshVersion;
        bool showHidden = Settings.ShowHidden;
        bool showProtected = Settings.ShowProtectedFiles;
        try
        {
            List<FolderTreeItem> items = await Task.Run(() => FolderTreeReader.ReadChildren(payload.Location, showHidden, showProtected, lifetimeToken), lifetimeToken);
            if (_closed || generation != _treeGeneration || refreshVersion != payload.RefreshVersion) return;
            Brush folderBrush = new SolidColorBrush(Palette.Of(FileCategory.Folder, IsDark));
            var existingByExact = new Dictionary<string, TreeViewNode>(StringComparer.Ordinal);
            var existingByInsensitive = new Dictionary<string, TreeViewNode>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeViewNode child in treeNode.Children)
            {
                if (PayloadOf(child) is not { } childPayload) continue;
                existingByExact.TryAdd(childPayload.Location, child);
                existingByInsensitive.TryAdd(childPayload.Location, child);
            }

            var desired = new List<TreeViewNode>(items.Count);
            var claimed = new HashSet<TreeViewNode>();
            foreach (FolderTreeItem item in items)
            {
                TreeViewNode? kept = null;
                if (existingByExact.TryGetValue(item.FullPath, out TreeViewNode? exact) && claimed.Add(exact))
                    kept = exact;
                else if (existingByInsensitive.TryGetValue(item.FullPath, out TreeViewNode? ci) && claimed.Add(ci))
                    kept = ci;

                if (kept is not null && PayloadOf(kept) is { } keptPayload)
                {
                    keptPayload.Label = item.Name;
                    keptPayload.Brush = folderBrush;
                    if (!keptPayload.ChildrenLoaded) kept.HasUnrealizedChildren = item.HasSubfolders;
                    desired.Add(kept);
                }
                else
                {
                    desired.Add(CreateTreeViewNode(new Models.FolderTreeNode(item.Name, item.FullPath, "", folderBrush), hasUnrealizedChildren: item.HasSubfolders));
                }
            }

            ReconcileNodeList(treeNode.Children, desired);
            treeNode.HasUnrealizedChildren = false;
            payload.ChildrenLoaded = true;
            if (treeNode.Children.Count == 0) treeNode.IsExpanded = false;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (refreshVersion == payload.RefreshVersion) _treeLoads.Remove(treeNode);
        }
    }

    private async Task SyncTreeToLocationAsync(string? location)
    {
        if (_closed || !Settings.ShowFolderTree || !Settings.SyncFolderTree || FolderTree.RootNodes.Count == 0) return;
        CancelTreeSync();
        using var cts = new CancellationTokenSource();
        _treeSyncCts = cts;
        int generation = _treeGeneration;
        try
        {
            string? bestRoot = FolderTreeReader.BestRoot(FolderTree.RootNodes.Select(r => PayloadOf(r)?.Location).OfType<string>(), location);
            if (bestRoot is null)
            {
                FolderTree.SelectedNode = null;
                return;
            }
            TreeViewNode? current = FolderTree.RootNodes.FirstOrDefault(r => PayloadOf(r) is { } p && PathTools.SameLocation(p.Location, bestRoot));
            if (current is null)
            {
                FolderTree.SelectedNode = null;
                return;
            }
            foreach (string ancestor in FolderTreeReader.AncestorsUnder(bestRoot, location))
            {
                if (cts.IsCancellationRequested || _closed || generation != _treeGeneration || !Settings.ShowFolderTree || !Settings.SyncFolderTree) return;
                await EnsureTreeChildrenLoadedAsync(current, cts.Token);
                if (cts.IsCancellationRequested || _closed || generation != _treeGeneration || !Settings.ShowFolderTree || !Settings.SyncFolderTree) return;
                if (!current.IsExpanded) current.IsExpanded = true;
                TreeViewNode? next = current.Children.FirstOrDefault(c => PayloadOf(c) is { } p && PathTools.SameLocation(p.Location, ancestor));
                if (next is null) break;
                current = next;
            }
            if (cts.IsCancellationRequested || _closed || generation != _treeGeneration || !Settings.ShowFolderTree || !Settings.SyncFolderTree) return;
            FolderTree.SelectedNode = current;
            TreeViewNode selected = current;
            DispatcherQueue.SafeEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_closed || generation != _treeGeneration || !Settings.ShowFolderTree || !Settings.SyncFolderTree
                    || !ReferenceEquals(FolderTree.SelectedNode, selected)) return;
                ScrollTreeNodeIntoView(selected);
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_treeSyncCts, cts)) _treeSyncCts = null;
        }
    }

    private void ScrollTreeNodeIntoView(TreeViewNode node)
    {
        if (FindDescendant<ListViewBase>(FolderTree) is { } list)
        {
            list.ScrollIntoView(node);
            return;
        }
        if (FolderTree.ContainerFromNode(node) is UIElement container) container.StartBringIntoView();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private async Task RefreshTreeFolderAsync(string folder)
    {
        if (_closed || !Settings.ShowFolderTree || string.IsNullOrWhiteSpace(folder) || PathTools.IsVirtualPlace(folder)) return;
        var matches = new List<TreeViewNode>();
        CollectMatchingTreeNodes(FolderTree.RootNodes, folder, matches);
        foreach (TreeViewNode treeNode in matches) await RefreshTreeNodeAsync(treeNode);
    }

    private static void CollectMatchingTreeNodes(IEnumerable<TreeViewNode> nodes, string folder, List<TreeViewNode> matches)
    {
        foreach (TreeViewNode node in nodes)
        {
            if (PayloadOf(node) is not { IsShellPlace: false } payload) continue;
            if (PathTools.SameLocation(payload.Location, folder))
            {
                matches.Add(node);
            }
            if (payload.ChildrenLoaded && node.Children.Count > 0 && PathTools.IsSameOrInside(folder, payload.Location))
                CollectMatchingTreeNodes(node.Children, folder, matches);
        }
    }

    private async Task RefreshTreeNodeAsync(TreeViewNode treeNode)
    {
        if (_closed || PayloadOf(treeNode) is not { IsShellPlace: false } payload) return;
        int generation = _treeGeneration;
        CancellationToken lifetimeToken = CurrentTreeToken();
        if (!payload.ChildrenLoaded)
        {
            bool showHidden = Settings.ShowHidden;
            bool showProtected = Settings.ShowProtectedFiles;
            try
            {
                bool hasChildren = await Task.Run(() =>
                {
                    lifetimeToken.ThrowIfCancellationRequested();
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(payload.Location);
                        return FolderTreeReader.HasSubfolders(payload.Location, attrs, showHidden, showProtected);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return false;
                    }
                }, lifetimeToken);
                if (!_closed && generation == _treeGeneration && !payload.ChildrenLoaded)
                    treeNode.HasUnrealizedChildren = hasChildren;
            }
            catch (OperationCanceledException)
            {
            }
            return;
        }

        if (_treeLoads.TryGetValue(treeNode, out Task? prior))
        {
            try { await prior; }
            catch (OperationCanceledException) { }
            if (_closed || generation != _treeGeneration) return;
        }
        Task refresh = LoadOrRefreshTreeNodeAsync(treeNode, generation, lifetimeToken);
        _treeLoads[treeNode] = refresh;
        await refresh;
    }

    private async void FolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        Models.FolderTreeNode? node = (args.InvokedItem as TreeViewNode)?.Content as Models.FolderTreeNode
            ?? args.InvokedItem as Models.FolderTreeNode;
        if (node is null) return;
        await _active.NavigateAsync(node.Location);
    }

    private static (TreeViewNode? TreeNode, Models.FolderTreeNode? Payload) TreePairFromSource(object? source)
    {
        for (var current = source as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TreeViewItem item)
            {
                if (item.DataContext is TreeViewNode tn && tn.Content is Models.FolderTreeNode p) return (tn, p);
                if (item.Content is Models.FolderTreeNode cp) return (null, cp);
            }
            if (current is FrameworkElement { DataContext: TreeViewNode dtn } && dtn.Content is Models.FolderTreeNode dp)
                return (dtn, dp);
            if (current is FrameworkElement { DataContext: Models.FolderTreeNode direct })
                return (null, direct);
        }
        return (null, null);
    }

    private static Models.FolderTreeNode? TreeNodePayload(TreeViewItem item) =>
        (item.DataContext as TreeViewNode)?.Content as Models.FolderTreeNode ?? item.Content as Models.FolderTreeNode;

    private void Tree_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsMiddleButtonPressed) return;
        if (TreePairFromSource(e.OriginalSource).Payload is { } node)
        {
            _active.OpenTab(node.Location);
            e.Handled = true;
        }
    }

    private void Tree_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        (TreeViewNode? treeNode, Models.FolderTreeNode? node) = TreePairFromSource(e.OriginalSource);
        if (node is null) return;
        var menu = new MenuFlyout();
        MenuFlyoutItem Command(string text, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = Loc.T(text), Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            return item;
        }
        menu.Items.Add(Command("OpenInNewTab", "", () => _active.OpenTab(node.Location)));
        if (!node.IsShellPlace)
        {
            menu.Items.Add(Command("PinToSidebar", "", () => Pin(node.Location)));
            if (treeNode is not null)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(Command("Refresh", "", () => _ = RefreshTreeNodeAsync(treeNode)));
            }
        }
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }

    private static Models.FolderTreeNode? TreeNodeAt(UIElement tree, DragEventArgs e)
    {
        foreach (UIElement element in VisualTreeHelper.FindElementsInHostCoordinates(e.GetPosition(null), tree))
        {
            if (element is TreeViewItem item && TreeNodePayload(item) is { } node) return node;
        }
        return TreePairFromSource(e.OriginalSource).Payload;
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        string[]? sources = FilePane.InternalDragPaths(e.DataView);
        bool files = e.DataView.Contains(StandardDataFormats.StorageItems) || sources is not null;
        if (files && TreeNodeAt(FolderTree, e) is { IsShellPlace: false } node)
        {
            if (sources is not null && sources.Any(s => PathTools.IsSameOrInside(node.Location, s)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            bool move = DropPolicy.Moves(e.Modifiers.HasFlag(DragDropModifiers.Control) || Native.IsPhysicalKeyDown(0x11),
                e.Modifiers.HasFlag(DragDropModifiers.Shift) || Native.IsPhysicalKeyDown(0x10), sources, node.Location);
            if (move && sources is { Length: > 0 } && sources.All(s => Path.GetDirectoryName(s.TrimEnd('\\')) is { } parent && PathTools.SameLocation(parent, node.Location)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            e.AcceptedOperation = move ? DataPackageOperation.Move : DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.F(move ? "DropMove" : "DropCopy", node.Label);
            e.DragUIOverride.IsCaptionVisible = true;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.None;
    }

    private async void Tree_Drop(object sender, DragEventArgs e)
    {
        if (TreeNodeAt(FolderTree, e) is not { IsShellPlace: false } node)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        DragOperationDeferral deferral = e.GetDeferral();
        bool control = e.Modifiers.HasFlag(DragDropModifiers.Control) || Native.IsPhysicalKeyDown(0x11);
        bool shift = e.Modifiers.HasFlag(DragDropModifiers.Shift) || Native.IsPhysicalKeyDown(0x10);
        List<string> paths = [];
        bool move = false;
        bool deferredStart = false;
        try
        {
            string[]? own = FilePane.InternalDragPaths(e.DataView);
            paths = own is not null ? [.. own] : [];
            if (paths.Count == 0 && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                paths = (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            }
            move = DropPolicy.Moves(control, shift, own, node.Location);
            bool alreadyIn = move && paths.Count > 0 && paths.All(s => Path.GetDirectoryName(s.TrimEnd('\\')) is { } parent && PathTools.SameLocation(parent, node.Location));
            bool intoSelf = paths.Any(s => PathTools.IsSameOrInside(node.Location, s));
            if (paths.Count == 0 || alreadyIn || intoSelf || (move && paths.Any(CompressedFolders.IsStagedLocation)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            if (own is null && move)
            {
                // External Move drops must report Move only after the transfer actually succeeds, so an external
                // drag source can never delete files that were cancelled or failed in Nax-Explorer.
                if (await Task.Run(() => TransferCheck.Check(paths, node.Location, move)) != TransferProblem.None)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                bool completed = await TransferAsync(paths, node.Location, move, allowExternalHandoff: false);
                e.AcceptedOperation = completed ? DataPackageOperation.Move : DataPackageOperation.None;
                return;
            }
            // Internal drags handle their own pane refreshes inside TransferAsync, and external Copy sources never
            // delete on Copy, so releasing the deferral here avoids locking drag-and-drop during long transfers.
            e.AcceptedOperation = DataPackageOperation.Copy;
            deferredStart = true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            deferral.Complete();
        }
        if (deferredStart) _ = RunDroppedTransferAsync(paths, node.Location, move);
    }

    /// <summary>The parsing name of Network, the computers and shares of the local network.</summary>
    private const string NetworkPlace = "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";

    private async void Sidebar_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SidebarEntry entry) return;
        await _active.NavigateAsync(entry.Location);
    }

    /// <summary>True for the Recycle Bin's own entry, onto which dropped items are deleted, as in Explorer.</summary>
    private static bool IsRecycleBin(SidebarEntry entry) =>
        PathTools.SameLocation(entry.Location, PathTools.ShellPlace(ShellFolderReader.RecycleBin));

    /// <summary>A middle click opens the entry in a new tab.</summary>
    private void Sidebar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsMiddleButtonPressed) return;
        if ((e.OriginalSource as FrameworkElement)?.DataContext is SidebarEntry entry)
        {
            _active.OpenTab(entry.Location);
            e.Handled = true;
        }
    }

    /// <summary>The quick access menu: open in a new tab, move up or down, remove, or bring back the list as it came.</summary>
    private void QuickList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not SidebarEntry { QuickKey: { } key } entry) return;
        var menu = new MenuFlyout();
        MenuFlyoutItem Command(string text, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = Loc.T(text), Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            return item;
        }
        menu.Items.Add(Command("OpenInNewTab", "", () => _active.OpenTab(entry.Location)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Command("MoveUp", "", () => ChangeQuickAccess(settings => QuickAccessList.Move(settings, key, -1))));
        menu.Items.Add(Command("MoveDown", "", () => ChangeQuickAccess(settings => QuickAccessList.Move(settings, key, 1))));
        menu.Items.Add(Command("Unpin", "", () => ChangeQuickAccess(settings => QuickAccessList.Remove(settings, key))));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Command("QuickAccessReset", "", () => ChangeQuickAccess(QuickAccessList.Reset)));
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }

    internal void Pin(string folder) => ChangeQuickAccess(settings => QuickAccessList.Add(settings, folder));

    /// <summary>Changes the quick access list, saves it and shows it in every window.</summary>
    private static void ChangeQuickAccess(Action<AppSettings> change)
    {
        change(App.Instance!.Settings);
        App.Instance.SaveSettings();
        foreach (MainWindow window in App.Instance.Windows) window.BuildQuickAccess();
    }

    /// <summary>The sidebar entry under the pointer, found by hit-testing, because the event's source is not reliably the row.</summary>
    private static SidebarEntry? SidebarEntryAt(object sender, DragEventArgs e)
    {
        if (sender is UIElement list)
        {
            foreach (UIElement element in VisualTreeHelper.FindElementsInHostCoordinates(e.GetPosition(null), list))
            {
                if (element is SelectorItem { Content: SidebarEntry entry }) return entry;
            }
        }
        return (e.OriginalSource as FrameworkElement)?.DataContext as SidebarEntry;
    }

    private void Sidebar_DragOver(object sender, DragEventArgs e)
    {
        string[]? sources = FilePane.InternalDragPaths(e.DataView);
        bool files = e.DataView.Contains(StandardDataFormats.StorageItems) || sources is not null;
        if (files && SidebarEntryAt(sender, e) is { } bin && IsRecycleBin(bin))
        {
            if (sources is not null && sources.All(PathTools.IsShellPlace))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = Loc.T("DropToRecycleBin");
            e.DragUIOverride.IsCaptionVisible = true;
            return;
        }
        if (SidebarEntryAt(sender, e) is { IsShellPlace: false } entry && files)
        {
            if (sources is not null && sources.Any(s => PathTools.IsSameOrInside(entry.Location, s)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            bool move = DropPolicy.Moves(e.Modifiers.HasFlag(DragDropModifiers.Control) || Native.IsPhysicalKeyDown(0x11),
                e.Modifiers.HasFlag(DragDropModifiers.Shift) || Native.IsPhysicalKeyDown(0x10), sources, entry.Location);
            if (move && sources is { Length: > 0 } && sources.All(s => Path.GetDirectoryName(s.TrimEnd('\\')) is { } parent && PathTools.SameLocation(parent, entry.Location)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            e.AcceptedOperation = move ? DataPackageOperation.Move : DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.F(move ? "DropMove" : "DropCopy", entry.Label);
            e.DragUIOverride.IsCaptionVisible = true;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.None;
    }

    private async void Sidebar_Drop(object sender, DragEventArgs e)
    {
        if (SidebarEntryAt(sender, e) is not { } entry || entry.IsShellPlace && !IsRecycleBin(entry))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        DragOperationDeferral deferral = e.GetDeferral();
        bool control = e.Modifiers.HasFlag(DragDropModifiers.Control) || Native.IsPhysicalKeyDown(0x11);
        bool shift = e.Modifiers.HasFlag(DragDropModifiers.Shift) || Native.IsPhysicalKeyDown(0x10);
        List<string> paths = [];
        List<string> recycleFiles = [];
        bool isRecycle = IsRecycleBin(entry);
        bool move = false;
        bool deferredStart = false;
        try
        {
            string[]? own = FilePane.InternalDragPaths(e.DataView);
            paths = own is not null ? [.. own] : [];
            if (paths.Count == 0 && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                paths = (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            }
            if (isRecycle)
            {
                // Dropping on the Recycle Bin deletes, as in Explorer; items of shell places are left alone.
                recycleFiles = paths.Where(p => !PathTools.IsShellPlace(p)).ToList();
                if (recycleFiles.Count == 0 || recycleFiles.Any(CompressedFolders.IsStagedLocation))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                if (own is null)
                {
                    bool deleted = await DeleteAsync(recycleFiles, permanently: false);
                    e.AcceptedOperation = deleted ? DataPackageOperation.Move : DataPackageOperation.None;
                    return;
                }
                e.AcceptedOperation = DataPackageOperation.Copy;
                deferredStart = true;
                return;
            }
            // Decided from the same input as the pointer during the drag: the app's own paths. A drag from another
            // program has none there, so it copies unless Shift was held, exactly as the pointer said.
            move = DropPolicy.Moves(control, shift, own, entry.Location);
            bool alreadyIn = move && paths.Count > 0 && paths.All(s => Path.GetDirectoryName(s.TrimEnd('\\')) is { } parent && PathTools.SameLocation(parent, entry.Location));
            bool intoSelf = paths.Any(s => PathTools.IsSameOrInside(entry.Location, s));
            if (paths.Count == 0 || alreadyIn || intoSelf || (move && paths.Any(CompressedFolders.IsStagedLocation)))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }
            if (own is null && move)
            {
                if (await Task.Run(() => TransferCheck.Check(paths, entry.Location, move)) != TransferProblem.None)
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }
                bool completed = await TransferAsync(paths, entry.Location, move, allowExternalHandoff: false);
                e.AcceptedOperation = completed ? DataPackageOperation.Move : DataPackageOperation.None;
                return;
            }
            e.AcceptedOperation = DataPackageOperation.Copy;
            deferredStart = true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            deferral.Complete();
        }
        if (!deferredStart) return;
        if (isRecycle) _ = RunDroppedDeleteAsync(recycleFiles);
        else _ = RunDroppedTransferAsync(paths, entry.Location, move);
    }

    private async Task RunDroppedTransferAsync(List<string> paths, string target, bool move)
    {
        try
        {
            if (_closed) return;
            switch (await Task.Run(() => TransferCheck.Check(paths, target, move)))
            {
                case TransferProblem.IntoItself:
                    if (!_closed) ShowMessage(Loc.T("IntoItself"), InfoBarSeverity.Warning);
                    return;
                case TransferProblem.AlreadyThere:
                case TransferProblem.Nothing:
                    return;
            }
            if (!_closed) await TransferAsync(paths, target, move);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            if (!_closed) ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            if (!_closed) ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async Task RunDroppedDeleteAsync(List<string> files)
    {
        try
        {
            if (!_closed) await DeleteAsync(files, permanently: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            if (!_closed) ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            if (!_closed) ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    // ---------------------------------------------------------------- AI card

    private void UpdateAiCard()
    {
        SearchService search = App.Instance!.Search;
        AiProgress.Visibility = Visibility.Collapsed;
        AiPauseButton.Visibility = Visibility.Collapsed;
        if (!Settings.AiSearch)
        {
            AiStatusText.Text = Loc.T("AiOffHint");
            return;
        }
        if (!EmbeddingModel.IsInstalled())
        {
            AiStatusText.Text = Loc.T("AiNeedsModel");
            return;
        }
        if (search.Status is not { } status)
        {
            AiStatusText.Text = search.LastError is { } error ? Loc.F("AiFailed", error) : Loc.T("AiStarting");
            return;
        }
        AiPauseButton.Visibility = Visibility.Visible;
        AiPauseGlyph.Glyph = search.UserPaused ? "" : "";
        ToolTipService.SetToolTip(AiPauseButton, Loc.T(search.UserPaused ? "ResumeIndexing" : "PauseIndexing"));
        AutomationProperties.SetName(AiPauseButton, Loc.T(search.UserPaused ? "ResumeIndexing" : "PauseIndexing"));
        string documents = Loc.F("AiDocuments", status.Documents.ToString("N0"), status.Files.ToString("N0"));
        string device = search.Device is { } d ? "  ·  " + d : "";
        switch (status.Phase)
        {
            case IndexerPhase.Scanning:
                AiStatusText.Text = Loc.T("AiScanning") + "\n" + documents;
                AiProgress.Visibility = Visibility.Visible;
                break;
            case IndexerPhase.Indexing:
                AiStatusText.Text = Loc.F("AiIndexing", status.Queued.ToString("N0")) + device + "\n" + documents;
                AiProgress.Visibility = Visibility.Visible;
                break;
            case IndexerPhase.Paused:
                AiStatusText.Text = Loc.T("AiPaused" + (status.Detail ?? "user")) + "\n" + documents;
                break;
            case IndexerPhase.Failed:
                AiStatusText.Text = Loc.F("AiFailed", status.Detail ?? "");
                break;
            default:
                AiStatusText.Text = Loc.T("AiReady") + device + "\n" + documents;
                break;
        }
    }

    private void AiCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInside(source, AiPauseButton)) return;
        OpenSettings(aiSection: true);
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node == container) return true;
        }
        return false;
    }

    private void AiPause_Click(object sender, RoutedEventArgs e)
    {
        SearchService search = App.Instance!.Search;
        search.SetUserPaused(!search.UserPaused);
        UpdateAiCard();
    }

    internal void AddToIndex(string folder)
    {
        if (!Settings.AiSearch)
        {
            OpenSettings(aiSection: true);
            return;
        }
        if (Settings.IndexedFolders.Any(f => PathTools.IsSameOrInside(folder, f))) return;
        // A parent folder replaces the folders inside it.
        Settings.IndexedFolders.RemoveAll(f => PathTools.IsSameOrInside(f, folder));
        Settings.IndexedFolders.Add(folder);
        App.Instance!.SaveSettings();
        App.Instance.Search.Apply(Settings, restart: false);
        ShowMessage(Loc.F("AddedToIndex", folder), InfoBarSeverity.Success);
    }

    /// <summary>
    /// Copies or moves with the app's own windows: it asks about conflicts first, then runs the copy engine silently
    /// with a progress card in the corner. Returns false when the user cancelled before anything started.
    /// </summary>
    internal Task<bool> TransferAsync(IReadOnlyList<string> paths, string target, bool move, bool allowExternalHandoff = true, bool allowRetry = true) =>
        TransferCoreAsync(paths, target, move, allowExternalHandoff, allowRetry, preconfirmedChoice: null, preconfirmedConflicts: null, onStarted: null);

    private async Task<bool> TransferCoreAsync(
        IReadOnlyList<string> paths,
        string target,
        bool move,
        bool allowExternalHandoff,
        bool allowRetry,
        ConflictChoice? preconfirmedChoice,
        IReadOnlyList<string>? preconfirmedConflicts,
        Action? onStarted)
    {
        if (paths.Count == 0) return false;
        if (move && paths.Any(CompressedFolders.IsStagedLocation))
        {
            ShowMessage(Loc.T("NestedArchiveReadOnly"), InfoBarSeverity.Informational);
            return false;
        }
        string[] destinationItems = DestinationItemPaths(paths, target);
        // Copying an item into its own folder always creates a new unique copy name and never overwrites the source.
        // Keep same-folder copy sources on a shared read lease only so repeated Ctrl-drags can overlap safely.
        string[] writeDestinationItems = move ? destinationItems : DestinationWritePaths(paths, target);
        IReadOnlyList<string> writePaths = move ? [.. paths, .. writeDestinationItems] : writeDestinationItems;
        IReadOnlyList<string>? readPaths = move ? null : paths;
        if (!TryBeginActiveMutation(writePaths, out ActiveMutationLease? lease, readPaths, targetContainer: target))
        {
            ShowMessage(Loc.T("OperationAlreadyRunning"), InfoBarSeverity.Informational);
            return false;
        }
        bool startedOperation = false;
        bool completed;
        try
        {
            if (allowExternalHandoff && Settings.UseNaxCopy && NaxCopyHandoff.CanHandOffTransfer(paths, target, move))
            {
                if (await NaxCopyHandoff.TryHandOffAsync(move ? NaxCopyMode.Move : NaxCopyMode.Copy, target, paths))
                {
                    onStarted?.Invoke();
                    startedOperation = true;
                    return true;
                }
            }
            TransferConflicts conflicts;
            try { conflicts = await Task.Run(() => TransferPlan.FindConflicts(paths, target)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                ShowMessage(ex.Message, InfoBarSeverity.Error);
                return false;
            }
            // Without a question there is no answer: a conflict that appears only later is left to Windows to ask about.
            ConflictChoice? choice = null;
            if (conflicts.Any)
            {
                bool allPreconfirmed = preconfirmedChoice.HasValue
                    && preconfirmedConflicts is not null
                    && conflicts.Items.All(item => preconfirmedConflicts.Contains(item, StringComparer.OrdinalIgnoreCase));
                if (allPreconfirmed)
                {
                    choice = preconfirmedChoice;
                }
                else
                {
                    if (await AskSafelyAsync(() => FileOperationDialogs.AskConflictAsync(Root.XamlRoot, Root.RequestedTheme, conflicts, FilePane.PlaceName(target), move)) is not { } picked) return false;
                    choice = picked;
                }
            }
            IReadOnlyList<TransferBatch> batches;
            try { batches = await Task.Run(() => TransferPlan.Plan(paths, target, move, choice, conflicts.Items)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                ShowMessage(ex.Message, InfoBarSeverity.Error);
                return false;
            }
            if (batches.Count == 0)
            {
                onStarted?.Invoke();
                return true;
            }
            onStarted?.Invoke();
            string titleKey = move
                ? (paths.Count == 1 ? "MovingTitle" : "MovingTitlePlural")
                : (paths.Count == 1 ? "CopyingTitle" : "CopyingTitlePlural");
            string title = Loc.F(titleKey, paths.Count == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : Loc.F("ItemCount", paths.Count), FilePane.PlaceName(target));
            IReadOnlyList<string>? confirmedConflicts = choice.HasValue ? conflicts.Items : null;
            startedOperation = true;
            completed = await RunOperationAsync(
                title,
                progress => ShellActions.TransferAsync(batches, move, Hwnd, progress),
                buildRetryAction: allowRetry
                    ? progress =>
                    {
                        List<string> failedPaths = OperationRetry.SelectFailedSources(
                            paths,
                            progress.Failures.Select(f => (f.Name, f.Path, f.SourcePath)).ToArray());
                        return failedPaths.Count > 0
                            ? retryStarted => TransferCoreAsync(failedPaths, target, move, allowExternalHandoff, allowRetry: true, choice, confirmedConflicts, retryStarted)
                            : null;
                    }
                    : null,
                buildEndAndRetryAction: allowRetry
                    ? (progress, retryOp) => BuildEndAndRetryAction(progress, retryOp)
                    : null);
        }
        finally
        {
            if (startedOperation)
            {
                // Invalidate cached folder sizes and schedule pane refreshes BEFORE resuming background folder-size scans.
                ForgetFolderSizes(new[] { target }, withContents: false);
                ForgetFolderSizes(destinationItems, withContents: true);
                if (move) ForgetFolderSizes(paths, withContents: true);
                RefreshPanesShowing(target);
                if (move)
                {
                    foreach (string folder in paths.Select(p => Path.GetDirectoryName(p.TrimEnd('\\'))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)) RefreshPanesShowing(folder);
                    foreach (string archive in paths.Select(p => CompressedFolders.TrySplit(p, out string file, out _) ? file : null).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        ForgetFolderSizes(new[] { archive }, withContents: false);
                        // ZIP namespace views have no filesystem watcher. A move changes their listings and archive metadata.
                        foreach (MainWindow window in App.Instance!.Windows)
                            foreach (FilePane pane in new[] { window.LeftPane, window.RightPane })
                                if (CompressedFolders.TrySplit(pane.Location, out string shown, out _)
                                    && PathTools.SameLocation(CompressedFolders.OriginalArchive(shown), CompressedFolders.OriginalArchive(archive)))
                                    pane.ScheduleRefresh();
                        if (Path.GetDirectoryName(archive) is { } parent) RefreshPanesShowing(parent);
                    }
                }
            }
            EndActiveMutation(lease);
        }
        return completed;
    }

    private static string[] DestinationItemPaths(IReadOnlyList<string> sources, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return [];
        string trimmedTarget = target.TrimEnd('\\', '/');
        var result = new List<string>(sources.Count);
        foreach (string source in sources)
        {
            string name = Path.GetFileName(source.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) continue;
            result.Add(PathTools.IsShellPlace(target) ? $"{trimmedTarget}\\{name}" : Path.Combine(target, name));
        }
        return [.. result];
    }

    private static string[] DestinationWritePaths(IReadOnlyList<string> sources, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return [];
        string trimmedTarget = target.TrimEnd('\\', '/');
        var result = new List<string>(sources.Count);
        foreach (string source in sources)
        {
            if (Path.GetDirectoryName(source.TrimEnd('\\', '/')) is { } parent && PathTools.SameLocation(parent, target))
                continue;
            string name = Path.GetFileName(source.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) continue;
            result.Add(PathTools.IsShellPlace(target) ? $"{trimmedTarget}\\{name}" : Path.Combine(target, name));
        }
        return [.. result];
    }

    /// <summary>
    /// Deletes to the Recycle Bin, or for good with <paramref name="permanently"/> after the app asked. Items on a drive
    /// without a Recycle Bin or larger than the drive's Recycle Bin capacity are confirmed in Nax-Explorer and deleted
    /// through the fast permanent-delete pass instead of slow single-threaded COM deletion.
    /// Returns true when the operation completed without a reported failure or cancellation.
    /// </summary>
    internal Task<bool> DeleteAsync(IReadOnlyList<string> paths, bool permanently) =>
        DeleteCoreAsync(paths, permanently, preconfirmedPermanentPaths: null, onStarted: null);

    private async Task<bool> DeleteCoreAsync(
        IReadOnlyList<string> paths,
        bool permanently,
        IReadOnlyList<string>? preconfirmedPermanentPaths,
        Action? onStarted)
    {
        if (paths.Count == 0) return false;
        if (paths.Any(CompressedFolders.IsStagedLocation))
        {
            ShowMessage(Loc.T("NestedArchiveReadOnly"), InfoBarSeverity.Informational);
            return false;
        }
        if (!TryBeginActiveMutation(paths, out ActiveMutationLease? lease))
        {
            ShowMessage(Loc.T("OperationAlreadyRunning"), InfoBarSeverity.Informational);
            return false;
        }
        bool startedOperation = false;
        bool completed;
        try
        {
            string what = paths.Count == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : Loc.F("ItemCount", paths.Count);
            DeletePlan? plan = permanently || paths.Any(PathTools.IsShellPlace)
                ? new DeletePlan([], paths, PermanentDeleteReason.UserRequested)
                : await PlanDeleteWithProgressAsync(paths, what);
            if (plan is null || _closed) return false;
            if (plan.ConfirmationReason is { } reason)
            {
                bool allPreconfirmed = preconfirmedPermanentPaths is not null
                    && plan.PermanentPaths.All(p => preconfirmedPermanentPaths.Contains(p, StringComparer.OrdinalIgnoreCase));
                if (!allPreconfirmed)
                {
                    bool mixed = plan.RecyclePaths.Count > 0;
                    if (await AskSafelyAsync(async () => (bool?)await FileOperationDialogs.ConfirmPermanentDeleteAsync(Root.XamlRoot, Root.RequestedTheme, plan.PermanentPaths, reason, mixed)) != true)
                        return false;
                }
            }
            if (Settings.UseNaxCopy
                && plan.RecyclePaths.Count == 0
                && NaxCopyHandoff.CanHandOffPermanentDelete(plan.PermanentPaths, CloudRoots.Contains))
            {
                if (await NaxCopyHandoff.TryHandOffAsync(NaxCopyMode.PermanentDelete, "", plan.PermanentPaths))
                {
                    onStarted?.Invoke();
                    startedOperation = true;
                    return true;
                }
            }
            onStarted?.Invoke();
            string titleKey = plan.RecyclePaths.Count == 0
                ? (paths.Count == 1 ? "DeletingForGoodTitle" : "DeletingForGoodTitlePlural")
                : (paths.Count == 1 ? "DeletingTitle" : "DeletingTitlePlural");
            string title = Loc.F(titleKey, what);
            IReadOnlyList<string>? confirmedPermanent = plan.PermanentPaths.Count > 0 ? plan.PermanentPaths : null;
            startedOperation = true;
            completed = await RunOperationAsync(title, async progress =>
            {
                if (plan.RecyclePaths.Count > 0)
                    await ShellActions.DeleteAsync(plan.RecyclePaths, Hwnd, permanently: false, progress, CloudRoots.Contains);
                if (!progress.IsCancelled && plan.PermanentPaths.Count > 0)
                    await ShellActions.DeleteAsync(plan.PermanentPaths, Hwnd, permanently: true, progress, CloudRoots.Contains);
            }, progress =>
            {
                List<string> eligible = ElevatedForceDelete.MapEligibleFailurePaths(
                    paths,
                    progress.Failures.Select(f => (f.Path, f.IsAccessDenied)),
                    CloudRoots.Contains);
                return eligible.Count > 0 ? forceStarted => ForceDeleteAsAdminAsync(eligible, forceStarted) : null;
            }, progress =>
            {
                List<string> failedPaths = OperationRetry.SelectFailedSources(
                    paths,
                    progress.Failures.Select(f => (f.Name, f.Path, f.SourcePath)).ToArray());
                return failedPaths.Count > 0
                    ? retryStarted => DeleteCoreAsync(failedPaths, permanently, confirmedPermanent, retryStarted)
                    : null;
            }, BuildEndAndRetryAction);
        }
        finally
        {
            if (startedOperation)
            {
                InvalidateAfterDelete(paths);
            }
            EndActiveMutation(lease);
        }
        return completed;
    }

    private async Task ForceDeleteAsAdminAsync(IReadOnlyList<string> paths, Action onStarted)
    {
        if (paths.Count == 0 || _closed) return;
        if (!TryBeginActiveMutation(paths, out ActiveMutationLease? lease))
        {
            ShowMessage(Loc.T("OperationAlreadyRunning"), InfoBarSeverity.Informational);
            return;
        }
        bool startedOperation = false;
        try
        {
            if (await AskSafelyAsync(async () => (bool?)await FileOperationDialogs.ConfirmForceDeleteAsAdminAsync(Root.XamlRoot, Root.RequestedTheme, paths)) != true)
                return;
            onStarted();
            string what = paths.Count == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : Loc.F("ItemCount", paths.Count);
            startedOperation = true;
            IReadOnlyList<string> userCloudRoots = CloudRoots.Folders.Select(f => f.Path).ToArray();
            await RunOperationAsync(Loc.F(paths.Count == 1 ? "DeletingForGoodTitle" : "DeletingForGoodTitlePlural", what), progress => ShellActions.ForceDeleteElevatedAsync(paths, Hwnd, progress, userCloudRoots));
        }
        finally
        {
            if (startedOperation) InvalidateAfterDelete(paths);
            EndActiveMutation(lease);
        }
    }

    private void InvalidateAfterDelete(IReadOnlyList<string> paths)
    {
        // Invalidate cached folder sizes and schedule pane refreshes BEFORE resuming background folder-size scans.
        ForgetFolderSizes(paths, withContents: true);
        foreach (string folder in paths.Select(p => Path.GetDirectoryName(p.TrimEnd('\\'))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)) RefreshPanesShowing(folder);
        foreach (string archive in paths.Select(p => CompressedFolders.TrySplit(p, out string file, out _) ? file : null).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ForgetFolderSizes(new[] { archive }, withContents: false);
            foreach (MainWindow window in App.Instance!.Windows)
                foreach (FilePane pane in new[] { window.LeftPane, window.RightPane })
                    if (CompressedFolders.TrySplit(pane.Location, out string shown, out _)
                        && PathTools.SameLocation(CompressedFolders.OriginalArchive(shown), CompressedFolders.OriginalArchive(archive)))
                        pane.ScheduleRefresh();
            if (Path.GetDirectoryName(archive) is { } parent) RefreshPanesShowing(parent);
        }
    }

    private async Task<DeletePlan?> PlanDeleteWithProgressAsync(IReadOnlyList<string> paths, string what)
    {
        using var cts = new CancellationTokenSource();
        void CancelOnClose(object _, WindowEventArgs __)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Closed += CancelOnClose;
        try
        {
            Task<DeletePlan> planTask = Task.Run(() => RecycleBins.PlanDelete(paths, permanentlyRequested: false, CloudRoots.Contains, cts.Token));
            Task completedFirst = await Task.WhenAny(planTask, Task.Delay(250));
            if (_closed)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
                return null;
            }
            if (completedFirst == planTask)
            {
                try
                {
                    return await planTask;
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    CrashLog.Write(ex);
                    ShowMessage(ex.Message, InfoBarSeverity.Error);
                    return null;
                }
            }
            var prepProgress = new OperationProgress();
            prepProgress.CancelledChanged += () =>
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            };
            var prepCard = new OperationCard(OperationsPanel, Loc.F(paths.Count == 1 ? "DeletingTitle" : "DeletingTitlePlural", what), prepProgress, evictPriorMatching: false);
            App.Instance?.OperationStarted();
            try
            {
                DeletePlan result = await planTask;
                // Respect a Cancel click or window close that arrived right as planTask finished or hit its time budget.
                return prepProgress.IsCancelled || cts.IsCancellationRequested || _closed ? null : result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CrashLog.Write(ex);
                if (!_closed) ShowMessage(ex.Message, InfoBarSeverity.Error);
                return null;
            }
            finally
            {
                App.Instance?.OperationEnded();
                prepCard.Finish(null);
            }
        }
        finally
        {
            Closed -= CancelOnClose;
        }
    }

    /// <summary>
    /// Drops the kept folder sizes a copy, move or delete at these places made wrong: each place and the folders above
    /// it, and with <paramref name="withContents"/> also everything inside it.
    /// </summary>
    private static void ForgetFolderSizes(IEnumerable<string> places, bool withContents)
    {
        foreach (string place in places.Where(p => !PathTools.IsShellPlace(p)))
        {
            if (withContents) FolderSizeCache.Shared.ForgetWithContents(place);
            else FolderSizeCache.Shared.Forget(place);
        }
    }

    private (string Label, Func<Action, Task> Action)? BuildEndAndRetryAction(OperationProgress progress, Func<Action, Task>? retryOperation)
    {
        if (retryOperation is null) return null;
        List<LockingProcessInfo> allLocking = progress.Failures
            .Where(f => f.LockingProcesses is { Count: > 0 })
            .SelectMany(f => f.LockingProcesses!)
            .ToList();
        if (allLocking.Count == 0) return null;
        List<LockingProcessInfo> closable = LockingProcessGuard.FilterClosableProcesses(allLocking, Environment.ProcessId, out bool hasProtected);
        if (hasProtected || closable.Count == 0) return null;
        string label = closable.Count == 1
            ? Loc.F("EndAppAndRetryButton", closable[0].AppName)
            : Loc.T("EndAppsAndRetryButton");
        return (label, async onStarted =>
        {
            if (_closed) return;
            if (await AskSafelyAsync(async () => (bool?)await FileOperationDialogs.ConfirmEndLockingAppsAsync(Root.XamlRoot, Root.RequestedTheme, closable)) != true)
                return;
            (bool allClosed, List<string> failedNames) = await Task.Run(() => ShellActions.CloseLockingProcesses(closable));
            if (_closed) return;
            if (!allClosed)
            {
                ShowMessage(Loc.F("EndAppFailed", string.Join(", ", failedNames.Distinct(StringComparer.OrdinalIgnoreCase))), InfoBarSeverity.Error);
                return;
            }
            await retryOperation(onStarted);
        });
    }

    /// <summary>Runs one operation with its progress card; a failure ends up on the card instead of being thrown.</summary>
    private async Task<bool> RunOperationAsync(
        string title,
        Func<OperationProgress, Task> run,
        Func<OperationProgress, Func<Action, Task>?>? buildForceDeleteAction = null,
        Func<OperationProgress, Func<Action, Task>?>? buildRetryAction = null,
        Func<OperationProgress, Func<Action, Task>?, (string Label, Func<Action, Task> Action)?>? buildEndAndRetryAction = null)
    {
        var progress = new OperationProgress();
        var card = new OperationCard(OperationsPanel, title, progress);
        long lastUpdate = 0;
        progress.Changed += (share, item) =>
        {
            // The engine reports very often; the card is updated at most every tenth of a second.
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastUpdate) < 100) return;
            Interlocked.Exchange(ref lastUpdate, now);
            DispatcherQueue.SafeEnqueue(() => card.Update(share, item));
        };
        string? error = null;
        // The app does not end while this runs, so no file is left half-written by a closing app.
        App.Instance?.OperationStarted();
        try
        {
            await run(progress);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write(ex);
            error = ex.Message;
        }
        finally
        {
            App.Instance?.OperationEnded();
        }
        bool hasFailure = error is not null || progress.Failures.Count > 0;
        Func<Action, Task>? forceAction = progress.IsCancelled || _closed ? null : buildForceDeleteAction?.Invoke(progress);
        Func<Action, Task>? retryAction = progress.IsCancelled || _closed || !hasFailure ? null : buildRetryAction?.Invoke(progress);
        (string Label, Func<Action, Task> Action)? endAndRetryAction = progress.IsCancelled || _closed || !hasFailure ? null : buildEndAndRetryAction?.Invoke(progress, retryAction);
        card.Finish(error, forceAction, retryAction, endAndRetryAction);
        return error is null && !progress.IsCancelled && progress.Failures.Count == 0;
    }

    /// <summary>
    /// Runs an archive extract, stage, or compress operation with a cancellable OperationCard progress indicator.
    /// When <paramref name="delayCard"/> is true, fast operations (under 250 ms) finish without flashing a card.
    /// </summary>
    internal async Task<T?> RunArchiveOperationAsync<T>(
        string title,
        Func<IProgress<ArchiveProgress>, CancellationToken, Task<(T? Value, string? Error)>> work,
        bool delayCard = false)
    {
        using var cts = new CancellationTokenSource();
        var progress = new OperationProgress();
        progress.CancelledChanged += () =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        };

        OperationCard? card = null;
        long lastUpdate = 0;
        ArchiveProgress? latest = null;
        IProgress<ArchiveProgress> reporter = new SyncProgress<ArchiveProgress>(p =>
        {
            Volatile.Write(ref latest, p);
            OperationCard? activeCard = Volatile.Read(ref card);
            if (activeCard is null) return;
            long now = Environment.TickCount64;
            if (p.Share < 1.0 && now - Interlocked.Read(ref lastUpdate) < 100) return;
            Interlocked.Exchange(ref lastUpdate, now);
            string? detail = FormatArchiveProgressDetail(p);
            DispatcherQueue.SafeEnqueue(() => activeCard.Update(p.Share, detail));
        });

        void EnsureCard()
        {
            if (card is not null || _closed) return;
            var created = new OperationCard(OperationsPanel, title, progress);
            Volatile.Write(ref card, created);
            if (Volatile.Read(ref latest) is { } snap)
                created.Update(snap.Share, FormatArchiveProgressDetail(snap));
        }

        if (!delayCard) EnsureCard();

        string? error = null;
        T? value = default;
        App.Instance?.OperationStarted();
        try
        {
            Task<(T? Value, string? Error)> task = work(reporter, cts.Token);
            if (delayCard && card is null)
            {
                Task completedFirst = await Task.WhenAny(task, Task.Delay(250));
                if (completedFirst != task && !_closed)
                    EnsureCard();
            }
            (value, error) = await task;
        }
        catch (OperationCanceledException)
        {
            error = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write(ex);
            error = ex.Message;
        }
        finally
        {
            App.Instance?.OperationEnded();
        }

        if (card is not null)
            card.Finish(progress.IsCancelled ? null : error);
        else if (!progress.IsCancelled && !string.IsNullOrEmpty(error) && !_closed)
            ShowMessage(error, InfoBarSeverity.Error);

        return progress.IsCancelled || !string.IsNullOrEmpty(error) ? default : value;
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static string? FormatArchiveProgressDetail(ArchiveProgress p)
    {
        if (p.Share > 0)
        {
            int pct = (int)Math.Round(Math.Clamp(p.Share, 0.0, 1.0) * 100);
            return !string.IsNullOrEmpty(p.CurrentItem) ? $"{pct}% - {p.CurrentItem}" : $"{pct}%";
        }
        return !string.IsNullOrEmpty(p.CurrentItem) ? p.CurrentItem : null;
    }

    /// <summary>Shows one of the app's questions; when the window cannot show it, the answer is "cancel".</summary>
    private async Task<T?> AskSafelyAsync<T>(Func<Task<T?>> ask) where T : struct
    {
        try
        {
            return await ask();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            CrashLog.Write(ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
            return null;
        }
    }

    /// <summary>
    /// Asks in the app's own window where "Copy to" or "Move to" should go when only one pane is open. Returns the
    /// chosen folder, or null when the user cancelled or the window could not open.
    /// </summary>
    internal async Task<string?> ChooseFolderAsync(bool move, IReadOnlyList<string> paths, string? paneFolder)
    {
        IEnumerable<SidebarEntry> places = new[] { QuickList, CloudList, DriveList }
            .SelectMany(list => list.ItemsSource as IEnumerable<SidebarEntry> ?? []);
        try
        {
            var dialog = new FolderChooser(move, paths, paneFolder, places.ToList(), new ListingOptions(Settings.ShowHidden, Settings.ShowProtectedFiles), IsDark)
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.RequestedTheme,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? dialog.Chosen : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            // Another dialog is already open, or the window is closing.
            CrashLog.Write(ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
            return null;
        }
    }

    // ---------------------------------------------------------------- settings

    private bool _archivePromptShown;

    private async Task PromptArchiveEngineIfNeededAsync()
    {
        if (_archivePromptShown || Settings.ArchiveEngineChosen || _closed) return;
        _archivePromptShown = true;
        ArchiveEngineAvailability detected = ArchiveEngine.Detect(Settings.SevenZipPath, Settings.WinRarPath);
        ArchiveEngineKind suggested = ArchiveEngine.ResolveActive(Settings, detected);
        ArchiveEngineKind chosen = suggested;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("ArchiveSetupPrompt"),
            TextWrapping = TextWrapping.Wrap,
        });
        var radios = new RadioButtons();
        radios.Items.Add(Loc.T("ArchiveEngineWindows"));
        radios.Items.Add(detected.HasSevenZip ? Loc.T("ArchiveEngineSevenZipDetected") : Loc.T("ArchiveEngineSevenZipMissing"));
        radios.Items.Add(detected.HasWinRar ? Loc.T("ArchiveEngineWinRarDetected") : Loc.T("ArchiveEngineWinRarMissing"));
        radios.SelectedIndex = (int)suggested;
        radios.SelectionChanged += (_, _) =>
        {
            if (radios.SelectedIndex >= 0) chosen = (ArchiveEngineKind)radios.SelectedIndex;
        };
        panel.Children.Add(radios);

        var dialog = new ContentDialog
        {
            Title = Loc.T("ArchiveSetupTitle"),
            Content = panel,
            PrimaryButtonText = Loc.T("Ok"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
        };
        ContentDialogResult? result = await AskSafelyAsync(async () => (ContentDialogResult?)await dialog.ShowAsync());
        if (_closed || result is null) return;
        if (result == ContentDialogResult.Primary)
            Settings.ArchiveEngine = ArchiveEngine.ToSettingValue(chosen);
        Settings.ArchiveEngineChosen = true;
        Settings.Save();
    }

    private async void OpenSettings(bool aiSection)
    {
        if (_settingsOpen || Root.XamlRoot is null) return;
        _settingsOpen = true;
        var dialog = new SettingsDialog(Settings, aiSection) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme };
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            CrashLog.Write(ex);
            return;
        }
        finally
        {
            _settingsOpen = false;
        }
        bool languageChanged = dialog.LanguageChanged;
        bool themeChanged = dialog.ThemeChanged;
        App.Instance!.SaveSettings();
        ApplyTheme();
        foreach (MainWindow window in App.Instance.Windows)
        {
            window.ApplyLayout();
            window.LeftPane.ApplyDisplaySettings(reload: true);
            window.RightPane.ApplyDisplaySettings(reload: true);
            window.BuildSidebar();
            if (window.Settings.ShowFolderTree) window.RebuildFolderTree(reset: true, sync: true);
            window.UpdateAiCard();
        }
        if (languageChanged || themeChanged) ShowMessage(Loc.T(languageChanged ? "LanguageAfterRestart" : "ThemeAfterRestart"), InfoBarSeverity.Informational);
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings(aiSection: false);

    // ---------------------------------------------------------------- commands

    private void NewFolder_Click(object sender, RoutedEventArgs e) => _active.NewFolder();

    private void NewTextFile_Click(object sender, RoutedEventArgs e) => _active.NewTextFile();

    private void NewWindow_Click(object sender, RoutedEventArgs e) => App.Instance!.OpenWindow(_active.Folder);

    private void Cut_Click(object sender, RoutedEventArgs e) => _active.Copy(cut: true);

    private void Copy_Click(object sender, RoutedEventArgs e) => _active.Copy(cut: false);

    private void Paste_Click(object sender, RoutedEventArgs e) => _active.Paste();

    private void Rename_Click(object sender, RoutedEventArgs e) => _active.BeginRename();

    private void Delete_Click(object sender, RoutedEventArgs e) => _active.Delete(permanently: Native.IsKeyDown(0x10));

    private void CopyOther_Click(object sender, RoutedEventArgs e) => _active.TransferToOtherPane(move: false);

    private void MoveOther_Click(object sender, RoutedEventArgs e) => _active.TransferToOtherPane(move: true);

    private void ViewMenu_Opening(object sender, object e)
    {
        bool thumbs = _active.Tab.View == "thumbnails";
        ViewDetailsItem.IsChecked = !thumbs;
        ViewThumbsItem.IsChecked = thumbs;
        HiddenItem.IsChecked = Settings.ShowHidden;
        ExtensionsItem.IsChecked = Settings.ShowExtensions;
        ColorfulItem.IsChecked = Settings.ColorfulNames;
        FolderTreeItem.IsChecked = Settings.ShowFolderTree;
        SyncTreeItem.IsChecked = Settings.SyncFolderTree;
        SyncTreeItem.IsEnabled = Settings.ShowFolderTree;
    }

    private void ViewDetails_Click(object sender, RoutedEventArgs e) => _active.SetView("details");

    private void ViewThumbs_Click(object sender, RoutedEventArgs e) => _active.SetView("thumbnails");

    private void Hidden_Click(object sender, RoutedEventArgs e) => ToggleSetting(s => s.ShowHidden = !s.ShowHidden, reload: true);

    private void Extensions_Click(object sender, RoutedEventArgs e) => ToggleSetting(s => s.ShowExtensions = !s.ShowExtensions, reload: false);

    private void Colorful_Click(object sender, RoutedEventArgs e) => ToggleSetting(s => s.ColorfulNames = !s.ColorfulNames, reload: false);

    private void FolderTree_Click(object sender, RoutedEventArgs e)
    {
        Settings.ShowFolderTree = !Settings.ShowFolderTree;
        App.Instance!.SaveSettings();
        foreach (MainWindow window in App.Instance.Windows) window.ApplyLayout();
    }

    private void SyncTree_Click(object sender, RoutedEventArgs e)
    {
        Settings.SyncFolderTree = !Settings.SyncFolderTree;
        App.Instance!.SaveSettings();
        foreach (MainWindow window in App.Instance.Windows)
        {
            if (!Settings.SyncFolderTree) window.CancelTreeSync();
            else if (window.Settings.ShowFolderTree) _ = window.SyncTreeToLocationAsync(window._active.Location);
        }
    }

    private void ToggleSetting(Action<AppSettings> change, bool reload)
    {
        change(Settings);
        App.Instance!.SaveSettings();
        foreach (MainWindow window in App.Instance.Windows)
        {
            window.LeftPane.ApplyDisplaySettings(reload);
            window.RightPane.ApplyDisplaySettings(reload);
            if (reload && window.Settings.ShowFolderTree) window.RebuildFolderTree(reset: true, sync: true);
        }
    }

    private void DualToggle_Click(object sender, RoutedEventArgs e)
    {
        Settings.DualPane = !Settings.DualPane;
        ApplyLayout();
        App.Instance!.SaveSettings();
    }

    private void PreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (Settings.ShowPreview) Settings.PreviewWidth = PreviewColumn.ActualWidth;
        Settings.ShowPreview = !Settings.ShowPreview;
        ApplyLayout();
        App.Instance!.SaveSettings();
    }

    // ---------------------------------------------------------------- splitters

    private void SidebarSplitter_Dragged(object? sender, double delta) =>
        SidebarColumn.Width = new GridLength(Math.Clamp(SidebarColumn.ActualWidth + delta, 160, 480));

    private void PreviewSplitter_Dragged(object? sender, double delta) =>
        PreviewColumn.Width = new GridLength(Math.Clamp(PreviewColumn.ActualWidth - delta, 220, 900));

    private void PaneSplitter_Dragged(object? sender, double delta)
    {
        double total = LeftColumn.ActualWidth + RightColumn.ActualWidth;
        if (total <= 0) return;
        double left = Math.Clamp(LeftColumn.ActualWidth + delta, 260, total - 260);
        LeftColumn.Width = new GridLength(left, GridUnitType.Star);
        RightColumn.Width = new GridLength(total - left, GridUnitType.Star);
    }

    // ---------------------------------------------------------------- keyboard

    private static bool IsTextInput(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is TextBox or AutoSuggestBox or PasswordBox or RichEditBox) return true;
        return false;
    }

    /// <summary>F8 moves the selection to the other pane. F7 (copy) comes through the keyboard hook instead.</summary>
    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsViewerOpen)
        {
            Viewer.HandleKey(e);
            return;
        }
        if (e.Key != VirtualKey.F8) return;
        if (IsTextInput(e.OriginalSource as DependencyObject)) return;
        _active.TransferToOtherPane(move: true);
        e.Handled = true;
    }

    private async void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Viewer.Visibility == Visibility.Visible) return;
        bool ctrl = Native.IsKeyDown(0x11), shift = Native.IsKeyDown(0x10), alt = Native.IsKeyDown(0x12);
        bool inText = IsTextInput(e.OriginalSource as DependencyObject);
        bool handled = true;
        switch (e.Key)
        {
            case VirtualKey.T when ctrl:
                _active.OpenTab(_active.Location);
                break;
            case VirtualKey.W when ctrl:
                _active.CloseCurrentTab();
                break;
            case VirtualKey.Tab when ctrl:
                _active.NextTab(shift ? -1 : 1);
                break;
            case VirtualKey.Tab when !inText && Settings.DualPane && e.OriginalSource is ListViewItem or GridViewItem or ListViewBase:
                FilePane other = OtherPane(_active)!;
                SetActivePane(other);
                other.FocusList();
                break;
            case VirtualKey.N when ctrl && shift:
                _active.NewFolder();
                break;
            case VirtualKey.N when ctrl:
                App.Instance!.OpenWindow(_active.Folder);
                break;
            case VirtualKey.Left when alt:
                _active.GoBack();
                break;
            case VirtualKey.Right when alt:
                _active.GoForward();
                break;
            case VirtualKey.Up when alt:
                _active.GoUp();
                break;
            case VirtualKey.L when ctrl:
            case VirtualKey.D when alt:
            case VirtualKey.F4 when !alt:
                _active.FocusAddress();
                break;
            case VirtualKey.F2 when !inText:
                _active.BeginRename();
                break;
            case VirtualKey.Delete when !inText && !ctrl && !alt && !HasOpenDialog():
                if (!e.KeyStatus.WasKeyDown) _active.Delete(permanently: shift);
                break;
            case VirtualKey.F when ctrl:
            case VirtualKey.E when ctrl:
            case VirtualKey.F3:
                _active.FocusSearch();
                break;
            case VirtualKey.F5:
                if (PathTools.IsThisPc(_active.Location))
                {
                    _ = LoadCloudAsync();
                    _ = LoadDrivesAsync();
                }
                await _active.ReloadAsync();
                break;
            case VirtualKey.C when ctrl && shift && !inText:
                _active.CopyPaths();
                break;
            case VirtualKey.C when ctrl && !inText:
                _active.Copy(cut: false);
                break;
            case VirtualKey.X when ctrl && !inText:
                _active.Copy(cut: true);
                break;
            case VirtualKey.V when ctrl && !inText:
                _active.Paste();
                break;
            case VirtualKey.F9:
                DualToggle_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.P when alt:
                PreviewToggle_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.H when ctrl && !inText:
                Hidden_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.Number1 when ctrl && shift:
                _active.SetView("thumbnails");
                break;
            case VirtualKey.Number6 when ctrl && shift:
                _active.SetView("details");
                break;
            case VirtualKey.F10 when shift && !inText:
            case VirtualKey.Application when !inText:
                _active.ShowNativeMenu();
                break;
            case (VirtualKey)188 when ctrl:
                OpenSettings(aiSection: false);
                break;
            default:
                handled = false;
                break;
        }
        if (handled) e.Handled = true;
    }
}

/// <summary>A one-shot timer that starts over on every <see cref="Restart"/>.</summary>
internal sealed class DispatcherQueueTimerWrapper
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;

    public DispatcherQueueTimerWrapper(Microsoft.UI.Dispatching.DispatcherQueue queue, TimeSpan interval, Action tick)
    {
        _timer = queue.CreateTimer();
        _timer.Interval = interval;
        _timer.IsRepeating = false;
        _timer.SafeTick(tick);
    }

    public void Restart()
    {
        _timer.Stop();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();
}
