using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal sealed partial record SKUEntity(int Id);

[OrmEntity]
internal sealed partial record VMEntity(int Id);

[OrmEntity]
internal sealed partial record OSEntity(int Id);

[OrmEntity]
internal sealed partial record BranchEntity(int BranchId, int? ParentId, BranchEntity? Parent, List<BranchEntity>? Children);

[OrmEntity]
internal sealed partial record SectionEntity(int SectionId, List<SectionEntity>? Children);

[OrmEntity]
internal sealed partial record BlogEntity(UserId Id);

[OrmEntity]
internal sealed partial record EntryEntity(int Id, Guid BlogId, BlogEntity? Blog);

[OrmEntity]
internal sealed partial record NoteEntity(int Id, string BlogId, BlogEntity? Blog);

[OrmEntity]
internal sealed partial record PageEntity(int Id, int ParentId, int ParentCategoryID, CategoryEntity? Parent);

[OrmEntity]
internal sealed partial record ParcelEntity(string ParcelNumber, List<SealEntity>? Seals, List<StampEntity>? Stamps);

[OrmEntity]
internal sealed partial record SealEntity(int Id, string ParcelNumber);

[OrmEntity]
internal sealed partial record StampEntity(int Id, string ParcelNumber, ParcelEntity? Parcel);

[OrmEntity]
internal sealed partial record ClientEntity(long Number);

[OrmEntity]
internal sealed partial record VisitEntity(int Id, int ClientNumber, ClientEntity? Client);

[OrmEntity]
internal sealed partial record CallEntity(int Id, int ClientId, ClientEntity? Client);

[OrmEntity]
internal sealed partial record BookingEntity(int Id, int ClientNumber, long ClientId, ClientEntity? Client);

[OrmEntity]
internal sealed partial record DeliveryEntity(int Id, int ClientId, ClientEntity? Recipient);
