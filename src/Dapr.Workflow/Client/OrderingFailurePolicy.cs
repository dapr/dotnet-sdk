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
/// What a workflow does when the workflow before it under its ordering key ran and did not complete successfully.
/// </summary>
/// <remarks>
/// A workflow that never ran, such as one this policy cancelled, is skipped: the workflow after it applies its own
/// policy to the same failure.
/// </remarks>
public enum OrderingFailurePolicy
{
    /// <summary>
    /// Run anyway.
    /// </summary>
    Continue = 0,

    /// <summary>
    /// Stay pending, holding up the key, until the failed workflow is started again under its instance ID and
    /// completes, or is purged.
    /// </summary>
    Block = 1,

    /// <summary>
    /// Complete as terminated without running.
    /// </summary>
    Cancel = 2,
}
