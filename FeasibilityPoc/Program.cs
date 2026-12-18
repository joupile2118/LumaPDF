using FeasibilityPoc.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace FeasibilityPoc;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Must execute before any WinRT/XAML initialization so unpackaged Windows Shell binds
        // all windows and pinned taskbar shortcuts to a single deterministic AppUserModelID.
        // Inside an MSIX container, Windows manages package identity natively.
        TaskbarIdentity.InitializeProcessIdentity();
        WinRT.ComWrappersSupport.InitializeComWrappers();

        string[] effectiveArgs = MergePackagedActivatedArgs(args);
        AppOptions startupOptions = AppOptions.Parse(effectiveArgs);
        SingleInstanceCoordinator? coordinator = null;

        if (!startupOptions.Benchmark)
        {
            if (!SingleInstanceCoordinator.TryAcquirePrimaryOrForward(effectiveArgs, out coordinator))
            {
                // Activation was cleanly forwarded to the primary Luma PDF process.
                return;
            }
        }

        try
        {
            Application.Start(_ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App(startupOptions, effectiveArgs, coordinator);
            });
        }
        finally
        {
            coordinator?.Dispose();
        }
    }

    private static string[] MergePackagedActivatedArgs(string[] cliArgs)
    {
        if (!TaskbarIdentity.HasPackageIdentity)
            return cliArgs;

        try
        {
            AppActivationArguments activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.File &&
                activated.Data is IFileActivatedEventArgs fileArgs &&
                fileArgs.Files.Count > 0)
            {
                var merged = new List<string>(cliArgs.Length + fileArgs.Files.Count);
                merged.AddRange(cliArgs);
                foreach (var item in fileArgs.Files)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path))
                        merged.Add(item.Path);
                }
                return merged.ToArray();
            }
        }
        catch
        {
            // Never fail cold startup if packaged activation args are unavailable.
        }

        return cliArgs;
    }
}
