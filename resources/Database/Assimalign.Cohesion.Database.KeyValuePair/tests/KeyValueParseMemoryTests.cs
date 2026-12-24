using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueParseMemoryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Split and binding share one inclusive allowance")]
    public void Parse_AtLimit_ShouldRefuseOneByteLess()
    {
        // Arrange
        const string text = "GET\r\n@k";
        var parameters = new Dictionary<string, object?> { ["k"] = new byte[] { 1 } };

        // Act
        var request = KeyValueCommandParser.Parse(text, parameters, 160);
        var failure = Should.Throw<DatabaseParseException>(() => KeyValueCommandParser.Parse(text, parameters, 159));

        // Assert
        request.ShouldBeOfType<KeyValueGetRequest>();
        var error = failure.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CV05005");
        error.Message.ShouldNotBeNull().ShouldContain("159", Case.Sensitive);
        error.Start.ShouldBe(5);
        error.End.ShouldBe(7);
        error.Line.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Every Split separator has the same word boundary")]
    public void Parse_AllWhiteSpace_ShouldChargeExactlyTheSplitWords()
    {
        // Arrange
        for (int i = char.MinValue; i <= char.MaxValue; i++)
        {
            char separator = (char)i;
            if (!char.IsWhiteSpace(separator)) { continue; }
            string text = $"{separator}SCAN{separator}{separator}LIMIT{separator}1{separator}";

            // Act
            var request = KeyValueCommandParser.Parse(text, null, 224);
            var failure = Should.Throw<DatabaseParseException>(() => KeyValueCommandParser.Parse(text, null, 223));

            // Assert
            request.ShouldBeOfType<KeyValueScanRequest>();
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV05005");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Error messages bound the verb, clause and operands")]
    [InlineData("", "CV00003")]
    [InlineData("SCAN ", "CV00009")]
    [InlineData("GET ", "CV00016")]
    [InlineData("GET @", "CV01017")]
    [InlineData("SCAN LIMIT ", "CV02014")]
    public void Parse_LongWord_ShouldKeepTheReasonShort(string prefix, string code)
    {
        // Arrange
        string text = prefix + new string('a', 1024 * 1024);

        // Act
        var failure = Should.Throw<DatabaseParseException>(() => KeyValueCommandParser.Parse(text, null));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        failure.Message.Length.ShouldBeLessThan(1000);
        failure.Message.ShouldContain("...", Case.Sensitive);
    }
}
