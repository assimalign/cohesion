using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

[OrmEntity]
internal sealed partial record ProfileEntity(BlogEntity? Blog);

[OrmEntity]
internal sealed partial record ReviewEntity(int Id, UserId OwnerId, ProfileEntity? Owner);

[OrmEntity]
internal sealed partial record LibraryEntity(int Id, string Title, int[] CategoriesId, List<CategoryEntity>? Categories);

[OrmEntity]
internal sealed partial record ReaderEntity(int Id, UserInfo Info, BlogEntity? Blog);

[OrmEntity]
internal sealed partial record SpouseEntity(int Id, int PartnerId, SpouseEntity? Partner, SpouseEntity? Other);

[OrmEntity]
internal sealed partial record BorrowerEntity(UserInfo Info);

[OrmEntity]
internal sealed partial record LoanEntity(string BorrowerInfoSurname, BorrowerEntity? Borrower);

[OrmEntity]
internal sealed partial record AlbumEntity(int Id, List<TrackEntity>? Tracks);

[OrmEntity]
internal sealed partial record TrackEntity(int Id, UserInfo Info);

[OrmEntity]
internal sealed partial record CourseEntity(UserId Id);

[OrmEntity]
internal sealed partial record StudentEntity(int Id, List<string>? CourseIds, byte[]? Photo,
    List<UserId?>? Keys, System.Guid[]? Values, List<CourseEntity>? Courses);
