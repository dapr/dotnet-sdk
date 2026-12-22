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

namespace Dapr.Workflow;

/// <summary>
/// Ranks a workflow's work against other waiting work: a higher level is served first.
/// </summary>
/// <remarks>
/// A level the Dapr Configuration sets for the workflow or activity by name takes precedence over the level a
/// call or a start asks for. How waiting work shares its slots (the fairness weight) is set in the Dapr
/// Configuration only.
/// </remarks>
public enum WorkflowPriorityLevel
{
    /// <summary>
    /// No level is asked for, so the runtime picks one: an activity or child workflow takes the calling workflow's
    /// level, and a started or detached workflow takes the level the Dapr Configuration sets for it, if any.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// Served after every other level.
    /// </summary>
    Background = 1,

    /// <summary>
    /// Served before <see cref="Background"/> work.
    /// </summary>
    Low = 2,

    /// <summary>
    /// Served before <see cref="Low"/> work.
    /// </summary>
    Normal = 3,

    /// <summary>
    /// Served before <see cref="Normal"/> work.
    /// </summary>
    High = 4,

    /// <summary>
    /// Served before every other level.
    /// </summary>
    Critical = 5,
}
