using System.IO;
using System.Reflection;
using SmartFileLauncher.Core.Application.Connectivity;
using SmartFileLauncher.Core.Application.Files;
using SmartFileLauncher.Core.Application.Indexing;
using SmartFileLauncher.Core.ChangeFeed.Ipc;
using SmartFileLauncher.Core.Application.Search;
using SmartFileLauncher.Core.Application.Settings;
using SmartFileLauncher.Core.Diagnostics;
using SmartFileLauncher.Core.Search;
using SmartFileLauncher.Core.Services;
using SmartFileLauncher.UI.Services;
using SmartFileLauncher.UI.ViewModels;
using SmartFileLauncher.UI.Views;

namespace SmartFileLauncher.UI.Composition;

public sealed class ApplicationCompositionRoot : IDisposable
{
    private readonly ApplicationLog _log;
    private readonly AppSettings _settings;
    private readonly ISettingsApplicationService _settingsApplication;
    private readonly IIndexMaintenanceService _indexMaintenance;
    private readonly IIndexLifecycleService _indexLifecycle;
    private readonly IIndexedLocationProvider _indexedLocations;
    private readonly ISearchApplicationService _search;
    private readonly ISearchDiagnosticsService _searchDiagnostics;
    private readonly IThumbnailService _thumbnails;
    private readonly IFolderNavigationService _folderNavigation;
    private readonly IConnectivityMonitor _connectivity;
    private readonly IFileOperationService _fileOperations;
    private readonly LocalOpenHistory? _openHistory;
    private readonly SearchEvaluationLog? _evaluationLog;
    private volatile AppSettings _activeSettings;
    private readonly IApplicationShellService _shell;
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly ApplicationStartupOptions _startupOptions;
    private readonly MeasurementRunLayout? _measurementRun;
    private bool _windowCreated;
    private bool _disposed;

    public ApplicationCompositionRoot()
        : this(ApplicationStartupOptions.Default, null)
    {
    }

    internal ApplicationCompositionRoot(
        ApplicationStartupOptions startupOptions,
        MeasurementRunLayout? measurementRun)
    {
        _startupOptions = startupOptions ?? throw new ArgumentNullException(nameof(startupOptions));
        _measurementRun = measurementRun;
        if (_startupOptions.IsMeasurement != (_measurementRun != null))
        {
            throw new ArgumentException(
                "Ölçüm profili ile koşum düzeni birlikte verilmelidir.",
                nameof(measurementRun));
        }

        _log = new ApplicationLog(
            _startupOptions.Profile == MeasurementProfile.ProductionCopy);
        var appDataDirectory = _measurementRun?.SettingsDirectory ??
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "OmniSpot");
        IStartupRegistration startupRegistration = _measurementRun == null
            ? new WindowsStartupRegistration(_log.Write)
            : new DisabledStartupRegistration();
        var settingsStore = new JsonSettingsStore(
            Path.Combine(appDataDirectory, "settings.json"));
        _settingsApplication = new SettingsApplicationService(
            settingsStore,
            startupRegistration);
        _settings = _startupOptions.Profile == MeasurementProfile.ProductionCopy
            ? settingsStore.LoadStrict()
            : settingsStore.Load();
        _activeSettings = _settings;
        var tokenizer = new BasicTokenizer();
        var searchStateLayout = _measurementRun == null || _settings.CompactSearchStateEnabled
            ? SearchStateLayout.Compact
            : SearchStateLayout.Legacy;
        var indexManager = _measurementRun == null ? null
            : IndexManager.CreateWithDatabasePath(
                _measurementRun.DatabasePath,
                tokenizer,
                enforceMeasurementPathSafety:
                    _startupOptions.Profile == MeasurementProfile.EmptyProduction,
                skipReparsePoints:
                    _startupOptions.Profile == MeasurementProfile.ProductionCopy,
                layout: searchStateLayout);
        IIndexedLocationProvider locationProvider = _measurementRun == null
            ? Environment.GetEnvironmentVariable("OMNISPOT_INDEX_ROOTS") is { Length: > 0 } overrideRoots
                ? new EnvironmentRootsIndexedLocationProvider(overrideRoots)
                : Environment.GetEnvironmentVariable("OMNISPOT_INDEX_USER_PROFILE") == "1"
                    ? new UserProfileIndexedLocationProvider()
                    : new IndexedLocationProvider()
            : _startupOptions.Profile == MeasurementProfile.EmptyProduction
                ? new FixedIndexedLocationProvider(_measurementRun.CorpusPath!)
                : new IndexedLocationProvider();
        if (_measurementRun == null &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMNISPOT_INDEX_ROOTS")) &&
            Environment.GetEnvironmentVariable("OMNISPOT_INDEX_USER_PROFILE") != "1")
            locationProvider = new SettingsIndexedLocationProvider(_settings, locationProvider);
        _indexedLocations = locationProvider;
        var methodOverride = Environment.GetEnvironmentVariable("OMNISPOT_INDEX_METHOD");
        _indexLifecycle = _measurementRun == null
            ? new VolumeIndexLifecycleService(new ChangeFeedClientChannel(), locationProvider,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmniSpot", "index.v2.live"), _settings.IndexBuild,
                removeUnusedSnapshots: locationProvider is SettingsIndexedLocationProvider && _settings.IndexedFolders is { Count: > 0 },
                policy: new SettingsIndexVolumePolicy(_settings, methodOverride))
            : new IndexLifecycleService(indexManager!, locationProvider, preferDirectoryEnumeration: methodOverride?.ToLowerInvariant() switch
            {
                "mft" => false,
                "directory" => true,
                _ => _settings.IndexingMethod != IndexScanMethod.Mft
            });
        if (_indexLifecycle is VolumeIndexLifecycleService volumeIndex) volumeIndex.Preload();
        var indexMaintenance = new IndexMaintenanceService(
            _indexLifecycle.DatabasePath,
            _indexLifecycle is SharedIndexLifecycleService shared ? () => shared.CatalogDirectory : null);
        _indexMaintenance = _measurementRun == null
            ? indexMaintenance
            : new MeasurementIndexMaintenanceService(
                indexMaintenance,
                _startupOptions.ProfileName ?? "ölçüm",
                _startupOptions.Profile == MeasurementProfile.ProductionCopy);

        var scoring = new BasicScoringStrategy();
        if (_measurementRun == null)
            _openHistory = new LocalOpenHistory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmniSpot", "open-history.db"),
                _log.Write);
        var standardSearch = new SearchEngine(
            _indexLifecycle.CreateSearchState,
            tokenizer,
            scoring, literalNamesOnly: _measurementRun == null);
        var advancedSearch = new AdvancedSearchEngine(
            _indexLifecycle.CreateSearchState,
            tokenizer,
            scoring);
        var aiCredentials = _measurementRun == null ? AiCredentials.Load(_log.Write) : null;
        _evaluationLog = _measurementRun == null
            ? new SearchEvaluationLog(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OmniSpot", "evaluation", "searches.jsonl"),
                () => _activeSettings.SearchEvaluationLogEnabled,
                Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion ?? "",
                IntentParser.PromptVersion,
                _log.Write)
            : null;
        var evaluationLog = _evaluationLog;
        var intentParser = new IntentParser(_log.Write,
            intentApiKey: aiCredentials?.IntentApiKey,
            keywordApiKey: aiCredentials?.KeywordApiKey,
            responseObserver: evaluationLog == null ? null : evaluationLog.ObserveResponse);

        ISearchApplicationService search = new SearchApplicationService(
            standardSearch.Search,
            advancedSearch.Search,
            intentParser.ParseWithGroqEffortAsync,
            intentParser.ParseIntent,
            standardSearch.SearchPage,
            standardSearch.CountMatches,
            literalRanking: _openHistory == null ? null : () => _openHistory.Snapshot,
            standardSuggestion: standardSearch.SuggestQuery);
        _search = evaluationLog == null ? search : evaluationLog.Wrap(search);
        _searchDiagnostics = new SearchDiagnosticsService(
            tokenizer,
            _indexLifecycle.CreateSearchState);
        _thumbnails = new ThumbnailService(
            _log.Write,
            _measurementRun?.ThumbnailCachePath);
        _folderNavigation = new FolderNavigationService(
            new FolderBrowserService(
                skipReparsePoints:
                    _startupOptions.Profile is
                        MeasurementProfile.EmptyProduction or MeasurementProfile.ProductionCopy),
            () => _indexLifecycle.ReconciliationStatus,
            _indexLifecycle.EnsureSyncedAsync);
        _connectivity = new ConnectivityMonitor();
        var openHistory = _openHistory;
        var fileOperations = new FileOperationService(_indexLifecycle,
            openHistory == null && evaluationLog == null ? null : opened =>
            {
                openHistory?.RecordOpened(opened);
                evaluationLog?.RecordOpened(opened);
            });
        _fileOperations = _measurementRun == null
            ? fileOperations
            : _startupOptions.Profile == MeasurementProfile.ProductionCopy
                ? new ReadOnlyFileOperationService(fileOperations)
                : new RootScopedFileOperationService(
                    fileOperations,
                    _measurementRun.CorpusPath!);
        _shell = new ApplicationShellService(
            new GlobalHotkeyService(),
            _log.Write);
        _mainWindowViewModel = new MainWindowViewModel();
    }

    public MainWindow CreateMainWindow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_windowCreated)
        {
            throw new InvalidOperationException("Ana pencere yalnız bir kez oluşturulabilir.");
        }

        _windowCreated = true;
        var openHistory = _openHistory;
        var evaluationLog = _evaluationLog;
        var window = new MainWindow(
            _mainWindowViewModel,
            _settings,
            _settingsApplication,
            _indexMaintenance,
            _indexLifecycle,
            _indexedLocations,
            _search,
            _searchDiagnostics,
            _thumbnails,
            _folderNavigation,
            _connectivity,
            _fileOperations,
            _shell,
            _log,
            _startupOptions,
            _measurementRun,
            recordFolderOpened: openHistory == null && evaluationLog == null ? null : opened =>
            {
                openHistory?.RecordOpened(opened);
                evaluationLog?.RecordFolderOpened(opened);
            },
            startMenuShell: new WindowsStartMenuShell(),
            folderSortsPath: _measurementRun == null
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OmniSpot",
                    "folder-views.json")
                : null);
        window.SettingsApplied += (_, settings) => _activeSettings = settings;
        return window;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shell.Dispose();
        _connectivity.Dispose();
        _indexLifecycle.Dispose();
        _openHistory?.Dispose();
        _measurementRun?.Dispose();
    }

    private sealed class DisabledStartupRegistration : IStartupRegistration
    {
        public void Apply(bool enabled)
        {
        }
    }

    private sealed class UserProfileIndexedLocationProvider : IIndexedLocationProvider
    {
        public IndexLocations Resolve()
        {
            var standard = new IndexedLocationProvider().Resolve();
            return new IndexLocations(
                standard.DesktopPath,
                new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) });
        }
    }

    private sealed class FixedIndexedLocationProvider(string rootPath)
        : IIndexedLocationProvider
    {
        public IndexLocations Resolve()
        {
            return new IndexLocations(rootPath, new[] { rootPath });
        }
    }

    private sealed class EnvironmentRootsIndexedLocationProvider(string roots)
        : IIndexedLocationProvider
    {
        public IndexLocations Resolve()
        {
            var standard = new IndexedLocationProvider().Resolve();
            var rootPaths = roots
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new IndexLocations(standard.DesktopPath, rootPaths);
        }
    }

    internal sealed class MeasurementIndexMaintenanceService(
        IIndexMaintenanceService inner,
        string profileName,
        bool blockOpenIndexFolder)
        : IIndexMaintenanceService
    {
        public IndexStorageStatus GetStatus() => inner.GetStatus();

        public bool OpenIndexFolder()
        {
            if (blockOpenIndexFolder)
            {
                throw new InvalidOperationException(
                    $"İndeks klasörü {profileName} profilinde devre dışıdır.");
            }

            return inner.OpenIndexFolder();
        }

        public void ScheduleRebuild()
        {
            throw new InvalidOperationException(
                $"İndeks yeniden oluşturma {profileName} profilinde devre dışıdır.");
        }

        public void ScheduleRestart()
        {
            throw new InvalidOperationException(
                $"Yeniden başlatma {profileName} profilinde devre dışıdır.");
        }
    }
}
