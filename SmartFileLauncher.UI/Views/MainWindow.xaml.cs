using System.Diagnostics;
using System.Windows.Threading;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Text.Json;
using System.IO;
using SmartFileLauncher.Core.Application.Connectivity;
using SmartFileLauncher.Core.Application.Files;
using SmartFileLauncher.Core.Application.Indexing;
using SmartFileLauncher.Core.Application.Refresh;
using SmartFileLauncher.Core.Application.Search;
using SmartFileLauncher.Core.Application.Settings;
using SmartFileLauncher.Core.Diagnostics;
using SmartFileLauncher.Core.Filtering;
using SmartFileLauncher.Core.Search;
using SmartFileLauncher.Core.Services;
using SmartFileLauncher.Core.Models;
using SmartFileLauncher.UI.Services;
using SmartFileLauncher.UI.ViewModels;

namespace SmartFileLauncher.UI.Views;

public partial class MainWindow : Window {
    private readonly MainWindowViewModel _viewModel;
    private readonly ISettingsApplicationService _settingsApplication;
    private readonly IIndexMaintenanceService _indexMaintenance;
    private readonly IIndexLifecycleService _indexLifecycle;
    private readonly IIndexedLocationProvider _indexedLocations;
    private readonly ISearchApplicationService _searchService;
    private readonly ISearchDiagnosticsService _searchDiagnostics;
    private readonly IThumbnailService _thumbnailService;
    private readonly IFolderNavigationService _folderNavigation;
    private readonly IConnectivityMonitor _connectivityMonitor;
    private readonly IFileOperationService _fileOperations;
    private readonly Action<string>? _recordFolderOpened;
    private readonly IApplicationShellService _shellService;
    private readonly ApplicationLog _applicationLog;
    private string _desktopPath {
        get => _viewModel.DesktopPath;
        set => _viewModel.DesktopPath = value;
    }
    private string? _currentFolderPath {
        get => _viewModel.CurrentFolderPath;
        set => _viewModel.CurrentFolderPath = value;
    }
    private List<string> _indexedRootPaths {
        get => _viewModel.IndexedRootPaths;
        set => _viewModel.IndexedRootPaths = value;
    }
    private ObservableCollection<DesktopIconViewModel> _desktopIcons =>
        _viewModel.DesktopIcons;
    private ObservableCollection<SearchResultViewModel> _searchResults =>
        _viewModel.SearchResults;
    private bool _isIndexed {
        get => _viewModel.IsIndexed;
        set => _viewModel.IsIndexed = value;
    }
    private bool _isNaturalLanguageMode {
        get => _viewModel.IsNaturalLanguageMode;
        set => _viewModel.IsNaturalLanguageMode = value;
    }
    private bool _isGridViewMode {
        get => _viewModel.IsGridViewMode;
        set => _viewModel.IsGridViewMode = value;
    }
    private System.Threading.Timer? _fileChangeDebounceTimer;
    private readonly object _fileChangeTimerLock = new();
    private readonly RefreshCoalescer _fileChangeRefresh = new();
    private const int FILE_CHANGE_DEBOUNCE_MS = 1000;
    private static readonly TimeSpan AiInputDelay = TimeSpan.FromMilliseconds(600);
    internal TimeProvider SearchTimeProvider { get; set; } = TimeProvider.System;
    private SearchOperation? _currentSearch;
    private TaskCompletionSource? _searchTextFrame;
    private readonly DispatcherTimer _fileSearchIndicatorDelay = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(120) };
    private SearchRequest? _completedSearchRequest;
    private SearchOutcome? _completedSearchOutcome;
    private SearchRequest? _refreshSearchRequest;
    private int _searchRefreshRequested;
    private readonly SemaphoreSlim _searchWorkGate = new(1, 1);
    private readonly SemaphoreSlim _searchThumbnailWorkGate = new(2, 2);
    private CancellationTokenSource? _folderLoadCancellation;
    private ThumbnailViewportScheduler? _thumbnailViewport;
    private readonly System.Windows.Threading.DispatcherTimer _viewportDebounce = new();
    private readonly System.Windows.Threading.DispatcherTimer _thumbnailIdleRelease = new();
    private readonly DispatcherTimer _indexProgressTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _indexProgressClock = new();
    private long _indexProgressStartedTimestamp;
    private IndexProgress? _latestIndexProgress;
    private string? _lastIndexPhase;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private long _searchVersion;
    private volatile bool _isPreparedForShutdown;
    private string _lastSearchQuery {
        get => _viewModel.LastSearchQuery;
        set => _viewModel.LastSearchQuery = value;
    }
    private string? _selectedItemPath {
        get => _viewModel.SelectedItemPath;
        set => _viewModel.SelectedItemPath = value;
    }
    private string? _clipboardPath {
        get => _viewModel.ClipboardPath;
        set => _viewModel.ClipboardPath = value;
    }
    private bool _isCutOperation {
        get => _viewModel.IsCutOperation;
        set => _viewModel.IsCutOperation = value;
    }
    private string? _hoveredItemPath {
        get => _viewModel.HoveredItemPath;
        set => _viewModel.HoveredItemPath = value;
    }
    private DesktopIconViewModel? _hoveredItem {
        get => _viewModel.HoveredItem;
        set => _viewModel.HoveredItem = value;
    }
    private DesktopIconViewModel? _cutItem {
        get => _viewModel.CutItem;
        set => _viewModel.CutItem = value;
    }
    private const int THUMBNAIL_SIZE = 128;
    
    private AppSettings _appSettings;
    
    public MainWindow(
        MainWindowViewModel viewModel,
        AppSettings appSettings,
        ISettingsApplicationService settingsApplication,
        IIndexMaintenanceService indexMaintenance,
        IIndexLifecycleService indexLifecycle,
        IIndexedLocationProvider indexedLocations,
        ISearchApplicationService searchService,
        ISearchDiagnosticsService searchDiagnostics,
        IThumbnailService thumbnailService,
        IFolderNavigationService folderNavigation,
        IConnectivityMonitor connectivityMonitor,
        IFileOperationService fileOperations,
        IApplicationShellService shellService,
        ApplicationLog applicationLog,
        ApplicationStartupOptions startupOptions,
        MeasurementRunLayout? measurementRun,
        Action<string>? recordFolderOpened = null,
        IStartMenuShell? startMenuShell = null,
        string? folderSortsPath = null) {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        UiAnimationSettings.Current.Apply(_appSettings.AnimationsEnabled);
        _settingsApplication = settingsApplication ?? throw new ArgumentNullException(nameof(settingsApplication));
        _indexMaintenance = indexMaintenance ?? throw new ArgumentNullException(nameof(indexMaintenance));
        _indexLifecycle = indexLifecycle ?? throw new ArgumentNullException(nameof(indexLifecycle));
        _indexedLocations = indexedLocations ?? throw new ArgumentNullException(nameof(indexedLocations));
        _searchService = searchService ?? throw new ArgumentNullException(nameof(searchService));
        _searchDiagnostics = searchDiagnostics ?? throw new ArgumentNullException(nameof(searchDiagnostics));
        _thumbnailService = thumbnailService ?? throw new ArgumentNullException(nameof(thumbnailService));
        _folderNavigation = folderNavigation ?? throw new ArgumentNullException(nameof(folderNavigation));
        _connectivityMonitor = connectivityMonitor ?? throw new ArgumentNullException(nameof(connectivityMonitor));
        _fileOperations = fileOperations ?? throw new ArgumentNullException(nameof(fileOperations));
        _recordFolderOpened = recordFolderOpened;
        _shellService = shellService ?? throw new ArgumentNullException(nameof(shellService));
        _applicationLog = applicationLog ?? throw new ArgumentNullException(nameof(applicationLog));
        _startupOptions = startupOptions ?? throw new ArgumentNullException(nameof(startupOptions));
        _measurementRun = measurementRun;
        _folderViews = new FolderViewMemory(
            folderSortsPath == null ? null : new FolderSortStore(folderSortsPath, Log));

        DataContext = _viewModel;
        InitializeComponent();
        InitializeStartMenu(startMenuShell);
        InitializeFileTransfers();
        System.ComponentModel.PropertyChangedEventManager.AddHandler(
            UiAnimationSettings.Current, HandleAnimationSettingChanged, nameof(UiAnimationSettings.Enabled));
        TrackMoreOptionsMenuState();
        DesktopIcons.ItemsSource = _desktopRows;
        _desktopIcons.CollectionChanged += (_, _) => QueueDesktopRowsRebuild();
        _folderLoadingDelay.Tick += (_, _) => ShowFolderLoadingBarNow();
        _fileSearchIndicatorDelay.Tick += (_, _) => {
            _fileSearchIndicatorDelay.Stop();
            if (_currentSearch is { } running && !_isPreparedForShutdown)
                PresentFileSearch(_lastSearchQuery, true, running.UpdateLatency, waiting: true);
        };
        _indexProgressTimer.Tick += (_, _) => UpdateIndexProgressText();

        _indexLifecycle.ProgressChanged += HandleIndexProgress;
        _indexLifecycle.Error += HandleIndexError;
        _indexLifecycle.Notice += HandleIndexNotice;
        if (_indexLifecycle is IIndexHealthSource healthSource) healthSource.HealthChanged += HandleIndexHealth;
        _indexLifecycle.FileChanged += HandleFileSystemChange;
        _indexLifecycle.ReconciliationProgressChanged += HandleReconciliationProgress;
        _indexLifecycle.ReconciliationStateChanged += HandleReconciliationStateChanged;
        _shellService.ToggleRequested += HandleShellToggleRequested;
        _shellService.ShowRequested += HandleShellShowRequested;
        _shellService.SettingsRequested += HandleShellSettingsRequested;
        _shellService.ExitRequested += HandleShellExitRequested;
        SourceInitialized += HandleSourceInitialized;
        
        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.TextChanged += (_, __) => SearchHints.Visibility =
            string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.PreviewKeyDown += SearchBox_PreviewKeyDown;
        SearchBox.KeyDown += SearchBox_KeyDown;
        SearchBox.LostKeyboardFocus += (_, _) => CompleteSearchTextFrame();
        ResultsList.MouseDoubleClick += (_, __) => OpenSelected();
        InitializeSearchPaging();
        InitializeSearchGrid();
        InitializeFolderKeyboard();
        ConsoleToggleButton.Click += (_, __) => ToggleDiagnosticsWindow();
        InitializeDiagnostics();
        NaturalLanguageToggle.Checked += (_, __) => EnableNaturalLanguageMode();
        NaturalLanguageToggle.Unchecked += (_, __) => DisableNaturalLanguageMode();
        
        Log("=== OmniSpot Başlatıldı ===");
        Log("OmniSpot: Hafif Basit Masaüstü ve Tarayıcı");
        
        Closing += MainWindow_Closing;
        
        ApplyDefaultSettings();
        LoadAiEffortSelection();
        
        InitializeThumbnailViewport();
        InitializeFilters();
        InitializeNavigation();
        InitializeSearchScope();
        InitializeMarquee();
        InitializeBatchCommands();
        InitializeToast();
        InitializeSearchRefreshPace();
        InitializeNameEditing();
        InitializeTabs();
        InitializeShelf();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e) {
        Loaded -= MainWindow_Loaded;

        try {
            await Task.WhenAll(InitializeAsync(), InitializeConnectivityAsync());
        } catch (OperationCanceledException)
            when (_lifetimeCancellation.IsCancellationRequested) {
        }
    }
    
    private void ApplyDefaultSettings() {
        if (_appSettings.NaturalLanguageModeEnabled) {
            NaturalLanguageToggle.IsChecked = true;
        }
        if (_appSettings.GridViewEnabled) {
            EnableGridView();
        } else {
            ApplyDesktopLayout();
        }
        if (_appSettings.StartMinimized) {
            WindowState = WindowState.Minimized;
            if (_appSettings.MinimizeToTrayOnClose) {
                Hide();
            }
        }
    }
    
    private void HandleSourceInitialized(object? sender, EventArgs e) {
        _shellService.Initialize(this, _appSettings);
        StartFileClipboardListener();
        ApplyWindowCorners();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void ApplyWindowCorners() {
        if (Environment.OSVersion.Version.Build < 22000) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var preference = 2;
        DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
    }

    private void ShowPanel(FrameworkElement panel, bool animate = true) {
        if (panel.Visibility == Visibility.Visible) return;
        panel.Visibility = Visibility.Visible;
        if (animate && panel != ResultsContainer) {
            AnimatePanel(panel, 0, 6, 0);
        } else {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;
            panel.RenderTransform = null;
        }
    }

    private void HandleShellToggleRequested() {
        Dispatcher.Invoke(() => {
            if (WindowState == WindowState.Minimized || !IsVisible || !IsActive) {
                ShowAndActivate();
            } else {
                MinimizeToTray();
            }
        });
    }

    private void HandleShellShowRequested() {
        Dispatcher.Invoke(ShowAndActivate);
    }

    private void HandleShellSettingsRequested() {
        Dispatcher.Invoke(() => OpenSettings());
    }

    private void HandleShellExitRequested() {
        Dispatcher.Invoke(ForceExit);
    }
    internal void ShowAndActivate() {
        var wasHidden = !IsVisible || WindowState == WindowState.Minimized;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (wasHidden) {
            if (Animate) Shell.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1,
                TimeSpan.FromMilliseconds(120)));
        }
        Activate();
        SearchBox.Focus();
        SearchBox.SelectAll();
        Log("🔔 OmniSpot uyandırıldı");
    }
    
    private void MinimizeToTray() {
        if (_appSettings.MinimizeToTrayOnClose) {
            Hide();
        } else {
            WindowState = WindowState.Minimized;
        }
    }
    
    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e) {
        if (_appSettings.MinimizeToTrayOnClose) {
            e.Cancel = true;
            MinimizeToTray();
            Log("📌 OmniSpot system tray'e küçültüldü");
        }
    }
    
    private void OpenSettings(bool showIndexing = false) {
        _shellService.SuspendHotkey();
        
        var settingsWindow = new SettingsWindow(
            _appSettings,
            _settingsApplication,
            _indexMaintenance,
            Log,
            () => _thumbnailService.GetDiagnostics().DecodedBytes);
        settingsWindow.Owner = this;
        settingsWindow.SettingsChanged += OnSettingsChanged;
        settingsWindow.IndexRebuildRequested += OnIndexRebuildRequested;
        settingsWindow.RestartRequested += OnRestartRequested;
        if (showIndexing) settingsWindow.FocusIndexingSettings();
        settingsWindow.ShowDialog();
        
        if (!_isPreparedForShutdown) {
            _shellService.ApplyHotkey(_appSettings);
        }
    }
    
    internal event EventHandler<AppSettings>? SettingsApplied;

    private void OnSettingsChanged(object? sender, AppSettings newSettings) {
        _appSettings = newSettings;
        UiAnimationSettings.Current.Apply(newSettings.AnimationsEnabled);
        LoadAiEffortSelection();
        ApplyThumbnailSettings();
        ApplyPinnedApplications();
        SettingsApplied?.Invoke(this, newSettings);
        Log("⚙️ Ayarlar güncellendi");
    }

    private void OnIndexRebuildRequested(object? sender, EventArgs e) {
        ForceExit();
    }

    private void OnRestartRequested(object? sender, EventArgs e) {
        ForceExit();
    }
    
    internal void ForceExit() {
        PrepareForShutdown();
        System.Windows.Application.Current.Shutdown();
    }

    internal void PrepareForShutdown() {
        if (_isPreparedForShutdown) return;
        _isPreparedForShutdown = true;
        CompleteSearchTextFrame();
        StopStartMenu();
        _indexProgressTimer.Stop();
        _indexProgressClock.Stop();

        RecordMeasurementEvent("kapanış başladı");

        _lifetimeCancellation.Cancel();
        ShutdownThumbnailPolicy();
        StopFileClipboardListener();
        _viewportDebounce.Stop();
        _thumbnailIdleRelease.Stop();
        _thumbnailViewport?.Cancel();
        CancelCurrentSearch();
        var folderCancellation = Interlocked.Exchange(
            ref _folderLoadCancellation,
            null);
        try {
            folderCancellation?.Cancel();
        } finally {
            folderCancellation?.Dispose();
        }

        ShutdownDiagnostics();
        _indexLifecycle.ProgressChanged -= HandleIndexProgress;
        _indexLifecycle.Error -= HandleIndexError;
        _indexLifecycle.Notice -= HandleIndexNotice;
        if (_indexLifecycle is IIndexHealthSource healthSource) healthSource.HealthChanged -= HandleIndexHealth;
        _indexLifecycle.FileChanged -= HandleFileSystemChange;
        _indexLifecycle.ReconciliationProgressChanged -= HandleReconciliationProgress;
        _indexLifecycle.ReconciliationStateChanged -= HandleReconciliationStateChanged;
        _connectivityMonitor.ConnectivityChanged -= HandleConnectivityChanged;
        _shellService.ToggleRequested -= HandleShellToggleRequested;
        _shellService.ShowRequested -= HandleShellShowRequested;
        _shellService.SettingsRequested -= HandleShellSettingsRequested;
        _shellService.ExitRequested -= HandleShellExitRequested;
        SourceInitialized -= HandleSourceInitialized;
        
        lock (_fileChangeTimerLock) {
            _fileChangeDebounceTimer?.Dispose();
            _fileChangeDebounceTimer = null;
        }
        Closing -= MainWindow_Closing;
    }
    
    private async Task InitializeConnectivityAsync() {
        var isConnected = await _connectivityMonitor.CheckNowAsync(
            _lifetimeCancellation.Token);
        if (_isPreparedForShutdown) return;
        UpdateAIButtonState(isConnected);
        _connectivityMonitor.ConnectivityChanged += HandleConnectivityChanged;
        _connectivityMonitor.Start();
    }

    private void HandleConnectivityChanged(bool isConnected) {
        if (_isPreparedForShutdown ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished) return;

        Dispatcher.BeginInvoke(new Action(() => {
            if (_isPreparedForShutdown) return;
            UpdateAIButtonState(isConnected);
            Log(isConnected
                ? "🌐 İnternet bağlantısı sağlandı"
                : "⚠️ İnternet bağlantısı kesildi");
        }));
    }
    
    private void UpdateAIButtonState(bool isConnected) {
        var tokenReady = _indexLifecycle.IsTokenIndexReady;
        var searchAvailable = _isIndexed && _indexHealth is not { SearchAvailable: false };
        var available = searchAvailable && isConnected && tokenReady;
        var tokensPreparing = searchAvailable && TokenIndexing.Enabled && !tokenReady;
        var catalogPreparing = SearchWaitShimmer.Visibility == Visibility.Visible;
        var preparing = catalogPreparing || (isConnected && tokensPreparing);

        NaturalLanguageToggle.IsEnabled = available;
        AiEffortButton.IsEnabled = available;
        AiWaitShimmer.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
        BackgroundIndexStatus.Visibility = tokensPreparing ? Visibility.Visible : Visibility.Collapsed;
        NaturalLanguageToggle.ToolTip = preparing ? "AI araması hazırlanıyor."
            : !isConnected ? "İnternet bağlantısı yok."
            : available ? "AI destekli doğal dil araması" : "AI araması şu anda kullanılamıyor.";

        if (!available && !catalogPreparing && _isNaturalLanguageMode) {
            NaturalLanguageToggle.IsChecked = false;
            _isNaturalLanguageMode = false;
            UpdateSearchHint();
            Log(!isConnected ? "⚠️ İnternet yok, AI modu kapatıldı"
                : TokenIndexing.Enabled ? "AI indeksi hazırlanıyor; standart arama etkin" : "AI araması geçici olarak kapalı; ad araması etkin");
        }
    }
    
    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
        if (e.ChangedButton == MouseButton.Left && WindowDragAllowed &&
            Mouse.LeftButton == MouseButtonState.Pressed) {
            this.DragMove();
        }
    }
    
    private void Log(string message) {
        _applicationLog.Write(message);
    }

    private void HandleIndexProgress(IndexProgress progress) {
        if (_isPreparedForShutdown) return;

        Dispatcher.BeginInvoke(new Action(() => {
            if (_isPreparedForShutdown) return;
            if (progress.IsBackgroundPreparation) {
                UpdateAIButtonState(_connectivityMonitor.IsConnected);
                return;
            }
            _latestIndexProgress = progress;
            if (progress.Phase is { } phase && phase != _lastIndexPhase) {
                _lastIndexPhase = phase;
                var elapsed = Stopwatch.GetElapsedTime(_indexProgressStartedTimestamp, progress.ReportedTimestamp);
                var deliveryDelay = Stopwatch.GetElapsedTime(progress.ReportedTimestamp);
                Log($"⏱️ İndeks aşaması: {phase} | {elapsed.TotalSeconds:F3} sn | UI gecikmesi {deliveryDelay.TotalMilliseconds:F0} ms");
            }
            UpdateIndexProgressText();
        }));
    }

    private void UpdateIndexProgressText() {
        if (_isPreparedForShutdown || _latestIndexProgress is not { } progress) return;
        CatalogBuildStatus.Text = IndexProgressPresentation.Format(progress, _indexProgressClock.ElapsedMilliseconds);
    }

    private static bool Animate => UiAnimationSettings.Current.Enabled;

    private void HandleAnimationSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
        if (!Animate) StopActiveAnimations();
        else {
            if (FolderLoadingBar.Visibility == Visibility.Visible) FolderLoadingBar.IsIndeterminate = true;
            if (DeltaSyncPanel.Visibility == Visibility.Visible && string.IsNullOrEmpty(DeltaSyncDetails.Text))
                DeltaSyncProgressBar.IsIndeterminate = true;
        }
    }

    private void StopActiveAnimations() {
        StopPulse(CatalogBuildPulseShift);
        CatalogBuildPulseShift.X = ((CatalogBuildPanel.ActualWidth > 0 ? CatalogBuildPanel.ActualWidth : 600) - 140) / 2;
        Shell.BeginAnimation(OpacityProperty, null);
        Shell.Opacity = 1;
        foreach (var panel in new FrameworkElement[] { DesktopIconsScroll, ResultsContainer, ResultsList, ResultsGridScroll, EmptyFolderPanel }) {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;
            panel.CacheMode = null;
            if (panel.RenderTransform is System.Windows.Media.TranslateTransform translation) {
                translation.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
                translation.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                translation.X = 0;
                translation.Y = 0;
            }
        }
        ViewModeThumbShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
        ViewModeThumbShift.X = _isGridViewMode ? 28 : 0;
        AiEffortButton.BeginAnimation(WidthProperty, null);
        AiEffortButton.BeginAnimation(MarginProperty, null);
        AiEffortButton.BeginAnimation(OpacityProperty, null);
        var needleAngle = AiEffortNeedle.Angle;
        AiEffortNeedle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        AiEffortNeedle.Angle = needleAngle;
        foreach (var item in _searchResults.ToList()) {
            if (item.IsRemoving) _searchResults.Remove(item);
            else item.IsNew = false;
        }
        FolderLoadingBar.IsIndeterminate = false;
        FolderLoadingBar.Value = 50;
        if (DeltaSyncProgressBar.IsIndeterminate) {
            DeltaSyncProgressBar.IsIndeterminate = false;
            DeltaSyncProgressBar.Value = 50;
        }
        foreach (var item in _searchResults) {
            if (ResultsList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container) continue;
            container.BeginAnimation(OpacityProperty, null);
            container.Opacity = 1;
            if (container is System.Windows.Controls.Control control) {
                foreach (var name in new[] { "borderScale", "CardScale" }) {
                    if (control.Template?.FindName(name, control) is System.Windows.Media.ScaleTransform scale) {
                        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
                    }
                }
                foreach (var name in new[] { "border", "CardBorder" }) {
                    if (control.Template?.FindName(name, control) is UIElement border)
                        border.BeginAnimation(OpacityProperty, null);
                }
            }
            if (container.RenderTransform is System.Windows.Media.TranslateTransform shift) {
                shift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
                shift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                container.RenderTransform = null;
            }
        }
    }

    private static System.Windows.Media.Animation.DoubleAnimation Loop(double from, double to, TimeSpan duration, System.Windows.Media.Animation.IEasingFunction? ease = null) =>
        new(from, to, duration) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever, EasingFunction = ease };

    private static void StartPulse(System.Windows.Media.TranslateTransform shift, double pulseWidth, double trackWidth) {
        if (!Animate) {
            shift.X = trackWidth / 2 - pulseWidth / 2;
            return;
        }
        shift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, Loop(-pulseWidth, trackWidth, TimeSpan.FromSeconds(1.2),
            new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }));
    }

    private static void StopPulse(System.Windows.Media.TranslateTransform shift) {
        shift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
    }

    private void HandleIndexError(string error) {
        Log($"⚠️ {error}");
    }

    private void HandleIndexNotice(string notice) {
        Log($"🔗 {notice}");
    }

    private void HandleReconciliationProgress(
        int processed,
        int total,
        int percentage) {
        if (_isPreparedForShutdown) return;

        Dispatcher.BeginInvoke(new Action(() =>
            UpdateDeltaSyncProgress(processed, total, percentage)));
    }

    private void HandleReconciliationStateChanged(bool isRunning) {
        if (_isPreparedForShutdown) return;

        Dispatcher.BeginInvoke(new Action(() => UpdateDeltaSyncState(isRunning)));
    }
    
    private void EnableNaturalLanguageMode() {
        _isNaturalLanguageMode = true;
        UpdateSearchHint();
        Log("🤖 Doğal dil modu aktif");
        RestartSearchAfterModeChange();
    }

    private void LoadAiEffortSelection() {
        _appSettings.AiReasoningEffort = _appSettings.AiReasoningEffort is "low" or "medium" or "high"
            ? _appSettings.AiReasoningEffort : "medium";
        var effort = _appSettings.AiReasoningEffort;
        var label = effort switch { "low" => "Low", "high" => "High", _ => "Medium" };
        AiEffortLabel.Text = label;
        AiEffortButton.ToolTip = $"Anahtar kelime eforu: {label}\nTıkla: Low → Medium → High\nYüksek efor daha uzun sürebilir.";
        System.Windows.Automation.AutomationProperties.SetName(AiEffortButton, $"Anahtar kelime eforu: {label}. Sonraki seviyeye geç");
        var angle = effort switch { "low" => -55d, "high" => 55d, _ => 0d };
        if (Animate) {
            AiEffortNeedle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(angle, TimeSpan.FromMilliseconds(120)));
        } else {
            AiEffortNeedle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
            AiEffortNeedle.Angle = angle;
        }
    }

    private void AiEffortButton_Click(object sender, RoutedEventArgs e) {
        var effort = _appSettings.AiReasoningEffort switch { "low" => "medium", "medium" => "high", _ => "low" };
        _appSettings.AiReasoningEffort = effort;
        LoadAiEffortSelection();
        try {
            _settingsApplication.Save(_appSettings);
        } catch (Exception ex) {
            Log($"⚠️ AI efor tercihi kaydedilemedi: {ex.Message}");
        }
        Log($"🤖 AI eforu: {effort}");
        SearchBox.Focus();
        if (_isNaturalLanguageMode && _isIndexed && !string.IsNullOrWhiteSpace(SearchBox.Text)) {
            BeginSearch(SearchBox.Text.Trim());
        }
    }
    
    private void DisableNaturalLanguageMode() {
        _isNaturalLanguageMode = false;
        UpdateSearchHint();
        Log("📝 Standart arama modu aktif");
        RestartSearchAfterModeChange();
    }

    private void RestartSearchAfterModeChange() {
        if (_restoringSearch) return;
        CancelCurrentSearch();
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
            BeginSearch(SearchBox.Text, debounce: _isNaturalLanguageMode);
    }
    
    private void EnableGridView() {
        _isGridViewMode = true;
        ApplyViewMode(ResultsList, ResultsGridScroll);
        RefreshApplicationLayout();
        Log("⊞ Grid görünümü aktif");
    }

    private void DisableGridView() {
        _isGridViewMode = false;
        ApplyViewMode(ResultsGridScroll, ResultsList);
        RefreshApplicationLayout();
        Log("☰ Liste görünümü aktif");
    }

    private void ApplyViewMode(UIElement hide, UIElement show) {
        hide.Visibility = Visibility.Collapsed;
        show.Visibility = Visibility.Visible;
        if (show is FrameworkElement shown) {
            shown.BeginAnimation(OpacityProperty, null);
            shown.Opacity = 1;
            shown.RenderTransform = null;
        }

        if (Animate) {
            var thumbShift = new System.Windows.Media.Animation.DoubleAnimation(_isGridViewMode ? 28 : 0, TimeSpan.FromMilliseconds(160)) {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            ViewModeThumbShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, thumbShift);
        } else {
            ViewModeThumbShift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
            ViewModeThumbShift.X = _isGridViewMode ? 28 : 0;
        }
        var active = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x7A, 0xFF));
        var idle = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8));
        ViewModeListIcon.Stroke = _isGridViewMode ? idle : active;
        ViewModeGridIcon.Stroke = _isGridViewMode ? active : idle;
        ApplyDesktopLayout();
        if (DesktopIconsScroll.Visibility == Visibility.Visible) AnimatePanel(DesktopIconsScroll, 0, 0, 0.35);
        var current = _isGridViewMode ? "Grid" : "Liste";
        var next = _isGridViewMode ? "Liste" : "Grid";
        ViewModeMenuItem.ToolTip = $"Görünüm: {current}. Tıkla: {next} görünümüne geç";
        System.Windows.Automation.AutomationProperties.SetName(ViewModeMenuItem, $"Görünüm: {current}. {next} görünümüne geç");
    }

    private DateTime _moreOptionsMenuClosedAt = DateTime.MinValue;

    private void TrackMoreOptionsMenuState() {
        var menu = MoreOptionsButton.ContextMenu;
        System.ComponentModel.DependencyPropertyDescriptor
            .FromProperty(ContextMenu.IsOpenProperty, typeof(ContextMenu))
            .AddValueChanged(menu, (_, _) => {
                if (menu.IsOpen) return;
                _moreOptionsMenuClosedAt = DateTime.UtcNow;
                if (!_isPreparedForShutdown) SearchBox.Focus();
            });
    }

    private const int DesktopGridColumns = 4;
    private readonly ObservableCollection<DesktopRowViewModel> _desktopRows = new();
    private bool _desktopRowsRebuildQueued;
    private ScrollViewer? _desktopScroll;

    private int DesktopColumns => _isGridViewMode ? DesktopGridColumns : 1;

    private ScrollViewer? DesktopScroll => _desktopScroll ??= FindDescendant<ScrollViewer>(DesktopIcons);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void QueueDesktopRowsRebuild() {
        if (_desktopRowsRebuildQueued || _isPreparedForShutdown) return;
        _desktopRowsRebuildQueued = true;
        Dispatcher.BeginInvoke(new Action(RebuildDesktopRows), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RebuildDesktopRows() {
        _desktopRowsRebuildQueued = false;
        if (_isPreparedForShutdown) return;
        var columns = DesktopColumns;
        var source = _desktopIcons;
        var rows = new List<DesktopRowViewModel>((source.Count + columns - 1) / columns);
        for (var i = 0; i < source.Count; i += columns) {
            var take = Math.Min(columns, source.Count - i);
            var slice = new DesktopIconViewModel[take];
            for (var j = 0; j < take; j++) slice[j] = source[i + j];
            rows.Add(new DesktopRowViewModel(slice));
        }
        _desktopRows.Clear();
        foreach (var row in rows) _desktopRows.Add(row);
        ScheduleViewportUpdate();
        UpdateFolderItemCount();
    }

    private void ApplyDesktopLayout() {
        DesktopIcons.ItemTemplate = (DataTemplate)FindResource(_isGridViewMode ? "DesktopGridRowTemplate" : "DesktopListRowTemplate");
        RebuildDesktopRows();
    }

    private void MoreOptionsButton_Click(object sender, RoutedEventArgs e) {
        var menu = MoreOptionsButton.ContextMenu;
        if (menu.IsOpen || (DateTime.UtcNow - _moreOptionsMenuClosedAt) < TimeSpan.FromMilliseconds(250)) {
            menu.IsOpen = false;
            SearchBox.Focus();
            return;
        }
        menu.PlacementTarget = MoreOptionsButton;
        menu.IsOpen = true;
    }

    private void ViewModeMenuItem_Click(object sender, RoutedEventArgs e) {
        if (_isGridViewMode) DisableGridView(); else EnableGridView();
    }
    
    private async Task InitializeAsync() {
        try {
            var locations = _indexedLocations.Resolve();
            _desktopPath = locations.DesktopPath;
            _indexedRootPaths = locations.RootPaths.ToList();
            LoadDesktopIcons();
            ShowPanel(DesktopIconsScroll);

            SearchWaitShimmer.Visibility = Visibility.Visible;
            UpdateAIButtonState(_connectivityMonitor.IsConnected);
            CatalogBuildPanel.Visibility = Visibility.Visible;
            StartPulse(CatalogBuildPulseShift, 140, CatalogBuildPanel.ActualWidth > 0 ? CatalogBuildPanel.ActualWidth : 600);
            RecordMeasurementEvent(
                "indeks başlatma başladı",
                _startupOptions.ProfileName);
            Log("=== İndeksleme Başlıyor ===");
            Log($"📦 Database: {_indexLifecycle.DatabasePath}");

            _indexProgressStartedTimestamp = Stopwatch.GetTimestamp();
            _indexProgressClock.Restart();
            _indexProgressTimer.Start();
            var stopwatch = _indexProgressClock;
            var cancellationToken = _lifetimeCancellation.Token;
            var startup = await Task.Run(
                () => _indexLifecycle.InitializeAsync(cancellationToken),
                cancellationToken);
            stopwatch.Stop();
            if (_isPreparedForShutdown) return;
            if (!_indexLifecycle.IsInitialized) return;

            _desktopPath = startup.DesktopPath;
            _indexedRootPaths = startup.RootPaths.ToList();

            foreach (var rootPath in startup.RootPaths) {
                Log($"📂 İndeks kökü: {rootPath}");
            }
            Log($"📊 Toplam {startup.RootPaths.Count} dizin tarandı");

            CompleteIndexInitialization(startup, stopwatch.ElapsedMilliseconds);
            RecordMeasurementEvent(
                "indeks başlatma bitti",
                $"{startup.Stats.FileCount} dosya · {startup.Stats.DirectoryCount} klasör",
                stopwatch.ElapsedMilliseconds);
        } catch (OperationCanceledException) when (_isPreparedForShutdown) {
        } catch (Exception ex) {
            if (_isPreparedForShutdown) return;
            SearchWaitShimmer.Visibility = Visibility.Collapsed;
            UpdateAIButtonState(_connectivityMonitor.IsConnected);
            RecordMeasurementEvent(
                "indeks başlatma başarısız",
                ex.GetType().Name);
            Log($"❌ HATA: {ex.Message}");
            Log($"Stack trace: {ex.StackTrace}");
            var issue = IndexIssue.FromException(ex, null, "İlk açılış");
            ShowIndexHealth(new([issue], SearchAvailable: false, InitialStartup: true));
        } finally {
            _indexProgressTimer.Stop();
            _indexProgressClock.Stop();
            StopPulse(CatalogBuildPulseShift);
            CatalogBuildPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void CompleteIndexInitialization(
        IndexStartupResult startup,
        long elapsedMilliseconds) {
        var stats = startup.Stats;
        Log($"✅ İndeksleme tamamlandı ({elapsedMilliseconds}ms)");
        Log($"   📄 Dosya sayısı: {stats.FileCount}");
        Log($"   📁 Klasör sayısı: {stats.DirectoryCount}");
        Log($"   🔤 Token sayısı: {stats.TokenCount}");
        if (stats.LastScanTime.HasValue) {
            Log($"   🕐 Son tarama: {stats.LastScanTime.Value:g}");
        }

        Log("✅ Rule-based intent parser hazır");
        _isIndexed = true;
        SearchBox.IsEnabled = true;
        SearchWaitShimmer.Visibility = Visibility.Collapsed;
        UpdateAIButtonState(_connectivityMonitor.IsConnected);
        if (IsActive && (Keyboard.FocusedElement == null || ReferenceEquals(Keyboard.FocusedElement, this))) {
            SearchBox.Focus();
        }
        if (_currentFolderPath == null) {
            LoadDesktopIcons();
        }
        Log("✅ Arama motoru hazır");

        if (_indexLifecycle.ReconciliationStatus.IsRunning) {
            Log("Arka planda indeks uzlaştırması devam ediyor...");
            DeltaSyncPanel.Visibility = Visibility.Visible;
        } else {
            Log("Dosya değişiklikleri otomatik izleniyor");
        }

        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) {
            BeginSearch(SearchBox.Text);
        }
    }

    private void HandleFileSystemChange(FileChangeEvent evt)
    {
        if (!_isIndexed || _isPreparedForShutdown ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished) return;

        Interlocked.Increment(ref _fileChangeSequence);
        if (System.IO.Path.IsPathFullyQualified(evt.FullPath))
            Dispatcher.BeginInvoke(() => Log($"📁 {evt.ChangeType}: {System.IO.Path.GetFileName(evt.FullPath)}"));

        if (SearchRefreshPolicy.ShouldRefresh(evt, Volatile.Read(ref _refreshSearchRequest), _measurementRun == null,
                Volatile.Read(ref _refreshSearchOutcome)))
            Interlocked.Exchange(ref _searchRefreshRequested, 1);
        _fileChangeRefresh.Request();
        SchedulePendingFileChange();
    }

    private void SchedulePendingFileChange()
    {
        if (_isPreparedForShutdown ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished) return;

        lock (_fileChangeTimerLock)
        {
            if (_isPreparedForShutdown) return;

            _fileChangeDebounceTimer?.Dispose();
            _fileChangeDebounceTimer = new System.Threading.Timer(_ =>
            {
                if (_isPreparedForShutdown ||
                    Dispatcher.HasShutdownStarted ||
                    !_fileChangeRefresh.TryBegin()) return;

                _ = DispatchFileChangeAsync();
            }, null, FILE_CHANGE_DEBOUNCE_MS, Timeout.Infinite);
        }
    }

    private async Task DispatchFileChangeAsync()
    {
        try
        {
            await Dispatcher.InvokeAsync(ProcessFileChangeAsync)
                .Task
                .Unwrap();
        }
        catch (OperationCanceledException)
            when (_isPreparedForShutdown ||
                  Dispatcher.HasShutdownStarted)
        {
        }
        catch (InvalidOperationException)
            when (_isPreparedForShutdown ||
                  Dispatcher.HasShutdownStarted)
        {
        }
        catch (Exception ex)
        {
            Log($"⚠️ UI güncelleme kuyruğu hatası: {ex.Message}");
        }
        finally
        {
            if (_fileChangeRefresh.Complete())
            {
                SchedulePendingFileChange();
            }
        }
    }

    private async Task ProcessFileChangeAsync()
    {
        if (HoldFileChangesForNameEdit()) return;
        try
        {
            if (_currentFolderPath == null)
            {
                RefreshDesktopIconsSmart();
            }
            else
            {
                await RefreshCurrentFolderIconsAsync();
            }

            if (Interlocked.Exchange(ref _searchRefreshRequested, 0) != 0 &&
                !string.IsNullOrWhiteSpace(SearchBox.Text) &&
                ResultsContainer.Visibility == Visibility.Visible)
            {
                if (DefersSearchRefresh()) Interlocked.Exchange(ref _searchRefreshRequested, 1);
                else await RefreshSearchResultsAsync();
            }
        }
        catch (OperationCanceledException)
            when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log($"⚠️ UI güncelleme hatası: {ex.Message}");
        }
    }
    
    private async Task RefreshCurrentFolderIconsAsync()
    {
        var folderPath = _currentFolderPath;
        if (string.IsNullOrEmpty(folderPath))
        {
            return;
        }

        try
        {
            var page = await _folderNavigation.OpenAsync(
                folderPath,
                MAX_FOLDER_ITEMS,
                ensureSynchronized: false,
                _lifetimeCancellation.Token);
            if (!string.Equals(
                    folderPath,
                    _currentFolderPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (HoldFileChangesForNameEdit()) return;

            var existing = _desktopIcons.ToDictionary(
                item => item.FullPath,
                item => item,
                StringComparer.OrdinalIgnoreCase);
            var desired = new List<DesktopIconViewModel>(page.Entries.Count);
            var folderView = _folderViews.Get(folderPath);
            var now = DateTime.Now;
            _currentFolderEntries = page.Entries;
            _folderPageTruncated = page.IsTruncated;

            foreach (var entry in SortEntries(page.Entries, folderView.Sort))
            {
                if (!folderView.Filter.Matches(
                        entry.Name,
                        entry.IsDirectory,
                        entry.SizeBytes,
                        entry.LastWriteTime,
                        now))
                {
                    continue;
                }

                if (!existing.TryGetValue(entry.FullPath, out var viewModel))
                {
                    viewModel = new DesktopIconViewModel();
                }

                viewModel.Name = entry.Name;
                viewModel.FullPath = entry.FullPath;
                viewModel.Icon = entry.IsDirectory
                    ? "folder"
                    : GetFileIcon(entry.Name);
                viewModel.IsDirectory = entry.IsDirectory;
                if (entry.IsDirectory)
                {
                    viewModel.SetFolderColors(entry.Name);
                }
                desired.Add(viewModel);
            }

            for (var index = 0; index < desired.Count; index++)
            {
                var currentIndex = _desktopIcons.IndexOf(desired[index]);
                if (currentIndex < 0)
                {
                    _desktopIcons.Insert(index, desired[index]);
                }
                else if (currentIndex != index)
                {
                    _desktopIcons.Move(currentIndex, index);
                }
            }

            while (_desktopIcons.Count > desired.Count)
            {
                _desktopIcons.RemoveAt(_desktopIcons.Count - 1);
            }

            UpdateEmptyFolderState(
                folderPath,
                desired.Count,
                page.Entries.Count,
                folderView.Filter);
            RetargetThumbnailViewport(_desktopIcons.ToList());

            Log($"🔄 Klasör güncellendi: {_desktopIcons.Count} öğe" +
                (page.IsTruncated
                    ? $" (limit: {MAX_FOLDER_ITEMS})"
                    : string.Empty));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log($"⚠️ Klasör güncelleme hatası: {ex.Message}");
        }
    }
    private void RefreshDesktopIconsSmart()
    {
        var indexedRoots = _indexLifecycle.GetIndexedRoots();
        var rootView = _folderViews.Get(null);
        var now = DateTime.Now;
        var rootEntries = indexedRoots.Select(CreateRootEntry).ToList();
        _currentFolderEntries = rootEntries;
        var visiblePaths = rootEntries
            .Where(entry => rootView.Filter.Matches(
                entry.Name,
                entry.IsDirectory,
                entry.SizeBytes,
                entry.LastWriteTime,
                now))
            .Select(entry => entry.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visibleRoots = indexedRoots
            .Where(child => visiblePaths.Contains(child.FullPath))
            .ToList();

        if (rootView.Sort != ResultView.FolderDefault.Sort) {
            RenderFolderEntries();
            return;
        }

        var existingPaths = _desktopIcons.ToDictionary(d => d.FullPath, d => d, StringComparer.OrdinalIgnoreCase);
        var currentPaths = visibleRoots.Select(c => c.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        
        var toRemove = _desktopIcons.Where(d => !currentPaths.Contains(d.FullPath)).ToList();
        foreach (var item in toRemove)
        {
            _desktopIcons.Remove(item);
        }
        
        foreach (var child in visibleRoots.OrderBy(n => n.Name))
        {
            if (!existingPaths.ContainsKey(child.FullPath))
            {
                var viewModel = new DesktopIconViewModel
                {
                    Name = child.Name,
                    FullPath = child.FullPath,
                    Icon = child.IsDirectory ? "folder" : GetFileIcon(child.Name),
                    IsDirectory = child.IsDirectory
                };
                
                if (child.IsDirectory)
                {
                    viewModel.SetFolderColors(child.Name);
                }
                
                var insertIndex = _desktopIcons.TakeWhile(d => 
                {
                    if (d.IsDirectory == child.IsDirectory)
                    {
                        return string.Compare(d.Name, child.Name, StringComparison.OrdinalIgnoreCase) < 0;
                    }
                    return d.IsDirectory;
                }).Count();
                _desktopIcons.Insert(insertIndex, viewModel);
            }
        }

        RetargetThumbnailViewport(_desktopIcons.ToList());

        Log($"🔄 Desktop güncellendi: {_desktopIcons.Count} öğe");
    }
    
    private async Task RefreshSearchResultsAsync()
    {
        var query = _lastSearchQuery;
        if (string.IsNullOrWhiteSpace(query)) return;
        while (_currentSearch is { } running)
        {
            await running.Completion.Task;
            if (_isPreparedForShutdown || query != _lastSearchQuery) return;
        }

        if (_isPreparedForShutdown ||
            _completedSearchRequest is not { } request ||
            _completedSearchOutcome is not { } outcome ||
            request.Query != query) return;

        if (outcome.IsPageable && _searchResults.Count > request.MaxResults)
            request = request with { MaxResults = _searchResults.Count };
        await StartSearchAsync(query, request, updateLatency: false, previousOutcome: outcome);
    }
    
    private void LoadDesktopIcons() {
        _desktopIcons.Clear();
        var roots = _isIndexed
            ? _indexLifecycle.GetIndexedRoots()
            : _indexedRootPaths
                .Select(path => new DirectoryInfo(path))
                .Where(directory => directory.Exists)
                .Select(directory => new FileSystemNode(directory.Name, directory.FullName, true))
                .ToArray();

        Log($"📸 Thumbnail yükleme başladı... ({roots.Count} öğe)");

        var sortedChildren = roots
            .OrderBy(n => !n.IsDirectory)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase);

        var entries = sortedChildren
            .Select(CreateRootEntry)
            .ToList();

        var rootView = _folderViews.Get(null);
        _currentFolderEntries = entries;
        _folderPageTruncated = false;
        var items = BuildFolderItems(entries, rootView);
        foreach (var item in items) {
            _desktopIcons.Add(item);
        }

        RetargetThumbnailViewport(items);
        UpdateEmptyFolderState(null, items.Count, entries.Count, rootView.Filter);
        RebuildDesktopRows();
        AnimateFolderSwap(items.Count);

        Log($"✅ Desktop ikonları yüklendi, küçük resimler görünür alana göre yüklenecek...");
    }
    
    private async Task LoadSearchThumbnailAsync(SearchResultViewModel viewModel)
    {
        if (viewModel.IsDirectory || !ThumbnailKinds.HasPreview(viewModel.Icon)) return;
        if (!_appSettings.ThumbnailPreviewsEnabled || _thumbnailActivity.IsIdle || _isPreparedForShutdown) return;
        var token = _searchThumbnailCancellation?.Token ?? _lifetimeCancellation.Token;
        var path = viewModel.FullPath;
        try
        {
            await _searchThumbnailWorkGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var (thumbnail, hasFrame) = await Task.Run(async () =>
                {
                    var image = await _thumbnailService.GetThumbnailAsync(path, THUMBNAIL_SIZE, token).ConfigureAwait(false);
                    return (image, !token.IsCancellationRequested && ThumbnailFraming.IsOpaque(image));
                }, token).ConfigureAwait(false);
                if (thumbnail == null || token.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(async () =>
                {
                    await WaitForSearchPresentationAsync(token);
                    if (!token.IsCancellationRequested && CanApplyThumbnail(thumbnail) && _searchResults.Contains(viewModel))
                        viewModel.SetThumbnail(thumbnail, hasFrame);
                }, DispatcherPriority.ApplicationIdle, token).Task.Unwrap().ConfigureAwait(false);
            }
            finally
            {
                _searchThumbnailWorkGate.Release();
            }
        }
        catch (OperationCanceledException) { }
    }
    private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e) {
        if (_restoringSearch) return;
        if (SearchBox.IsKeyboardFocused) SearchBox.UpdateLayout();
        var query = SearchBox.Text;
        if (BrowsingApplications) {
            ShowApplicationMatches(query);
            return;
        }

        ResetKeyboardCardEffects();
        ResultsList.UnselectAll();
        if (SearchSurfaceVisible) {
            _selectionAnchor = null;
            _selectedItemPath = null;
            _hoveredItemPath = null;
        }
        
        if (string.IsNullOrWhiteSpace(query)) {
            HideApplicationMatches();
            CancelCurrentSearch();
            _lastSearchQuery = string.Empty;
            var version = Volatile.Read(ref _searchVersion);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (!IsCurrentSearch(version) || _isPreparedForShutdown) return;

            SearchLatencyText.Visibility = Visibility.Collapsed;
            
            ResultsContainer.Visibility = Visibility.Collapsed;
            ShowPanel(DesktopIconsScroll, animate: false);
            UpdateFilterBadge();
            CancelSearchThumbnailRequests();
            _searchResults.Clear();
        } else {
            if (SearchBox.IsKeyboardFocused && IsVisible && !_isNaturalLanguageMode && FileSearchReady)
                TrackSearchTextFrame();
            BeginSearch(query, debounce: _isNaturalLanguageMode);
        }
    }

    private void TrackSearchTextFrame() {
        if (_searchTextFrame != null) return;
        _searchTextFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Windows.Media.CompositionTarget.Rendering += OnSearchTextFrame;
    }

    private void OnSearchTextFrame(object? sender, EventArgs e) => CompleteSearchTextFrame();

    private void CompleteSearchTextFrame() {
        if (_searchTextFrame is not { } frame) return;
        _searchTextFrame = null;
        System.Windows.Media.CompositionTarget.Rendering -= OnSearchTextFrame;
        frame.TrySetResult();
    }

    private sealed class SearchOperation : IDisposable {
        private readonly CancellationTokenSource _cancellation = new();
        public bool UpdateLatency { get; init; }
        public long StartedTimestamp { get; } = Stopwatch.GetTimestamp();
        public CancellationToken Token => _cancellation.Token;
        public Task CancellationTask { get; private set; } = Task.CompletedTask;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WaitForInput { get; init; }

        public void Cancel() {
            if (!_cancellation.IsCancellationRequested)
                CancellationTask = _cancellation.CancelAsync();
        }

        public void Dispose() => _cancellation.Dispose();
    }

    private void BeginSearch(string query, bool debounce = false) => _ = StartSearchAsync(query, debounce: debounce);

    private Task StartSearchAsync(string query, SearchRequest? request = null, bool updateLatency = true,
        SearchOutcome? previousOutcome = null, bool debounce = false) {
        if (_isPreparedForShutdown || BrowsingApplications) return Task.CompletedTask;
        if (!FileSearchReady) {
            if (previousOutcome == null) ShowApplicationMatches(query);
            return Task.CompletedTask;
        }

        request ??= new SearchRequest(query, _isNaturalLanguageMode, _connectivityMonitor.IsConnected,
            ReasoningEffort: _appSettings.AiReasoningEffort, Filter: _searchView.Filter, Sort: _searchView.Sort,
            Scope: ActiveSearchScope);
        if (previousOutcome == null) {
            Volatile.Write(ref _refreshSearchOutcome, null);
            EndSearchRefreshPause();
        }
        Volatile.Write(ref _refreshSearchRequest, request);
        ResetSearchPaging();
        if (previousOutcome == null) {
            _presentedFileQuery = null;
            _completedSearchRequest = null;
            _completedSearchOutcome = null;
        }
        var operation = new SearchOperation { UpdateLatency = updateLatency,
            WaitForInput = debounce && request.NaturalLanguageMode && previousOutcome == null };
        var previous = Interlocked.Exchange(ref _currentSearch, operation);
        var version = Interlocked.Increment(ref _searchVersion);
        previous?.Cancel();

        _lastSearchQuery = query;
        var pending = ExecuteSearchRequestAsync(query, version, operation, request, updateLatency, previousOutcome);
        if (previousOutcome == null) ShowApplicationMatches(query);
        return pending;
    }

    private async Task ExecuteSearchRequestAsync(
        string query,
        long version,
        SearchOperation operation,
        SearchRequest? request,
        bool updateLatency,
        SearchOutcome? previousOutcome) {
        var cancellationToken = operation.Token;
        var newFileSearch = request is { NaturalLanguageMode: false } && previousOutcome == null;
        try {
            _fileSearchIndicatorDelay.Stop();
            if (newFileSearch) _fileSearchIndicatorDelay.Start();
            if (!newFileSearch) await Dispatcher.Yield(DispatcherPriority.Background);
            if (operation.WaitForInput)
                await Task.Delay(AiInputDelay, SearchTimeProvider, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSearch(version)) return;

            if (!newFileSearch) PresentFileSearch(query, previousOutcome == null, updateLatency, waiting: true);

            await RunSearchAsync(query, version, cancellationToken, request, operation.StartedTimestamp, updateLatency, previousOutcome, newFileSearch);
        } catch (OperationCanceledException) {
        } catch (Exception ex) {
            if (!IsCurrentSearch(version)) return;

            Log($"❌ Arama exception: {ex.Message}");
            if (updateLatency) {
                SearchLatencyText.Text = "— ms";
                SearchLatencyText.ToolTip = "Arama tamamlanamadı";
            }
            if (newFileSearch) PresentFileSearch(query, true, updateLatency, waiting: false);
            ShowError("Arama sırasında bir hata oluştu", ex.Message);
        } finally {
            if (Interlocked.CompareExchange(ref _currentSearch, null, operation) == operation)
                _fileSearchIndicatorDelay.Stop();
            try {
                await operation.CancellationTask;
            } catch (Exception ex) {
                Log($"⚠️ Arama iptal hatası: {ex.Message}");
            } finally {
                operation.Dispose();
                operation.Completion.TrySetResult();
            }
        }
    }

    private void PresentFileSearch(string query, bool newSearch, bool updateLatency, bool waiting) {
        if (newSearch) {
            DesktopIconsScroll.Visibility = Visibility.Collapsed;
            var resultsWereHidden = ResultsContainer.Visibility != Visibility.Visible;
            ShowPanel(ResultsContainer);
            if (resultsWereHidden && _tabs.Count > 1) UpdateTabStrip();
            UpdateFilterBadge();
        }
        if (!waiting) return;
        if (updateLatency) {
            SearchLatencyText.Text = "… ms";
            SearchLatencyText.ToolTip = "Arama sürüyor";
            SearchLatencyText.Visibility = Visibility.Visible;
        }
        if (newSearch && _searchResults.Count == 0 && NoResultsPanel.Visibility != Visibility.Visible)
            ShowSearchingIndicator(query);
    }

    private void CancelCurrentSearch() {
        _fileSearchIndicatorDelay.Stop();
        Volatile.Write(ref _refreshSearchRequest, null);
        Volatile.Write(ref _refreshSearchOutcome, null);
        EndSearchRefreshPause();
        ResetSearchPaging();
        _completedSearchRequest = null;
        _completedSearchOutcome = null;
        Interlocked.Increment(ref _searchVersion);
        Interlocked.Exchange(ref _currentSearch, null)?.Cancel();
    }

    private async Task<(SearchOutcome Outcome, TimeSpan Elapsed)> SearchInBackgroundAsync(
        SearchRequest request, long version, CancellationToken cancellationToken, SearchOutcome? previousOutcome) {
        return await Task.Run(async () => {
            await _searchWorkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentSearch(version) || _isPreparedForShutdown)
                    throw new OperationCanceledException(cancellationToken);
                var timestamp = Stopwatch.GetTimestamp();
                var outcome = previousOutcome == null
                    ? await _searchService.SearchAsync(request, cancellationToken).ConfigureAwait(false)
                    : await _searchService.RefreshAsync(request, previousOutcome, cancellationToken).ConfigureAwait(false);
                return (outcome, Stopwatch.GetElapsedTime(timestamp));
            } finally {
                _searchWorkGate.Release();
            }
        }, cancellationToken);
    }

    private bool IsCurrentSearch(long version) =>
        version == Volatile.Read(ref _searchVersion);

    private async Task WaitForSearchPresentationAsync(CancellationToken cancellationToken) {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        cancellationToken.ThrowIfCancellationRequested();
    }
    
    private void ShowSearchingIndicator(string query) {
        SearchingPanel.Visibility = Visibility.Visible;
        NoResultsPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Collapsed;
        ResultsGridScroll.Visibility = Visibility.Collapsed;
        
        FallbackWarningBanner.Visibility = Visibility.Collapsed;
        
        if (_isNaturalLanguageMode) {
            SearchingText.Text = "AI ile aranıyor…";
        } else {
            SearchingText.Text = "Aranıyor…";
        }
    }
    
    private void HideAllPanels() {
        SearchingPanel.Visibility = Visibility.Collapsed;
        NoResultsPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        FallbackWarningBanner.Visibility = Visibility.Collapsed;
    }
    
    private void ShowError(string title, string message) {
        FinishApplicationLayout();
        if (!BrowsingApplications) FileContentArea.Visibility = Visibility.Visible;
        SearchingPanel.Visibility = Visibility.Collapsed;
        NoResultsPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Collapsed;
        ResultsGridScroll.Visibility = Visibility.Collapsed;
        
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorTitle.Text = title;
        ErrorMessage.Text = message;
    }
    
    private void ShowFallbackWarning(string reason) {
        FallbackWarningBanner.Visibility = Visibility.Visible;
        FallbackReasonText.Text = reason;
        Log($"⚠️ AI fallback: {reason}");
    }
    
    private void CloseFallbackBanner_Click(object sender, RoutedEventArgs e) {
        FallbackWarningBanner.Visibility = Visibility.Collapsed;
    }
    
    private void CloseDeltaSyncBanner_Click(object sender, RoutedEventArgs e) {
        DeltaSyncWarningBanner.Visibility = Visibility.Collapsed;
    }
    
    private void ShowDeltaSyncWarning(string details) {
        DeltaSyncWarningBanner.Visibility = Visibility.Visible;
        DeltaSyncWarningText.Text = details;
    }
    
    private void UpdateDeltaSyncProgress(int processed, int total, int percentage) {
        DeltaSyncProgressBar.IsIndeterminate = false;
        DeltaSyncProgressBar.Value = percentage;
        DeltaSyncDetails.Text = $" - %{percentage}";
        DeltaSyncMinimizedText.Text = $"%{percentage}";
        
        if (percentage >= 100) {
            DeltaSyncPanel.Visibility = Visibility.Collapsed;
            DeltaSyncMinimized.Visibility = Visibility.Collapsed;
            Log("✅ Delta sync tamamlandı");
        }
    }

    private void UpdateDeltaSyncState(bool isRunning) {
        if (!isRunning) {
            DeltaSyncProgressBar.IsIndeterminate = false;
            DeltaSyncPanel.Visibility = Visibility.Collapsed;
            DeltaSyncMinimized.Visibility = Visibility.Collapsed;
            return;
        }

        DeltaSyncText.Text = "Değişiklikler kontrol ediliyor";
        DeltaSyncDetails.Text = string.Empty;
        DeltaSyncProgressBar.IsIndeterminate = Animate;
        if (!Animate) DeltaSyncProgressBar.Value = 50;
        DeltaSyncMinimizedText.Text = "Kontrol ediliyor";
        DeltaSyncPanel.Visibility = Visibility.Visible;
        DeltaSyncMinimized.Visibility = Visibility.Collapsed;
    }
    
    private void MinimizeDeltaSync_Click(object sender, RoutedEventArgs e) {
        DeltaSyncPanel.Visibility = Visibility.Collapsed;
        DeltaSyncMinimized.Visibility = Visibility.Visible;
    }
    
    private void ExpandDeltaSync_Click(object sender, MouseButtonEventArgs e) {
        DeltaSyncPanel.Visibility = Visibility.Visible;
        DeltaSyncMinimized.Visibility = Visibility.Collapsed;
    }
    
    private readonly DispatcherTimer _folderLoadingDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private int _navigationDirection;

    private long _loadingBarShownAt;
    private int _loadingBarHideToken;

    private void ShowFolderLoadingIndicator(string folderPath) {
        _folderLoadingDelay.Stop();
        _folderLoadingDelay.Start();
        if (DesktopIconsScroll.Visibility == Visibility.Visible && _desktopIcons.Count > 0) {
            if (Animate) DesktopIconsScroll.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.55,
                TimeSpan.FromMilliseconds(120)));
            else DesktopIconsScroll.Opacity = 0.55;
        }
    }

    private void ShowFolderLoadingBarNow() {
        _folderLoadingDelay.Stop();
        Interlocked.Increment(ref _loadingBarHideToken);
        if (FolderLoadingBar.Visibility == Visibility.Visible) return;
        _loadingBarShownAt = Environment.TickCount64;
        FolderLoadingBar.IsIndeterminate = Animate;
        if (!Animate) FolderLoadingBar.Value = 50;
        FolderLoadingBar.Visibility = Visibility.Visible;
    }

    private async void HideFolderLoadingIndicator() {
        _folderLoadingDelay.Stop();
        if (FolderLoadingBar.Visibility != Visibility.Visible) return;
        var token = Interlocked.Increment(ref _loadingBarHideToken);
        var shownFor = Environment.TickCount64 - _loadingBarShownAt;
        if (shownFor < 450) {
            try { await Task.Delay((int)(450 - shownFor)); } catch { return; }
            if (token != _loadingBarHideToken || _isPreparedForShutdown) return;
        }
        FolderLoadingBar.IsIndeterminate = false;
        FolderLoadingBar.Visibility = Visibility.Collapsed;
    }

    private void AnimatePanel(FrameworkElement panel, double fromX, double fromY, double fromOpacity) {
        if (!Animate) return;
        if (panel.RenderTransform is not System.Windows.Media.TranslateTransform shift) {
            shift = new System.Windows.Media.TranslateTransform();
            panel.RenderTransform = shift;
        }
        panel.CacheMode ??= new System.Windows.Media.BitmapCache();
        var duration = TimeSpan.FromMilliseconds(180);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var fade = new System.Windows.Media.Animation.DoubleAnimation(fromOpacity, 1, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => panel.CacheMode = null;
        panel.BeginAnimation(OpacityProperty, fade);
        shift.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
            new System.Windows.Media.Animation.DoubleAnimation(fromX, 0, duration) { EasingFunction = ease });
        shift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(fromY, 0, duration) { EasingFunction = ease });
    }

    private void AnimateFolderSwap(int incomingCount) {
        DesktopScroll?.ScrollToTop();
        var direction = _navigationDirection;
        _navigationDirection = 0;
        if (!Animate) {
            DesktopIconsScroll.BeginAnimation(OpacityProperty, null);
            DesktopIconsScroll.Opacity = 1;
            return;
        }
        if (direction == 0 || incomingCount > 400 || incomingCount == 0) {
            DesktopIconsScroll.BeginAnimation(OpacityProperty, null);
            DesktopIconsScroll.Opacity = 1;
            if (direction != 0 && incomingCount == 0 && EmptyFolderPanel.Visibility == Visibility.Visible) {
                AnimatePanel(EmptyFolderPanel, direction * 12, 0, 0);
            }
            return;
        }
        AnimatePanel(DesktopIconsScroll, direction * 12, 0, 0.2);
    }
    
    private async void RetryButton_Click(object sender, RoutedEventArgs e) {
        if (!string.IsNullOrWhiteSpace(_lastSearchQuery)) {
            Log($"🔄 Yeniden deneniyor: '{_lastSearchQuery}'");
            try {
                await _connectivityMonitor.CheckNowAsync(
                    _lifetimeCancellation.Token);
            } catch (OperationCanceledException)
                when (_lifetimeCancellation.IsCancellationRequested) {
                return;
            }
            
            ErrorPanel.Visibility = Visibility.Collapsed;
            FallbackWarningBanner.Visibility = Visibility.Collapsed;
            BeginSearch(_lastSearchQuery);
        }
    }
    
    private async Task RunSearchAsync(
        string query,
        long searchVersion,
        CancellationToken cancellationToken,
        SearchRequest? request,
        long requestTimestamp,
        bool updateLatency,
        SearchOutcome? previousOutcome,
        bool newFileSearch) {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentSearch(searchVersion)) return;

        var reconciliation = _indexLifecycle.ReconciliationStatus;
        if (reconciliation.IsRunning) {
            ShowDeltaSyncWarning(
                $"%{reconciliation.Progress} tamamlandı ({reconciliation.Processed:N0}/{reconciliation.Total:N0} dosya kontrol edildi)");
        } else {
            DeltaSyncWarningBanner.Visibility = Visibility.Collapsed;
        }

        try {
            var searchTimestamp = Stopwatch.GetTimestamp();
            var reasoningEffort = _appSettings.AiReasoningEffort;
            request ??= new SearchRequest(
                    query,
                    _isNaturalLanguageMode,
                    _connectivityMonitor.IsConnected,
                    ReasoningEffort: reasoningEffort,
                    Filter: _searchView.Filter,
                    Sort: _searchView.Sort,
                    Scope: ActiveSearchScope);
            if (previousOutcome == null && !_indexLifecycle.IsTokenIndexReady && request.NaturalLanguageMode)
                request = request with { NaturalLanguageMode = false };
            var naturalLanguageMode = request.NaturalLanguageMode;
            if (naturalLanguageMode && previousOutcome == null) Log($"🤖 Arama eforu: {reasoningEffort}");
            var (outcome, queryElapsed) = await SearchInBackgroundAsync(request, searchVersion, cancellationToken, previousOutcome);
            var searchElapsed = Stopwatch.GetElapsedTime(searchTimestamp);
            if (previousOutcome != null && IsCurrentSearch(searchVersion)) PauseSearchRefresh(queryElapsed);

            if (naturalLanguageMode || previousOutcome != null)
                await WaitForSearchPresentationAsync(cancellationToken);
            else if (SearchBox.IsKeyboardFocused) {
                if (_searchTextFrame is { } textFrame)
                    await textFrame.Task.WaitAsync(cancellationToken);
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSearch(searchVersion)) return;
            if (newFileSearch) {
                _fileSearchIndicatorDelay.Stop();
                PresentFileSearch(query, true, updateLatency, waiting: false);
            }

            RecordSearchMetrics(query.Length, searchElapsed, outcome.Results.Count);

            if (previousOutcome != null && HaveSameSearchResults(previousOutcome, outcome)) {
                _completedSearchRequest = request;
                _completedSearchOutcome = outcome;
                Volatile.Write(ref _refreshSearchOutcome, outcome);
                StartSearchPaging(request, outcome, searchVersion);
                return;
            }

            if (previousOutcome == null && !string.IsNullOrEmpty(outcome.AutoOpenPath)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentSearch(searchVersion)) return;

                Log($"🚀 En iyi eşleşme açılıyor: {Path.GetFileName(outcome.AutoOpenPath)}");
                OpenFile(outcome.AutoOpenPath);
            }

            if (naturalLanguageMode &&
                outcome.UsedFallback &&
                !string.IsNullOrEmpty(outcome.FallbackReason)) {
                ShowFallbackWarning(outcome.FallbackReason);
            } else if (naturalLanguageMode &&
                       !string.IsNullOrEmpty(outcome.WarningMessage)) {
                ShowFallbackWarning(outcome.WarningMessage);
            } else {
                FallbackWarningBanner.Visibility = Visibility.Collapsed;
            }

            _presentedFileQuery = query;
            _resultHighlightQuery = outcome.IsPageable ? request.Query : null;
            FinishApplicationLayout();
            await RenderSearchResultsAsync(outcome.Results, previousOutcome == null, searchVersion, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSearch(searchVersion)) return;

            _completedSearchRequest = request;
            _completedSearchOutcome = outcome;
            Volatile.Write(ref _refreshSearchOutcome, outcome);
            StartSearchPaging(request, outcome, searchVersion);
            UpdateFileAreaForApplications();
            if (updateLatency) {
                var totalElapsed = Stopwatch.GetElapsedTime(requestTimestamp);
                SearchLatencyText.Text = $"{queryElapsed.TotalMilliseconds:0.0} ms";
                SearchLatencyText.Visibility = Visibility.Visible;
                SearchLatencyText.ToolTip =
                    $"Arama işlemi: {queryElapsed.TotalMilliseconds:0.0} ms\n" +
                    $"İstek → liste güncellemesi: {totalElapsed.TotalMilliseconds:0.0} ms\n" +
                    "AI modunda varsa çözümleme ve ağ beklemesi de dahildir.\n" +
                    "Toplam süre kuyruk ve UI güncellemesini içerir; ekran çizimi ve küçük resimler hariçtir.";
            }
            var literalNames = outcome.Mode is SearchExecutionMode.Standard or SearchExecutionMode.OfflineFallback;
            if (previousOutcome == null) LogSearchQuery(query, literalNames);
            else Log($"🔄 Arama sonuçları güncellendi: '{query}'");
            LogSearchOutcome(outcome);
            if (outcome.Results.Count == 0 && !literalNames)
                await LogSearchDiagnosticsAsync(query, searchVersion, cancellationToken);
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            if (!IsCurrentSearch(searchVersion)) return;

            if (previousOutcome != null) {
                Log($"⚠️ Arama sonuçları güncellenemedi: {ex.Message}");
                return;
            }
            Log($"❌ Arama hatası: {ex.Message}");
            Log($"Stack: {ex.StackTrace}");
            if (updateLatency) {
                SearchLatencyText.Text = "— ms";
                SearchLatencyText.ToolTip = "Arama tamamlanamadı";
            }
            if (newFileSearch) PresentFileSearch(query, true, updateLatency, waiting: false);
            ShowError("Arama sırasında bir hata oluştu", ex.Message);
        }
    }

    private string NoResultsHintText() => ScopedNoResultsHint() ?? (_searchView.Filter.IsActive
        ? "Etkin filtre sonuçları gizliyor olabilir"
        : "Farklı anahtar kelimeler deneyin");

    private static bool HaveSameSearchResults(SearchOutcome previous, SearchOutcome current) {
        if (previous.Mode != current.Mode || previous.UsedFallback != current.UsedFallback ||
            previous.FallbackReason != current.FallbackReason || previous.WarningMessage != current.WarningMessage ||
            previous.Results.Count != current.Results.Count) return false;
        for (var i = 0; i < previous.Results.Count; i++) {
            var left = previous.Results[i];
            var right = current.Results[i];
            if (left.Name != right.Name || left.FullPath != right.FullPath || !left.Score.Equals(right.Score) ||
                left.IsDirectory != right.IsDirectory || left.SizeBytes != right.SizeBytes ||
                left.LastWriteTime != right.LastWriteTime) return false;
        }
        return true;
    }

    private void LogSearchQuery(string query, bool literalNames) {
        Log($"🔍 Arama sorgusu: '{query}'");
        if (literalNames) {
            Log("🧪 Ad içinde arama deneyi: puanlama ve Türkçe toleransı kapalı; filtre ve sıralama korunuyor.");
            return;
        }
        var tokens = _searchDiagnostics.Tokenize(query);
        Log($"🔤 Query tokenler: [{string.Join(", ", tokens)}]");
    }

    private async Task LogSearchDiagnosticsAsync(string query, long version, CancellationToken cancellationToken) {
        try {
            var diagnostics = await Task.Run(
                () => _searchDiagnostics.Inspect(query, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSearch(version) || _isPreparedForShutdown) return;
            foreach (var diagnostic in diagnostics) {
                Log($"   Token '{diagnostic.Token}' → indekste {diagnostic.MatchCount} eşleşme");
                if (diagnostic.SampleNames.Count > 0)
                    Log($"      Örnek: {string.Join(", ", diagnostic.SampleNames)}");
            }
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            if (IsCurrentSearch(version) && !_isPreparedForShutdown)
                Log($"⚠️ Arama tanılama hatası: {ex.Message}");
        }
    }

    private void LogSearchOutcome(SearchOutcome outcome) {
        if (outcome.Mode == SearchExecutionMode.OfflineFallback) {
            Log("⚠️ İnternet bağlantısı yok, standart aramaya geçildi");
        } else if (outcome.Mode == SearchExecutionMode.RuleBasedFallback) {
            Log($"⚠️ Groq API kullanılamadı, rule-based aramaya geçildi: {outcome.FallbackReason}");
        } else if (outcome.Mode == SearchExecutionMode.Advanced) {
            Log("🤖 Doğal dil sorgusu işlendi");
        }

        var structuredQuery = outcome.StructuredQuery;
        if (structuredQuery != null) {
            Log(outcome.UsedFallback
                ? "📋 Rule-based arama (fallback):"
                : "📋 AI destekli arama:");
            Log($"   Intent: {structuredQuery.Intent}");

            if (structuredQuery.FilterOnlyMode) {
                Log("   🔍 Mode: FILTER-ONLY (sadece filtrelerle arama)");
            } else {
                var primaryTerms = structuredQuery.SearchTerms
                    .Where(term =>
                        term.Role == SearchTermRole.Anchor &&
                        term.Category == SearchTermCategory.Exact)
                    .Select(term => term.Text);
                var alternativeTerms = structuredQuery.SearchTerms
                    .Where(term =>
                        term.Role == SearchTermRole.Anchor &&
                        term.Category != SearchTermCategory.Exact)
                    .Select(term => term.Text);
                var phraseTerms = structuredQuery.SearchTerms
                    .Where(term => term.Role == SearchTermRole.Phrase)
                    .Select(term => term.Text);
                var contextTerms = structuredQuery.SearchTerms
                    .Where(term => term.Role == SearchTermRole.Context)
                    .Select(term => term.Text);
                Log($"   Ana hedefler: [{string.Join(", ", primaryTerms)}]");
                if (structuredQuery.FolderContextTerms.Count > 0) {
                    Log($"   Klasör bağlamı: [{string.Join(", ", structuredQuery.FolderContextTerms.Select(term => term.Text))}]");
                }
                Log($"   Alternatifler: [{string.Join(", ", alternativeTerms)}]");
                Log($"   İfadeler: [{string.Join(", ", phraseTerms)}]");
                Log($"   Yardımcı bağlam: [{string.Join(", ", contextTerms)}]");
            }

            Log($"   File Types: [{string.Join(", ", structuredQuery.FileTypes)}]");
            if (structuredQuery.HardExtensions.Any()) {
                Log($"   Zorunlu uzantılar: [{string.Join(", ", structuredQuery.HardExtensions)}]");
            }
            if (structuredQuery.SoftExtensions.Any()) {
                Log($"   Önerilen uzantılar: [{string.Join(", ", structuredQuery.SoftExtensions)}]");
            }

            if (structuredQuery.DateFilter != null) {
                var dateFilter = structuredQuery.DateFilter;
                var parts = new List<string>();
                if (dateFilter.CreatedAfter != null) parts.Add($"Created > {dateFilter.CreatedAfter}");
                if (dateFilter.CreatedBeforeExclusive != null) parts.Add($"Created < {dateFilter.CreatedBeforeExclusive}");
                if (dateFilter.ModifiedAfter != null) parts.Add($"Modified > {dateFilter.ModifiedAfter}");
                if (dateFilter.ModifiedBeforeExclusive != null) parts.Add($"Modified < {dateFilter.ModifiedBeforeExclusive}");
                if (parts.Count > 0) {
                    Log($"   📅 Date Filter: {string.Join(", ", parts)}");
                }
            }

            if (structuredQuery.SizeFilter != null) {
                Log($"   Size Filter: {structuredQuery.SizeFilter.MinMb}MB - {structuredQuery.SizeFilter.MaxMb}MB");
            }
            if (structuredQuery.FolderHints.Any()) {
                Log($"   Folder Hints: [{string.Join(", ", structuredQuery.FolderHints.Select(hint => hint.Name))}]");
            }
            Log($"   Include Folders: {structuredQuery.IncludeFolderContents}");
        }

        Log($"✅ Sonuç sayısı: {outcome.Results.Count}");
        if (outcome.Results.Count > 0) {
            var topResults = outcome.Results
                .Take(5)
                .Select(result => $"   • {result.Name} (skor: {result.Score:F0})");
            Log($"🏆 İlk {Math.Min(5, outcome.Results.Count)} sonuç:");
            foreach (var result in topResults) {
                Log(result);
            }
            return;
        }

        Log("⚠️ Hiç sonuç bulunamadı!");
    }

    private async Task RenderSearchResultsAsync(
        IReadOnlyList<SearchResult> results,
        bool startAtTop,
        long searchVersion,
        CancellationToken cancellationToken) {
        SearchingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;

        if (results.Count == 0) {
            NoResultsHint.Text = NoResultsHintText();
            CancelSearchThumbnailRequests();
            _searchResults.Clear();
            NoResultsPanel.Visibility = Visibility.Visible;
            ResultsList.Visibility = Visibility.Collapsed;
            ResultsGridScroll.Visibility = Visibility.Collapsed;
            return;
        }

        NoResultsPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = _isGridViewMode
            ? Visibility.Collapsed
            : Visibility.Visible;
        ResultsGridScroll.Visibility = _isGridViewMode
            ? Visibility.Visible
            : Visibility.Collapsed;

        var existing = new Dictionary<string, SearchResultViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var current in _searchResults) existing[current.FullPath] = current;

        if (existing.Count != 0) {
            var wanted = new HashSet<SearchResultViewModel>();
            foreach (var result in results)
                if (existing.TryGetValue(result.FullPath, out var item)) wanted.Add(item);
            if (wanted.Count == 0) {
                _searchResults.Clear();
                existing.Clear();
            } else {
                for (var i = _searchResults.Count - 1; i >= 0; i--)
                    if (!wanted.Contains(_searchResults[i])) _searchResults.RemoveAt(i);
            }
        }
        if (startAtTop) ScrollSearchResultsToTop();

        const int resultUpdateBudgetMilliseconds = 2;
        const int maxChangesPerBatch = 8;
        var firstFrame = Math.Min(results.Count, _isGridViewMode ? SearchGridColumns * 5 : 8);
        var firstFramePending = startAtTop && _searchResults.Count == 0;
        var batchStarted = Stopwatch.GetTimestamp();
        var changesInBatch = 0;

        async ValueTask YieldToInputIfNeededAsync() {
            if (firstFramePending) {
                if (_searchResults.Count < firstFrame) return;
                firstFramePending = false;
            } else if (++changesInBatch < maxChangesPerBatch &&
                Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds < resultUpdateBudgetMilliseconds) return;

            await WaitForSearchPresentationAsync(cancellationToken);
            if (!IsCurrentSearch(searchVersion)) throw new OperationCanceledException(cancellationToken);
            batchStarted = Stopwatch.GetTimestamp();
            changesInBatch = 0;
        }

        var slot = 0;
        foreach (var result in results) {
            cancellationToken.ThrowIfCancellationRequested();
            if (existing.Remove(result.FullPath, out var item)) {
                item.Score = result.Score;
                var highlightChanged = item.HighlightQuery != _resultHighlightQuery;
                item.HighlightQuery = _resultHighlightQuery;
                if (slot < _searchResults.Count && ReferenceEquals(_searchResults[slot], item)) {
                    slot++;
                    if (highlightChanged) await YieldToInputIfNeededAsync();
                    continue;
                }
                var currentIndex = _searchResults.IndexOf(item);
                if (currentIndex < 0) _searchResults.Insert(slot, item);
                else _searchResults.Move(currentIndex, slot);
            } else {
                _searchResults.Insert(slot, CreateSearchResultViewModel(result));
            }
            slot++;
            await YieldToInputIfNeededAsync();
        }

        CancelSearchThumbnailRequests();
        ReloadSearchThumbnails();
    }

    private bool HasCurrentFileSearch => SearchSurfaceVisible && !_tabSwitchInProgress &&
        !BrowsingApplications && _presentedFileQuery == SearchBox.Text;

    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) {
        if (HandleSearchScopeKey(e)) return;
        if (HandleSearchBoxSelectionKey(e.Key, Keyboard.Modifiers)) {
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Tab && HasCurrentFileSearch && _searchResults.Count > 0) {
            if (ResultsList.SelectedIndex < 0) SelectFileSearchResult(0);
            e.Handled = FocusSelectedFileSearchResult();
            RevealKeyboardCard(FileSearchFocusTarget(ResultsList.SelectedIndex));
            return;
        }
        if (e.Key == Key.Tab && FolderItemsShown) {
            e.Handled = FocusFolderItemsFromSearchBox();
            return;
        }
        if (!HasCurrentFileSearch && MoveFolderSelectionFromSearchBox(e.Key)) {
            e.Handled = true;
            return;
        }
        var selected = HasCurrentFileSearch ? ResultsList.SelectedIndex : -1;
        if (_isGridViewMode && selected >= 0 && MoveFileSearchGridSelection(selected, e.Key)) {
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Left or Key.Right) {
            HandleApplicationKey(e);
            return;
        }
        if (e.Key is not (Key.Up or Key.Down)) return;
        if (HandleApplicationKey(e)) return;
        if (!HasCurrentFileSearch || _searchResults.Count == 0) return;

        if (selected < 0) {
            MoveSearchSelection(-1, 0, focusFollows: false);
        } else if (e.Key == Key.Up && selected < (_isGridViewMode ? SearchGridColumns : 1)) {
            ClearFileSearchSelection();
        } else if (!_isGridViewMode) {
            var step = e.Key == Key.Down ? 1 : -1;
            var target = Math.Clamp(selected + step, 0, _searchResults.Count - 1);
            if (target != selected) MoveSearchSelection(selected, target, focusFollows: false);
        }
        e.Handled = true;
    }

    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) {
        if (HandleApplicationKey(e)) return;
        if (e.Key == Key.Enter) {
            var suggested = HasCurrentFileSearch && Keyboard.Modifiers == ModifierKeys.None && _searchResults.Count == 0 &&
                            ApplySearchSuggestion();
            if (suggested) {
                Log("💡 Arama önerisi uygulandı");
            } else if (HasCurrentFileSearch) {
                if (Keyboard.Modifiers == ModifierKeys.None && ResultsList.SelectedIndex < 0 && _searchResults.Count > 0)
                    SelectFileSearchResult(0);
                OpenSelected();
            } else if (Keyboard.Modifiers == ModifierKeys.None) {
                OpenSelectedFolderItem();
            }
            e.Handled = true;
        } else if (e.Key == Key.Escape) {
            if (!string.IsNullOrWhiteSpace(SearchBox.Text)) {
                SearchBox.Clear();
                e.Handled = true;
            } else {
                SafeClose();
            }
        }
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) {
        if (NameEditing) return;
        if (UiPreviewEnabled && e.Key == Key.F9) {
            CycleUiPreview();
            e.Handled = true;
            return;
        }

        if ((ApplicationOwnsCommands || StaleFileResults) && e.Key != Key.Escape) return;
        if (BrowsingApplications && e.Key == Key.Escape) {
            CloseApplicationBrowser();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape) {
            SafeClose();
            return;
        }

        bool ctrlPressed = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool altPressed = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        var targetPath = FocusedFileSearchPath ?? _hoveredItemPath ?? _selectedItemPath;

        if (ctrlPressed && HandleFileTransferKey(e, targetPath)) {
            e.Handled = true;
            return;
        }

        if (ctrlPressed && shiftPressed && e.Key == Key.N) {
            ContextMenu_NewFolder(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && KeyboardTargets(targetPath) is { Count: > 0 } renameTargets) {
            RenameItems(renameTargets);
            e.Handled = true;
            return;
        }
        
        if (e.Key == Key.Delete && KeyboardTargets(targetPath) is { Count: > 0 } deleteTargets) {
            DeleteItems(deleteTargets);
            e.Handled = true;
            return;
        }
        
        if (e.Key == Key.F5) {
            RefreshCurrentFolder();
            ShowFeedback("🔄 Yenilendi");
            e.Handled = true;
            return;
        }
        
        if (altPressed && e.Key == Key.Enter && !string.IsNullOrEmpty(targetPath)) {
            _fileOperations.ShowProperties(targetPath);
            e.Handled = true;
            return;
        }
    }
    
    private void ShowFeedback(string message) {
        Log($"💬 {message}");
    }
    
    private void CopyItemToInternalClipboard(string path, bool isCut) {
        _clipboardPath = path;
        _isCutOperation = isCut;
        
        if (!isCut && _cutItem != null) {
            _cutItem.IsCut = false;
            _cutItem = null;
        }
        
        var name = Path.GetFileName(path);
        var operation = isCut ? "✂️ Kesildi" : "📋 Kopyalandı";
        ShowFeedback($"{operation}: {name}");
    }
    
    private void PasteFromInternalClipboard() {
        if (string.IsNullOrEmpty(_clipboardPath)) {
            ShowFeedback("⚠️ Panoda öğe yok");
            return;
        }

        var targetFolder = _currentFolderPath ??
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        try {
            var result = _fileOperations.Paste(
                _clipboardPath,
                targetFolder,
                _isCutOperation);

            if (result.SourceKind == FileItemKind.Directory) {
                ShowFeedback(_isCutOperation
                    ? $"📁 Taşındı: {Path.GetFileName(result.DestinationPath)}"
                    : $"📁 Yapıştırıldı: {Path.GetFileName(result.DestinationPath)}");
            } else if (result.SourceKind == FileItemKind.File) {
                ShowFeedback(_isCutOperation
                    ? $"📄 Taşındı: {Path.GetFileName(result.DestinationPath)}"
                    : $"📄 Yapıştırıldı: {Path.GetFileName(result.DestinationPath)}");
            }

            if (_isCutOperation) {
                if (_cutItem != null) {
                    _desktopIcons.Remove(_cutItem);
                    _cutItem = null;
                }
                _clipboardPath = null;
                _isCutOperation = false;
            }

            RefreshCurrentFolder();
        } catch (Exception ex) {
            ShowFeedback($"❌ Yapıştırma hatası: {ex.Message}");
        }
    }

    private void RenameItemWithDialog(string path) {
        var currentName = Path.GetFileName(path);
        var dialog = new RenameDialog(currentName);
        dialog.Owner = this;
        
        if (dialog.ShowDialog() == true) {
            var newName = dialog.NewName;
            
            try {
                var operation = _fileOperations.Rename(path, newName);
                if (operation.SourceKind == FileItemKind.Directory) {
                    ShowFeedback($"📁 Adlandırıldı: {currentName} → {newName}");
                } else if (operation.SourceKind == FileItemKind.File) {
                    ShowFeedback($"📄 Adlandırıldı: {currentName} → {newName}");
                }
                UpdateItemInView(
                    path,
                    operation.DestinationPath,
                    newName);
            } catch (Exception ex) {
                ShowFeedback($"❌ Adlandırma hatası: {ex.Message}");
            }
        }
    }
    
    private void DeleteItem(string path) => DeleteWithUndo([path]);
    
    private void OpenSelected() {
        if (_startMenuCatalog != null && !SearchSurfaceVisible) return;
        if (!StaleFileResults && ResultsList.SelectedItem is SearchResultViewModel srvm) {
            OpenFile(srvm.FullPath);
        }
    }
    
    private void FileTile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
        if (StaleFileResults && sender is FrameworkElement { DataContext: SearchResultViewModel }) return;
        if (e.ClickCount == 2 && Keyboard.Modifiers == ModifierKeys.None &&
            sender is System.Windows.Controls.Button { Tag: string path }) {
            OpenFile(path);
            e.Handled = true;
        }
    }

    private void FileTile_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) {
        if (StaleFileResults && sender is FrameworkElement { DataContext: SearchResultViewModel }) return;
        if (e.Key is Key.Enter or Key.Space && Keyboard.Modifiers == ModifierKeys.None &&
            sender is System.Windows.Controls.Button { Tag: string path }) {
            OpenFromKeyboard(path);
            e.Handled = true;
        }
    }

    private void OpenFile(string path) {
        try {
            if (_fileOperations.GetItemKind(path) == FileItemKind.Directory) {
                _ = OpenFolderItemAsync(path);
            } else {
                _fileOperations.OpenFile(path);
            }
        } catch (Exception ex) {
            Log($"❌ Açılamadı: {path}: {ex.Message}");
            ShowErrorToast($"“{Path.GetFileName(path)}” açılamadı. {ex.Message}", "Birlikte aç", () => OpenWithReported(path));
        }
    }

    private void OpenWithReported(string path) {
        try {
            _fileOperations.OpenWith(path);
        } catch (Exception ex) {
            Log($"❌ Birlikte aç hatası: {ex.Message}");
            ShowErrorToast($"Birlikte aç başarısız: {ex.Message}");
        }
    }
    

    
    private const int MAX_FOLDER_ITEMS = 1000;

    private static readonly bool UiPreviewEnabled =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMNISPOT_UI_ONIZLEME"));
    private int _uiPreviewScene;

    private void CycleUiPreview() {
        _uiPreviewScene = (_uiPreviewScene + 1) % 6;
        CancelCurrentSearch();
        HideAllPanels();
        DeltaSyncWarningBanner.Visibility = Visibility.Collapsed;
        DeltaSyncPanel.Visibility = Visibility.Collapsed;
        DeltaSyncMinimized.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Collapsed;
        ResultsGridScroll.Visibility = Visibility.Collapsed;
        EmptyFolderPanel.Visibility = Visibility.Collapsed;

        switch (_uiPreviewScene) {
            case 1:
                DesktopIconsScroll.Visibility = Visibility.Collapsed;
                ShowPanel(ResultsContainer);
                ShowSearchingIndicator("önizleme");
                ShowFallbackWarning("Örnek: AI hizmetine ulaşılamadı, zaman aşımı (8 sn)");
                break;
            case 2:
                DesktopIconsScroll.Visibility = Visibility.Collapsed;
                ShowPanel(ResultsContainer);
                NoResultsPanel.Visibility = Visibility.Visible;
                NoResultsHint.Text = "Farklı anahtar kelimeler deneyin";
                ShowDeltaSyncWarning("Daha iyi sonuçlar için birkaç saniye bekleyin");
                break;
            case 3:
                DesktopIconsScroll.Visibility = Visibility.Collapsed;
                ShowPanel(ResultsContainer);
                ShowError("Bağlantı hatası", "Örnek: AI hizmetine bağlanılamadı. İnternet bağlantınızı kontrol edip tekrar deneyin.");
                UpdateDeltaSyncState(true);
                UpdateDeltaSyncProgress(420, 1000, 42);
                break;
            case 4:
                ResultsContainer.Visibility = Visibility.Collapsed;
                ShowPanel(DesktopIconsScroll);
                EmptyFolderTitle.Text = "'Önizleme' klasörü boş";
                EmptyFolderPanel.Visibility = Visibility.Visible;
                UpdateDeltaSyncState(true);
                MinimizeDeltaSync_Click(this, new RoutedEventArgs());
                DeltaSyncMinimizedText.Text = "%42";
                break;
            case 5:
                ResultsContainer.Visibility = Visibility.Collapsed;
                ShowPanel(DesktopIconsScroll);
                UpdateDeltaSyncState(true);
                break;
            default:
                ResultsContainer.Visibility = Visibility.Collapsed;
                ShowPanel(DesktopIconsScroll);
                break;
        }

        Log($"🎨 UI önizleme sahnesi {_uiPreviewScene}/5");
    }

    private static readonly int FolderOpenDebugDelayMs =
        int.TryParse(Environment.GetEnvironmentVariable("OMNISPOT_KLASOR_GECIKME_MS"), out var ms) && ms > 0 ? ms : 0;
    
    private const int THUMBNAIL_BATCH_SIZE = 20;

    private const int THUMBNAIL_PREFETCH_SCREENS = 1;


    private const int VIEWPORT_DEBOUNCE_MS = 100;
    
    private async Task<bool> LoadFolderContentsAsync(
        string folderPath,
        bool ensureSynchronized = false) {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token);
        var previous = Interlocked.Exchange(
            ref _folderLoadCancellation,
            cancellation);
        try {
            previous?.Cancel();
        } finally {
            previous?.Dispose();
        }

        try {
            var page = await _folderNavigation.OpenAsync(
                folderPath,
                MAX_FOLDER_ITEMS,
                ensureSynchronized,
                cancellation.Token);
            if (FolderOpenDebugDelayMs > 0) {
                await Task.Delay(FolderOpenDebugDelayMs, cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_folderLoadCancellation, cancellation)) {
                return false;
            }

            _thumbnailViewport?.Cancel();
            _desktopIcons.Clear();
            SetFolderLooksEmpty(false);

            var folderView = _folderViews.Get(folderPath);
            _currentFolderEntries = page.Entries;
            var items = BuildFolderItems(page.Entries, folderView);

            RetargetThumbnailViewport(items);

            foreach (var item in items) {
                _desktopIcons.Add(item);
            }

            UpdateEmptyFolderState(
                folderPath,
                items.Count,
                page.Entries.Count,
                folderView.Filter);

            if (page.Entries.Count == 0) {
                Log("   📂 Klasör boş");
            } else {
                Log($"   📊 {items.Count} öğe yüklendi" +
                    (folderView.Filter.IsActive ? $" ({page.Entries.Count} öğeden filtrelendi)" : string.Empty) +
                    (page.IsTruncated ? $" (limit: {MAX_FOLDER_ITEMS})" : string.Empty));
            }

            RecordFolderMetrics(folderPath, page.Entries.Count, page.IsTruncated);

            RebuildDesktopRows();
            AnimateFolderSwap(items.Count);

            return true;
        } catch (OperationCanceledException) {
            return false;
        } catch (Exception ex) {
            Log($"❌ Klasör içeriği yüklenemedi: {ex.Message}");
            return false;
        } finally {
            Interlocked.CompareExchange(
                ref _folderLoadCancellation,
                null,
                cancellation);
            cancellation.Dispose();
        }
    }

    private void InitializeThumbnailViewport() {
        _thumbnailViewport = new ThumbnailViewportScheduler(
            _thumbnailService,
            (icon, thumbnail, token) => {
                return Dispatcher.InvokeAsync(() => {
                    if (!token.IsCancellationRequested && CanApplyThumbnail(thumbnail)
                        && _desktopIcons.Contains(icon)) icon.Thumbnail = thumbnail;
                }, System.Windows.Threading.DispatcherPriority.Background).Task;
            },
            THUMBNAIL_SIZE,
            THUMBNAIL_BATCH_SIZE,
            THUMBNAIL_PREFETCH_SCREENS);

        _viewportDebounce.Interval =
            TimeSpan.FromMilliseconds(VIEWPORT_DEBOUNCE_MS);
        _viewportDebounce.Tick += (_, __) => {
            _viewportDebounce.Stop();
            UpdateThumbnailViewport();
        };

        DesktopIcons.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, __) => ScheduleViewportUpdate()));
        DesktopIconsScroll.SizeChanged += (_, __) => ScheduleViewportUpdate();
        DesktopIconsScroll.IsVisibleChanged += (_, __) => ScheduleViewportUpdate();

        InitializeThumbnailPolicy();
    }

    private void RetargetThumbnailViewport(IReadOnlyList<DesktopIconViewModel> items) {
        _thumbnailViewport?.Reset(items);
        ScheduleViewportUpdate();
    }

    private void ScheduleViewportUpdate() {
        if (_isPreparedForShutdown) return;
        _viewportDebounce.Stop();
        _viewportDebounce.Start();
    }

    private void UpdateThumbnailViewport() {
        if (_isPreparedForShutdown) return;
        if (!_appSettings.ThumbnailPreviewsEnabled || _thumbnailActivity.IsIdle) return;
        _thumbnailViewport?.Update(ComputeThumbnailViewport());
    }

    private ThumbnailViewport ComputeThumbnailViewport() {
        if (DesktopIconsScroll.Visibility != Visibility.Visible) return default;

        var count = _desktopIcons.Count;
        if (count == 0 || _desktopRows.Count == 0) return default;

        FrameworkElement? container = null;
        for (var i = 0; i < _desktopRows.Count && container == null; i++) {
            container = DesktopIcons.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
        }
        var scroll = DesktopScroll;
        if (container == null || scroll == null) return default;

        var rowHeight = container.ActualHeight + container.Margin.Top + container.Margin.Bottom;
        var viewportHeight = scroll.ViewportHeight;
        if (rowHeight <= 0 || viewportHeight <= 0) return default;

        var columns = DesktopColumns;
        var firstRow = Math.Max(0, (int)(scroll.VerticalOffset / rowHeight));
        var rows = (int)Math.Ceiling(viewportHeight / rowHeight) + 1;

        var first = Math.Min(count, firstRow * columns);
        var visible = Math.Min(count - first, rows * columns);
        return visible <= 0 ? default : new ThumbnailViewport(first, visible);
    }
    
    private void LoadFolderContents(string folderPath) {
        _ = LoadFolderContentsAsync(folderPath);
    }
    
    private async Task LoadFolderThumbnailAsync(DesktopIconViewModel icon) {
        try {
            if (!_appSettings.ThumbnailPreviewsEnabled || _thumbnailActivity.IsIdle) return;
            var thumbnail = await _thumbnailService.GetThumbnailAsync(icon.FullPath, THUMBNAIL_SIZE, _lifetimeCancellation.Token);
            if (thumbnail != null) {
                await Dispatcher.InvokeAsync(() => {
                    if (CanApplyThumbnail(thumbnail) && _desktopIcons.Contains(icon)) icon.Thumbnail = thumbnail;
                });
            }
        } catch { }
    }
    
    private string GetFileIcon(string filenameOrExtension) {
        var ext = filenameOrExtension.StartsWith(".") 
            ? filenameOrExtension.ToLowerInvariant() 
            : System.IO.Path.GetExtension(filenameOrExtension).ToLowerInvariant();
            
        return ext switch {
            ".pdf" => "pdf",
            ".doc" or ".docx" or ".odt" or ".rtf" => "doc",
            ".xls" or ".xlsx" or ".csv" or ".ods" => "sheet",
            ".ppt" or ".pptx" or ".odp" => "slides",
            ".txt" or ".md" or ".log" or ".json" or ".xml" => "text",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".heic" => "image",
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" => "audio",
            ".mp4" or ".avi" or ".mkv" or ".mov" or ".wmv" or ".webm" => "video",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "archive",
            ".exe" or ".msi" or ".bat" or ".cmd" => "app",
            ".lnk" or ".url" => "link",
            ".html" or ".htm" => "web",
            ".cs" or ".js" or ".ts" or ".py" or ".java" or ".cpp" or ".c" or ".h" or ".php" or ".xaml" or ".ps1" => "code",
            _ => "file"
        };
    }
    


    

    
    private void SettingsButton_Click(object sender, RoutedEventArgs e) {
        OpenSettings();
    }
    
    private void CloseButton_Click(object sender, RoutedEventArgs e) {
        SafeClose();
    }
    
    private void SafeClose() {
        if (_appSettings.MinimizeToTrayOnClose) {
            MinimizeToTray();
        } else {
            ForceExit();
        }
    }
    
    #region File Operations & Context Menu
    
    private void FileItem_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) {
        if (sender is FrameworkElement element) {
            if (element.DataContext is DesktopIconViewModel divm) {
                _hoveredItemPath = divm.FullPath;
                _hoveredItem = divm;
            } else if (element.Tag is string path) {
                _hoveredItemPath = path;
                _hoveredItem = _desktopIcons.FirstOrDefault(i => 
                    string.Equals(i.FullPath, path, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
    
    private void FileItem_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) {
        _hoveredItemPath = null;
        _hoveredItem = null;
    }
    
    private void FileItem_RightClick(object sender, MouseButtonEventArgs e) {
        if (sender is FrameworkElement element) {
            if (element.Tag is string path) {
                _selectedItemPath = path;
            } else if (element.DataContext is DesktopIconViewModel divm) {
                _selectedItemPath = divm.FullPath;
            } else if (element.DataContext is SearchResultViewModel srvm) {
                _selectedItemPath = srvm.FullPath;
            }
            Log($"📌 Seçilen öğe: {_selectedItemPath}");
        }
    }
    
    private void EmptyArea_RightClick(object sender, MouseButtonEventArgs e) {
        if (e.OriginalSource is ScrollViewer || e.OriginalSource is Grid) {
            _selectedItemPath = _currentFolderPath ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        }
    }
    
    private void ContextMenu_Open(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;
        OpenFile(path);
    }
    
    private void ContextMenu_OpenWith(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;

        try {
            _fileOperations.OpenWith(path);
            Log($"🔗 Birlikte aç: {path}");
        } catch (Exception ex) {
            Log($"❌ Birlikte aç hatası: {ex.Message}");
            ShowErrorToast($"Birlikte aç başarısız: {ex.Message}");
        }
    }

    private void ContextMenu_Copy(object sender, RoutedEventArgs e) {
        CopySelectionToClipboard(GetPathFromContextMenu(sender), isCut: false, fromMenu: true);
    }
    
    private void ContextMenu_Cut(object sender, RoutedEventArgs e) {
        CopySelectionToClipboard(GetPathFromContextMenu(sender), isCut: true, fromMenu: true);
    }
    
    private void ContextMenu_Paste(object sender, RoutedEventArgs e) {
        var item = sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } }
            ? GetFileItem(target).Item
            : null;
        PasteFromWindowsClipboard(GetFolderPath(item) ?? GetPasteDestination());
    }
    
    private void ContextMenu_Rename(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;
        var targets = MenuTargets(path);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => RenameItems(targets));
    }
    
    private void ContextMenu_Delete(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;
        DeleteItems(MenuTargets(path));
    }
    
    private void ContextMenu_OpenLocation(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;

        try {
            var directory = _fileOperations.GetItemKind(path) ==
                            FileItemKind.Directory
                ? path
                : Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(directory)) {
                _fileOperations.Reveal(path);
                Log($"📍 Konum açıldı: {directory}");
            }
        } catch (Exception ex) {
            Log($"❌ Konum açma hatası: {ex.Message}");
        }
    }

    private void ContextMenu_Properties(object sender, RoutedEventArgs e) {
        var path = GetPathFromContextMenu(sender);
        if (string.IsNullOrEmpty(path)) return;

        try {
            _fileOperations.ShowProperties(path);
            Log($"ℹ️ Özellikler açıldı: {Path.GetFileName(path)}");
        } catch (Exception ex) {
            Log($"❌ Özellikler açma hatası: {ex.Message}");
        }
    }

    private string? GetPathFromContextMenu(object sender) {
        if (sender is MenuItem menuItem && menuItem.Parent is ContextMenu contextMenu) {
            if (contextMenu.PlacementTarget is FrameworkElement element) {
                if (element.Tag is string tagPath) {
                    return tagPath;
                }
                if (element is System.Windows.Controls.ListViewItem listViewItem && listViewItem.Content is SearchResultViewModel srvm) {
                    return srvm.FullPath;
                }
                if (element.DataContext is SearchResultViewModel srvm2) {
                    return srvm2.FullPath;
                }
                if (element.DataContext is DesktopIconViewModel divm) {
                    return divm.FullPath;
                }
            }
        }
        
        return _selectedItemPath;
    }
    
    private void ContextMenu_NewFolder(object sender, RoutedEventArgs e) => BeginNewItem(folder: true);

    private void ContextMenu_NewTextFile(object sender, RoutedEventArgs e) => BeginNewItem(folder: false);

    private void ContextMenu_Refresh(object sender, RoutedEventArgs e) {
        RefreshCurrentFolder();
    }
    
    private void RefreshCurrentFolder() {
        if (_currentFolderPath != null) {
            LoadFolderContents(_currentFolderPath);
        } else {
            LoadDesktopIcons();
        }
    }
    
    private void RefreshFolderContaining(string itemPath) {
        var parentFolder = Path.GetDirectoryName(itemPath);
        if (string.IsNullOrEmpty(parentFolder)) {
            RefreshCurrentFolder();
            return;
        }
        
        if (_currentFolderPath != null && 
            string.Equals(parentFolder.TrimEnd('\\', '/'), _currentFolderPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) {
            LoadFolderContents(_currentFolderPath);
        }
        else if (_currentFolderPath == null) {
            LoadDesktopIcons();
        }
        else {
            RefreshCurrentFolder();
        }
    }
    
    private void UpdateItemInView(string oldPath, string newPath, string newName) {
        var icon = _desktopIcons.FirstOrDefault(i => 
            string.Equals(i.FullPath, oldPath, StringComparison.OrdinalIgnoreCase));
        
        if (icon != null) {
            icon.Name = newName;
            icon.FullPath = newPath;
            Log($"✅ Görünüm güncellendi: {newName}");
        } else {
            RefreshCurrentFolder();
        }
    }
    
    private void RemoveItemFromView(string path) {
        var icon = _desktopIcons.FirstOrDefault(i => 
            string.Equals(i.FullPath, path, StringComparison.OrdinalIgnoreCase));
        
        if (icon != null) {
            _desktopIcons.Remove(icon);
            ForgetRemovedFolderItem(path);
            Log($"✅ Görünümden kaldırıldı: {Path.GetFileName(path)}");
        }
    }
    
    #endregion
}
