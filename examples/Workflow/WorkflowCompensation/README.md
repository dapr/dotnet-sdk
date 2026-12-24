# Dapr Workflow Compensation Pattern Example

This example demonstrates how to implement the **Saga / Compensation pattern** in Dapr Workflows using .NET.

When a multi-step workflow (such as booking a flight, hotel, and rental car) fails partway through, previously completed steps must be rolled back in **reverse order** so the system returns to a consistent state.

## How it works

1. `BookTripWorkflow` maintains a `Stack<string>` of compensating activity names.
2. As each forward activity succeeds (`BookFlightActivity`, `BookHotelActivity`, `BookCarActivity`), its corresponding compensation activity (`CancelFlightActivity`, `CancelHotelActivity`, `CancelCarActivity`) is pushed onto the stack.
3. If any forward activity fails, Dapr throws `WorkflowTaskFailedException`.
4. The `catch (WorkflowTaskFailedException)` block pops each compensation activity from the stack (LIFO / reverse order) and invokes it with a `WorkflowRetryPolicy` so transient cancellation errors are retried automatically.

```csharp
var compensations = new Stack<string>();
var compensationOptions = new WorkflowTaskOptions(
    new WorkflowRetryPolicy(
        maxNumberOfAttempts: 3,
        firstRetryInterval: TimeSpan.FromSeconds(1)));

try
{
    await context.CallActivityAsync<string>(nameof(BookFlightActivity), input);
    compensations.Push(nameof(CancelFlightActivity));

    await context.CallActivityAsync<string>(nameof(BookHotelActivity), input);
    compensations.Push(nameof(CancelHotelActivity));

    await context.CallActivityAsync<string>(nameof(BookCarActivity), input);
    compensations.Push(nameof(CancelCarActivity));
}
catch (WorkflowTaskFailedException)
{
    while (compensations.Count > 0)
    {
        var activityName = compensations.Pop();
        await context.CallActivityAsync<string>(activityName, input, compensationOptions);
    }
}
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) installed
- [Dapr CLI](https://docs.dapr.io/getting-started/install-dapr-cli/)
- [Initialized Dapr environment](https://docs.dapr.io/getting-started/install-dapr-selfhost/)

## Running the example

In one terminal window, start the Dapr sidecar:

```sh
dapr run --app-id wfcompensation --dapr-grpc-port 50001 --dapr-http-port 3500
```

In a separate terminal window, from the `WorkflowCompensation` directory, run:

```sh
dotnet run
```

`Program.cs` runs two scenarios back-to-back:
1. **Successful booking** (`FailCarBooking = false`): books flight, hotel, and car with no compensation.
2. **Failed booking with compensation** (`FailCarBooking = true`): books flight and hotel, fails on `BookCarActivity`, and compensates in reverse order (`CancelHotelActivity -> CancelFlightActivity`).

## Running unit tests

No Dapr sidecar is required. From the repository root:

```sh
dotnet test examples/Workflow/WorkflowCompensation.Tests
```
