using System.Collections.Generic;

using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Orm.Documents.Tests;

[OrmEntity]
internal sealed partial record AuthorEntity(int Id, CategoryEntity? Owner, IReadOnlyList<CategoryEntity>? Categories);
