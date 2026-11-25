using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.InProcess.WorkloadFixture;

public static class FixtureProgram
{
    private static readonly Channel<Invocation> _invocations = Channel.CreateUnbounded<Invocation>();

    public static ValueTask<Invocation> ReadInvocationAsync(CancellationToken cancellationToken)
        => _invocations.Reader.ReadAsync(cancellationToken);

    public static Task<int> RunPrimaryAsync(string[] args) => RunAsync("primary");

    public static Task<int> RunWorkerAsync(string[] args) => RunAsync("worker");

    public static Task<int> RunFailureAsync(string[] args)
        => throw new InvalidOperationException("Fixture entry failed.");

    public static Task<int> RunExitAsync(string[] args) => Task.FromResult(23);

    private static async Task<int> RunAsync(string entry)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = AppEnvironment.RegisterShutdown(() => stopped.TrySetResult());

        await Task.Yield();
        await _invocations.Writer.WriteAsync(new Invocation(
            entry,
            AppEnvironment.GetValue(AppEnvironment.Variables.Platform),
            AppEnvironment.GetValue(AppEnvironment.Variables.Resource),
            AppEnvironment.GetValue(AppEnvironment.Variables.Tier),
            AppEnvironment.GetValue(AppEnvironment.Variables.Revision)));

        await stopped.Task;
        return 0;
    }

    public sealed record Invocation(string Entry, string? Platform, string? Resource, string? Tier, string? Revision);
}
