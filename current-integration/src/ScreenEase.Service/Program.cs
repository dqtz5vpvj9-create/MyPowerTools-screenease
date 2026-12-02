using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPowerTools.Abstractions;
using MyPowerTools.Ipc;
using MyPowerTools.Platform.Abstractions;
using ScreenEase.MyPowerTools;

var pipeName = GetOption(args, "--pipe") ?? "screenease.core";
var heartbeatFile = GetOption(args, "--heartbeat-file");
var intervalMs = int.TryParse(GetOption(args, "--interval-ms"), out var iv) ? iv : 1000;
var logicalOnly = args.Contains("--logical-only", StringComparer.OrdinalIgnoreCase);
var toolDataRoot = Environment.GetEnvironmentVariable("MPT_TOOL_DATA_ROOT");
if (string.IsNullOrWhiteSpace(toolDataRoot))
{
    toolDataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyPowerTools",
        "state",
        "tools",
        "screenease");
}

var cacheRoot = Path.Combine(toolDataRoot, "cache");
var logRoot = Path.Combine(toolDataRoot, "logs");
Directory.CreateDirectory(toolDataRoot);
Directory.CreateDirectory(cacheRoot);
Directory.CreateDirectory(logRoot);

using var cts = new CancellationTokenSource();

var module = logicalOnly
    ? new ScreenEaseModule(new UnsupportedDisplayService("verification", "Logical-only service verification."))
    : new ScreenEaseModule();
var initialized = await module.InitializeAsync(
    new ModuleContext(
        HostVersion: "screenease-service/0.2.0",
        ProtocolVersion: "1.0",
        PackageId: "screenease",
        ModuleId: "screenease",
        DataDirectory: toolDataRoot,
        CacheDirectory: cacheRoot,
        LogDirectory: logRoot,
        Platform: OperatingSystem.IsWindows() ? "windows" : "portable",
        GrantedCapabilities: []),
    cts.Token);
if (!initialized.Ok)
{
    Console.Error.WriteLine("ScreenEase.Service failed to initialize the ScreenEase runtime.");
    return 2;
}

var pid = Environment.ProcessId;
Console.WriteLine($"ScreenEase.Service active pid={pid} pipe={pipeName} data={toolDataRoot}");
var settingsRevision = new SettingsRevisionStore(Path.Combine(toolDataRoot, "settings.revision"));
ConsoleCancelEventHandler onCancelKeyPress = (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
EventHandler onProcessExit = (_, _) => cts.Cancel();
Console.CancelKeyPress += onCancelKeyPress;
AppDomain.CurrentDomain.ProcessExit += onProcessExit;
var pipeTask = Task.Run(() => ScreenEasePipeServer.ServePipeAsync(pipeName, module, settingsRevision, cts.Token));
var exitCode = 0;

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        if (!OperatingSystem.IsMacOS() && !string.IsNullOrWhiteSpace(heartbeatFile))
        {
            var line = $"heartbeat pid={pid} ts={DateTimeOffset.UtcNow:O}";
            try
            {
                await WriteHeartbeatAsync(heartbeatFile, line, cts.Token);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"ScreenEase.Service heartbeat write failed: {exception.Message}");
            }
        }

        // Readiness/liveness uses the control pipe. Wait indefinitely unless a
        // heartbeat file was explicitly requested, in which case overwrite at 60s.
        var delayMs = OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(heartbeatFile)
            ? Timeout.Infinite
            : Math.Max(intervalMs, 60_000);
        var heartbeatDelay = Task.Delay(delayMs, cts.Token);
        if (await Task.WhenAny(pipeTask, heartbeatDelay) == pipeTask)
        {
            await pipeTask;
            cts.Token.ThrowIfCancellationRequested();
            throw new IOException("ScreenEase.Service pipe listener stopped unexpectedly.");
        }
        await heartbeatDelay;
    }
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
}
catch (Exception exception)
{
    Console.Error.WriteLine($"ScreenEase.Service runtime failed: {exception}");
    exitCode = 1;
}
finally
{
    AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
    Console.CancelKeyPress -= onCancelKeyPress;
    cts.Cancel();
    try { await pipeTask; }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
    catch (Exception exception)
    {
        if (exitCode == 0)
            Console.Error.WriteLine($"ScreenEase.Service pipe listener failed: {exception}");
        exitCode = 1;
    }
    await module.DisposeAsync(CancellationToken.None);
}

Console.WriteLine($"ScreenEase.Service stopped pid={pid}");
return exitCode;

static async Task WriteHeartbeatAsync(string path, string line, CancellationToken cancellationToken)
{
    var parent = Path.GetDirectoryName(path);
    if (!string.IsNullOrWhiteSpace(parent))
    {
        Directory.CreateDirectory(parent);
    }

    var temporary = $"{path}.{Environment.ProcessId}.tmp";
    await File.WriteAllTextAsync(temporary, line + Environment.NewLine, cancellationToken);
    File.Move(temporary, path, overwrite: true);
}

static string? GetOption(string[] values, string name)
{
    for (var index = 0; index < values.Length - 1; index++)
    {
        if (string.Equals(values[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return values[index + 1];
        }
    }
    return null;
}

internal sealed class SettingsRevisionStore
{
    private readonly string _path;

    public SettingsRevisionStore(string path)
    {
        _path = path;
        Current = Read(path);
    }

    public ulong Current { get; private set; }

    public void Commit(ulong revision)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporary, _path, overwrite: true);
        Current = revision;
    }

    private static ulong Read(string path)
    {
        if (File.Exists(path) &&
            ulong.TryParse(File.ReadAllText(path), out var revision) &&
            revision > 0)
        {
            return revision;
        }
        return 1;
    }
}
