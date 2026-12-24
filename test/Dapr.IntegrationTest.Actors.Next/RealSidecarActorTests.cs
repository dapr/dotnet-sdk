using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Actors.Next.Abstractions;
using Dapr.Actors.Next.Abstractions.Dispatching;
using Dapr.Actors.Next.Abstractions.Options;
using Dapr.Actors.Next.Abstractions.Scheduling;
using Dapr.Actors.Next.Abstractions.State;
using Dapr.Actors.Next.Core.Activation;
using Dapr.Actors.Next.Core.DependencyInjection;
using Dapr.Actors.Next.Core.Serialization;
using Dapr.Actors.Next.Core.State;
using Dapr.Actors.Next.Core.Runtime;
using Dapr.Actors.Next.Core.Scheduling;
using Dapr.Actors.Next.Core.Timers;
using Dapr.Actors.Next.Core.Transport;
using Dapr.Testcontainers.Common;
using Dapr.Testcontainers.Common.Options;
using Dapr.Testcontainers.Containers;
using Dapr.Testcontainers.Containers.Dapr;
using Dapr.Testcontainers.Harnesses;
using Dapr.Testcontainers.Xunit.Attributes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using P = Dapr.Client.Autogen.Grpc.v1;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Dapr.IntegrationTest.Actors.Next;

/// <summary>
/// Real-sidecar integration tests for the Actors Next app-callback stream.
/// </summary>
public sealed partial class RealSidecarActorTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private DaprTestEnvironment? environment;
    private DaprdContainer? daprd;
    private WebApplication? app;
    private P.Dapr.DaprClient? client;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        Probe.Reset();
        var componentsDir = TestDirectoryManager.CreateTestDirectory("actors-next-components");
        var appPort = PortUtilities.GetAvailablePort();
        var daprHttpPort = PortUtilities.GetAvailablePort();
        var daprGrpcPort = PortUtilities.GetAvailablePort();
        while (daprHttpPort == appPort)
        {
            daprHttpPort = PortUtilities.GetAvailablePort();
        }

        while (daprGrpcPort == appPort || daprGrpcPort == daprHttpPort)
        {
            daprGrpcPort = PortUtilities.GetAvailablePort();
        }

        var options = new DaprRuntimeOptions("1.18.0")
            .WithAppId($"actors-next-{Guid.NewGuid():N}")
            .WithAppProtocol("grpc");
        options.AppPort = appPort;

        try
        {
            environment = new DaprTestEnvironment(options, needsActorState: true);
            await environment.StartAsync();
            RedisContainer.Yaml.WriteStateStoreYamlToFolder(
                componentsDir,
                redisHost: $"{environment.RedisContainer!.NetworkAlias}:{RedisContainer.ContainerPort}");
            WriteActorConfigYaml(componentsDir);

            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DAPR_HTTP_ENDPOINT"] = $"http://127.0.0.1:{daprHttpPort}",
                ["DAPR_GRPC_ENDPOINT"] = $"http://127.0.0.1:{daprGrpcPort}",
            });
            builder.WebHost.ConfigureKestrel(server =>
            {
                server.ListenLocalhost(appPort, listen => listen.Protocols = HttpProtocols.Http2);
            });
            ConfigureActorHost(builder);
            app = builder.Build();
            await app.StartAsync();

            daprd = new DaprdContainer(
                options.AppId,
                componentsDir,
                options,
                environment.Network,
                new HostPortPair(environment.PlacementAlias, DaprPlacementContainer.InternalPort),
                new HostPortPair(environment.SchedulerAlias, DaprSchedulerContainer.InternalPort),
                daprHttpPort,
                daprGrpcPort,
                configFilePath: "/components/actor-config.yaml");
            await daprd.StartAsync();
        }
        catch
        {
            if (app is not null)
            {
                await app.DisposeAsync();
            }

            if (daprd is not null)
            {
                await daprd.DisposeAsync();
            }

            if (environment is not null)
            {
                await environment.DisposeAsync();
            }

            throw;
        }

        client = app.Services.CreateScope().ServiceProvider.GetRequiredService<P.Dapr.DaprClient>();
        await WaitForActorRuntimeAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (app is not null)
        {
            await app.DisposeAsync();
        }

        if (daprd is not null)
        {
            await daprd.DisposeAsync();
        }

        if (environment is not null)
        {
            await environment.DisposeAsync();
        }
    }

    private static void ConfigureActorHost(WebApplicationBuilder builder)
    {
        ConfigureGeneratedRegressionActors(builder);
        builder.Services.AddSingleton(_ =>
        {
            var endpoint = builder.Configuration["DAPR_GRPC_ENDPOINT"] ?? throw new InvalidOperationException("Missing Dapr gRPC endpoint.");
            return new P.Dapr.DaprClient(GrpcChannel.ForAddress(endpoint));
        });
        builder.Services.AddSingleton<RecordingActorStateStore>(sp =>
            new RecordingActorStateStore(new DaprSidecarActorStateStore(sp.GetRequiredService<P.Dapr.DaprClient>())));
        builder.Services.AddSingleton<IActorStateStore>(sp => sp.GetRequiredService<RecordingActorStateStore>());
        builder.Services.AddSingleton<ISubscribeActorEventsTransport>(sp =>
            new RecordingActorEventsTransport(sp.GetRequiredService<P.Dapr.DaprClient>()));
        builder.Services.AddSingleton<RecordingActorScheduler>();
        builder.Services.AddSingleton<IActorScheduler>(sp => sp.GetRequiredService<RecordingActorScheduler>());
        builder.Services.AddSingleton<Probe>();
        builder.Services.AddDaprActors(options =>
        {
            options.DrainRebalancedActorsTimeout = TimeSpan.FromSeconds(1);
            options.DrainRebalancedActors = true;
            options.EnableReentrancy = true;
            options.MaxReentrantDepth = 8;
        });
        builder.Services.AddDaprActorsCore(registrations =>
        {
            registrations.Add(
                "ProtocolActor",
                typeof(IProtocolActor),
                typeof(ProtocolActor),
                static (sp, _) => new ProtocolActor(
                    sp.GetRequiredService<ActorActivationContext>(),
                    sp.GetRequiredService<IActorTimerScheduler>(),
                    sp.GetRequiredService<IActorReminderScheduler>(),
                    sp.GetRequiredService<IActorRuntime>(),
                    sp.GetRequiredService<RecordingActorStateStore>(),
                    sp.GetRequiredService<IActorWireSerializer>(),
                    sp.GetRequiredService<Probe>()),
                new ProtocolActorDispatcher(),
                new ActorLifecycle(
                    static (actor, ct) => ((ProtocolActor)actor).ActivateAsync(ct),
                    static (actor, ct) => ((ProtocolActor)actor).DeactivateAsync(ct),
                    static (_, _, _) => ValueTask.CompletedTask,
                    static (_, _, _, _) => ValueTask.CompletedTask),
                typeOptions: new DaprActorTypeOptions { IdleTimeout = TimeSpan.FromSeconds(2) });
        });
        ConfigureConcurrencyActors(builder);
    }

    private static partial void ConfigureConcurrencyActors(WebApplicationBuilder builder);
    private static partial void ConfigureGeneratedRegressionActors(WebApplicationBuilder builder);

    private static void WriteActorConfigYaml(string componentsDirectory)
    {
        const string yaml = """
            apiVersion: dapr.io/v1alpha1
            kind: Configuration
            metadata:
              name: actorConfig
            spec:
              features:
                - name: "ActorStateTTL"
                  enabled: true
            """;
        Directory.CreateDirectory(componentsDirectory);
        File.WriteAllText(Path.Combine(componentsDirectory, "actor-config.yaml"), yaml);
    }

    /// <summary>
    /// Verifies real actor invoke serialization and request metadata over the sidecar stream.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Invoke_round_trips_payload_content_type_and_metadata()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new ProtocolRequest("alpha", 7));
        var response = await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", "roundtrip", "Echo", payload, new()
        {
            ["content-type"] = "application/json",
            ["x-test"] = "metadata",
        }), cancellationToken: cts.Token);

        var result = JsonSerializer.Deserialize<ProtocolResponse>(response.Data.Span)!;

        Assert.Equal("alpha", result.Text);
        Assert.Equal(7, result.Number);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("metadata", result.Metadata);
    }

    /// <summary>
    /// A cancelled local inline invocation must hand off to an already-queued sidecar invocation.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Cancelled_inline_turn_does_not_strand_queued_sidecar_call()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var runtime = app!.Services.GetRequiredService<IActorRuntime>();
        var probe = app.Services.GetRequiredService<Probe>();
        var scheduler = app.Services.GetRequiredService<RecordingActorScheduler>();
        var actorId = $"cancel-handoff-{Guid.NewGuid():N}";

        // The stream's token belongs to the whole stream, not an individual RPC.
        // Invoke locally to cancel exactly one inline turn without shutting down the host.
        var first = runtime.InvokeAsync("ProtocolActor", actorId, "HoldForCancellation",
            ReadOnlyMemory<byte>.Empty, new Dictionary<string, string>(), firstCancellation.Token);
        try
        {
            await probe.CancellationTurnEntered.Task.WaitAsync(timeout.Token);
            using var next = client!.InvokeActorAsync(
                CreateInvoke("ProtocolActor", actorId, "Echo",
                    JsonSerializer.SerializeToUtf8Bytes(new ProtocolRequest("after-cancellation", 42))),
                cancellationToken: timeout.Token);
            await WaitUntilAsync(
                () => scheduler.LastMailbox is { } mailbox && mailbox.ActorId.Value == actorId && mailbox.PendingCount == 1,
                timeout.Token, () => "The sidecar invocation did not reach the occupied actor mailbox.");
            Assert.False(next.ResponseAsync.IsCompleted);
            // Let the production drain observe the occupied slot and exit before the handoff.
            await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
            await firstCancellation.CancelAsync();
            Assert.True(scheduler.LastMailbox!.IsExecuting);
            Assert.False(probe.CancellationTurnFinished.Task.IsCompleted);
            Assert.False(next.ResponseAsync.IsCompleted);
            probe.ReleaseCancellationTurn.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(timeout.Token));

            // No third call is issued to wake the mailbox.
            var response = await next.ResponseAsync.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            var result = JsonSerializer.Deserialize<ProtocolResponse>(response.Data.Span)!;
            Assert.Equal("after-cancellation", result.Text);
            Assert.Equal(42, result.Number);
            Assert.True(probe.CancellationTurnFinished.Task.IsCompleted);
        }
        finally
        {
            probe.ReleaseCancellationTurn.TrySetResult();
            await firstCancellation.CancelAsync();
            await timeout.CancelAsync();
        }
    }

    /// <summary>
    /// Verifies scheduler-backed reminder callbacks and sidecar-backed timer callbacks.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Reminder_and_timer_callbacks_fire_through_real_sidecar()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"callbacks-{Guid.NewGuid():N}";

        await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ScheduleReminder", Encoding.UTF8.GetBytes("\"from-reminder\"")), cancellationToken: cts.Token);
        await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ScheduleTimer", Encoding.UTF8.GetBytes("\"from-timer\"")), cancellationToken: cts.Token);

        await WaitUntilAsync(
            () => Probe.Reminders.Contains(actorId) && Probe.Timers.Count(value => value == actorId) >= 2,
            cts.Token,
            () => $"reminders=[{string.Join(",", Probe.Reminders)}], timers=[{string.Join(",", Probe.Timers)}], streamErrors=[{string.Join(" | ", Probe.StreamErrors.Select(static ex => ex.Message))}]");
    }

    /// <summary>
    /// Verifies a reminder registered with a zero period fires once and does not repeat.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Zero_period_reminder_fires_once_through_real_sidecar()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"one-shot-reminder-{Guid.NewGuid():N}";

        await client!.InvokeActorAsync(
            CreateInvoke("ProtocolActor", actorId, "ScheduleOneShotReminder", Encoding.UTF8.GetBytes("\"one-shot\"")),
            cancellationToken: cts.Token);

        await WaitUntilAsync(
            () => Probe.Reminders.Count(value => value == actorId) >= 1,
            cts.Token,
            () => $"reminders=[{string.Join(",", Probe.Reminders)}], streamErrors=[{string.Join(" | ", Probe.StreamErrors.Select(static ex => ex.Message))}]");

        // Wait long enough that a continuous "0ms" schedule would have fired repeatedly.
        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token);

        Assert.Equal(1, Probe.Reminders.Count(value => value == actorId));
    }

    /// <summary>
    /// Verifies reminder management RPCs are available through the actor-injected scheduler.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Reminder_management_works_through_real_sidecar_scheduler()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"reminder-management-{Guid.NewGuid():N}";

        var response = await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ManageReminders", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        var result = JsonSerializer.Deserialize<ReminderManagementResult>(response.Data.Span)!;

        Assert.True(result.Fetched);
        Assert.Equal("\"managed\"", result.ArgumentsJson);
        Assert.Equal(2, result.ActorScopedCountBeforeCancel);
        Assert.True(result.MissingAfterCancel);
        Assert.Equal(1, result.ActorScopedCountBeforeCancelAll);
        Assert.Equal(0, result.ActorScopedCountAfterCancelAll);
    }

    /// <summary>
    /// Verifies timer get/list RPCs are available through the actor-injected scheduler.
    /// </summary>
    [MinimumDaprRuntimeFact("1.19")]
    public async Task Timer_management_works_through_real_sidecar_scheduler()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"timer-management-{Guid.NewGuid():N}";

        var response = await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ManageTimers", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        var result = JsonSerializer.Deserialize<TimerManagementResult>(response.Data.Span)!;

        Assert.True(result.Fetched);
        Assert.Equal("TimerFired", result.OperationName);
        Assert.Equal("\"managed\"", result.ArgumentsJson);
        Assert.Equal(2, result.CountBeforeCancel);
        Assert.True(result.MissingAfterCancel);
        Assert.Equal(1, result.CountAfterCancel);
    }

    /// <summary>
    /// Verifies idle deactivation is delivered over the real app-callback stream.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Idle_deactivation_is_delivered()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"idle-{Guid.NewGuid():N}";

        await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "Echo", JsonSerializer.SerializeToUtf8Bytes(new ProtocolRequest("idle", 1))), cancellationToken: cts.Token);

        await WaitUntilAsync(() => Probe.Deactivated.Contains(actorId), cts.Token, () => $"deactivated=[{string.Join(",", Probe.Deactivated)}]");
    }

    /// <summary>
    /// Verifies the per-type overrides merged with the global options are advertised to the real sidecar.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Per_type_initial_config_is_advertised_to_sidecar()
    {
        using var cts = new CancellationTokenSource(Timeout);

        await WaitUntilAsync(
            () => Probe.InitialConfigs.Any(entry => entry.Payload == "ProtocolActor"),
            cts.Token,
            () => $"initialConfigs=[{string.Join(",", Probe.InitialConfigs.Select(entry => entry.Payload))}]");

        var (_, config) = Probe.InitialConfigs.First(entry => entry.Payload == "ProtocolActor");

        Assert.Equal(TimeSpan.FromSeconds(2), config.ActorIdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1), config.DrainOngoingCallTimeout);
        Assert.True(config.DrainRebalancedActors);
        Assert.True(config.EnableReentrancy);
        Assert.Equal(8, config.MaxReentrantDepth);
    }

    /// <summary>
    /// Verifies actor state persisted in an older envelope is upcasted on a later activation.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Legacy_state_envelope_is_upcasted_on_activation()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"state-{Guid.NewGuid():N}";

        await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "SeedLegacy", Encoding.UTF8.GetBytes("\"Ada\"")), cancellationToken: cts.Token);
        await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "Deactivate", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        var response = await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ReadCurrent", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        var current = JsonSerializer.Deserialize<CurrentProfile>(response.Data.Span)!;

        Assert.Equal("Ada Lovelace", current.FullName);
        Assert.Equal(2, current.SchemaVersion);
    }

    /// <summary>
    /// Verifies an actor can force pending state changes to durable state before the turn returns,
    /// then make later changes that are saved at turn completion.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Explicit_state_save_persists_before_turn_completion()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"save-now-{Guid.NewGuid():N}";

        var response = await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "SaveProfileThenReadRaw", Encoding.UTF8.GetBytes("\"Grace\"")), cancellationToken: cts.Token);
        var savedDuringTurn = JsonSerializer.Deserialize<CurrentProfile>(response.Data.Span)!;
        var finalResponse = await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "ReadCurrent", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        var final = JsonSerializer.Deserialize<CurrentProfile>(finalResponse.Data.Span)!;

        Assert.Equal("Grace Hopper", savedDuringTurn.FullName);
        Assert.Equal(2, savedDuringTurn.SchemaVersion);
        Assert.Equal("Grace Hopper final", final.FullName);
        Assert.Equal(3, final.SchemaVersion);
    }

    /// <summary>
    /// Verifies a reminder observes state written by a reentrant invocation on the same activation.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Reentrant_state_write_is_observed_by_reminder()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"reentrant-state-{Guid.NewGuid():N}";

        await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "StartStateReminder", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
        await WaitUntilAsync(
            async () => await ReadReminderStateAsync(actorId, cts.Token) >= 1,
            cts.Token,
            () => "The initial reminder callback did not persist state.");

        await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "WriteStateReentrantly", Encoding.UTF8.GetBytes("10")), cancellationToken: cts.Token);

        await WaitUntilAsync(
            async () => await ReadReminderStateAsync(actorId, cts.Token) >= 11,
            cts.Token,
            () => "A reminder did not observe the value persisted by the reentrant invocation.");

        await client.InvokeActorAsync(CreateInvoke("ProtocolActor", actorId, "StopStateReminder", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
    }

    /// <summary>
    /// Verifies missing actor state is fetched from the real sidecar once per activation and then cached.
    /// </summary>
    [MinimumDaprRuntimeFact("1.18")]
    public async Task Repeated_missing_state_reads_are_cached_per_activation()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var actorId = $"missing-state-{Guid.NewGuid():N}";

        var firstResponse = await client!.InvokeActorAsync(
            CreateInvoke("ProtocolActor", actorId, "ProbeMissingState", ReadOnlyMemory<byte>.Empty),
            cancellationToken: cts.Token);
        var first = JsonSerializer.Deserialize<MissingStateProbe>(firstResponse.Data.Span)!;

        var secondResponse = await client.InvokeActorAsync(
            CreateInvoke("ProtocolActor", actorId, "ProbeMissingState", ReadOnlyMemory<byte>.Empty),
            cancellationToken: cts.Token);
        var second = JsonSerializer.Deserialize<MissingStateProbe>(secondResponse.Data.Span)!;

        Assert.False(first.HasValue);
        Assert.Equal(1, first.ReadCount);
        Assert.False(second.HasValue);
        Assert.Equal(0, second.ReadCount);
    }

    private static P.InvokeActorRequest CreateInvoke(
        string actorType,
        string actorId,
        string method,
        ReadOnlyMemory<byte> data,
        Dictionary<string, string>? metadata = null)
    {
        var request = new P.InvokeActorRequest
        {
            ActorType = actorType,
            ActorId = actorId,
            Method = method,
            Data = ByteString.CopyFrom(data.Span),
        };

        if (metadata is not null)
        {
            foreach (var (key, value) in metadata)
            {
                request.Metadata[key] = value;
            }
        }

        return request;
    }

    private async Task WaitForActorRuntimeAsync()
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (true)
        {
            if (cts.IsCancellationRequested)
            {
                throw new TimeoutException($"Actor runtime did not become ready. Advertisements=[{string.Join(",", Probe.Advertisements)}]. StreamErrors=[{string.Join(" | ", Probe.StreamErrors.Select(static ex => ex.Message))}].");
            }

            try
            {
                await client!.InvokeActorAsync(CreateInvoke("ProtocolActor", "ready", "Ping", ReadOnlyMemory<byte>.Empty), cancellationToken: cts.Token);
                return;
            }
            catch (RpcException) when (!cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token);
            }
        }
    }

    private async Task<int> ReadReminderStateAsync(string actorId, CancellationToken cancellationToken)
    {
        var response = await client!.InvokeActorAsync(
            CreateInvoke("ProtocolActor", actorId, "ReadReminderState", ReadOnlyMemory<byte>.Empty),
            cancellationToken: cancellationToken);
        return JsonSerializer.Deserialize<int>(response.Data.Span);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken, Func<string> failure)
    {
        while (!predicate())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(failure());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, CancellationToken cancellationToken, Func<string> failure)
    {
        while (!await predicate())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(failure());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }
}

/// <summary>
/// Marker interface for the integration actor registration.
/// </summary>
public interface IProtocolActor : IActor
{
}

/// <summary>
/// Request DTO used by protocol round-trip tests.
/// </summary>
public sealed record ProtocolRequest(string Text, int Number);

/// <summary>
/// Response DTO used by protocol round-trip tests.
/// </summary>
public sealed record ProtocolResponse(string Text, int Number, string? ContentType, string? Metadata);

/// <summary>
/// Reminder management result used by the real sidecar test.
/// </summary>
public sealed record ReminderManagementResult(
    bool Fetched,
    string? ArgumentsJson,
    int ActorScopedCountBeforeCancel,
    bool MissingAfterCancel,
    int ActorScopedCountBeforeCancelAll,
    int ActorScopedCountAfterCancelAll);

/// <summary>
/// Timer management result used by the real sidecar test.
/// </summary>
public sealed record TimerManagementResult(
    bool Fetched,
    string? OperationName,
    string? ArgumentsJson,
    int CountBeforeCancel,
    bool MissingAfterCancel,
    int CountAfterCancel);

/// <summary>
/// Result of probing an absent actor state value.
/// </summary>
public sealed record MissingStateProbe(bool HasValue, int ReadCount);

/// <summary>
/// Legacy state DTO persisted with schema version one.
/// </summary>
public sealed record LegacyProfile(string Name);

/// <summary>
/// Current state DTO persisted with schema version two.
/// </summary>
public sealed record CurrentProfile(string FullName, int SchemaVersion);

/// <summary>
/// Shared observable probe for sidecar callbacks.
/// </summary>
public sealed class Probe
{
    public TaskCompletionSource CancellationTurnEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseCancellationTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CancellationTurnFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets actor ids that received reminder callbacks.
    /// </summary>
    public static ConcurrentBag<string> Reminders { get; } = [];

    /// <summary>
    /// Gets actor ids that received timer callbacks.
    /// </summary>
    public static ConcurrentBag<string> Timers { get; } = [];

    /// <summary>
    /// Gets actor ids that were deactivated.
    /// </summary>
    public static ConcurrentBag<string> Deactivated { get; } = [];

    /// <summary>
    /// Gets actor event stream errors.
    /// </summary>
    public static ConcurrentBag<Exception> StreamErrors { get; } = [];

    /// <summary>
    /// Gets actor type advertisement payloads written to the event stream.
    /// </summary>
    public static ConcurrentBag<string> Advertisements { get; } = [];

    /// <summary>
    /// Gets the initial configurations advertised to the sidecar, keyed by advertisement payload.
    /// </summary>
    public static ConcurrentBag<(string Payload, SubscribeActorEventsInitialConfig Config)> InitialConfigs { get; } = [];

    /// <summary>
    /// Clears all probe observations.
    /// </summary>
    public static void Reset()
    {
        while (Reminders.TryTake(out _))
        {
        }

        while (Timers.TryTake(out _))
        {
        }

        while (Deactivated.TryTake(out _))
        {
        }

        while (StreamErrors.TryTake(out _))
        {
        }

        while (Advertisements.TryTake(out _))
        {
        }

        while (InitialConfigs.TryTake(out _))
        {
        }
    }
}

/// <summary>
/// Observes queue admission without changing production scheduling behavior.
/// </summary>
public sealed class RecordingActorScheduler : IActorScheduler
{
    private readonly ProductionActorScheduler inner = new();
    private RuntimeActorMailbox? lastMailbox;
    public RuntimeActorMailbox? LastMailbox => Volatile.Read(ref lastMailbox);
    public bool AllowsInlineExecution => inner.AllowsInlineExecution;

    public ValueTask ScheduleAsync(IActorMailbox mailbox, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref lastMailbox, (RuntimeActorMailbox)mailbox);
        return inner.ScheduleAsync(mailbox, cancellationToken);
    }
}

/// <summary>
/// Test transport wrapper that records stream registration behavior.
/// </summary>
public sealed class RecordingActorEventsTransport(P.Dapr.DaprClient client) : ISubscribeActorEventsTransport
{
    private readonly DaprActorEventsTransport inner = new(client);

    /// <inheritdoc />
    public async ValueTask<ISubscribeActorEventsStream> OpenStreamAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return new Stream(await inner.OpenStreamAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            Probe.StreamErrors.Add(ex);
            throw;
        }
    }

    private sealed class Stream(ISubscribeActorEventsStream inner) : ISubscribeActorEventsStream
    {
        /// <inheritdoc />
        public async IAsyncEnumerable<SubscribeActorEventsRequest> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            IAsyncEnumerator<SubscribeActorEventsRequest>? enumerator = null;
            try
            {
                enumerator = inner.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Probe.StreamErrors.Add(ex);
                        throw;
                    }

                    if (!moved)
                    {
                        yield break;
                    }

                    yield return enumerator.Current;
                }
            }
            finally
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <inheritdoc />
        public async ValueTask WriteAsync(SubscribeActorEventsResponse response, CancellationToken cancellationToken = default)
        {
            if (response.Kind == SubscribeActorEventsFrameKind.RegisteredActors)
            {
                var payload = Encoding.UTF8.GetString(response.Payload.Span);
                Probe.Advertisements.Add(payload);
                if (response.InitialConfig is { } initialConfig)
                {
                    Probe.InitialConfigs.Add((payload, initialConfig));
                }
            }

            try
            {
                await inner.WriteAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Probe.StreamErrors.Add(ex);
                throw;
            }
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>
/// Integration actor hosted over the Actors Next app-callback stream.
/// </summary>
public sealed class ProtocolActor(
    ActorActivationContext context,
    IActorTimerScheduler timerScheduler,
    IActorReminderScheduler reminderScheduler,
    IActorRuntime runtime,
    RecordingActorStateStore stateStore,
    IActorWireSerializer serializer,
    Probe probe) : Actor
{
    /// <inheritdoc />
    protected override ActorId Id => context.ActorId;

    /// <inheritdoc />
    protected override IActorStateAccessor State => context.State;

    /// <summary>
    /// Completes activation and upcasts legacy persisted state if present.
    /// </summary>
    public async ValueTask ActivateAsync(CancellationToken cancellationToken)
    {
        var raw = await stateStore.ReadAsync("ProtocolActor", Id.Value, "profile", cancellationToken);
        if (raw is null)
        {
            return;
        }

        var legacy = serializer.DeserializeFromBytes<ActorStatePlainEnvelope<LegacyProfile>>(raw.Value);
        if (!string.IsNullOrWhiteSpace(legacy?.Value.Name))
        {
            await State.SetAsync("profile", new CurrentProfile($"{legacy.Value.Name} Lovelace", 2), cancellationToken);
        }
    }

    /// <summary>
    /// Records deactivation callbacks.
    /// </summary>
    public ValueTask DeactivateAsync(CancellationToken cancellationToken)
    {
        _ = probe;
        Probe.Deactivated.Add(Id.Value);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Health probe method.
    /// </summary>
    public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task HoldForCancellationAsync(CancellationToken cancellationToken)
    {
        probe.CancellationTurnEntered.TrySetResult();
        try
        {
            await probe.ReleaseCancellationTurn.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            probe.CancellationTurnFinished.TrySetResult();
        }
    }

    /// <summary>
    /// Echoes the request and selected request metadata.
    /// </summary>
    public Task<ProtocolResponse> EchoAsync(ProtocolRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) =>
        Task.FromResult(new ProtocolResponse(
            request.Text,
            request.Number,
            headers.GetValueOrDefault("content-type"),
            headers.GetValueOrDefault("x-test")));

    /// <summary>
    /// Schedules a real Dapr actor timer.
    /// </summary>
    public async Task ScheduleTimerAsync(string value, CancellationToken cancellationToken)
    {
        await timerScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "timer",
            TimeSpan.FromMilliseconds(100),
            "TimerFired",
            JsonSerializer.Serialize(value),
            period: TimeSpan.FromMilliseconds(100),
            ttl: TimeSpan.FromMilliseconds(500),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Schedules a real Dapr durable actor reminder from inside the actor turn.
    /// </summary>
    public async Task ScheduleReminderAsync(string value, CancellationToken cancellationToken)
    {
        await reminderScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "reminder",
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100),
            JsonSerializer.Serialize(value),
            overwrite: true,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Schedules a real Dapr durable actor one-shot reminder (zero period) from inside the actor turn.
    /// </summary>
    public async Task ScheduleOneShotReminderAsync(string value, CancellationToken cancellationToken)
    {
        await reminderScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "reminder",
            TimeSpan.Zero,
            TimeSpan.Zero,
            JsonSerializer.Serialize(value),
            overwrite: true,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Exercises durable reminder get/list/cancel/cancel-all through the injected scheduler.
    /// </summary>
    public async Task<ReminderManagementResult> ManageRemindersAsync(CancellationToken cancellationToken)
    {
        await reminderScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "managed",
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(5),
            JsonSerializer.Serialize("managed"),
            overwrite: true,
            cancellationToken: cancellationToken);
        await reminderScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "other",
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(5),
            JsonSerializer.Serialize("other"),
            overwrite: true,
            cancellationToken: cancellationToken);

        var fetched = await reminderScheduler.GetAsync("ProtocolActor", Id, "managed", cancellationToken);
        var listedBeforeCancel = await reminderScheduler.ListAsync("ProtocolActor", Id, cancellationToken);
        await reminderScheduler.CancelAsync("ProtocolActor", Id, "managed", cancellationToken);
        var missingAfterCancel = await reminderScheduler.GetAsync("ProtocolActor", Id, "managed", cancellationToken) is null;
        var listedBeforeCancelAll = await reminderScheduler.ListAsync("ProtocolActor", Id, cancellationToken);
        await reminderScheduler.CancelAllAsync("ProtocolActor", Id, cancellationToken);
        var listedAfterCancelAll = await reminderScheduler.ListAsync("ProtocolActor", Id, cancellationToken);

        return new ReminderManagementResult(
            fetched is not null,
            fetched?.ArgumentsJson,
            listedBeforeCancel.Count,
            missingAfterCancel,
            listedBeforeCancelAll.Count,
            listedAfterCancelAll.Count);
    }

    /// <summary>
    /// Exercises timer get/list/cancel through the injected scheduler on the hosting sidecar.
    /// </summary>
    public async Task<TimerManagementResult> ManageTimersAsync(CancellationToken cancellationToken)
    {
        await timerScheduler.ScheduleAsync("ProtocolActor", Id, "managed", TimeSpan.FromMinutes(5), "TimerFired", JsonSerializer.Serialize("managed"), cancellationToken: cancellationToken);
        await timerScheduler.ScheduleAsync("ProtocolActor", Id, "other", TimeSpan.FromMinutes(5), "TimerFired", JsonSerializer.Serialize("other"), cancellationToken: cancellationToken);

        var fetched = await timerScheduler.GetAsync("ProtocolActor", Id, "managed", cancellationToken);
        var listedBeforeCancel = await timerScheduler.ListAsync("ProtocolActor", Id, cancellationToken);
        await timerScheduler.CancelAsync("ProtocolActor", Id, "managed", cancellationToken);
        var missingAfterCancel = await timerScheduler.GetAsync("ProtocolActor", Id, "managed", cancellationToken) is null;
        var listedAfterCancel = await timerScheduler.ListAsync("ProtocolActor", Id, cancellationToken);
        await timerScheduler.CancelAsync("ProtocolActor", Id, "other", cancellationToken);

        return new TimerManagementResult(
            fetched is not null,
            fetched?.OperationName,
            fetched?.ArgumentsJson,
            listedBeforeCancel.Count,
            missingAfterCancel,
            listedAfterCancel.Count);
    }

    /// <summary>
    /// Handles a real Dapr timer callback.
    /// </summary>
    public Task TimerFiredAsync(CancellationToken cancellationToken)
    {
        Probe.Timers.Add(Id.Value);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Handles a real Dapr reminder callback.
    /// </summary>
    public async Task ReminderAsync(CancellationToken cancellationToken)
    {
        Probe.Reminders.Add(Id.Value);
        var state = await State.GetOrCreateAsync("reentrant-state", static () => 0, cancellationToken);
        state.Value++;
    }

    /// <summary>
    /// Persists a legacy state envelope.
    /// </summary>
    public async Task SeedLegacyAsync(string name, CancellationToken cancellationToken)
    {
        await State.SetAsync("profile", new LegacyProfile(name), cancellationToken);
    }

    /// <summary>
    /// Reads the current state envelope after activation.
    /// </summary>
    public async Task<CurrentProfile> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        var state = await State.GetOrCreateAsync("profile", static () => new CurrentProfile(string.Empty, 2), cancellationToken);
        return state.Value;
    }

    /// <summary>
    /// Saves state immediately, reads it directly from the underlying store before the turn completes,
    /// then changes state again for the end-of-turn save.
    /// </summary>
    public async Task<CurrentProfile> SaveProfileThenReadRawAsync(string name, CancellationToken cancellationToken)
    {
        await State.SetAsync("profile", new CurrentProfile($"{name} Hopper", 2), cancellationToken);
        await State.SaveStateAsync(cancellationToken);
        var raw = await stateStore.ReadAsync("ProtocolActor", Id.Value, "profile", cancellationToken);
        var envelope = serializer.DeserializeFromBytes<ActorStatePlainEnvelope<CurrentProfile>>(raw!.Value);
        await State.SetAsync("profile", new CurrentProfile($"{name} Hopper final", 3), cancellationToken);
        return envelope!.Value;
    }

    /// <summary>
    /// Initializes state and schedules callbacks that read and increment it.
    /// </summary>
    public async Task StartStateReminderAsync(CancellationToken cancellationToken)
    {
        await State.SetAsync("reentrant-state", 0, cancellationToken);
        await reminderScheduler.ScheduleAsync(
            "ProtocolActor",
            Id,
            "state-reentrancy",
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100),
            JsonSerializer.Serialize("state-reentrancy"),
            overwrite: true,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Invokes a same-actor method through the runtime's reentrancy path.
    /// </summary>
    public async Task WriteStateReentrantlyAsync(int value, CancellationToken cancellationToken)
    {
        await runtime.InvokeAsync(
            "ProtocolActor",
            Id.Value,
            "SetReminderState",
            JsonSerializer.SerializeToUtf8Bytes(value),
            new Dictionary<string, string>(),
            cancellationToken);
    }

    /// <summary>
    /// Sets the state read by reminder callbacks.
    /// </summary>
    public async Task SetReminderStateAsync(int value, CancellationToken cancellationToken)
    {
        await State.SetAsync("reentrant-state", value, cancellationToken);
    }

    /// <summary>
    /// Reads the state maintained by reminder callbacks.
    /// </summary>
    public async Task<int> ReadReminderStateAsync(CancellationToken cancellationToken)
    {
        var state = await State.GetOrCreateAsync("reentrant-state", static () => 0, cancellationToken);
        return state.Value;
    }

    /// <summary>
    /// Looks up a missing value repeatedly and reports how many store reads those lookups caused.
    /// </summary>
    public async Task<MissingStateProbe> ProbeMissingStateAsync(CancellationToken cancellationToken)
    {
        const string stateName = "missing-state-probe";
        var readsBefore = stateStore.GetReadCount("ProtocolActor", Id.Value, stateName);
        IActorState<int>? state = null;
        for (var i = 0; i < 100; i++)
        {
            state = await State.TryGetAsync<int>(stateName, cancellationToken);
        }

        return new MissingStateProbe(state is not null, stateStore.GetReadCount("ProtocolActor", Id.Value, stateName) - readsBefore);
    }

    /// <summary>
    /// Stops the reminder used by the reentrancy state test.
    /// </summary>
    public async Task StopStateReminderAsync(CancellationToken cancellationToken)
    {
        await reminderScheduler.CancelAsync("ProtocolActor", Id, "state-reentrancy", cancellationToken);
    }

    /// <summary>
    /// Forces deactivation through the runtime.
    /// </summary>
    public Task DeactivateAsync() => Task.CompletedTask;

    /// <summary>
    /// Forces this activation out of the runtime cache.
    /// </summary>
    public Task ForceDeactivateAsync(CancellationToken cancellationToken) =>
        runtime.DeactivateAsync("ProtocolActor", Id, cancellationToken);
}

/// <summary>
/// Hand-written dispatcher used to keep the integration test independent from generated code.
/// </summary>
public sealed class ProtocolActorDispatcher : IActorDispatcher
{
    /// <inheritdoc />
    public async ValueTask<ActorDispatchResponse> DispatchAsync(IActor actor, ActorDispatchRequest request, CancellationToken cancellationToken = default)
    {
        var protocol = (ProtocolActor)actor;
        return request.MethodName switch
        {
            "Ping" => await CompleteAsync(protocol.PingAsync(cancellationToken)),
            "HoldForCancellation" => await CompleteAsync(protocol.HoldForCancellationAsync(cancellationToken)),
            "Echo" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.EchoAsync(JsonSerializer.Deserialize<ProtocolRequest>(request.Payload.Span)!, request.Headers, cancellationToken))),
            "ScheduleReminder" => await CompleteAsync(protocol.ScheduleReminderAsync(JsonSerializer.Deserialize<string>(request.Payload.Span)!, cancellationToken)),
            "ScheduleOneShotReminder" => await CompleteAsync(protocol.ScheduleOneShotReminderAsync(JsonSerializer.Deserialize<string>(request.Payload.Span)!, cancellationToken)),
            "ScheduleTimer" => await CompleteAsync(protocol.ScheduleTimerAsync(JsonSerializer.Deserialize<string>(request.Payload.Span)!, cancellationToken)),
            "ManageReminders" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.ManageRemindersAsync(cancellationToken))),
            "ManageTimers" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.ManageTimersAsync(cancellationToken))),
            "TimerFired" => await CompleteAsync(protocol.TimerFiredAsync(cancellationToken)),
            "reminder" => await CompleteAsync(protocol.ReminderAsync(cancellationToken)),
            "state-reentrancy" => await CompleteAsync(protocol.ReminderAsync(cancellationToken)),
            "SeedLegacy" => await CompleteAsync(protocol.SeedLegacyAsync(JsonSerializer.Deserialize<string>(request.Payload.Span)!, cancellationToken)),
            "ReadCurrent" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.ReadCurrentAsync(cancellationToken))),
            "SaveProfileThenReadRaw" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.SaveProfileThenReadRawAsync(JsonSerializer.Deserialize<string>(request.Payload.Span)!, cancellationToken))),
            "StartStateReminder" => await CompleteAsync(protocol.StartStateReminderAsync(cancellationToken)),
            "WriteStateReentrantly" => await CompleteAsync(protocol.WriteStateReentrantlyAsync(JsonSerializer.Deserialize<int>(request.Payload.Span), cancellationToken)),
            "SetReminderState" => await CompleteAsync(protocol.SetReminderStateAsync(JsonSerializer.Deserialize<int>(request.Payload.Span), cancellationToken)),
            "ReadReminderState" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.ReadReminderStateAsync(cancellationToken))),
            "ProbeMissingState" => new ActorDispatchResponse(JsonSerializer.SerializeToUtf8Bytes(await protocol.ProbeMissingStateAsync(cancellationToken))),
            "StopStateReminder" => await CompleteAsync(protocol.StopStateReminderAsync(cancellationToken)),
            "Deactivate" => await CompleteAsync(protocol.ForceDeactivateAsync(cancellationToken)),
            _ => throw new InvalidOperationException($"Unknown method '{request.MethodName}'."),
        };
    }

    private static async ValueTask<ActorDispatchResponse> CompleteAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return new ActorDispatchResponse(null);
    }
}

/// <summary>
/// Counts real sidecar state reads so integration tests can verify activation-level cache behavior.
/// </summary>
public sealed class RecordingActorStateStore(IActorStateStore inner) : IActorStateStore
{
    internal bool FailNextInterpretedRead;
    public ValueTask ApplyAsync(string actorType, string actorId, IReadOnlyList<ActorStateOperation> operations, CancellationToken cancellationToken = default) =>
        inner.ApplyAsync(actorType, actorId, operations, cancellationToken);
    private readonly ConcurrentDictionary<(string ActorType, string ActorId, string Name), int> readCounts = new();

    /// <inheritdoc />
    public async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(string actorType, string actorId, string name, CancellationToken cancellationToken = default)
    {
        if (name == "__interpreted" && FailNextInterpretedRead)
        {
            FailNextInterpretedRead = false;
            throw new IOException("Injected interpreted state read failure.");
        }
        readCounts.AddOrUpdate((actorType, actorId, name), 1, static (_, count) => count + 1);
        return await inner.ReadAsync(actorType, actorId, name, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(string actorType, string actorId, string name, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(actorType, actorId, name, value, cancellationToken);

    /// <inheritdoc />
    public ValueTask DeleteAsync(string actorType, string actorId, string name, CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(actorType, actorId, name, cancellationToken);

    public int GetReadCount(string actorType, string actorId, string name) =>
        readCounts.TryGetValue((actorType, actorId, name), out var count) ? count : 0;
}
