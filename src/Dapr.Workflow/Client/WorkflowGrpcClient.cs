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

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Common;
using Dapr.Common.Serialization;
using Dapr.Workflow.Payloads;
using Grpc.Core;
using grpc = Dapr.DurableTask.Protobuf;
using Microsoft.Extensions.Logging;

namespace Dapr.Workflow.Client;

/// <summary>
/// The gRPC-based implementation of the Workflow client.
/// </summary>
internal sealed class WorkflowGrpcClient(
    grpc.TaskHubSidecarService.TaskHubSidecarServiceClient grpcClient,
    ILogger<WorkflowGrpcClient> logger,
    IDaprSerializer serializer,
    string? daprApiToken = null,
    IWorkflowPayloadConverter? payloadConverter = null,
    IWorkflowPayloadResolver? payloadResolver = null) : WorkflowClient
{
    private readonly WorkflowPayloadHandler? _payloads = payloadConverter is null
        ? null
        : new WorkflowPayloadHandler(serializer, payloadConverter);

    /// <inheritdoc />
    public override async Task<string> ScheduleNewWorkflowAsync(string workflowName, object? input = null, StartWorkflowOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var instanceId = options?.InstanceId ?? Guid.NewGuid().ToString();
        
        var request = new grpc.CreateInstanceRequest
        {
            InstanceId = instanceId,
            Name = workflowName,
            Input = await SerializeNewWorkflowInputAsync(input, instanceId, workflowName, cancellationToken),
            ParentTraceContext = CreateParentTraceContext()
        };
        
        // Add the scheduled start time if specified
        if (options?.StartAt is { } startAt)
        {
            request.ScheduledStartTimestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(startAt);
        }

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        var response = await grpcClient.StartInstanceAsync(request, grpcCallOptions);
        logger.LogScheduleWorkflowSuccess(workflowName, instanceId);
        return response.InstanceId;
    }

    /// <inheritdoc />
    public override async Task<WorkflowMetadata?> GetWorkflowMetadataAsync(string instanceId, bool getInputsAndOutputs = true,
        CancellationToken cancellationToken = default)
    {
        var request = new grpc.GetInstanceRequest
        {
            InstanceId = instanceId,
            GetInputsAndOutputs = getInputsAndOutputs
        };

        grpc.GetInstanceResponse response;
        try
        {
            var grpcCallOptions = CreateCallOptions(cancellationToken);
            response = await grpcClient.GetInstanceAsync(request, grpcCallOptions);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            // A missing instance is represented as null metadata. Every other gRPC failure (e.g. a transient
            // Unavailable/Unknown from the runtime) is allowed to propagate so callers can distinguish a
            // genuine "not found" from a transport/runtime error rather than seeing an identical null result.
            return null;
        }

        if (response is null)
        {
            logger.LogGetWorkflowMetadataInstanceNotFound(instanceId);
            return null;
        }

        return response.Exists
            ? await ReadMetadataAsync(response.WorkflowState, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadWorkflowOutputChunksAsync(
        string instanceId, int? chunkSize, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        if (chunkSize is { } size)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        cancellationToken.ThrowIfCancellationRequested();
        if (payloadResolver is null)
        {
            throw new InvalidOperationException(
                "Streaming workflow outputs requires payload support. Register WithBinaryStorePayloads on the client.");
        }

        var reference = await GetWorkflowOutputReferenceAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var chunks = chunkSize is { } requestedSize
            ? payloadResolver.ReadChunksAsync(reference, requestedSize, cancellationToken)
            : payloadResolver.ReadChunksAsync(reference, cancellationToken);
        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return chunk;
        }
    }

    /// <inheritdoc />
    public override async Task<PayloadReference> GetWorkflowOutputReferenceAsync(
        string instanceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        cancellationToken.ThrowIfCancellationRequested();
        grpc.GetInstanceResponse response;
        try
        {
            response = await grpcClient.GetInstanceAsync(new grpc.GetInstanceRequest
            {
                InstanceId = instanceId,
                GetInputsAndOutputs = true
            }, CreateCallOptions(cancellationToken));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            throw new InvalidOperationException($"Workflow instance '{instanceId}' does not exist.", ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (response is null || !response.Exists)
            throw new InvalidOperationException($"Workflow instance '{instanceId}' does not exist.");
        var state = response.WorkflowState
                    ?? throw new InvalidOperationException($"Workflow instance '{instanceId}' returned no state.");
        if (state.WorkflowStatus != grpc.OrchestrationStatus.Completed)
        {
            throw new InvalidOperationException(
                $"Workflow instance '{instanceId}' is not successfully completed (status: {state.WorkflowStatus}). " +
                "Wait for completion with getInputsAndOutputs: false before reading output.");
        }

        // Inspect only the output envelope; normal metadata preparation would hydrate all payloads.
        return PayloadReferenceParser.Parse(state.Output)
                        ?? throw new InvalidOperationException(
                            $"Workflow instance '{instanceId}' has no referenced output; its output is inline or absent. " +
                            "Use GetWorkflowStateAsync and ReadOutputAs<T> for inline values, or configure the producer " +
                            "to persist a PayloadReference as the workflow output.");
    }

    /// <inheritdoc />
    public override async Task<WorkflowMetadata> WaitForWorkflowStartAsync(string instanceId, bool getInputsAndOutputs = true,
        CancellationToken cancellationToken = default)
    {
        var response = await WaitForInstanceAsync(
            grpcClient.WaitForInstanceStartAsync,
            instanceId,
            getInputsAndOutputs,
            cancellationToken);

        if (!response.Exists)
        {
            var ex = new InvalidOperationException($"Workflow instance '{instanceId}' does not exist");
            logger.LogWaitForStartException(ex, instanceId);
            throw ex;
        }

        var metadata = await ReadMetadataAsync(response.WorkflowState, cancellationToken).ConfigureAwait(false);
        logger.LogWaitForStartCompleted(instanceId, metadata.RuntimeStatus);
        return metadata;
    }

    /// <inheritdoc />
    public override async Task<WorkflowMetadata> WaitForWorkflowCompletionAsync(string instanceId, bool getInputsAndOutputs = true, CancellationToken cancellationToken = default)
    {
        var response = await WaitForInstanceAsync(
            grpcClient.WaitForInstanceCompletionAsync,
            instanceId,
            getInputsAndOutputs,
            cancellationToken);

        if (!response.Exists)
        {
            var ex = new InvalidOperationException($"Workflow instance '{instanceId}' does not exist");
            logger.LogWaitForCompletionException(ex, instanceId);
            throw ex;
        }

        var metadata = await ReadMetadataAsync(response.WorkflowState, cancellationToken).ConfigureAwait(false);
        logger.LogWaitForCompletionCompleted(instanceId, metadata.RuntimeStatus);
        return metadata;
    }

    /// <inheritdoc />
    public override async Task RaiseEventAsync(string instanceId, string eventName, object? eventPayload = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(eventName);

        var request = new grpc.RaiseEventRequest
        {
            InstanceId = instanceId, Name = eventName,
            Input = await SerializeToWireAsync(eventPayload, new(PayloadKind.ExternalEvent, instanceId, eventName), cancellationToken)
        };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        await grpcClient.RaiseEventAsync(request, grpcCallOptions);
        logger.LogRaisedEvent(eventName, instanceId);
    }

    /// <inheritdoc />
    public override async Task TerminateWorkflowAsync(string instanceId, object? output = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        var request = new grpc.TerminateRequest
        {
            InstanceId = instanceId,
            Output = await SerializeToWireAsync(output, new(PayloadKind.WorkflowOutput, instanceId, null), cancellationToken),
            Recursive = true // Terminate child workflows too
        };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        await grpcClient.TerminateInstanceAsync(request, grpcCallOptions);
        logger.LogTerminateWorkflow(instanceId);
    }

    /// <inheritdoc />
    public override async Task SuspendWorkflowAsync(string instanceId, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        var request = new grpc.SuspendRequest { InstanceId = instanceId, Reason = reason ?? string.Empty };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        await grpcClient.SuspendInstanceAsync(request, grpcCallOptions);
        logger.LogSuspendWorkflow(instanceId);
    }

    /// <inheritdoc />
    public override async Task ResumeWorkflowAsync(string instanceId, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        var request = new grpc.ResumeRequest
        {
            InstanceId = instanceId,
            Reason = reason ?? string.Empty
        };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        await grpcClient.ResumeInstanceAsync(request, grpcCallOptions);
        logger.LogResumedWorkflow(instanceId);
    }

    /// <inheritdoc />
    public override async Task<bool> PurgeInstanceAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        
        var request = new grpc.PurgeInstancesRequest
        {
            InstanceId = instanceId,
            Recursive = true // Purge child workflows too
        };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        var response = await grpcClient.PurgeInstancesAsync(request, grpcCallOptions);
        var purged = response.DeletedInstanceCount > 0;

        if (purged)
        {
            logger.LogPurgedWorkflowSuccessfully(instanceId);
        }
        else
        {
            logger.LogPurgedWorkflowUnsuccessfully(instanceId);
        }

        return purged;
    }

    /// <inheritdoc />
    public override Task<WorkflowInstancePage> ListInstanceIdsAsync(
        string? continuationToken = null,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
        => ListInstanceIdsAsync(continuationToken, pageSize, null, cancellationToken);

    /// <inheritdoc />
    public override async Task<WorkflowInstancePage> ListInstanceIdsAsync(
        string? continuationToken,
        int? pageSize,
        string? instanceIdPrefix,
        CancellationToken cancellationToken = default)
    {
        var request = new grpc.ListInstanceIDsRequest();

        if (instanceIdPrefix is not null)
        {
            request.InstanceIdPrefix = instanceIdPrefix;
        }

        if (continuationToken is not null)
        {
            request.ContinuationToken = continuationToken;
        }

        if (pageSize.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pageSize.Value, 0, nameof(pageSize));
            request.PageSize = (uint)pageSize.Value;
        }

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        var response = await grpcClient.ListInstanceIDsAsync(request, grpcCallOptions);

        IEnumerable<string> instanceIds = response.InstanceIds;
        if (instanceIdPrefix is { Length: > 0 } prefix)
        {
            // A sidecar older than 1.20 ignores instanceIdPrefix and returns every ID.
            instanceIds = instanceIds.Where(id => id.StartsWith(prefix, StringComparison.Ordinal));
        }

        var page = instanceIds.ToList().AsReadOnly();
        logger.LogListInstanceIds(page.Count);

        return new WorkflowInstancePage(
            page,
            response.HasContinuationToken ? response.ContinuationToken : null);
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<WorkflowHistoryEvent>> GetInstanceHistoryAsync(
        string instanceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        var request = new grpc.GetInstanceHistoryRequest
        {
            InstanceId = instanceId
        };

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        var response = await grpcClient.GetInstanceHistoryAsync(request, grpcCallOptions);

        var events = response.Events
            .Select(ProtoConverters.ToWorkflowHistoryEvent)
            .ToList()
            .AsReadOnly();

        logger.LogGetInstanceHistory(instanceId, events.Count);

        return events;
    }

    /// <inheritdoc />
    public override async Task<string> RerunWorkflowFromEventAsync(
        string sourceInstanceId,
        uint eventId,
        RerunWorkflowFromEventOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceInstanceId);

        if (options is { Input: not null, OverwriteInput: false })
        {
            throw new ArgumentException(
                $@"{nameof(RerunWorkflowFromEventOptions.OverwriteInput)} must be true when {nameof(RerunWorkflowFromEventOptions.Input)} is set.",
                nameof(options));
        }

        var request = new grpc.RerunWorkflowFromEventRequest
        {
            SourceInstanceID = sourceInstanceId,
            EventID = eventId,
            OverwriteInput = options?.OverwriteInput ?? false
        };

        if (options?.NewInstanceId is not null)
        {
            request.NewInstanceID = options.NewInstanceId;
        }

        if (options is { OverwriteInput: true })
        {
            if (_payloads is not null && string.IsNullOrEmpty(request.NewInstanceID))
            {
                request.NewInstanceID = Guid.NewGuid().ToString();
            }

            request.Input = await SerializeToWireAsync(options.Input,
                new(PayloadKind.WorkflowInput, request.NewInstanceID, null), cancellationToken);
        }

        var grpcCallOptions = CreateCallOptions(cancellationToken);
        var response = await grpcClient.RerunWorkflowFromEventAsync(request, grpcCallOptions);

        logger.LogRerunWorkflowFromEvent(sourceInstanceId, eventId, response.NewInstanceID);

        return response.NewInstanceID;
    }

    /// <inheritdoc />
    public override async Task CreateWorkflowScheduleAsync(
        string name,
        string workflowName,
        string schedule,
        WorkflowScheduleOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new grpc.CreateWorkflowScheduleRequest
        {
            Schedule = new grpc.WorkflowSchedule { Name = name, WorkflowName = workflowName, Schedule = schedule },
            Overwrite = options?.Overwrite ?? false
        };

        if (options?.Input is not null)
        {
            // Every run reuses this input, so it cannot be a stored reference owned by a single instance.
            request.Schedule.Input = await SerializeToWireAsync(options.Input,
                new(PayloadKind.WorkflowInput, name, workflowName, RequireInline: true), cancellationToken);
        }

        if (options?.DueTime is { } dueTime)
        {
            request.Schedule.DueTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(dueTime);
        }

        if (options?.ExpirationTime is { } expirationTime)
        {
            request.Schedule.ExpirationTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(expirationTime);
        }

        if (options?.Repeats is { } repeats)
        {
            request.Schedule.Repeats = (uint)repeats;
        }

        if (options?.TargetAppId is not null)
        {
            request.Schedule.TargetAppID = options.TargetAppId;
        }

        if (options?.TargetAppNamespace is not null)
        {
            request.Schedule.TargetAppNamespace = options.TargetAppNamespace;
        }

        if (options is { SkipMissed: true })
        {
            request.Schedule.SkipMissed = true;
        }

        await grpcClient.CreateWorkflowScheduleAsync(request, CreateCallOptions(cancellationToken));
        logger.LogCreateWorkflowSchedule(name, workflowName);
    }

    /// <inheritdoc />
    public override async Task<WorkflowSchedule?> GetWorkflowScheduleAsync(string name,
        CancellationToken cancellationToken = default)
    {
        grpc.GetWorkflowScheduleResponse response;
        try
        {
            response = await grpcClient.GetWorkflowScheduleAsync(new grpc.GetWorkflowScheduleRequest { Name = name },
                CreateCallOptions(cancellationToken));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return null;
        }

        return await ReadScheduleAsync(response.Schedule, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<WorkflowSchedulePage> ListWorkflowSchedulesAsync(
        string? continuationToken = null,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var request = new grpc.ListWorkflowSchedulesRequest();

        if (continuationToken is not null)
        {
            request.ContinuationToken = continuationToken;
        }

        if (pageSize.HasValue)
        {
            request.PageSize = (uint)pageSize.Value;
        }

        var response = await grpcClient.ListWorkflowSchedulesAsync(request, CreateCallOptions(cancellationToken));

        var schedules = new List<WorkflowSchedule>(response.Schedules.Count);
        foreach (var schedule in response.Schedules)
        {
            schedules.Add(await ReadScheduleAsync(schedule, cancellationToken).ConfigureAwait(false));
        }

        return new WorkflowSchedulePage(schedules.AsReadOnly(),
            response.HasContinuationToken ? response.ContinuationToken : null);
    }

    /// <inheritdoc />
    public override async Task DeleteWorkflowScheduleAsync(string name, CancellationToken cancellationToken = default)
    {
        await grpcClient.DeleteWorkflowScheduleAsync(new grpc.DeleteWorkflowScheduleRequest { Name = name },
            CreateCallOptions(cancellationToken));
        logger.LogDeleteWorkflowSchedule(name);
    }

    /// <inheritdoc />
    public override async Task<string> TriggerWorkflowScheduleAsync(string name,
        CancellationToken cancellationToken = default)
    {
        var response = await grpcClient.TriggerWorkflowScheduleAsync(
            new grpc.TriggerWorkflowScheduleRequest { Name = name }, CreateCallOptions(cancellationToken));
        logger.LogTriggerWorkflowSchedule(name, response.InstanceId);
        return response.InstanceId;
    }

    /// <inheritdoc />
    public override ValueTask DisposeAsync()
    {
        // The gRPC client is managed by IHttpClientFactory, no disposal needed
        return ValueTask.CompletedTask;
    }

    private ValueTask<string> SerializeNewWorkflowInputAsync(object? input, string instanceId, string workflowName,
        CancellationToken cancellationToken)
    {
        var site = new PayloadSite(PayloadKind.WorkflowInput, instanceId, workflowName);
        if (input is not Stream content)
            return SerializeToWireAsync(input, site, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (payloadConverter is not BinaryStorePayloadConverter binary)
        {
            throw new InvalidOperationException(
                "Stream workflow inputs require WithBinaryStorePayloads with WritePreference = PreferReference " +
                "and WorkflowInput enabled in OffloadSites.");
        }

        return new(binary.EncodeStreamAsync(content, site, cancellationToken));
    }

    private ValueTask<string> SerializeToWireAsync(object? value, PayloadSite site, CancellationToken cancellationToken)
        => _payloads is null
            ? new(value is null ? string.Empty : serializer.Serialize(value))
            : _payloads.EncodeAsync(_payloads.Snapshot(value), site, cancellationToken);

    private async Task<WorkflowMetadata> ReadMetadataAsync(grpc.WorkflowState state, CancellationToken cancellationToken)
    {
        var metadata = ProtoConverters.ToWorkflowMetadata(state, serializer);
        if (_payloads is null)
        {
            return metadata;
        }

        var input = await _payloads.PrepareAsync(metadata.SerializedInput,
            new(PayloadKind.WorkflowInput, metadata.InstanceId, metadata.Name), cancellationToken).ConfigureAwait(false);
        var output = await _payloads.PrepareAsync(metadata.SerializedOutput,
            new(PayloadKind.WorkflowOutput, metadata.InstanceId, metadata.Name), cancellationToken).ConfigureAwait(false);
        var customStatus = await _payloads.PrepareAsync(metadata.SerializedCustomStatus,
            new(PayloadKind.CustomStatus, metadata.InstanceId, null), cancellationToken).ConfigureAwait(false);
        return metadata with
        {
            PreparedInput = input,
            PreparedOutput = output,
            PreparedCustomStatus = customStatus,
            SerializedInput = input.Serialized,
            SerializedOutput = output.Serialized,
            SerializedCustomStatus = customStatus.Serialized
        };
    }

    private async Task<WorkflowSchedule> ReadScheduleAsync(grpc.WorkflowSchedule proto, CancellationToken cancellationToken)
    {
        var schedule = ProtoConverters.ToWorkflowSchedule(proto);
        if (_payloads is null)
        {
            return schedule;
        }

        var input = await _payloads.PrepareAsync(schedule.SerializedInput,
            new(PayloadKind.WorkflowInput, schedule.Name, schedule.WorkflowName), cancellationToken).ConfigureAwait(false);
        schedule = schedule with { SerializedInput = input.Serialized };

        if (schedule.Status is { LastRun: { SerializedOutput: not null } run } status)
        {
            var output = await _payloads.PrepareAsync(run.SerializedOutput,
                new(PayloadKind.WorkflowOutput, run.InstanceId, schedule.WorkflowName), cancellationToken).ConfigureAwait(false);
            schedule = schedule with { Status = status with { LastRun = run with { SerializedOutput = output.Serialized } } };
        }

        return schedule;
    }

    private static grpc.TraceContext? CreateParentTraceContext()
    {
        var activity = Activity.Current;
        if (activity?.Id is null || activity.IdFormat != ActivityIdFormat.W3C)
        {
            return null;
        }

        return new grpc.TraceContext
        {
            TraceParent = activity.Id,
            TraceState = string.IsNullOrEmpty(activity.TraceStateString) ? null : activity.TraceStateString
        };
    }

    private CallOptions CreateCallOptions(CancellationToken cancellationToken) =>
        DaprClientUtilities.ConfigureGrpcCallOptions(typeof(DaprWorkflowClient).Assembly, daprApiToken, cancellationToken)
            .WithWaitForReady();

    private static readonly TimeSpan MinWaitRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxWaitRetryDelay = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Issues a server-side blocking wait RPC (<c>WaitForInstanceStart</c> /
    /// <c>WaitForInstanceCompletion</c>), which returns the moment the instance reaches the
    /// target state. The blocking call can be interrupted by a deadline or a transient
    /// sidecar/connection drop; in that case it is re-issued with exponential backoff rather
    /// than failing the wait — mirroring the durabletask-go client. The loop ends only when the
    /// RPC succeeds or the caller cancels.
    /// </summary>
    private async Task<grpc.GetInstanceResponse> WaitForInstanceAsync(
        Func<grpc.GetInstanceRequest, CallOptions, AsyncUnaryCall<grpc.GetInstanceResponse>> waitCall,
        string instanceId,
        bool getInputsAndOutputs,
        CancellationToken cancellationToken)
    {
        var request = new grpc.GetInstanceRequest
        {
            InstanceId = instanceId,
            GetInputsAndOutputs = getInputsAndOutputs
        };

        var delay = MinWaitRetryDelay;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var grpcCallOptions = CreateCallOptions(cancellationToken);
                return await waitCall(request, grpcCallOptions);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled &&
                                          cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (RpcException ex) when (
                !cancellationToken.IsCancellationRequested &&
                ex.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable)
            {
                logger.LogWaitForInstanceRetry(ex, instanceId, ex.StatusCode, delay);
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromMilliseconds(
                    Math.Min(delay.TotalMilliseconds * 2, MaxWaitRetryDelay.TotalMilliseconds));
            }
        }
    }
}
