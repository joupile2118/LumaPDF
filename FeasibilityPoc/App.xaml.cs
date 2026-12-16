using Microsoft.UI.Xaml;
using FeasibilityPoc.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace FeasibilityPoc;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }
    
    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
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

    private static void LogCrash(string context, Exception? ex, string? message = null)
    {
        try
        {
            string entry = $"[{DateTimeOffset.Now:O}] [{context}] {ex}\n{message}\n\n";
            TraceLog.Write($"{context}: {ex?.GetType().Name}: {ex?.Message ?? message}");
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

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        TraceLog.Write("OnLaunched");
        MainWindow = new MainWindow();
        MainWindow.Activate();
        TraceLog.Write("MainWindow activated");
    }
}
