using WinBlip.Core.Bridge;
using WinBlip.Core.Services;

namespace WinBlip.Services;

/// <summary>The app's long-lived pieces, rebuilt together when the connection settings change.</summary>
public sealed class AppHost
{
    private readonly JsonStore<AppSettings> _settingsStore;
    private readonly JsonStore<AppState> _stateStore;

    public bool Demo { get; }
    public AppSettings Settings { get; private set; }
    public AppState State { get; }
    public BlipSession? Session { get; private set; }
    public MediaCache? Media { get; private set; }

    /// <summary>Raised after <see cref="Session"/> was replaced (or cleared); subscribers re-attach.</summary>
    public event Action? SessionChanged;

    public AppHost(bool demo)
    {
        Demo = demo;
        if (demo)
        {
            // The demo keeps its own state so it can never disturb real read marks or settings.
            var sandbox = Path.Combine(Path.GetTempPath(), "WinBlip-demo");
            AppPaths.ConfigDir = sandbox;
            AppPaths.LocalDir = sandbox;
        }
        _settingsStore = new JsonStore<AppSettings>(Path.Combine(AppPaths.ConfigDir, "settings.json"));
        _stateStore = new JsonStore<AppState>(Path.Combine(AppPaths.LocalDir, "state.json"));
        Settings = _settingsStore.Load();
        State = _stateStore.Load();
        State.ReadMarks = new Dictionary<string, string>(State.ReadMarks, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsConfigured => Demo || Settings.IsConfigured;

    public string CacheDir => Path.Combine(AppPaths.LocalDir, "cache");

    public void SaveState() => _stateStore.Save(State);

    public static ITransport CreateTransport(AppSettings settings, Action<string>? onHostKey = null)
    {
        var options = settings.ToSshOptions();
        if (settings.Transport == "ssh") return ProcessTransport.SystemSsh(options);
        var ssh = new SshTransport(options);
        if (onHostKey is not null) ssh.HostKeyLearned += onHostKey;
        return ssh;
    }

    /// <summary>Start (or restart) the session against the current settings.</summary>
    public async Task RestartAsync()
    {
        var old = Session;
        Session = null;
        Media = null;
        if (old is not null) await old.DisposeAsync();

        if (IsConfigured)
        {
            ITransport transport = Demo
                ? new DemoTransport()
                : CreateTransport(Settings, fingerprint =>
                {
                    // Trust on first use: remember the Mac's host key and insist on it from then on.
                    Settings.HostKeyFingerprint = fingerprint;
                    _settingsStore.Save(Settings);
                });
            var bridge = new BridgeClient(transport, () => new BridgeFilters(Settings.HideSpam, Settings.HideUnknown));
            Media = new MediaCache(bridge, CacheDir);
            Session = new BlipSession(bridge, _stateStore, State, Demo ? "demo" : $"{Settings.User}@{Settings.Host}:{Settings.Port}");
        }
        SessionChanged?.Invoke();
        Session?.Start();
    }

    public async Task ApplySettingsAsync(AppSettings updated)
    {
        var reconnect = updated.Host != Settings.Host || updated.User != Settings.User || updated.Port != Settings.Port
            || updated.KeyPath != Settings.KeyPath || updated.Transport != Settings.Transport
            || updated.HostKeyFingerprint != Settings.HostKeyFingerprint || Session is null;
        var refilter = updated.HideSpam != Settings.HideSpam || updated.HideUnknown != Settings.HideUnknown;
        Settings = updated;
        _settingsStore.Save(updated);
        if (reconnect) await RestartAsync();
        else if (refilter) Session?.RequestRefresh();
    }

    public async Task ShutdownAsync()
    {
        SaveState();
        if (Session is not null) await Session.DisposeAsync();
        Session = null;
    }
}
