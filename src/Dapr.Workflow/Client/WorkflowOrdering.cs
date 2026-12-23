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

namespace Dapr.Workflow.Client;

/// <summary>
/// Queues a new workflow behind the other workflows of its app started with the same key: it stays pending and runs
/// only once each workflow started before it under the key has finished.
/// </summary>
/// <remarks>
/// <para>
/// Ordering needs Dapr 1.20 or later. An older runtime ignores it and starts the workflow straight away.
/// </para>
/// <para>
/// Workflows run in the order they were scheduled, not by their start time. A workflow scheduled with
/// <see cref="StartWorkflowOptions.StartAt"/> holds the key while it waits for that time, so the workflows scheduled
/// after it under the same key wait too.
/// </para>
/// </remarks>
/// <param name="Key">Names the queue: letters, digits, '-' and '_', at most 64 of them.</param>
/// <param name="OnPredecessorFailure">
/// What the workflow does when the workflow before it under the key did not complete successfully.
/// </param>
public sealed record WorkflowOrdering(string Key, OrderingFailurePolicy OnPredecessorFailure = OrderingFailurePolicy.Continue);
