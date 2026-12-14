using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using WinBlip.Core.Services;
using WinBlip.Services;

namespace WinBlip;

public partial class App : Application
{
    private readonly bool _demo;
    private readonly AppInstance _instance;
    private readonly Notifier _notifier = new();
    private DispatcherQueue? _ui;
    private MainWindow? _window;

    public App(bool demo, AppInstance instance)
    {
        _demo = demo;
        _instance = instance;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // A messenger that lives in the tray should survive a bad row; note it and carry on.
            Log(e.Exception);
            e.Handled = true;
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        var host = new AppHost(_demo);
        _notifier.Register();
        _window = new MainWindow(host, _notifier);
        _instance.Activated += (_, e) => _ui.TryEnqueue(() => OnActivated(e));

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        _window.Activate();
        // Started by a click on an old toast in Action Center: go where it points.
        if (activation.Kind == ExtendedActivationKind.AppNotification && activation.Data is AppNotificationActivatedEventArgs toast)
            _notifier.Handle(toast);

        try { await host.RestartAsync(); }
        catch (Exception e) { Log(e); }
    }

    /// <summary>A second launch was redirected here: come to the front.</summary>
    private void OnActivated(AppActivationArguments e)
    {
        if (e.Kind == ExtendedActivationKind.AppNotification && e.Data is AppNotificationActivatedEventArgs toast)
            _notifier.Handle(toast);
        else
            _window?.ShowAndActivate();
    }

    private static void Log(Exception e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LocalDir);
            File.AppendAllText(Path.Combine(AppPaths.LocalDir, "errors.log"), $"{DateTime.Now:s}  {e}\n\n");
        }
        catch (Exception) { }
    }
}
