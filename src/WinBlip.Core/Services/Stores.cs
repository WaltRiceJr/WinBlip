using System.Text.Json;
using WinBlip.Core.Bridge;

namespace WinBlip.Core.Services;

public static class AppPaths
{
    /// <summary>Settings: %APPDATA%\WinBlip. Small, roams, worth backing up.</summary>
    public static string ConfigDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinBlip");

    /// <summary>State and the attachment cache: %LOCALAPPDATA%\WinBlip. Disposable.</summary>
    public static string LocalDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinBlip");

    public static string DefaultKeyPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "blip_ed25519");
}

public sealed class AppSettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string KeyPath { get; set; } = AppPaths.DefaultKeyPath;
    public string HostKeyFingerprint { get; set; } = "";
    /// <summary>"builtin" (one multiplexed connection, in-process) or "ssh" (the system ssh.exe per call).</summary>
    public string Transport { get; set; } = "builtin";

    public bool Notifications { get; set; } = true;
    /// <summary>Show message text in the toast, or just who it is from.</summary>
    public bool NotificationPreview { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    public bool AutoLinkPreviews { get; set; }
    public bool HideSpam { get; set; }
    public bool HideUnknown { get; set; }
    /// <summary>Tapbacks drive Messages' own buttons through Accessibility on the Mac: opt-in, as in Blip.</summary>
    public bool Tapbacks { get; set; }
    public bool Unsend { get; set; }
    public bool Replies { get; set; }
    /// <summary>Also mark a conversation read on the Mac when it is opened here (raises Messages there).</summary>
    public bool PushReadOnOpen { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(User);

    public SshOptions ToSshOptions() => new()
    {
        Host = Host.Trim(), Port = Port, User = User.Trim(), KeyPath = ExpandHome(KeyPath), HostKeyFingerprint = HostKeyFingerprint,
    };

    public static string ExpandHome(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim());
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return path;
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

/// <summary>What this machine remembers between runs. Never message text.</summary>
public sealed class AppState
{
    /// <summary>chat id to the newest inbound stamp the user has seen here.</summary>
    public Dictionary<string, string> ReadMarks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PendingRead[] PendingReads { get; set; } = [];
    /// <summary>Conversations the user marked unread here; opening one clears it.</summary>
    public HashSet<string> LocalUnread { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Conversations hidden here, each with the stamp of its newest message at the time. Anything newer brings it back.</summary>
    public Dictionary<string, string> Hidden { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int WindowWidth { get; set; } = 1040;
    public int WindowHeight { get; set; } = 720;
    public const double DefaultSidebarWidth = 320;
    public const double MinimumSidebarWidth = 230;
    public const double MinimumThreadWidth = 360;
    public double SidebarWidth { get; set; } = DefaultSidebarWidth;
    public bool SidebarCollapsed { get; set; }

    // Keep the preferred width when a smaller window temporarily limits the sidebar.
    public static double FitSidebar(double preferred, double available) =>
        Math.Clamp(preferred, MinimumSidebarWidth, Math.Clamp(available - MinimumThreadWidth - 10, MinimumSidebarWidth, 600));
    public string LastConversation { get; set; } = "";
}

/// <summary>A JSON file, written atomically. A torn or unreadable file is a fresh start, not a crash.</summary>
public sealed class JsonStore<T>(string path) where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly object _gate = new();

    public string Path => path;

    public T Load()
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return new T();
    }

    public void Save(T value)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
