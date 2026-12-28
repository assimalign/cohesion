using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.AotSample;

/// <summary>
/// Saves and queries a shop on a real SQL engine, as a trimmed application does.
/// </summary>
internal static class Program
{
    private static readonly CustomerId _ada = new(new Guid("6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01"));
    private static readonly CustomerId _grace = new(new Guid("6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02"));

    private static int _failures;

    /// <summary>
    /// Saves entities, finds them again in several ways, changes them, and reports any difference.
    /// </summary>
    /// <returns>Zero on success or one when a check failed.</returns>
    public static async Task<int> Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        await using SqlDatabaseEngine engine = SqlDatabaseEngine.Create("shop", new SqlDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("shop");
        await using InMemoryConnectionListener listener = new();
        await using SqlDatabaseServer server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        await using SqlClient client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "shop", Principal = "sample", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory()
        });
        foreach (string statement in ShopContext.Script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await ReadAsync(client, statement);
        }

        await CheckNewEntitiesAsync(client);
        await CheckConditionsAsync(client);
        await CheckResultsAsync(client);
        await CheckRelatedEntitiesAsync(client);
        await CheckChangesAsync(client);
        await CheckRefusalsAsync(client);

        Console.WriteLine(_failures == 0 ? "Database.Sql.Orm NativeAOT: all checks passed." : $"Database.Sql.Orm NativeAOT: {_failures} check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task CheckNewEntitiesAsync(SqlClient client)
    {
        CategoryEntity reading = new Category(1, "Reading");
        CategoryEntity writing = new Category(2, "Writing");
        ProductEntity book = new() { Sku = "BOOK", Weight = 1.5, Sizes = ['S', 'L'], Ratings = [5, null], Levels = [CustomerLevel.Gold], Categories = [reading, writing] };
        ProductEntity pen = new() { Sku = "PEN", Weight = 0.1, Categories = [writing] };
        CustomerEntity ada = new()
        {
            Id = _ada,
            Name = "Ada",
            Email = "ada@example.org",
            Home = new Address("1 Main_St", "London"),
            Channels = Channels.Mail | Channels.Phone,
            Labels = ["first", "vip"],
            Profile = new ProfileEntity { Biography = "Wrote the first program.", BirthDate = new DateOnly(1815, 12, 10) },
            Orders =
            [
                new OrderEntity { Id = 10, Total = 20.5m, PlacedAt = new(2026, 1, 10, 8, 30, 0, TimeSpan.Zero), Delivery = TimeSpan.FromHours(30), Lines = [new(null, 1, 1, book), new(null, 2, 3, pen)] },
                new OrderEntity { Id = 11, Total = 5m, PlacedAt = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero) }
            ]
        };
        ada.Promote();

        await using ShopContext shop = new(client);
        shop.Customers.Add(ada);
        shop.Customers.Add(new CustomerEntity { Id = _grace, Name = "Grace", Orders = [new OrderEntity { Id = 12, Total = 99.99m }] });
        int saved = await shop.SaveChangesAsync();

        Check("save: new entities, and those that they lead to",
        [
            saved.ToString(),
            .. await ReadAsync(client, """SELECT "Name", "Email", "HomeStreet", "HomeCity", "Level", "Channels", CARDINALITY("Labels"), "Biography", "BirthDate" FROM "Customer" ORDER BY "Name" """),
            .. await ReadAsync(client, """SELECT o."Id", "Total", "PlacedAt", "Delivery", "Name" FROM "Order" o JOIN "Customer" c ON c."Id" = "CustomerId" ORDER BY o."Id" """),
            .. await ReadAsync(client, """SELECT "OrderId", "Number", "Quantity", "ProductSku" FROM "OrderLine" ORDER BY "OrderId", "Number" """),
            .. await ReadAsync(client, """SELECT p."Sku", "Weight", "Sizes"[2], "Ratings"[2], "Levels"[1], "Name" FROM "Product" p JOIN "CategoryProduct" ON "ProductSku" = "Sku" JOIN "Category" c ON c."Id" = "CategoriesId" ORDER BY 1, 6""")
        ],
        [
            "12",
            "Ada, ada@example.org, 1 Main_St, London, Gold, 3, 2, Wrote the first program., 12/10/1815",
            "Grace, NULL, NULL, NULL, Basic, 0, 0, NULL, NULL",
            "10, 20.50, 01/10/2026 08:30:00 +00:00, 1.06:00:00, Ada",
            "11, 5.00, 02/01/2026 12:00:00 +00:00, NULL, Ada",
            "12, 99.99, 01/01/0001 00:00:00 +00:00, NULL, Grace",
            "10, 1, 1, BOOK",
            "10, 2, 3, PEN",
            "BOOK, 1.5, L, NULL, Gold, Reading",
            "BOOK, 1.5, L, NULL, Gold, Writing",
            "PEN, 0.1, NULL, NULL, NULL, Writing",
        ]);
    }

    private static async Task CheckConditionsAsync(SqlClient client)
    {
        await using ShopContext shop = new(client);
        List<CustomerId> known = [_ada, new(Guid.Empty)];
        string[] names = ["Ada", "Alan"];
        CustomerLevel[] levels = [CustomerLevel.Gold];
        string street = "main_";

        Check("where: a condition on the customer, evaluated in SQL",
        [
            await FindAsync(c => c.Id == _ada),
            await FindAsync(c => c.Id != _ada),
            await FindAsync(c => known.Contains(c.Id)),
            await FindAsync(c => names.Contains(c.Name)),
            await FindAsync(c => names.Contains("Ada") || c.Name == "Grace"),
            await FindAsync(c => c.Level == levels.Max()),
            await FindAsync(c => levels.Contains(c.Level) && c.Level == CustomerLevel.Gold),
            await FindAsync(c => c.Channels.HasFlag(Channels.Phone) && (c.Channels & Channels.Mail) != 0),
            await FindAsync(c => c.Email!.Value == "ada@example.org"),
            await FindAsync(c => c.Home!.Street.Contains(street, StringComparison.OrdinalIgnoreCase) && c.Home.City!.StartsWith("Lon")),
            await FindAsync(c => c.Home == null || c.Name.Length > 4),
            await FindAsync(c => c.Profile!.BirthDate < new DateOnly(1900, 1, 1) && !string.IsNullOrWhiteSpace(c.Profile.Biography)),
            await FindAsync(c => c.Labels.Contains("vip")),
            await FindAsync(c => c.Orders!.Any(o => o.Total > 50)),
            await FindAsync(c => c.Orders!.Count(o => o.Lines!.Any(l => l.Product!.Weight < 1)) == 1),
            await FindAsync(c => c.Orders!.Sum(o => o.Total) > 25 && c.Orders!.Max(o => o.PlacedAt.Year) == 2026)
        ],
        [
            "Ada", "Grace", "Ada", "Ada", "Ada, Grace", "Ada", "Ada", "Ada", "Ada", "Ada", "Grace", "Ada", "Ada", "Grace", "Ada", "Ada"
        ]);

        async Task<string> FindAsync(Expression<Func<CustomerEntity, bool>> condition)
            => string.Join(", ", (await shop.Customers.Where(condition).OrderBy(c => c.Name).ToListAsync()).Select(customer => customer.Name));
    }

    private static async Task CheckResultsAsync(SqlClient client)
    {
        await using ShopContext shop = new(client);

        Check("select: records created from values, choices and calculations",
            (await shop.Orders.OrderBy(o => o.Id).Select(o => new OrderSummary(
                o.Id,
                o.Customer!.Name + " #" + o.Id,
                o.Total * 2,
                o.Delivery == null ? "open" : "sent",
                o.Delivery,
                o.Customer.Level,
                o.Customer.Profile!.BirthDate ?? DateOnly.MinValue,
                o.Customer.Home == null ? null : new Contact(o.Customer.Home.City, o.Customer.Email ?? "none"),
                new Size(o.Lines!.Count, o.Lines.Max(l => (double?)l.Product!.Weight) ?? 0))).ToListAsync()).Select(summary => summary.ToString()),
        [
            "OrderSummary { Id = 10, Title = Ada #10, Double = 41.00, State = sent, Delivery = 1.06:00:00, Level = Gold, Birth = 12/10/1815, Contact = Contact { City = London, Email = ada@example.org }, Size = Size { Lines = 2, Weight = 1.5 } }",
            "OrderSummary { Id = 11, Title = Ada #11, Double = 10.00, State = open, Delivery = , Level = Gold, Birth = 12/10/1815, Contact = Contact { City = London, Email = ada@example.org }, Size = Size { Lines = 0, Weight = 0 } }",
            "OrderSummary { Id = 12, Title = Grace #12, Double = 199.98, State = open, Delivery = , Level = Basic, Birth = 01/01/0001, Contact = , Size = Size { Lines = 0, Weight = 0 } }",
        ]);
        Check("select: single values",
        [
            string.Join(", ", await shop.Customers.OrderBy(c => c.Name).Select(c => c.Id).ToListAsync()),
            string.Join(", ", await shop.Customers.OrderBy(c => c.Name).Select(c => c.Email).ToListAsync()),
            string.Join(", ", await shop.Orders.OrderByDescending(o => o.Id).Skip(1).Take(2).Select(o => o.Delivery).ToListAsync()),
            string.Join(", ", await (from order in shop.Orders where order.Total > 1 orderby order.Total descending select order.Customer!.Name).ToListAsync()),
            string.Join(", ", await shop.Orders.OrderBy(o => o.Id).Select(o => (int)o.Total).ToListAsync()),
            string.Join(", ", await shop.Orders.OrderBy(o => o.Id).Select(o => (double?)o.Lines!.Max(l => l.Quantity)).ToListAsync()),
            string.Join(", ", await shop.Customers.OrderBy(c => c.Name).Select(c => (Email)c.Name).ToListAsync()),
            string.Join(", ", await shop.Categories.OrderBy(c => c.Name).Select(c => (Category)c).ToListAsync())
        ],
        [
            "CustomerId { Value = 6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01 }, CustomerId { Value = 6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02 }",
            "ada@example.org, ",
            ", 1.06:00:00",
            "Grace, Ada, Ada",
            "20, 5, 99",
            "3, , ",
            "Ada, Grace",
            "Category { Id = 1, Name = Reading }, Category { Id = 2, Name = Writing }",
        ]);
        Check("count: all results, a page of them, and whether there is one",
        [
            $"{await shop.Orders.CountAsync()} {await shop.Orders.OrderBy(o => o.Id).Skip(1).Take(5).CountAsync()}",
            $"{await shop.Orders.Where(o => o.Total > 50).AnyAsync()} {await shop.Orders.Where(o => o.Total > 500).AnyAsync()}"
        ],
        ["3 2", "True False"]);
    }

    private static async Task CheckRelatedEntitiesAsync(SqlClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity ada = (await shop.Customers
            .Where(c => c.Name == "Ada")
            .Include(c => c.Profile)
            .Include(c => c.Orders!.OrderByDescending(o => o.Id)).ThenInclude(o => o.Lines).ThenInclude(l => l.Product).ThenInclude(p => p.Categories)
            .FirstOrDefaultAsync())!;
        ProductEntity book = ada.Orders![1].Lines![0].Product!;

        Check("include: related entities, and the same object for the same row",
        [
            $"{ada.Name} {ada.Home} {ada.Level} {ada.Channels} {string.Join("/", ada.Labels)} {ada.Profile!.BirthDate:O}",
            string.Join(", ", ada.Orders.Select(order => $"{order.Id} {order.Total} {order.Delivery}")),
            string.Join(", ", ada.Orders[1].Lines!.Select(line => $"{line.Number} {line.Quantity} {line.Product!.Sku}")),
            $"{book.Weight} {string.Join("/", book.Sizes)} {string.Join("/", book.Ratings)} {book.Levels[0]} {string.Join("/", book.Categories!.Select(category => category.Name))}",
            $"{ada.Orders[0].Customer == ada} {ada == await shop.Customers.FindAsync([_ada])} {book == await shop.Products.FindAsync(["BOOK"])}"
        ],
        [
            "Ada Address { Street = 1 Main_St, City = London } Gold Mail, Phone first/vip 1815-12-10",
            "11 5.00 , 10 20.50 1.06:00:00",
            "1 1 BOOK, 2 3 PEN",
            "1.5 S/L 5/ Gold Reading/Writing",
            "True True True",
        ]);
    }

    private static async Task CheckChangesAsync(SqlClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity ada = (await shop.Customers.Include(c => c.Profile).Include(c => c.Orders!.OrderBy(o => o.Id)).ThenInclude(o => o.Lines).Where(c => c.Id == _ada).FirstOrDefaultAsync())!;
        CustomerEntity grace = (await shop.Customers.FindAsync([_grace]))!;
        ProductEntity book = (await shop.Products.Include(p => p.Categories).Where(p => p.Sku == "BOOK").FirstOrDefaultAsync())!;

        ada.Name = "Ada Lovelace";
        ada.Email = null;
        ada.Home = new Address("2 Main St", null);
        ada.Labels.Add("changed");
        ada.Profile!.Biography = null;
        ada.Orders![1].Customer = grace;
        ada.Orders[0].Lines!.RemoveAt(1);
        ada.Orders[0].Lines!.Add(new OrderLineEntity(null, 3, 7, book));
        book.Categories!.RemoveAt(0);
        shop.Orders.Remove((await shop.Orders.FindAsync([12]))!);
        int saved = await shop.SaveChangesAsync();
        int again = await shop.SaveChangesAsync();

        Check("save: what changed in loaded entities",
        [
            $"{saved} {again}",
            .. await ReadAsync(client, """SELECT "Name", "Email", "HomeStreet", "HomeCity", "Labels"[3], "Biography", "BirthDate" FROM "Customer" ORDER BY "Name" """),
            .. await ReadAsync(client, """SELECT o."Id", "Name" FROM "Order" o JOIN "Customer" c ON c."Id" = "CustomerId" ORDER BY o."Id" """),
            .. await ReadAsync(client, """SELECT "OrderId", "Number", "Quantity", "ProductSku" FROM "OrderLine" ORDER BY "OrderId", "Number" """),
            .. await ReadAsync(client, """SELECT * FROM "CategoryProduct" ORDER BY 1, 2""")
        ],
        [
            "7 0",
            "Ada Lovelace, NULL, 2 Main St, NULL, changed, NULL, 12/10/1815",
            "Grace, NULL, NULL, NULL, NULL, NULL, NULL",
            "10, Ada Lovelace",
            "11, Grace",
            "10, 1, 1, BOOK",
            "10, 3, 7, BOOK",
            "BOOK, 2",
            "PEN, 2",
        ]);
    }

    // The messages come from the resources of the assembly, and they name classes and expressions.
    private static async Task CheckRefusalsAsync(SqlClient client)
    {
        await using ShopContext shop = new(client);
        shop.Categories.Add(new Category(1, "Again"));
        Check("refused: a key that is taken", [await RefuseAsync(async () => await shop.SaveChangesAsync())],
            ["AlreadyExists: CategoryEntity cannot be saved, because its key, or another value that only one row can have, is taken."]);
        await using ShopContext first = new(client);
        await using ShopContext second = new(client);
        ProductEntity pen = new() { Sku = "PEN", Weight = 0.2, Version = 1 };
        first.Products.Update(pen);
        await first.SaveChangesAsync();
        second.Products.Update(new ProductEntity { Sku = "PEN", Weight = 0.3, Version = 1 });
        Check("refused: a change of a product that another save changed first", [$"{pen.Version}", await RefuseAsync(async () => await second.SaveChangesAsync())],
            ["2", "Outdated: ProductEntity cannot be saved, because its row changed after this version of it was read. Read it again before saving."]);
        Check("refused: a function that SQL does not have", [await RefuseAsync(async () => await shop.Customers.Where(c => c.Name.Normalize() == "Ada").ToListAsync())],
            ["SQL cannot evaluate entity.Name.Normalize(). Load the entities first, and evaluate it on the results."]);
        Check("refused: a missing value for a type without null", [await RefuseAsync(async () => await shop.Orders.Select(o => o.Delivery!.Value).ToListAsync())],
            ["entity.Delivery.Value has no value in a result, and its type does not allow null. Select it as a type that does."]);
    }

    private static async Task<string> RefuseAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "nothing was refused";
        }
        catch (OrmException error)
        {
            return $"{error.Code}: {error.Message}";
        }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException)
        {
            return error.Message;
        }
    }

    private static async Task<IEnumerable<string>> ReadAsync(SqlClient client, string statement)
    {
        await using SqlConnection connection = await client.ConnectAsync();
        SqlResultSet rows = await connection.QueryAsync(new SqlCommand(statement));
        return [.. rows.Select(row => string.Join(", ", Enumerable.Range(0, row.FieldCount).Select(i => $"{row[i] ?? "NULL"}")))];
    }

    private static void Check(string name, IEnumerable<string> actual, IReadOnlyList<string> expected)
    {
        string[] lines = [.. actual];
        bool passed = lines.SequenceEqual(expected);
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed)
        {
            _failures++;
            foreach (string line in lines)
            {
                Console.WriteLine("     " + line);
            }
        }
    }
}
