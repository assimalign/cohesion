using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

[OrmEntity]
internal sealed partial record AuthorEntity(int Id, CategoryEntity? Owner, IReadOnlyList<CategoryEntity>? Categories);
