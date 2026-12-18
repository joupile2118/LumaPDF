using FeasibilityPoc.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FeasibilityPoc;

/// <summary>
/// Single-process, multi-window application coordinator for Luma PDF.
/// </summary>
public partial class App : Application
{
    private readonly AppOptions _startupOptions;
    private readonly string[] _startupArgs;
    private readonly SingleInstanceCoordinator? _singleInstanceCoordinator;
    private readonly List<MainWindow> _openWindows = new();
    private DispatcherQueue? _uiDispatcher;

    public static App CurrentApp => (App)Current;
    public static MainWindow? ActiveWindow { get; private set; }
    public static MainWindow? MainWindow => ActiveWindow;
    public static IReadOnlyList<MainWindow> OpenWindows => CurrentApp._openWindows;
    public static event Action? WorkspaceChanged;

    public ReaderThemePreference GlobalThemePreference { get; private set; }
    public MenuBarStandard GlobalMenuBarStandard { get; private set; } = MenuBarStandard.Microsoft;

    public App() : this(null, null, null)
    {
    }

    internal App(AppOptions? startupOptions, string[]? startupArgs, SingleInstanceCoordinator? coordinator)
    {
        _startupArgs = startupArgs ?? Environment.GetCommandLineArgs().Skip(1).ToArray();
        _startupOptions = startupOptions ?? AppOptions.Parse(_startupArgs);
        _singleInstanceCoordinator = coordinator;
        GlobalThemePreference = ParseTheme(_startupOptions.Theme);
        GlobalMenuBarStandard = ParseMenuBarStandard(_startupOptions.MenuBar);

        InitializeComponent();
        TraceLog.Write("App constructed");

        UnhandledException += (_, e) => LogCrash("Xaml.UnhandledException", e.Exception, e.Message);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception);
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        TraceLog.Write("OnLaunched");
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        _singleInstanceCoordinator?.StartListening(OnExternalActivationReceived);

        List<string> startupFiles = ExtractPdfPaths(_startupArgs, _startupOptions.FilePath, Environment.CurrentDirectory);
        string? firstFile = startupFiles.Count > 0 ? startupFiles[0] : _startupOptions.FilePath;
        MainWindow initialWindow = CreateAndActivateWindow(_startupOptions, initialFilePath: firstFile, cascadeFrom: null);
        if (startupFiles.Count > 1)
        {
            string[] extraFiles = startupFiles.Skip(1).ToArray();
            _uiDispatcher?.TryEnqueue(() => _ = initialWindow.OpenExternalFilesAndActivateAsync(extraFiles));
        }
        TraceLog.Write("Initial MainWindow activated");
    }

    public MainWindow CreateAndActivateWindow(
        AppOptions? options = null,
        string? initialFilePath = null,
        MainWindow? cascadeFrom = null,
        int? restorePage = null,
        double restoreRatio = 0.0,
        PointInt32? tearOutCursorPoint = null)
    {
        var window = new MainWindow(
            options,
            initialFilePath,
            cascadeFrom ?? ActiveWindow,
            restorePage,
            restoreRatio,
            tearOutCursorPoint);

        RegisterWindow(window);
        window.Activate();
        window.BringToFront();
        NotifyWorkspaceChanged();
        return window;
    }

    internal void RegisterWindow(MainWindow window)
    {
        if (!_openWindows.Contains(window))
            _openWindows.Add(window);
        ActiveWindow = window;
    }

    internal void UnregisterWindow(MainWindow window)
    {
        _openWindows.Remove(window);
        if (ReferenceEquals(ActiveWindow, window))
            ActiveWindow = _openWindows.Count > 0 ? _openWindows[^1] : null;

        NotifyWorkspaceChanged();

        if (_openWindows.Count == 0)
        {
            _singleInstanceCoordinator?.Dispose();
        }
    }

    internal void NotifyWindowActivated(MainWindow window)
    {
        if (_openWindows.Contains(window))
            ActiveWindow = window;
    }

    public static void NotifyWorkspaceChanged()
    {
        try
        {
            WorkspaceChanged?.Invoke();
        }
        catch
        {
            // Menu refresh subscribers must never disrupt window state transitions.
        }
    }

    public bool TryActivateExistingDocument(string fullPath, out MainWindow? ownerWindow)
    {
        ownerWindow = null;
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        string normalized;
        try { normalized = Path.GetFullPath(fullPath); }
        catch { return false; }

        foreach (MainWindow window in _openWindows)
        {
            if (window.TryActivateDocumentByPath(normalized))
            {
                ownerWindow = window;
                return true;
            }
        }

        return false;
    }

    public void SetGlobalThemePreference(ReaderThemePreference preference)
    {
        GlobalThemePreference = preference;
        foreach (MainWindow window in _openWindows.ToArray())
            window.SetThemePreference(preference);
    }

    public void SetGlobalMenuBarStandard(MenuBarStandard standard)
    {
        if (GlobalMenuBarStandard == standard)
            return;
        GlobalMenuBarStandard = standard;
        foreach (MainWindow window in _openWindows.ToArray())
            window.SetMenuBarStandard(standard);
    }

    public void BringAllWindowsToFront(MainWindow? activeFirst)
    {
        foreach (MainWindow window in _openWindows.ToArray())
        {
            if (!ReferenceEquals(window, activeFirst))
                window.BringToFront();
        }
        activeFirst?.BringToFront();
    }

    public void CycleGlobalThemePreference()
    {
        bool systemDark = IsSystemThemeDark();
        ReaderThemePreference next = GlobalThemePreference switch
        {
            ReaderThemePreference.System => systemDark ? ReaderThemePreference.Light : ReaderThemePreference.Dark,
            ReaderThemePreference.Light => systemDark ? ReaderThemePreference.Dark : ReaderThemePreference.System,
            ReaderThemePreference.Dark => systemDark ? ReaderThemePreference.System : ReaderThemePreference.Light,
            _ => ReaderThemePreference.System
        };
        SetGlobalThemePreference(next);
    }

    public async Task RequestExitAllWindowsAsync()
    {
        foreach (MainWindow window in _openWindows.ToArray())
        {
            if (!await window.RequestCloseWindowWithConfirmationAsync())
                return;
        }
    }

    private void OnExternalActivationReceived(string[] rawArgs, string workingDirectory)
    {
        _uiDispatcher?.TryEnqueue(async () =>
        {
            try
            {
                await HandleExternalActivationOnUiThreadAsync(rawArgs, workingDirectory);
            }
            catch (Exception ex)
            {
                LogCrash("ExternalActivation", ex);
            }
        });
    }

    private async Task HandleExternalActivationOnUiThreadAsync(string[] rawArgs, string workingDirectory)
    {
        AppOptions incomingOptions = AppOptions.Parse(rawArgs);
        List<string> requestedPdfPaths = ExtractPdfPaths(rawArgs, incomingOptions.FilePath, workingDirectory);

        if (requestedPdfPaths.Count == 0)
        {
            // No file arguments: user launched LumaPDF again (e.g. Shift+Click taskbar icon,
            // taskbar "Luma PDF" jump-list action, or double-clicking LumaPDF.exe) -> open a new window.
            CreateAndActivateWindow(incomingOptions, initialFilePath: null, cascadeFrom: ActiveWindow);
            return;
        }

        var remainingPaths = new List<string>(requestedPdfPaths.Count);
        MainWindow? lastActivatedExisting = null;
        foreach (string pdfPath in requestedPdfPaths)
        {
            if (TryActivateExistingDocument(pdfPath, out MainWindow? existingOwner))
                lastActivatedExisting = existingOwner;
            else
                remainingPaths.Add(pdfPath);
        }

        if (remainingPaths.Count == 0)
        {
            lastActivatedExisting?.BringToFront();
            return;
        }

        MainWindow? targetWindow = ActiveWindow ?? (_openWindows.Count > 0 ? _openWindows[^1] : null);
        if (targetWindow is null)
        {
            MainWindow created = CreateAndActivateWindow(incomingOptions, initialFilePath: remainingPaths[0], cascadeFrom: null);
            if (remainingPaths.Count > 1)
                await created.OpenExternalFilesAndActivateAsync(remainingPaths.Skip(1).ToArray());
        }
        else
        {
            await targetWindow.OpenExternalFilesAndActivateAsync(remainingPaths);
        }
    }

    private static List<string> ExtractPdfPaths(string[] rawArgs, string? parsedPrimaryPath, string workingDirectory)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            string trimmed = candidate.Trim().Trim('"');
            if (trimmed.StartsWith('-'))
                return;

            try
            {
                string full = !string.IsNullOrWhiteSpace(workingDirectory) && !Path.IsPathRooted(trimmed)
                    ? Path.GetFullPath(Path.Combine(workingDirectory, trimmed))
                    : Path.GetFullPath(trimmed);

                if (File.Exists(full) && seen.Add(full))
                    results.Add(full);
            }
            catch
            {
                // Ignore malformed CLI path candidates.
            }
        }

        TryAddCandidate(parsedPrimaryPath);
        foreach (string arg in rawArgs)
        {
            if (arg.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                TryAddCandidate(arg);
        }

        return results;
    }

    private static ReaderThemePreference ParseTheme(string? theme) => theme?.ToLowerInvariant() switch
    {
        "light" => ReaderThemePreference.Light,
        "dark" => ReaderThemePreference.Dark,
        _ => ReaderThemePreference.System
    };

    private static MenuBarStandard ParseMenuBarStandard(string? menuBar) => menuBar?.ToLowerInvariant() switch
    {
        "apple" or "macos" => MenuBarStandard.Apple,
        _ => MenuBarStandard.Microsoft
    };

    private static bool IsSystemThemeDark()
    {
        try
        {
            var uiSettings = new UISettings();
            Color bg = uiSettings.GetColorValue(UIColorType.Background);
            return bg.R < 128 && bg.G < 128 && bg.B < 128;
        }
        catch
        {
            return Current.RequestedTheme == ApplicationTheme.Dark;
        }
    }

    private static void LogCrash(string context, Exception? ex, string? message = null)
    {
        try
        {
            string entry = $"[{DateTimeOffset.Now:O}] [{context}] {ex}\n{message}\n\n";
            string detail = !string.IsNullOrWhiteSpace(ex?.Message) ? ex!.Message : (message ?? string.Empty);
            TraceLog.Write($"{context}: {ex?.GetType().Name} (0x{ex?.HResult ?? 0:X8}): {detail}\n{ex}");
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LumaPDF",
                "Logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "crash.log");
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Logging must never mask the original failure.
        }
    }
}
