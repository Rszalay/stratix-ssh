using Renci.SshNet;
using System.Text;
using System.Text.RegularExpressions;

namespace StratixSsh;

/// <summary>
/// Async, prompt-aware SSH session for Allen Bradley Stratix 52/5700 switches (Cisco IOS).
/// Uses SSH.NET ShellStream for true async I/O — no polling delays.
/// </summary>
public sealed class StratixSshSession : IAsyncDisposable
{
    // ── Prompt patterns ──────────────────────────────────────────────────────
    private static readonly Regex PromptPattern = new(
        @"(?:" +
        @"--More--|" +
        @"\[yes/no\]:[ \t]*|" +         // initial config dialog
        @"\[yes\]:[ \t]*|" +            // terminate autoinstall
        @"Press RETURN to get started|" +
        @"[\w-]+(?:\([\w-]+\))?[ \t]*[>#][ \t]*" +
        @")(?:\r?\n\*[^\r\n]*)*\s*\z",  // allow trailing IOS syslog lines (*Jan ...)
        RegexOptions.Compiled);

    /// <summary>How long to wait for a prompt before throwing TimeoutException.</summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Fired for every raw chunk received from the switch.</summary>
    public event Action<string>? RawReceived;

    /// <summary>Fired for every raw string sent to the switch.</summary>
    public event Action<string>? RawSent;

    private readonly SshClient _client;
    private readonly int _readBufferSize;
    private ShellStream? _shell;

    // ── Construction ─────────────────────────────────────────────────────────

    public StratixSshSession(
        string host,
        string username        = "admin",
        string password        = "switch",
        int port               = 22,
        int readBufferSize     = 8192)
    {
        _readBufferSize = readBufferSize;
        _client = new SshClient(host, port, username, password);
        // Accept any host key — switches won't be in a known-hosts file.
        _client.HostKeyReceived += (_, e) => e.CanTrust = true;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public bool IsConnected => _client.IsConnected && _shell != null;

    /// <summary>Connects via SSH and opens a shell stream without waiting for a prompt.</summary>
    public void Connect()
    {
        if (!_client.IsConnected)
            _client.Connect();
        _shell ??= _client.CreateShellStream("xterm", 0, 0, 0, 0, _readBufferSize);
    }

    /// <summary>
    /// Connects via SSH, opens an interactive shell, handles the first-boot
    /// setup dialog if present, then disables the IOS pager.
    /// </summary>
    public async Task<string> ConnectAndLoginAsync(CancellationToken cancel = default)
    {
        Connect();

        string response = await ReadUntilPromptAsync(cancel);

        // ── First-boot setup dialog ───────────────────────────────────────
        // "Would you like to enter the initial configuration dialog? [yes/no]:"
        while (response.Contains("[yes/no]:", StringComparison.OrdinalIgnoreCase))
        {
            await SendRawAsync("no\r", cancel);
            response = await ReadUntilPromptAsync(cancel);
        }

        // "Would you like to terminate autoinstall? [yes]:"
        while (response.Contains("[yes]:", StringComparison.OrdinalIgnoreCase))
        {
            await SendRawAsync("yes\r", cancel);
            response = await ReadUntilPromptAsync(cancel);
        }

        // "Press RETURN to get started"
        if (response.Contains("Press RETURN", StringComparison.OrdinalIgnoreCase))
        {
            await SendRawAsync("\r", cancel);
            response = await ReadUntilPromptAsync(cancel);
        }

        // Exit any leftover config mode from a previous session.
        await SendCommandAsync("end", cancel);

        // Disable the pager so long outputs don't require paging through.
        await SendCommandAsync("terminal length 0", cancel);

        return response;
    }

    // ── Command I/O ───────────────────────────────────────────────────────────

    /// <summary>
    /// Sends a command line followed by CR and returns everything the switch
    /// echoes back up to and including the next prompt.
    /// </summary>
    public async Task<string> SendCommandAsync(string command, CancellationToken cancel = default)
    {
        await SendRawAsync(command + "\r", cancel);
        return await ReadUntilPromptAsync(cancel);
    }

    /// <summary>Enters global configuration mode.</summary>
    public Task<string> EnterConfigModeAsync(CancellationToken cancel = default)
        => SendCommandAsync("configure terminal", cancel);

    /// <summary>Exits any sub-mode back to privileged EXEC.</summary>
    public Task<string> ExitConfigModeAsync(CancellationToken cancel = default)
        => SendCommandAsync("end", cancel);

    // ── Core async read ───────────────────────────────────────────────────────

    /// <summary>
    /// Reads bytes from the SSH shell stream until a recognised IOS prompt is
    /// detected at the end of the buffer. Driven entirely by arriving data —
    /// the only delay source is the ReadTimeout cancellation.
    /// </summary>
    public async Task<string> ReadUntilPromptAsync(CancellationToken cancel = default)
    {
        if (_shell is null)
            throw new InvalidOperationException("Not connected. Call ConnectAndLoginAsync first.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(ReadTimeout);

        var sb  = new StringBuilder();
        var buf = new byte[_readBufferSize];

        try
        {
            while (true)
            {
                int bytesRead = await _shell.ReadAsync(buf, cts.Token);
                if (bytesRead == 0)
                    continue;

                string chunk = Encoding.UTF8.GetString(buf, 0, bytesRead);
                RawReceived?.Invoke(chunk);
                sb.Append(chunk);

                string accumulated = sb.ToString();

                if (PromptPattern.IsMatch(accumulated))
                {
                    if (accumulated.Contains("--More--", StringComparison.Ordinal))
                    {
                        await SendRawAsync(" ", cts.Token);
                        continue;
                    }

                    return accumulated;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                   && !cancel.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No prompt received within {ReadTimeout.TotalSeconds:0}s. " +
                $"Buffer: [{sb}]");
        }
    }

    // ── Low-level write ───────────────────────────────────────────────────────

    private async Task SendRawAsync(string text, CancellationToken cancel)
    {
        if (_shell is null)
            throw new InvalidOperationException("Not connected.");

        RawSent?.Invoke(text);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await _shell.WriteAsync(bytes, cancel);
        await _shell.FlushAsync(cancel);
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        if (_shell != null)
        {
            try
            {
                await SendRawAsync("exit\r", CancellationToken.None);
            }
            catch { }

            await _shell.DisposeAsync();
            _shell = null;
        }

        if (_client.IsConnected)
            _client.Disconnect();

        _client.Dispose();
    }
}
