using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlVectorExtensionTests
{
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Typed functions and casts reject vector signatures at registration")]
    [InlineData("scalar-result")]
    [InlineData("aggregate-argument")]
    [InlineData("aggregate-result")]
    [InlineData("cast-source")]
    [InlineData("cast-target")]
    public void Create_VectorSignature_ShouldRefuseBeforeInvocation(string signature)
    {
        var domain = SqlType.CreateDomain("scalar_text", SqlType.Text);
        var error = Should.Throw<DatabaseException>(() =>
        {
            switch (signature)
            {
                case "scalar-result":
                    SqlScalarFunction.Create<int, DatabaseVector>("scalar", _ => DatabaseVector.Create([1f]));
                    break;
                case "aggregate-argument":
                    SqlAggregateFunction.Create<int, DatabaseVector, int>("aggregate", () => 0, (sum, _) => sum, sum => sum);
                    break;
                case "aggregate-result":
                    SqlAggregateFunction.Create<int, int, DatabaseVector>("aggregate", () => 0, (sum, i) => sum + i, _ => DatabaseVector.Create([1f]));
                    break;
                case "cast-source":
                    SqlCast.Create<DatabaseVector, int>(domain, SqlType.Integer, _ => 1, SqlCastContext.Explicit);
                    break;
                case "cast-target":
                    SqlCast.Create<int, DatabaseVector>(SqlType.Integer, domain, _ => DatabaseVector.Create([1f]), SqlCastContext.Explicit);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(signature));
            }
        });

        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
        var valid = SqlScalarFunction.Create<int, int>("echo", value => value);
        valid.Invoke(new SqlArguments([SqlValue.FromInt32(3)])).AsInt32().ShouldBe(3);
    }
}
