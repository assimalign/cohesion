using System;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal sealed record PersonName(string First, string Last);

// Two classes for one table: the profile is a one-to-one relationship, and it is read only when a query includes it.
[OrmEntity]
internal sealed partial class AccountEntity
{
    public Guid Id { get; set; }

    public PersonName Name { get; set; } = new(string.Empty, string.Empty);

    public AccountProfileEntity? Profile { get; set; }
}

[OrmEntity]
internal sealed partial class AccountProfileEntity
{
    public Guid Id { get; set; }

    public string? Biography { get; set; }

    public AccountEntity? Account { get; set; }
}

[OrmEntity]
internal sealed partial record AccountSettingsEntity(Guid Id, AccountEntity? Account);

// The foreign key is also a property of the class.
[OrmEntity]
internal sealed partial class InvoiceEntity
{
    public Guid Id { get; set; }

    public Guid AccountId { get; set; }

    public AccountEntity? Account { get; set; }
}
