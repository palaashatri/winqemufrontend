using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.UI;
using WinQemu.App.ViewModels;
using WinQemu.Core.Configuration;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Display;
using WinQemu.Native.GuestDisplay;
using WinQemu.Qemu.Processes;

namespace WinQemu.App;

public sealed partial class VmDisplayWindow : Window
{
    private readonly VmCardItem _card;
    private readonly ManagedVmSession _session;
    private readonly RfbVncClient _vncClient = new();
    private WriteableBitmap? _bitmap;
    private byte[]? _presentBuffer;
    private PendingFrame? _pendingFrame;
    private int _presentQueued;
    private int _connectInProgress;
    private bool _isFullscreen;
    private bool _windowClosed;
    private readonly CancellationTokenSource _windowLifetimeCts = new();
    private bool _vncDisconnected;
    private byte _pointerButtonMask;
    private byte _guestPointerMask;
    private int _lastGuestX;
    private int _lastGuestY;
    private bool _inputReleasedByHostKey;
    private bool _altGrHeld;
    private string? _lastSentClipboardText;

    /// <summary>
    /// A coalesced frame plus whether presenting it must copy the whole
    /// snapshot because an earlier pending frame was replaced. Keeping the flag
    /// on the frame it describes prevents a dropped-frame marker from being
    /// consumed by a different present.
    /// </summary>
    private sealed record PendingFrame(FramebufferUpdateEventArgs Frame, bool RequiresFullCopy);

    public VmDisplayWindow(VmCardItem card, ManagedVmSession session)
    {
        InitializeComponent();
        _card = card;
        _session = session;

        ConfigureBackdropAndTheme();

        Title = $"{card.Name} — WinQEMU Display";
        TitleText.Text = $"{card.Name} · {card.ArchitectureBadge}";

        var isWhpx = string.Equals(session.ActiveAccelerator, "whpx", StringComparison.OrdinalIgnoreCase);
        AccelBadgeText.Text = isWhpx ? "WHPX ACCELERATED" : "TCG EMULATION";
        AccelBadgeIcon.Glyph = isWhpx ? "\uE945" : "\uE964";
        AccelBadgeBorder.Background = MainWindow.ResolveThemeBrush(AccelBadgeBorder, isWhpx ? "SystemFillColorSuccessBackgroundBrush" : "SystemFillColorAttentionBackgroundBrush", Color.FromArgb(255, 0xF6, 0xF6, 0xF6));
        AccelBadgeBorder.BorderBrush = MainWindow.ResolveThemeBrush(AccelBadgeBorder, "CardStrokeColorDefaultBrush", Color.FromArgb(255, 0x80, 0x80, 0x80));

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1140, 780));
        }
        catch
        {
        }

        Closed += OnWindowClosed;
        Activated += OnWindowActivated;
        _vncClient.FrameUpdated += OnVncFrameUpdated;
        _vncClient.Disconnected += OnVncDisconnected;
        _vncClient.ServerClipboardReceived += OnServerClipboardReceived;
        _ = ConnectVncAsync();
    }

    private void ConfigureBackdropAndTheme()
    {
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
            }
            else if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
        }
        catch
        {
        }

        if (App.CurrentMainWindow?.Content is FrameworkElement mainRoot)
        {
            RootGrid.RequestedTheme = mainRoot.RequestedTheme;
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 960;
        Grid.SetRow(DisplayActionsScroller, narrow ? 1 : 0);
        Grid.SetColumn(DisplayActionsScroller, narrow ? 0 : 1);
        Grid.SetColumnSpan(DisplayActionsScroller, narrow ? 2 : 1);
    }

    private async Task ConnectVncAsync()
    {
        if (_session.LaunchSpec.Endpoints.VncPort is not > 0)
        {
            OverlayStatusText.Text = "Headless or external display mode.";
            return;
        }

        if (Interlocked.Exchange(ref _connectInProgress, 1) == 1)
        {
            return;
        }

        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ReconnectButton.Visibility = Visibility.Collapsed;
                OverlayStatusText.Visibility = Visibility.Visible;
                OverlayStatusText.Text = "Connecting to guest display...";
            });
            await _vncClient.ConnectLocalhostAsync(
                _session.LaunchSpec.Endpoints.VncPort.Value,
                cancellationToken: _windowLifetimeCts.Token,
                password: _session.VncPassword);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_windowClosed)
                {
                    return;
                }

                _vncDisconnected = false;
                OverlayStatusText.Visibility = Visibility.Collapsed;
                ReconnectButton.Visibility = Visibility.Collapsed;
                _inputReleasedByHostKey = false;
                var focused = ViewportFocusSink.Focus(FocusState.Programmatic);
                UpdateViewportCaptureVisualState(focused || ViewportFocusSink.FocusState != FocusState.Unfocused);
            });
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_windowClosed)
                {
                    return;
                }

                _vncDisconnected = true;
                OverlayStatusText.Visibility = Visibility.Visible;
                OverlayStatusText.Text = $"Display connection error: {ex.Message}";
                ReconnectButton.Visibility = Visibility.Visible;
                StatusFooterText.Text = $"Disconnected from guest display: {ex.Message}";
            });
        }
        finally
        {
            Interlocked.Exchange(ref _connectInProgress, 0);
        }
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        await ConnectVncAsync();
    }

    // Issue #19: surface a VNC disconnect immediately; keep the last frame
    // behind the overlay and offer an explicit reconnect.
    private void OnVncDisconnected(object? sender, Exception? fault)
    {
        if (_windowClosed)
        {
            return;
        }

        _pointerButtonMask = 0;
        _guestPointerMask = 0;
        _altGrHeld = false;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed)
            {
                return;
            }

            _vncDisconnected = true;
            var detail = fault is not null ? fault.Message : "connection closed";
            OverlayStatusText.Visibility = Visibility.Visible;
            OverlayStatusText.Text = $"Disconnected from guest display: {detail}";
            ReconnectButton.Visibility = Visibility.Visible;
            StatusFooterText.Text = $"Disconnected from guest display: {detail}";
        });
    }

    private void OnServerClipboardReceived(object? sender, string text)
    {
        // Issue #45: guest -> host clipboard. Marshalled to the UI thread;
        // remember the text so it is not echoed straight back to the guest.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed || !_card.Vm.Integration.EnableClipboardSharing)
            {
                return;
            }

            _lastSentClipboardText = text;
            try
            {
                var package = new DataPackage();
                package.SetText(text);
                Clipboard.SetContent(package);
            }
            catch (Exception ex)
            {
                StatusFooterText.Text = $"Guest clipboard could not be copied to host clipboard: {ex.Message}";
            }
        });
    }

    private async Task TrySyncHostClipboardToGuestAsync()
    {
        if (_windowClosed || !_vncClient.IsConnected || !_card.Vm.Integration.EnableClipboardSharing)
        {
            return;
        }

        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
            {
                return;
            }

            var text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text) || string.Equals(text, _lastSentClipboardText, StringComparison.Ordinal))
            {
                return;
            }

            // Only remember text the client confirms it wrote; otherwise the
            // same text would be skipped after a reconnect.
            if (await _vncClient.SendClipboardTextAsync(text))
            {
                _lastSentClipboardText = text;
            }
        }
        catch (Exception ex)
        {
            StatusFooterText.Text = $"Host clipboard could not be sent to guest: {ex.Message}";
        }
    }

    private void ReportActionFailure(string action, Exception ex)
    {
        StatusFooterText.Text = $"{action} failed: {ex.Message}";
    }

    // Issue #30: keep-latest present coalescing. Frames may arrive faster
    // than the dispatcher drains; only the newest pending frame is kept.
    private void OnVncFrameUpdated(object? sender, FramebufferUpdateEventArgs e)
    {
        // A replaced frame's dirty rectangles never reach the presenter, so the
        // frame that replaces it carries a full-copy requirement of its own.
        var candidate = new PendingFrame(e, RequiresFullCopy: false);
        while (true)
        {
            var previous = Interlocked.CompareExchange(ref _pendingFrame, candidate, null);
            if (previous is null)
            {
                break;
            }

            candidate = new PendingFrame(e, RequiresFullCopy: true);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _pendingFrame, candidate, previous), previous))
            {
                break;
            }
        }

        if (Interlocked.Exchange(ref _presentQueued, 1) == 1)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(PresentLatestPendingFrame);
    }

    private void PresentLatestPendingFrame()
    {
        while (true)
        {
            var latest = Interlocked.Exchange(ref _pendingFrame, null);
            Interlocked.Exchange(ref _presentQueued, 0);
            if (latest is null)
            {
                return;
            }

            try
            {
                PresentFrame(latest.Frame, latest.RequiresFullCopy);
            }
            catch (Exception ex)
            {
                ReportActionFailure("Display present", ex);
            }

            if (Volatile.Read(ref _pendingFrame) is null)
            {
                return;
            }

            if (Interlocked.Exchange(ref _presentQueued, 1) == 1)
            {
                DispatcherQueue.TryEnqueue(PresentLatestPendingFrame);
                return;
            }
        }
    }

    private void PresentFrame(FramebufferUpdateEventArgs e, bool forceFullCopy)
    {
        if (_windowClosed || e.Width <= 0 || e.Height <= 0)
        {
            return;
        }

        if (_bitmap is null || _bitmap.PixelWidth != e.Width || _bitmap.PixelHeight != e.Height)
        {
            _bitmap = new WriteableBitmap(e.Width, e.Height);
            FramebufferImage.Source = _bitmap;
            _presentBuffer = null;
        }

        var requiredBytes = (long)e.Width * e.Height * 4;
        if (requiredBytes > int.MaxValue || e.BgraPixels.Length < requiredBytes)
        {
            return;
        }

        // Issue #45: the client carries dirty rectangles, so present through
        // the presenter into a persistent buffer instead of a full copy when
        // only part of the frame changed.
        if (_presentBuffer is null || _presentBuffer.Length < requiredBytes || forceFullCopy)
        {
            _presentBuffer = new byte[requiredBytes];
            e.BgraPixels.CopyTo(_presentBuffer, 0);
        }
        else if (e.DirtyRects.Count == 0 ||
                 (e.DirtyRects.Count == 1 && e.DirtyRects[0].X == 0 && e.DirtyRects[0].Y == 0 &&
                  e.DirtyRects[0].Width == e.Width && e.DirtyRects[0].Height == e.Height))
        {
            e.BgraPixels.CopyTo(_presentBuffer, 0);
        }
        else
        {
            FastFramebufferPresenter.BlitDirtyRegions(e.BgraPixels, _presentBuffer, e.Width, e.Height, e.DirtyRects);
        }

        using var stream = _bitmap.PixelBuffer.AsStream();
        stream.Position = 0;
        stream.Write(_presentBuffer, 0, (int)requiredBytes);
        _bitmap.Invalidate();
        if (_vncClient.IsConnected)
        {
            // A frame queued before the disconnect must not dismiss the
            // reconnect controls of a dead connection.
            _vncDisconnected = false;
            OverlayStatusText.Visibility = Visibility.Collapsed;
            ReconnectButton.Visibility = Visibility.Collapsed;
        }

        var metrics = _session.SampleHostMetrics();
        MetricsFooterText.Text = $"{e.Width}x{e.Height} - Frame #{_vncClient.FramesReceived} - Host CPU {metrics.HostCpuUsagePercent:0.0}% - Working Set {metrics.HostWorkingSetBytes / (1024 * 1024)} MiB";
    }

    private async void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_session.StateMachine.State == VmState.Paused)
            {
                await _session.ResumeAsync();
                _card.State = VmState.Running;
                PauseResumeIcon.Glyph = "\uE769";
                PauseResumeText.Text = "Pause";
            }
            else
            {
                await _session.PauseAsync();
                _card.State = VmState.Paused;
                PauseResumeIcon.Glyph = "\uE768";
                PauseResumeText.Text = "Resume";
            }
        }
        catch (Exception ex)
        {
            ReportActionFailure("Pause/Resume", ex);
        }
    }

    private async void OnRestartClick(object sender, RoutedEventArgs e)
    {
        try { await _session.RestartAsync(); }
        catch (Exception ex) { ReportActionFailure("Restart", ex); }
    }

    private async void OnCtrlAltDelClick(object sender, RoutedEventArgs e)
    {
        try { await _vncClient.SendCtrlAltDeleteAsync(); }
        catch (Exception ex) { ReportActionFailure("Ctrl+Alt+Del", ex); }
    }

    private void OnScreenshotClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var pixels = _vncClient.SnapshotCurrentFramebuffer(out var w, out var h);
            if (w > 0 && h > 0 && !string.IsNullOrWhiteSpace(_card.Vm.DirectoryPath))
            {
                var shotPath = Path.Combine(
                    VmDirectoryLayout.GetScreenshotsDirectory(_card.Vm.DirectoryPath),
                    $"capture-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.png");
                FastFramebufferPresenter.SaveBgraAsPng(shotPath, pixels, w, h);
                _card.ScreenshotPath = shotPath;
                StatusFooterText.Text = $"Saved screenshot: {Path.GetFileName(shotPath)}";
            }
            else
            {
                StatusFooterText.Text = "Screenshot failed: no guest framebuffer is available yet.";
            }
        }
        catch (Exception ex)
        {
            ReportActionFailure("Screenshot", ex);
        }
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _isFullscreen = !_isFullscreen;
            AppWindow.SetPresenter(_isFullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
            FullscreenIcon.Glyph = _isFullscreen ? "\uE73F" : "\uE740";
            FullscreenText.Text = _isFullscreen ? "Exit Fullscreen" : "Fullscreen";
        }
        catch (Exception ex)
        {
            ReportActionFailure("Fullscreen", ex);
        }
    }

    private async void OnShutDownClick(object sender, RoutedEventArgs e)
    {
        try { await _session.ShutDownGracefullyAsync(); }
        catch (Exception ex) { ReportActionFailure("Shut Down", ex); }
    }

    private async void OnViewportPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        await HandleViewportPreviewKeyAsync(e, isDown: true);
    }

    private async void OnViewportPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        await HandleViewportPreviewKeyAsync(e, isDown: false);
    }

    private static bool IsAltGrChord(KeyRoutedEventArgs e) =>
        e.KeyStatus.ScanCode == 0x38 &&
        e.KeyStatus.IsExtendedKey &&
        e.Key is VirtualKey.Menu or VirtualKey.Control;

    private async Task HandleViewportPreviewKeyAsync(KeyRoutedEventArgs e, bool isDown)
    {
        if (!_vncClient.IsConnected)
        {
            return;
        }

        var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var menuPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // AltGr is reported as Ctrl+Alt; forward it to the guest instead of
        // treating it as the host-key chord. Track it across events because a
        // character key pressed while AltGr is held is not itself an AltGr
        // modifier event.
        var isAltGrEvent = IsAltGrChord(e);
        if (isAltGrEvent)
        {
            _altGrHeld = isDown;
        }

        if (ctrlPressed && menuPressed && e.Key != VirtualKey.Delete && !isAltGrEvent && !_altGrHeld)
        {
            e.Handled = true;
            _inputReleasedByHostKey = true;
            try
            {
                await _vncClient.ReleaseAllPressedKeysAsync();
            }
            catch (Exception ex)
            {
                ReportActionFailure("Release keys", ex);
            }

            PauseResumeBtn.Focus(FocusState.Programmatic);
            StatusFooterText.Text = "Input released to host (Click guest display to capture keyboard & mouse)";
            return;
        }

        e.Handled = true;
        try
        {
            // Issue #38: the client records the keysym from the shift state at
            // key-down and reuses it on key-up.
            await _vncClient.SendVirtualKeyEventAsync((int)e.Key, isDown, shiftPressed);
        }
        catch (Exception ex)
        {
            ReportActionFailure("Send key", ex);
        }
    }

    private void OnViewportGotFocus(object sender, RoutedEventArgs e)
    {
        _inputReleasedByHostKey = false;
        UpdateViewportCaptureVisualState(hasFocus: true);
        _ = TrySyncHostClipboardToGuestAsync();
    }

    // Issue #38: on focus loss also send a mask-0 pointer event at the last
    // guest position so a guest drag cannot stick.
    private async Task ReleaseGuestPointerAndKeysAsync()
    {
        if (!_vncClient.IsConnected)
        {
            return;
        }

        try
        {
            await _vncClient.SendPointerEventAsync(_lastGuestX, _lastGuestY, 0);
            _guestPointerMask = 0;
            await _vncClient.ReleaseAllPressedKeysAsync();
        }
        catch (Exception ex)
        {
            ReportActionFailure("Release guest input", ex);
        }
    }

    private async void OnViewportLostFocus(object sender, RoutedEventArgs e)
    {
        _pointerButtonMask = 0;
        _altGrHeld = false;
        UpdateViewportCaptureVisualState(hasFocus: false, releasedByHostKey: _inputReleasedByHostKey);
        await ReleaseGuestPointerAndKeysAsync();
    }

    private void UpdateViewportCaptureVisualState(bool hasFocus, bool releasedByHostKey = false)
    {
        ViewportBorder.BorderBrush = hasFocus
            ? MainWindow.ResolveThemeBrush(ViewportBorder, "AccentFillColorDefaultBrush", Color.FromArgb(255, 0x00, 0x78, 0xD4))
            : MainWindow.ResolveThemeBrush(ViewportBorder, "CardStrokeColorDefaultBrush", Color.FromArgb(255, 0x30, 0x36, 0x3D));

        var vncPort = _session.LaunchSpec.Endpoints.VncPort;
        var endpointPrefix = _vncClient.IsConnected && vncPort is > 0
            ? $"Connected to 127.0.0.1:{vncPort.Value}"
            : _vncDisconnected ? "Disconnected from guest display" : "Display active";

        if (hasFocus)
        {
            StatusFooterText.Text = $"{endpointPrefix} · Keyboard & Mouse Captured ({_card.Vm.Input.HostKeyShortcut} to release)";
        }
        else if (releasedByHostKey)
        {
            StatusFooterText.Text = "Input released to host (Click guest display to capture keyboard & mouse)";
        }
        else
        {
            StatusFooterText.Text = $"{endpointPrefix} · Click inside guest display to type";
        }
    }

    private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _pointerButtonMask = 0;
            _altGrHeld = false;
            await ReleaseGuestPointerAndKeysAsync();
        }
        else
        {
            await TrySyncHostClipboardToGuestAsync();
        }
    }

    private async void OnViewportPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _inputReleasedByHostKey = false;
        ViewportFocusSink.Focus(FocusState.Programmatic);
        UpdateViewportCaptureVisualState(ViewportFocusSink.FocusState != FocusState.Unfocused);
        try { ViewportGrid.CapturePointer(e.Pointer); } catch { }
        if (!_vncClient.IsConnected)
        {
            return;
        }

        var pt = e.GetCurrentPoint(ViewportGrid);
        _pointerButtonMask = 0;
        if (pt.Properties.IsLeftButtonPressed) _pointerButtonMask |= 1;
        if (pt.Properties.IsMiddleButtonPressed) _pointerButtonMask |= 2;
        if (pt.Properties.IsRightButtonPressed) _pointerButtonMask |= 4;
        await SendMappedPointerAsync(e, _pointerButtonMask, updateFooterStatus: true);
    }

    private async void OnViewportPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_vncClient.IsConnected)
        {
            return;
        }

        await SendMappedPointerAsync(e, _pointerButtonMask, updateFooterStatus: _pointerButtonMask != 0);
    }

    private async void OnViewportPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _pointerButtonMask = 0;
        if (!_vncClient.IsConnected)
        {
            _guestPointerMask = 0;
            return;
        }

        try
        {
            await _vncClient.SendPointerEventAsync(_lastGuestX, _lastGuestY, 0);
            _guestPointerMask = 0;
        }
        catch (Exception ex) { ReportActionFailure("Release pointer", ex); }
    }

    private async void OnViewportPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        try { ViewportGrid.ReleasePointerCapture(e.Pointer); } catch { }
        if (!_vncClient.IsConnected)
        {
            _pointerButtonMask = 0;
            _guestPointerMask = 0;
            return;
        }

        var pt = e.GetCurrentPoint(ViewportGrid);
        byte nextMask = 0;
        if (pt.Properties.IsLeftButtonPressed) nextMask |= 1;
        if (pt.Properties.IsMiddleButtonPressed) nextMask |= 2;
        if (pt.Properties.IsRightButtonPressed) nextMask |= 4;
        _pointerButtonMask = nextMask;
        await SendMappedPointerAsync(e, _pointerButtonMask, updateFooterStatus: false);
    }

    // Issue #45: RFB wheel buttons 4/5 are bits 3/4 of the pointer mask.
    private async void OnViewportPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_vncClient.IsConnected)
        {
            return;
        }

        var pt = e.GetCurrentPoint(ViewportGrid);
        var delta = pt.Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        var mapped = MainWindow.TryMapViewportPointer(
            e,
            ViewportGrid,
            FramebufferImage,
            _vncClient.FramebufferWidth,
            _vncClient.FramebufferHeight,
            VmDisplayScalingMode.FitAspectRatio);
        if (mapped is null)
        {
            return;
        }

        var (gx, gy) = mapped.Value;
        _lastGuestX = gx;
        _lastGuestY = gy;
        var wheelBit = (byte)(delta > 0 ? 8 : 16);
        try
        {
            await _vncClient.SendPointerEventAsync(gx, gy, (byte)(_pointerButtonMask | wheelBit));
            await _vncClient.SendPointerEventAsync(gx, gy, _pointerButtonMask);
        }
        catch (Exception ex)
        {
            ReportActionFailure("Send wheel", ex);
        }
    }

    private async Task SendMappedPointerAsync(PointerRoutedEventArgs e, byte mask, bool updateFooterStatus = false)
    {
        if (!_vncClient.IsConnected)
        {
            return;
        }

        var mapped = MainWindow.TryMapViewportPointer(
            e,
            ViewportGrid,
            FramebufferImage,
            _vncClient.FramebufferWidth,
            _vncClient.FramebufferHeight,
            VmDisplayScalingMode.FitAspectRatio);
        if (mapped is null)
        {
            // Never send presses or movement for a pointer that is over a
            // letterbox bar: the coordinates would be outside the guest's
            // framebuffer. Deliver only releases of buttons the guest already
            // knows about, at the last valid coordinate, preserving partial
            // releases while another button stays held.
            var releasedMask = (byte)(_guestPointerMask & ~mask);
            if (releasedMask != 0)
            {
                var newGuestMask = (byte)(_guestPointerMask & mask);
                try
                {
                    await _vncClient.SendPointerEventAsync(_lastGuestX, _lastGuestY, newGuestMask);
                    _guestPointerMask = newGuestMask;
                }
                catch (Exception ex) { ReportActionFailure("Send pointer release", ex); }
            }

            return;
        }

        var (gx, gy) = mapped.Value;
        _lastGuestX = gx;
        _lastGuestY = gy;
        if (updateFooterStatus && _session.LaunchSpec.Endpoints.VncPort is { } port)
        {
            StatusFooterText.Text = $"Connected to 127.0.0.1:{port} · Captured ({gx},{gy}) · {_card.Vm.Input.HostKeyShortcut} to release";
        }

        try
        {
            await _vncClient.SendPointerEventAsync(gx, gy, mask);
            _guestPointerMask = mask;
        }
        catch (Exception ex)
        {
            ReportActionFailure("Send pointer", ex);
        }
    }

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _windowClosed = true;
        // Stop an in-progress reconnect before disposing the client, so it
        // cannot open another socket after disposal.
        try { await _windowLifetimeCts.CancelAsync(); } catch { }
        var settleDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (Volatile.Read(ref _connectInProgress) == 1 && DateTimeOffset.UtcNow < settleDeadline)
        {
            await Task.Delay(25);
        }

        _vncClient.FrameUpdated -= OnVncFrameUpdated;
        _vncClient.Disconnected -= OnVncDisconnected;
        _vncClient.ServerClipboardReceived -= OnServerClipboardReceived;
        await _vncClient.DisposeAsync();
        _windowLifetimeCts.Dispose();
    }
}
