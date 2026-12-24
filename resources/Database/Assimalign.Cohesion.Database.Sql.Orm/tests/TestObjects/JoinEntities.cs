using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

[OrmEntity]
internal sealed partial record LinkEntity(string TagsName, Guid PostsId);

[OrmEntity]
internal sealed partial record TeamEntity(int Id, List<TeamEntity>? Team);

[OrmEntity]
internal sealed partial record LabelEntity(int Id, List<BookEntity>? Links);

[OrmEntity]
internal sealed partial record BookEntity(int Id, List<LabelEntity>? Links);

[OrmEntity]
internal sealed partial record ShelfEntity(int Id, List<StickerEntity>? Labels);

[OrmEntity]
internal sealed partial record StickerEntity(int Id, int LABELSID);
