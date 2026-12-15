using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinQemu.App.ViewModels;
using WinQemu.Core.Configuration;
using WinQemu.Core.Diagnostics;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Core.Presets;
using WinQemu.Display;
using WinQemu.Integration;
using WinQemu.Native.GuestDisplay;
using WinQemu.Networking;
using WinQemu.Qemu.Acceleration;
using WinQemu.Qemu.CommandBuilder;
using WinQemu.Qemu.Processes;
using WinQemu.Qemu.QemuImg;
using WinQemu.Storage;
using WinRT.Interop;

namespace WinQemu.App;

public sealed partial class MainWindow : Window
{
    private static readonly HttpClient SharedIsoDownloadHttpClient = CreateIsoDownloadHttpClient();
    private readonly MainViewModel _viewModel = new();
    private RfbVncClient? _embeddedVncClient;
    private WriteableBitmap? _embeddedBitmap;
    private byte[]? _embeddedPresentBuffer;
    private PendingEmbeddedFrame? _pendingEmbeddedFrame;
    private int _embeddedPresentQueued;
    private int _embeddedVncReconnectAttempts;
    private int _embeddedVncReconnectInProgress;
    private bool _embeddedVncDisconnected;
    private int _lastEmbeddedGuestX;
    private int _lastEmbeddedGuestY;
    private string? _lastSentEmbeddedClipboardText;
    private AppThemePreference? _qaTourSavedTheme;
    private ManagedVmSession? _activeConsoleSession;
    private CancellationTokenSource? _attachCts;
    private DispatcherTimer? _metricsTimer;
    private byte _embeddedPointerMask;
    private byte _embeddedGuestPointerMask;
    private bool _isFullscreen;
    private bool _allowCloseConfirmed;
    private bool _suppressConsoleSelectorAttach;
    private bool _inputReleasedByHostKey;
    private bool _altGrHeld;
    private bool _isIsoDownloadInProgress;

    // Official ISO downloads are streamed into the cache; both limits bound
    // what an unexpected/redirected endpoint can write to disk.
    private const long MaxIsoDownloadBytes = 16L * 1024 * 1024 * 1024;
    private static readonly TimeSpan IsoDownloadTimeout = TimeSpan.FromMinutes(60);
    private static readonly string[] TrustedDownloadDomains =
    [
        "alpinelinux.org",
        "ubuntu.com",
        "fedoraproject.org",
        "fedorapeople.org",
        "debian.org",
        "freebsd.org",
        "redhat.com"
    ];

    /// <summary>
    /// A coalesced frame plus whether presenting it must copy the whole
    /// snapshot because an earlier pending frame was replaced. Keeping the flag
    /// on the frame it describes prevents a dropped-frame marker from being
    /// consumed by a different present.
    /// </summary>
    private sealed record PendingEmbeddedFrame(FramebufferUpdateEventArgs Frame, bool RequiresFullCopy);

    private static HttpClient CreateIsoDownloadHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WinQEMU/1.0");
        return client;
    }

    private static void EnsureTrustedDownloadUri(Uri uri)
    {
        var trusted = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                      TrustedDownloadDomains.Any(domain =>
                          string.Equals(uri.Host, domain, StringComparison.OrdinalIgnoreCase) ||
                          uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
        if (!trusted)
        {
            throw new InvalidOperationException(
                $"Refusing to download from '{uri}': only official HTTPS distribution domains are allowed.");
        }
    }

    private static bool LooksLikeIso9660(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 0x8006)
            {
                return false;
            }

            stream.Position = 0x8000;
            Span<byte> header = stackalloc byte[6];
            if (stream.Read(header) != header.Length)
            {
                return false;
            }

            // Volume descriptor: type 1 (primary), identifier "CD001".
            return header[0] == 1 &&
                   header[1] == (byte)'C' && header[2] == (byte)'D' &&
                   header[3] == (byte)'0' && header[4] == (byte)'0' && header[5] == (byte)'1';
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUsableCachedIso(string path, OfficialOsDownloadEntry entry)
    {
        try
        {
            if (new FileInfo(path).Length == 0 || !LooksLikeIso9660(path))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(entry.Sha256Checksum))
            {
                using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                return string.Equals(hash, entry.Sha256Checksum, StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        TryConfigureWindows11BackdropAndTitleBar();
        VmGridView.ItemsSource = _viewModel.FilteredVms;
        ConsoleVmSelector.ItemsSource = _viewModel.AllVms;
        WizardPresetCombo.ItemsSource = GuestPresetCatalog.GetAll();
        WizardPresetCombo.SelectedIndex = 2; // Ubuntu default

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnMainWindowClosed;
        Activated += OnWindowActivated;

        // Surface view-model status messages (WHPX fallback, skipped configs,
        // skipped seed cleanup...) in the existing global status bar.
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.StatusText))
            {
                DispatcherQueue?.TryEnqueue(() => GlobalStatusText.Text = _viewModel.StatusText);
            }
        };

        _ = InitializeUiAsync();
    }

    public MainViewModel ViewModel => _viewModel;

    public void ReportUnhandledUiError(string message)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            var remediation = ErrorTranslator.Translate(message);
            GlobalStatusText.Text = $"{remediation.Title}: {remediation.UserFriendlyExplanation}";
        });
    }

    // Issue #21: dispose the view model (and through it every VM session)
    // when the main window has actually closed. Fires after the existing
    // AppWindow.Closing close-policy flow has allowed the close.
    private async void OnMainWindowClosed(object sender, WindowEventArgs e)
    {
        _metricsTimer?.Stop();
        _attachCts?.Cancel();
        // Cancelling the attach token does not stop an established receive loop;
        // dispose the embedded display client explicitly.
        try { await DetachEmbeddedVncClientAsync(_embeddedVncClient); } catch { }
        try
        {
            await _viewModel.DisposeAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"MainViewModel disposal failed on window close: {ex.Message}");
        }
    }

    private void TryConfigureWindows11BackdropAndTitleBar()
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

        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(CustomTitleBar);

            var iconIco = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
            if (File.Exists(iconIco))
            {
                AppWindow.SetIcon(iconIco);
            }

            var iconPng = Path.Combine(AppContext.BaseDirectory, "Assets", "icon-64.png");
            if (File.Exists(iconPng))
            {
                TitleBarBrandIcon.Source = new BitmapImage(new Uri(iconPng));
            }

            AppWindow.Resize(new Windows.Graphics.SizeInt32(1380, 880));
        }
        catch
        {
        }
    }

    private async Task InitializeUiAsync()
    {
        // Issue #44: --qa-tour is a DEBUG-only developer tool. In Release it
        // is ignored entirely and no synthetic VMs are provisioned.
        string? qaOutDir = null;
        var qaTourIgnoredInRelease = false;
#if DEBUG
        var args = App.LaunchArguments;
        var qaIdx = Array.FindIndex(args, a => string.Equals(a, "--qa-tour", StringComparison.OrdinalIgnoreCase));
        qaOutDir = (qaIdx >= 0 && qaIdx + 1 < args.Length) ? args[qaIdx + 1] : null;
        string? qaSavedStorageDir = null;
#else
        var releaseArgs = App.LaunchArguments;
        qaTourIgnoredInRelease = Array.Exists(releaseArgs, a => string.Equals(a, "--qa-tour", StringComparison.OrdinalIgnoreCase));
        if (qaTourIgnoredInRelease)
        {
            Debug.WriteLine("--qa-tour ignored in Release builds.");
        }
#endif

        try
        {
            await _viewModel.InitializeAsync();
            ApplyThemePreference(_viewModel.Settings.Theme);
            if (qaTourIgnoredInRelease)
            {
                GlobalStatusText.Text = "--qa-tour is ignored in Release builds.";
            }

#if DEBUG
            if (!string.IsNullOrWhiteSpace(qaOutDir))
            {
                // Throwaway in-memory storage override only: settings are
                // never saved, and the real storage directory is restored
                // after the tour.
                qaSavedStorageDir = _viewModel.Settings.VmStorageDirectory;
                _qaTourSavedTheme = _viewModel.Settings.Theme;
                var qaStorageDir = Path.Combine(
                    Path.GetTempPath(),
                    $"winqemu-qa-tour-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}");
                Directory.CreateDirectory(qaStorageDir);
                _viewModel.Settings.VmStorageDirectory = qaStorageDir;
                await _viewModel.ReloadVmLibraryAsync();
                await _viewModel.ProvisionMultiArchShowcaseVmsAsync();
            }
#endif

            RefreshTopStatusBanners();
            PopulateOsDownloadsView();
            PopulateSettingsAndDiagnosticsView();
            SwitchActiveView(LibraryViewPanel);
            UpdateResponsiveLayout(MainRootGrid.ActualWidth);

            if (_viewModel.FilteredVms.Count > 0)
            {
                VmGridView.SelectedIndex = 0;
                ConsoleVmSelector.SelectedIndex = 0;
            }

            _metricsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _metricsTimer.Tick += OnMetricsTimerTick;
            _metricsTimer.Start();

#if DEBUG
            if (!string.IsNullOrWhiteSpace(qaOutDir))
            {
                try
                {
                    await ExecuteAutomatedVisualAndFunctionalQaTourAsync(qaOutDir);
                }
                finally
                {
                    if (_qaTourSavedTheme is { } savedTheme)
                    {
                        ApplyThemePreference(savedTheme);
                        _qaTourSavedTheme = null;
                    }

                    if (qaSavedStorageDir is not null)
                    {
                        _viewModel.Settings.VmStorageDirectory = qaSavedStorageDir;
                    }
                }
            }
#endif
        }
        catch (Exception ex)
        {
#if DEBUG
            if (_qaTourSavedTheme is { } savedThemeForError)
            {
                ApplyThemePreference(savedThemeForError);
                _qaTourSavedTheme = null;
            }

            if (qaSavedStorageDir is not null)
            {
                _viewModel.Settings.VmStorageDirectory = qaSavedStorageDir;
            }
#endif
            if (!string.IsNullOrWhiteSpace(qaOutDir))
            {
                try
                {
                    Directory.CreateDirectory(qaOutDir);
                    await File.WriteAllTextAsync(Path.Combine(qaOutDir, "qa-tour-error.txt"), ex.ToString());
                }
                catch { }
            }
        }
    }

    private void RefreshTopStatusBanners()
    {
        var rt = _viewModel.RuntimeInfo;
        QemuVersionPillText.Text = rt.IsAvailable
            ? $"QEMU {rt.VersionString.Replace("QEMU emulator version ", string.Empty).Trim()}"
            : "QEMU: Not Configured";

        var compactTitleBar = MainRootGrid.ActualWidth > 0 && MainRootGrid.ActualWidth < 720;
        var whpx = _viewModel.WhpxReport;
        if (whpx is not null)
        {
            var cleanTitle = whpx.UserFriendlyTitle
                .Replace("✓ ", string.Empty, StringComparison.Ordinal)
                .Replace("✓", string.Empty, StringComparison.Ordinal)
                .Trim();

            if (_viewModel.IsWhpxWorking)
            {
                WhpxStatusPill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x23, 0x86, 0x36));
                WhpxStatusPill.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2E, 0xA0, 0x43));
                WhpxStatusPillIcon.Glyph = "\uE945";
                WhpxStatusPillText.Text = compactTitleBar ? "WHPX Active" : cleanTitle;
            }
            else if (whpx.CanOfferElevatedEnable)
            {
                WhpxStatusPill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9E, 0x6A, 0x03));
                WhpxStatusPill.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD2, 0x99, 0x22));
                WhpxStatusPillIcon.Glyph = "\uE7BA";
                WhpxStatusPillText.Text = compactTitleBar ? "WHPX Disabled" : cleanTitle;
            }
            else
            {
                WhpxStatusPill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x1F, 0x6F, 0xEB));
                WhpxStatusPill.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x38, 0x8B, 0xFD));
                WhpxStatusPillIcon.Glyph = "\uE964";
                WhpxStatusPillText.Text = compactTitleBar ? "TCG Mode" : cleanTitle;
            }

            BannerHeadlineText.Text = "Virtual Machines";
            var whpxShort = _viewModel.IsWhpxWorking ? "WHPX hardware acceleration enabled" : "TCG emulation active";
            BannerDetailText.Text = rt.TargetBinaries.Count > 0
                ? $"{whpxShort} · {rt.TargetBinaries.Count} QEMU targets discovered ({string.Join(", ", rt.TargetBinaries.Keys)})"
                : whpx.Explanation;
            EnableWhpxBannerBtn.Visibility = whpx.CanOfferElevatedEnable ? Visibility.Visible : Visibility.Collapsed;
        }

        GlobalCountText.Text = $"{_viewModel.AllVms.Count} Virtual Machines ({_viewModel.ProcessManager.ActiveSessions.Count} running)";
    }

    private void SwitchActiveView(UIElement activePanel)
    {
        LibraryViewPanel.Visibility = activePanel == LibraryViewPanel ? Visibility.Visible : Visibility.Collapsed;
        ConsoleViewPanel.Visibility = activePanel == ConsoleViewPanel ? Visibility.Visible : Visibility.Collapsed;
        WizardViewPanel.Visibility = activePanel == WizardViewPanel ? Visibility.Visible : Visibility.Collapsed;
        HardwareViewPanel.Visibility = activePanel == HardwareViewPanel ? Visibility.Visible : Visibility.Collapsed;
        SnapshotsViewPanel.Visibility = activePanel == SnapshotsViewPanel ? Visibility.Visible : Visibility.Collapsed;
        DownloadsViewPanel.Visibility = activePanel == DownloadsViewPanel ? Visibility.Visible : Visibility.Collapsed;
        SettingsViewPanel.Visibility = activePanel == SettingsViewPanel ? Visibility.Visible : Visibility.Collapsed;

        SetSidebarNavSelected(NavHomeHighlight, NavHomeIndicator, NavHomeLabel, activePanel == LibraryViewPanel);
        SetSidebarNavSelected(NavConsoleHighlight, NavConsoleIndicator, NavConsoleLabel, activePanel == ConsoleViewPanel);
        SetSidebarNavSelected(null, NavWizardIndicator, NavWizardLabel, activePanel == WizardViewPanel);
        SetSidebarNavSelected(NavHardwareHighlight, NavHardwareIndicator, NavHardwareLabel, activePanel == HardwareViewPanel);
        SetSidebarNavSelected(NavSnapshotsHighlight, NavSnapshotsIndicator, NavSnapshotsLabel, activePanel == SnapshotsViewPanel);
        SetSidebarNavSelected(NavDownloadsHighlight, NavDownloadsIndicator, NavDownloadsLabel, activePanel == DownloadsViewPanel);
        SetSidebarNavSelected(NavSettingsHighlight, NavSettingsIndicator, NavSettingsLabel, activePanel == SettingsViewPanel);
    }

    private static void SetSidebarNavSelected(Border? highlight, Border indicator, TextBlock label, bool isSelected)
    {
        indicator.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        if (highlight is not null)
        {
            highlight.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            label.FontWeight = isSelected
                ? Microsoft.UI.Text.FontWeights.SemiBold
                : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    private void OnNavHomeClick(object sender, RoutedEventArgs e)
    {
        SwitchActiveView(LibraryViewPanel);
        RefreshTopStatusBanners();
    }

    private void OnNavConsoleClick(object sender, RoutedEventArgs e)
    {
        SwitchActiveView(ConsoleViewPanel);
        if (_viewModel.SelectedVm is not null)
        {
            ConsoleVmSelector.SelectedItem = _viewModel.SelectedVm;
            UpdateConsoleToolbarForSelectedVm(_viewModel.SelectedVm);
        }
    }

    private void OnNavWizardClick(object sender, RoutedEventArgs e)
    {
        SwitchActiveView(WizardViewPanel);
    }

    private void OnNavHardwareClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not null)
        {
            LoadVmIntoHardwareEditor(_viewModel.SelectedVm);
        }
        SwitchActiveView(HardwareViewPanel);
    }

    private async void OnNavSnapshotsClick(object sender, RoutedEventArgs e)
    {
        SwitchActiveView(SnapshotsViewPanel);
        if (_viewModel.SelectedVm is not null)
        {
            await RefreshSnapshotsAndCloneViewAsync(_viewModel.SelectedVm);
        }
    }

    private void OnNavDownloadsClick(object sender, RoutedEventArgs e)
    {
        PopulateOsDownloadsView();
        SwitchActiveView(DownloadsViewPanel);
    }

    private void OnNavSettingsClick(object sender, RoutedEventArgs e)
    {
        PopulateSettingsAndDiagnosticsView();
        SwitchActiveView(SettingsViewPanel);
    }

    private bool? _lastCompactTitleBar;

    private void OnMainRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        // Adaptive responsive layout for Wide (1420px), Medium, and Snapped Narrow (520px) Windows 11 Snap Layouts (§62, §63)
        var compactTitleBar = width < 720;
        CustomTitleBar.Padding = compactTitleBar ? new Thickness(12, 0, 138, 0) : new Thickness(14, 0, 148, 0);
        TitleBarSubtitle.Visibility = width >= 760 ? Visibility.Visible : Visibility.Collapsed;
        QemuVersionPillBorder.Visibility = width >= 760 ? Visibility.Visible : Visibility.Collapsed;
        if (_lastCompactTitleBar != compactTitleBar)
        {
            _lastCompactTitleBar = compactTitleBar;
            RefreshTopStatusBanners();
        }

        // Left navigation rail collapses cleanly to 64px compact icon rail below 860px
        var compactRail = width < 860;
        SidebarColumn.Width = new GridLength(compactRail ? 64 : 228);
        SidebarBorder.Padding = compactRail ? new Thickness(8, 12, 8, 12) : new Thickness(10, 12, 10, 12);
        ApplySidebarButtonLayout(NavWizardBtn, NavWizardLabel, compactRail, isPrimaryCta: true);
        ApplySidebarButtonLayout(NavHomeBtn, NavHomeLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(NavConsoleBtn, NavConsoleLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(NavHardwareBtn, NavHardwareLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(NavSnapshotsBtn, NavSnapshotsLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(NavDownloadsBtn, NavDownloadsLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(QuickShowcaseBtn, QuickShowcaseLabel, compactRail, isPrimaryCta: false);
        ApplySidebarButtonLayout(NavSettingsBtn, NavSettingsLabel, compactRail, isPrimaryCta: false);

        WorkspaceGrid.Padding = compactTitleBar ? new Thickness(10) : new Thickness(20, 14, 20, 14);

        // Home Library header & search bar wrap cleanly without clipping
        var stackHeaderActions = width < 960;
        Grid.SetRow(LibraryHeaderActions, stackHeaderActions ? 1 : 0);
        Grid.SetColumn(LibraryHeaderActions, stackHeaderActions ? 0 : 1);
        Grid.SetColumnSpan(LibraryHeaderActions, stackHeaderActions ? 2 : 1);
        LibraryHeaderActions.HorizontalAlignment = stackHeaderActions ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;

        var stackSearchAndButtons = width < 720;
        Grid.SetRow(SearchBoxHost, 0);
        Grid.SetColumn(SearchBoxHost, 0);
        Grid.SetColumnSpan(SearchBoxHost, stackSearchAndButtons ? 2 : 1);
        SearchBox.Width = stackSearchAndButtons ? double.NaN : 220;
        SearchBox.HorizontalAlignment = stackSearchAndButtons ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Grid.SetRow(LibraryHeaderButtons, stackSearchAndButtons ? 1 : 0);
        Grid.SetColumn(LibraryHeaderButtons, stackSearchAndButtons ? 0 : 1);
        Grid.SetColumnSpan(LibraryHeaderButtons, stackSearchAndButtons ? 2 : 1);

        // Console toolbar + 320px developer drawer
        var stackConsoleBar = width < 920;
        Grid.SetRow(ConsolePrimaryRightBar, stackConsoleBar ? 1 : 0);
        Grid.SetColumn(ConsolePrimaryRightBar, stackConsoleBar ? 0 : 1);
        Grid.SetColumnSpan(ConsolePrimaryRightBar, stackConsoleBar ? 2 : 1);
        ConsolePrimaryRightBar.HorizontalAlignment = stackConsoleBar ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ConsoleVmSelector.Width = compactTitleBar ? 150 : 210;
        if (_viewModel.SelectedVm is { } selectedCard)
        {
            UpdateConsoleToolbarForSelectedVm(selectedCard);
        }

        ApplyDevDrawerLayout(ToggleDevDrawerBtn.IsChecked == true, width);

        // Wizard, Hardware, Snapshots, Downloads & Settings responsive form grids
        var stackTwoCol = width < 760;
        var stackThreeCol = width < 820;

        Grid.SetRow(WizardPresetField, 0);
        Grid.SetColumn(WizardPresetField, 0);
        Grid.SetColumnSpan(WizardPresetField, stackTwoCol ? 2 : 1);
        Grid.SetRow(WizardVmNameField, stackTwoCol ? 1 : 0);
        Grid.SetColumn(WizardVmNameField, stackTwoCol ? 0 : 1);
        Grid.SetColumnSpan(WizardVmNameField, stackTwoCol ? 2 : 1);

        SetThreeColResponsive(WizardRamField, WizardCpuField, WizardDiskField, stackThreeCol);
        SetThreeColResponsive(WizardUsernameBox, WizardHostnameBox, WizardPasswordBox, stackThreeCol);

        Grid.SetRow(HwSaveChangesBtn, stackTwoCol ? 1 : 0);
        Grid.SetColumn(HwSaveChangesBtn, stackTwoCol ? 0 : 1);
        HwSaveChangesBtn.HorizontalAlignment = stackTwoCol ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SetThreeColResponsive(HwCol0Stack, HwCol1Stack, HwCol2Stack, stackThreeCol);

        var singleColFlags = width < 700;
        FrameworkElement[] flagChecks =
        [
            HwSecureBootCheck, HwTpm2Check, HwGuestAgentCheck,
            HwSerialConsoleCheck, HwGdbStubCheck, HwPauseAtStartCheck
        ];
        for (var i = 0; i < flagChecks.Length; i++)
        {
            Grid.SetRow(flagChecks[i], singleColFlags ? i : i / 2);
            Grid.SetColumn(flagChecks[i], singleColFlags ? 0 : i % 2);
            Grid.SetColumnSpan(flagChecks[i], singleColFlags ? 2 : 1);
        }

        if (stackThreeCol)
        {
            Grid.SetRow(PfRuleNameBox, 0);
            Grid.SetColumn(PfRuleNameBox, 0);
            Grid.SetColumnSpan(PfRuleNameBox, 5);
            Grid.SetRow(PfProtocolCombo, 1);
            Grid.SetColumn(PfProtocolCombo, 0);
            PfProtocolCombo.Width = 84;
            PfProtocolCombo.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(PfHostPortBox, 1);
            Grid.SetColumn(PfHostPortBox, 1);
            PfHostPortBox.Width = 88;
            Grid.SetRow(PfGuestPortBox, 1);
            Grid.SetColumn(PfGuestPortBox, 2);
            PfGuestPortBox.Width = 88;
            Grid.SetRow(PfAddBtn, 1);
            Grid.SetColumn(PfAddBtn, 3);
            Grid.SetColumnSpan(PfAddBtn, 2);
            PfAddBtn.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            Grid.SetRow(PfRuleNameBox, 0);
            Grid.SetColumn(PfRuleNameBox, 0);
            Grid.SetColumnSpan(PfRuleNameBox, 1);
            Grid.SetRow(PfProtocolCombo, 0);
            Grid.SetColumn(PfProtocolCombo, 1);
            PfProtocolCombo.Width = 92;
            PfProtocolCombo.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetRow(PfHostPortBox, 0);
            Grid.SetColumn(PfHostPortBox, 2);
            PfHostPortBox.Width = 105;
            Grid.SetRow(PfGuestPortBox, 0);
            Grid.SetColumn(PfGuestPortBox, 3);
            PfGuestPortBox.Width = 105;
            Grid.SetRow(PfAddBtn, 0);
            Grid.SetColumn(PfAddBtn, 4);
            Grid.SetColumnSpan(PfAddBtn, 1);
            PfAddBtn.HorizontalAlignment = HorizontalAlignment.Left;
        }

        SetThreeColResponsive(NewSnapshotNameBox, NewSnapshotDescBox, TakeSnapshotBtn, stackThreeCol);
        TakeSnapshotBtn.HorizontalAlignment = stackThreeCol ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;

        SetThreeColResponsive(CloneVmNameBox, CloneTypeCombo, ExecuteCloneBtn, stackThreeCol);
        ExecuteCloneBtn.HorizontalAlignment = stackThreeCol ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;

        if (compactTitleBar)
        {
            Grid.SetRow(DownloadsProvisionBtn, 0);
            Grid.SetColumn(DownloadsProvisionBtn, 0);
            Grid.SetColumnSpan(DownloadsProvisionBtn, 3);
            Grid.SetRow(DownloadsBootAllBtn, 1);
            Grid.SetColumn(DownloadsBootAllBtn, 0);
            Grid.SetColumnSpan(DownloadsBootAllBtn, 3);
        }
        else
        {
            Grid.SetRow(DownloadsProvisionBtn, 0);
            Grid.SetColumn(DownloadsProvisionBtn, 0);
            Grid.SetColumnSpan(DownloadsProvisionBtn, 1);
            Grid.SetRow(DownloadsBootAllBtn, 0);
            Grid.SetColumn(DownloadsBootAllBtn, 1);
            Grid.SetColumnSpan(DownloadsBootAllBtn, 1);
        }

        var stackSettingsCards = width < 980;
        Grid.SetRow(SettingsAppearanceCard, 0);
        Grid.SetColumn(SettingsAppearanceCard, 0);
        Grid.SetColumnSpan(SettingsAppearanceCard, stackSettingsCards ? 2 : 1);
        Grid.SetRow(SettingsRuntimeCard, stackSettingsCards ? 1 : 0);
        Grid.SetColumn(SettingsRuntimeCard, stackSettingsCards ? 0 : 1);
        Grid.SetColumnSpan(SettingsRuntimeCard, stackSettingsCards ? 2 : 1);

        if (width < 660)
        {
            Grid.SetRow(SettingsReprobeBtn, 0);
            Grid.SetColumn(SettingsReprobeBtn, 0);
            Grid.SetColumnSpan(SettingsReprobeBtn, 3);
            Grid.SetRow(InstallManagedQemuBtn, 1);
            Grid.SetColumn(InstallManagedQemuBtn, 0);
            Grid.SetColumnSpan(InstallManagedQemuBtn, 3);
            Grid.SetRow(SettingsEnableWhpxBtn, 2);
            Grid.SetColumn(SettingsEnableWhpxBtn, 0);
            Grid.SetColumnSpan(SettingsEnableWhpxBtn, 3);
        }
        else if (width < 980 || width >= 1520)
        {
            Grid.SetRow(SettingsReprobeBtn, 0);
            Grid.SetColumn(SettingsReprobeBtn, 0);
            Grid.SetColumnSpan(SettingsReprobeBtn, 1);
            Grid.SetRow(InstallManagedQemuBtn, 0);
            Grid.SetColumn(InstallManagedQemuBtn, 1);
            Grid.SetColumnSpan(InstallManagedQemuBtn, 1);
            Grid.SetRow(SettingsEnableWhpxBtn, 0);
            Grid.SetColumn(SettingsEnableWhpxBtn, 2);
            Grid.SetColumnSpan(SettingsEnableWhpxBtn, 1);
        }
        else
        {
            Grid.SetRow(SettingsReprobeBtn, 0);
            Grid.SetColumn(SettingsReprobeBtn, 0);
            Grid.SetColumnSpan(SettingsReprobeBtn, 1);
            Grid.SetRow(InstallManagedQemuBtn, 0);
            Grid.SetColumn(InstallManagedQemuBtn, 1);
            Grid.SetColumnSpan(InstallManagedQemuBtn, 1);
            Grid.SetRow(SettingsEnableWhpxBtn, 1);
            Grid.SetColumn(SettingsEnableWhpxBtn, 0);
            Grid.SetColumnSpan(SettingsEnableWhpxBtn, 2);
        }
    }

    private static void ApplySidebarButtonLayout(Button btn, TextBlock label, bool compactRail, bool isPrimaryCta)
    {
        label.Visibility = compactRail ? Visibility.Collapsed : Visibility.Visible;
        btn.HorizontalContentAlignment = compactRail ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        btn.Padding = compactRail
            ? new Thickness(0, 10, 0, 10)
            : (isPrimaryCta ? new Thickness(14, 10, 14, 10) : new Thickness(14, 9, 14, 9));
    }

    private static void SetThreeColResponsive(FrameworkElement c0, FrameworkElement c1, FrameworkElement c2, bool stack)
    {
        Grid.SetRow(c0, 0);
        Grid.SetColumn(c0, 0);
        Grid.SetColumnSpan(c0, stack ? 3 : 1);

        Grid.SetRow(c1, stack ? 1 : 0);
        Grid.SetColumn(c1, stack ? 0 : 1);
        Grid.SetColumnSpan(c1, stack ? 3 : 1);

        Grid.SetRow(c2, stack ? 2 : 0);
        Grid.SetColumn(c2, stack ? 0 : 2);
        Grid.SetColumnSpan(c2, stack ? 3 : 1);
    }

    private void OnMainRootDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Drop ISO or .qvm to create/import VM";
    }

    private async void OnMainRootDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault();
        if (file is null)
        {
            return;
        }

        if (file.Path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            WizardIsoPathBox.Text = file.Path;
            SwitchActiveView(WizardViewPanel);
        }
        else if (file.Path.EndsWith(".qvm", StringComparison.OrdinalIgnoreCase))
        {
            await ImportPortablePackageWithApprovalAsync(file.Path);
        }
    }

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        _viewModel.SearchQuery = SearchBox.Text;
        _viewModel.ApplyFilter();
    }

    private void OnVmGridSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VmGridView.SelectedItem is VmCardItem card)
        {
            _viewModel.SelectedVm = card;
        }
    }

    private async void OnProvisionShowcaseClick(object sender, RoutedEventArgs e)
    {
        GlobalStatusText.Text = "Provisioning synthetic demo VMs (not real OS installs) across all architectures...";
        var created = await _viewModel.ProvisionMultiArchShowcaseVmsAsync();
        RefreshTopStatusBanners();
        GlobalStatusText.Text = $"Ready - {created.Count} synthetic demo VMs (not real OS installs) available in library.";
    }

    private async void OnCardPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            return;
        }

        _viewModel.SelectedVm = card;
        if (card.IsRunningOrPaused)
        {
            SwitchActiveView(ConsoleViewPanel);
            if (!ReferenceEquals(ConsoleVmSelector.SelectedItem, card))
            {
                ConsoleVmSelector.SelectedItem = card;
            }
            else
            {
                await AttachEmbeddedConsoleToCardAsync(card);
            }
        }
        else
        {
            await StartVmAndOpenConsoleAsync(card);
        }
    }

    private async Task StartVmAndOpenConsoleAsync(VmCardItem card)
    {
        try
        {
            _viewModel.SelectedVm = card;
            GlobalStatusText.Text = $"Starting '{card.Name}' ({card.ArchitectureBadge})...";
            _suppressConsoleSelectorAttach = true;
            try
            {
                ConsoleVmSelector.SelectedItem = card;
            }
            finally
            {
                _suppressConsoleSelectorAttach = false;
            }
            SwitchActiveView(ConsoleViewPanel);
            EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
            EmbeddedOverlayTitle.Text = $"Booting {card.Name}...";
            EmbeddedOverlaySubtitle.Text = $"Starting QEMU ({card.ArchitectureBadge}) and connecting QMP + localhost VNC...";

            var session = await _viewModel.StartVmAsync(card);
            _viewModel.SelectedVm = card;
            if (!ReferenceEquals(ConsoleVmSelector.SelectedItem, card))
            {
                _suppressConsoleSelectorAttach = true;
                try
                {
                    ConsoleVmSelector.SelectedItem = card;
                }
                finally
                {
                    _suppressConsoleSelectorAttach = false;
                }
            }
            await AttachEmbeddedConsoleToSessionAsync(card, session);
            RefreshTopStatusBanners();
            GlobalStatusText.Text = $"'{card.Name}' is running ({session.ActiveAccelerator.ToUpperInvariant()}).";
        }
        catch (Exception ex)
        {
            var remediation = ErrorTranslator.Translate(ex.Message);
            EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
            EmbeddedOverlayTitle.Text = remediation.Title;
            EmbeddedOverlaySubtitle.Text = $"{remediation.UserFriendlyExplanation}\n\nDetails: {remediation.TechnicalDetails}";
            GlobalStatusText.Text = $"{remediation.Title} — {remediation.UserFriendlyExplanation}";
        }
    }

    private async Task DetachEmbeddedVncClientAsync(RfbVncClient? client)
    {
        if (client is null)
        {
            return;
        }

        client.FrameUpdated -= OnEmbeddedVncFrameUpdated;
        client.Disconnected -= OnEmbeddedVncDisconnected;
        client.ServerClipboardReceived -= OnEmbeddedServerClipboardReceived;
        if (ReferenceEquals(_embeddedVncClient, client))
        {
            _embeddedVncClient = null;
        }

        await client.DisposeAsync();
    }

    private void OnActiveSessionStateChanged(object? sender, VmStateTransitionEvent e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateSerialConsoleConnectionText();
            // Gating must follow the live state: a guest that powers itself
            // off must not leave Pause/Reset enabled.
            if (ConsoleVmSelector.SelectedItem is VmCardItem selectedCard)
            {
                UpdateConsoleToolbarForSelectedVm(selectedCard);
            }
        });
    }

    // Issue #39: only claim "Connected" when the session reports a live
    // serial connection; otherwise say so honestly.
    private void UpdateSerialConsoleConnectionText()
    {
        var session = _activeConsoleSession;
        if (session is null)
        {
            // Do not leave the previous VM's output visible.
            if (SerialConsoleOutputText.Text.Length > 0)
            {
                SerialConsoleOutputText.Text = string.Empty;
            }

            return;
        }

        // Connection state is rendered independently of history: a disconnect
        // after output must not look connected just because history exists.
        var history = session.GetSerialConsoleHistory();
        var stateLine = session.IsSerialConnected
            ? $"[Connected to serial console for {session.Vm.Identity.Name}]\n"
            : $"[Serial console not connected for {session.Vm.Identity.Name}; input cannot be sent until it connects]\n";
        var desired = history.Length > 0 ? stateLine + history : stateLine;
        if (!string.Equals(SerialConsoleOutputText.Text, desired, StringComparison.Ordinal))
        {
            SerialConsoleOutputText.Text = desired;
        }
    }

    private async Task AttachEmbeddedConsoleToCardAsync(VmCardItem card)
    {
        UpdateConsoleToolbarForSelectedVm(card);
        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is not null && session.StateMachine.IsActiveProcessState)
        {
            await AttachEmbeddedConsoleToSessionAsync(card, session);
        }
        else
        {
            _attachCts?.Cancel();
            await DetachEmbeddedVncClientAsync(_embeddedVncClient);
            _embeddedVncDisconnected = false;
            Interlocked.Exchange(ref _embeddedVncReconnectAttempts, 0);
            if (_activeConsoleSession is not null)
            {
                _activeConsoleSession.SerialOutputReceived -= OnSessionSerialOutputReceived;
                _activeConsoleSession.StateMachine.StateChanged -= OnActiveSessionStateChanged;
                _activeConsoleSession = null;
            }
            _embeddedPointerMask = 0;
            _embeddedGuestPointerMask = 0;
            _inputReleasedByHostKey = false;
            EmbeddedFramebufferImage.Source = null;
            _embeddedBitmap = null;
            _embeddedPresentBuffer = null;
            EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
            EmbeddedOverlayTitle.Text = $"{card.Name} is Stopped";
            EmbeddedOverlaySubtitle.Text = $"Architecture: {card.ArchitectureBadge} · {card.ResourceSummary}\nPress 'Start VM' above to boot this virtual machine.";
            UpdateConsoleCaptureVisualState(hasFocus: false);
        }
    }

    private async Task AttachEmbeddedConsoleToSessionAsync(VmCardItem card, ManagedVmSession session)
    {
        _attachCts?.Cancel();
        _attachCts?.Dispose();
        var cts = new CancellationTokenSource();
        _attachCts = cts;
        var ct = cts.Token;

        if (_activeConsoleSession is not null)
        {
            _activeConsoleSession.SerialOutputReceived -= OnSessionSerialOutputReceived;
            _activeConsoleSession.StateMachine.StateChanged -= OnActiveSessionStateChanged;
        }

        _activeConsoleSession = session;
        Interlocked.Exchange(ref _embeddedVncReconnectAttempts, 0);
        _embeddedVncDisconnected = false;
        _lastSentEmbeddedClipboardText = null;
        UpdateConsoleToolbarForSelectedVm(card);
        UpdateSerialConsoleConnectionText();

        session.SerialOutputReceived -= OnSessionSerialOutputReceived;
        session.SerialOutputReceived += OnSessionSerialOutputReceived;
        session.StateMachine.StateChanged -= OnActiveSessionStateChanged;
        session.StateMachine.StateChanged += OnActiveSessionStateChanged;

        await DetachEmbeddedVncClientAsync(_embeddedVncClient);

        if (session.LaunchSpec.Endpoints.VncPort is > 0)
        {
            var vnc = new RfbVncClient();
            try
            {
                vnc.FrameUpdated += OnEmbeddedVncFrameUpdated;
                vnc.Disconnected += OnEmbeddedVncDisconnected;
                vnc.ServerClipboardReceived += OnEmbeddedServerClipboardReceived;
                await vnc.ConnectLocalhostAsync(
                    session.LaunchSpec.Endpoints.VncPort.Value,
                    cancellationToken: ct,
                    password: session.VncPassword);
                if (ct.IsCancellationRequested)
                {
                    await DetachEmbeddedVncClientAsync(vnc);
                    return;
                }

                _embeddedVncClient = vnc;
                _embeddedVncDisconnected = false;
                EmbeddedDisplayOverlay.Visibility = Visibility.Collapsed;
                _inputReleasedByHostKey = false;
                var focused = EmbeddedViewportFocusSink.Focus(FocusState.Programmatic);
                if (!focused)
                {
                    DispatcherQueue.TryEnqueue(() => EmbeddedViewportFocusSink.Focus(FocusState.Programmatic));
                }
                UpdateConsoleCaptureVisualState(hasFocus: focused || EmbeddedViewportFocusSink.FocusState != FocusState.Unfocused);
            }
            catch (OperationCanceledException)
            {
                await DetachEmbeddedVncClientAsync(vnc);
            }
            catch (Exception ex)
            {
                await DetachEmbeddedVncClientAsync(vnc);
                EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
                EmbeddedOverlayTitle.Text = "Display Connection Error";
                EmbeddedOverlaySubtitle.Text = $"Could not connect to localhost VNC on port {session.LaunchSpec.Endpoints.VncPort.Value}: {ex.Message}";
                UpdateConsoleCaptureVisualState(hasFocus: false);
            }
        }
    }

    private void OnSessionSerialOutputReceived(object? sender, string chunk)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_activeConsoleSession is not null)
            {
                SerialConsoleOutputText.Text = _activeConsoleSession.GetSerialConsoleHistory();
            }
        });
    }

    // Issue #30: keep-latest coalescing for the embedded present path.
    private void OnEmbeddedVncFrameUpdated(object? sender, FramebufferUpdateEventArgs e)
    {
        Interlocked.Exchange(ref _embeddedVncReconnectAttempts, 0);

        // A replaced frame's dirty rectangles never reach the presenter, so the
        // frame that replaces it must carry a full-copy requirement of its own.
        var candidate = new PendingEmbeddedFrame(e, RequiresFullCopy: false);
        while (true)
        {
            var previous = Interlocked.CompareExchange(ref _pendingEmbeddedFrame, candidate, null);
            if (previous is null)
            {
                break;
            }

            candidate = new PendingEmbeddedFrame(e, RequiresFullCopy: true);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _pendingEmbeddedFrame, candidate, previous), previous))
            {
                break;
            }
        }

        if (Interlocked.Exchange(ref _embeddedPresentQueued, 1) == 1)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(PresentLatestEmbeddedFrame);
    }

    private void PresentLatestEmbeddedFrame()
    {
        while (true)
        {
            var latest = Interlocked.Exchange(ref _pendingEmbeddedFrame, null);
            Interlocked.Exchange(ref _embeddedPresentQueued, 0);
            if (latest is null)
            {
                return;
            }

            try
            {
                PresentEmbeddedFrame(latest.Frame, latest.RequiresFullCopy);
            }
            catch
            {
            }

            if (Volatile.Read(ref _pendingEmbeddedFrame) is null)
            {
                return;
            }

            if (Interlocked.Exchange(ref _embeddedPresentQueued, 1) == 1)
            {
                DispatcherQueue.TryEnqueue(PresentLatestEmbeddedFrame);
                return;
            }
        }
    }

    private void PresentEmbeddedFrame(FramebufferUpdateEventArgs e, bool forceFullCopy)
    {
        if (e.Width <= 0 || e.Height <= 0)
        {
            return;
        }

        if (_embeddedBitmap is null || _embeddedBitmap.PixelWidth != e.Width || _embeddedBitmap.PixelHeight != e.Height)
        {
            _embeddedBitmap = new WriteableBitmap(e.Width, e.Height);
            EmbeddedFramebufferImage.Source = _embeddedBitmap;
            _embeddedPresentBuffer = null;
        }

        var requiredBytes = (long)e.Width * e.Height * 4;
        if (requiredBytes > int.MaxValue || e.BgraPixels.Length < requiredBytes)
        {
            return;
        }

        if (_embeddedPresentBuffer is null || _embeddedPresentBuffer.Length < requiredBytes || forceFullCopy)
        {
            _embeddedPresentBuffer = new byte[requiredBytes];
            e.BgraPixels.CopyTo(_embeddedPresentBuffer, 0);
        }
        else if (e.DirtyRects.Count == 0 ||
                 (e.DirtyRects.Count == 1 && e.DirtyRects[0].X == 0 && e.DirtyRects[0].Y == 0 &&
                  e.DirtyRects[0].Width == e.Width && e.DirtyRects[0].Height == e.Height))
        {
            e.BgraPixels.CopyTo(_embeddedPresentBuffer, 0);
        }
        else
        {
            FastFramebufferPresenter.BlitDirtyRegions(e.BgraPixels, _embeddedPresentBuffer, e.Width, e.Height, e.DirtyRects);
        }

        using var stream = _embeddedBitmap.PixelBuffer.AsStream();
        stream.Position = 0;
        stream.Write(_embeddedPresentBuffer, 0, (int)requiredBytes);
        _embeddedBitmap.Invalidate();
        _embeddedVncDisconnected = false;
        EmbeddedDisplayOverlay.Visibility = Visibility.Collapsed;
    }

    // Issue #19: react immediately to an embedded VNC disconnect instead of
    // waiting for a focus/pointer event to refresh the footer.
    private void OnEmbeddedVncDisconnected(object? sender, Exception? fault)
    {
        if (sender is not RfbVncClient client || !ReferenceEquals(client, _embeddedVncClient))
        {
            return;
        }

        _embeddedPointerMask = 0;
        _embeddedGuestPointerMask = 0;
        _altGrHeld = false;
        var session = _activeConsoleSession;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(client, _embeddedVncClient))
            {
                return;
            }

            _embeddedVncDisconnected = true;
            var detail = fault is not null ? fault.Message : "connection closed";
            ConsoleFooterLeftText.Text = $"VNC Disconnected: {detail}";
            GlobalStatusText.Text = $"Embedded display disconnected: {detail}";
            if (EmbeddedFramebufferImage.Source is not null)
            {
                EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
                EmbeddedOverlayTitle.Text = "Display Disconnected";
                EmbeddedOverlaySubtitle.Text = $"The guest display connection was lost: {detail}\nReconnecting automatically...";
            }
        });
        _ = ScheduleEmbeddedVncReconnectAsync(client, session);
    }

    // Max 3 retries with 1s/2s/4s backoff; counter resets on FrameUpdated.
    private async Task ScheduleEmbeddedVncReconnectAsync(RfbVncClient disconnectedClient, ManagedVmSession? session)
    {
        if (session is null || Interlocked.Exchange(ref _embeddedVncReconnectInProgress, 1) == 1)
        {
            return;
        }

        try
        {
            // Detach the original client exactly once: doing it inside the retry
            // loop disposes it again on the second attempt (its token source is
            // already disposed), aborting the remaining attempts.
            await DetachEmbeddedVncClientAsync(disconnectedClient);

            while (true)
            {
                var attempt = Interlocked.Increment(ref _embeddedVncReconnectAttempts);
                if (attempt > 3)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        GlobalStatusText.Text = "Embedded display reconnect failed after 3 attempts. Restart the VM or reopen the console.";
                        ConsoleFooterLeftText.Text = "VNC Disconnected: reconnect attempts exhausted";
                    });
                    return;
                }

                var delayMs = 1000 << (attempt - 1);
                var ct = _attachCts?.Token ?? CancellationToken.None;
                try
                {
                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested ||
                    !ReferenceEquals(_activeConsoleSession, session) ||
                    !session.StateMachine.IsActiveProcessState ||
                    session.LaunchSpec.Endpoints.VncPort is not > 0)
                {
                    return;
                }

                var replacement = new RfbVncClient();
                try
                {
                    replacement.FrameUpdated += OnEmbeddedVncFrameUpdated;
                    replacement.Disconnected += OnEmbeddedVncDisconnected;
                    replacement.ServerClipboardReceived += OnEmbeddedServerClipboardReceived;
                    await replacement.ConnectLocalhostAsync(
                        session.LaunchSpec.Endpoints.VncPort.Value,
                        cancellationToken: ct,
                        password: session.VncPassword);
                    if (ct.IsCancellationRequested)
                    {
                        await DetachEmbeddedVncClientAsync(replacement);
                        return;
                    }

                    _embeddedVncClient = replacement;
                    _embeddedVncDisconnected = false;
                    // A successful reconnect resets the budget even before the
                    // first frame arrives (a static guest may send none).
                    Interlocked.Exchange(ref _embeddedVncReconnectAttempts, 0);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        GlobalStatusText.Text = "Embedded display reconnected.";
                        UpdateConsoleCaptureVisualState(hasFocus: EmbeddedViewportFocusSink.FocusState != FocusState.Unfocused);
                    });
                    return;
                }
                catch (Exception ex)
                {
                    await DetachEmbeddedVncClientAsync(replacement);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        ConsoleFooterLeftText.Text = $"VNC Disconnected: {ex.Message}";
                        GlobalStatusText.Text = $"Embedded display reconnect attempt {attempt} failed: {ex.Message}";
                    });
                    // Loop for the next backoff attempt (bounded above).
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _embeddedVncReconnectInProgress, 0);
        }
    }

    private void OnEmbeddedServerClipboardReceived(object? sender, string text)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_activeConsoleSession is null ||
                !_activeConsoleSession.Vm.Integration.EnableClipboardSharing ||
                !ReferenceEquals(sender, _embeddedVncClient))
            {
                return;
            }

            _lastSentEmbeddedClipboardText = text;
            CopyTextToClipboard(text);
        });
    }

    private async Task TrySyncEmbeddedHostClipboardAsync()
    {
        var client = _embeddedVncClient;
        var session = _activeConsoleSession;
        if (client is null || session is null || !client.IsConnected ||
            !session.Vm.Integration.EnableClipboardSharing)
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
            if (string.IsNullOrEmpty(text) ||
                string.Equals(text, _lastSentEmbeddedClipboardText, StringComparison.Ordinal))
            {
                return;
            }

            // Only remember text the client confirms it wrote; otherwise the
            // same text would be skipped after a reconnect.
            if (await client.SendClipboardTextAsync(text))
            {
                _lastSentEmbeddedClipboardText = text;
            }
        }
        catch
        {
            // Host clipboard sync is best effort (non-text content is skipped).
        }
    }

    private async Task ReleaseEmbeddedGuestPointerAndKeysAsync()
    {
        var client = _embeddedVncClient;
        if (client is null || !client.IsConnected)
        {
            return;
        }

        try
        {
            await client.SendPointerEventAsync(_lastEmbeddedGuestX, _lastEmbeddedGuestY, 0);
            _embeddedGuestPointerMask = 0;
            await client.ReleaseAllPressedKeysAsync();
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Could not release guest input: {ex.Message}";
        }
    }

    private void UpdateConsoleToolbarForSelectedVm(VmCardItem card)
    {
        var isWhpxActive = card.IsWhpxEffective;

        var compactBadge = MainRootGrid.ActualWidth > 0 && MainRootGrid.ActualWidth < 680;
        if (isWhpxActive)
        {
            ConsoleAccelBadgeBorder.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x23, 0x86, 0x36));
            ConsoleAccelBadgeBorder.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2E, 0xA0, 0x43));
            ConsoleAccelIcon.Glyph = "\uE945";
            ConsoleAccelBadge.Text = compactBadge ? "WHPX" : "WHPX ACCELERATED";
        }
        else
        {
            ConsoleAccelBadgeBorder.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x1F, 0x6F, 0xEB));
            ConsoleAccelBadgeBorder.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x38, 0x8B, 0xFD));
            ConsoleAccelIcon.Glyph = "\uE964";
            ConsoleAccelBadge.Text = compactBadge ? "TCG" : "TCG EMULATION";
        }

        ConsoleStateText.Text = card.StatusBadgeText;
        ConsoleStartStopIcon.Glyph = card.IsRunningOrPaused ? "\uE7E8" : "\uE768";
        ConsoleStartStopText.Text = card.IsRunningOrPaused ? "Shut Down" : "Start VM";
        ConsolePauseIcon.Glyph = card.State == VmState.Paused ? "\uE768" : "\uE769";
        ConsolePauseText.Text = card.State == VmState.Paused ? "Resume" : "Pause";

        // Issue #40: gate console actions by actual session state so enabled
        // controls never silently do nothing.
        var session = _viewModel.ProcessManager.GetSession(card.Id);
        var hasActiveSession = session is not null && session.StateMachine.IsActiveProcessState;
        var isRunning = session is not null && session.StateMachine.State == VmState.Running;
        var isPaused = session is not null && session.StateMachine.State == VmState.Paused;
        ConsolePauseBtn.IsEnabled = isRunning || isPaused;
        ConsoleResetBtn.IsEnabled = hasActiveSession;
        ConsoleForceOffBtn.IsEnabled = hasActiveSession;
        ConsoleCaptureBtn.IsEnabled = hasActiveSession;
        ConsoleDetachBtn.IsEnabled = hasActiveSession;
        if (ReferenceEquals(session, _activeConsoleSession))
        {
            UpdateSerialConsoleConnectionText();
        }

        var cdrom = card.Vm.Storage.FirstOrDefault(d => d.Media == "cdrom");
        CurrentIsoMenuText.Text = cdrom is not null && !string.IsNullOrWhiteSpace(cdrom.Path)
            ? $"ISO: {Path.GetFileName(cdrom.Path)}"
            : "ISO: (Ejected)";
    }

    private async void OnConsoleVmSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConsoleSelectorAttach)
        {
            return;
        }

        if (ConsoleVmSelector.SelectedItem is VmCardItem card)
        {
            _viewModel.SelectedVm = card;
            await AttachEmbeddedConsoleToCardAsync(card);
        }
    }

    private async void OnConsoleStartStopClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }

        if (card.IsRunningOrPaused)
        {
            var session = _viewModel.ProcessManager.GetSession(card.Id);
            if (session is null)
            {
                GlobalStatusText.Text = $"Cannot shut down '{card.Name}': no active session was found for this virtual machine.";
                return;
            }

            try
            {
                await session.ShutDownGracefullyAsync();
                GlobalStatusText.Text = $"Sent graceful ACPI/QGA shutdown signal to '{card.Name}'.";
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Graceful shutdown of '{card.Name}' did not complete: {ex.Message} Use Force Off if the guest is unresponsive.";
            }

            card.State = session.StateMachine.State;
            UpdateConsoleToolbarForSelectedVm(card);
        }
        else
        {
            await StartVmAndOpenConsoleAsync(card);
        }
    }

    private async void OnConsolePauseClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot pause or resume '{card.Name}': the virtual machine is not running.";
            return;
        }

        if (session.StateMachine.State == VmState.Paused)
        {
            await session.ResumeAsync();
            card.State = VmState.Running;
        }
        else if (session.StateMachine.State == VmState.Running)
        {
            await session.PauseAsync();
            card.State = VmState.Paused;
        }
        else
        {
            GlobalStatusText.Text = $"Cannot pause or resume '{card.Name}' while it is {session.StateMachine.State}.";
            return;
        }
        UpdateConsoleToolbarForSelectedVm(card);
    }

    private async void OnConsoleResetClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot reset '{card.Name}': the virtual machine is not running.";
            return;
        }

        await session.RestartAsync();
        GlobalStatusText.Text = $"Reset '{card.Name}'.";
    }

    private async void OnConsoleForceOffClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot force stop '{card.Name}': the virtual machine is not running.";
            return;
        }

        try
        {
            await session.ForceStopAsync();
        }
        catch (Exception ex)
        {
            // ForceStop refuses to release the session when QEMU survived; do
            // not overwrite that failure with a "Powered Off" success path.
            GlobalStatusText.Text = $"Force stop of '{card.Name}' failed: {ex.Message} (state: {session.StateMachine.State})";
            card.State = session.StateMachine.State;
            UpdateConsoleToolbarForSelectedVm(card);
            RefreshTopStatusBanners();
            return;
        }

        // Only tear down the embedded display when it belongs to the VM that was
        // stopped; the console may be showing a different running VM.
        if (ReferenceEquals(_activeConsoleSession, session))
        {
            await DetachEmbeddedVncClientAsync(_embeddedVncClient);
            _embeddedPointerMask = 0;
            _embeddedGuestPointerMask = 0;
            _altGrHeld = false;
            _inputReleasedByHostKey = false;
            EmbeddedDisplayOverlay.Visibility = Visibility.Visible;
            EmbeddedOverlayTitle.Text = $"{card.Name} Powered Off";
            EmbeddedOverlaySubtitle.Text = "Virtual machine stopped.";
            UpdateConsoleCaptureVisualState(hasFocus: false);
        }

        card.State = session.StateMachine.State;
        if (ReferenceEquals(_viewModel.SelectedVm, card))
        {
            UpdateConsoleToolbarForSelectedVm(card);
        }
        RefreshTopStatusBanners();
        GlobalStatusText.Text = $"Force stopped '{card.Name}'.";
    }

    private async void OnConsoleChangeIsoClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card) return;
        var file = await PickSingleFileAsync([".iso"]);
        if (file is null) return;

        var cdrom = card.Vm.Storage.FirstOrDefault(d => d.Media == "cdrom");
        if (cdrom is null)
        {
            cdrom = new VmStorageDevice { Id = "cdrom0", Media = "cdrom", ReadOnly = true };
            card.Vm.Storage.Add(cdrom);
        }
        cdrom.Path = file.Path;
        cdrom.Name = file.Name;

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is not null && session.Qmp.IsConnected)
        {
            try { await session.Qmp.ChangeMediaAsync(cdrom.Id, file.Path); } catch { }
        }

        if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
        {
            await _viewModel.VmStore.SaveAsync(card.Vm, card.Vm.DirectoryPath);
        }
        UpdateConsoleToolbarForSelectedVm(card);
        GlobalStatusText.Text = $"Mounted ISO '{file.Name}' on '{card.Name}'.";
    }

    private async void OnConsoleEjectIsoClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card) return;
        var cdrom = card.Vm.Storage.FirstOrDefault(d => d.Media == "cdrom");
        if (cdrom is null) return;

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is not null && session.Qmp.IsConnected)
        {
            try { await session.Qmp.EjectMediaAsync(cdrom.Id, force: true); } catch { }
        }
        cdrom.Path = string.Empty;
        if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
        {
            await _viewModel.VmStore.SaveAsync(card.Vm, card.Vm.DirectoryPath);
        }
        UpdateConsoleToolbarForSelectedVm(card);
        GlobalStatusText.Text = $"Ejected CD/DVD media from '{card.Name}'.";
    }

    private void OnScalingModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EmbeddedFramebufferImage is null) return;
        EmbeddedFramebufferImage.Stretch = ScalingModeCombo.SelectedIndex switch
        {
            1 => Stretch.Fill,
            2 => Stretch.None,
            _ => Stretch.Uniform
        };
    }

    private void OnConsoleCaptureScreenshotClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }

        if (_embeddedVncClient is null)
        {
            GlobalStatusText.Text = $"Cannot capture '{card.Name}': start the virtual machine and connect its display first.";
            return;
        }

        var pixels = _embeddedVncClient.SnapshotCurrentFramebuffer(out var w, out var h);
        if (w > 0 && h > 0 && !string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
        {
            var shotPath = Path.Combine(
                VmDirectoryLayout.GetScreenshotsDirectory(card.Vm.DirectoryPath),
                $"guest-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.png");
            FastFramebufferPresenter.SaveBgraAsPng(shotPath, pixels, w, h);
            card.ScreenshotPath = shotPath;
            GlobalStatusText.Text = $"Saved guest framebuffer screenshot to {shotPath}";
        }
        else
        {
            GlobalStatusText.Text = $"Cannot capture '{card.Name}': no guest framebuffer is available yet.";
        }
    }

    private void OnConsoleDetachWindowClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "No virtual machine is selected.";
            return;
        }
        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null || !session.StateMachine.IsActiveProcessState)
        {
            GlobalStatusText.Text = "Start the VM first before detaching its display window.";
            return;
        }

        var win = new VmDisplayWindow(card, session);
        win.Activate();
    }

    private void OnConsoleFullscreenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _isFullscreen = !_isFullscreen;
            AppWindow.SetPresenter(_isFullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
            ConsoleFullscreenIcon.Glyph = _isFullscreen ? "\uE73F" : "\uE740";
            ConsoleFullscreenText.Text = _isFullscreen ? "Exit Full" : "Fullscreen";
        }
        catch
        {
        }
    }

    private void OnToggleDevDrawerClick(object sender, RoutedEventArgs e)
    {
        SetDevDrawerOpen(ToggleDevDrawerBtn.IsChecked == true);
    }

    private void SetDevDrawerOpen(bool open)
    {
        ToggleDevDrawerBtn.IsChecked = open;
        ApplyDevDrawerLayout(open, MainRootGrid.ActualWidth);
    }

    private void ApplyDevDrawerLayout(bool open, double totalWidth)
    {
        if (!open)
        {
            DevDrawerColumn.Width = new GridLength(0);
            DevDrawerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var drawerWidth = (totalWidth > 0 && totalWidth < 880)
            ? Math.Clamp(totalWidth * 0.42, 220, 300)
            : 340;
        DevDrawerColumn.Width = new GridLength(drawerWidth);
        DevDrawerPanel.Visibility = Visibility.Visible;
    }

    private async void OnSendSerialInputClick(object sender, RoutedEventArgs e)
    {
        if (_activeConsoleSession is null)
        {
            GlobalStatusText.Text = "Serial input was not sent: no running virtual machine session is selected.";
            return;
        }

        if (string.IsNullOrEmpty(SerialInputBox.Text))
        {
            return;
        }

        try
        {
            var draft = SerialInputBox.Text;
            var sent = await _activeConsoleSession.SendSerialInputAsync(draft + "\n");
            if (sent && string.Equals(SerialInputBox.Text, draft, StringComparison.Ordinal))
            {
                // Only clear what was actually submitted; the user may have
                // typed a newer draft while the write was pending.
                SerialInputBox.Text = string.Empty;
            }
            else if (!sent)
            {
                GlobalStatusText.Text = "Serial input was not sent: the serial console is not connected. Your text was kept in the input box.";
            }
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Serial input was not sent: {ex.Message} Your text was kept in the input box.";
        }
    }

    private async void OnExecuteQmpInspectorClick(object sender, RoutedEventArgs e)
    {
        if (_activeConsoleSession is null || string.IsNullOrWhiteSpace(QmpCommandInputBox.Text))
        {
            QmpInspectorOutputText.Text = "Start a VM first to execute live QMP commands.";
            return;
        }

        try
        {
            var resp = await _activeConsoleSession.Qmp.ExecuteInspectorCommandAsync(
                QmpCommandInputBox.Text,
                _activeConsoleSession.Vm.Developer.AllowDestructiveRawQmp);
            QmpInspectorOutputText.Text = $"> {QmpCommandInputBox.Text}\n{resp}";
        }
        catch (Exception ex)
        {
            QmpInspectorOutputText.Text = $"> {QmpCommandInputBox.Text}\nError: {ex.Message}";
        }
    }

    private async void OnConsolePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        await HandleConsolePreviewKeyAsync(e, isDown: true);
    }

    private async void OnConsolePreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        await HandleConsolePreviewKeyAsync(e, isDown: false);
    }

    private static bool IsAltGrChord(KeyRoutedEventArgs e) =>
        e.KeyStatus.ScanCode == 0x38 &&
        e.KeyStatus.IsExtendedKey &&
        e.Key is VirtualKey.Menu or VirtualKey.Control;

    private async Task HandleConsolePreviewKeyAsync(KeyRoutedEventArgs e, bool isDown)
    {
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            return;
        }

        var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var menuPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // AltGr is reported as Ctrl+Alt; it is a text-input modifier (the guest
        // needs it for @, €, { ...), not the host-key chord. Track it across
        // events: the *character* key pressed while AltGr is held is not
        // itself an AltGr modifier event.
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
                await _embeddedVncClient.ReleaseAllPressedKeysAsync();
            }
            catch
            {
            }

            ConsoleVmSelector.Focus(FocusState.Programmatic);
            ConsoleFooterLeftText.Text = "Input released to host (Click guest display to capture keyboard & mouse)";
            return;
        }

        e.Handled = true;
        try
        {
            // Issue #38: client records keysym at key-down (with shift) and
            // reuses it on key-up.
            await _embeddedVncClient.SendVirtualKeyEventAsync((int)e.Key, isDown, shiftPressed);
        }
        catch
        {
        }
    }

    private void OnConsoleGotFocus(object sender, RoutedEventArgs e)
    {
        _inputReleasedByHostKey = false;
        UpdateConsoleCaptureVisualState(hasFocus: true);
        UpdateSerialConsoleConnectionText();
        _ = TrySyncEmbeddedHostClipboardAsync();
    }

    private async void OnConsoleLostFocus(object sender, RoutedEventArgs e)
    {
        _embeddedPointerMask = 0;
        _altGrHeld = false;
        UpdateConsoleCaptureVisualState(hasFocus: false, releasedByHostKey: _inputReleasedByHostKey);
        await ReleaseEmbeddedGuestPointerAndKeysAsync();
    }

    private void UpdateConsoleCaptureVisualState(bool hasFocus, bool releasedByHostKey = false)
    {
        EmbeddedViewportBorder.BorderBrush = hasFocus
            ? ResolveThemeBrush(EmbeddedViewportBorder, "AccentFillColorDefaultBrush", Windows.UI.Color.FromArgb(255, 0x00, 0x78, 0xD4))
            : ResolveThemeBrush(EmbeddedViewportBorder, "CardStrokeColorDefaultBrush", Windows.UI.Color.FromArgb(255, 0x30, 0x36, 0x3D));

        var connectionPrefix = GetConsoleConnectionPrefix();
        if (hasFocus)
        {
            ConsoleFooterLeftText.Text = $"{connectionPrefix} · Keyboard & Mouse Captured (Ctrl+Alt to release)";
        }
        else if (releasedByHostKey)
        {
            ConsoleFooterLeftText.Text = "Input released to host (Click guest display to capture keyboard & mouse)";
        }
        else
        {
            ConsoleFooterLeftText.Text = $"{connectionPrefix} · Click inside guest display to type";
        }
    }

    private string GetConsoleConnectionPrefix()
    {
        if (_embeddedVncDisconnected &&
            _activeConsoleSession is { LaunchSpec.Endpoints: var disconnectedEp } &&
            disconnectedEp.VncPort is > 0)
        {
            return $"VNC Disconnected (127.0.0.1:{disconnectedEp.VncPort.Value})";
        }

        if (_embeddedVncClient is { IsConnected: true } &&
            _activeConsoleSession is { LaunchSpec.Endpoints: var ep } &&
            ep.VncPort is > 0)
        {
            return $"VNC Connected (127.0.0.1:{ep.VncPort.Value}) · QMP Connected (127.0.0.1:{ep.QmpPort})";
        }

        return "Localhost VNC Transport (127.0.0.1) · Host Key: Ctrl+Alt";
    }

    internal static Brush ResolveThemeBrush(FrameworkElement target, string resourceKey, Windows.UI.Color fallbackColor)
    {
        if (Application.Current?.Resources is { } appRes)
        {
            var themeKey = target.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
            if (TryFindThemeBrush(appRes, themeKey, resourceKey) is Brush themedBrush)
            {
                return themedBrush;
            }
            if (appRes.TryGetValue(resourceKey, out var direct) && direct is Brush directBrush)
            {
                return directBrush;
            }
        }
        return new SolidColorBrush(fallbackColor);
    }

    private static Brush? TryFindThemeBrush(ResourceDictionary dict, string themeKey, string resourceKey)
    {
        string[] candidateThemes = themeKey == "Light" ? ["Light", "Default"] : ["Dark", "Default"];
        foreach (var candidate in candidateThemes)
        {
            if (dict.ThemeDictionaries.TryGetValue(candidate, out var themeObj) &&
                themeObj is ResourceDictionary themeDict &&
                themeDict.TryGetValue(resourceKey, out var value) &&
                value is Brush brush)
            {
                return brush;
            }
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryFindThemeBrush(merged, themeKey, resourceKey) is Brush mergedBrush)
            {
                return mergedBrush;
            }
        }

        return null;
    }

    internal static (int GuestX, int GuestY)? TryMapViewportPointer(
        PointerRoutedEventArgs e,
        FrameworkElement viewportGrid,
        Image framebufferImage,
        int fbWidth,
        int fbHeight,
        VmDisplayScalingMode scalingMode)
    {
        if (fbWidth <= 0 || fbHeight <= 0)
        {
            return null;
        }

        if (scalingMode == VmDisplayScalingMode.OneToOne &&
            framebufferImage.ActualWidth > 0 &&
            framebufferImage.ActualHeight > 0)
        {
            var imgPt = e.GetCurrentPoint(framebufferImage);
            if (imgPt.Position.X < 0 || imgPt.Position.X >= framebufferImage.ActualWidth ||
                imgPt.Position.Y < 0 || imgPt.Position.Y >= framebufferImage.ActualHeight)
            {
                return null;
            }

            var gx = (int)Math.Clamp(Math.Round((imgPt.Position.X / framebufferImage.ActualWidth) * Math.Max(1, fbWidth - 1)), 0, fbWidth - 1);
            var gy = (int)Math.Clamp(Math.Round((imgPt.Position.Y / framebufferImage.ActualHeight) * Math.Max(1, fbHeight - 1)), 0, fbHeight - 1);
            return (gx, gy);
        }

        if (viewportGrid.ActualWidth > 0 && viewportGrid.ActualHeight > 0)
        {
            var gridPt = e.GetCurrentPoint(viewportGrid);
            var placement = FastFramebufferPresenter.ComputeViewportPlacement(
                viewportGrid.ActualWidth,
                viewportGrid.ActualHeight,
                fbWidth,
                fbHeight,
                scalingMode);
            return FastFramebufferPresenter.MapViewPointToGuestPixel(
                gridPt.Position.X,
                gridPt.Position.Y,
                placement,
                fbWidth,
                fbHeight);
        }

        if (framebufferImage.ActualWidth > 0 && framebufferImage.ActualHeight > 0)
        {
            var imgPt = e.GetCurrentPoint(framebufferImage);
            if (imgPt.Position.X < 0 || imgPt.Position.X >= framebufferImage.ActualWidth ||
                imgPt.Position.Y < 0 || imgPt.Position.Y >= framebufferImage.ActualHeight)
            {
                return null;
            }

            var gx = (int)Math.Clamp(Math.Round((imgPt.Position.X / framebufferImage.ActualWidth) * Math.Max(1, fbWidth - 1)), 0, fbWidth - 1);
            var gy = (int)Math.Clamp(Math.Round((imgPt.Position.Y / framebufferImage.ActualHeight) * Math.Max(1, fbHeight - 1)), 0, fbHeight - 1);
            return (gx, gy);
        }

        return null;
    }

    private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _embeddedVncClient is not null)
        {
            _embeddedPointerMask = 0;
            await ReleaseEmbeddedGuestPointerAndKeysAsync();
        }
        else if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            await TrySyncEmbeddedHostClipboardAsync();
        }
    }

    private async void OnEmbeddedViewportPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _inputReleasedByHostKey = false;
        EmbeddedViewportFocusSink.Focus(FocusState.Programmatic);
        UpdateConsoleCaptureVisualState(hasFocus: EmbeddedViewportFocusSink.FocusState != FocusState.Unfocused);
        try { EmbeddedViewportGrid.CapturePointer(e.Pointer); } catch { }
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            return;
        }

        var pt = e.GetCurrentPoint(EmbeddedViewportGrid);
        _embeddedPointerMask = 0;
        if (pt.Properties.IsLeftButtonPressed) _embeddedPointerMask |= 1;
        if (pt.Properties.IsMiddleButtonPressed) _embeddedPointerMask |= 2;
        if (pt.Properties.IsRightButtonPressed) _embeddedPointerMask |= 4;
        await ForwardEmbeddedPointerAsync(e, _embeddedPointerMask, updateFooterStatus: true);
    }

    private async void OnEmbeddedViewportPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            return;
        }

        await ForwardEmbeddedPointerAsync(e, _embeddedPointerMask, updateFooterStatus: _embeddedPointerMask != 0);
    }

    private async void OnEmbeddedViewportPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        try { EmbeddedViewportGrid.ReleasePointerCapture(e.Pointer); } catch { }
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            _embeddedPointerMask = 0;
            return;
        }

        var pt = e.GetCurrentPoint(EmbeddedViewportGrid);
        byte nextMask = 0;
        if (pt.Properties.IsLeftButtonPressed) nextMask |= 1;
        if (pt.Properties.IsMiddleButtonPressed) nextMask |= 2;
        if (pt.Properties.IsRightButtonPressed) nextMask |= 4;
        _embeddedPointerMask = nextMask;
        await ForwardEmbeddedPointerAsync(e, _embeddedPointerMask, updateFooterStatus: false);
    }

    private async void OnEmbeddedViewportPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        // Capture can be stolen (Alt+Tab, popup, window drag) while a button is
        // held; without this the guest keeps the button pressed forever.
        _embeddedPointerMask = 0;
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            _embeddedGuestPointerMask = 0;
            return;
        }

        try
        {
            await _embeddedVncClient.SendPointerEventAsync(_lastEmbeddedGuestX, _lastEmbeddedGuestY, 0);
            _embeddedGuestPointerMask = 0;
        }
        catch
        {
        }
    }

    // Issue #45: RFB wheel buttons 4/5 are bits 3/4 of the pointer mask.
    private async void OnEmbeddedViewportPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            return;
        }

        var pt = e.GetCurrentPoint(EmbeddedViewportGrid);
        var delta = pt.Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        var scalingMode = ScalingModeCombo.SelectedIndex switch
        {
            1 => VmDisplayScalingMode.Stretch,
            2 => VmDisplayScalingMode.OneToOne,
            _ => VmDisplayScalingMode.FitAspectRatio
        };
        var mapped = TryMapViewportPointer(
            e,
            EmbeddedViewportGrid,
            EmbeddedFramebufferImage,
            _embeddedVncClient.FramebufferWidth,
            _embeddedVncClient.FramebufferHeight,
            scalingMode);
        if (mapped is null)
        {
            return;
        }

        var (gx, gy) = mapped.Value;
        _lastEmbeddedGuestX = gx;
        _lastEmbeddedGuestY = gy;
        var wheelBit = (byte)(delta > 0 ? 8 : 16);
        try
        {
            await _embeddedVncClient.SendPointerEventAsync(gx, gy, (byte)(_embeddedPointerMask | wheelBit));
            await _embeddedVncClient.SendPointerEventAsync(gx, gy, _embeddedPointerMask);
        }
        catch
        {
        }
    }

    private async Task ForwardEmbeddedPointerAsync(PointerRoutedEventArgs e, byte mask, bool updateFooterStatus = false)
    {
        if (_embeddedVncClient is null || !_embeddedVncClient.IsConnected)
        {
            return;
        }

        var scalingMode = ScalingModeCombo.SelectedIndex switch
        {
            1 => VmDisplayScalingMode.Stretch,
            2 => VmDisplayScalingMode.OneToOne,
            _ => VmDisplayScalingMode.FitAspectRatio
        };

        var mapped = TryMapViewportPointer(
            e,
            EmbeddedViewportGrid,
            EmbeddedFramebufferImage,
            _embeddedVncClient.FramebufferWidth,
            _embeddedVncClient.FramebufferHeight,
            scalingMode);
        if (mapped is null)
        {
            // Never send presses or movement for a pointer that is over a
            // letterbox bar: the coordinates would be outside the guest's
            // framebuffer. Releases of buttons the guest already knows about
            // must still be delivered at the last valid coordinate, including
            // partial releases while another button stays held.
            var releasedMask = (byte)(_embeddedGuestPointerMask & ~mask);
            if (releasedMask != 0)
            {
                var newGuestMask = (byte)(_embeddedGuestPointerMask & mask);
                try
                {
                    await _embeddedVncClient.SendPointerEventAsync(
                        _lastEmbeddedGuestX,
                        _lastEmbeddedGuestY,
                        newGuestMask);
                    _embeddedGuestPointerMask = newGuestMask;
                }
                catch
                {
                }
            }

            return;
        }

        var (gx, gy) = mapped.Value;
        _lastEmbeddedGuestX = gx;
        _lastEmbeddedGuestY = gy;
        if (updateFooterStatus)
        {
            ConsoleFooterLeftText.Text = $"{GetConsoleConnectionPrefix()} · Captured ({gx},{gy}) · Ctrl+Alt to release";
        }

        try
        {
            await _embeddedVncClient.SendPointerEventAsync(gx, gy, mask);
            _embeddedGuestPointerMask = mask;
        }
        catch
        {
        }
    }

    // ==================== CARD CONTEXT ACTIONS ====================

    // Issue #40: disable card-menu power items that cannot act on the
    // current session state (checked each time the menu opens).
    private void OnCardActionMenuOpening(object sender, object args)
    {
        if (sender is not MenuFlyout menu)
        {
            return;
        }

        VmCardItem? card = null;
        foreach (var item in menu.Items)
        {
            if (item.Tag is VmCardItem tagged)
            {
                card = tagged;
                break;
            }
        }

        if (card is null)
        {
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        var hasActiveSession = session is not null && session.StateMachine.IsActiveProcessState;
        var canPauseResume = session is not null &&
            session.StateMachine.State is VmState.Running or VmState.Paused;

        foreach (var item in menu.Items)
        {
            if (item is not MenuFlyoutItem flyoutItem)
            {
                continue;
            }

            flyoutItem.IsEnabled = flyoutItem.Text switch
            {
                "Detach into Separate Window" => hasActiveSession,
                "Pause / Resume" => canPauseResume,
                "Restart Guest" => hasActiveSession,
                "Shut Down Gracefully" => hasActiveSession,
                "Force Stop (Power Off)" => hasActiveSession,
                _ => flyoutItem.IsEnabled
            };
        }
    }

    private async void OnCardOpenDisplayClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card) return;
        _viewModel.SelectedVm = card;
        SwitchActiveView(ConsoleViewPanel);
        if (!ReferenceEquals(ConsoleVmSelector.SelectedItem, card))
        {
            ConsoleVmSelector.SelectedItem = card;
        }
        else
        {
            await AttachEmbeddedConsoleToCardAsync(card);
        }
    }

    private void OnCardDetachWindowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            GlobalStatusText.Text = "No virtual machine was selected for this action.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null || !session.StateMachine.IsActiveProcessState)
        {
            GlobalStatusText.Text = $"Start '{card.Name}' first before detaching its display window.";
            return;
        }

        var win = new VmDisplayWindow(card, session);
        win.Activate();
    }

    private async void OnCardPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            GlobalStatusText.Text = "No virtual machine was selected for this action.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot pause or resume '{card.Name}': the virtual machine is not running.";
            return;
        }

        if (session.StateMachine.State == VmState.Paused)
        {
            await session.ResumeAsync();
            card.State = VmState.Running;
        }
        else if (session.StateMachine.State == VmState.Running)
        {
            await session.PauseAsync();
            card.State = VmState.Paused;
        }
        else
        {
            GlobalStatusText.Text = $"Cannot pause or resume '{card.Name}' while it is {session.StateMachine.State}.";
        }
    }

    private async void OnCardRestartClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            GlobalStatusText.Text = "No virtual machine was selected for this action.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot restart '{card.Name}': the virtual machine is not running.";
            return;
        }

        await session.RestartAsync();
    }

    private async void OnCardShutDownClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            GlobalStatusText.Text = "No virtual machine was selected for this action.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot shut down '{card.Name}': the virtual machine is not running.";
            return;
        }

        try
        {
            await session.ShutDownGracefullyAsync();
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Graceful shutdown of '{card.Name}' did not complete: {ex.Message} Use Force Off if the guest is unresponsive.";
        }

        card.State = session.StateMachine.State;
    }

    private async void OnCardForceStopClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card)
        {
            GlobalStatusText.Text = "No virtual machine was selected for this action.";
            return;
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is null)
        {
            GlobalStatusText.Text = $"Cannot force stop '{card.Name}': the virtual machine is not running.";
            return;
        }

        try
        {
            await session.ForceStopAsync();
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Force stop of '{card.Name}' failed: {ex.Message} (state: {session.StateMachine.State})";
        }

        card.State = session.StateMachine.State;
        RefreshTopStatusBanners();
    }

    private void OnCardHardwareClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card) return;
        _viewModel.SelectedVm = card;
        LoadVmIntoHardwareEditor(card);
        SwitchActiveView(HardwareViewPanel);
    }

    private async void OnCardSnapshotsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card) return;
        _viewModel.SelectedVm = card;
        await RefreshSnapshotsAndCloneViewAsync(card);
        SwitchActiveView(SnapshotsViewPanel);
    }

    private async void OnCardExportClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card) return;
        var outPath = Path.Combine(
            _viewModel.Settings.IsoDownloadCacheDirectory,
            $"{VmConfigurationStore.SanitizeFolderName(card.Name, card.Id)}.qvm");
        await _viewModel.VmStore.ExportPortablePackageAsync(card.Vm, outPath);
        GlobalStatusText.Text = $"Exported portable package to {outPath}";
    }

    private async void OnCardDeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not VmCardItem card) return;

        // Issue #11/#42: async guard that also inspects qemu-img backing
        // files, not only the config-stored parent path.
        try
        {
            var runtimeQemuImg = _viewModel.RuntimeInfo.QemuImgPath;
            await CloneManager.EnsureNoDependentLinkedClonesAsync(
                card.Vm,
                _viewModel.AllVms.Select(c => c.Vm).ToList(),
                "delete",
                string.IsNullOrWhiteSpace(runtimeQemuImg) ? null : new QemuImgClient(runtimeQemuImg),
                CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            GlobalStatusText.Text = ex.Message;
            return;
        }

        if (Content?.XamlRoot is not null)
        {
            var confirmDialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = $"Delete '{card.Name}'?",
                Content = $"This permanently removes '{card.Name}' and all virtual disks and snapshots stored in '{card.Vm.DirectoryPath}'.",
                PrimaryButtonText = "Delete VM",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            var confirm = await confirmDialog.ShowAsync();
            if (confirm != ContentDialogResult.Primary)
            {
                return;
            }
        }

        var session = _viewModel.ProcessManager.GetSession(card.Id);
        if (session is not null)
        {
            await session.ForceStopAsync();
        }

        if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath) && Directory.Exists(card.Vm.DirectoryPath))
        {
            try
            {
                Directory.Delete(card.Vm.DirectoryPath, recursive: true);
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Failed to delete VM directory '{card.Vm.DirectoryPath}': {ex.Message}";
                return;
            }
        }

        _viewModel.AllVms.Remove(card);
        _viewModel.ApplyFilter();
        RefreshTopStatusBanners();
        GlobalStatusText.Text = $"Deleted virtual machine '{card.Name}'.";
    }

    // ==================== WIZARD HANDLERS ====================

    private void OnWizardIsoPathChanged(object sender, TextChangedEventArgs e)
    {
        var isoPath = WizardIsoPathBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(isoPath))
        {
            WizardIsoRecognitionText.Text = "Select an ISO to automatically detect Windows, Linux, BSD, or macOS.";
            return;
        }

        var rec = IsoClassifier.ClassifyIso(isoPath);
        WizardIsoRecognitionText.Text = rec.Explanation;
        // Low-confidence guesses must not replace the user's preset: the
        // architecture inference is uncorroborated there (e.g. a PowerPC macOS
        // ISO defaulting to the x86_64 preset).
        if (rec.IsRecognized &&
            rec.Confidence == IsoRecognitionConfidence.High &&
            rec.MatchedPresetId is not null)
        {
            var matched = GuestPresetCatalog.GetByIdOrDefault(rec.MatchedPresetId);
            WizardPresetCombo.SelectedItem = matched;
            WizardVmNameBox.Text = rec.SuggestedVmName;
        }
    }

    private async void OnWizardBrowseIsoClick(object sender, RoutedEventArgs e)
    {
        var file = await PickSingleFileAsync([".iso"]);
        if (file is not null)
        {
            WizardIsoPathBox.Text = file.Path;
        }
    }

    private void OnWizardPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WizardPresetCombo.SelectedItem is not GuestPreset preset) return;
        var rec = ResourceRecommender.RecommendForHost(preset);
        WizardVmNameBox.Text = preset.DisplayName;
        WizardPresetSummaryText.Text = $"{preset.Subtitle} · Architecture: {preset.Architecture.ToDisplayName()}";
        WizardRamSlider.Value = rec.RecommendedMemoryMiB;
        WizardCpuSlider.Value = rec.RecommendedVcpus;
        WizardDiskSlider.Value = rec.RecommendedDiskGiB;
        UpdateWizardSliderLabels(preset);
    }

    private void OnWizardResourceSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (WizardPresetCombo?.SelectedItem is GuestPreset preset)
        {
            UpdateWizardSliderLabels(preset);
        }
    }

    private void UpdateWizardSliderLabels(GuestPreset preset)
    {
        if (WizardRamLabel is null || WizardCpuLabel is null || WizardDiskLabel is null) return;
        var ram = (int)WizardRamSlider.Value;
        var cpu = (int)WizardCpuSlider.Value;
        var disk = (int)WizardDiskSlider.Value;

        WizardRamLabel.Text = $"Memory: {ram} MiB (Recommended: {preset.RecommendedMemoryMiB} MiB)";
        WizardCpuLabel.Text = $"Virtual CPUs: {cpu} (Recommended: {preset.RecommendedVcpus})";
        WizardDiskLabel.Text = $"Disk Size: {disk} GiB (Recommended: {preset.RecommendedDiskGiB} GiB)";

        var warning = ResourceRecommender.ValidateResourceSelection(preset, ram, cpu, disk);
        if (!string.IsNullOrWhiteSpace(warning))
        {
            WizardResourceWarningText.Text = warning;
            WizardResourceWarningText.Visibility = Visibility.Visible;
        }
        else
        {
            WizardResourceWarningText.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnWizardCreateClick(object sender, RoutedEventArgs e)
    {
        await CreateVmFromWizardInternalAsync(startImmediately: false);
    }

    private async void OnWizardCreateAndStartClick(object sender, RoutedEventArgs e)
    {
        await CreateVmFromWizardInternalAsync(startImmediately: true);
    }

    private async Task CreateVmFromWizardInternalAsync(bool startImmediately)
    {
        if (WizardPresetCombo.SelectedItem is not GuestPreset preset) return;
        var name = string.IsNullOrWhiteSpace(WizardVmNameBox.Text) ? preset.DisplayName : WizardVmNameBox.Text.Trim();
        var iso = string.IsNullOrWhiteSpace(WizardIsoPathBox.Text) ? null : WizardIsoPathBox.Text.Trim();

        var card = await _viewModel.CreateVmFromWizardAsync(
            preset,
            name,
            iso,
            (int)WizardRamSlider.Value,
            (int)WizardCpuSlider.Value,
            (int)WizardDiskSlider.Value,
            WizardExpressInstallCheck.IsChecked == true,
            WizardUsernameBox.Text,
            WizardHostnameBox.Text,
            WizardPasswordBox.Password,
            WizardWin11BypassCheck.IsChecked == true);

        WizardPasswordBox.Password = string.Empty;
        RefreshTopStatusBanners();
        GlobalStatusText.Text = $"Created virtual machine '{card.Name}'.";

        if (startImmediately)
        {
            await StartVmAndOpenConsoleAsync(card);
        }
        else
        {
            SwitchActiveView(LibraryViewPanel);
        }
    }

    // ==================== HARDWARE EDITOR HANDLERS ====================

    private void LoadVmIntoHardwareEditor(VmCardItem card)
    {
        var vm = card.Vm;
        HwEditorHeaderText.Text = $"Hardware Editor — {card.Name}";
        HwEditorSubtitleText.Text = $"Target Architecture: {card.ArchitectureBadge} · Configure chipset, CPU, UEFI/Secure Boot, TPM 2.0, storage, port forwarding, and QEMU flags.";
        HwNameBox.Text = vm.Identity.Name;
        HwMachineTypeBox.Text = vm.Machine.MachineType;
        HwCpuModelBox.Text = vm.Cpu.CpuModel;
        HwVcpuCountBox.Text = vm.Cpu.VcpuCount.ToString();
        HwMemoryMiBBox.Text = vm.Memory.MemoryMiB.ToString();
        HwAcceleratorCombo.SelectedIndex = vm.Accelerator switch
        {
            VmAcceleratorMode.Whpx => 1,
            VmAcceleratorMode.Tcg => 2,
            _ => 0
        };
        HwFirmwareCombo.SelectedIndex = vm.Firmware.FirmwareType switch
        {
            VmFirmwareType.Bios => 1,
            VmFirmwareType.OpenBios => 2,
            VmFirmwareType.OpenSbi => 3,
            _ => 0
        };
        HwGpuModelBox.Text = vm.Graphics.GpuModel;
        HwStorageBusBox.Text = vm.Storage.FirstOrDefault(d => d.Media == "disk")?.Bus ?? "virtio-blk";

        HwSecureBootCheck.IsChecked = vm.Firmware.EnableSecureBoot || vm.Security.EnableSecureBoot;
        HwTpm2Check.IsChecked = vm.Security.EnableTpm2;
        HwGuestAgentCheck.IsChecked = vm.Integration.EnableGuestAgent;
        HwSerialConsoleCheck.IsChecked = vm.Developer.EnableSerialConsole;
        HwGdbStubCheck.IsChecked = vm.Developer.EnableGdbStub;
        HwPauseAtStartCheck.IsChecked = vm.Boot.PauseAtStartup;
        HwRawArgsBox.Text = FormatCommandLineArguments(vm.AdvancedQemuArgs);

        RefreshPortForwardSummary(vm);
        RefreshGeneratedCommandPreview(vm);
    }

    private void RefreshPortForwardSummary(VirtualMachine vm)
    {
        var rules = vm.Network.FirstOrDefault()?.PortForwards ?? [];
        PortForwardRulesList.ItemsSource = rules.Select(r => new PortForwardRuleItem(r)).ToList();
        if (rules.Count == 0)
        {
            PortForwardSummaryText.Text = "No port forwarding rules configured (User-mode NAT outbound internet active).";
            return;
        }

        PortForwardSummaryText.Text = string.Join("  |  ",
            rules.Select(r => $"{r.Name}: {r.Protocol.ToUpperInvariant()} {r.HostBindAddress}:{r.HostPort} -> Guest :{r.GuestPort}"));
    }

    private void RefreshGeneratedCommandPreview(VirtualMachine vm)
    {
        var spec = _viewModel.BuildLaunchSpecForVm(vm);
        GeneratedCommandPreviewText.Text = spec.FormattedCommandLine;
    }

    private void OnAddPortForwardClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card)
        {
            GlobalStatusText.Text = "Select a virtual machine before adding a port forwarding rule.";
            return;
        }

        if (!int.TryParse(PfHostPortBox.Text, out var hostPort) || !int.TryParse(PfGuestPortBox.Text, out var guestPort))
        {
            GlobalStatusText.Text = "Invalid port forwarding: enter numeric host and guest port numbers (1-65535).";
            return;
        }

        var nic = card.Vm.Network.FirstOrDefault();
        if (nic is null)
        {
            nic = new VmNetworkAdapter();
            card.Vm.Network.Add(nic);
        }

        var rule = new PortForwardRule
        {
            Name = string.IsNullOrWhiteSpace(PfRuleNameBox.Text) ? $"Port-{hostPort}" : PfRuleNameBox.Text.Trim(),
            Protocol = PfProtocolCombo.SelectedIndex == 1 ? "udp" : "tcp",
            HostPort = hostPort,
            GuestPort = guestPort
        };

        var testRules = nic.PortForwards.Append(rule).ToList();
        var validation = PortForwardingManager.ValidateRules(testRules);
        if (!validation.IsValid)
        {
            GlobalStatusText.Text = string.Join(" ", validation.Errors);
            return;
        }

        nic.PortForwards.Add(rule);
        RefreshPortForwardSummary(card.Vm);
        RefreshGeneratedCommandPreview(card.Vm);
    }

    private void OnRemovePortForwardClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card) return;
        if (sender is FrameworkElement { Tag: PortForwardRuleItem item })
        {
            var nic = card.Vm.Network.FirstOrDefault();
            if (nic is not null && nic.PortForwards.Remove(item.Rule))
            {
                RefreshPortForwardSummary(card.Vm);
                RefreshGeneratedCommandPreview(card.Vm);
                GlobalStatusText.Text = $"Removed port forward '{item.Name}'. Click Save Hardware Changes to persist.";
            }
        }
    }

    private async void OnSaveHardwareEditorClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card) return;

        // Issue #26: validate raw arguments before storing anything; any
        // warning aborts the save with a dialog listing the problems.
        var rawArgsToSave = ParseCommandLineArguments(HwRawArgsBox.Text);
        var rawArgWarnings = QemuCommandBuilder.ValidateCustomArguments(rawArgsToSave);
        if (rawArgWarnings.Count > 0)
        {
            var warningText = string.Join("\n", rawArgWarnings);
            if (Content?.XamlRoot is not null)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = "Invalid raw QEMU arguments",
                    Content = $"{warningText}\n\nRemove these arguments and try saving again. No changes were saved.",
                    CloseButtonText = "OK",
                    DefaultButton = ContentDialogButton.Close
                };
                await dialog.ShowAsync();
            }

            GlobalStatusText.Text = $"Hardware changes were not saved: {warningText}";
            return;
        }

        var vm = card.Vm;

        if (!string.IsNullOrWhiteSpace(HwNameBox.Text)) vm.Identity.Name = HwNameBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(HwMachineTypeBox.Text)) vm.Machine.MachineType = HwMachineTypeBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(HwCpuModelBox.Text)) vm.Cpu.CpuModel = HwCpuModelBox.Text.Trim();
        if (int.TryParse(HwVcpuCountBox.Text, out var vcpus)) vm.Cpu.VcpuCount = Math.Clamp(vcpus, 1, 64);
        if (int.TryParse(HwMemoryMiBBox.Text, out var ram)) vm.Memory.MemoryMiB = Math.Max(128, ram);

        vm.Accelerator = HwAcceleratorCombo.SelectedIndex switch
        {
            1 => VmAcceleratorMode.Whpx,
            2 => VmAcceleratorMode.Tcg,
            _ => VmAcceleratorMode.Auto
        };

        vm.Firmware.FirmwareType = HwFirmwareCombo.SelectedIndex switch
        {
            1 => VmFirmwareType.Bios,
            2 => VmFirmwareType.OpenBios,
            3 => VmFirmwareType.OpenSbi,
            _ => VmFirmwareType.Uefi
        };

        if (!string.IsNullOrWhiteSpace(HwGpuModelBox.Text)) vm.Graphics.GpuModel = HwGpuModelBox.Text.Trim();
        var primaryDisk = vm.Storage.FirstOrDefault(d => d.Media == "disk");
        if (primaryDisk is not null && !string.IsNullOrWhiteSpace(HwStorageBusBox.Text))
        {
            primaryDisk.Bus = HwStorageBusBox.Text.Trim();
        }

        vm.Firmware.EnableSecureBoot = HwSecureBootCheck.IsChecked == true;
        vm.Security.EnableSecureBoot = HwSecureBootCheck.IsChecked == true;
        vm.Security.EnableTpm2 = HwTpm2Check.IsChecked == true;
        vm.Integration.EnableGuestAgent = HwGuestAgentCheck.IsChecked == true;
        vm.Developer.EnableSerialConsole = HwSerialConsoleCheck.IsChecked == true;
        vm.Developer.EnableGdbStub = HwGdbStubCheck.IsChecked == true;
        vm.Boot.PauseAtStartup = HwPauseAtStartCheck.IsChecked == true;

        vm.AdvancedQemuArgs = rawArgsToSave;

        if (!string.IsNullOrWhiteSpace(vm.DirectoryPath))
        {
            await _viewModel.VmStore.SaveAsync(vm, vm.DirectoryPath);
        }

        card.RefreshStaticSummaries();
        RefreshGeneratedCommandPreview(vm);
        GlobalStatusText.Text = $"Saved hardware configuration for '{card.Name}'.";
    }

    public static string FormatCommandLineArguments(IReadOnlyList<string> args)
    {
        return string.Join(" ", args.Select(a =>
        {
            if (a.Length == 0 ||
                a.Any(char.IsWhiteSpace) ||
                a.Contains('"') ||
                a.Contains('\'') ||
                a.Contains('\\'))
            {
                var escaped = a.Replace("\\", "\\\\").Replace("\"", "\\\"");
                return $"\"{escaped}\"";
            }

            return a;
        }));
    }

    public static List<string> ParseCommandLineArguments(string? input)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
        {
            return results;
        }

        var current = new StringBuilder();
        var hasToken = false;
        var inQuotes = false;
        char quoteChar = '\0';

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '\\' && i + 1 < input.Length && (input[i + 1] == '\\' || input[i + 1] == '"' || input[i + 1] == '\''))
            {
                hasToken = true;
                current.Append(input[++i]);
                continue;
            }

            if (inQuotes)
            {
                if (c == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                hasToken = true;
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    results.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                hasToken = true;
                current.Append(c);
            }
        }

        if (hasToken)
        {
            results.Add(current.ToString());
        }

        return results;
    }

    private void OnCopyGeneratedCommandClick(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(GeneratedCommandPreviewText.Text);
        GlobalStatusText.Text = "Copied generated QEMU command line to clipboard.";
    }

    // ==================== SNAPSHOTS & CLONING HANDLERS ====================

    private async Task RefreshSnapshotsAndCloneViewAsync(VmCardItem card)
    {
        SnapshotsHeaderText.Text = $"Snapshots & Cloning — {card.Name}";
        CloneVmNameBox.Text = $"{card.Name} (Clone)";

        var qemuImg = _viewModel.RuntimeInfo.QemuImgPath is not null
            ? new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath)
            : null;

        var catalog = await _viewModel.SnapshotManager.LoadCatalogAsync(card.Vm, qemuImg);
        var previousSelectedId = (SnapshotTargetSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        SnapshotTargetSelector.Items.Clear();
        var selectedIndex = -1;
        for (var i = 0; i < catalog.Snapshots.Count; i++)
        {
            var snap = catalog.Snapshots[i];
            SnapshotTargetSelector.Items.Add(new ComboBoxItem
            {
                Content = $"{snap.DisplayName} ({snap.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss})",
                Tag = snap.Id
            });
            if (!string.IsNullOrWhiteSpace(previousSelectedId) &&
                string.Equals(snap.Id, previousSelectedId, StringComparison.Ordinal))
            {
                selectedIndex = i;
            }
        }

        var hasSnapshots = catalog.Snapshots.Count > 0;
        SnapshotTargetSelector.IsEnabled = hasSnapshots;
        RestoreSnapshotBtn.IsEnabled = hasSnapshots;
        DeleteSnapshotBtn.IsEnabled = hasSnapshots;
        if (hasSnapshots)
        {
            SnapshotTargetSelector.SelectedIndex = selectedIndex >= 0 ? selectedIndex : catalog.Snapshots.Count - 1;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Current State ({card.StatusBadgeText})");
        for (var i = catalog.Snapshots.Count - 1; i >= 0; i--)
        {
            var s = catalog.Snapshots[i];
            var branch = i == 0 ? "└──" : "├──";
            var marker = s.IsCurrent ? " [Active Base]" : string.Empty;
            sb.AppendLine($"{branch} {s.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {s.DisplayName}{marker}");
            if (!string.IsNullOrWhiteSpace(s.Description))
            {
                var indent = i == 0 ? "    " : "│   ";
                sb.AppendLine($"{indent}{s.Description}");
            }
        }
        SnapshotTreeText.Text = sb.ToString().TrimEnd();

        var graph = CloneManager.BuildDependencyGraph(_viewModel.AllVms.Select(c => c.Vm).ToList());
        var graphLines = graph
            .Where(n => !string.IsNullOrWhiteSpace(n.ParentDiskPath) || n.ChildDiskPaths.Count > 0)
            .Select(n => $"{n.VmName}: {Path.GetFileName(n.DiskPath)} (Children: {n.ChildDiskPaths.Count})")
            .ToList();
        CloneDependencyGraphText.Text = graphLines.Count > 0
            ? "Backing-File Dependency Graph:\n" + string.Join("\n", graphLines)
            : "Backing-File Dependency Graph: All virtual disks are currently independent.";
    }

    private VmSnapshotRecord? ResolveSelectedSnapshot(VmSnapshotCatalog catalog)
    {
        if (SnapshotTargetSelector.SelectedItem is ComboBoxItem { Tag: string snapId })
        {
            var match = catalog.Snapshots.FirstOrDefault(s => string.Equals(s.Id, snapId, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        return catalog.Snapshots.LastOrDefault();
    }

    private async void OnTakeSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card || _viewModel.RuntimeInfo.QemuImgPath is null) return;
        try
        {
            var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
            var activeSession = _viewModel.ProcessManager.GetSession(card.Id);
            var name = string.IsNullOrWhiteSpace(NewSnapshotNameBox.Text) ? "Snapshot" : NewSnapshotNameBox.Text.Trim();
            var desc = NewSnapshotDescBox.Text ?? string.Empty;

            var snap = await _viewModel.SnapshotManager.CreateSnapshotAsync(card.Vm, name, desc, qemuImg, activeSession);
            await RefreshSnapshotsAndCloneViewAsync(card);
            GlobalStatusText.Text = $"Created snapshot '{snap.DisplayName}' for '{card.Name}'.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Snapshot failed: {ex.Message}";
        }
    }

    private async void OnRestoreLatestSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card || _viewModel.RuntimeInfo.QemuImgPath is null) return;
        try
        {
            var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
            var catalog = await _viewModel.SnapshotManager.LoadCatalogAsync(card.Vm, qemuImg);
            var targetSnapshot = ResolveSelectedSnapshot(catalog);
            if (targetSnapshot is null) return;

            var activeSession = _viewModel.ProcessManager.GetSession(card.Id);
            var allVms = _viewModel.AllVms.Select(c => c.Vm).ToList();
            await _viewModel.SnapshotManager.RestoreSnapshotAsync(card.Vm, targetSnapshot.Id, qemuImg, activeSession, allVms: allVms);
            await RefreshSnapshotsAndCloneViewAsync(card);
            GlobalStatusText.Text = $"Restored snapshot '{targetSnapshot.DisplayName}' on '{card.Name}'.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Restore snapshot failed: {ex.Message}";
        }
    }

    private async void OnDeleteLatestSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card || _viewModel.RuntimeInfo.QemuImgPath is null) return;
        try
        {
            var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
            var catalog = await _viewModel.SnapshotManager.LoadCatalogAsync(card.Vm, qemuImg);
            var targetSnapshot = ResolveSelectedSnapshot(catalog);
            if (targetSnapshot is null) return;

            var activeSession = _viewModel.ProcessManager.GetSession(card.Id);
            var allVms = _viewModel.AllVms.Select(c => c.Vm).ToList();
            await _viewModel.SnapshotManager.DeleteSnapshotAsync(card.Vm, targetSnapshot.Id, qemuImg, activeSession, allVms: allVms);
            await RefreshSnapshotsAndCloneViewAsync(card);
            GlobalStatusText.Text = $"Deleted snapshot '{targetSnapshot.DisplayName}'.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Delete snapshot failed: {ex.Message}";
        }
    }

    private async void OnExecuteCloneVmClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedVm is not { } card || _viewModel.RuntimeInfo.QemuImgPath is null) return;
        try
        {
            var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
            var kind = CloneTypeCombo.SelectedIndex == 1 ? VmCloneKind.LinkedClone : VmCloneKind.FullClone;
            var cloneName = string.IsNullOrWhiteSpace(CloneVmNameBox.Text) ? $"{card.Name} Clone" : CloneVmNameBox.Text.Trim();

            var clonedVm = await _viewModel.CloneManager.CloneVmAsync(
                card.Vm,
                cloneName,
                kind,
                _viewModel.Settings.VmStorageDirectory,
                qemuImg);

            var clonedCard = new VmCardItem(clonedVm);
            _viewModel.AllVms.Insert(0, clonedCard);
            _viewModel.ApplyFilter();
            await RefreshSnapshotsAndCloneViewAsync(card);
            RefreshTopStatusBanners();
            GlobalStatusText.Text = $"Created {kind} '{clonedCard.Name}' from '{card.Name}'.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Clone failed: {ex.Message}";
        }
    }

    // ==================== MULTI-ARCH & OS DOWNLOADS HANDLERS ====================

    private void PopulateOsDownloadsView()
    {
        var entries = OsDownloadCatalog.GetAll();
        OsDownloadCardsList.ItemsSource = entries.Select(entry =>
        {
            var sizeMb = entry.ApproximateSizeBytes / (1024 * 1024);
            return new OsDownloadCardItem(
                entry.Id,
                entry.Name,
                entry.Version,
                entry.Architecture.ToDisplayName(),
                $"{entry.PublisherName} · ~{sizeMb:N0} MiB",
                entry.OfficialSourceUrl,
                entry.IsDirectIsoDownload ? "Direct ISO" : "Official Download Page",
                entry.IsDirectIsoDownload);
        }).ToList();

        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            var sizeMb = entry.ApproximateSizeBytes / (1024 * 1024);
            sb.AppendLine($"- {entry.Name} [{entry.Architecture.ToDisplayName()}] — ~{sizeMb:N0} MiB ({entry.PublisherName})");
            sb.AppendLine($"  Source: {entry.OfficialSourceUrl}");
        }
        OsDownloadCatalogText.Text = sb.ToString().TrimEnd();
    }

    private async void OnDownloadAndBootOsIsoClick(object sender, RoutedEventArgs e)
    {
        if (_isIsoDownloadInProgress)
        {
            GlobalStatusText.Text = "An ISO download is already in progress. Please wait for it to complete.";
            return;
        }

        if ((sender as FrameworkElement)?.Tag is not string entryId)
        {
            return;
        }

        var entry = OsDownloadCatalog.GetAll()
            .FirstOrDefault(item => string.Equals(item.Id, entryId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || !entry.IsDirectIsoDownload)
        {
            return;
        }

        _isIsoDownloadInProgress = true;
        var clickedButton = sender as Control;
        if (clickedButton is not null)
        {
            clickedButton.IsEnabled = false;
        }

        string? tmpPath = null;
        try
        {
            var cacheDir = _viewModel.Settings.IsoDownloadCacheDirectory;
            Directory.CreateDirectory(cacheDir);

            var uri = new Uri(entry.OfficialSourceUrl);
            EnsureTrustedDownloadUri(uri);
            var fileName = Path.GetFileName(uri.LocalPath);
            if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                fileName = $"{entry.Id}.iso";
            }

            var isoPath = Path.Combine(cacheDir, fileName);
            if (File.Exists(isoPath) && !IsUsableCachedIso(isoPath, entry))
            {
                // Truncated or unverifiable cache entry: fetch it again.
                try { File.Delete(isoPath); } catch { }
            }

            if (!File.Exists(isoPath) || new FileInfo(isoPath).Length == 0)
            {
                tmpPath = isoPath + ".tmp";
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }

                ShowcaseProgressText.Text = $"Connecting to download {entry.Name}...";
                GlobalStatusText.Text = $"Downloading {entry.Name} from {uri.Host}...";

                using var response = await SharedIsoDownloadHttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                EnsureTrustedDownloadUri(response.RequestMessage?.RequestUri ?? uri);

                var expectedLength = response.Content.Headers.ContentLength;
                if (expectedLength is > MaxIsoDownloadBytes)
                {
                    throw new InvalidOperationException(
                        $"Refusing to download {entry.Name}: the server reports {expectedLength} bytes, above the {MaxIsoDownloadBytes / (1024 * 1024 * 1024)} GiB limit.");
                }

                var totalBytes = expectedLength ?? entry.ApproximateSizeBytes;
                string actualHash;
                using var downloadCts = new CancellationTokenSource(IsoDownloadTimeout);
                await using (var remoteStream = await response.Content.ReadAsStreamAsync())
                await using (var fileStream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    using var sha256 = SHA256.Create();
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    var lastReportUtc = DateTimeOffset.MinValue;
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, downloadCts.Token)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token);
                        sha256.TransformBlock(buffer, 0, read, null, 0);
                        downloaded += read;
                        if (downloaded > MaxIsoDownloadBytes)
                        {
                            throw new InvalidOperationException(
                                $"Refusing to keep downloading {entry.Name}: the file exceeded the {MaxIsoDownloadBytes / (1024 * 1024 * 1024)} GiB limit.");
                        }

                        var now = DateTimeOffset.UtcNow;
                        if ((now - lastReportUtc).TotalMilliseconds >= 200)
                        {
                            lastReportUtc = now;
                            var downloadedMb = downloaded / (1024.0 * 1024.0);
                            if (totalBytes > 0)
                            {
                                var totalMb = totalBytes / (1024.0 * 1024.0);
                                var pct = Math.Clamp(downloaded * 100.0 / totalBytes, 0.0, 100.0);
                                var status = $"Downloading {entry.Name}: {pct:0.0}% ({downloadedMb:0.1} / {totalMb:0.1} MiB)";
                                ShowcaseProgressText.Text = status;
                                GlobalStatusText.Text = status;
                            }
                            else
                            {
                                var status = $"Downloading {entry.Name}: {downloadedMb:0.1} MiB";
                                ShowcaseProgressText.Text = status;
                                GlobalStatusText.Text = status;
                            }
                        }
                    }

                    sha256.TransformFinalBlock([], 0, 0);
                    actualHash = Convert.ToHexString(sha256.Hash!);

                    if (expectedLength is { } expected && downloaded != expected)
                    {
                        throw new InvalidDataException(
                            $"Download of {entry.Name} was truncated: received {downloaded} of {expected} bytes.");
                    }

                    await fileStream.FlushAsync(downloadCts.Token);
                }

                if (!string.IsNullOrWhiteSpace(entry.Sha256Checksum) &&
                    !string.Equals(actualHash, entry.Sha256Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-256 mismatch for {entry.Name}: the downloaded file does not match the official checksum and was discarded.");
                }

                if (!LooksLikeIso9660(tmpPath))
                {
                    throw new InvalidDataException(
                        $"The downloaded file for {entry.Name} is not a valid ISO 9660 image and was discarded.");
                }

                File.Move(tmpPath, isoPath, overwrite: true);
                tmpPath = null;
                ShowcaseProgressText.Text = $"Downloaded {fileName} ({new FileInfo(isoPath).Length / (1024.0 * 1024.0):0.1} MiB).";
            }
            else
            {
                ShowcaseProgressText.Text = $"Using cached ISO '{fileName}'.";
                GlobalStatusText.Text = $"Using cached ISO '{fileName}' to create VM...";
            }

            var preset = GuestPresetCatalog.GetByIdOrDefault(entry.PresetId);
            var rec = ResourceRecommender.RecommendForHost(preset);
            var memoryMiB = entry.Id.StartsWith("alpine-", StringComparison.OrdinalIgnoreCase)
                ? Math.Min(rec.RecommendedMemoryMiB, 1024)
                : rec.RecommendedMemoryMiB;
            var vcpus = entry.Id.StartsWith("alpine-", StringComparison.OrdinalIgnoreCase)
                ? Math.Min(rec.RecommendedVcpus, 2)
                : rec.RecommendedVcpus;

            ShowcaseProgressText.Text = $"Creating VM '{entry.Name}'...";
            var card = await _viewModel.CreateVmFromWizardAsync(
                preset,
                entry.Name,
                isoPath,
                memoryMiB,
                vcpus,
                rec.RecommendedDiskGiB,
                enableExpressUnattended: false,
                unattendedUsername: "user",
                unattendedHostname: "winqemu-vm",
                transientPassword: null,
                bypassWin11Checks: true);

            card.Vm.GuestProfile.OsDisplayName = entry.Name;
            if (string.Equals(entry.Id, "alpine-virt-x86_64", StringComparison.OrdinalIgnoreCase))
            {
                card.Vm.Firmware.FirmwareType = VmFirmwareType.Bios;
                card.Vm.Firmware.VarsFilePath = null;
                card.Vm.Firmware.EnableSecureBoot = false;
                card.Vm.Security.EnableSecureBoot = false;
                card.Vm.Boot.BootOrder = ["cdrom", "disk"];

                var cdrom = card.Vm.Storage.FirstOrDefault(d => d.Media == "cdrom");
                if (cdrom is not null)
                {
                    cdrom.Bus = card.Vm.Machine.MachineType.Equals("q35", StringComparison.OrdinalIgnoreCase)
                        ? "sata"
                        : "ide";
                    cdrom.IsBootDrive = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
            {
                await _viewModel.VmStore.SaveAsync(card.Vm, card.Vm.DirectoryPath);
            }

            card.RefreshStaticSummaries();
            RefreshTopStatusBanners();
            ShowcaseProgressText.Text = $"Ready — booting '{card.Name}'...";
            await StartVmAndOpenConsoleAsync(card);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(tmpPath) && File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }

            ShowcaseProgressText.Text = $"Download & Boot failed: {ex.Message}";
            GlobalStatusText.Text = $"Download & Boot failed for '{entry.Name}': {ex.Message}";
        }
        finally
        {
            if (clickedButton is not null)
            {
                clickedButton.IsEnabled = true;
            }
            _isIsoDownloadInProgress = false;
        }
    }

    private void OnCopyDownloadUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && !string.IsNullOrWhiteSpace(url))
        {
            CopyTextToClipboard(url);
            GlobalStatusText.Text = $"Copied official OS download URL to clipboard: {url}";
        }
    }

    private async void OnOpenDownloadUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Could not open URL: {ex.Message}";
            }
        }
    }

    private async void OnBootAndScreenshotAllShowcaseVmsClick(object sender, RoutedEventArgs e)
    {
        var outDir = Path.Combine(_viewModel.Settings.IsoDownloadCacheDirectory, "VisualProofScreenshots");
        await BootAndCaptureAllShowcaseVmsAsync(outDir);
    }

    // ==================== SETTINGS & DIAGNOSTICS HANDLERS ====================

    private void PopulateSettingsAndDiagnosticsView()
    {
        SettingsStorageDirBox.Text = _viewModel.Settings.VmStorageDirectory;
        ThemeSelectorCombo.SelectedIndex = _viewModel.Settings.Theme switch
        {
            AppThemePreference.Light => 1,
            AppThemePreference.Dark => 2,
            _ => 0
        };
        ClosePolicyCombo.SelectedIndex = (int)_viewModel.Settings.CloseRunningVmPolicy;

        SettingsRuntimeSummaryText.Text = _viewModel.RuntimeInfo.HealthSummary;
        if (_viewModel.WhpxReport is { } whpx)
        {
            var cleanTitle = whpx.UserFriendlyTitle
                .Replace("✓ ", string.Empty, StringComparison.Ordinal)
                .Replace("✓", string.Empty, StringComparison.Ordinal)
                .Trim();
            SettingsWhpxInfoBar.Title = cleanTitle;
            SettingsWhpxInfoBar.Message = whpx.Explanation;
            SettingsWhpxInfoBar.Severity = _viewModel.IsWhpxWorking
                ? InfoBarSeverity.Success
                : (whpx.CanOfferElevatedEnable ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
        }
        else
        {
            SettingsWhpxInfoBar.Title = "WHPX status not yet probed";
            SettingsWhpxInfoBar.Message = "Select Re-Probe Runtime to inspect QEMU targets and Windows Hypervisor Platform support.";
            SettingsWhpxInfoBar.Severity = InfoBarSeverity.Informational;
        }

        var diag = DiagnosticsReportBuilder.FormatSanitizedReport(_viewModel.BuildDiagnosticsReport());
        var score = _viewModel.BuildReadinessScoreReport();
        var sb = new StringBuilder(diag);
        sb.AppendLine();
        sb.AppendLine($"=== Readiness Score (probe-based inputs only): {score.TotalEarned} / {score.TotalMax} ===");
        foreach (var cat in score.Categories)
        {
            sb.AppendLine($"  {cat.Category,-28} {cat.EarnedPoints,2}/{cat.MaxPoints,-2}  ({cat.Evidence})");
        }
        DiagnosticsReportText.Text = sb.ToString();
    }

    private void OnThemeSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        var theme = ThemeSelectorCombo.SelectedIndex switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ApplyThemeToWindow(theme);
    }

    private void ApplyThemePreference(AppThemePreference preference)
    {
        var theme = preference switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ApplyThemeToWindow(theme);
    }

    private void ApplyThemeToWindow(ElementTheme theme)
    {
        if (Content is not FrameworkElement root)
        {
            return;
        }

        root.RequestedTheme = theme;

        var isLight = theme == ElementTheme.Light ||
                      (theme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);
        try
        {
            var titleBar = AppWindow.TitleBar;
            if (isLight)
            {
                titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 0x1A, 0x1A, 0x1A);
                titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 0x00, 0x00, 0x00);
                titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(20, 0x00, 0x00, 0x00);
                titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(255, 0x00, 0x00, 0x00);
                titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(35, 0x00, 0x00, 0x00);
                titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 0x6E, 0x6E, 0x6E);
            }
            else
            {
                titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(40, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 0x99, 0x99, 0x99);
            }
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }
        catch
        {
        }
    }

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var previousStorageDir = _viewModel.Settings.VmStorageDirectory;
        var newStorageDir = string.IsNullOrWhiteSpace(SettingsStorageDirBox.Text)
            ? previousStorageDir
            : SettingsStorageDirBox.Text.Trim();

        string normalizedPrevious;
        string normalizedNew;
        try
        {
            normalizedPrevious = Path.GetFullPath(previousStorageDir);
            normalizedNew = Path.GetFullPath(newStorageDir);
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Invalid VM storage directory '{newStorageDir}': {ex.Message}";
            return;
        }

        if (!string.Equals(normalizedPrevious, normalizedNew, StringComparison.OrdinalIgnoreCase))
        {
            if (_viewModel.ProcessManager.ActiveSessions.Any(s => s.StateMachine.IsActiveProcessState))
            {
                GlobalStatusText.Text = "Stop running VMs before relocating the default VM storage directory (§46).";
                return;
            }

            try
            {
                Directory.CreateDirectory(normalizedNew);
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Cannot create VM storage directory '{normalizedNew}': {ex.Message}";
                return;
            }

            var movedVms = new List<VirtualMachine>();
            foreach (var card in _viewModel.AllVms.ToList())
            {
                if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath) && Directory.Exists(card.Vm.DirectoryPath))
                {
                    try
                    {
                        // Reload from disk: moving a base VM rewrites dependent
                        // clone configs, so the in-memory card may be stale and
                        // would otherwise save an old backing path again.
                        var freshVm = await _viewModel.VmStore.LoadAsync(card.Vm.DirectoryPath!);
                        await _viewModel.VmStore.MoveVmDirectoryAsync(freshVm, normalizedNew);
                        movedVms.Add(freshVm);
                    }
                    catch (Exception ex)
                    {
                        // Roll back in reverse order (dependents before bases).
                        for (var m = movedVms.Count - 1; m >= 0; m--)
                        {
                            try
                            {
                                await _viewModel.VmStore.MoveVmDirectoryAsync(movedVms[m], normalizedPrevious);
                            }
                            catch
                            {
                            }
                        }

                        await _viewModel.ReloadVmLibraryAsync();
                        GlobalStatusText.Text = $"Failed to move '{card.Name}' to '{normalizedNew}' (rolled back {movedVms.Count} moved VM(s)): {ex.Message}";
                        return;
                    }
                }
            }

            _viewModel.Settings.VmStorageDirectory = normalizedNew;
            await _viewModel.ReloadVmLibraryAsync();
        }

        _viewModel.Settings.Theme = ThemeSelectorCombo.SelectedIndex switch
        {
            1 => AppThemePreference.Light,
            2 => AppThemePreference.Dark,
            _ => AppThemePreference.System
        };
        _viewModel.Settings.CloseRunningVmPolicy = (RunningVmClosePolicy)Math.Clamp(ClosePolicyCombo.SelectedIndex, 0, 3);
        await _viewModel.SettingsStore.SaveAsync(_viewModel.Settings);
        PopulateSettingsAndDiagnosticsView();
        GlobalStatusText.Text = "Saved application settings.";
    }

    private async void OnReprobeRuntimeClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshRuntimeAndAccelerationAsync();
        RefreshTopStatusBanners();
        PopulateSettingsAndDiagnosticsView();
        GlobalStatusText.Text = "Re-probed QEMU runtime and WHPX acceleration capabilities.";
    }

    private async void OnInstallManagedQemuClick(object sender, RoutedEventArgs e)
    {
        InstallManagedQemuBtn.IsEnabled = false;
        try
        {
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    GlobalStatusText.Text = $"Managed QEMU Installer: {p.Status} ({p.Percent:0.0}%)";
                    SettingsRuntimeSummaryText.Text = $"{p.Status} ({p.Percent:0.0}%)";
                });
            });

            var rt = await _viewModel.InstallManagedQemuRuntimeAsync(progress);
            RefreshTopStatusBanners();
            PopulateSettingsAndDiagnosticsView();
            GlobalStatusText.Text = rt.IsAvailable
                ? $"Installed managed QEMU runtime ({rt.VersionString}) to {rt.DirectoryPath}."
                : $"Managed QEMU download finished; verify binaries in {rt.DirectoryPath}.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Managed QEMU installation failed: {ex.Message}";
        }
        finally
        {
            InstallManagedQemuBtn.IsEnabled = true;
        }
    }

    private void OnEnableWhpxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var psi = WhpxDetector.CreateElevatedEnableWhpxProcessStartInfo();
            Process.Start(psi);
            GlobalStatusText.Text = "Requested elevated DISM command to enable Windows Hypervisor Platform. A Windows restart may be required.";
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Elevation cancelled or failed: {ex.Message}";
        }
    }

    private void OnCopyDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(DiagnosticsReportText.Text);
        GlobalStatusText.Text = "Copied sanitized diagnostics report to clipboard.";
    }

    private async void OnImportDiskOrPackageClick(object sender, RoutedEventArgs e)
    {
        var file = await PickSingleFileAsync([".qvm", ".qcow2", ".raw", ".vhdx", ".vmdk"]);
        if (file is null) return;

        if (file.Path.EndsWith(".qvm", StringComparison.OrdinalIgnoreCase))
        {
            await ImportPortablePackageWithApprovalAsync(file.Path);
        }
        else
        {
            var preset = GuestPresetCatalog.GetByIdOrDefault("generic-x86_64");
            var card = await _viewModel.CreateVmFromWizardAsync(
                preset,
                Path.GetFileNameWithoutExtension(file.Name),
                null,
                4096,
                4,
                32,
                false,
                "user",
                "vm",
                null,
                false);
            var diskDevice = card.Vm.Storage[0];
            if (_viewModel.RuntimeInfo.QemuImgPath is not null && File.Exists(_viewModel.RuntimeInfo.QemuImgPath))
            {
                var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
                await qemuImg.ConvertAsync(file.Path, diskDevice.Path, "qcow2");
                diskDevice.Format = "qcow2";
                var info = await qemuImg.InspectAsync(diskDevice.Path);
                if (info.VirtualSizeBytes > 0)
                {
                    diskDevice.VirtualSizeBytes = info.VirtualSizeBytes;
                }
            }
            else
            {
                var ext = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
                var targetPath = Path.ChangeExtension(diskDevice.Path, string.IsNullOrEmpty(ext) ? "img" : ext);
                File.Copy(file.Path, targetPath, overwrite: true);
                diskDevice.Path = targetPath;
                diskDevice.Format = string.IsNullOrEmpty(ext) ? "raw" : ext;
                diskDevice.VirtualSizeBytes = new FileInfo(targetPath).Length;
            }

            if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
            {
                await _viewModel.VmStore.SaveAsync(card.Vm, card.Vm.DirectoryPath);
            }
            card.RefreshStaticSummaries();
            GlobalStatusText.Text = $"Imported disk image '{file.Name}' into new VM '{card.Name}'.";
        }
    }

    private async Task<VirtualMachine?> ImportPortablePackageWithApprovalAsync(string qvmPath)
    {
        try
        {
            var vm = await _viewModel.VmStore.ImportPortablePackageAsync(
                qvmPath,
                _viewModel.Settings.VmStorageDirectory,
                allowExternalHostPathsAndRawArgs: false);
            await _viewModel.ReloadVmLibraryAsync();
            GlobalStatusText.Text = $"Imported portable VM '{vm.Identity.Name}'.";
            return vm;
        }
        catch (System.Security.SecurityException secEx)
        {
            if (Content?.XamlRoot is null)
            {
                GlobalStatusText.Text = $"Import blocked: {secEx.Message}";
                return null;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "Approve Imported VM Configuration (§58)",
                Content = $"{secEx.Message}\n\nDo you want to approve these raw QEMU arguments / external paths and continue importing?",
                PrimaryButtonText = "Approve & Import",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };

            var decision = await dialog.ShowAsync();
            if (decision != ContentDialogResult.Primary)
            {
                GlobalStatusText.Text = "Portable VM import cancelled by user.";
                return null;
            }

            try
            {
                var approvedVm = await _viewModel.VmStore.ImportPortablePackageAsync(
                    qvmPath,
                    _viewModel.Settings.VmStorageDirectory,
                    allowExternalHostPathsAndRawArgs: true);
                await _viewModel.ReloadVmLibraryAsync();
                GlobalStatusText.Text = $"Imported portable VM '{approvedVm.Identity.Name}' with user approval.";
                return approvedVm;
            }
            catch (Exception ex)
            {
                GlobalStatusText.Text = $"Import failed: {ex.Message}";
                return null;
            }
        }
        catch (Exception ex)
        {
            GlobalStatusText.Text = $"Import failed: {ex.Message}";
            return null;
        }
    }

    private void OnMetricsTimerTick(object? sender, object e)
    {
        UpdateSerialConsoleConnectionText();
        if (_activeConsoleSession is not null && _activeConsoleSession.StateMachine.IsActiveProcessState)
        {
            var m = _activeConsoleSession.SampleHostMetrics();
            var frames = _embeddedVncClient?.FramesReceived ?? 0;
            ConsoleFooterMetricsText.Text =
                $"Configured Guest RAM: {m.ConfiguredGuestMemoryMiB} MiB · Host Working Set: {m.HostWorkingSetBytes / (1024 * 1024)} MiB · Host CPU: {m.HostCpuUsagePercent:0.0}% · VNC Frames: {frames}";
        }
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        var runningSessions = _viewModel.ProcessManager.ActiveSessions
            .Where(s => s.StateMachine.IsActiveProcessState)
            .ToList();
        if (runningSessions.Count == 0 || _allowCloseConfirmed)
        {
            return;
        }

        // Enforce deliberate close policy when VMs are running (§42)
        args.Cancel = true;
        var policy = _viewModel.Settings.CloseRunningVmPolicy;

        if (policy == RunningVmClosePolicy.KeepRunning)
        {
            foreach (var s in runningSessions)
            {
                s.PreserveLockFileForKeepRunningOnExit();
            }
            _allowCloseConfirmed = true;
            Close();
            return;
        }

        if (policy == RunningVmClosePolicy.GracefulShutdown)
        {
            await GracefullyStopRunningSessionsWithTimeoutAsync(runningSessions, TimeSpan.FromSeconds(8));
            _allowCloseConfirmed = true;
            Close();
            return;
        }

        if (policy == RunningVmClosePolicy.ForceStop)
        {
            var allStopped = true;
            foreach (var s in runningSessions)
            {
                try { await s.ForceStopAsync(); }
                catch (Exception ex) { allStopped = false; Debug.WriteLine($"Force stop during close failed: {ex.Message}"); }
            }

            if (!allStopped)
            {
                // A surviving QEMU must not be released by the Closed-handler
                // disposal; keep the window open so the user can retry.
                GlobalStatusText.Text = "Some virtual machines could not be stopped; the window was left open. Retry, or close with 'Keep Running'.";
                return;
            }

            _allowCloseConfirmed = true;
            Close();
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"{runningSessions.Count} virtual machine(s) are still running.",
            Content = "Choose whether to shut down running VMs gracefully, keep them running in the background, or cancel closing.",
            PrimaryButtonText = "Shut Down & Exit",
            SecondaryButtonText = "Keep Running & Exit",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await GracefullyStopRunningSessionsWithTimeoutAsync(runningSessions, TimeSpan.FromSeconds(8));
            if (runningSessions.Any(s => s.StateMachine.IsActiveProcessState))
            {
                GlobalStatusText.Text = "Some virtual machines did not stop; the window was left open. Retry, or close with 'Keep Running'.";
                return;
            }

            _allowCloseConfirmed = true;
            Close();
        }
        else if (result == ContentDialogResult.Secondary)
        {
            foreach (var s in runningSessions)
            {
                s.PreserveLockFileForKeepRunningOnExit();
            }
            _allowCloseConfirmed = true;
            Close();
        }
    }

    private static async Task GracefullyStopRunningSessionsWithTimeoutAsync(
        IReadOnlyList<ManagedVmSession> sessions,
        TimeSpan timeout)
    {
        foreach (var s in sessions)
        {
            try
            {
                await s.ShutDownGracefullyAsync();
            }
            catch
            {
            }
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline &&
               sessions.Any(s => s.StateMachine.IsActiveProcessState))
        {
            await Task.Delay(200);
        }

        foreach (var s in sessions.Where(s => s.StateMachine.IsActiveProcessState))
        {
            try
            {
                await s.ForceStopAsync();
            }
            catch
            {
            }
        }
    }

    // ==================== AUTOMATED SELF-HOSTILE VISUAL & MULTI-ARCH VM QA TOUR ====================

    public async Task ExecuteAutomatedVisualAndFunctionalQaTourAsync(string outputDir)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            await Task.Delay(1200);

            // 1. Capture Main Library View (Dark Mode, Wide 1380x880)
            ApplyThemeToWindow(ElementTheme.Dark);
            SwitchActiveView(LibraryViewPanel);
            await Task.Delay(600);
            CaptureWindowScreenshot(Path.Combine(outputDir, "01-library-dark-wide.png"));

            // 2. Capture Main Library View (Light Mode)
            ApplyThemeToWindow(ElementTheme.Light);
            await Task.Delay(600);
            CaptureWindowScreenshot(Path.Combine(outputDir, "02-library-light-wide.png"));

            // Restore Dark Mode
            ApplyThemeToWindow(ElementTheme.Dark);
            await Task.Delay(400);

            // 3. Capture Narrow Snapped Layout (Windows 11 1/3 Snap width: 520x840) (§62, §63, §74)
            AppWindow.Resize(new Windows.Graphics.SizeInt32(520, 840));
            await Task.Delay(600);
            CaptureWindowScreenshot(Path.Combine(outputDir, "03-library-snapped-narrow.png"));

            // Restore Wide Layout (1420x900)
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1420, 900));
            await Task.Delay(500);

            // 4. Capture Express New VM Wizard View
            SwitchActiveView(WizardViewPanel);
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "04-express-new-vm-wizard.png"));

            // 5. Capture Advanced Hardware Editor View + Generated Command
            if (_viewModel.SelectedVm is not null)
            {
                LoadVmIntoHardwareEditor(_viewModel.SelectedVm);
            }
            SwitchActiveView(HardwareViewPanel);
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "05-advanced-hardware-editor.png"));

            // 6. Capture Snapshots & Cloning View (after creating a real QCOW2 snapshot!)
            SwitchActiveView(SnapshotsViewPanel);
            if (_viewModel.SelectedVm is { } firstVm && _viewModel.RuntimeInfo.QemuImgPath is not null)
            {
                try
                {
                    var qemuImg = new QemuImgClient(_viewModel.RuntimeInfo.QemuImgPath);
                    await _viewModel.SnapshotManager.CreateSnapshotAsync(
                        firstVm.Vm,
                        "Clean Baseline Installation",
                        "Verified QCOW2 snapshot before system updates",
                        qemuImg);
                }
                catch { }
                await RefreshSnapshotsAndCloneViewAsync(firstVm);
            }
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "06-snapshots-and-cloning.png"));

            // 7. Capture Multi-Arch Lab & OS Downloads View
            PopulateOsDownloadsView();
            SwitchActiveView(DownloadsViewPanel);
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "07-multiarch-lab-and-downloads.png"));

            // 8. Capture Settings & Diagnostics View (readiness diagnostics & WHPX status)
            PopulateSettingsAndDiagnosticsView();
            SwitchActiveView(SettingsViewPanel);
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "08-settings-and-diagnostics.png"));

            // 9. Boot and capture screenshots of all 9 multi-arch VMs (Linux, FreeBSD, Windows, macOS across x86_64, i386, aarch64, riscv64, ppc64)!
            await BootAndCaptureAllShowcaseVmsAsync(outputDir);

            // Return to Home Library
            SwitchActiveView(LibraryViewPanel);
            await Task.Delay(500);
            CaptureWindowScreenshot(Path.Combine(outputDir, "18-library-after-multiarch-verification.png"));

            await File.WriteAllTextAsync(Path.Combine(outputDir, "qa-tour-complete.txt"), "SUCCESS");
        }
        catch (Exception ex)
        {
            try
            {
                await File.WriteAllTextAsync(Path.Combine(outputDir, "qa-tour-error.txt"), ex.ToString());
            }
            catch { }
        }
        finally
        {
            // Issue #44: restore the theme saved before the tour forced
            // Dark/Light captures, before closing.
            if (_qaTourSavedTheme is { } savedTheme)
            {
                ApplyThemePreference(savedTheme);
                _qaTourSavedTheme = null;
            }

            _allowCloseConfirmed = true;
            Close();
        }
    }

    private async Task BootAndCaptureAllShowcaseVmsAsync(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var cards = (await _viewModel.ProvisionMultiArchShowcaseVmsAsync()).ToList();

        var previousDrawerOpen = ToggleDevDrawerBtn.IsChecked == true;
        SetDevDrawerOpen(true);

        var index = 9;

        try
        {
            foreach (var card in cards)
            {
                var wasAlreadyRunning = card.IsRunningOrPaused;
                ShowcaseProgressText.Text = $"Booting {card.Name} ({card.ArchitectureBadge})...";
                if (!wasAlreadyRunning)
                {
                    await StartVmAndOpenConsoleAsync(card);
                }
                else
                {
                    await AttachEmbeddedConsoleToCardAsync(card);
                }

                // Wait for firmware + bootloader/OS to render onto the VNC framebuffer
                if (card.Vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64)
                {
                    var shellWaitMs = card.Vm.Architecture == VmArchitecture.Riscv64 ? 8500 : 5800;
                    await Task.Delay(shellWaitMs);
                    // Skip the 5-second UEFI Shell startup.nsh countdown immediately
                    if (_activeConsoleSession is not null)
                    {
                        await _activeConsoleSession.SendSerialInputAsync("\r\n");
                    }
                    if (_embeddedVncClient is not null)
                    {
                        await _embeddedVncClient.SendKeyEventAsync(0xFF0Du, isDown: true);
                        await _embeddedVncClient.SendKeyEventAsync(0xFF0Du, isDown: false);
                    }
                    await Task.Delay(2500);
                }
                else if (card.Vm.Architecture == VmArchitecture.Ppc64)
                {
                    await Task.Delay(3000);
                    if (_embeddedVncClient is not null)
                    {
                        await _embeddedVncClient.SendAsciiTextAsync("dev /cpus/PowerPC,970fx .properties\n");
                    }
                    await Task.Delay(1800);
                }
                else
                {
                    await Task.Delay(2500);
                }

                var slug = VmConfigurationStore.SanitizeFolderName(card.Name, card.Id)
                    .ToLowerInvariant()
                    .Replace(' ', '-');

                // Save direct VNC guest framebuffer PNG
                if (_embeddedVncClient is not null)
                {
                    var pixels = _embeddedVncClient.SnapshotCurrentFramebuffer(out var w, out var h);
                    if (w > 0 && h > 0)
                    {
                        var fbPngPath = Path.Combine(outputDir, $"{index:00}-framebuffer-{slug}.png");
                        FastFramebufferPresenter.SaveBgraAsPng(fbPngPath, pixels, w, h);
                        card.ScreenshotPath = fbPngPath;
                    }
                }

                // Also execute live `query-status` in the QMP Inspector so the drawer shows live QMP JSON!
                if (_activeConsoleSession is not null && _activeConsoleSession.Qmp.IsConnected)
                {
                    try
                    {
                        var qmpJson = await _activeConsoleSession.Qmp.ExecuteInspectorCommandAsync("query-status", false);
                        QmpInspectorOutputText.Text = $"> query-status\n{qmpJson}";
                    }
                    catch { }
                }

                await Task.Delay(350);

                // Capture the entire WinUI 3 application window showing the embedded guest display + Serial Console + QMP Inspector!
                var appWindowShotPath = Path.Combine(outputDir, $"{index:00}-app-window-{slug}.png");
                CaptureWindowScreenshot(appWindowShotPath);

                // Stop only VMs started by this capture run before moving to the next architecture
                if (!wasAlreadyRunning)
                {
                    var session = _viewModel.ProcessManager.GetSession(card.Id);
                    if (session is not null)
                    {
                        await session.ForceStopAsync();
                        card.State = VmState.Stopped;
                        RefreshTopStatusBanners();
                    }
                }

                index++;
            }
        }
        finally
        {
            SetDevDrawerOpen(previousDrawerOpen);
        }
    }

    public void CaptureWindowScreenshot(string filePath)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero) return;

            SetForegroundWindow(hwnd);
            if (!GetWindowRect(hwnd, out var rect)) return;

            var width = Math.Max(1, rect.Right - rect.Left);
            var height = Math.Max(1, rect.Bottom - rect.Top);

            var screenDc = IntPtr.Zero;
            var memDc = IntPtr.Zero;
            var hBitmap = IntPtr.Zero;
            var oldObj = IntPtr.Zero;

            try
            {
                screenDc = GetDC(IntPtr.Zero);
                memDc = CreateCompatibleDC(screenDc);

                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                };

                hBitmap = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, IntPtr.Zero, 0);
                if (hBitmap != IntPtr.Zero && bitsPtr != IntPtr.Zero)
                {
                    oldObj = SelectObject(memDc, hBitmap);

                    // PW_RENDERFULLCONTENT (2) captures DirectComposition / WinUI 3 surfaces accurately
                    var ok = PrintWindow(hwnd, memDc, 2);
                    if (!ok)
                    {
                        BitBlt(memDc, 0, 0, width, height, screenDc, rect.Left, rect.Top, 0x00CC0020 /* SRCCOPY */);
                    }

                    var byteLen = width * height * 4;
                    var pixels = new byte[byteLen];
                    Marshal.Copy(bitsPtr, pixels, 0, byteLen);
                    // Ensure opaque alpha on any GDI surface pixels where alpha was left 0
                    for (var i = 3; i < byteLen; i += 4)
                    {
                        pixels[i] = 255;
                    }

                    FastFramebufferPresenter.SaveBgraAsPng(filePath, pixels, width, height);
                }
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                {
                    SelectObject(memDc, oldObj);
                }
                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                }
                if (memDc != IntPtr.Zero)
                {
                    DeleteDC(memDc);
                }
                if (screenDc != IntPtr.Zero)
                {
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }
        catch
        {
        }
    }

    private async Task<StorageFile?> PickSingleFileAsync(IReadOnlyList<string> extensions)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            foreach (var ext in extensions)
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            return await picker.PickSingleFileAsync();
        }
        catch
        {
            return null;
        }
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text ?? string.Empty);
            Clipboard.SetContent(pkg);
        }
        catch
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);
}
