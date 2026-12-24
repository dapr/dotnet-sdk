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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WorkflowCompensation.Activities;
using WorkflowCompensation.Models;
using WorkflowCompensation.Workflows;

var builder = Host.CreateDefaultBuilder(args).ConfigureServices(services =>
{
    services.AddDaprWorkflow(options =>
    {
        options.RegisterWorkflow<BookTripWorkflow>();

        options.RegisterActivity<BookFlightActivity>();
        options.RegisterActivity<BookHotelActivity>();
        options.RegisterActivity<BookCarActivity>();
        options.RegisterActivity<CancelFlightActivity>();
        options.RegisterActivity<CancelHotelActivity>();
        options.RegisterActivity<CancelCarActivity>();
    });
});

using var host = builder.Build();
await host.StartAsync();

await using var scope = host.Services.CreateAsyncScope();
var workflowClient = scope.ServiceProvider.GetRequiredService<DaprWorkflowClient>();

// 1. Happy path: all booking steps succeed.
await RunScenarioAsync(workflowClient, new TripBookingRequest("TRIP-OK", "Seattle", FailCarBooking: false));

Console.WriteLine();

// 2. Failure path: car booking fails, so hotel and flight bookings are compensated in reverse order.
await RunScenarioAsync(workflowClient, new TripBookingRequest("TRIP-FAIL", "Seattle", FailCarBooking: true));

static async Task RunScenarioAsync(DaprWorkflowClient client, TripBookingRequest request)
{
    var instanceId = $"compensation-{request.TripId.ToLowerInvariant()}-{Guid.NewGuid():N}"[..32];
    Console.WriteLine($"Starting workflow '{instanceId}' (FailCarBooking={request.FailCarBooking})...");

    await client.ScheduleNewWorkflowAsync(nameof(BookTripWorkflow), instanceId, request);
    var state = await client.WaitForWorkflowCompletionAsync(instanceId, getInputsAndOutputs: true);

    var result = state.ReadOutputAs<TripBookingResult>();
    Console.WriteLine($"Status: {state.RuntimeStatus}");
    Console.WriteLine($"Succeeded: {result?.Succeeded}");
    Console.WriteLine($"Summary: {result?.Summary}");
    if (result?.CompensatedSteps.Length > 0)
    {
        Console.WriteLine($"Compensated (in order): {string.Join(" -> ", result.CompensatedSteps)}");
    }
}
