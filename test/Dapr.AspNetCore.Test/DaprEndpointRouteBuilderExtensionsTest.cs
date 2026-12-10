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

namespace Dapr.AspNetCore.Test;

using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Shouldly;
using Xunit;

public class DaprEndpointRouteBuilderExtensionsTest
{
    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("/api/v1/orders", "api/v1/orders")]
    [InlineData("", "")]
    public void RoutePatternToString_LiteralSegments_SerializesCleanly(string rawPattern, string expected)
    {
        var pattern = RoutePatternFactory.Parse(rawPattern);

        var result = DaprEndpointRouteBuilderExtensions.RoutePatternToString(pattern, "orders-topic");

        result.ShouldBe(expected);
    }

    [Theory]
    [InlineData("api/v{version=1}/orders", "api/v1/orders")]
    [InlineData("/api/v{version:int=2}/orders", "api/v2/orders")]
    [InlineData("api/v{major=1}.{minor=0}/orders", "api/v1.0/orders")]
    public void RoutePatternToString_ParameterWithInlineDefault_ResolvesDefaultValue(string rawPattern, string expected)
    {
        var pattern = RoutePatternFactory.Parse(rawPattern);

        var result = DaprEndpointRouteBuilderExtensions.RoutePatternToString(pattern, "orders-topic");

        result.ShouldBe(expected);
    }

    [Fact]
    public void RoutePatternToString_ParameterWithRouteDefaultsDictionary_ResolvesDefaultValue()
    {
        var pattern = RoutePatternFactory.Parse(
            "api/v{version}/orders",
            defaults: new { version = 3 },
            parameterPolicies: null);

        var result = DaprEndpointRouteBuilderExtensions.RoutePatternToString(pattern, "orders-topic");

        result.ShouldBe("api/v3/orders");
    }

    [Fact]
    public void RoutePatternToString_SeparatorPart_SerializesSeparatorContent()
    {
        var segment = RoutePatternFactory.Segment(
            RoutePatternFactory.LiteralPart("v"),
            RoutePatternFactory.ParameterPart("major", @default: "1"),
            RoutePatternFactory.SeparatorPart("."),
            RoutePatternFactory.ParameterPart("minor", @default: "0"));
        var pattern = RoutePatternFactory.Pattern(
            "api/v{major=1}.{minor=0}/orders",
            [
                RoutePatternFactory.Segment(RoutePatternFactory.LiteralPart("api")),
                segment,
                RoutePatternFactory.Segment(RoutePatternFactory.LiteralPart("orders")),
            ]);

        var result = DaprEndpointRouteBuilderExtensions.RoutePatternToString(pattern, "orders-topic");

        result.ShouldBe("api/v1.0/orders");
    }

    [Theory]
    [InlineData("api/v{version:apiVersion}/orders", "version")]
    [InlineData("api/orders/{id}", "id")]
    [InlineData("api/orders/{id?}", "id")]
    [InlineData("api/v{version=}/orders", "version")]
    public void RoutePatternToString_UnresolvableParameter_ThrowsInvalidOperationException(string rawPattern, string expectedParam)
    {
        var pattern = RoutePatternFactory.Parse(rawPattern);

        var ex = Should.Throw<InvalidOperationException>(() =>
            DaprEndpointRouteBuilderExtensions.RoutePatternToString(pattern, "orders-topic"));

        ex.Message.ShouldContain(rawPattern);
        ex.Message.ShouldContain("orders-topic");
        ex.Message.ShouldContain($"{{{expectedParam}}}");
        ex.Message.ShouldContain("static route");
        ex.Message.ShouldContain("streaming subscriptions");
    }

    [Fact]
    public async Task MapSubscribeHandler_RouteWithDefaultParameter_ReturnsResolvedRoute()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();

        app.MapSubscribeHandler();
        app.MapPost("/api/v{version=1}/orders", () => Results.Ok())
            .WithTopic("pubsub", "orders");
        app.MapPost("/api/v{version=2}/orders/priority", () => Results.Ok())
            .WithTopic(new TopicOptions
            {
                PubsubName = "pubsub",
                Name = "orders",
                Match = "event.type == \"priority\"",
                Priority = 1,
            });

        await app.StartAsync(TestContext.Current.CancellationToken);
        var client = app.GetTestServer().CreateClient();

        var response = await client.GetAsync("/dapr/subscribe", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        var json = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: TestContext.Current.CancellationToken);

        json.ValueKind.ShouldBe(JsonValueKind.Array);
        json.GetArrayLength().ShouldBe(1);

        var sub = json[0];
        sub.GetProperty("pubsubName").GetString().ShouldBe("pubsub");
        sub.GetProperty("topic").GetString().ShouldBe("orders");

        var routes = sub.GetProperty("routes");
        routes.GetProperty("default").GetString().ShouldBe("api/v1/orders");
        routes.GetProperty("rules")[0].GetProperty("path").GetString().ShouldBe("api/v2/orders/priority");
    }

    [Fact]
    public async Task MapSubscribeHandler_RouteWithUnresolvableParameter_ThrowsInvalidOperationException()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();

        app.MapSubscribeHandler();
        app.MapPost("/api/v{version}/orders", () => Results.Ok())
            .WithTopic("pubsub", "orders-unresolvable");

        await app.StartAsync(TestContext.Current.CancellationToken);
        var client = app.GetTestServer().CreateClient();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/dapr/subscribe");
            await client.SendAsync(request, TestContext.Current.CancellationToken);
        });

        ex.Message.ShouldContain("/api/v{version}/orders");
        ex.Message.ShouldContain("orders-unresolvable");
        ex.Message.ShouldContain("{version}");
        ex.Message.ShouldContain("static route");
        ex.Message.ShouldContain("streaming subscriptions");
    }
}
