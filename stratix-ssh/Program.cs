using System.Runtime.InteropServices;
using StratixSsh;

// Enable ANSI color codes on Windows console
if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    var handle = GetStdHandle(-11); // STD_OUTPUT_HANDLE
    GetConsoleMode(handle, out uint mode);
    SetConsoleMode(handle, mode | 0x0004); // ENABLE_VIRTUAL_TERMINAL_PROCESSING
}

Console.WriteLine("=== Stratix 52/5700 SSH Session — Unit Tests ===\n");

[DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int nStdHandle);
[DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
[DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);

Console.Write("Host IP address : ");
string host = Console.ReadLine()?.Trim() ?? "";

Console.Write("Username [admin]: ");
string usernameInput = Console.ReadLine()?.Trim() ?? "";
string username = usernameInput.Length > 0 ? usernameInput : "admin";

Console.Write("Password        : ");
string password = ReadPassword();

Console.WriteLine();

string logPath = $"stratix-ssh-{DateTime.Now:yyyyMMdd-HHmmss}.log";
await using var log = new StreamWriter(logPath, append: false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
log.WriteLine($"Session started {DateTime.Now:O}");
log.WriteLine($"Host: {host}  User: {username}");
log.WriteLine(new string('─', 60));
Console.WriteLine($"Logging raw traffic to: {logPath}\n");

await RunAllTestsAsync();

log.WriteLine(new string('─', 60));
log.WriteLine($"Session ended {DateTime.Now:O}");

// ── Test runner ───────────────────────────────────────────────────────────────

async Task RunAllTestsAsync()
{
    int[] counts = [0, 0]; // [passed, failed]

    await Test("Connect and login",           TestLoginAsync,           counts);
    await Test("Show version",                TestShowVersionAsync,      counts);
    await Test("Show interfaces status",      TestShowInterfacesAsync,   counts);
    await Test("Enter/exit config mode",      TestConfigModeAsync,       counts);
    await Test("Set hostname and revert",     TestHostnameAsync,         counts);
    await Test("Show running-config snippet", TestRunningConfigAsync,    counts);
    await Test("Cancellation token honored",  TestCancellationAsync,     counts);

    Console.WriteLine($"\n═══════════════════════════════════════");
    Console.WriteLine($"Results: {counts[0]} passed, {counts[1]} failed");
    Console.WriteLine($"═══════════════════════════════════════");
}

// ── Logging helper ────────────────────────────────────────────────────────────

void AttachLogging(StratixSshSession session, string testName)
{
    log.WriteLine();
    log.WriteLine($"▶ {testName}");
    session.RawReceived += chunk => log.Write(chunk);
    session.RawSent     += text  => log.Write($">> {Printable(text)}");
}

// ── Individual tests ──────────────────────────────────────────────────────────

async Task TestLoginAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Connect and login");
    session.RawReceived += chunk => Console.Write($"\x1b[96m{chunk}\x1b[0m");
    session.RawSent     += text  => Console.Write($"\x1b[93m>> {Printable(text)}\x1b[0m");
    Console.WriteLine();

    string banner = await session.ConnectAndLoginAsync();

    Console.WriteLine();
    Assert(banner.Contains('>') || banner.Contains('#'),
        "Expected a Cisco exec prompt after login");

    Console.WriteLine($"  Prompt received: {LastLine(banner)}");
}

async Task TestShowVersionAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Show version");
    await session.ConnectAndLoginAsync();

    string output = await session.SendCommandAsync("show version");

    Assert(output.Contains("IOS", StringComparison.OrdinalIgnoreCase),
        "Expected 'IOS' in show version output");
    Assert(output.Contains("Stratix", StringComparison.OrdinalIgnoreCase)
        || output.Contains("cisco", StringComparison.OrdinalIgnoreCase),
        "Expected platform identifier in show version");

    Console.WriteLine($"  First line: {FirstNonEmpty(output)}");
}

async Task TestShowInterfacesAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Show interfaces status");
    await session.ConnectAndLoginAsync();

    string output = await session.SendCommandAsync("show interfaces status");

    Assert(output.Length > 10, "Expected non-trivial output from show interfaces status");
    Console.WriteLine($"  Output length: {output.Length} chars");
}

async Task TestConfigModeAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Enter/exit config mode");
    await session.ConnectAndLoginAsync();

    // Stratix 5700 may start in user EXEC (>) — elevate first.
    await session.SendCommandAsync("enable");

    string cfgPrompt = await session.EnterConfigModeAsync();
    Assert(cfgPrompt.Contains("(config)"),
        $"Expected (config) prompt, got: {LastLine(cfgPrompt)}");

    string exitPrompt = await session.ExitConfigModeAsync();
    Assert(!exitPrompt.Contains("(config)"),
        "Expected to leave config mode");

    Console.WriteLine($"  Config prompt : {LastLine(cfgPrompt)}");
    Console.WriteLine($"  After exit    : {LastLine(exitPrompt)}");
}

async Task TestHostnameAsync()
{
    const string testName = "STRATIX-TEST";
    const string origName = "Switch";

    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Set hostname and revert");
    await session.ConnectAndLoginAsync();
    await session.SendCommandAsync("enable");
    await session.EnterConfigModeAsync();

    string after = await session.SendCommandAsync($"hostname {testName}");
    Assert(after.Contains(testName), $"Prompt should contain '{testName}' after rename");

    string reverted = await session.SendCommandAsync($"hostname {origName}");
    Assert(reverted.Contains(origName), $"Prompt should revert to '{origName}'");

    await session.ExitConfigModeAsync();

    Console.WriteLine($"  Renamed to '{testName}', reverted to '{origName}' — ok");
}

async Task TestRunningConfigAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Show running-config snippet");
    await session.ConnectAndLoginAsync();
    await session.SendCommandAsync("enable");

    string output = await session.SendCommandAsync("show running-config");

    Assert(output.Contains("version", StringComparison.OrdinalIgnoreCase),
        "Running config should contain 'version'");
    Assert(output.Contains("hostname", StringComparison.OrdinalIgnoreCase),
        "Running config should contain 'hostname'");

    Console.WriteLine($"  Running config length: {output.Length} chars");
}

async Task TestCancellationAsync()
{
    await using var session = new StratixSshSession(host, username, password);
    AttachLogging(session, "Cancellation token honored");
    session.Connect(); // connect only — don't wait for a prompt

    using var cts = new CancellationTokenSource(millisecondsDelay: 500);

    try
    {
        await session.ReadUntilPromptAsync(cts.Token);
        throw new Exception("Expected OperationCanceledException but completed normally");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("  Cancellation propagated correctly.");
    }
}

// ── Test harness helpers ──────────────────────────────────────────────────────

static async Task Test(string name, Func<Task> body, int[] counts)
{
    Console.Write($"[ ] {name} ...");
    try
    {
        await body();
        Console.WriteLine($"\r[P] {name}");
        counts[0]++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\r[F] {name}");
        Console.WriteLine($"    {ex.Message}");
        counts[1]++;
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"Assertion failed: {message}");
}

static string LastLine(string text)
    => text.TrimEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";

static string FirstNonEmpty(string text)
    => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

static string Printable(string text)
    => text.Replace("\r", "\\r").Replace("\n", "\\n");

static string ReadPassword()
{
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
        if (key.Key == ConsoleKey.Backspace && sb.Length > 0) { sb.Remove(sb.Length - 1, 1); continue; }
        if (key.KeyChar != '\0') sb.Append(key.KeyChar);
    }
    return sb.ToString();
}
