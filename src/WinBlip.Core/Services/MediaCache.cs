using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using WinBlip.Core.Bridge;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Services;

/// <summary>
/// Bytes pulled from the Mac, kept on disk so they are fetched once: contact photos, and
/// the attachments of conversations the user has opened. Message text is never cached.
/// </summary>
public sealed class MediaCache(BridgeClient bridge, string root)
{
    private static readonly TimeSpan AvatarTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(1);
    public const int PreviewMaxDim = 1280;
    /// <summary>Images above this are not fetched until asked for.</summary>
    public const long AutoLoadBytes = 12 << 20;

    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new();
    // Queries share the connection with these; never let a wall of photos starve them.
    private readonly SemaphoreSlim _slots = new(3, 3);

    public WebPreviews Web { get; } = new();

    private string AvatarDir => Path.Combine(root, "avatars");
    private string MediaDir => Path.Combine(root, "media");

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..24];

    /// <summary>Path of a contact's photo, or null when the Mac has none. <paramref name="group"/> asks for a group's own photo.</summary>
    public Task<string?> AvatarAsync(string id, bool group) =>
        Once($"a:{group}:{id}", async () =>
        {
            var stem = Path.Combine(AvatarDir, (group ? "g" : "h") + Hash(id));
            var hit = stem + ".img";
            var miss = stem + ".none";
            if (Fresh(hit, AvatarTtl)) return hit;
            if (Fresh(miss, MissTtl)) return null;

            byte[]? bytes;
            await _slots.WaitAsync().ConfigureAwait(false);
            try { bytes = group ? await bridge.GroupAvatarAsync(id).ConfigureAwait(false) : await bridge.AvatarAsync(id).ConfigureAwait(false); }
            catch (BridgeOfflineException) { return File.Exists(hit) ? hit : null; }   // offline: a stale photo beats none
            finally { _slots.Release(); }

            Directory.CreateDirectory(AvatarDir);
            if (bytes is null)
            {
                File.WriteAllBytes(miss, []);
                TryDelete(hit);
                return null;
            }
            WriteAtomic(hit, bytes);
            TryDelete(miss);
            return hit;
        }, forget: true);

    /// <summary>An inline-sized rendition of an image attachment (JPEG, converted on the Mac), or the GIF itself.</summary>
    public Task<string?> PreviewAsync(WireAttachment a) =>
        Once($"p:{a.Id}", async () =>
        {
            if (string.IsNullOrEmpty(a.Id)) return null;
            var mime = (a.Mime ?? "").ToLowerInvariant();
            var gif = mime == "image/gif";
            var png = a.IsSticker || mime == "image/png";       // keep transparency
            var path = Path.Combine(MediaDir, $"{a.Id}.preview{(gif ? ".gif" : png ? ".png" : ".jpg")}");
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            // A GIF goes across untouched so it still moves; everything else is resampled.
            await FetchAsync(a.Id!, path, convert: gif ? null : png ? "png" : "jpeg", maxDim: gif ? 0 : (a.IsSticker ? 512 : PreviewMaxDim)).ConfigureAwait(false);
            return path;
        }, forget: false);

    /// <summary>A link card's picture: a payload attachment, already a PNG or JPEG.</summary>
    public Task<string?> RawImageAsync(string id) =>
        Once($"r:{id}", async () =>
        {
            var path = Path.Combine(MediaDir, $"{id}.raw");
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            await FetchAsync(id, path, convert: null, maxDim: 0).ConfigureAwait(false);
            return path;
        }, forget: false);

    /// <summary>The attachment itself, under its own name, for opening or saving. HEIC arrives as JPEG.</summary>
    public Task<string?> OriginalAsync(WireAttachment a) =>
        Once($"o:{a.Id}", async () =>
        {
            if (string.IsNullOrEmpty(a.Id)) return null;
            var mime = (a.Mime ?? "").ToLowerInvariant();
            var heic = mime.StartsWith("image/hei");
            var name = SafeName(a.Name);
            if (heic) name = Path.ChangeExtension(name, ".jpg");
            else if (!Path.HasExtension(name)) name += ExtensionFor(mime);
            var path = Path.Combine(MediaDir, "full", a.Id!, name);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            await FetchAsync(a.Id!, path, convert: heic ? "jpeg" : null, maxDim: 0).ConfigureAwait(false);
            return path;
        }, forget: false);

    private async Task FetchAsync(string id, string path, string? convert, int maxDim)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".part";
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            await using (var file = File.Create(tmp))
            {
                await bridge.FetchAttachmentAsync(id, file, convert, maxDim).ConfigureAwait(false);
            }
            if (new FileInfo(tmp).Length == 0) throw new BridgeToolException("the Mac sent an empty file", 0);
            File.Move(tmp, path, overwrite: true);
            MarkFromInternet(path);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
        finally { _slots.Release(); }
    }

    /// <summary>Share one fetch between every row asking for the same thing. Failures are retried on the next ask.</summary>
    private Task<string?> Once(string key, Func<Task<string?>> work, bool forget)
    {
        var task = _inflight.GetOrAdd(key, _ => Task.Run(work));
        _ = task.ContinueWith(t =>
        {
            if (forget || !t.IsCompletedSuccessfully)
                _inflight.TryRemove(new KeyValuePair<string, Task<string?>>(key, task));
        }, TaskScheduler.Default);
        return task;
    }

    public long SizeOnDisk()
    {
        try
        {
            return Directory.Exists(root)
                ? new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
        }
        catch (IOException) { return 0; }
    }

    public void Clear()
    {
        _inflight.Clear();
        Web.Clear();
        foreach (var dir in new[] { AvatarDir, MediaDir })
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Tag the file as downloaded (Mark of the Web), so SmartScreen and Office's Protected
    /// View treat a stranger's attachment the way they treat one from a browser.
    /// </summary>
    private static void MarkFromInternet(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private static readonly HashSet<string> OpenableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".heic",
        ".mp4", ".mov", ".m4v", ".webm", ".mp3", ".m4a", ".wav", ".caf", ".aac", ".amr", ".ogg", ".flac",
        ".pdf", ".txt", ".csv", ".vcf", ".ics",
    };

    /// <summary>
    /// Whether clicking should hand the file to its default app. Anyone can send anything;
    /// a program, script or shortcut is shown in its folder instead of being run.
    /// </summary>
    public static bool IsSafeToOpen(string path) => OpenableExtensions.Contains(Path.GetExtension(path));

    private static bool Fresh(string path, TimeSpan ttl) =>
        File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ttl;

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".part";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The sender chose this name; it must not choose where the file lands.</summary>
    public static string SafeName(string? name)
    {
        var leaf = Path.GetFileName((name ?? "").Replace('\\', '/').Split('/')[^1]);
        var clean = new string([.. leaf.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c)]).Trim(' ', '.');
        if (clean.Length == 0) clean = "attachment";
        if (clean.Length > 120) clean = clean[..100] + Path.GetExtension(clean);
        // CON, NUL and friends open devices, not files.
        var stem = Path.GetFileNameWithoutExtension(clean).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            clean = "_" + clean;
        return clean;
    }

    private static string ExtensionFor(string mime) => mime switch
    {
        "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif", "image/webp" => ".webp",
        "video/mp4" => ".mp4", "video/quicktime" => ".mov", "audio/x-caf" => ".caf", "audio/mp4" or "audio/x-m4a" => ".m4a",
        "audio/wav" or "audio/x-wav" => ".wav", "audio/ogg" => ".ogg", "audio/aac" => ".aac",
        "audio/mpeg" => ".mp3", "application/pdf" => ".pdf", "text/vcard" or "text/x-vcard" => ".vcf",
        _ => ".bin",
    };
}
