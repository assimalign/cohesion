using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonPathPostgres17MethodTests
{
    // REL_17_11 src/test/regress/expected/jsonb_jsonpath.out, .bigint() and
    // .integer() groups. jsonpath_exec.c uses numeric_int8_opt_error or
    // numeric_int4_opt_error for numbers and integer input for strings.
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 17 integer item conversions")]
    [InlineData("1.5", "$.integer()", "[2]")]
    [InlineData("-1.5", "$.integer()", "[-2]")]
    [InlineData("2147483647.49", "$.integer()", "[2147483647]")]
    [InlineData("2147483647.5", "$.integer()", "!CS02084")]
    [InlineData("-2147483648.49", "$.integer()", "[-2147483648]")]
    [InlineData("-2147483648.5", "$.integer()", "!CS02084")]
    [InlineData("\"2147483647.0\"", "$.integer()", "!CS05093")]
    [InlineData("\"1e2\"", "$.integer()", "!CS05093")]
    [InlineData("\"+0x_ff\"", "$.integer()", "[255]")]
    [InlineData("\" -0b_110 \"", "$.integer()", "[-6]")]
    [InlineData("[-1.5, \"8\"]", "$.integer()", "[-2, 8]")]
    [InlineData("[[2]]", "$.integer()", "!CS05093")]
    [InlineData("[]", "strict $.integer()", "!CS05093")]
    [InlineData("9223372036854775807.49", "$.bigint()", "[9223372036854775807]")]
    [InlineData("9223372036854775807.5", "$.bigint()", "!CS02084")]
    [InlineData("-9223372036854775808.49", "$.bigint()", "[-9223372036854775808]")]
    [InlineData("-9223372036854775808.5", "$.bigint()", "!CS02084")]
    [InlineData("\"9223372036854775807\"", "$.bigint()", "[9223372036854775807]")]
    [InlineData("\"9223372036854775808\"", "$.bigint()", "!CS02084")]
    [InlineData("\"-9223372036854775808\"", "$.bigint()", "[-9223372036854775808]")]
    [InlineData("\"-0x8000000000000000\"", "$.bigint()", "[-9223372036854775808]")]
    [InlineData("\"12.4\"", "$.bigint()", "!CS05093")]
    public void Evaluate_IntegerMethods_ShouldRoundNumbersAndParseIntegerStrings(string doc, string path, string expected)
        => Check(doc, path, expected);

    // REL_17_11 src/test/regress/expected/jsonb_jsonpath.out, .boolean()
    // group. jsonpath_exec.c uses parse_bool directly for strings and
    // int4in(numeric_out(value)) for numbers.
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 17 Boolean item conversions")]
    [InlineData("true", "$.boolean()", "[true]")]
    [InlineData("false", "$.boolean()", "[false]")]
    [InlineData("-8", "$.boolean()", "[true]")]
    [InlineData("0", "$.boolean()", "[false]")]
    [InlineData("1e2", "$.boolean()", "[true]")]
    [InlineData("1.0", "$.boolean()", "!CS05093")]
    [InlineData("2147483648", "$.boolean()", "!CS02084")]
    [InlineData("\"Ye\"", "$.boolean()", "[true]")]
    [InlineData("\"OF\"", "$.boolean()", "[false]")]
    [InlineData("\"o\"", "$.boolean()", "!CS05093")]
    [InlineData("\" true \"", "$.boolean()", "!CS05093")]
    [InlineData("\"2\"", "$.boolean()", "!CS05093")]
    [InlineData("[1, \"off\", true]", "$.boolean().type()", "[\"boolean\", \"boolean\", \"boolean\"]")]
    [InlineData("null", "$.boolean()", "!CS05093")]
    public void Evaluate_BooleanMethod_ShouldUsePostgresInputs(string doc, string path, string expected)
        => Check(doc, path, expected);

    // REL_17_11 src/test/regress/expected/jsonb_jsonpath.out, .decimal()
    // and .number() groups. jsonpath_exec.c calls numeric_in with the
    // optional typmod. numeric.c applies scale rounding before checking width.
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 17 decimal and number item conversions")]
    [InlineData("12345.678", "$.decimal(6,1)", "[12345.7]")]
    [InlineData("12345.678", "$.decimal(6,2)", "!CS02084")]
    [InlineData("-1234.5678", "$.decimal(+6,-2)", "[-1200]")]
    [InlineData("1250", "$.decimal(2,-2)", "[1300]")]
    [InlineData("0.0012345", "$.decimal(2,4)", "[0.0012]")]
    [InlineData("9.995", "$.decimal(3,2)", "!CS02084")]
    [InlineData("\"+12.30\"", "$.decimal()", "[12.30]")]
    [InlineData("\"-.005\"", "$.decimal(2,2)", "[-0.01]")]
    [InlineData("1", "$.decimal(4,3)", "[1.000]")]
    [InlineData("1.5", "$.decimal(1)", "[2]")]
    [InlineData("1", "$.decimal(0)", "!CS02084")]
    [InlineData("1", "$.decimal(1001)", "!CS02084")]
    [InlineData("1", "$.decimal(2,1001)", "!CS02084")]
    [InlineData("1", "$.decimal(2,-1001)", "!CS02084")]
    [InlineData("1", "$.decimal(12345678901,1)", "!CS02084")]
    [InlineData("1", "$.decimal(2,1.0)", "!CS02081")]
    [InlineData("1", "$.decimal(3,2,1)", "!CS02081")]
    [InlineData("[]", "$.decimal(0)", "[]")]
    [InlineData("0", "$?((@.decimal(0) == 0) is unknown)", "[0]")]
    [InlineData("\" -00_1.50e+1 \"", "$.number()", "[-15.0]")]
    [InlineData("\"0o_77\"", "$.number()", "[63]")]
    [InlineData("\"1._3\"", "$.number()", "!CS05093")]
    [InlineData("\"1e_3\"", "$.number()", "!CS05093")]
    [InlineData("\"1.e2\"", "$.number()", "[100]")]
    [InlineData("\"1.234567890123456789\"", "$.number()", "[1.234567890123456789]")]
    [InlineData("[\"NaN\"]", "$.number()", "!CS05093")]
    [InlineData("\"Infinity\"", "$.decimal()", "!CS05093")]
    public void Evaluate_DecimalMethods_ShouldApplyPostgresNumericRules(string doc, string path, string expected)
        => Check(doc, path, expected);

    // REL_17_11 src/test/regress/expected/jsonb_jsonpath.out, .string()
    // group. jsonpath_exec.c selects numeric_out or ISO JsonEncodeDateTime.
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 17 string item conversions")]
    [InlineData("15.00", "$.string()", "[\"15.00\"]")]
    [InlineData("1e2", "$.string()", "[\"100\"]")]
    [InlineData("true", "$.string()", "[\"true\"]")]
    [InlineData("[false,\"yes\",2.1]", "$.string()", "[\"false\", \"yes\", \"2.1\"]")]
    [InlineData("null", "$.string()", "!CS05093")]
    [InlineData("{}", "$.string()", "!CS05093")]
    [InlineData("\"2023-08-15 12:34:56 +5:30\"", "$.timestamp_tz().string().type()", "[\"string\"]")]
    [InlineData("\"2023-08-15 12:34:56 +5:30\"", "$.timestamp_tz().string()", "[\"2023-08-15T12:34:56+05:30\"]")]
    public void Evaluate_StringMethod_ShouldUseJsonScalarSpelling(string doc, string path, string expected)
        => Check(doc, path, expected);

    // REL_17_11 src/test/regress/expected/jsonb_jsonpath.out, .date(),
    // .time(), .time_tz(), .timestamp() and .timestamp_tz() groups.
    // jsonpath_exec.c dispatches by the parsed datetime type and applies
    // the date.c and timestamp.c typmod rounding rules.
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 17 datetime item conversions and precision")]
    [InlineData("\"2023-08-15 12:34:56\"", "$.date()", "[\"2023-08-15\"]")]
    [InlineData("\"2023-08-15\"", "$.date().type()", "[\"date\"]")]
    [InlineData("\"12:34:56\"", "$.date()", "!CS02094")]
    [InlineData("\"2023-08-15 12:34:56 +05:30\"", "$.date()", "!CS02095")]
    [InlineData("[]", "strict $.date()", "!CS02094")]
    [InlineData("\"2023-08-15T12:34:56.789\"", "$.time(2)", "[\"12:34:56.79\"]")]
    [InlineData("\"12:34:56.789012\"", "$.time(8)", "[\"12:34:56.789012\"]")]
    [InlineData("\"23:59:59.9\"", "$.time(0)", "[\"24:00:00\"]")]
    [InlineData("\"12:34:56\"", "$.time(2147483648)", "!CS02094")]
    [InlineData("\"12:34:56\"", "$.time(-1)", "!CS02081")]
    [InlineData("\"12:34:56\"", "$.time(2.0)", "!CS02081")]
    [InlineData("\"2023-08-15\"", "$.time()", "!CS02094")]
    [InlineData("\"12:34:56+05:30\"", "$.time()", "!CS02095")]
    [InlineData("\"12:34:56.789 +05:30\"", "$.time_tz(0)", "[\"12:34:57+05:30\"]")]
    [InlineData("\"12:34:56.789+05:30\"", "$.time_tz(2)", "[\"12:34:56.79+05:30\"]")]
    [InlineData("\"12:34:56+05:30\"", "$.time_tz().type()", "[\"time with time zone\"]")]
    [InlineData("\"12:34:56\"", "$.time_tz()", "!CS02095")]
    [InlineData("\"2023-08-15 12:34:56\"", "$.time_tz()", "!CS02094")]
    [InlineData("\"2023-08-15\"", "$.timestamp()", "[\"2023-08-15T00:00:00\"]")]
    [InlineData("\"2023-08-15 23:59:59.789\"", "$.timestamp(0)", "[\"2023-08-16T00:00:00\"]")]
    [InlineData("\"1999-12-31 23:59:59.5\"", "$.timestamp(0)", "[\"1999-12-31T23:59:59\"]")]
    [InlineData("\"2023-08-15 12:34:56+05:30\"", "$.timestamp()", "!CS02095")]
    [InlineData("\"12:34:56\"", "$.timestamp()", "!CS02094")]
    [InlineData("\"2023-08-15 12:34:56.789+05:30\"", "$.timestamp_tz(2)", "[\"2023-08-15T12:34:56.79+05:30\"]")]
    [InlineData("\"2023-08-15 12:34:56.789012+05:30\"", "$.timestamp_tz(8)", "[\"2023-08-15T12:34:56.789012+05:30\"]")]
    [InlineData("\"2023-08-15 12:34:56\"", "$.timestamp_tz()", "!CS02095")]
    [InlineData("\"2023-08-15\"", "$.timestamp_tz()", "!CS02095")]
    [InlineData("\"12:34:56+05:30\"", "$.timestamp_tz()", "!CS02094")]
    [InlineData("[]", "$.time()", "[]")]
    [InlineData("[\"12:34:56\",\"12:45:00\"]", "$.time().type()", "[\"time without time zone\", \"time without time zone\"]")]
    public void Evaluate_TemporalMethods_ShouldPreserveTypeAndRoundPrecision(string doc, string path, string expected)
        => Check(doc, path, expected);

    private static void Check(string document, string path, string expected)
    {
        string sql = $"JSON_QUERY({SqlJsonPathMethodsTests.Quote(document)}, {SqlJsonPathMethodsTests.Quote(path)} " +
            "RETURNING TEXT WITH WRAPPER EMPTY ARRAY ON EMPTY ERROR ON ERROR)";
        if (expected.StartsWith('!'))
        {
            Should.Throw<DatabaseException>(() => SqlJsonPathMethodsTests.Evaluate(sql)).Diagnostics[0].Code.ShouldBe(expected[1..]);
            return;
        }
        SqlJsonPathMethodsTests.Evaluate(sql).ShouldBe(expected);
    }
}
