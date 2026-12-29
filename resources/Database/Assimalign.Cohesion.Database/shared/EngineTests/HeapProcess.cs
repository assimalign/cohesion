using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Shouldly;
using Xunit.Abstractions;
using Xunit.Sdk;

// Shared source uses the Database namespace so each model can run its own test assembly.
namespace Assimalign.Cohesion.Database;

internal static class HeapProcess
{
    private const int maximumThrown = 16;

    internal static bool IsChild { get; private set; }

    // Send the selected method and its actual arguments. This keeps normal xUnit discovery
    // and display names in the parent, and avoids rediscovering the assembly for every row.
    internal static Task RunAsync(ITestOutputHelper output, Delegate method, params object[] arguments)
        => RunAsync(output, 0, method, arguments);

    internal static async Task RunAsync(ITestOutputHelper output, int heapLimitBytes, Delegate method, params object[] arguments)
    {
        var type = Reflector.Wrap(method.Method.DeclaringType!);
        var assembly = new TestAssembly(type.Assembly);
        var diagnostics = new NullMessageSink();
        var collection = new CollectionPerClassTestCollectionFactory(assembly, diagnostics).Get(type);
        var testMethod = new TestMethod(new TestClass(collection, type), Reflector.Wrap(method.Method));
        using var row = new XunitTestCase(diagnostics, TestMethodDisplay.ClassAndMethod, TestMethodDisplayOptions.None,
            testMethod, arguments);

        var directory = Directory.CreateTempSubdirectory("heap-");
        try
        {
            string request = Path.Combine(directory.FullName, "case");
            string result = Path.Combine(directory.FullName, "result.xml");
            File.WriteAllText(request, SerializationHelper.Serialize(row));
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, typeof(HeapProcess).Assembly.GetName().Name + ".dll"),
                    "--heap-case", request, result },
            };
            if (heapLimitBytes > 0)
            {
                start.Environment["DOTNET_GCHeapHardLimit"] = heapLimitBytes.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
                // The test hosts of this area collect without a background thread. New objects may then fill far more of
                // the heap before a collection, and a limited heap has no such room. The child collects as an application does.
                start.Environment["DOTNET_gcConcurrent"] = "1";
            }
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                // The opt-in, expanded SQL hash corpus can run much longer than a CI row.
                await process.WaitForExitAsync();
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            process.ExitCode.ShouldBe(0, await stdout + await stderr);
            var passed = XElement.Load(result);
            passed.Name.ShouldBe((XName)"Passed");
            ((string?)passed.Attribute("id")).ShouldBe(row.UniqueID);
            output.WriteLine(passed.Value);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0) { return 0; }
        if (args is not ["--heap-case", var request, var result]) { return 1; }
        IsChild = true;
        // The last exceptions of the child, also those that the code under test handled. A row can fail
        // far from the cause: a server without memory only ends the connection.
        var thrown = new List<Exception>(maximumThrown);
        AppDomain.CurrentDomain.FirstChanceException += (_, first) => Remember(thrown, first.Exception);
        using var row = SerializationHelper.Deserialize<XunitTestCase>(File.ReadAllText(request));
        var diagnostics = new NullMessageSink();
        using var cancellation = new CancellationTokenSource();
        using var results = new RowResult();
        var runner = new XunitTestCollectionRunner(row.TestMethod.TestClass.TestCollection, [row], diagnostics,
            results, new DefaultTestCaseOrderer(diagnostics), new ExceptionAggregator(), cancellation);
        var summary = await runner.RunAsync();
        if (summary.Total != 1 || summary.Failed != 0 || summary.Skipped != 0 || results.Failed || results.Passed is null)
        {
            Exception[] last;
            lock (thrown) { last = [.. thrown]; }
            Array.ForEach(last, exception => Console.Error.WriteLine($"Thrown before: {exception}"));
            return 1;
        }
        new XElement("Passed", new XAttribute("id", results.Passed.Test.TestCase.UniqueID), results.Passed.Output).Save(result);
        return 0;
    }

    // Allocates nothing, because the exception may say that no memory is left.
    private static void Remember(List<Exception> thrown, Exception exception)
    {
        lock (thrown)
        {
            // Every await throws its exception once more.
            if (thrown.Contains(exception)) { return; }
            if (thrown.Count == maximumThrown) { thrown.RemoveAt(0); }
            thrown.Add(exception);
        }
    }

    private sealed class RowResult : IMessageBus
    {
        internal ITestPassed? Passed { get; private set; }
        internal bool Failed { get; private set; }

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestPassed passed) { Passed = passed; }
            if (message is IFailureInformation failed)
            {
                Failed = true;
                if (message is ITestFailed test) { Console.Error.WriteLine(test.Output); }
                Console.Error.WriteLine(ExceptionUtility.CombineMessages(failed));
                Console.Error.WriteLine(ExceptionUtility.CombineStackTraces(failed));
            }
            return true;
        }

        public void Dispose() { }
    }
}
