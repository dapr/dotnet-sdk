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

using Dapr.Workflow;
using Microsoft.Extensions.Logging;
using WorkflowCompensation.Models;

namespace WorkflowCompensation.Activities;

/// <summary>
/// Books a rental car for the requested trip, or throws if <see cref="TripBookingRequest.FailCarBooking"/> is set.
/// </summary>
public sealed class BookCarActivity(ILogger<BookCarActivity> logger) : WorkflowActivity<TripBookingRequest, string>
{
    public override Task<string> RunAsync(WorkflowActivityContext context, TripBookingRequest input)
    {
        logger.LogInformation("Booking rental car in {Destination} for trip {TripId}", input.Destination, input.TripId);

        if (input.FailCarBooking)
        {
            throw new InvalidOperationException($"No rental cars available in {input.Destination} for trip {input.TripId}.");
        }

        return Task.FromResult($"Car-{input.TripId}");
    }
}
