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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Dapr.Testcontainers;
using Dapr.Testcontainers.Common;
using Dapr.Testcontainers.Common.Testing;
using Dapr.Testcontainers.Harnesses;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dapr.IntegrationTest.DaprClient;

public sealed class SubscribeRoutePatternIntegrationTests : IAsyncLifetime
{
    private const string PubSubName = Constants.DaprComponentNames.PubSubComponentName;
    private const string ParameterDefaultTopic = "route-pattern-param-default";
    private const string SeparatorDefaultTopic = "route-pattern-separator-default";

    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(60);

    private DaprTestApplication? _application;
    private PubSubHarness? _harness;

    public sealed record TestMessage(string Id, string Value);

    private sealed class ReceivedMessages
    {
        public ConcurrentQueue<TestMessage> Orders { get; } = new();
        public ConcurrentQueue<TestMessage> Items { get; } = new();
    }

    public async ValueTask InitializeAsync()
    {
        var componentsDir = TestDirectoryManager.CreateTestDirectory("route-pattern-subscribe-components");
        _harness = new DaprHarnessBuilder(componentsDir).BuildPubSub();

        _application = await new DaprTestApplicationBuilder(_harness)
            .WithDaprStartupOrder(false)
            .ConfigureServices(builder =>
            {
                builder.Services.AddSingleton<ReceivedMessages>();
            })
            .ConfigureApp(app =>
            {
                var received = app.Services.GetRequiredService<ReceivedMessages>();

                app.UseCloudEvents();
                app.MapSubscribeHandler();

                app.MapPost("/api/v{version=1}/orders", async (HttpContext context) =>
                {
                    var message = await context.Request.ReadFromJsonAsync<TestMessage>(context.RequestAborted);
                    if (message is not null)
                    {
                        received.Orders.Enqueue(message);
                    }

                    return Results.Ok();
                }).WithTopic(PubSubName, ParameterDefaultTopic);

                app.MapPost("/api/v{major=1}.{minor=0}/items", async (HttpContext context) =>
                {
                    var message = await context.Request.ReadFromJsonAsync<TestMessage>(context.RequestAborted);
                    if (message is not null)
                    {
                        received.Items.Enqueue(message);
                    }

                    return Results.Ok();
                }).WithTopic(PubSubName, SeparatorDefaultTopic);
            })
            .BuildAndStartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_application is not null)
        {
            await _application.DisposeAsync();
        }
    }

    [Fact]
    public async Task MapSubscribeHandler_ParameterizedRoutesWithDefaults_ReceivePublishedMessagesFromDapr()
    {
        Assert.NotNull(_application);
        Assert.NotNull(_harness);

        var ct = TestContext.Current.CancellationToken;
        var received = _application!.GetRequiredService<ReceivedMessages>();

        var orderMessage = new TestMessage("order-1", "parameter-default");
        var itemMessage = new TestMessage("item-1", "separator-default");

        await PublishAsync(ParameterDefaultTopic, orderMessage, ct);
        await PublishAsync(SeparatorDefaultTopic, itemMessage, ct);

        var deliveredOrder = await WaitForAsync(
            () => received.Orders.FirstOrDefault(m => m.Id == orderMessage.Id),
            m => m is not null,
            ct);

        var deliveredItem = await WaitForAsync(
            () => received.Items.FirstOrDefault(m => m.Id == itemMessage.Id),
            m => m is not null,
            ct);

        Assert.NotNull(deliveredOrder);
        Assert.Equal(orderMessage.Value, deliveredOrder!.Value);

        Assert.NotNull(deliveredItem);
        Assert.Equal(itemMessage.Value, deliveredItem!.Value);
    }

    private async Task PublishAsync(string topic, TestMessage message, CancellationToken cancellationToken)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{_harness!.DaprHttpPort}"),
            Timeout = TimeSpan.FromSeconds(30)
        };

        var content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/v1.0/publish/{PubSubName}/{topic}", content, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<T> WaitForAsync<T>(
        Func<T> read,
        Func<T, bool> isSatisfied,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < DeliveryTimeout)
        {
            var value = read();
            if (isSatisfied(value))
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new TimeoutException(
            $"The expected pub/sub message was not delivered within {DeliveryTimeout}.");
    }
}
