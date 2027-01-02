using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

internal sealed class CancelOnComparison : IEqualityComparer<string>
{
    private readonly CancellationTokenSource _cancellation;

    internal CancelOnComparison(CancellationTokenSource cancellation) => _cancellation = cancellation;

    public bool Equals(string? left, string? right)
    {
        _cancellation.Cancel();
        return left == right;
    }

    public int GetHashCode(string value) => value.GetHashCode(StringComparison.Ordinal);
}
