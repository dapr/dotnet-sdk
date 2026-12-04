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
using System.Reflection;
using System.Text.Json;
using Dapr.DurableTask.Protobuf;
using Dapr.Testcontainers.Xunit.Attributes;
using Dapr.Workflow.Abstractions;
using Dapr.Common.Serialization;
using Dapr.Workflow.Serialization;
using Dapr.Workflow.Versioning;
using Dapr.Workflow.Worker;
using Dapr.Workflow.Worker.Grpc;
using Dapr.Workflow.Worker.Internal;
using Dapr.Workflow.Payloads;
using DelayedPayloadConverter = Dapr.Workflow.Test.Payloads.BinaryStorePayloadTests.DelayedPayloadConverter;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Type = System.Type;

namespace Dapr.Workflow.Test.Worker;

public class WorkflowWorkerTests
{
    [Fact]
    public async Task ActivityContextUsesTheResolverFromItsExecutionScope()
    {
        using var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reference = new PayloadReference("store", "key", 0, "hash");
        var resolver = new Mock<IWorkflowPayloadResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.WriteAsync(It.IsAny<Func<Stream, CancellationToken, Task>>(),
                new WorkflowPayloadPrefixContext("instance", null, "activity"),
                It.IsAny<CancellationToken>())).ReturnsAsync(reference);
        using var services = new ServiceCollection()
            .AddScoped<IWorkflowPayloadResolver>(_ => resolver.Object).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        factory.AddActivity("activity", new InlineActivity(typeof(object), async (context, _) =>
        {
            Assert.True(context.HasPayloadResolver());
            Assert.Equal(workerCancellation.Token, context.CancellationToken);
            Assert.Same(reference, await context.WritePayloadAsync((_, _) => Task.CompletedTask));
            return 42;
        }));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);
        typeof(WorkflowWorker).GetField("_stoppingToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(worker, workerCancellation.Token);
        var response = await InvokeHandleActivityResponseAsync(worker, new ActivityRequest
        {
            Name = "activity", WorkflowInstance = new() { InstanceId = "instance" }
        });
        Assert.Null(response.FailureDetails);
        Assert.Equal("42", response.Result);
        resolver.VerifyAll();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("ancestor", null)]
    [InlineData("instance", "owner-workflow")]
    [InlineData("blank", null)]
    public async Task ActivityPrefixMetadataUsesOnlyMatchingPropagatedHistory(string? historyInstance, string? expectedName)
    {
        var codec = new DelayedPayloadConverter();
        using var services = new ServiceCollection().AddSingleton<IWorkflowPayloadConverter>(codec).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        factory.AddActivity("registered-activity", new InlineActivity(typeof(int), (context, input) =>
        {
            var metadata = Assert.IsAssignableFrom<IWorkflowFeatureSource>(context)
                .GetFeature<WorkflowPayloadPrefixContext>();
            Assert.Equal(new WorkflowPayloadPrefixContext("instance", expectedName, "registered-activity"), metadata);
            return Task.FromResult(input);
        }));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);
        var request = new ActivityRequest
        {
            Name = "registered-activity", Input = "wire:42", WorkflowInstance = new() { InstanceId = "instance" }
        };
        if (historyInstance is not null)
        {
            request.PropagatedHistory = new()
            {
                Chunks =
                {
                    new PropagatedHistoryChunk { InstanceId = "ancestor", WorkflowName = "not-the-owner" },
                    new PropagatedHistoryChunk
                    {
                        InstanceId = historyInstance == "blank" ? "instance" : historyInstance,
                        WorkflowName = historyInstance == "blank" ? "" : "owner-workflow"
                    }
                }
            };
        }

        var response = await InvokeHandleActivityResponseAsync(worker, request);
        Assert.Null(response.FailureDetails);
        var expected = new WorkflowPayloadPrefixContext("instance", expectedName, "registered-activity");
        Assert.Equal(expected, Assert.Single(codec.Reads).ToPrefixContext());
        Assert.Equal(expected, Assert.Single(codec.Writes).Site.ToPrefixContext());
    }

    [MinimumDaprRuntimeFact("1.19")]
    public async Task WorkerShutdownDuringPayloadReadDoesNotProduceFailedWorkflowHistory()
    {
        var codec = new DelayedPayloadConverter();
        using var services = new ServiceCollection().AddSingleton<IWorkflowPayloadConverter>(codec).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("workflow", new InlineWorkflow(typeof(int), (_, input) => Task.FromResult(input)));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        typeof(WorkflowWorker).GetField("_stoppingToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(worker, cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeHandleWorkflowResponseAsync(worker,
            new WorkflowRequest
            {
                InstanceId = "instance",
                NewEvents = { new HistoryEvent { ExecutionStarted = new() { Name = "workflow", Input = "wire:1" } } }
            }));
    }

    [MinimumDaprRuntimeFact("1.19")]
    public async Task FailedPayloadReadFaultsWorkflowInsteadOfYieldingWithoutActions()
    {
        var codec = new DelayedPayloadConverter();
        using var services = new ServiceCollection().AddSingleton<IWorkflowPayloadConverter>(codec).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("workflow", new InlineWorkflow(typeof(object),
            async (context, _) => await context.CallActivityAsync<int>("activity")));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);
        var response = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "instance",
            PastEvents =
            {
                new HistoryEvent { ExecutionStarted = new() { Name = "workflow" } },
                new HistoryEvent { EventId = 0, TaskScheduled = new() { Name = "activity" } }
            },
            NewEvents =
            {
                new HistoryEvent { TaskCompleted = new() { TaskScheduledId = 0, Result = "wire:{invalid-json}" } }
            }
        });

        var completion = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.Equal(OrchestrationStatus.Failed, completion.WorkflowStatus);
        Assert.Equal(typeof(JsonException).FullName, completion.FailureDetails.ErrorType);
    }

    [MinimumDaprRuntimeFact("1.19")]
    public async Task PayloadReadsDrainBeforeAdvancingReplayAndOnlyNewActionsAreEncoded()
    {
        var codec = new DelayedPayloadConverter();
        using var services = new ServiceCollection().AddSingleton<IWorkflowPayloadConverter>(codec).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        var firstTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var completionTime = firstTime.AddMinutes(1);
        var seen = new List<(DateTime Time, bool Replaying)>();
        factory.AddWorkflow("workflow", new InlineWorkflow(typeof(int), async (context, input) =>
        {
            Assert.Equal(7, input);
            var result = await context.CallActivityAsync<int>("first", input);
            seen.Add((context.CurrentUtcDateTime, context.IsReplaying));
            var status = new List<string> { "snapshot" };
            context.SetCustomStatus(status);
            status.Add("not-persisted");
            return await context.CallActivityAsync<int>("second", result);
        }));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);
        var request = new WorkflowRequest
        {
            InstanceId = "instance",
            PastEvents =
            {
                new HistoryEvent { WorkflowStarted = new(), Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(firstTime) },
                new HistoryEvent { ExecutionStarted = new() { Name = "workflow", Input = "wire:7" } },
                new HistoryEvent { EventId = 0, TaskScheduled = new() { Name = "first", Input = "wire:7" } },
                new HistoryEvent { WorkflowStarted = new(), Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(completionTime) },
                new HistoryEvent { TaskCompleted = new() { TaskScheduledId = 0, Result = "wire:8" } }
            },
            NewEvents =
            {
                new HistoryEvent { WorkflowStarted = new(), Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(firstTime.AddMinutes(2)) }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal((completionTime, true), Assert.Single(seen));
        var action = Assert.Single(response.Actions);
        Assert.Equal("second", action.ScheduleTask.Name);
        Assert.Equal("wire:8", action.ScheduleTask.Input);
        Assert.Equal("wire:[\"snapshot\"]", response.CustomStatus);
        Assert.Equal([PayloadKind.ActivityInput, PayloadKind.CustomStatus], codec.Writes.Select(write => write.Site.Kind));
        Assert.Equal([PayloadKind.WorkflowInput, PayloadKind.ActivityOutput], codec.Reads.Select(site => site.Kind));
        Assert.Equal("wire:8", request.PastEvents[^1].TaskCompleted.Result);
    }

    [MinimumDaprRuntimeFact("1.19")]
    public async Task ActivityPayloadBoundariesDecodeBeforeUserCodeAndEncodeAfterIt()
    {
        var codec = new DelayedPayloadConverter();
        using var services = new ServiceCollection().AddSingleton<IWorkflowPayloadConverter>(codec).BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        factory.AddActivity("activity", new InlineActivity(typeof(int), (_, input) => Task.FromResult<object?>((int)input! + 1)));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory, NullLoggerFactory.Instance,
            new JsonDaprSerializer(), services);

        var response = await InvokeHandleActivityResponseAsync(worker, new ActivityRequest
        {
            Name = "activity", Input = "wire:41", WorkflowInstance = new() { InstanceId = "instance" }
        });

        Assert.Null(response.FailureDetails);
        Assert.Equal("wire:42", response.Result);
        Assert.Equal(new(PayloadKind.ActivityInput, "instance", "activity"), Assert.Single(codec.Reads));
        Assert.Equal(("42", new PayloadSite(PayloadKind.ActivityOutput, "instance", "activity")), Assert.Single(codec.Writes));
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNullException_WhenGrpcClientIsNull()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new WorkflowWorker(null!, Mock.Of<IWorkflowsFactory>(), Mock.Of<ILoggerFactory>(), Mock.Of<IWorkflowSerializer>(),
                new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNullException_WhenWorkflowsFactoryIsNull()
    {
        var grpcClient = CreateGrpcClientMock().Object;

        Assert.Throws<ArgumentNullException>(() =>
            new WorkflowWorker(grpcClient, null!, Mock.Of<ILoggerFactory>(), Mock.Of<IWorkflowSerializer>(),
                new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNullException_WhenLoggerFactoryIsNull()
    {
        var grpcClient = CreateGrpcClientMock().Object;

        Assert.Throws<ArgumentNullException>(() =>
            new WorkflowWorker(grpcClient, Mock.Of<IWorkflowsFactory>(), null!, Mock.Of<IWorkflowSerializer>(),
                new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNullException_WhenSerializerIsNull()
    {
        var grpcClient = CreateGrpcClientMock().Object;

        Assert.Throws<ArgumentNullException>(() =>
            new WorkflowWorker(grpcClient, Mock.Of<IWorkflowsFactory>(), Mock.Of<ILoggerFactory>(), null!,
                new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNullException_WhenServiceProviderIsNull()
    {
        var grpcClient = CreateGrpcClientMock().Object;

        Assert.Throws<ArgumentNullException>(() =>
            new WorkflowWorker(grpcClient, Mock.Of<IWorkflowsFactory>(), Mock.Of<ILoggerFactory>(), Mock.Of<IWorkflowSerializer>(),
                null!));
    }

    [Fact]
    public async Task StopAsync_ShouldNotThrow_WhenProtocolHandlerWasNeverCreated()
    {
        var grpcClient = CreateGrpcClientMock().Object;
        var worker = new WorkflowWorker(
            grpcClient,
            Mock.Of<IWorkflowsFactory>(),
            NullLoggerFactory.Instance,
            Mock.Of<IWorkflowSerializer>(),
            new ServiceCollection().BuildServiceProvider());

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAsync_ShouldDisposeProtocolHandler_WhenPresent()
    {
        var grpcClient = CreateGrpcClientMock().Object;
        var worker = new WorkflowWorker(
            grpcClient,
            Mock.Of<IWorkflowsFactory>(),
            NullLoggerFactory.Instance,
            Mock.Of<IWorkflowSerializer>(),
            new ServiceCollection().BuildServiceProvider());

        var protocolHandler = new GrpcProtocolHandler(CreateGrpcClientMock().Object, NullLoggerFactory.Instance);

        var field = typeof(WorkflowWorker).GetField("_protocolHandler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(worker, protocolHandler);

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldComplete_WhenGrpcStreamCompletesImmediately()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var grpcClientMock = CreateGrpcClientMock();
        grpcClientMock
            .Setup(x => x.GetWorkItems(It.IsAny<GetWorkItemsRequest>(), It.IsAny<CallOptions>()))
            .Callback(() => startedTcs.TrySetResult())
            .Returns(CreateServerStreamingCall(EmptyWorkItems()));

        var worker = new WorkflowWorker(
            grpcClientMock.Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            services);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var executeTask = InvokeExecuteAsync(worker, cts.Token);

        // Wait until the worker actually tries to connect, then stop it cleanly.
        await startedTcs.Task.WaitAsync(cts.Token);
        await cts.CancelAsync();

        await executeTask;
    }

    /// <summary>
    /// The stateful-history options are a user-facing escape hatch, so they have to survive the trip
    /// from <see cref="WorkflowRuntimeOptions"/> through the worker into the protocol handler. This
    /// asserts it behaviourally, on the capability the handler actually puts on the wire; all four
    /// options are forwarded together on the same construction, so proving one proves the wiring.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ExecuteAsync_ShouldForwardDisableStatefulHistory_ToTheProtocolHandler(
        bool disableStatefulHistory, bool expectCapabilityAdvertised)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factory = new StubWorkflowsFactory();

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GetWorkItemsRequest? capturedRequest = null;

        var grpcClientMock = CreateGrpcClientMock();
        grpcClientMock
            .Setup(x => x.GetWorkItems(It.IsAny<GetWorkItemsRequest>(), It.IsAny<CallOptions>()))
            .Callback<GetWorkItemsRequest, CallOptions>((r, _) =>
            {
                capturedRequest ??= r;
                startedTcs.TrySetResult();
            })
            .Returns(CreateServerStreamingCall(EmptyWorkItems()));

        var options = new WorkflowRuntimeOptions
        {
            DisableStatefulHistory = disableStatefulHistory,
            HistoryCacheTtl = TimeSpan.FromMinutes(2),
            HistoryCacheMaxInstances = 50,
            HistoryCacheMaxBytes = 4096
        };

        var worker = new WorkflowWorker(
            grpcClientMock.Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            services,
            configuration: null,
            options: options);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var executeTask = InvokeExecuteAsync(worker, cts.Token);

        await startedTcs.Task.WaitAsync(cts.Token);
        await cts.CancelAsync();
        await executeTask;

        Assert.NotNull(capturedRequest);
        Assert.Equal(expectCapabilityAdvertised,
            capturedRequest!.Capabilities.Contains(WorkerCapability.StatefulHistory));
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnTerminatedCompletion_WhenReplayLatestEventIsExecutionTerminated()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // Intentionally no workflow registrations: this verifies the termination path
        // is acknowledged before workflow lookup/instantiation.
        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf-not-registered", Input = "" }
                }
            },
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionTerminated = new ExecutionTerminatedEvent()
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var action = Assert.Single(response.Actions);
        Assert.NotNull(action.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Terminated, action.CompleteWorkflow!.WorkflowStatus);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnTerminatedCompletion_WhenOtherEventsFollowTermination()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // Termination does not require activating the workflow, even with later events.
        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf-not-registered", Input = "" }
                }
            },
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionTerminated = new ExecutionTerminatedEvent()
                },
                new HistoryEvent
                {
                    WorkflowStarted = new WorkflowStartedEvent()
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var action = Assert.Single(response.Actions);
        Assert.NotNull(action.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Terminated, action.CompleteWorkflow!.WorkflowStatus);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnEmptyResponse_WhenLatestEventIsExecutionSuspended()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf-not-registered", Input = "" }
                }
            },
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionSuspended = new ExecutionSuspendedEvent()
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Empty(response.Actions);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldNotShortCircuit_WhenLatestEventIsExecutionResumed()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf-not-registered", Input = "" }
                }
            },
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionResumed = new ExecutionResumedEvent()
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var action = Assert.Single(response.Actions);
        Assert.NotNull(action.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Failed, action.CompleteWorkflow!.WorkflowStatus);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldSwallowOperationCanceledException_WhenStoppingTokenIsCanceled()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();

        var grpcClientMock = CreateGrpcClientMock();
        grpcClientMock
            .Setup(x => x.GetWorkItems(It.IsAny<GetWorkItemsRequest>(), It.IsAny<CallOptions>()))
            .Returns((GetWorkItemsRequest _, CallOptions opt) =>
            {
                opt.CancellationToken.ThrowIfCancellationRequested();
                return CreateServerStreamingCall(EmptyWorkItems());
            });

        var worker = new WorkflowWorker(
            grpcClientMock.Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            services);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await InvokeExecuteAsync(worker, cts.Token);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_ShouldComplete_WhenCompletionEventArrivesLater()
    {
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var context = new WorkflowOrchestrationContext(
            name: "wf",
            instanceId: "parent",
            currentUtcDateTime: new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            workflowSerializer: serializer,
            loggerFactory: NullLoggerFactory.Instance, new WorkflowVersionTracker([]));

        var task = context.CallChildWorkflowAsync<int>("ChildWf");

        var creationHistory = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent
                {
                    Name = "ChildWf"
                }
            }
        };

        context.ProcessEvents(creationHistory, true);

        Assert.False(task.IsCompleted);

        var completionHistory = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 0,
                    Result = "99"
                }
            }
        };

        context.ProcessEvents(completionHistory, false);
        var value = await task;

        Assert.Equal(99, value);
        Assert.Empty(context.PendingActions);
    }

    [Fact]
    public void CallChildWorkflowAsync_ShouldPreserveRouterTargetAppId_OnScheduledAction()
    {
        const string appId1 = "this-app";
        const string appId2 = "remote-app";

        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = new WorkflowOrchestrationContext(
            "wf", "parent", new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            serializer, NullLoggerFactory.Instance, new WorkflowVersionTracker([]), appId1);

        _ = context.CallChildWorkflowAsync<int>("ChildWf", options: new ChildWorkflowTaskOptions { TargetAppId = appId2 });

        var action = Assert.Single(context.PendingActions);
        Assert.NotNull(action.CreateChildWorkflow);
        Assert.NotNull(action.Router);
        Assert.Equal(appId1, action.Router.SourceAppID);
        Assert.Equal(appId2, action.Router.TargetAppID);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_ShouldComplete_WhenCompletionArrivedBeforeCall()
    {
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = new WorkflowOrchestrationContext(
            "wf", "parent", new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            serializer, NullLoggerFactory.Instance, new WorkflowVersionTracker([]));

        var completionEvent = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 0,
                    Result = "13"
                }
            }
        };

        // Completion arrives before the call; nothing happens yet.
        context.ProcessEvents(completionEvent, false);

        var task = context.CallChildWorkflowAsync<int>("ChildWf");

        context.ProcessEvents([
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent { Name = "ChildWf" }
            }
        ], false);

        // Replay the completion now that the task exists.
        context.ProcessEvents(completionEvent, false);

        var value = await task;
        Assert.Equal(13, value);
        Assert.Empty(context.PendingActions);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_ShouldIgnoreDuplicateCompletionEvents()
    {
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = new WorkflowOrchestrationContext(
            "wf", "parent", new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            serializer, NullLoggerFactory.Instance, new WorkflowVersionTracker([]));

        var task = context.CallChildWorkflowAsync<int>("ChildWf");

        context.ProcessEvents([
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent { Name = "ChildWf" }
            }
        ], true);

        context.ProcessEvents([
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 999,
                    Result = "100"
                }
            },
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 0,
                    Result = "200"
                }
            }
        ], false);

        var value = await task;
        Assert.Equal(200, value);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldAllowWorkflowToComplete_OnSecondPass_WhenChildCompletionInHistory()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();

        // Workflow: await a child workflow, then return null (output ignored here)
        factory.AddWorkflow("InitialWorkflow", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.CallChildWorkflowAsync<int>("TargetWorkflow", input: 7,
                    options: new ChildWorkflowTaskOptions(InstanceId: "remote-workflow-instance", TargetAppId: "workflow-app-2"));
                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // Pass 1: only ExecutionStarted, so it should schedule CreateSubOrchestration and yield (not completed)
        var pass1 = new WorkflowRequest
        {
            InstanceId = "initial-workflow-instance",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "InitialWorkflow", Input = "" }
                }
            }
        };

        var resp1 = await InvokeHandleWorkflowResponseAsync(worker, pass1);
        Assert.Contains(resp1.Actions, a => a.CreateChildWorkflow != null);
        Assert.DoesNotContain(resp1.Actions, a => a.CompleteWorkflow != null);

        // Pass 2: include sub-orchestration completed with taskScheduledId=0
        var pass2 = new WorkflowRequest
        {
            InstanceId = "initial-workflow-instance",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "InitialWorkflow", Input = "" }
                },
                new HistoryEvent
                {
                    ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent
                    {
                        InstanceId = "remote-workflow-instance",
                        Name = "TargetWorkflow",
                        Input = "7"
                    }
                },
                new HistoryEvent
                {
                    ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                    {
                        TaskScheduledId = 0,
                        Result = "21"
                    }
                }
            }
        };

        var resp2 = await InvokeHandleWorkflowResponseAsync(worker, pass2);
        Assert.Contains(resp2.Actions, a => a.CompleteWorkflow != null);
        Assert.Equal(OrchestrationStatus.Completed, resp2.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!.WorkflowStatus);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldNotRescheduleDetachedWorkflow_OnReplay()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factory = new StubWorkflowsFactory();

        factory.AddWorkflow("InitialWorkflow", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.ScheduleNewDetachedWorkflowAsync(
                    "DetachedWorkflow", "detached-workflow-instance", 7);
                await ctx.WaitForExternalEventAsync<string>("never");
                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var first = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "initial-workflow-instance",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "InitialWorkflow",
                        Input = ""
                    }
                }
            }
        });

        var createAction = Assert.Single(first.Actions);
        Assert.Equal("DetachedWorkflow", createAction.CreateDetachedWorkflow.Name);
        Assert.Equal("detached-workflow-instance", createAction.CreateDetachedWorkflow.InstanceId);
        Assert.Equal("7", createAction.CreateDetachedWorkflow.Input);

        var replay = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "initial-workflow-instance",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "InitialWorkflow",
                        Input = ""
                    }
                },
                new HistoryEvent
                {
                    EventId = createAction.Id,
                    DetachedWorkflowInstanceCreated = new DetachedWorkflowInstanceCreatedEvent
                    {
                        InstanceId = "detached-workflow-instance"
                    }
                }
            }
        });

        Assert.DoesNotContain(replay.Actions, action => action.CreateDetachedWorkflow is not null);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldNotRescheduleDetachedWorkflow_OnRerunUnderNewInstanceId()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factory = new StubWorkflowsFactory();

        factory.AddWorkflow("Parent", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.CallActivityAsync<string>("Before");
                var detachedId = await ctx.ScheduleNewDetachedWorkflowAsync(
                    "DetachedWorkflow", ctx.NewGuid().ToString("N"));
                return await ctx.CallActivityAsync<string>("After", detachedId);
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        HistoryEvent[] beforeCompleted =
        [
            new() { ExecutionStarted = new() { Name = "Parent", Input = "" } },
            new() { EventId = 0, TaskScheduled = new() { Name = "Before" } },
            new() { TaskCompleted = new() { TaskScheduledId = 0, Result = "\"ok\"" } }
        ];

        var original = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "original", PastEvents = { beforeCompleted }
        });

        var spawn = Assert.Single(original.Actions, a => a.CreateDetachedWorkflow is not null);
        var originalDetachedId = spawn.CreateDetachedWorkflow.InstanceId;

        // A rerun from the "After" activity keeps the spawn in history and replays it under a new instance ID.
        var rerun = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "rerun",
            PastEvents =
            {
                beforeCompleted,
                new HistoryEvent
                {
                    EventId = spawn.Id,
                    DetachedWorkflowInstanceCreated = new() { InstanceId = originalDetachedId }
                }
            }
        });

        var after = Assert.Single(rerun.Actions).ScheduleTask;
        Assert.Equal("After", after.Name);
        Assert.Equal($"\"{originalDetachedId}\"", after.Input);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldNotRescheduleDetachedWorkflow_OnRerunWithFixedInstanceId()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var factory = new StubWorkflowsFactory();

        factory.AddWorkflow("Parent", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.CallActivityAsync<string>("Before");
                await ctx.ScheduleNewDetachedWorkflowAsync("DetachedWorkflow", "fixed-detached-id");
                return await ctx.CallActivityAsync<string>("After");
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var rerun = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "rerun",
            PastEvents =
            {
                new HistoryEvent { ExecutionStarted = new() { Name = "Parent", Input = "" } },
                new HistoryEvent { EventId = 0, TaskScheduled = new() { Name = "Before" } },
                new HistoryEvent { TaskCompleted = new() { TaskScheduledId = 0, Result = "\"ok\"" } },
                new HistoryEvent
                {
                    EventId = 1,
                    DetachedWorkflowInstanceCreated = new() { InstanceId = "fixed-detached-id" }
                }
            }
        });

        Assert.Equal("After", Assert.Single(rerun.Actions).ScheduleTask.Name);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_ShouldOnlyCompleteAfterCreation_WhenCompletionArrivesFirst()
    {
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = new WorkflowOrchestrationContext(
            "wf", "parent", new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            serializer, NullLoggerFactory.Instance, new WorkflowVersionTracker([]));

        var completionHistory = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 0,
                    Result = "21"
                }
            }
        };

        context.ProcessEvents(completionHistory, false);
        var task = context.CallChildWorkflowAsync<int>("ChildWf");

        context.ProcessEvents([
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent { Name = "ChildWf" }
            }
        ], false);

        var value = await task;
        Assert.Equal(21, value);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_ShouldCompleteOnlyForMatchingTaskScheduledId_WhenReplaySchedulesAgain()
    {
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var context = new WorkflowOrchestrationContext(
            "wf", "parent", new DateTime(2025, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            serializer, NullLoggerFactory.Instance, new WorkflowVersionTracker([]));

        var task = context.CallChildWorkflowAsync<int>("ChildWf");

        var historyFirstCreation = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent { Name = "ChildWf" }
            }
        };

        context.ProcessEvents(historyFirstCreation, true);

        Assert.False(task.IsCompleted);

        var historyReplayScheduling = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCreated = new ChildWorkflowInstanceCreatedEvent { Name = "ChildWf" }
            }
        };

        context.ProcessEvents(historyReplayScheduling, false);

        var completionHistory = new[]
        {
            new HistoryEvent
            {
                ChildWorkflowInstanceCompleted = new ChildWorkflowInstanceCompletedEvent
                {
                    TaskScheduledId = 0,
                    Result = "7"
                }
            }
        };

        context.ProcessEvents(completionHistory, false);

        var value = await task;
        Assert.Equal(7, value);
        Assert.Empty(context.PendingActions);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnEmptyActions_WhenWorkflowNameMissingInHistory()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents = { new HistoryEvent { TimerFired = new TimerFiredEvent() } }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var action = Assert.Single(response.Actions);
        Assert.NotNull(action.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Failed, action.CompleteWorkflow.WorkflowStatus);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnEmptyActions_WhenWorkflowNotInRegistry()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(), // no registrations
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "123" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var action = Assert.Single(response.Actions);
        Assert.NotNull(action.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Failed, action.CompleteWorkflow.WorkflowStatus);
        Assert.Equal("WorkflowNotFound", action.CompleteWorkflow.FailureDetails.ErrorType);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnActivationFailure_WhenWorkflowActivationFails()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflowActivationError("wf", new InvalidOperationException("No service for type 'IMyService' has been registered."));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "123" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var activationAction = Assert.Single(response.Actions);
        Assert.NotNull(activationAction.CompleteWorkflow);
        Assert.Equal(OrchestrationStatus.Failed, activationAction.CompleteWorkflow.WorkflowStatus);
        Assert.NotEqual("WorkflowNotFound", activationAction.CompleteWorkflow.FailureDetails.ErrorType);
        Assert.Contains("failed to activate", activationAction.CompleteWorkflow.FailureDetails.ErrorMessage);
        Assert.Contains("IMyService", activationAction.CompleteWorkflow.FailureDetails.ErrorMessage);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldCompleteWorkflow_AndIncludeOutputAndCustomStatus()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: (ctx, input) =>
            {
                ctx.SetCustomStatus(new { Step = 7 });
                return Task.FromResult<object?>((int)input! + 1);
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "41" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Contains("\"step\":7", response.CustomStatus);

        var completion = response.Actions
            .FirstOrDefault(a => a.CompleteWorkflow != null)?.CompleteWorkflow;

        Assert.NotNull(completion);
        Assert.Equal(OrchestrationStatus.Completed, completion.WorkflowStatus);
        Assert.Equal("42", completion.Result);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldNotAddCompletedAction_WhenWorkflowContinuesAsNew()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(string),
            run: (ctx, _) =>
            {
                ctx.ContinueAsNew(new { Next = "x" }, preserveUnprocessedEvents: true);
                return Task.FromResult<object?>(null);
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "\"in\"" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);

        var completeActions = response.Actions.Where(a => a.CompleteWorkflow != null).ToList();
        Assert.Single(completeActions);
        Assert.Equal(OrchestrationStatus.ContinuedAsNew, completeActions[0].CompleteWorkflow!.WorkflowStatus);

        Assert.DoesNotContain(response.Actions,
            a => a.CompleteWorkflow?.WorkflowStatus == OrchestrationStatus.Completed);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnFailedCompletion_WhenWorkflowThrows()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: (_, _) => throw new InvalidOperationException("boom")));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "1" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);

        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.NotNull(complete.FailureDetails);
        Assert.Contains("boom", complete.FailureDetails.ErrorMessage);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldReturnNotFoundFailure_WhenActivityNotInRegistry()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "1"
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Equal(7, response.TaskId);
        Assert.NotNull(response.FailureDetails);
        Assert.Equal("ActivityNotFoundException", response.FailureDetails.ErrorType);
        Assert.Contains("Activity 'act' not found", response.FailureDetails.ErrorMessage);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldReturnActivationFailure_WhenActivityActivationFails()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivityActivationError("act", new InvalidOperationException("No service for type 'IEmailSender' has been registered."));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "1"
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Equal(7, response.TaskId);
        Assert.NotNull(response.FailureDetails);
        Assert.NotEqual("ActivityNotFoundException", response.FailureDetails.ErrorType);
        Assert.Contains("failed to activate", response.FailureDetails.ErrorMessage);
        Assert.Contains("IEmailSender", response.FailureDetails.ErrorMessage);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldExecuteActivity_AndSerializeResult()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(int),
            run: async (_, input) =>
            {
                await Task.Yield();
                return (int)input! * 2;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "21"
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Equal(7, response.TaskId);
        Assert.Null(response.FailureDetails);
        Assert.Equal("42", response.Result);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldReturnFailureDetails_WhenActivityThrows()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(int),
            run: (_, _) => throw new InvalidOperationException("boom")));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "1"
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Equal(7, response.TaskId);
        Assert.NotNull(response.FailureDetails);
        Assert.Contains("boom", response.FailureDetails.ErrorMessage);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldKeepTraceContext_WhenLoggingActivityFailure()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        const string expectedTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string parentSpanId = "00f067aa0ba902b7";
        const string traceParent = $"00-{expectedTraceId}-{parentSpanId}-01";

        var logProvider = new ActivityCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logProvider);
        });

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(int),
            run: (_, _) => throw new InvalidOperationException("boom")));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            loggerFactory,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "1",
            ParentTraceContext = new TraceContext { TraceParent = traceParent }
        };

        using var activity = StartAmbientActivity(traceParent);
        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.NotNull(response.FailureDetails);
        Assert.Contains("boom", response.FailureDetails.ErrorMessage);
        Assert.Equal(expectedTraceId, logProvider.ErrorLogTraceId);
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldKeepTraceContext_WhenLoggingActivityActivationFailure()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        const string expectedTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string parentSpanId = "00f067aa0ba902b7";
        const string traceParent = $"00-{expectedTraceId}-{parentSpanId}-01";

        var logProvider = new ActivityCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logProvider);
        });

        var factory = new StubWorkflowsFactory();
        factory.AddActivityActivationError("act", new InvalidOperationException("activate-boom"));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            loggerFactory,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 7,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = "1",
            ParentTraceContext = new TraceContext { TraceParent = traceParent }
        };

        using var activity = StartAmbientActivity(traceParent);
        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.NotNull(response.FailureDetails);
        Assert.Contains("activate-boom", response.FailureDetails.ErrorMessage);
        Assert.Equal(expectedTraceId, logProvider.GetTraceIdForMessage("Activity 'act' failed to activate"));
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
    }

    [Fact]
    public async Task HandleOrchestratorResponseAsync_ShouldKeepTraceContext_ForWorkflowAndCompletionLogs()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        const string expectedTraceId = "0af7651916cd43dd8448eb211c80319c";
        const string parentSpanId = "b7ad6b7169203331";
        const string traceParent = $"00-{expectedTraceId}-{parentSpanId}-01";

        var logProvider = new ActivityCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logProvider);
        });

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (context, _) =>
            {
                context.CreateReplaySafeLogger("test").LogInformation("workflow-user-log");
                return Task.FromResult<object?>("done");
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            loggerFactory,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            // Use NewEvents so the workflow executes in a live turn. ReplaySafeLogger suppresses
            // user logs during replay, so PastEvents would hide "workflow-user-log" by design.
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "wf",
                        Input = "",
                        ParentTraceContext = new TraceContext { TraceParent = traceParent }
                    }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Equal(expectedTraceId, logProvider.GetTraceIdForMessage("workflow-user-log"));
        Assert.Equal(expectedTraceId, logProvider.GetTraceIdForMessage("Workflow execution completed"));
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRetry_WhenGrpcProtocolHandlerStartFailsWithException()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();

        var attemptedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var grpcClientMock = CreateGrpcClientMock();
        grpcClientMock
            .Setup(x => x.GetWorkItems(It.IsAny<GetWorkItemsRequest>(), It.IsAny<CallOptions>()))
            .Callback(() => attemptedTcs.TrySetResult())
            .Throws(new InvalidOperationException("boom"));

        var worker = new WorkflowWorker(
            grpcClientMock.Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            services);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var executeTask = InvokeExecuteAsync(worker, cts.Token);

        // Wait until we observe at least one attempt, then stop the worker.
        await attemptedTcs.Task.WaitAsync(cts.Token);
        cts.Cancel();

        await executeTask;

        grpcClientMock.Verify(
            x => x.GetWorkItems(It.IsAny<GetWorkItemsRequest>(), It.IsAny<CallOptions>()),
            Times.AtLeastOnce());
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldUseFirstEventTimestamp_WhenPresent_AndSerializeEmptyResult_WhenOutputIsNull()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: (ctx, input) =>
            {
                // Exercise the timestamp-based CurrentUtcDateTime path via deterministic GUID generation
                // (no assertion on GUID value needed; just cover the code path safely).
                _ = ctx.NewGuid();

                // Return null output -> worker should serialize to empty string in completion action.
                return Task.FromResult<object?>(null);
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                        new DateTime(2025, 01, 01, 12, 0, 0, DateTimeKind.Utc)),
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "wf",
                        Input = "123"
                    }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.Null(response.CustomStatus);

        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);
        Assert.Equal(string.Empty, complete.Result);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldAdvanceCurrentUtcDateTime_WhenTimerFires()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var beginDateTime = new DateTime(2025, 01, 01, 12, 0, 0, DateTimeKind.Utc);

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: async (ctx, _) =>
            {
                Assert.Equal(beginDateTime, ctx.CurrentUtcDateTime);
                await ctx.CreateTimer(TimeSpan.FromSeconds(5));
                Assert.Equal(beginDateTime.AddSeconds(5), ctx.CurrentUtcDateTime);

                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime),
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "wf",
                        Input = "123"
                    }
                },
                new HistoryEvent
                {
                    EventId = 0,
                    TimerCreated = new TimerCreatedEvent
                    {
                        FireAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(5))
                    }
                },
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(5)),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent
                {
                    TimerFired = new TimerFiredEvent
                    {
                        TimerId = 0,
                        FireAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(5))
                    }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);
        Assert.Equal(string.Empty, complete.Result);
    }

    /// <summary>
    /// Regression test: CurrentUtcDateTime must equal the workflow's initial start time before the first
    /// await on every replay, not the current turn's timestamp.
    ///
    /// The bug: WorkflowWorker initialised _currentUtcDateTime with the *current turn's*
    /// WorkflowStarted timestamp (T3) instead of the *first* history event's timestamp (T1).
    /// The workflow code ran before ProcessEvents and read the wrong time.
    /// </summary>
    [Fact]
    public async Task HandleWorkflowResponseAsync_CurrentUtcDateTime_IsConsistentBeforeFirstAwait_OnReplay()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var t1 = new DateTime(2025, 01, 01, 12, 0, 0, DateTimeKind.Utc); // workflow started
        var t2 = t1.AddSeconds(5);                                         // activity completed
        var t3 = t2.AddSeconds(5);                                         // current turn start

        DateTime capturedBeforeAwait = default;
        DateTime capturedAfterActivityAwait = default;

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                capturedBeforeAwait = ctx.CurrentUtcDateTime; // must equal T1 on every replay
                await ctx.CallActivityAsync<string>("act");
                capturedAfterActivityAwait = ctx.CurrentUtcDateTime; // must equal T2
                return null;
            }));
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>("result")));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // Simulate a replay turn: PastEvents contain the first turn's history (activity scheduled
        // and completed), NewEvents hold the current turn's WorkflowStarted at the later time T3.
        // Before the fix, CurrentUtcDateTime before the first await would be T3, not T1.
        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(t1),
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf" }
                },
                new HistoryEvent
                {
                    EventId = 0,
                    TaskScheduled = new TaskScheduledEvent { Name = "act" }
                },
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(t2),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent
                {
                    TaskCompleted = new TaskCompletedEvent
                    {
                        TaskScheduledId = 0,
                        Result = "\"result\""
                    }
                }
            },
            NewEvents =
            {
                // Current turn starts at T3 — this is what the bug incorrectly used as
                // the initial CurrentUtcDateTime before any workflow code ran.
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(t3),
                    WorkflowStarted = new WorkflowStartedEvent()
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);

        // Before the fix this was T3 (the current turn's timestamp). It must be T1 so that
        // the value the workflow observes before its first await is consistent across replays.
        Assert.Equal(t1, capturedBeforeAwait);

        // After the activity completes the clock should have advanced to T2, as recorded
        // by the WorkflowStarted event that preceded the TaskCompleted event.
        Assert.Equal(t2, capturedAfterActivityAwait);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldCompleted_WhenEventReceived()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var beginDateTime = new DateTime(2025, 01, 01, 12, 0, 0, DateTimeKind.Utc);

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: async (ctx, _) =>
            {
                await ctx.WaitForExternalEventAsync<object>("MyEvent", TimeSpan.FromSeconds(5));
                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime),
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "123" }
                },
                new HistoryEvent
                {
                    EventId = 0,
                    TimerCreated =
                        new TimerCreatedEvent
                        {
                            FireAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                                beginDateTime.AddSeconds(5))
                        }
                },
                new HistoryEvent
                {
                    Timestamp =
                        Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(2)),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent { EventRaised = new EventRaisedEvent { Name = "myevent" } },
                new HistoryEvent
                {
                    Timestamp =
                        Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(5)),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent
                {
                    TimerFired = new TimerFiredEvent
                    {
                        TimerId = 0,
                        FireAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                            beginDateTime.AddSeconds(5))
                    }
                }
            }
        };


        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);
        Assert.Equal(string.Empty, complete.Result);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnFailureDetails_WhenTimerFires()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var beginDateTime = new DateTime(2025, 01, 01, 12, 0, 0, DateTimeKind.Utc);

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: async (ctx, _) =>
            {
                await ctx.WaitForExternalEventAsync<object>("MyEvent", TimeSpan.FromSeconds(5));
                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime),
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "123" }
                },
                new HistoryEvent
                {
                    EventId = 0,
                    TimerCreated =
                        new TimerCreatedEvent
                        {
                            FireAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                                beginDateTime.AddSeconds(5))
                        }
                },
                new HistoryEvent
                {
                    Timestamp =
                        Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(5)),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent
                {
                    TimerFired = new TimerFiredEvent
                    {
                        TimerId = 0,
                        FireAt =
                            Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                                beginDateTime.AddSeconds(5))
                    }
                },
                new HistoryEvent
                {
                    Timestamp =
                        Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(beginDateTime.AddSeconds(10)),
                    WorkflowStarted = new WorkflowStartedEvent()
                },
                new HistoryEvent { EventRaised = new EventRaisedEvent { Name = "myevent" } }
            }
        };


        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.NotNull(complete.FailureDetails);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldUseEmptyInstanceId_WhenWorkflowInstanceIsNull_AndReturnEmptyResult_WhenOutputIsNull()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(int),
            run: (_, _) => Task.FromResult<object?>(null))); // null output -> empty string result

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 9,
            WorkflowInstance = null,
            Input = "" // empty input -> no deserialization branch
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Equal(string.Empty, response.InstanceId);
        Assert.Equal(9, response.TaskId);
        Assert.Null(response.FailureDetails);
        Assert.Equal(string.Empty, response.Result);
    }

    // -------------------------------------------------------------------------
    // RequiresHistoryStreaming
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldUseHistoryResolvedByProtocol_WhenRequiresHistoryStreamingIsTrue()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: (_, input) => Task.FromResult<object?>((int)input! + 1)));

        var grpcClientMock = CreateGrpcClientMock();
        grpcClientMock
            .Setup(x => x.GetInstanceHistoryAsync(
                It.Is<GetInstanceHistoryRequest>(request => request.InstanceId == "stream-i"),
                It.IsAny<CallOptions>()))
            .Returns(CreateAsyncUnaryCall(new GetInstanceHistoryResponse
            {
                Events =
                {
                    new HistoryEvent
                    {
                        ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "10" }
                    }
                }
            }));

        var worker = new WorkflowWorker(
            grpcClientMock.Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var response = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "stream-i",
            RequiresHistoryStreaming = true,
            PastEvents = { new HistoryEvent { ExecutionStarted = new() { Name = "wf", Input = "10" } } }
        });

        Assert.Equal("stream-i", response.InstanceId);
        var complete = response.Actions.Single(a => a.CompleteWorkflow != null).CompleteWorkflow!;
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);
        Assert.Equal("11", complete.Result);

        grpcClientMock.Verify(
            x => x.GetInstanceHistoryAsync(
                It.Is<GetInstanceHistoryRequest>(request => request.InstanceId == "stream-i"),
                It.IsAny<CallOptions>()),
            Times.Never());
    }

    // -------------------------------------------------------------------------
    // Workflow-name extraction fallbacks
    // -------------------------------------------------------------------------

    // [Fact]
    // public async Task HandleWorkflowResponseAsync_ShouldExtractWorkflowName_FromHistoryState()
    // {
    //     // When no ExecutionStarted event is present, the worker falls back to
    //     // HistoryState.WorkflowState.Name to identify the workflow.
    //     var sp = new ServiceCollection().BuildServiceProvider();
    //     var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    //
    //     var factory = new StubWorkflowsFactory();
    //     factory.AddWorkflow("fallback-wf", new InlineWorkflow(
    //         inputType: typeof(object),
    //         run: (_, _) => Task.FromResult<object?>(null)));
    //
    //     var worker = new WorkflowWorker(
    //         CreateGrpcClientMock().Object,
    //         factory,
    //         NullLoggerFactory.Instance,
    //         serializer,
    //         sp);
    //
    //     var request = new WorkflowRequest
    //     {
    //         InstanceId = "i",
    //         PastEvents =
    //         {
    //             // Only a HistoryState event, no ExecutionStarted.
    //             new HistoryEvent
    //             {
    //                 HistoryState = new HistoryStateEvent
    //                 {
    //                     WorkflowState = new WorkflowState { Name = "fallback-wf" }
    //                 }
    //             }
    //         }
    //     };
    //
    //     var response = await InvokeHandleWorkflowResponseAsync(worker, request);
    //
    //     Assert.Equal("i", response.InstanceId);
    //     var complete = Assert.Single(response.Actions).CompleteWorkflow;
    //     Assert.NotNull(complete);
    //     Assert.Equal(OrchestrationStatus.Completed, complete.OrchestrationStatus);
    // }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldExtractWorkflowName_FromWorkflowStartedVersion()
    {
        // Third fallback: WorkflowStarted.Version.Name when both ExecutionStarted
        // and HistoryState are absent or have no name.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("version-wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(null)));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                        new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                    WorkflowStarted = new WorkflowStartedEvent
                    {
                        Version = new WorkflowVersion { Name = "version-wf" }
                    }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);
    }

    // -------------------------------------------------------------------------
    // IWorkflowRouterRegistry integration
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldResolveFromRouter_WhenHistoryHasNoWorkflowName()
    {
        // When the history carries no workflow name, the worker consults
        // IWorkflowRouterRegistry.TryResolveLatest and stamps the version in the response.
        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("routed-wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(null)));

        var routerRegistry = new Mock<IWorkflowRouterRegistry>();
        routerRegistry.Setup(r => r.TryResolveLatest(out It.Ref<string>.IsAny))
            .Returns((out string name) =>
            {
                name = "routed-wf";
                return true;
            });
        routerRegistry.Setup(r => r.Contains(It.IsAny<string>())).Returns(true);

        var sp = new ServiceCollection()
            .AddSingleton(routerRegistry.Object)
            .BuildServiceProvider();

        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // No ExecutionStarted / HistoryState / WorkflowStarted.Version — name must come from router.
        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent { TimerFired = new TimerFiredEvent() }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Completed, complete.WorkflowStatus);

        // resolvedFromRouter=true must stamp the version into the response.
        Assert.NotNull(response.Version);
        Assert.Equal("routed-wf", response.Version.Name);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnWorkflowNameMissingError_WhenRouterCannotResolveLatest()
    {
        // If IWorkflowRouterRegistry.TryResolveLatest returns false and no name is
        // in the history, the worker must fail the orchestration with WorkflowNameMissing.
        var routerRegistry = new Mock<IWorkflowRouterRegistry>();
        routerRegistry.Setup(r => r.TryResolveLatest(out It.Ref<string>.IsAny))
            .Returns((out string name) =>
            {
                name = null!;
                return false;
            });

        var sp = new ServiceCollection()
            .AddSingleton(routerRegistry.Object)
            .BuildServiceProvider();

        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents = { new HistoryEvent { TimerFired = new TimerFiredEvent() } }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.Equal("WorkflowNameMissing", complete.FailureDetails.ErrorType);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnWorkflowNotFoundError_WhenRouterDoesNotContainWorkflow()
    {
        // If IWorkflowRouterRegistry is present but Contains("wf") returns false,
        // the worker must fail the orchestration with WorkflowNotFound.
        var routerRegistry = new Mock<IWorkflowRouterRegistry>();
        routerRegistry.Setup(r => r.Contains("wf")).Returns(false);

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(null)));

        var sp = new ServiceCollection()
            .AddSingleton(routerRegistry.Object)
            .BuildServiceProvider();

        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.Equal("WorkflowNotFound", complete.FailureDetails.ErrorType);
        Assert.Contains("wf", complete.FailureDetails.ErrorMessage);
    }

    // -------------------------------------------------------------------------
    // Version stamping via IsPatched
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldIncludeVersionInResponse_WhenWorkflowUsesIsPatched()
    {
        // When the workflow calls ctx.IsPatched(), the version tracker sets
        // IncludeVersionInNextResponse=true and the worker stamps the version into
        // the WorkflowResponse.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        const string patchName = "my-feature-patch";

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (ctx, _) =>
            {
                ctx.IsPatched(patchName);
                return Task.FromResult<object?>(null);
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            NewEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.NotNull(response.Version);
        Assert.Equal("wf", response.Version.Name);
        Assert.Contains(patchName, response.Version.Patches);
    }

    // -------------------------------------------------------------------------
    // Yield path (workflow not yet complete)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldYield_WhenWorkflowAwaitsActivityNotYetComplete()
    {
        // First turn: workflow awaits an activity but no completion event is present.
        // The response must contain a ScheduleTask action and no CompleteWorkflow.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.CallActivityAsync<int>("step");
                return null;
            }));
        factory.AddActivity("step", new InlineActivity(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(42)));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // Only ExecutionStarted — activity has not been scheduled or completed yet.
        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        Assert.DoesNotContain(response.Actions, a => a.CompleteWorkflow != null);
        Assert.Contains(response.Actions, a => a.ScheduleTask != null);
    }

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldDeriveDistinctTaskExecutionIds_AcrossExecutionsOfSameInstanceId()
    {
        // Models a completed-then-recreated instance: same instance ID, two
        // executions. The request-level ExecutionId is unset (older sidecars never
        // populate it), so the per-execution guid seed must come from the
        // runtime-minted execution ID persisted in the ExecutionStartedEvent.
        // If both executions derive the same TaskExecutionId for task 0, the
        // runtime's activity de-duplication treats the second execution's activity
        // as a redelivery of the first (already completed) one and never runs it,
        // stranding the recreated workflow in Running.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: async (ctx, _) =>
            {
                await ctx.CallActivityAsync<int>("step");
                return null;
            }));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        static WorkflowRequest RequestForExecution(string executionId) => new()
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent
                    {
                        Name = "wf",
                        Input = "",
                        WorkflowInstance = new WorkflowInstance
                        {
                            InstanceId = "i",
                            ExecutionId = executionId
                        }
                    }
                }
            }
        };

        var firstRun = await InvokeHandleWorkflowResponseAsync(worker, RequestForExecution("exec-1"));
        var secondRun = await InvokeHandleWorkflowResponseAsync(worker, RequestForExecution("exec-2"));
        var firstRunReplay = await InvokeHandleWorkflowResponseAsync(worker, RequestForExecution("exec-1"));

        var firstTask = Assert.Single(firstRun.Actions, a => a.ScheduleTask != null).ScheduleTask!;
        var secondTask = Assert.Single(secondRun.Actions, a => a.ScheduleTask != null).ScheduleTask!;
        var replayTask = Assert.Single(firstRunReplay.Actions, a => a.ScheduleTask != null).ScheduleTask!;

        Assert.False(string.IsNullOrWhiteSpace(firstTask.TaskExecutionId));
        Assert.False(string.IsNullOrWhiteSpace(secondTask.TaskExecutionId));

        // Distinct executions must not collide; replays of one execution must be stable.
        Assert.NotEqual(firstTask.TaskExecutionId, secondTask.TaskExecutionId);
        Assert.Equal(firstTask.TaskExecutionId, replayTask.TaskExecutionId);
    }

    // -------------------------------------------------------------------------
    // Inner exception path (workflow returns a faulted Task)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnFailedCompletion_WhenWorkflowReturnsFaultedTask()
    {
        // Unlike a synchronous throw (which hits the outer catch), a workflow that
        // returns an already-faulted Task exercises the inner try/catch around
        // `await runTask`, where IsNonRetriable is explicitly set to true.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(int),
            run: (_, _) => Task.FromException<object?>(new InvalidOperationException("task-fault"))));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "1" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.NotNull(complete.FailureDetails);
        Assert.Contains("task-fault", complete.FailureDetails.ErrorMessage);
        // The inner catch always marks workflow failures as non-retriable.
        Assert.True(complete.FailureDetails.IsNonRetriable);
    }

    // -------------------------------------------------------------------------
    // Outer exception handler (unexpected exception escaping the main logic)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldReturnFailed_WhenUnexpectedExceptionEscapes()
    {
        // An exception thrown by the serializer during input deserialization is
        // outside the inner try/catch, so it is caught by the outer handler which
        // returns an WorkflowResponse with OrchestrationStatus.Failed.
        var sp = new ServiceCollection().BuildServiceProvider();

        var faultySerializer = new Mock<IWorkflowSerializer>();
        faultySerializer
            .Setup(s => s.Deserialize(It.IsAny<string>(), It.IsAny<Type>()))
            .Throws(new InvalidOperationException("serializer-exploded"));

        var factory = new StubWorkflowsFactory();
        factory.AddWorkflow("wf", new InlineWorkflow(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(null)));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            faultySerializer.Object,
            sp);

        var request = new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents =
            {
                // Non-empty input triggers Deserialize.
                new HistoryEvent
                {
                    ExecutionStarted = new ExecutionStartedEvent { Name = "wf", Input = "\"some-input\"" }
                }
            }
        };

        var response = await InvokeHandleWorkflowResponseAsync(worker, request);

        Assert.Equal("i", response.InstanceId);
        var complete = Assert.Single(response.Actions).CompleteWorkflow;
        Assert.NotNull(complete);
        Assert.Equal(OrchestrationStatus.Failed, complete.WorkflowStatus);
        Assert.NotNull(complete.FailureDetails);
        Assert.Contains("serializer-exploded", complete.FailureDetails.ErrorMessage);
    }

    // -------------------------------------------------------------------------
    // Activity: TaskExecutionId
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldUseTaskExecutionId_WhenProvided()
    {
        // When TaskExecutionId is non-empty the activity context execution key must
        // be the TaskExecutionId string.  We verify this indirectly by confirming
        // the activity still executes successfully and the correct task id is echoed.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("act", new InlineActivity(
            inputType: typeof(int),
            run: (_, _) => Task.FromResult<object?>(null)));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        const string execId = "exec-abc-123";

        var request = new ActivityRequest
        {
            Name = "act",
            TaskId = 77,
            TaskExecutionId = execId,
            WorkflowInstance = new WorkflowInstance { InstanceId = "wf-1" },
            Input = ""
        };

        var response = await InvokeHandleActivityResponseAsync(worker, request);

        Assert.Null(response.FailureDetails);
        Assert.Equal("wf-1", response.InstanceId);
        Assert.Equal(77, response.TaskId);
    }

    [Theory]
    [InlineData("exec-abc-123", 77, false)]
    [InlineData("exec-abc-123", 77, true)]
    [InlineData("", 0, false)]
    [InlineData("", 0, true)]
    public async Task ActivityContext_ShouldExposeScheduledEventIdBeforeCompletion(
        string executionId, int scheduledEventId, bool fail)
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var factory = new StubWorkflowsFactory();
        int? observedEventId = null;
        string? observedExecutionKey = null;
        factory.AddActivity("act", new InlineActivity(typeof(int), (context, _) =>
        {
            observedEventId = context.ScheduledEventId;
            observedExecutionKey = context.TaskExecutionKey;
            return fail
                ? Task.FromException<object?>(new InvalidOperationException("intentional"))
                : Task.FromResult<object?>(null);
        }));
        var worker = new WorkflowWorker(CreateGrpcClientMock().Object, factory,
            NullLoggerFactory.Instance, new JsonDaprSerializer(), sp);
        var response = await InvokeHandleActivityResponseAsync(worker, new ActivityRequest
        {
            Name = "act", TaskId = scheduledEventId, TaskExecutionId = executionId,
            WorkflowInstance = new WorkflowInstance { InstanceId = "wf-1" }, Input = ""
        });

        Assert.Equal(scheduledEventId, observedEventId);
        Assert.Equal(string.IsNullOrEmpty(executionId) ? scheduledEventId.ToString() : executionId, observedExecutionKey);
        Assert.Equal(scheduledEventId, response.TaskId);
        if (fail) Assert.NotNull(response.FailureDetails);
        else Assert.Null(response.FailureDetails);
    }

    // -------------------------------------------------------------------------
    // CompletionToken propagation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleWorkflowResponseAsync_ShouldEchoCompletionToken_InAllResponsePaths()
    {
        // CompletionToken must be round-tripped back in every response path.
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            new StubWorkflowsFactory(),
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // Suspended path
        var suspendedResponse = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents = { new HistoryEvent { ExecutionStarted = new ExecutionStartedEvent { Name = "wf" } } },
            NewEvents = { new HistoryEvent { ExecutionSuspended = new ExecutionSuspendedEvent() } }
        });
        Assert.Equal(CompletionTokenValue, suspendedResponse.CompletionToken);

        // Terminated path
        var terminatedResponse = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "i",
            NewEvents = { new HistoryEvent { ExecutionTerminated = new ExecutionTerminatedEvent() } }
        });
        Assert.Equal(CompletionTokenValue, terminatedResponse.CompletionToken);

        // WorkflowNotFound path
        var notFoundResponse = await InvokeHandleWorkflowResponseAsync(worker, new WorkflowRequest
        {
            InstanceId = "i",
            PastEvents = { new HistoryEvent { ExecutionStarted = new ExecutionStartedEvent { Name = "not-registered" } } }
        });
        Assert.Equal(CompletionTokenValue, notFoundResponse.CompletionToken);
    }

    [Fact]
    public async Task HandleActivityResponseAsync_ShouldEchoCompletionToken_InAllResponsePaths()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        var serializer = new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var factory = new StubWorkflowsFactory();
        factory.AddActivity("ok-act", new InlineActivity(
            inputType: typeof(object),
            run: (_, _) => Task.FromResult<object?>(null)));

        var worker = new WorkflowWorker(
            CreateGrpcClientMock().Object,
            factory,
            NullLoggerFactory.Instance,
            serializer,
            sp);

        // Success path
        var successResponse = await InvokeHandleActivityResponseAsync(worker, new ActivityRequest
        {
            Name = "ok-act",
            TaskId = 1,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = ""
        });
        Assert.Equal(CompletionTokenValue, successResponse.CompletionToken);

        // Not-found path
        var notFoundResponse = await InvokeHandleActivityResponseAsync(worker, new ActivityRequest
        {
            Name = "missing-act",
            TaskId = 2,
            WorkflowInstance = new WorkflowInstance { InstanceId = "i" },
            Input = ""
        });
        Assert.Equal(CompletionTokenValue, notFoundResponse.CompletionToken);
    }

    private const string CompletionTokenValue = "abc123";

    private static async Task InvokeExecuteAsync(WorkflowWorker worker, CancellationToken token)
    {
        var method = typeof(WorkflowWorker).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var task = (Task)method.Invoke(worker, [token])!;
        await task;
    }

    private static async Task<WorkflowResponse> InvokeHandleWorkflowResponseAsync(WorkflowWorker worker, WorkflowRequest request)
    {
        var method = typeof(WorkflowWorker).GetMethod("HandleWorkflowResponseAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var task = (Task<WorkflowResponse>)method.Invoke(worker, [request, CompletionTokenValue])!;
        return await task;
    }

    private static async Task<ActivityResponse> InvokeHandleActivityResponseAsync(WorkflowWorker worker, ActivityRequest request)
    {
        var method = typeof(WorkflowWorker).GetMethod("HandleActivityResponseAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var task = (Task<ActivityResponse>)method.Invoke(worker, [request, CompletionTokenValue])!;
        return await task;
    }

    private static AsyncUnaryCall<T> CreateAsyncUnaryCall<T>(T response) =>
        new(Task.FromResult(response), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

    private static Mock<TaskHubSidecarService.TaskHubSidecarServiceClient> CreateGrpcClientMock()
    {
        var callInvoker = new Mock<CallInvoker>(MockBehavior.Loose);
        return new Mock<TaskHubSidecarService.TaskHubSidecarServiceClient>(callInvoker.Object);
    }

    private static AsyncServerStreamingCall<WorkItem> CreateServerStreamingCall(IAsyncEnumerable<WorkItem> items)
    {
        var stream = new TestAsyncStreamReader(items);

        return new AsyncServerStreamingCall<WorkItem>(
            stream,
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => [],
            () => { });
    }

    // private static AsyncServerStreamingCall<HistoryChunk> CreateHistoryStreamingCall(IAsyncEnumerable<HistoryChunk> chunks)
    // {
    //     var stream = new TestAsyncStreamReader<HistoryChunk>(chunks);
    //
    //     return new AsyncServerStreamingCall<HistoryChunk>(
    //         stream,
    //         Task.FromResult(new Metadata()),
    //         () => Status.DefaultSuccess,
    //         () => [],
    //         () => { });
    // }

    private static async IAsyncEnumerable<T> SingleItemAsync<T>(T item)
    {
        await Task.CompletedTask;
        yield return item;
    }

    private sealed class TestAsyncStreamReader(IAsyncEnumerable<WorkItem> items) : IAsyncStreamReader<WorkItem>
    {
        private readonly IAsyncEnumerator<WorkItem> _enumerator = items.GetAsyncEnumerator();
        public WorkItem Current => _enumerator.Current;
        public Task<bool> MoveNext(CancellationToken cancellationToken) => _enumerator.MoveNextAsync().AsTask();
    }

    private sealed class TestAsyncStreamReader<T>(IAsyncEnumerable<T> items) : IAsyncStreamReader<T>
    {
        private readonly IAsyncEnumerator<T> _enumerator = items.GetAsyncEnumerator();
        public T Current => _enumerator.Current;
        public Task<bool> MoveNext(CancellationToken cancellationToken) => _enumerator.MoveNextAsync().AsTask();
    }

    private sealed class StubWorkflowsFactory : IWorkflowsFactory
    {
        private readonly Dictionary<string, IWorkflow> _workflows = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IWorkflowActivity> _activities = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Exception> _workflowActivationErrors = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Exception> _activityActivationErrors = new(StringComparer.OrdinalIgnoreCase);

        public void AddWorkflow(string name, IWorkflow wf) => _workflows[name] = wf;
        public void AddActivity(string name, IWorkflowActivity act) => _activities[name] = act;
        public void AddWorkflowActivationError(string name, Exception ex) => _workflowActivationErrors[name] = ex;
        public void AddActivityActivationError(string name, Exception ex) => _activityActivationErrors[name] = ex;

        public void RegisterWorkflow<TWorkflow>(string? name = null) where TWorkflow : class, IWorkflow => throw new NotSupportedException();
        public void RegisterWorkflow<TInput, TOutput>(string name, Func<WorkflowContext, TInput, Task<TOutput>> implementation) => throw new NotSupportedException();
        public void RegisterActivity<TActivity>(string? name = null) where TActivity : class, IWorkflowActivity => throw new NotSupportedException();
        public void RegisterActivity<TInput, TOutput>(string name, Func<WorkflowActivityContext, TInput, Task<TOutput>> implementation) => throw new NotSupportedException();

        public bool TryCreateWorkflow(TaskIdentifier identifier, IServiceProvider serviceProvider, out IWorkflow? workflow,
            out Exception? activationException)
        {
            if (_workflowActivationErrors.TryGetValue(identifier.Name, out var ex))
            {
                activationException = ex;
                workflow = null;
                return false;
            }
            activationException = null;
            return _workflows.TryGetValue(identifier.Name, out workflow);
        }

        public bool TryCreateActivity(TaskIdentifier identifier, IServiceProvider serviceProvider, out IWorkflowActivity? activity,
            out Exception? activationException)
        {
            if (_activityActivationErrors.TryGetValue(identifier.Name, out var ex))
            {
                activationException = ex;
                activity = null;
                return false;
            }
            activationException = null;
            return _activities.TryGetValue(identifier.Name, out activity);
        }
    }

    private sealed class InlineWorkflow(Type inputType, Func<WorkflowContext, object?, Task<object?>> run) : IWorkflow
    {
        public Type InputType { get; } = inputType;
        public Type OutputType => typeof(object);

        public Task<object?> RunAsync(WorkflowContext context, object? input) => run(context, input);
    }

    private sealed class InlineActivity(Type inputType, Func<WorkflowActivityContext, object?, Task<object?>> run) : IWorkflowActivity
    {
        public Type InputType { get; } = inputType;
        public Type OutputType => typeof(object);

        public Task<object?> RunAsync(WorkflowActivityContext context, object? input) => run(context, input);
    }

    private sealed class ActivityCapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<(string Message, string? TraceId)> _logs = [];

        public string? ErrorLogTraceId { get; private set; }

        public ILogger CreateLogger(string categoryName) => new ActivityCapturingLogger(this);

        public string? GetTraceIdForMessage(string messagePrefix)
            => _logs.LastOrDefault(log => log.Message.StartsWith(messagePrefix, StringComparison.Ordinal)).TraceId;

        public void Dispose()
        {
        }

        private sealed class ActivityCapturingLogger(ActivityCapturingLoggerProvider provider) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NoopDisposable.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                provider._logs.Add((formatter(state, exception), Activity.Current?.TraceId.ToHexString()));

                if (logLevel != LogLevel.Error || exception?.Message != "boom")
                {
                    return;
                }

                provider.ErrorLogTraceId = Activity.Current?.TraceId.ToHexString();
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private static Activity StartAmbientActivity(string traceParent)
    {
        var activity = new Activity("test");
        activity.SetParentId(traceParent);
        activity.Start();
        return activity;
    }

    private static async IAsyncEnumerable<WorkItem> EmptyWorkItems()
    {
        await Task.CompletedTask;
        yield break;
    }
}
