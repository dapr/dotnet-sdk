// ------------------------------------------------------------------------
// Copyright 2026 The Dapr Authors
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//     http://www.apache.org/licenses/LICENSE-2.0
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// ------------------------------------------------------------------------

using System.Diagnostics;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dapr.Actors.Next.Streams;

/// <summary>
/// Opens and supervises all generated actor stream subscriptions for this app instance.
/// </summary>
public sealed class ActorStreamSubscriptionHostedService : IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan DefaultInitialReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultMaxReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly IActorStreamSubscriptionRegistry registry;
    private readonly DaprMessagingActorStreamSubscriber subscriber;
    private readonly ILogger<ActorStreamSubscriptionHostedService> logger;
    private readonly TimeSpan initialReconnectDelay;
    private readonly TimeSpan maxReconnectDelay;
    private readonly List<Task> runners = [];
    private CancellationTokenSource? stoppingCts;

    /// <summary>
    /// Initializes a new instance of <see cref="ActorStreamSubscriptionHostedService"/>.
    /// </summary>
    public ActorStreamSubscriptionHostedService(
        IActorStreamSubscriptionRegistry registry,
        DaprMessagingActorStreamSubscriber subscriber,
        ILogger<ActorStreamSubscriptionHostedService> logger)
        : this(registry, subscriber, logger, DefaultInitialReconnectDelay, DefaultMaxReconnectDelay)
    {
    }

    internal ActorStreamSubscriptionHostedService(
        IActorStreamSubscriptionRegistry registry,
        DaprMessagingActorStreamSubscriber subscriber,
        ILogger<ActorStreamSubscriptionHostedService> logger,
        TimeSpan initialReconnectDelay,
        TimeSpan maxReconnectDelay)
    {
        this.registry = registry;
        this.subscriber = subscriber;
        this.logger = logger;
        this.initialReconnectDelay = initialReconnectDelay > TimeSpan.Zero ? initialReconnectDelay : DefaultInitialReconnectDelay;
        this.maxReconnectDelay = maxReconnectDelay >= this.initialReconnectDelay ? maxReconnectDelay : this.initialReconnectDelay;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (registry.Subscriptions.Count == 0)
        {
            return;
        }

        var initialHandles = new List<(ActorStreamSubscription Subscription, IAsyncDisposable Handle)>(registry.Subscriptions.Count);

        try
        {
            foreach (var subscription in registry.Subscriptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var handle = await subscriber.SubscribeAsync(subscription, cancellationToken).ConfigureAwait(false);
                initialHandles.Add((subscription, handle));
                logger.LogInformation(
                    "Opened actor stream subscription {PubsubName}/{Topic} for {ActorType}.{MethodName}.",
                    subscription.PubsubName,
                    subscription.Topic,
                    subscription.ActorType,
                    subscription.MethodName);
            }
        }
        catch
        {
            foreach (var (subscription, handle) in initialHandles)
            {
                await DisposeHandleSafelyAsync(handle, subscription).ConfigureAwait(false);
            }

            throw;
        }

        stoppingCts = new CancellationTokenSource();
        foreach (var (subscription, handle) in initialHandles)
        {
            runners.Add(RunSubscriptionLoopAsync(subscription, handle, stoppingCts.Token));
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (stoppingCts is null)
        {
            return;
        }

        await stoppingCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await Task.WhenAll(runners).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Host shutdown deadline elapsed or was cancelled; loops observe the cancelled token.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "One or more actor stream subscription loops faulted while stopping.");
        }
        finally
        {
            runners.Clear();
            stoppingCts.Dispose();
            stoppingCts = null;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunSubscriptionLoopAsync(
        ActorStreamSubscription subscription,
        IAsyncDisposable initialHandle,
        CancellationToken stoppingToken)
    {
        IAsyncDisposable? handle = initialHandle;
        var reconnectDelay = initialReconnectDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            var openedAt = Stopwatch.GetTimestamp();
            var completedCleanly = false;

            try
            {
                if (handle is null)
                {
                    handle = await subscriber.SubscribeAsync(subscription, stoppingToken).ConfigureAwait(false);
                    openedAt = Stopwatch.GetTimestamp();
                    logger.LogInformation(
                        "Re-opened actor stream subscription {PubsubName}/{Topic} for {ActorType}.{MethodName}.",
                        subscription.PubsubName,
                        subscription.Topic,
                        subscription.ActorType,
                        subscription.MethodName);
                }

                if (handle is IDaprSubscription observable)
                {
                    // Race subscription completion against host shutdown so StopAsync can unblock even if
                    // the underlying stream never naturally completes.
                    var cancellationTask = Task.Delay(Timeout.Infinite, stoppingToken);
                    var completed = await Task.WhenAny(observable.Completion, cancellationTask).ConfigureAwait(false);
                    await completed.ConfigureAwait(false);

                    completedCleanly = true;
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        if (Stopwatch.GetElapsedTime(openedAt) >= maxReconnectDelay)
                        {
                            reconnectDelay = initialReconnectDelay;
                        }

                        logger.LogWarning(
                            "Actor stream subscription {PubsubName}/{Topic} for {ActorType}.{MethodName} ended; reconnecting in {Delay}.",
                            subscription.PubsubName,
                            subscription.Topic,
                            subscription.ActorType,
                            subscription.MethodName,
                            reconnectDelay);
                    }
                }
                else
                {
                    await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (Stopwatch.GetElapsedTime(openedAt) >= maxReconnectDelay)
                {
                    reconnectDelay = initialReconnectDelay;
                }

                logger.LogWarning(
                    ex,
                    "Actor stream subscription {PubsubName}/{Topic} for {ActorType}.{MethodName} faulted; reconnecting in {Delay}.",
                    subscription.PubsubName,
                    subscription.Topic,
                    subscription.ActorType,
                    subscription.MethodName,
                    reconnectDelay);
            }
            finally
            {
                if (handle is not null)
                {
                    await DisposeHandleSafelyAsync(handle, subscription).ConfigureAwait(false);
                    handle = null;
                }
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(reconnectDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            reconnectDelay = completedCleanly
                ? initialReconnectDelay
                : NextBackoffDelay(reconnectDelay, maxReconnectDelay);
        }
    }

    private async ValueTask DisposeHandleSafelyAsync(IAsyncDisposable handle, ActorStreamSubscription subscription)
    {
        try
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to cleanly dispose actor stream subscription {PubsubName}/{Topic} for {ActorType}.{MethodName}.",
                subscription.PubsubName,
                subscription.Topic,
                subscription.ActorType,
                subscription.MethodName);
        }
    }

    private static TimeSpan NextBackoffDelay(TimeSpan currentDelay, TimeSpan maxDelay)
    {
        var doubledTicks = currentDelay.Ticks * 2;
        return doubledTicks >= maxDelay.Ticks ? maxDelay : TimeSpan.FromTicks(doubledTicks);
    }
}
