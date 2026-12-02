using System.Buffers.Binary;
using System.IO.Pipes;
using System.Reflection;
using ScreenEase.Surface.Services;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPowerTools.Abstractions;
using MyPowerTools.Platform.Abstractions;
using ScreenEase.MyPowerTools;

namespace ScreenEase.Liveness.Tests;

public class LivenessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("screenease-liveness-").FullName;
    private readonly RecordingDisplay _display = new();

    private async Task<ScreenEaseModule> OpenAsync(IScreenEaseOverlayService? overlay = null)
    {
        var module = new ScreenEaseModule(_display, overlay ?? new ScreenEaseLogicalOverlayService());
        var result = await module.InitializeAsync(new ModuleContext("test", "1", "screenease", "screenease",
            _root, _root, _root, "test", []), CancellationToken.None);
        Assert.True(result.Ok);
        return module;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Display_change_respects_the_current_write_policy_and_restart_restores_the_enabled_target(bool hardware)
    {
        var module = await OpenAsync();
        try
        {
            var applied = await module.ExecuteCommandAsync(new CommandRequest("apply", "screenease.profile.apply",
                new JsonObject { ["hardwareWrite"] = hardware, ["displayId"] = "second" }), CancellationToken.None);
            Assert.True(applied.Success);
            await module.OnDisplayChangedAsync();
            Assert.Equal(hardware ? 2 : 0, _display.Writes.Count);
        }
        finally { await module.DisposeAsync(default); }

        var reopened = await OpenAsync();
        await reopened.DisposeAsync(default);
        Assert.Equal(hardware ? 3 : 1, _display.Writes.Count);
        Assert.All(_display.Writes, intent => Assert.Equal("second", intent.DisplayId));
    }

    [Fact]
    public async Task Display_change_reports_a_rejected_write_and_clears_it_on_the_next_success()
    {
        var module = await OpenAsync();
        try
        {
            await module.ExecuteCommandAsync(new CommandRequest("apply", "screenease.profile.apply", new JsonObject()), default);
            _display.FailWrite = true;
            await module.OnDisplayChangedAsync();
            var request = new CommandRequest("status", "screenease.native-writer.status", new JsonObject());
            var failure = await module.ExecuteCommandAsync(request, default);
            Assert.Contains("driver rejected the ramp", failure.Output);
            _display.FailWrite = false;
            await module.OnDisplayChangedAsync();
            var recovered = await module.ExecuteCommandAsync(request, default);
            Assert.DoesNotContain("write-failed", recovered.Output);
        }
        finally { await module.DisposeAsync(default); }
    }

    [Fact]
    public async Task Failed_overlay_apply_does_not_mark_the_display_inventory_as_applied()
    {
        var overlay = new FailingOverlay();
        var module = await OpenAsync(overlay);
        try
        {
            await module.ExecuteCommandAsync(new CommandRequest("enable", "screenease.overlay.configure",
                new JsonObject { ["enabled"] = true }), default);
            await module.GetStatusAsync(default);
            await module.GetStatusAsync(default);
            Assert.Equal(2, overlay.Attempts);
        }
        finally { await module.DisposeAsync(default); }
    }

    [Fact]
    public async Task Unread_response_leaves_the_command_gate_available_to_the_next_client()
    {
        var module = await OpenAsync();
        var name = "se-" + Guid.NewGuid().ToString("N");
        using var lifetime = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = ScreenEasePipeServer.ServePipeAsync(name, module, new SettingsRevisionStore(
            Path.Combine(_root, "revision")), lifetime.Token);
        try
        {
            await using var slow = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await slow.ConnectAsync(deadline.Token);
            await SendAsync(slow, new { command = "execute", invocationId = new string('x', 1024 * 1024),
                commandId = "screenease.effect.status" }, deadline.Token);
            var header = new byte[4];
            await slow.ReadExactlyAsync(header, deadline.Token);
            Assert.True(BinaryPrimitives.ReadInt32LittleEndian(header) > 1024 * 1024);

            await using var healthy = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await healthy.ConnectAsync(deadline.Token);
            await SendAsync(healthy, new { command = "ping" }, deadline.Token);
            await healthy.ReadExactlyAsync(header, deadline.Token);
            var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
            await healthy.ReadExactlyAsync(body, deadline.Token);
            Assert.True(JsonNode.Parse(body)!["data"]!["pong"]!.GetValue<bool>());
        }
        finally
        {
            lifetime.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { await module.DisposeAsync(default); }
        }
    }

    [Fact]
    public async Task Existing_clients_resolve_the_new_pipe_after_service_restart()
    {
        var module = await OpenAsync();
        var units = DispatchProxy.Create<IServiceUnitClient, Discovery>();
        var discovery = (Discovery)units;
        var surface = new ShellCommandExecutionService(units);
        var proxy = new ScreenEaseServicePipeClient(units);
        try
        {
            for (var revision = 1; revision <= 2; revision++)
            {
                using var lifetime = new CancellationTokenSource();
                var store = new SettingsRevisionStore(Path.Combine(_root, "revision"));
                store.Commit((ulong)revision);
                discovery.Pipe = "se-" + Guid.NewGuid().ToString("N");
                var server = ScreenEasePipeServer.ServePipeAsync(discovery.Pipe, module, store, lifetime.Token);
                try
                {
                    Assert.Equal((ulong)revision, (await surface.GetSettingsAsync()).Revision);
                    Assert.Equal((ulong)revision, (await proxy.GetSettingsAsync(default)).Revision);
                }
                finally
                {
                    lifetime.Cancel();
                    await server.WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
        }
        finally { await module.DisposeAsync(default); }
    }

    public class Discovery : DispatchProxy
    {
        public string Pipe { get; set; } = "";
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "ListAsync") throw new InvalidOperationException(method.Name);
            return ValueTask.FromResult<IReadOnlyList<ServiceUnitSnapshot>>([
                new("screenease.service", "screenease", "", ServiceUnitState.Active, 1, null, null,
                    "", false, ServiceUnitRestartPolicy.Default, 0, null,
                    new ServiceUnitReadiness("pipe", Pipe, TimeSpan.FromSeconds(3)), null, 0)
            ]);
        }
    }

    private static async Task SendAsync(Stream stream, object request, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(request);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }

    private sealed class RecordingDisplay : IDisplayService
    {
        public List<DisplayProfileIntent> Writes { get; } = [];
        public bool FailWrite { get; set; }
        public Task<IReadOnlyList<DisplaySnapshot>> ListDisplaysAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<DisplaySnapshot>>([new("second", "Second", "connected", 800, 600, 60, "landscape", false, "")]);
        public Task<DisplayWriterStatus> GetWriterStatusAsync(CancellationToken token) =>
            Task.FromResult(new DisplayWriterStatus(true, "ready", ""));
        public Task<BrokerOperationResult> ApplyProfileAsync(DisplayProfileIntent intent, CancellationToken token)
        {
            Writes.Add(intent);
            return Task.FromResult(FailWrite ? new BrokerOperationResult(false, "write-failed", "driver rejected the ramp")
                : new BrokerOperationResult(true, "applied", ""));
        }
    }

    private sealed class FailingOverlay : IScreenEaseOverlayService
    {
        public int Attempts;
        private readonly ScreenEaseLogicalOverlayService _logical = new();
        public Task<ScreenEaseOverlayState> ApplyAsync(ScreenEaseOverlaySettings settings, CancellationToken token)
        {
            if (++Attempts == 1) throw new InvalidOperationException("simulated display change");
            return _logical.ApplyAsync(settings, token);
        }
        public Task<ScreenEaseOverlayState> GetStateAsync(CancellationToken token) => _logical.GetStateAsync(token);
        public Task<ScreenEaseOverlayState> HideAsync(CancellationToken token) => _logical.HideAsync(token);
        public void Dispose() => _logical.Dispose();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
