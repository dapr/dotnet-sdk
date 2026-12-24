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

using Dapr.Actors.Next.Abstractions;
using Dapr.Actors.Next.Core.Serialization;
using Dapr.Actors.Next.Core.Timers;
using Dapr.Common.Serialization;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using P = Dapr.Client.Autogen.Grpc.v1;

namespace Dapr.Actors.Next.Core.Test;

public sealed class DaprSidecarActorReminderSchedulerTests
{
    private static readonly IActorWireSerializer Serializer = new ActorWireSerializer(new JsonDaprSerializer());

    [Fact]
    public async Task ScheduleAsync_omits_period_when_period_is_zero()
    {
        var invoker = new CapturingCallInvoker();
        var scheduler = new DaprSidecarActorReminderScheduler(new P.Dapr.DaprClient(invoker), Serializer);

        await scheduler.ScheduleAsync(
            "TestActor",
            ActorId.Create("actor-1"),
            "once",
            TimeSpan.FromSeconds(2),
            TimeSpan.Zero,
            "\"payload\"");

        var request = Assert.Single(invoker.Requests);
        Assert.Equal("2000ms", request.DueTime);
        Assert.Equal(string.Empty, request.Period);
    }

    [Fact]
    public async Task ScheduleAsync_formats_period_when_period_is_positive()
    {
        var invoker = new CapturingCallInvoker();
        var scheduler = new DaprSidecarActorReminderScheduler(new P.Dapr.DaprClient(invoker), Serializer);

        await scheduler.ScheduleAsync(
            "TestActor",
            ActorId.Create("actor-1"),
            "repeating",
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            "\"payload\"");

        var request = Assert.Single(invoker.Requests);
        Assert.Equal("2000ms", request.DueTime);
        Assert.Equal("5000ms", request.Period);
    }

    private sealed class CapturingCallInvoker : CallInvoker
    {
        public List<P.RegisterActorReminderRequest> Requests { get; } = [];

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
        {
            if (request is P.RegisterActorReminderRequest registerRequest)
            {
                Requests.Add(registerRequest);
            }

            object response = new Empty();
            return new AsyncUnaryCall<TResponse>(
                Task.FromResult((TResponse)response),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                static () => { });
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request) => throw new NotSupportedException();

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request) => throw new NotSupportedException();

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options) => throw new NotSupportedException();

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options) => throw new NotSupportedException();
    }
}
