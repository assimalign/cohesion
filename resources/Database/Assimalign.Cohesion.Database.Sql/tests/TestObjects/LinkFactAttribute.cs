using Xunit;

using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal sealed class LinkFactAttribute : FactAttribute
{
    public LinkFactAttribute() => Skip = LinkTheoryAttribute.GetSkipReason();
}
