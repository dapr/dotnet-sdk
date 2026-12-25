// ------------------------------------------------------------------------
// Copyright 2021 The Dapr Authors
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

namespace Dapr.AspNetCore.Test.Integration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

public class SubscribeEndpointTest
{
    [Fact]
    public async Task SubscribeEndpoint_ReportsTopics()
    {
        await using var factory = new AppWebApplicationFactory();
        var httpClient =
            factory.CreateClient(
                new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });

        var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/dapr/subscribe");
        var response = await httpClient.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        var json = await JsonSerializer.DeserializeAsync<JsonElement>(stream,
            cancellationToken: TestContext.Current.CancellationToken);

        json.ValueKind.ShouldBe(JsonValueKind.Array);
        json.GetArrayLength().ShouldBe(18);

        var subscriptions = new List<(string PubsubName, string Topic, string Route, string rawPayload,
            string match, string metadata, string DeadLetterTopic, string bulkSubscribeMetadata)>();

        foreach (var element in json.EnumerateArray())
        {
            var pubsubName = element.GetProperty("pubsubName").GetString();
            var topic = element.GetProperty("topic").GetString();
            var rawPayload = string.Empty;
            var deadLetterTopic = string.Empty;
            var bulkSubscribeMetadata = string.Empty;
            //JsonElement bulkSubscribeMetadata;
            Dictionary<string, string> originalMetadata = new Dictionary<string, string>();

            if (element.TryGetProperty("bulkSubscribe", out var BulkSubscribeMetadata))
            {
                bulkSubscribeMetadata = BulkSubscribeMetadata.ToString();
            }

            if (element.TryGetProperty("deadLetterTopic", out JsonElement DeadLetterTopic))
            {
                deadLetterTopic = DeadLetterTopic.GetString();
            }

            if (element.TryGetProperty("metadata", out JsonElement metadata))
            {
                if (metadata.TryGetProperty("rawPayload", out JsonElement rawPayloadJson))
                {
                    rawPayload = rawPayloadJson.GetString();
                }

                foreach (var originalMetadataProperty in metadata.EnumerateObject().OrderBy(c => c.Name))
                {
                    if (!originalMetadataProperty.Name.Equals("rawPayload"))
                    {
                        originalMetadata.Add(originalMetadataProperty.Name, originalMetadataProperty.Value.GetString());
                    }
                }
            }

            var originalMetadataString = string.Empty;
            if (originalMetadata.Count > 0)
            {
                originalMetadataString = string.Join(";", originalMetadata.Select(c => $"{c.Key}={c.Value}"));
            }

            if (element.TryGetProperty("route", out JsonElement route))
            {
                subscriptions.Add((pubsubName, topic, route.GetString(), rawPayload, string.Empty,
                    originalMetadataString, deadLetterTopic, bulkSubscribeMetadata));
            }
            else if (element.TryGetProperty("routes", out JsonElement routes))
            {
                if (routes.TryGetProperty("rules", out JsonElement rules))
                {
                    foreach (var rule in rules.EnumerateArray())
                    {
                        var match = rule.GetProperty("match").GetString();
                        var path = rule.GetProperty("path").GetString();
                        subscriptions.Add((pubsubName, topic, path, rawPayload, match,
                            originalMetadataString, deadLetterTopic, bulkSubscribeMetadata));
                    }
                }

                if (routes.TryGetProperty("default", out JsonElement defaultProperty))
                {
                    subscriptions.Add((pubsubName, topic, defaultProperty.GetString(), rawPayload,
                        string.Empty, originalMetadataString, deadLetterTopic, bulkSubscribeMetadata));
                }
            }
        }

        subscriptions.ShouldContain(("testpubsub", "A", "topic-a", string.Empty, string.Empty, string.Empty,
            string.Empty, String.Empty));
        subscriptions.ShouldContain(("testpubsub", "A.1", "topic-a", string.Empty, string.Empty, string.Empty,
            string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "B", "B", string.Empty, string.Empty, string.Empty, string.Empty,
            String.Empty));
        subscriptions.ShouldContain(("custom-pubsub", "custom-C", "C", string.Empty, string.Empty, string.Empty,
            string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "register-user", "register-user", string.Empty, string.Empty,
            string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "register-user-plaintext", "register-user-plaintext", string.Empty,
            string.Empty, string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(
            ("pubsub", "D", "D", "true", string.Empty, string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "E", "E", string.Empty, string.Empty, string.Empty, string.Empty,
            String.Empty));
        subscriptions.ShouldContain(("pubsub", "E", "E-Critical", string.Empty, "event.type == \"critical\"",
            string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "E", "E-Important", string.Empty, "event.type == \"important\"",
            string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "F", "multiTopicAttr", string.Empty, string.Empty, string.Empty,
            string.Empty,
            "{\"enabled\":true,\"maxMessagesCount\":100,\"maxAwaitDurationMs\":1000}"));
        subscriptions.ShouldContain(("pubsub", "F.1", "multiTopicAttr", "true", string.Empty, string.Empty,
            string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "G", "G", string.Empty, string.Empty, string.Empty,
            "deadLetterTopicName",
            "{\"enabled\":true,\"maxMessagesCount\":300,\"maxAwaitDurationMs\":1000}"));
        subscriptions.ShouldContain(("pubsub", "splitTopicBuilder", "splitTopics", string.Empty, string.Empty,
            string.Empty, string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "splitTopicAttr", "splitTopics", "true", string.Empty, string.Empty,
            string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "metadata", "multiMetadataTopicAttr", string.Empty, string.Empty,
            "n1=v1;n2=v2,v3", string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "metadata.1", "multiMetadataTopicAttr", "true", string.Empty, "n1=v1",
            string.Empty,
            "{\"enabled\":true,\"maxMessagesCount\":500,\"maxAwaitDurationMs\":2000}"));
        subscriptions.ShouldContain(("pubsub", "splitMetadataTopicBuilder", "splitMetadataTopics", string.Empty,
            string.Empty, "n1=v1;n2=v1", string.Empty, String.Empty));
        subscriptions.ShouldContain(("pubsub", "metadataseparatorbyemptystring",
            "topicmetadataseparatorattrbyemptystring", string.Empty, string.Empty, "n1=v1,", string.Empty,
            String.Empty));
        // Test priority route sorting
        var eTopic = subscriptions.FindAll(e => e.Topic == "E");
        eTopic.Count.ShouldBe(3);
        eTopic[0].Route.ShouldBe("E-Critical");
        eTopic[1].Route.ShouldBe("E-Important");
        eTopic[2].Route.ShouldBe("E");
    }

    private const string WidgetMatch = "event.type == \"widget\"";
    private const string GadgetMatch = "event.type == \"gadget\"";

    [Fact]
    public async Task SubscribeEndpoint_TopicAttributesWithDifferentMatchAndSamePriority_DoesNotLogError()
    {
        var (rules, errors) = await GetOrderRulesAndErrorsAsync(app =>
        {
            app.MapPost("/widgets", [Topic("pubsub", "orders", WidgetMatch, 0)] () => { });
            app.MapPost("/gadgets", [Topic("pubsub", "orders", GadgetMatch, 0)] () => { });
        });

        errors.ShouldBeEmpty();
        rules.ShouldBe([(WidgetMatch, "widgets"), (GadgetMatch, "gadgets")]);
    }

    [Fact]
    public async Task SubscribeEndpoint_TopicOptionsWithDifferentMatchAndSamePriority_DoesNotLogError()
    {
        var (rules, errors) = await GetOrderRulesAndErrorsAsync(app =>
        {
            app.MapPost("/widgets", () => { }).WithTopic(OrderTopic(WidgetMatch, 1));
            app.MapPost("/gadgets", () => { }).WithTopic(OrderTopic(GadgetMatch, 1));
        });

        errors.ShouldBeEmpty();
        rules.ShouldBe([(WidgetMatch, "widgets"), (GadgetMatch, "gadgets")]);
    }

    [Fact]
    public async Task SubscribeEndpoint_SameMatchAndSamePriority_LogsErrorCountingOnlyThoseRules()
    {
        var (rules, errors) = await GetOrderRulesAndErrorsAsync(app =>
        {
            app.MapPost("/widgets", () => { }).WithTopic(OrderTopic(WidgetMatch, 1));
            app.MapPost("/more-widgets", () => { }).WithTopic(OrderTopic(WidgetMatch, 1));
            app.MapPost("/gadgets", () => { }).WithTopic(OrderTopic(GadgetMatch, 1));
        });

        errors.ShouldBe([
            "A subscription to topic orders on pubsub pubsub has duplicate priorities for 1: found 2 occurrences."
        ]);
        rules.ShouldBe([(WidgetMatch, "widgets"), (WidgetMatch, "more-widgets"), (GadgetMatch, "gadgets")]);
    }

    private static TopicOptions OrderTopic(string match, int priority) =>
        new() { PubsubName = "pubsub", Name = "orders", Match = match, Priority = priority };

    private static async Task<(List<(string Match, string Path)> Rules, List<string> Errors)>
        GetOrderRulesAndErrorsAsync(Action<WebApplication> mapEndpoints)
    {
        using var logs = new ErrorLogProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        await using var app = builder.Build();
        mapEndpoints(app);
        app.MapSubscribeHandler();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = app.GetTestClient();
        var body = await client.GetStringAsync("/dapr/subscribe", TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(body);
        var subscription = json.RootElement.EnumerateArray().ShouldHaveSingleItem();
        subscription.GetProperty("topic").GetString().ShouldBe("orders");
        var rules = subscription.GetProperty("routes").GetProperty("rules").EnumerateArray()
            .Select(rule => (rule.GetProperty("match").GetString(), rule.GetProperty("path").GetString()))
            .ToList();

        return (rules, logs.Errors);
    }

    private sealed class ErrorLogProvider : ILoggerProvider, ILogger
    {
        public List<string> Errors { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            lock (Errors)
            {
                Errors.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
