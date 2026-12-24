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
using WorkflowCompensation.Activities;
using WorkflowCompensation.Models;

namespace WorkflowCompensation.Workflows;

/// <summary>
/// Demonstrates the saga / compensation pattern: books a flight, hotel, and rental car in sequence,
/// and rolls back completed steps in reverse order if a subsequent step fails.
/// </summary>
public sealed class BookTripWorkflow : Workflow<TripBookingRequest, TripBookingResult>
{
    public override async Task<TripBookingResult> RunAsync(WorkflowContext context, TripBookingRequest input)
    {
        var logger = context.CreateReplaySafeLogger<BookTripWorkflow>();

        // Track compensation activities as each forward step succeeds so they can run in LIFO order.
        var compensations = new Stack<string>();

        // Retry compensation activities so transient failures do not leave resources uncompensated.
        var compensationOptions = new WorkflowTaskOptions(
            new WorkflowRetryPolicy(
                maxNumberOfAttempts: 3,
                firstRetryInterval: TimeSpan.FromSeconds(1)));

        try
        {
            var flight = await context.CallActivityAsync<string>(nameof(BookFlightActivity), input);
            compensations.Push(nameof(CancelFlightActivity));

            var hotel = await context.CallActivityAsync<string>(nameof(BookHotelActivity), input);
            compensations.Push(nameof(CancelHotelActivity));

            var car = await context.CallActivityAsync<string>(nameof(BookCarActivity), input);
            compensations.Push(nameof(CancelCarActivity));

            return new TripBookingResult(
                Succeeded: true,
                Summary: $"Trip booked: {flight}, {hotel}, {car}",
                CompensatedSteps: []);
        }
        catch (WorkflowTaskFailedException ex)
        {
            logger.LogWarning("Trip booking failed ({Message}); running {Count} compensation step(s) in reverse order.",
                ex.Message, compensations.Count);

            var compensated = new List<string>();
            while (compensations.Count > 0)
            {
                var activityName = compensations.Pop();
                try
                {
                    await context.CallActivityAsync<string>(activityName, input, compensationOptions);
                    compensated.Add(activityName);
                }
                catch (WorkflowTaskFailedException compEx)
                {
                    // Continue compensating earlier steps even if one compensation activity exhausts retries.
                    logger.LogError(compEx, "Compensation activity {ActivityName} failed.", activityName);
                }
            }

            return new TripBookingResult(
                Succeeded: false,
                Summary: $"Trip booking failed and compensated: {ex.Message}",
                CompensatedSteps: compensated.ToArray());
        }
    }
}
