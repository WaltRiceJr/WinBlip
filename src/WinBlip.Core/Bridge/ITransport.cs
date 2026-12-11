namespace WinBlip.Core.Bridge;

/// <summary>
/// Runs one Mac bridge tool (imsg, imsg-send, …) and hands back what it printed.
/// The tools are the whole protocol: a transport only carries argv, stdin and stdout.
/// </summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>Connect, or confirm the connection is alive. Throws <see cref="BridgeOfflineException"/> when it is not.</summary>
    Task ConnectAsync(CancellationToken ct);

    /// <summary>Run a tool to completion.</summary>
    Task<ExecResult> ExecAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default,
        TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>Run a tool to completion, writing its stdout to <paramref name="destination"/> as it arrives.</summary>
    Task<ExecResult> ExecToStreamAsync(string tool, IReadOnlyList<string> args, Stream destination,
        TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>Start a tool that stays up (<c>imsg watch</c>, <c>imsg serve</c>). Disposing the session ends it.</summary>
    Task<IStreamSession> OpenStreamAsync(string tool, IReadOnlyList<string> args, CancellationToken ct = default);
}

public interface IStreamSession : IAsyncDisposable
{
    /// <summary>The tool's stdin.</summary>
    Stream Input { get; }
    /// <summary>The tool's stdout. A read returning 0 means the tool or the link is gone.</summary>
    Stream Output { get; }
}

public sealed record ExecResult(int ExitCode, byte[] Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;

    /// <summary>The tool's own last line of complaint, which is what it means a person to read.</summary>
    public string ErrorLine(string fallback)
    {
        var lines = Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[^1] : $"{fallback} (exit {ExitCode})";
    }
}

/// <summary>The Mac could not be reached at all: asleep, off the network, refused, bad key.</summary>
public class BridgeOfflineException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The Mac answered and the tool said no.</summary>
public class BridgeToolException(string message, int exitCode) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

public static class ShellQuote
{
    /// <summary>
    /// POSIX single-quote one argument. The Mac's blip-dispatch splits the command with
    /// shlex, which understands exactly this and nothing fancier (no $'…').
    /// </summary>
    public static string Quote(string arg) => "'" + arg.Replace("'", "'\\''") + "'";

    public static string Join(string tool, IReadOnlyList<string> args)
    {
        var sb = new System.Text.StringBuilder(tool);
        foreach (var a in args) sb.Append(' ').Append(Quote(a));
        return sb.ToString();
    }
}
