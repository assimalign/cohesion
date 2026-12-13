using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Resilience.Tests;

public class OutcomeTests
{
    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: ThrowIfException rethrows the captured exception")]
    public void Outcome_ThrowIfException_ShouldRethrowCapturedException()
    {
        InvalidOperationException expected = new("boom");
        Outcome outcome = expected;

        InvalidOperationException actual = Should.Throw<InvalidOperationException>(() => outcome.ThrowIfException());

        actual.Message.ShouldBe(expected.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Generic success exposes the result")]
    public void Outcome_GenericSuccess_ShouldExposeResult()
    {
        Outcome<int> outcome = 42;

        outcome.IsSuccess(out int result).ShouldBeTrue();
        result.ShouldBe(42);
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Generic cases match an exhaustive switch")]
    public void SwitchExpression_GenericCases_ShouldSelectTheCorrespondingArms()
    {
        // Arrange
        InvalidOperationException exception = new();
        Outcome<int> success = new(42);
        Outcome<int> failure = new(exception);

        // Act
        object successValue = GetCaseValue(success);
        object failureValue = GetCaseValue(failure);

        // Assert
        successValue.ShouldBeOfType<int>().ShouldBe(42);
        failureValue.ShouldBeSameAs(exception);

        static object GetCaseValue(Outcome<int> outcome) => outcome switch
        {
            int value => value,
            Exception error => error
        };
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: A successful null result matches the null arm")]
    public void SwitchExpression_NullResult_ShouldPreserveSuccessAndSelectTheNullArm()
    {
        // Arrange
        Outcome<string?> outcome = new((string?)null);

        // Act
        bool isSuccess = outcome.IsSuccess(out var result);
        bool hasResultValue = outcome.TryGetValue(out string? value);
        bool matchesNull = outcome switch
        {
            string => false,
            Exception => false,
            null => true
        };

        // Assert
        outcome.IsSuccess().ShouldBeTrue();
        isSuccess.ShouldBeTrue();
        result.ShouldBeNull();
        hasResultValue.ShouldBeFalse();
        value.ShouldBeNull();
        outcome.HasValue.ShouldBeFalse();
        outcome.Value.ShouldBeNull();
        matchesNull.ShouldBeTrue();
        outcome.ToString().ShouldBe("Success: null");
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Nullable integer results expose only present values")]
    public void TryGetValue_NullableValueTypeResult_ShouldReportWhetherTheResultHasValue()
    {
        // Arrange
        Outcome<int?> present = new((int?)0);
        Outcome<int?> missing = new((int?)null);

        // Act
        bool foundPresent = present.TryGetValue(out int? presentValue);
        bool foundMissing = missing.TryGetValue(out int? missingValue);

        // Assert
        present.HasValue.ShouldBeTrue();
        foundPresent.ShouldBeTrue();
        presentValue.ShouldBe(0);
        missing.HasValue.ShouldBeFalse();
        foundMissing.ShouldBeFalse();
        missingValue.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: The default generic outcome is empty")]
    public void IsSuccess_DefaultGenericOutcome_ShouldReportAnEmptyOutcome()
    {
        // Arrange
        Outcome<int> outcome = default;

        // Act
        bool isSuccess = outcome.IsSuccess();
        bool isFailure = outcome.IsFailure();
        bool hasValue = outcome.HasValue;
        string description = outcome.ToString();

        // Assert
        isSuccess.ShouldBeFalse();
        isFailure.ShouldBeFalse();
        hasValue.ShouldBeFalse();
        outcome.Value.ShouldBeNull();
        description.ShouldBe("Outcome: none");
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Non-generic cases match exception and null patterns")]
    public void SwitchExpression_NonGenericCases_ShouldSelectTheCorrespondingArms()
    {
        // Arrange
        InvalidOperationException exception = new();
        Outcome success = Outcome.Success;
        Outcome defaultOutcome = default;
        Outcome failure = Outcome.Failure(exception);

        // Act
        bool hasException = failure.TryGetValue(out Exception? value);
        Exception? patternException = failure is Exception matched ? matched : null;
        Exception? switchedSuccess = GetException(success);
        Exception? switchedDefault = GetException(defaultOutcome);
        Exception? switchedFailure = GetException(failure);

        // Assert
        success.IsSuccess().ShouldBeTrue();
        defaultOutcome.IsSuccess().ShouldBeTrue();
        hasException.ShouldBeTrue();
        value.ShouldBeSameAs(exception);
        patternException.ShouldBeSameAs(exception);
        switchedSuccess.ShouldBeNull();
        switchedDefault.ShouldBeNull();
        switchedFailure.ShouldBeSameAs(exception);

        static Exception? GetException(Outcome outcome) => outcome switch
        {
            Exception error => error,
            null => null
        };
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Implicit union conversions select the expected case")]
    public void Convert_CaseValues_ShouldCreateTheExpectedOutcomes()
    {
        // Arrange
        Exception exception = new InvalidOperationException();
        OperationCanceledException cancellation = new();
        List<int> list = [42];

        // Act
        Outcome<int> result = 42;
        Outcome<int> failure = exception;
        Outcome<int> canceled = cancellation;
        Outcome<object> objectFailure = exception;
        Outcome<IList<int>> listResult = list;

        // Assert
        result.IsSuccess(out int value).ShouldBeTrue();
        value.ShouldBe(42);
        failure.IsFailure(out Exception? error).ShouldBeTrue();
        error.ShouldBeSameAs(exception);
        canceled.IsFailure(out OperationCanceledException? canceledError).ShouldBeTrue();
        canceledError.ShouldBeSameAs(cancellation);
        objectFailure.IsFailure(out Exception? objectError).ShouldBeTrue();
        objectError.ShouldBeSameAs(exception);
        listResult.IsSuccess(out IList<int>? listValue).ShouldBeTrue();
        listValue.ShouldBeSameAs(list);
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Descriptions include result and exception type names")]
    public void ToString_SuccessAndFailure_ShouldDescribeTheOutcome()
    {
        // Arrange
        InvalidOperationException exception = new();
        Outcome<object> genericSuccess = new("value");
        Outcome<int> genericFailure = new(exception);
        Outcome success = Outcome.Success;
        Outcome failure = Outcome.Failure(exception);

        // Act
        string genericSuccessDescription = genericSuccess.ToString();
        string genericFailureDescription = genericFailure.ToString();
        string successDescription = success.ToString();
        string failureDescription = failure.ToString();

        // Assert
        genericSuccessDescription.ShouldBe("Success: String");
        genericFailureDescription.ShouldBe("Failure: InvalidOperationException");
        successDescription.ShouldBe("Success");
        failureDescription.ShouldBe("Failure: InvalidOperationException");
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Matching an integer result allocates no memory")]
    public void TypePattern_ValueTypeResult_ShouldNotAllocate()
    {
        // Arrange
        Outcome<int> outcome = new(42);
        _ = ReadResult(outcome);
        int sum = 0;

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            sum += ReadResult(outcome);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        sum.ShouldBe(42_000);
        allocated.ShouldBe(0L);

        static int ReadResult(Outcome<int> outcome) => outcome is int value ? value : 0;
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: Rethrowing preserves the original throw site")]
    public void ThrowIfException_CapturedException_ShouldPreserveTheThrowSite()
    {
        // Arrange
        InvalidOperationException expected = Should.Throw<InvalidOperationException>(ThrowFromOriginalSite);
        Outcome outcome = new(expected);

        // Act
        InvalidOperationException actual = Should.Throw<InvalidOperationException>(() => outcome.ThrowIfException());

        // Assert
        actual.ShouldBeSameAs(expected);
        actual.StackTrace.ShouldNotBeNull().ShouldContain(nameof(ThrowFromOriginalSite), Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Resilience] - Outcome: A strategy returning an empty outcome throws")]
    public Task ExecuteAsync_EmptyOutcome_ShouldThrowInvalidOperationException()
    {
        // Arrange
        IResiliencePipeline<int> pipeline = new ResiliencePipelineBuilder<int>()
            .UseStrategy(static (_, _, _) => ValueTask.FromResult(default(Outcome<int>)))
            .Build();

        // Act
        Task<int> execution = pipeline.ExecuteAsync<int, object?>(static (_, _) => ValueTask.FromResult(42)).AsTask();

        // Assert
        return Should.ThrowAsync<InvalidOperationException>(() => execution);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromOriginalSite()
    {
        throw new InvalidOperationException();
    }
}
