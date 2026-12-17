using FeasibilityPoc.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace FeasibilityPoc;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Must execute before any WinRT/XAML initialization so Windows Shell binds all windows
        // and pinned taskbar shortcuts to a single deterministic AppUserModelID.
        TaskbarIdentity.InitializeProcessIdentity();

        AppOptions startupOptions = AppOptions.Parse(args);
        SingleInstanceCoordinator? coordinator = null;

        if (!startupOptions.Benchmark)
        {
            if (!SingleInstanceCoordinator.TryAcquirePrimaryOrForward(args, out coordinator))
            {
                // Activation was cleanly forwarded to the primary Luma PDF process.
                return;
            }
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App(startupOptions, coordinator);
            });
        }
        finally
        {
            coordinator?.Dispose();
        }
    }
}
