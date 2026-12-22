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

using System.Text.Json;
using Dapr.Common.Serialization;
using Dapr.DurableTask.Protobuf;
using Dapr.Workflow.Versioning;
using Dapr.Workflow.Worker.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dapr.Workflow.Test.Worker.Internal;

/// <summary>
/// Tests that the priority level of <see cref="WorkflowTaskOptions"/> reaches the scheduled activity, child
/// workflow and detached workflow actions, and that an unknown level is rejected before the call changes the
/// context's state.
/// </summary>
public class WorkflowPriorityTests
{
    private const WorkflowPriorityLevel UnknownLevel = (WorkflowPriorityLevel)42;

    private static WorkflowOrchestrationContext CreateContext() =>
        new(
            name: "TestWorkflow",
            instanceId: "parent",
            currentUtcDateTime: new DateTime(2026, 01, 01, 0, 0, 0, DateTimeKind.Utc),
            workflowSerializer: new JsonDaprSerializer(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            loggerFactory: NullLoggerFactory.Instance,
            versionTracker: new WorkflowVersionTracker([]),
            appId: "my-app");

    [Fact]
    public void WorkflowTaskOptions_DefaultsToUnspecified()
    {
        Assert.Equal(WorkflowPriorityLevel.Unspecified, new WorkflowTaskOptions().Priority);
        Assert.Equal(WorkflowPriorityLevel.Unspecified, new ChildWorkflowTaskOptions().Priority);
    }

    [Fact]
    public void ChildWorkflowTaskOptions_WithHistoryPropagation_KeepsPriority()
    {
        var options = new ChildWorkflowTaskOptions(InstanceId: "child") { Priority = WorkflowPriorityLevel.Low };

        var updated = options.WithHistoryPropagation(HistoryPropagationScope.Lineage);

        Assert.Equal(WorkflowPriorityLevel.Low, updated.Priority);
        Assert.Equal("child", updated.InstanceId);
    }

    [Fact]
    public void CallActivityAsync_DefaultPriority_LeavesActionPriorityUnset()
    {
        var context = CreateContext();
        _ = context.CallActivityAsync<string>("Echo");

        var action = Assert.Single(context.PendingActions).ScheduleTask;

        Assert.Null(action.Priority);
    }

    [Theory]
    [InlineData(WorkflowPriorityLevel.Background, PriorityLevel.Background)]
    [InlineData(WorkflowPriorityLevel.Critical, PriorityLevel.Critical)]
    public void CallActivityAsync_WithPriority_SetsLevelOnAction(WorkflowPriorityLevel level, PriorityLevel expected)
    {
        var context = CreateContext();
        _ = context.CallActivityAsync<string>("Echo", options: new WorkflowTaskOptions { Priority = level });

        var action = Assert.Single(context.PendingActions).ScheduleTask;

        Assert.NotNull(action.Priority);
        Assert.True(action.Priority.HasPriorityLevel);
        Assert.Equal(expected, action.Priority.PriorityLevel);
    }

    [Fact]
    public void CallActivityAsync_WithRetryPolicyAndPriority_SetsLevelOnAttempt()
    {
        var context = CreateContext();
        _ = context.CallActivityAsync<string>("Echo", options: new WorkflowTaskOptions(
            RetryPolicy: new WorkflowRetryPolicy(maxNumberOfAttempts: 3, firstRetryInterval: TimeSpan.FromSeconds(1)))
        {
            Priority = WorkflowPriorityLevel.High,
        });

        var action = Assert.Single(context.PendingActions).ScheduleTask;

        Assert.Equal(PriorityLevel.High, action.Priority.PriorityLevel);
    }

    [Fact]
    public async Task CallActivityAsync_UnknownPriority_ThrowsBeforeTakingASequenceNumber()
    {
        var context = CreateContext();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            context.CallActivityAsync<string>("Echo", options: new WorkflowTaskOptions { Priority = UnknownLevel }));

        Assert.Equal("options", ex.ParamName);
        Assert.Empty(context.PendingActions);

        _ = context.CallActivityAsync<string>("Echo");
        Assert.Equal(0, Assert.Single(context.PendingActions).Id);
    }

    [Fact]
    public void CallChildWorkflowAsync_DefaultPriority_LeavesActionPriorityUnset()
    {
        var context = CreateContext();
        _ = context.CallChildWorkflowAsync<string>("ChildWf");

        var action = Assert.Single(context.PendingActions).CreateChildWorkflow;

        Assert.Null(action.Priority);
    }

    [Fact]
    public void CallChildWorkflowAsync_WithPriority_SetsLevelOnAction()
    {
        var context = CreateContext();
        _ = context.CallChildWorkflowAsync<string>("ChildWf",
            options: new ChildWorkflowTaskOptions { Priority = WorkflowPriorityLevel.Low });

        var action = Assert.Single(context.PendingActions).CreateChildWorkflow;

        Assert.Equal(PriorityLevel.Low, action.Priority.PriorityLevel);
    }

    [Fact]
    public void CallChildWorkflowAsync_WithRetryPolicyAndPriority_SetsLevelOnAttempt()
    {
        var context = CreateContext();
        _ = context.CallChildWorkflowAsync<string>("ChildWf", options: new ChildWorkflowTaskOptions(
            RetryPolicy: new WorkflowRetryPolicy(maxNumberOfAttempts: 3, firstRetryInterval: TimeSpan.FromSeconds(1)))
        {
            Priority = WorkflowPriorityLevel.Normal,
        });

        var action = Assert.Single(context.PendingActions).CreateChildWorkflow;

        Assert.Equal(PriorityLevel.Normal, action.Priority.PriorityLevel);
    }

    [Fact]
    public async Task CallChildWorkflowAsync_UnknownPriority_ThrowsBeforeTakingAGuidOrASequenceNumber()
    {
        var context = CreateContext();
        var reference = CreateContext();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            context.CallChildWorkflowAsync<string>("ChildWf",
                options: new ChildWorkflowTaskOptions { Priority = UnknownLevel }));

        Assert.Equal("options", ex.ParamName);
        Assert.Empty(context.PendingActions);

        _ = context.CallChildWorkflowAsync<string>("ChildWf");
        _ = reference.CallChildWorkflowAsync<string>("ChildWf");
        var action = Assert.Single(context.PendingActions);
        Assert.Equal(0, action.Id);
        Assert.Equal(Assert.Single(reference.PendingActions).CreateChildWorkflow.InstanceId,
            action.CreateChildWorkflow.InstanceId);
    }

    [Fact]
    public async Task ScheduleNewDetachedWorkflowAsync_DefaultPriority_LeavesActionPriorityUnset()
    {
        var context = CreateContext();
        await context.ScheduleNewDetachedWorkflowAsync("DetachedWf", "detached-1");

        var action = Assert.Single(context.PendingActions).CreateDetachedWorkflow;

        Assert.Null(action.Priority);
    }

    [Fact]
    public async Task ScheduleNewDetachedWorkflowAsync_WithPriority_SetsLevelOnAction()
    {
        var context = CreateContext();
        await context.ScheduleNewDetachedWorkflowAsync("DetachedWf", "detached-1", input: null, startTime: null,
            new WorkflowTaskOptions { Priority = WorkflowPriorityLevel.Critical });

        var action = Assert.Single(context.PendingActions).CreateDetachedWorkflow;

        Assert.Equal(PriorityLevel.Critical, action.Priority.PriorityLevel);
    }

    [Fact]
    public async Task ScheduleNewDetachedWorkflowAsync_UnknownPriority_ThrowsBeforeTakingAGuidOrASequenceNumber()
    {
        var context = CreateContext();
        var reference = CreateContext();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            context.ScheduleNewDetachedWorkflowAsync("DetachedWf", instanceId: null, input: null, startTime: null,
                new WorkflowTaskOptions { Priority = UnknownLevel }));

        Assert.Equal("options", ex.ParamName);
        Assert.Empty(context.PendingActions);

        var instanceId = await context.ScheduleNewDetachedWorkflowAsync("DetachedWf");
        var expectedInstanceId = await reference.ScheduleNewDetachedWorkflowAsync("DetachedWf");
        Assert.Equal(0, Assert.Single(context.PendingActions).Id);
        Assert.Equal(expectedInstanceId, instanceId);
    }
}
