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
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WorkflowCompensation.Activities;
using WorkflowCompensation.Models;
using WorkflowCompensation.Workflows;
using Xunit;

namespace WorkflowCompensation.Tests;

public sealed class BookTripWorkflowTests
{
    private static Mock<WorkflowContext> CreateMockContext()
    {
        var context = new Mock<WorkflowContext>();
        context
            .Setup(c => c.CreateReplaySafeLogger<BookTripWorkflow>())
            .Returns(NullLogger.Instance);
        return context;
    }

    [Fact]
    public async Task RunAsync_AllStepsSucceed_ReturnsSuccessWithNoCompensation()
    {
        var context = CreateMockContext();
        var request = new TripBookingRequest("TRIP-1", "Seattle");

        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookFlightActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Flight-TRIP-1");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookHotelActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Hotel-TRIP-1");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookCarActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Car-TRIP-1");

        var workflow = new BookTripWorkflow();
        var result = await workflow.RunAsync(context.Object, request);

        Assert.True(result.Succeeded);
        Assert.Empty(result.CompensatedSteps);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelFlightActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelHotelActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelCarActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
    }

    [Fact]
    public async Task RunAsync_CarBookingFails_CompensatesHotelThenFlightInReverseOrder()
    {
        var context = CreateMockContext();
        var request = new TripBookingRequest("TRIP-2", "Seattle", FailCarBooking: true);
        var compensationOrder = new List<string>();

        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookFlightActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Flight-TRIP-2");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookHotelActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Hotel-TRIP-2");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookCarActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ThrowsAsync(new WorkflowTaskFailedException("No cars available", new WorkflowTaskFailureDetails("InvalidOperationException", "No cars available")));

        context
            .Setup(c => c.CallActivityAsync<string>(nameof(CancelHotelActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .Callback(() => compensationOrder.Add(nameof(CancelHotelActivity)))
            .ReturnsAsync("Cancelled Hotel-TRIP-2");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(CancelFlightActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .Callback(() => compensationOrder.Add(nameof(CancelFlightActivity)))
            .ReturnsAsync("Cancelled Flight-TRIP-2");

        var workflow = new BookTripWorkflow();
        var result = await workflow.RunAsync(context.Object, request);

        Assert.False(result.Succeeded);
        Assert.Equal([nameof(CancelHotelActivity), nameof(CancelFlightActivity)], result.CompensatedSteps);
        Assert.Equal([nameof(CancelHotelActivity), nameof(CancelFlightActivity)], compensationOrder);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelCarActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
    }

    [Fact]
    public async Task RunAsync_HotelBookingFails_CompensatesOnlyFlight()
    {
        var context = CreateMockContext();
        var request = new TripBookingRequest("TRIP-3", "Seattle");

        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookFlightActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Flight-TRIP-3");
        context
            .Setup(c => c.CallActivityAsync<string>(nameof(BookHotelActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ThrowsAsync(new WorkflowTaskFailedException("Hotel sold out", new WorkflowTaskFailureDetails("InvalidOperationException", "Hotel sold out")));

        context
            .Setup(c => c.CallActivityAsync<string>(nameof(CancelFlightActivity), request, It.IsAny<WorkflowTaskOptions?>()))
            .ReturnsAsync("Cancelled Flight-TRIP-3");

        var workflow = new BookTripWorkflow();
        var result = await workflow.RunAsync(context.Object, request);

        Assert.False(result.Succeeded);
        Assert.Equal([nameof(CancelFlightActivity)], result.CompensatedSteps);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelHotelActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
        context.Verify(
            c => c.CallActivityAsync<string>(nameof(CancelCarActivity), It.IsAny<object?>(), It.IsAny<WorkflowTaskOptions?>()),
            Times.Never);
    }
}
