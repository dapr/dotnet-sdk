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

namespace WorkflowCompensation.Models;

/// <summary>
/// Input payload for the trip booking workflow.
/// </summary>
/// <param name="TripId">Unique identifier for the trip.</param>
/// <param name="Destination">Destination city for the booking.</param>
/// <param name="FailCarBooking">When true, simulates a failure in the car booking step to trigger compensation.</param>
public sealed record TripBookingRequest(string TripId, string Destination, bool FailCarBooking = false);

/// <summary>
/// Output payload returned by the trip booking workflow.
/// </summary>
/// <param name="Succeeded">Whether the full trip was booked without compensation.</param>
/// <param name="Summary">Human-readable summary of the workflow outcome.</param>
/// <param name="CompensatedSteps">Compensation steps executed in reverse order, if any.</param>
public sealed record TripBookingResult(bool Succeeded, string Summary, string[] CompensatedSteps);
