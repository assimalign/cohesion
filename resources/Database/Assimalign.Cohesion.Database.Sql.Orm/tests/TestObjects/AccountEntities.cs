using System;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal sealed record PersonName(string First, string Last);

// Two classes for one table: the profile is a one-to-one relationship, and it is read only when a query includes it.
[OrmEntity]
internal partial class AccountEntity
{
    public Guid Id { get; set; }

    public PersonName Name { get; set; } = new(string.Empty, string.Empty);

    public AccountProfileEntity? Profile { get; set; }
}

[OrmEntity]
internal sealed partial class BusinessAccountEntity : AccountEntity
{
    public string? Company { get; set; }
}

[OrmEntity]
internal partial class AccountProfileEntity
{
    public Guid Id { get; set; }

    public string? Biography { get; set; }

    public AccountEntity? Account { get; set; }
}

[OrmEntity]
internal sealed partial class BusinessProfileEntity : AccountProfileEntity;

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

internal enum InvoiceState
{
    Issued
}

internal enum PaymentState
{
    Received
}

[OrmEntity]
internal sealed partial record BillEntity(int Id, InvoiceState State);

[OrmEntity]
internal sealed partial record PaymentEntity(int Id, PaymentState State);

[OrmEntity]
internal sealed partial record TransactionEntity(int Id, int Code, string Name);
