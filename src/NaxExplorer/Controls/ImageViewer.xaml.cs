using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using NaxExplorer.Core;
using NaxExplorer.Services;
using NaxExplorer.Shell;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace NaxExplorer.Controls;

/// <summary>
/// The built-in picture viewer over the whole window. It steps through the pictures of the folder with the arrow keys,
/// zooms with the mouse wheel around the pointer, pans by dragging, turns and flips pictures for viewing without
/// changing the file, supports slideshow, file/EXIF info, copy, save as, print, setting the desktop background, and
/// full-screen mode. The next picture is decoded ahead, so stepping forward is instant.
/// </summary>
public sealed partial class ImageViewer : UserControl
{
    private const int DecodeLimit = 8192;

    private MainWindow _owner = null!;
    private FilePane? _source;
    private List<string> _pictures = [];
    private int _index;
    private PictureTransform _transform;
    private int _version;
    private (string Path, PictureTransform Transform, Task<LoadedImage> Image)? _ahead;
    private CancellationTokenSource? _aheadCts;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _infoCts;
    private bool _deleting;
    private bool _busyAction;
    private bool _fit = true;
    private bool _panning;
    private Windows.Foundation.Point _panStart;
    private double _panOffsetX;
    private double _panOffsetY;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _originalWidth;
    private int _originalHeight;
    private long _fileBytes;
    private double _imageScale = 1;
    private readonly ViewResetState _viewReset = new();
    private readonly DispatcherTimer _slideshowTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _messageTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private bool _slideshowActive;

    public ImageViewer()
    {
        InitializeComponent();
        Canvas.ManipulationMode = ManipulationModes.None;
        Canvas.PointerCaptureLost += (_, _) => EndPan();
        _slideshowTimer.Tick += SlideshowTimer_Tick;
        _messageTimer.Tick += (_, _) =>
        {
            _messageTimer.Stop();
            ViewerMessage.IsOpen = false;
        };
        Unloaded += (_, _) =>
        {
            StopSlideshow();
            _messageTimer.Stop();
            CancelViewReset();
            CancelOnly(ref _infoCts);
        };
    }

    internal void Attach(MainWindow owner) => _owner = owner;

    internal void Open(IReadOnlyList<string> pictures, int index, FilePane source)
    {
        if (pictures.Count == 0) return;
        StopSlideshow();
        _pictures = [.. pictures];
        _index = Math.Clamp(index, 0, _pictures.Count - 1);
        _transform = PictureTransform.Identity;
        _source = source;
        ViewerMessage.IsOpen = false;
        Visibility = Visibility.Visible;
        Root.UpdateLayout();
        Root.Focus(FocusState.Programmatic);
        _ = ShowCurrentAsync();
        int version = _version;
        DispatcherQueue.SafeEnqueue(DispatcherQueuePriority.Low, () =>
        {
            // Input that opened the overlay can restore focus to the covered pane.
            // Hand it back after that input and the visible layout have completed.
            if (version == _version && Visibility == Visibility.Visible) Root.Focus(FocusState.Programmatic);
        });
    }

    internal void Close()
    {
        StopSlideshow();
        _messageTimer.Stop();
        ViewerMessage.IsOpen = false;
        EndPan();
        CancelViewReset();
        CancelOnly(ref _cts);
        CancelOnly(ref _infoCts);
        CancelAhead();
        _version++;
        if (_owner.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) _owner.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        FullScreenGlyph.Glyph = "\uE740";
        Picture.Source = null;
        Visibility = Visibility.Collapsed;
        _owner.OnViewerClosed();
        if (_source is not null && _pictures.Count > 0)
        {
            _source.Reveal(_pictures[Math.Clamp(_index, 0, _pictures.Count - 1)]);
            _source.FocusList();
        }
    }

    private static void CancelOnly(ref CancellationTokenSource? cts)
    {
        if (cts is not { } current) return;
        cts = null;
        try { current.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelAhead()
    {
        _ahead = null;
        CancelOnly(ref _aheadCts);
    }

    private void EndPan()
    {
        if (!_panning) return;
        _panning = false;
        ProtectedCursorHelper.Set(Canvas, InputSystemCursorShape.Arrow);
    }

    private void ShowNotice(string text, InfoBarSeverity severity)
    {
        ViewerMessage.Message = text;
        ViewerMessage.Severity = severity;
        ViewerMessage.IsOpen = true;
        _messageTimer.Stop();
        _messageTimer.Start();
    }

    private string? CurrentPath => _pictures.Count > 0 && _index >= 0 && _index < _pictures.Count ? _pictures[_index] : null;

    private async Task ShowCurrentAsync()
    {
        CancelViewReset();
        if (_pictures.Count == 0)
        {
            Close();
            return;
        }
        int version = ++_version;
        CancelOnly(ref _cts);
        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            string path = _pictures[_index];
            _originalWidth = 0;
            _originalHeight = 0;
            _fileBytes = 0;
            NameText.Text = Path.GetFileName(path);
            InfoText.Text = FormatInfoText();
            PreviousButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
            NextButton.Visibility = _index < _pictures.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
            ErrorText.Visibility = Visibility.Collapsed;
            if (InfoPanel.Visibility == Visibility.Visible) _ = RefreshInfoPanelAsync(path);
            if (Core.CloudFiles.IsOnlineOnly(path))
            {
                // The viewer never downloads a picture that lives only in the cloud; the user does that with "keep on this device".
                Picture.Source = null;
                ErrorText.Text = Loc.T("OnlineOnlyNote");
                ErrorText.Visibility = Visibility.Visible;
                Busy.IsActive = false;
                LoadAhead();
                return;
            }
            Busy.IsActive = true;
            LoadedImage image;
            try
            {
                CancellationTokenSource? adoptedAheadCts = null;
                Task<LoadedImage> load;
                if (_ahead is { } ahead && ahead.Path == path && ahead.Transform == _transform)
                {
                    load = ahead.Image;
                    adoptedAheadCts = _aheadCts;
                    _ahead = null;
                    _aheadCts = null;
                }
                else
                {
                    CancelAhead();
                    load = ImageLoader.LoadAsync(path, DecodeLimit, cts.Token, _transform);
                }
                using CancellationTokenRegistration cancelAdopted = adoptedAheadCts is null
                    ? default
                    : cts.Token.Register(() =>
                    {
                        try { adoptedAheadCts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    });
                image = await load;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (version != _version) return;
                Busy.IsActive = false;
                Picture.Source = null;
                ErrorText.Text = ImageLoader.ErrorText(path, ex);
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            if (version != _version) return;
            Busy.IsActive = false;
            _pixelWidth = image.Width;
            _pixelHeight = image.Height;
            _originalWidth = image.OriginalWidth;
            _originalHeight = image.OriginalHeight;
            _fileBytes = image.FileBytes;
            ApplyPixelSize();
            Picture.Source = image.Source;
            InfoText.Text = FormatInfoText();
            _fit = true;
            // A reused ScrollViewer can ignore ChangeView while returning from Collapsed,
            // especially if DPI changed while it was hidden. Retry after layout/rendering
            // until its reported view actually matches the new picture's fitted view.
            RequestViewReset();
            // The new picture size takes effect in the next layout pass; fitting before it used the old size, which left a
            // turned picture unfitted and off centre.
            Stage.UpdateLayout();
            FitToWindow();
            DispatcherQueue.SafeEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (version == _version && _fit) FitToWindow();
            });
            LoadAhead();
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
        }
    }

    /// <summary>Starts decoding the next picture while this one is looked at.</summary>
    private void LoadAhead()
    {
        CancelAhead();
        if (_index + 1 >= _pictures.Count) return;
        string next = _pictures[_index + 1];
        // A picture that lives only in the cloud is never read by the viewer, ahead or when shown.
        if (Core.CloudFiles.IsOnlineOnly(next)) return;
        var aheadCts = new CancellationTokenSource();
        try
        {
            // Stepping resets rotation and flip to identity, so prefetch untransformed with a cancellable token and observed faults.
            _aheadCts = aheadCts;
            Task<LoadedImage> task = ImageLoader.LoadAsync(next, DecodeLimit, aheadCts.Token, PictureTransform.Identity);
            _ = task.ContinueWith(t =>
            {
                _ = t.Exception;
                aheadCts.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _ahead = (next, PictureTransform.Identity, task);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _aheadCts = null;
            aheadCts.Dispose();
            _ahead = null;
        }
    }

    private void Step(int delta)
    {
        int target = Math.Clamp(_index + delta, 0, _pictures.Count - 1);
        if (target == _index) return;
        _index = target;
        _transform = PictureTransform.Identity;
        if (_slideshowActive)
        {
            _slideshowTimer.Stop();
            _slideshowTimer.Start();
        }
        _ = ShowCurrentAsync();
    }

    // ---------------------------------------------------------------- slideshow

    private void ToggleSlideshow()
    {
        if (_slideshowActive) StopSlideshow();
        else StartSlideshow();
    }

    private void StartSlideshow()
    {
        if (_pictures.Count <= 1 || Visibility != Visibility.Visible) return;
        _slideshowActive = true;
        SlideshowGlyph.Glyph = "\uE71A";
        _slideshowTimer.Stop();
        _slideshowTimer.Start();
    }

    private void StopSlideshow()
    {
        if (!_slideshowActive) return;
        _slideshowActive = false;
        SlideshowGlyph.Glyph = "\uE768";
        _slideshowTimer.Stop();
    }

    private void SlideshowTimer_Tick(object? sender, object e)
    {
        if (!_slideshowActive || Visibility != Visibility.Visible || _pictures.Count <= 1)
        {
            StopSlideshow();
            return;
        }
        for (int step = 1; step <= _pictures.Count; step++)
        {
            int next = (_index + step) % _pictures.Count;
            if (!CloudFiles.IsOnlineOnly(_pictures[next]))
            {
                _index = next;
                _transform = PictureTransform.Identity;
                _ = ShowCurrentAsync();
                return;
            }
        }
        StopSlideshow();
    }

    // ---------------------------------------------------------------- file info panel

    private void ToggleInfoPanel()
    {
        bool open = InfoPanel.Visibility != Visibility.Visible;
        InfoPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        InfoToggleButton.IsChecked = open;
        if (open && CurrentPath is { } path)
        {
            _ = RefreshInfoPanelAsync(path);
        }
        else
        {
            CancelOnly(ref _infoCts);
        }
    }

    private async Task RefreshInfoPanelAsync(string path)
    {
        CancelOnly(ref _infoCts);
        using var cts = new CancellationTokenSource();
        _infoCts = cts;
        InfoFields.Children.Clear();
        if (CloudFiles.IsOnlineOnly(path))
        {
            AddInfoRow(Loc.T("DetailCloud"), Loc.T("CloudOnlineOnly"));
            AddInfoRow(Loc.T("DetailFolder"), Path.GetDirectoryName(path) ?? "");
            return;
        }
        try
        {
            ImageMetadata meta = await ImageLoader.LoadMetadataAsync(path, cts.Token);
            if (cts.IsCancellationRequested || !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase)) return;
            InfoFields.Children.Clear();
            AddInfoRow(Loc.T("Name"), meta.FileName);
            if (meta.Width > 0 && meta.Height > 0) AddInfoRow(Loc.T("DetailDimensions"), $"{meta.Width} × {meta.Height}");
            AddInfoRow(Loc.T("DetailSize"), SizeFormat.Format(meta.FileBytes));
            if (meta.DateTaken is { } taken) AddInfoRow(Loc.T("DetailDateTaken"), taken.LocalDateTime.ToString("g", CultureInfo.CurrentCulture));
            if (meta.Modified != DateTimeOffset.MinValue) AddInfoRow(Loc.T("DetailModified"), meta.Modified.LocalDateTime.ToString("g", CultureInfo.CurrentCulture));
            if (meta.Created != DateTimeOffset.MinValue) AddInfoRow(Loc.T("DetailCreated"), meta.Created.LocalDateTime.ToString("g", CultureInfo.CurrentCulture));
            if (!string.IsNullOrWhiteSpace(meta.Camera)) AddInfoRow(Loc.T("DetailCamera"), meta.Camera);
            if (!string.IsNullOrWhiteSpace(meta.Exposure)) AddInfoRow(Loc.T("DetailExposure"), meta.Exposure);
            if (!string.IsNullOrWhiteSpace(meta.ColorInfo)) AddInfoRow(Loc.T("DetailColorFormat"), meta.ColorInfo);
            if (!string.IsNullOrWhiteSpace(meta.FolderPath)) AddInfoRow(Loc.T("DetailFolder"), meta.FolderPath);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (cts.IsCancellationRequested) return;
            InfoFields.Children.Clear();
            AddInfoRow(Loc.T("Name"), Path.GetFileName(path));
            AddInfoRow(Loc.T("DetailFolder"), Path.GetDirectoryName(path) ?? "");
        }
        finally
        {
            if (ReferenceEquals(_infoCts, cts)) _infoCts = null;
        }
    }

    private void AddInfoRow(string label, string value)
    {
        var group = new StackPanel { Spacing = 2 };
        group.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Style = (Style)Application.Current.Resources["TertiaryTextStyle"],
        });
        group.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        InfoFields.Children.Add(group);
    }

    // ---------------------------------------------------------------- zoom and pan

    private void ApplyPixelSize()
    {
        double scale = XamlRoot?.RasterizationScale ?? 1;
        _imageScale = scale;
        // At 100 % one picture pixel is one physical screen pixel, including after a DPI transition.
        Picture.Width = Core.DpiMetrics.LogicalPixels(_pixelWidth, scale);
        Picture.Height = Core.DpiMetrics.LogicalPixels(_pixelHeight, scale);
    }

    internal void OnRasterizationScaleChanged()
    {
        if (Visibility != Visibility.Visible || Picture.Source is null) return;
        double oldScale = _imageScale, newScale = XamlRoot?.RasterizationScale ?? 1;
        double x = Core.DpiMetrics.RescaleOffset(Scroller.HorizontalOffset, oldScale, newScale);
        double y = Core.DpiMetrics.RescaleOffset(Scroller.VerticalOffset, oldScale, newScale);
        double zoom = Scroller.ZoomFactor;
        ApplyPixelSize();
        Stage.UpdateLayout();
        if (_fit) FitToWindow();
        else
        {
            UpdateCanvas(zoom);
            Scroller.ChangeView(x, y, (float)zoom, disableAnimation: true);
        }
    }

    /// <summary>
    /// True once a picture is shown and the viewer has a size. Before that the picture's width is NaN, and zoom values
    /// computed from it would be NaN too, which ScrollViewer rejects with an exception.
    /// </summary>
    private bool HasLayout =>
        double.IsFinite(Picture.Width) && Picture.Width > 0 && double.IsFinite(Picture.Height) && Picture.Height > 0
        && Scroller.ViewportWidth > 0 && Scroller.ViewportHeight > 0;

    private double FitZoom()
    {
        if (!HasLayout) return 1;
        double zoom = Math.Min(Scroller.ViewportWidth / Picture.Width, Scroller.ViewportHeight / Picture.Height);
        return Math.Min(1, zoom);
    }

    private void FitToWindow()
    {
        _fit = true;
        SetZoom(FitZoom(), null);
    }

    private void RequestViewReset()
    {
        CancelViewReset();
        _viewReset.Request();
        CompositionTarget.Rendering += CompleteViewReset;
    }

    private void CancelViewReset()
    {
        _viewReset.Cancel();
        CompositionTarget.Rendering -= CompleteViewReset;
    }

    private void CompleteViewReset(object? sender, object e)
    {
        if (Visibility != Visibility.Visible || !_fit)
        {
            CancelViewReset();
            return;
        }
        if (!HasLayout) return;
        FitToWindow();
        if (_viewReset.Observe(Scroller.ZoomFactor,
            Math.Clamp(FitZoom(), Scroller.MinZoomFactor, Scroller.MaxZoomFactor),
            Scroller.HorizontalOffset, Scroller.VerticalOffset)) CancelViewReset();
    }

    /// <summary>Zooms, keeping the point under <paramref name="anchor"/> (in viewport coordinates) in place.</summary>
    private void SetZoom(double zoom, Windows.Foundation.Point? anchor)
    {
        if (!HasLayout || !double.IsFinite(zoom) || zoom <= 0) return;
        if (!_fit) CancelViewReset();
        zoom = Math.Clamp(zoom, Scroller.MinZoomFactor, Scroller.MaxZoomFactor);
        double oldZoom = Scroller.ZoomFactor;
        double viewWidth = Scroller.ViewportWidth, viewHeight = Scroller.ViewportHeight;
        UpdateCanvas(zoom);
        Scroller.UpdateLayout();
        var point = anchor ?? new Windows.Foundation.Point(viewWidth / 2, viewHeight / 2);
        double contentX = (Scroller.HorizontalOffset + point.X) / oldZoom;
        double contentY = (Scroller.VerticalOffset + point.Y) / oldZoom;
        double offsetX = Math.Max(0, contentX * zoom - point.X);
        double offsetY = Math.Max(0, contentY * zoom - point.Y);
        if (_fit)
        {
            offsetX = 0;
            offsetY = 0;
        }
        Scroller.ChangeView(offsetX, offsetY, (float)zoom, disableAnimation: true);
        ZoomText.Text = $"{Math.Round(Scroller.ZoomFactor * 100)} %";
    }

    /// <summary>Keeps the canvas at least as large as the window at this zoom, so the picture can sit in its middle.</summary>
    private void UpdateCanvas(double zoom)
    {
        if (!HasLayout || !double.IsFinite(zoom) || zoom <= 0) return;
        Canvas.Width = Math.Max(Scroller.ViewportWidth / zoom, Picture.Width);
        Canvas.Height = Math.Max(Scroller.ViewportHeight / zoom, Picture.Height);
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;
        UpdateCanvas(Scroller.ZoomFactor);
        ZoomText.Text = $"{Math.Round(Scroller.ZoomFactor * 100)} %";
    }

    private void Stage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Visibility != Visibility.Visible) return;
        DispatcherQueue.SafeEnqueue(() =>
        {
            if (_fit) FitToWindow();
            else UpdateCanvas(Scroller.ZoomFactor);
        });
    }

    private void Canvas_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Scroller);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;
        _fit = false;
        SetZoom(Scroller.ZoomFactor * (delta > 0 ? 1.2 : 1 / 1.2), point.Position);
        e.Handled = true;
    }

    private void Canvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Scroller);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (point.Properties.IsXButton1Pressed || point.Properties.IsXButton2Pressed) return;
        _panning = Canvas.CapturePointer(e.Pointer);
        _panStart = point.Position;
        _panOffsetX = Scroller.HorizontalOffset;
        _panOffsetY = Scroller.VerticalOffset;
        ProtectedCursorHelper.Set(Canvas, InputSystemCursorShape.SizeAll);
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning) return;
        var position = e.GetCurrentPoint(Scroller).Position;
        Scroller.ChangeView(_panOffsetX - (position.X - _panStart.X), _panOffsetY - (position.Y - _panStart.Y), null, disableAnimation: true);
    }

    private void Canvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(Scroller).Properties;
        if (properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.XButton1Released) Step(-1);
        else if (properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.XButton2Released) Step(1);
        if (!_panning) return;
        Canvas.ReleasePointerCapture(e.Pointer);
        EndPan();
    }

    private void Canvas_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_fit && FitZoom() < 1)
        {
            _fit = false;
            SetZoom(1, e.GetPosition(Scroller));
        }
        else
        {
            FitToWindow();
        }
    }

    private void Canvas_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (CurrentPath is null) return;
        e.Handled = true;
        MenuFlyout menu = BuildActionsMenu(includeRotateAndDelete: true);
        menu.ShowAt(Canvas, new FlyoutShowOptions { Position = e.GetPosition(Canvas) });
    }

    // ---------------------------------------------------------------- menus and actions

    private MenuFlyout BuildWallpaperMenu()
    {
        var menu = new MenuFlyout();
        bool available = CurrentPath is { } path && !CloudFiles.IsOnlineOnly(path);
        menu.Items.Add(MenuItem("WallpaperCurrent", "\uE7F4", () => _ = SetWallpaperAsync(WallpaperStyle.Current), enabled: available));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("WallpaperFill", null, () => _ = SetWallpaperAsync(WallpaperStyle.Fill), enabled: available));
        menu.Items.Add(MenuItem("WallpaperFit", null, () => _ = SetWallpaperAsync(WallpaperStyle.Fit), enabled: available));
        menu.Items.Add(MenuItem("WallpaperStretch", null, () => _ = SetWallpaperAsync(WallpaperStyle.Stretch), enabled: available));
        menu.Items.Add(MenuItem("WallpaperTile", null, () => _ = SetWallpaperAsync(WallpaperStyle.Tile), enabled: available));
        menu.Items.Add(MenuItem("WallpaperCenter", null, () => _ = SetWallpaperAsync(WallpaperStyle.Center), enabled: available));
        menu.Items.Add(MenuItem("WallpaperSpan", null, () => _ = SetWallpaperAsync(WallpaperStyle.Span), enabled: available));
        return menu;
    }

    private MenuFlyout BuildActionsMenu(bool includeRotateAndDelete)
    {
        var menu = new MenuFlyout();
        bool available = CurrentPath is { } path && !CloudFiles.IsOnlineOnly(path);

        menu.Items.Add(MenuItem("CopyImage", "\uE8C8", () => _ = CopyImageAsync(), "Ctrl+C", available));
        menu.Items.Add(MenuItem("CopyFile", "\uE8C8", CopyFileToClipboard, "Ctrl+Shift+C"));
        menu.Items.Add(MenuItem("CopyPath", "\uE62F", CopyCurrentPath));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("SaveAs", "\uE792", () => _ = SaveAsAsync(), "Ctrl+S", available));
        menu.Items.Add(MenuItem("Print", "\uE749", PrintCurrent, "Ctrl+P", available));
        menu.Items.Add(new MenuFlyoutSeparator());

        var wallpaperSub = new MenuFlyoutSubItem
        {
            Text = Loc.T("SetAsBackground"),
            Icon = new FontIcon { Glyph = "\uE7F4" },
            IsEnabled = available,
        };
        wallpaperSub.Items.Add(MenuItem("WallpaperCurrent", "\uE7F4", () => _ = SetWallpaperAsync(WallpaperStyle.Current), enabled: available));
        wallpaperSub.Items.Add(new MenuFlyoutSeparator());
        wallpaperSub.Items.Add(MenuItem("WallpaperFill", null, () => _ = SetWallpaperAsync(WallpaperStyle.Fill), enabled: available));
        wallpaperSub.Items.Add(MenuItem("WallpaperFit", null, () => _ = SetWallpaperAsync(WallpaperStyle.Fit), enabled: available));
        wallpaperSub.Items.Add(MenuItem("WallpaperStretch", null, () => _ = SetWallpaperAsync(WallpaperStyle.Stretch), enabled: available));
        wallpaperSub.Items.Add(MenuItem("WallpaperTile", null, () => _ = SetWallpaperAsync(WallpaperStyle.Tile), enabled: available));
        wallpaperSub.Items.Add(MenuItem("WallpaperCenter", null, () => _ = SetWallpaperAsync(WallpaperStyle.Center), enabled: available));
        wallpaperSub.Items.Add(MenuItem("WallpaperSpan", null, () => _ = SetWallpaperAsync(WallpaperStyle.Span), enabled: available));
        menu.Items.Add(wallpaperSub);

        menu.Items.Add(MenuItem(_slideshowActive ? "SlideshowStop" : "SlideshowStart", _slideshowActive ? "\uE71A" : "\uE768", ToggleSlideshow, "F5", _pictures.Count > 1));

        if (includeRotateAndDelete)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuItem("RotateLeft", "\uE7AD", () => Rotate(-1), "Shift+R", available));
            menu.Items.Add(MenuItem("RotateRight", "\uE7AD", () => Rotate(1), "R", available));
            menu.Items.Add(MenuItem("FlipHorizontal", "\uE8AB", FlipHorizontal, "H", available));
            menu.Items.Add(MenuItem("FlipVertical", "\uE8CB", FlipVertical, "V", available));
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("FileInfoTitle", "\uE946", ToggleInfoPanel, "I"));
        menu.Items.Add(MenuItem("OpenWith", "\uE8A7", OpenWithCurrent));
        menu.Items.Add(MenuItem("OpenExternal", "\uE8A7", OpenExternalCurrent, "Enter"));
        menu.Items.Add(MenuItem("Properties", "\uE946", ShowCurrentProperties, "Alt+Enter"));

        if (includeRotateAndDelete)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(MenuItem("Delete", "\uE74D", () => _ = DeleteCurrentAsync(Native.IsKeyDown(0x10)), "Del"));
        }

        return menu;
    }

    private static MenuFlyoutItem MenuItem(string key, string? glyph, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem
        {
            Text = Loc.T(key),
            IsEnabled = enabled,
        };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => action();
        return item;
    }

    private async Task SetWallpaperAsync(WallpaperStyle style)
    {
        if (_busyAction || CurrentPath is not { } path) return;
        if (CloudFiles.IsOnlineOnly(path))
        {
            ShowNotice(Loc.T("OnlineOnlyNote"), InfoBarSeverity.Warning);
            return;
        }
        _busyAction = true;
        try
        {
            await WallpaperService.SetDesktopBackgroundAsync(path, style, _transform, CancellationToken.None);
            ShowNotice(Loc.T("WallpaperSetDone"), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowNotice(Loc.F("WallpaperSetFailed", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task CopyImageAsync()
    {
        if (_busyAction || CurrentPath is not { } path) return;
        if (CloudFiles.IsOnlineOnly(path))
        {
            ShowNotice(Loc.T("OnlineOnlyNote"), InfoBarSeverity.Warning);
            return;
        }
        _busyAction = true;
        try
        {
            (byte[] dib, byte[] png) = await ImageLoader.RenderForClipboardAsync(path, _transform, CancellationToken.None);
            if (ImageLoader.TrySetClipboardImage(_owner.Hwnd, dib, png))
            {
                ShowNotice(Loc.T("CopyImageDone"), InfoBarSeverity.Informational);
            }
            else
            {
                ShowNotice(Loc.T("ClipboardBusy"), InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowNotice(Loc.F("CopyImageFailed", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _busyAction = false;
        }
    }

    private void CopyFileToClipboard()
    {
        if (CurrentPath is not { } path) return;
        if (!FileClipboard.Put(new[] { path }, cut: false, _owner.Hwnd))
        {
            ShowNotice(Loc.T("ClipboardBusy"), InfoBarSeverity.Warning);
            return;
        }
        _owner.SetCutPaths([]);
        ShowNotice(Loc.F("CopyDone", 1), InfoBarSeverity.Informational);
    }

    private void CopyCurrentPath()
    {
        if (CurrentPath is not { } path) return;
        string logical = CompressedFolders.LogicalParsingName(path);
        var package = new DataPackage();
        package.SetText(logical.Contains(' ') ? $"\"{logical}\"" : logical);
        Clipboard.SetContent(package);
        ShowNotice(Loc.T("PathCopied"), InfoBarSeverity.Informational);
    }

    private async Task SaveAsAsync()
    {
        if (_busyAction || CurrentPath is not { } path || XamlRoot is null) return;
        if (CloudFiles.IsOnlineOnly(path))
        {
            ShowNotice(Loc.T("OnlineOnlyNote"), InfoBarSeverity.Warning);
            return;
        }
        _busyAction = true;
        try
        {
            string suggested = WallpaperSupport.SuggestedSaveAsName(path);
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(suggested),
                DefaultFileExtension = Path.GetExtension(suggested),
            };
            picker.FileTypeChoices.Add("PNG", [".png"]);
            picker.FileTypeChoices.Add("JPEG", [".jpg", ".jpeg"]);
            picker.FileTypeChoices.Add("BMP", [".bmp"]);
            picker.FileTypeChoices.Add("TIFF", [".tif", ".tiff"]);

            PickFileResult? picked = await picker.PickSaveFileAsync();
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path)) return;

            await ImageLoader.SaveTransformedAsync(path, picked.Path, _transform, CancellationToken.None);
            ShowNotice(Loc.F("SaveAsDone", Path.GetFileName(picked.Path)), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowNotice(Loc.F("SaveAsFailed", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _busyAction = false;
        }
    }

    private void PrintCurrent()
    {
        if (CurrentPath is not { } path) return;
        if (CloudFiles.IsOnlineOnly(path))
        {
            ShowNotice(Loc.T("OnlineOnlyNote"), InfoBarSeverity.Warning);
            return;
        }
        if (!ShellActions.Open(path, _owner.Hwnd, "print"))
        {
            ShowNotice(Loc.T("PrintFailed"), InfoBarSeverity.Warning);
        }
    }

    private void OpenWithCurrent()
    {
        if (CurrentPath is { } path) ShellActions.OpenWith(path, _owner.Hwnd);
    }

    private void OpenExternalCurrent()
    {
        if (CurrentPath is { } path) ShellActions.Open(path, _owner.Hwnd);
    }

    private void ShowCurrentProperties()
    {
        if (CurrentPath is { } path) ShellActions.ShowProperties(new[] { path }, _owner.Hwnd);
    }

    // ---------------------------------------------------------------- commands

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _fit = false;
        SetZoom(Scroller.ZoomFactor * 1.25, null);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _fit = false;
        SetZoom(Scroller.ZoomFactor / 1.25, null);
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private void Actual_Click(object sender, RoutedEventArgs e)
    {
        _fit = false;
        SetZoom(1, null);
    }

    private void Rotate(int turns)
    {
        _transform = _transform.Rotate(turns);
        CancelAhead();
        _ = ShowCurrentAsync();
    }

    private void FlipHorizontal()
    {
        _transform = _transform.ToggleFlipHorizontal();
        CancelAhead();
        _ = ShowCurrentAsync();
    }

    private void FlipVertical()
    {
        _transform = _transform.ToggleFlipVertical();
        CancelAhead();
        _ = ShowCurrentAsync();
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => Rotate(-1);

    private void RotateRight_Click(object sender, RoutedEventArgs e) => Rotate(1);

    private void FlipHorizontal_Click(object sender, RoutedEventArgs e) => FlipHorizontal();

    private void FlipVertical_Click(object sender, RoutedEventArgs e) => FlipVertical();

    private void Slideshow_Click(object sender, RoutedEventArgs e) => ToggleSlideshow();

    private void WallpaperButton_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPath is null) return;
        BuildWallpaperMenu().ShowAt(WallpaperButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void InfoToggle_Click(object sender, RoutedEventArgs e) => ToggleInfoPanel();

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPath is null) return;
        BuildActionsMenu(includeRotateAndDelete: false).ShowAt(MoreButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e) => CopyCurrentPath();

    private void Properties_Click(object sender, RoutedEventArgs e) => ShowCurrentProperties();

    private void ToggleFullScreen()
    {
        bool full = _owner.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        _owner.AppWindow.SetPresenter(full ? AppWindowPresenterKind.Overlapped : AppWindowPresenterKind.FullScreen);
        FullScreenGlyph.Glyph = full ? "\uE740" : "\uE73F";
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private async void Delete_Click(object sender, RoutedEventArgs e) => await DeleteCurrentAsync(permanently: Native.IsKeyDown(0x10));

    /// <summary>
    /// Moves the picture to the Recycle Bin, or deletes it for good after the app asked, and shows the next one. A
    /// failure shows on the app's progress card, and the picture then stays in the viewer.
    /// </summary>
    private async Task DeleteCurrentAsync(bool permanently)
    {
        if (_deleting || _pictures.Count == 0 || Visibility != Visibility.Visible) return;
        _deleting = true;
        try
        {
            string path = _pictures[_index];
            if (!await _owner.DeleteAsync(new[] { path }, permanently)) return;
            if (Visibility != Visibility.Visible || File.Exists(path)) return;
            int removedAt = _pictures.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (removedAt < 0) return;
            bool wasCurrent = removedAt == _index;
            _pictures.RemoveAt(removedAt);
            CancelAhead();
            if (_pictures.Count == 0)
            {
                Close();
                return;
            }
            if (_pictures.Count <= 1) StopSlideshow();
            if (removedAt < _index) _index--;
            else _index = Math.Min(_index, _pictures.Count - 1);
            if (wasCurrent)
            {
                _transform = PictureTransform.Identity;
                await ShowCurrentAsync();
            }
            else
            {
                InfoText.Text = FormatInfoText();
                PreviousButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
                NextButton.Visibility = _index < _pictures.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally
        {
            _deleting = false;
        }
    }

    private string FormatInfoText() => _originalWidth > 0 && _originalHeight > 0
        ? $"{_index + 1} / {_pictures.Count}   ·   {_originalWidth} × {_originalHeight}   ·   {SizeFormat.Format(_fileBytes)}"
        : $"{_index + 1} / {_pictures.Count}";

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Previous_Click(object sender, RoutedEventArgs e) => Step(-1);

    private void Next_Click(object sender, RoutedEventArgs e) => Step(1);

    internal async void HandleKey(KeyRoutedEventArgs e)
    {
        bool buttonFocused = false;
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ContentDialog) return;
            if (node is TextBlock { SelectedText.Length: > 0 } && e.Key == VirtualKey.C && Native.IsKeyDown(0x11)) return;
            if (node is ButtonBase) buttonFocused = true;
        }
        bool shift = Native.IsKeyDown(0x10);
        var command = ViewerKeyboard.Command(e.Key, Visibility == Visibility.Visible, buttonFocused, Native.IsKeyDown(0x11), Native.IsKeyDown(0x12), shift);
        if (command == ViewerCommand.None) return;
        // Mark handled before a delete dialog can yield or the covered list sees the key.
        e.Handled = true;
        switch (command)
        {
            case ViewerCommand.Close:
                if (_slideshowActive) StopSlideshow();
                else if (_owner.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) ToggleFullScreen();
                else Close();
                break;
            case ViewerCommand.Previous:
                Step(-1);
                break;
            case ViewerCommand.Next:
                Step(1);
                break;
            case ViewerCommand.First:
                Step(-_index);
                break;
            case ViewerCommand.Last:
                Step(_pictures.Count - 1 - _index);
                break;
            case ViewerCommand.ZoomIn:
                ZoomIn_Click(this, e);
                break;
            case ViewerCommand.ZoomOut:
                ZoomOut_Click(this, e);
                break;
            case ViewerCommand.Fit:
                FitToWindow();
                break;
            case ViewerCommand.ActualSize:
                Actual_Click(this, e);
                break;
            case ViewerCommand.Rotate:
                Rotate(shift ? -1 : 1);
                break;
            case ViewerCommand.FlipHorizontal:
                FlipHorizontal();
                break;
            case ViewerCommand.FlipVertical:
                FlipVertical();
                break;
            case ViewerCommand.Slideshow:
                ToggleSlideshow();
                break;
            case ViewerCommand.ToggleInfo:
                ToggleInfoPanel();
                break;
            case ViewerCommand.CopyImage:
                await CopyImageAsync();
                break;
            case ViewerCommand.CopyFile:
                CopyFileToClipboard();
                break;
            case ViewerCommand.SaveAs:
                await SaveAsAsync();
                break;
            case ViewerCommand.Print:
                PrintCurrent();
                break;
            case ViewerCommand.Properties:
                ShowCurrentProperties();
                break;
            case ViewerCommand.FullScreen:
                ToggleFullScreen();
                break;
            case ViewerCommand.Delete:
                if (!e.KeyStatus.WasKeyDown) await DeleteCurrentAsync(shift);
                break;
            case ViewerCommand.OpenExternal:
                OpenExternalCurrent();
                break;
            default:
                return;
        }
    }
}

/// <summary>Sets the cursor of an element, which UIElement only allows from inside the element's own class.</summary>
internal static class ProtectedCursorHelper
{
    private static readonly System.Reflection.PropertyInfo? Property =
        typeof(UIElement).GetProperty("ProtectedCursor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    public static void Set(UIElement element, InputSystemCursorShape shape)
    {
        try
        {
            Property?.SetValue(element, InputSystemCursor.Create(shape));
        }
        catch (System.Reflection.TargetInvocationException)
        {
        }
    }
}
