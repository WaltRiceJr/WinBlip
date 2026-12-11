using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace WinBlip;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // One WinBlip per mode: a second launch (a pinned shortcut, a toast clicked from
        // Action Center) hands its activation to the one already holding the connection.
        var demo = args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
        var instance = AppInstance.FindOrRegisterForKey(demo ? "WinBlip.demo" : "WinBlip.main");
        if (!instance.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Blocking an STA thread directly on a WinRT async call deadlocks; hop off it.
            Task.Run(() => instance.RedirectActivationToAsync(activation).AsTask()).Wait(TimeSpan.FromSeconds(5));
            return;
        }

        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            var app = new App(demo, instance);
            GC.KeepAlive(app);
        });
    }
}
