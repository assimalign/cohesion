# Assimalign.Cohesion.Database.Sql.Schema — Overview

Use `SqlSchema.Compile("shop", database => { ... })` for a compiled document.
For a reusable declaration, pass the same arguments to `SqlSchema.Create` and call
`Compile()` on the result. The first argument names the database. Put the following
calls inside that callback, or inside the database callback when using the
[migrations add-on](../../Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md).

```csharp
database.Domain("price").DecimalType(12, 2);
database.Schema("Sales", schema =>
{
    schema.Table("Orders", table =>
    {
        table.Column("Id").UuidType().NotNull();
        table.Column("Total").CustomType("price").Default(0m);
        table.Column("CustomerId").UuidType().NotNull();
        table.Constraint("PK_Orders").PrimaryKey("Id");
        table.Constraint("CK_Total").Check("Total >= 0");
        table.Constraint("FK_Customer").ForeignKey("CustomerId")
            .References("Customers", "Id")
            .OnDelete(CompiledSchemaReferentialAction.Restrict);
        table.Index("IX_Customer").BTree("CustomerId").Include("Total");
    });
    schema.Table("Customers", table =>
    {
        table.Column("Id").UuidType();
        table.Column("Email").VarcharType(320).NotNull();
        table.Constraint("PK_Customers").PrimaryKey("Id");
        table.Constraint("UQ_Email").Unique("Email");
    });
});
database.Schema(schema => schema.Table("Notes", table =>
{
    table.Column("OrderId").UuidType();
    table.Column("Note").TextType();
    table.Index("IX_Notes_Search").FullText("Note");
    table.Constraint("FK_Order").ForeignKey("OrderId").References("Sales", "Orders", "Id");
}));
```

Each schema has one callback. Omitting its name selects `dbo`. A named schema
can be empty. Names compare without case within their scope. A reference defaults
to its own table's schema. Use a third argument for a target in another schema.

Choose an index method after `Index(name)`. A B-tree can use `Unique()`,
`Include(...)` and `Where(sql)`. Use `Descending`, `NullsFirst` or `NullsLast`
with key names or omit the names to order every key. A full-text index searches
character strings. It uses `english` by default. Pass `"simple"` and an array
of column names to select the other analyzer.

Choose the column type using a verb. `BooleanType`, `TinyintType`, `SmallintType`,
`IntType`, `BigintType`, `RealType`, `DoubleType` and `DecimalType` cover numbers
and booleans. Decimal precision and scale are optional, with scale zero when only
precision is supplied. `CharType`, `VarcharType` and `VarbinaryType` take lengths.
Use `TextType` or `BlobType` for unbounded data. Other choices are `DateType`,
`TimeType`, `TimestampType`, `TimestamptzType`, `IntervalType`, `UuidType`,
`JsonType`, `JsonbType` and `CustomType(name)`. A custom type names a domain or
enum. The database can register one externally.

A column permits nulls unless marked `NotNull()` or used in a primary key.
`Default(value)` renders a literal during compilation. `DefaultSql("42")`
supplies literal SQL directly. Use just one default per column.
`SqlSchemaValidationException.Errors` identifies invalid declarations by path.

The [planner](DESIGN.md#planning-a-forward-only-script) orders statements for a
transition. Moving a table between schemas drops the source and creates a new
table, losing the rows. A drop needs `database.AllowDestructiveChanges()` on
the desired declaration. Back up and migrate the data separately.


## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Shared modules

The schema compiler owns literal rendering and links type resolution from
Sql.Language. The SDK calls this compiler to produce the same document and hash.

## Debugger inspection

Concrete source types with explicit nonpublic instance state use a private nested DebugView
and debugger display/proxy attributes. The view is the last member in the same type file and
exposes only reviewed public/protected state through read-only properties. Exception and
EventSource types remain excluded. A type with no state to filter keeps its normal member view;
a type whose base supplies both debugger attributes inherits that view.

Inspection does not perform I/O, take lifecycle locks, mutate state, invoke application callbacks,
or materialize lazy results. The additions are debugger metadata and nested helper types; existing
instance fields, runtime operations, error identities, data formats and protocol contracts do
not change. SDK source is outside this rule's scope.

Compiled-schema views expose already constructed declaration metadata. CanonicalDocument
and Hash are omitted: those getters serialize/hash lazily and update computation counters.
Inspection does not call Compile, evaluate a schema callback, or expose private builder records.
