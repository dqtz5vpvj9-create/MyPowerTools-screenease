using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPowerTools.Abstractions;
using MyPowerTools.Ipc;
using MyPowerTools.Platform.Abstractions;
using ScreenEase.MyPowerTools;

internal static class ScreenEasePipeServer
{
    internal static async Task ServePipeAsync(
        string name,
        ScreenEaseModule module,
        SettingsRevisionStore settingsRevision,
        CancellationToken cancellationToken)
    {
        // Keep accepting while existing clients are served. On Unix, disposing the
        // last server instance also drops queued connections from concurrent page reads.
        using var pipeLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipeToken = pipeLifetime.Token;
        using var commandGate = new SemaphoreSlim(1, 1);
        var clients = new List<Task>();
        var listener = MptNamedPipePolicy.CreateServer(name);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(cancellationToken);
                var connected = listener;
                // Establish the replacement before the connected instance can close.
                listener = MptNamedPipePolicy.CreateAdditionalServer(name);
                clients.RemoveAll(task => task.IsCompleted);
                clients.Add(ServeClientAsync(connected));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            // Unblock every client before draining it, including when the accept loop
            // fails while the outer service lifetime is still running.
            pipeLifetime.Cancel();
            await listener.DisposeAsync();
            await Task.WhenAll(clients);
        }

        async Task ServeClientAsync(System.IO.Pipes.NamedPipeServerStream server)
        {
            await using (server)
            {
                try
                {
                    while (server.IsConnected && !pipeToken.IsCancellationRequested)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(pipeToken);
                        deadline.CancelAfter(TimeSpan.FromSeconds(15));
                        using var request = await ReadFramedMessageAsync(server, deadline.Token);
                        if (request is null) break;
                        object response;
                        await commandGate.WaitAsync(deadline.Token);
                        try
                        {
                            response = await HandleRequestAsync(module, settingsRevision, request.RootElement, deadline.Token);
                        }
                        finally { commandGate.Release(); }
                        await WriteFramedMessageAsync(server, response, deadline.Token);
                    }
                }
                catch (OperationCanceledException) when (pipeToken.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"ScreenEase.Service pipe error: {exception.Message}");
                }
            }
        }
    }

    static async Task<object> HandleRequestAsync(
        ScreenEaseModule module,
        SettingsRevisionStore settingsRevision,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        var command = ReadString(request, "command", "state");
        try
        {
            object data = command switch
            {
                "ping" => new { pong = true },
                "state" or "get_state" => new { pid = Environment.ProcessId, state = "active" },
                "moduleStatus" => await module.GetStatusAsync(cancellationToken),
                "listCommands" => await module.ListCommandsAsync(cancellationToken),
                "execute" => await ExecuteAsync(module, request, cancellationToken),
                "getSettings" => (await module.GetSettingsAsync(cancellationToken)) with
                {
                    Revision = settingsRevision.Current
                },
                "updateSettings" => await UpdateSettingsAsync(module, settingsRevision, request, cancellationToken),
                _ => throw new InvalidOperationException($"Unknown command '{command}'.")
            };
            return new { ok = true, command, data };
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"ScreenEase.Service command '{command}' failed: {exception}");
            return new { ok = false, command, error = exception.Message };
        }
    }

    static async Task<CommandExecutionResult> ExecuteAsync(
        ScreenEaseModule module,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        var invocationId = ReadString(request, "invocationId", Guid.NewGuid().ToString("N"));
        var commandId = ReadString(request, "commandId", "");
        var commandArgs = request.TryGetProperty("args", out var argsElement) && argsElement.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(argsElement.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();
        return await module.ExecuteCommandAsync(
            new CommandRequest(invocationId, commandId, commandArgs),
            cancellationToken);
    }

    static async Task<SettingsSnapshotDocument> UpdateSettingsAsync(
        ScreenEaseModule module,
        SettingsRevisionStore settingsRevision,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        var current = (await module.GetSettingsAsync(cancellationToken)) with
        {
            Revision = settingsRevision.Current
        };
        var expectedRevision = request.TryGetProperty("expectedRevision", out var revisionElement) && revisionElement.TryGetUInt64(out var revision)
            ? revision
            : current.Revision;
        if (expectedRevision != current.Revision)
        {
            throw new InvalidOperationException(
                $"Settings revision conflict: expected {expectedRevision}, current {current.Revision}.");
        }

        var patch = request.TryGetProperty("patch", out var patchElement) && patchElement.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(patchElement.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();
        var validation = await module.ValidateSettingsAsync(
            new SettingsPatch("screenease", expectedRevision, patch),
            cancellationToken);
        if (!validation.Ok)
        {
            throw new InvalidOperationException(string.Join("; ", validation.Messages));
        }

        var nextRevision = checked(current.Revision + 1);
        var updated = await module.ApplySettingsAsync(
            new SettingsSnapshotDocument(
                "screenease",
                nextRevision,
                patch,
                DateTimeOffset.UtcNow),
            cancellationToken);
        settingsRevision.Commit(nextRevision);
        return updated with { Revision = nextRevision };
    }

    static async Task<JsonDocument?> ReadFramedMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEofAsync(stream, header, cancellationToken)) return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid message length {length}.");
        }

        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, cancellationToken);
        return JsonDocument.Parse(payload);
    }

    static async Task WriteFramedMessageAsync(Stream stream, object message, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(json, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    static async Task<bool> ReadExactlyOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken);
            if (read == 0)
            {
                if (offset == 0) return false;
                throw new EndOfStreamException();
            }
            offset += read;
        }
        return true;
    }

    static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactlyOrEofAsync(stream, buffer, cancellationToken))
        {
            throw new EndOfStreamException();
        }
    }

    static string ReadString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

}
