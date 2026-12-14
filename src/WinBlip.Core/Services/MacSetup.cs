using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using WinBlip.Core.Bridge;

namespace WinBlip.Core.Services;

public static class MacSetup
{
    private static Stream Resource(string name) =>
        typeof(MacSetup).Assembly.GetManifestResourceStream("Blip." + name)
        ?? throw new InvalidDataException($"Missing bundled Blip file: {name}");

    public static string License
    {
        get { using var reader = new StreamReader(Resource("LICENSE")); return reader.ReadToEnd(); }
    }

    // Reject the handshake before authentication. Only the fingerprint the user confirms
    // may receive a password, including on retries.
    public static async Task<string> ProbeAsync(SshOptions mac, CancellationToken ct)
    {
        using var client = new SshClient(new ConnectionInfo(mac.Host, mac.Port, mac.User, new NoneAuthenticationMethod(mac.User)));
        string? seen = null;
        client.HostKeyReceived += (_, e) => { seen = e.FingerPrintSHA256; e.CanTrust = false; };
        try { await client.ConnectAsync(ct); }
        catch (SshException) when (seen != null) { }
        if (string.IsNullOrEmpty(seen)) throw new IOException("The Mac did not provide a host key.");
        if (mac.HostKeyFingerprint.Length > 0 && mac.HostKeyFingerprint != seen)
            throw new IOException("The Mac's host key changed. Verify the Mac's identity before forgetting the saved key in Settings.");
        return seen;
    }

    private static async Task EnsureKeyAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var exe = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
        if (!File.Exists(exe)) throw new IOException("Install OpenSSH Client in Windows Settings > Optional features, then retry.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-C", "winblip", "-f", path }
        };
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) throw new IOException($"Could not create the SSH key at {path}.");
    }

    internal static byte[] Payload(string publicKey)
    {
        using var buffer = new MemoryStream();
        using (var tar = new TarWriter(buffer, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var resource in typeof(MacSetup).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("Blip.", StringComparison.Ordinal)))
            {
                var name = resource[5..];
                using var file = Resource(name);
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name == "enrol.sh" ? name : "bridge/" + name) { DataStream = file });
            }
            using var key = new MemoryStream(Encoding.ASCII.GetBytes(publicKey + "\n"));
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "winblip.pub") { DataStream = key });
        }
        return buffer.ToArray();
    }

    public static async Task InstallAsync(SshOptions mac, string password, CancellationToken ct)
    {
        if (mac.HostKeyFingerprint.Length == 0) throw new InvalidOperationException("Verify the Mac first.");
        await EnsureKeyAsync(mac.KeyPath, ct);
        using var key = new PrivateKeyFile(mac.KeyPath);
        var algorithm = key.HostKeyAlgorithms.First();
        if (algorithm.Name != "ssh-ed25519") throw new IOException("Expected a dedicated Ed25519 key. Use Settings to configure a custom key.");
        var payload = Payload($"ssh-ed25519 {Convert.ToBase64String(algorithm.Data)} winblip");
        using var interactive = new KeyboardInteractiveAuthenticationMethod(mac.User);
        interactive.AuthenticationPrompt += (_, e) =>
        {
            if (e.Prompts.Count == 1 && !e.Prompts[0].IsEchoed &&
                e.Prompts[0].Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                e.Prompts[0].Response = password;
        };
        using var login = new PasswordAuthenticationMethod(mac.User, password);
        using var client = new SshClient(new ConnectionInfo(mac.Host, mac.Port, mac.User, login, interactive));
        client.HostKeyReceived += (_, e) => e.CanTrust = e.FingerPrintSHA256 == mac.HostKeyFingerprint;
        await client.ConnectAsync(ct);
        const string install = """
            set -e
            stage=$(mktemp -d)
            trap 'rm -rf "$stage"' EXIT
            tar -xf - -C "$stage"
            bash "$stage/enrol.sh"
            """;
        using var command = client.CreateCommand("bash -c " + ShellQuote.Quote(install.Replace("\r", "")));
        var run = command.ExecuteAsync(ct);
        using (var input = command.CreateInputStream()) await input.WriteAsync(payload, ct);
        await run;
        if (command.ExitStatus != 0) throw new IOException("Bridge setup failed. " + command.Error.Trim());
    }

    public static async Task<bool> PairedAsync(SshOptions mac, CancellationToken ct)
    {
        if (!File.Exists(mac.KeyPath)) return false;
        await using var transport = new SshTransport(mac);
        try
        {
            var ping = await transport.ExecAsync("ping", [], ct: ct);
            return ping.Ok && Encoding.UTF8.GetString(ping.Stdout).Trim() == "pong";
        }
        catch (BridgeOfflineException e) when (e.InnerException is SshAuthenticationException) { return false; }
    }

    public static async Task CheckAsync(SshOptions mac, CancellationToken ct)
    {
        await using var transport = new SshTransport(mac);
        var result = await transport.ExecAsync("imsg", ["--json", "chats", "1"], ct: ct);
        if (!result.Ok) throw new IOException(result.ErrorLine("Cannot read Messages") + " Check Full Disk Access and try again.");
    }
}
