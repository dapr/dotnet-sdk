// ------------------------------------------------------------------------
// Copyright 2025 The Dapr Authors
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

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Workflow.Client;
using Dapr.Workflow.Payloads;
using Grpc.Core;

namespace Dapr.Workflow;

/// <summary>
/// A client for scheduling and managing Dapr Workflow instances.
/// </summary>
/// <remarks>
/// This client provides high-level operations for interacting with workflows running on the Dapr sidecar.
/// It communicates directly via gRPC, bypassing the generate-purpose Dapr HTTP API for improved performance.
/// </remarks>
public sealed class DaprWorkflowClient : IDaprWorkflowClient
{
    private readonly WorkflowClient _innerClient;
    
    /// <summary>
    /// Exposed only for testing.
    /// </summary>
    internal string? DaprApiToken { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DaprWorkflowClient"/> class.
    /// </summary>
    /// <param name="innerClient">The Durable Task client used to communicate with the Dapr sidecar.</param>
    /// <param name="daprApiToken">The API token used for validating requests to Dapr.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="innerClient"/> is <c>null</c>.</exception>
    internal DaprWorkflowClient(WorkflowClient innerClient,  string? daprApiToken = null)
    {
        _innerClient = innerClient ?? throw new ArgumentNullException(nameof(innerClient));
        DaprApiToken = daprApiToken;
    }
    
    /// <summary>
    /// Schedules a new workflow instance for execution.
    /// </summary>
    /// <param name="name">The name of the workflow to schedule.</param>
    /// <param name="instanceId">
    /// The unique ID for the workflow instance. If not specified, a GUID is auto-generated.
    /// </param>
    /// <param name="input">
    /// The optional serializable input, or a readable <see cref="System.IO.Stream"/> when automatic
    /// workflow-input references are enabled.
    /// </param>
    /// <remarks>
    /// <inheritdoc cref="IDaprWorkflowClient.ScheduleNewWorkflowAsync(string, string, object, DateTimeOffset?, CancellationToken)" path="/remarks/*"/>
    /// </remarks>
    /// <returns>The instance ID of the scheduled workflow.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="name"/> is null or empty.</exception>
    public Task<string> ScheduleNewWorkflowAsync(
        string name,
        string? instanceId = null,
        object? input = null) =>
        ScheduleNewWorkflowAsync(name, instanceId, input, null, CancellationToken.None);
    
    /// <summary>
    /// Schedules a new workflow instance for execution at a specified time.
    /// </summary>
    /// <param name="name">The name of the workflow to schedule.</param>
    /// <param name="instanceId">
    /// The unique ID for the workflow instance. If not specified, a GUID is auto-generated.
    /// </param>
    /// <param name="input">The optional serializable input, or a readable stream when automatic workflow-input references are enabled.</param>
    /// <param name="startTime">
    /// The time when the workflow should start. If in the past or <c>null</c>, the workflow starts immediately.
    /// </param>
    /// <remarks>
    /// <inheritdoc cref="IDaprWorkflowClient.ScheduleNewWorkflowAsync(string, string, object, DateTimeOffset?, CancellationToken)" path="/remarks/*"/>
    /// </remarks>
    /// <returns>The instance ID of the scheduled workflow.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="name"/> is null or empty.</exception>
    public Task<string> ScheduleNewWorkflowAsync(
        string name,
        string? instanceId,
        object? input,
        DateTime? startTime) =>
        ScheduleNewWorkflowAsync(name, instanceId, input, startTime.HasValue ? new DateTimeOffset(startTime.Value) : null, CancellationToken.None);
    
    /// <summary>
    /// Schedules a new workflow instance for execution at a specified time.
    /// </summary>
    /// <param name="name">The name of the workflow to schedule.</param>
    /// <param name="instanceId">The unique ID for the workflow instance. Auto-generated if not specified.</param>
    /// <param name="input">The optional serializable input, or a readable stream when automatic workflow-input references are enabled.</param>
    /// <param name="startTime">The time when the workflow should start. If in the past or <c>null</c>, starts immediately.</param>
    /// <param name="cancellation">Token to cancel uploading a stream input and scheduling the workflow.</param>
    /// <remarks>
    /// <inheritdoc cref="IDaprWorkflowClient.ScheduleNewWorkflowAsync(string, string, object, DateTimeOffset?, CancellationToken)" path="/remarks/*"/>
    /// </remarks>
    /// <returns>The instance ID of the scheduled workflow.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="name"/> is null or empty.</exception>
    public Task<string> ScheduleNewWorkflowAsync(
        string name,
        string? instanceId,
        object? input,
        DateTimeOffset? startTime,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var options = new StartWorkflowOptions
        {
            InstanceId = instanceId,
            StartAt = startTime
        };

        return _innerClient.ScheduleNewWorkflowAsync(name, input, options, cancellation);
    }
    
    /// <summary>
    /// Gets the current metadata and state of a workflow instance.
    /// </summary>
    /// <param name="instanceId">The unique ID of the workflow instance to retrieve.</param>
    /// <param name="getInputsAndOutputs">
    /// <c>true</c> to include serialized inputs, outputs, and custom status; <c>false</c> to omit them.
    /// Omitting can reduce network bandwidth and memory usage.
    /// </param>
    /// <param name="cancellation">Token to cancel the retrieval operation.</param>
    /// <returns>
    /// A <see cref="WorkflowState"/> describing the instance. If the instance does not exist, the returned
    /// state reports <see cref="WorkflowState.Exists"/> as <c>false</c> rather than throwing.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    /// <exception cref="RpcException">
    /// Thrown for gRPC failures other than <see cref="StatusCode.NotFound"/> (e.g. a transient runtime or
    /// transport error), so callers can distinguish a genuinely missing workflow from an error retrieving it.
    /// </exception>
    public async Task<WorkflowState> GetWorkflowStateAsync(
        string instanceId,
        bool getInputsAndOutputs = true,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        
        try
        {
            var metadata = await _innerClient.GetWorkflowMetadataAsync(instanceId, getInputsAndOutputs, cancellation);
            return new WorkflowState(metadata);    
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            // A missing instance surfaces as a NotFound RpcException; represent it as a non-existent state.
            // Any other RpcException propagates so the caller can handle the error.
            return new WorkflowState(null);
        }
    }
    
    /// <inheritdoc />
    public Task<PayloadReference> GetWorkflowOutputReferenceAsync(
        string instanceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return _innerClient.GetWorkflowOutputReferenceAsync(instanceId, cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadWorkflowOutputChunksAsync(
        string instanceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return _innerClient.ReadWorkflowOutputChunksAsync(instanceId, null, cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadWorkflowOutputChunksAsync(
        string instanceId, int chunkSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        return _innerClient.ReadWorkflowOutputChunksAsync(instanceId, chunkSize, cancellationToken);
    }

    /// <summary>
    /// Waits for a workflow instance to transition from the pending state to an active state.
    /// </summary>
    /// <remarks>
    /// Returns immediately if the workflow has already started or completed.
    /// </remarks>
    /// <param name="instanceId">The unique ID of the workflow instance to wait for.</param>
    /// <param name="getInputsAndOutputs">
    /// <c>true</c> to include serialized inputs, outputs, and custom status; <c>false</c> to omit them.
    /// </param>
    /// <param name="cancellation">Token to cancel the wait operation.</param>
    /// <returns>
    /// A <see cref="WorkflowMetadata"/> object describing the workflow state once it has started.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown if the workflow instance does not exist.</exception>
    public async Task<WorkflowState> WaitForWorkflowStartAsync(
        string instanceId,
        bool getInputsAndOutputs = true,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        var metadata = await _innerClient.WaitForWorkflowStartAsync(instanceId, getInputsAndOutputs, cancellation);
        return new WorkflowState(metadata);
    }
    
    /// <summary>
    /// Waits for a workflow instance to reach a terminal state (completed, failed, or terminated).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This operation may block indefinitely for eternal workflows. Ensure appropriate timeouts
    /// are enforced using the <paramref name="cancellation"/> parameter.
    /// </para>
    /// <para>
    /// Returns immediately if the workflow is already in a terminal state.
    /// </para>
    /// </remarks>
    /// <param name="instanceId">The unique ID of the workflow instance to wait for.</param>
    /// <param name="getInputsAndOutputs">
    /// <c>true</c> to include serialized inputs, outputs, and custom status; <c>false</c> to omit them.
    /// </param>
    /// <param name="cancellation">Token to cancel the wait operation.</param>
    /// <returns>
    /// A <see cref="WorkflowMetadata"/> object containing the final state of the completed workflow.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown if the workflow instance does not exist.</exception>
    public async Task<WorkflowState> WaitForWorkflowCompletionAsync(
        string instanceId,
        bool getInputsAndOutputs = true,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        var metadata = await _innerClient.WaitForWorkflowCompletionAsync(instanceId, getInputsAndOutputs, cancellation);
        return new WorkflowState(metadata);
    }
    
    /// <summary>
    /// Raises an external event for a workflow instance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The target workflow must be waiting for this event via <see cref="WorkflowContext.WaitForExternalEventAsync{T}(string, CancellationToken)"/>.
    /// If the workflow is not currently waiting, the event is buffered and delivered when the workflow begins waiting.
    /// </para>
    /// <para>
    /// Events for non-existent or completed workflows are silently discarded.
    /// </para>
    /// </remarks>
    /// <param name="instanceId">The unique ID of the target workflow instance.</param>
    /// <param name="eventName">The name of the event (case-sensitive).</param>
    /// <param name="eventPayload">The optional event data, must be serializable via System.Text.Json.</param>
    /// <param name="cancellation">Token to cancel the event submission operation.</param>
    /// <returns>A task that completes when the event has been enqueued.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> or <paramref name="eventName"/> is null or empty.</exception>
    public async Task RaiseEventAsync(
        string instanceId,
        string eventName,
        object? eventPayload = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(eventName);
        await _innerClient.RaiseEventAsync(instanceId, eventName, eventPayload, cancellation);
    }

    /// <summary>
    /// Terminates a running workflow instance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Termination updates the workflow status to <see cref="WorkflowRuntimeStatus.Terminated"/>.
    /// Child workflows are also terminated, but in-flight activities continue to completion.
    /// </para>
    /// </remarks>
    /// <param name="instanceId">The unique ID of the workflow instance to terminate.</param>
    /// <param name="output">Optional output to set as the workflow's result.</param>
    /// <param name="cancellation">Token to cancel the termination request.</param>
    /// <returns>A task that completes when the termination has been enqueued.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    public async Task TerminateWorkflowAsync(
        string instanceId,
        object? output = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        await _innerClient.TerminateWorkflowAsync(instanceId, output, cancellation);
    }

    /// <summary>
    /// Suspends a workflow instance, pausing its execution until resumed.
    /// </summary>
    /// <param name="instanceId">The unique ID of the workflow instance to suspend.</param>
    /// <param name="reason">Optional reason for the suspension.</param>
    /// <param name="cancellation">Token to cancel the suspension request.</param>
    /// <returns>A task that completes when the suspension has been committed.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    public async Task SuspendWorkflowAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        await _innerClient.SuspendWorkflowAsync(instanceId, reason, cancellation);
    }

    /// <summary>
    /// Resumes a previously suspended workflow instance.
    /// </summary>
    /// <param name="instanceId">The unique ID of the workflow instance to resume.</param>
    /// <param name="reason">Optional reason for the resumption.</param>
    /// <param name="cancellation">Token to cancel the resume request.</param>
    /// <returns>A task that completes when the resumption has been committed.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    public async Task ResumeWorkflowAsync(
        string instanceId,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        await _innerClient.ResumeWorkflowAsync(instanceId, reason, cancellation);
    }

    /// <summary>
    /// Permanently deletes a workflow instance from the state store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only workflows in terminal states (<see cref="WorkflowRuntimeStatus.Completed"/>,
    /// <see cref="WorkflowRuntimeStatus.Failed"/>, or <see cref="WorkflowRuntimeStatus.Terminated"/>) can be purged.
    /// </para>
    /// <para>
    /// Purging also removes all child workflows and their history records.
    /// </para>
    /// </remarks>
    /// <param name="instanceId">The unique ID of the workflow instance to purge.</param>
    /// <param name="cancellation">Token to cancel the purge operation.</param>
    /// <returns>
    /// A task that completes when the purge operation finishes.
    /// The result is <c>true</c> if successfully purged; <c>false</c> if the workflow doesn't exist or isn't in a terminal state.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    public async Task<bool> PurgeInstanceAsync(
        string instanceId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return await _innerClient.PurgeInstanceAsync(instanceId, cancellation);
    }

    /// <summary>
    /// Lists workflow instance IDs with optional pagination.
    /// </summary>
    /// <param name="continuationToken">
    /// The continuation token from a previous call, or <c>null</c> to retrieve the first page.
    /// </param>
    /// <param name="pageSize">
    /// The maximum number of instance IDs to return per page, or <c>null</c> for no limit.
    /// </param>
    /// <param name="cancellation">Token to cancel the list operation.</param>
    /// <returns>
    /// A page containing the instance IDs and an optional continuation token for the next page.
    /// </returns>
    public Task<WorkflowInstancePage> ListInstanceIdsAsync(
        string? continuationToken = null,
        int? pageSize = null,
        CancellationToken cancellation = default)
        => ListInstanceIdsAsync(continuationToken, pageSize, null, cancellation);

    /// <summary>
    /// Lists the workflow instance IDs that start with a prefix, with optional pagination.
    /// </summary>
    /// <param name="continuationToken">
    /// The continuation token from a previous call, or <c>null</c> to retrieve the first page.
    /// </param>
    /// <param name="pageSize">
    /// The maximum number of instance IDs to return per page, or <c>null</c> for no limit.
    /// </param>
    /// <param name="instanceIdPrefix">
    /// When set, only instance IDs starting with it are returned, such as the runs of a workflow schedule
    /// (<c>"&lt;name&gt;_&lt;owner&gt;_"</c>, see <see cref="WorkflowSchedule"/>). A page can then hold fewer IDs
    /// than <paramref name="pageSize"/>, or none, while it still has a continuation token, so follow the token to
    /// the end.
    /// </param>
    /// <param name="cancellation">Token to cancel the list operation.</param>
    /// <returns>
    /// A page containing the instance IDs and an optional continuation token for the next page.
    /// </returns>
    public async Task<WorkflowInstancePage> ListInstanceIdsAsync(
        string? continuationToken,
        int? pageSize,
        string? instanceIdPrefix,
        CancellationToken cancellation = default)
    {
        if (pageSize.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize.Value);
        }

        return await _innerClient.ListInstanceIdsAsync(continuationToken, pageSize, instanceIdPrefix, cancellation);
    }

    /// <summary>
    /// Gets the full execution history of a workflow instance.
    /// </summary>
    /// <param name="instanceId">The unique ID of the workflow instance to get history for.</param>
    /// <param name="cancellation">Token to cancel the retrieval operation.</param>
    /// <returns>A read-only list of history events for the workflow instance.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="instanceId"/> is null or empty.</exception>
    public async Task<IReadOnlyList<WorkflowHistoryEvent>> GetInstanceHistoryAsync(
        string instanceId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        return await _innerClient.GetInstanceHistoryAsync(instanceId, cancellation);
    }

    /// <summary>
    /// Reruns a workflow from a specific event ID, creating a new workflow instance that replays
    /// the source workflow's history up to the specified event.
    /// </summary>
    /// <param name="sourceInstanceId">The instance ID of the source workflow to rerun from.</param>
    /// <param name="eventId">The event ID in the source workflow's history to rerun from.</param>
    /// <param name="options">Optional configuration for the rerun operation.</param>
    /// <param name="cancellation">Token to cancel the rerun operation.</param>
    /// <returns>The instance ID of the newly created workflow instance.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="sourceInstanceId"/> is null or empty.</exception>
    public async Task<string> RerunWorkflowFromEventAsync(
        string sourceInstanceId,
        uint eventId,
        RerunWorkflowFromEventOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceInstanceId);
        return await _innerClient.RerunWorkflowFromEventAsync(sourceInstanceId, eventId, options, cancellation);
    }

    /// <inheritdoc />
    public Task CreateWorkflowScheduleAsync(
        string name,
        string workflowName,
        string schedule,
        WorkflowScheduleOptions? options = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(workflowName);
        ArgumentException.ThrowIfNullOrEmpty(schedule);
        if (options?.Repeats is { } repeats)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repeats, nameof(options));
        }

        return _innerClient.CreateWorkflowScheduleAsync(name, workflowName, schedule, options, cancellation);
    }

    /// <inheritdoc />
    public Task<WorkflowSchedule?> GetWorkflowScheduleAsync(string name, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _innerClient.GetWorkflowScheduleAsync(name, cancellation);
    }

    /// <inheritdoc />
    public Task<WorkflowSchedulePage> ListWorkflowSchedulesAsync(
        string? continuationToken = null,
        int? pageSize = null,
        CancellationToken cancellation = default)
    {
        if (pageSize.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize.Value);
        }

        return _innerClient.ListWorkflowSchedulesAsync(continuationToken, pageSize, cancellation);
    }

    /// <inheritdoc />
    public Task DeleteWorkflowScheduleAsync(string name, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _innerClient.DeleteWorkflowScheduleAsync(name, cancellation);
    }

    /// <inheritdoc />
    public Task<string> TriggerWorkflowScheduleAsync(string name, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _innerClient.TriggerWorkflowScheduleAsync(name, cancellation);
    }

    /// <summary>
    /// Disposes any unmanaged resources associated with this client.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _innerClient.DisposeAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_innerClient is IDisposable innerClientDisposable)
        {
            innerClientDisposable.Dispose();
        }
        else
        {
            _ = _innerClient.DisposeAsync().AsTask();
        }
    }
}
