using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm.AotSample;

/// <summary>
/// Saves and queries a shop on a real Documents engine, as a trimmed application does.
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
        await using DocumentDatabaseEngine engine = DocumentDatabaseEngine.Create("shop", new DocumentDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("shop");
        await using InMemoryConnectionListener listener = new();
        await using DocumentDatabaseServer server = DocumentDatabaseServer.Create(engine, new DocumentDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        await using DocumentClient client = DocumentClient.Create(new DocumentClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "shop", Principal = "sample", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory()
        });
        await using (DocumentConnection connection = await client.ConnectAsync())
        {
            foreach (string collection in new[] { "customers", "profiles", "orders", "orderLines", "products", "categories", "notes" })
            {
                await connection.CreateCollectionAsync(collection);
            }
        }

        await CheckNewEntitiesAsync(client);
        await CheckConditionsAsync(client);
        await CheckResultsAsync(client);
        await CheckRelatedEntitiesAsync(client);
        await CheckChangesAsync(client);
        await CheckRefusalsAsync(client);

        Console.WriteLine(_failures == 0 ? "Database.Documents.Orm NativeAOT: all checks passed." : $"Database.Documents.Orm NativeAOT: {_failures} check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task CheckNewEntitiesAsync(DocumentClient client)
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
            ],
            Notes = [new MailNoteEntity { Id = 1, Subject = "Hello" }, new CallNoteEntity { Id = 2, Duration = TimeSpan.FromMinutes(3) }]
        };
        ada.Promote();

        await using ShopContext shop = new(client);
        shop.Customers.Add(ada);
        shop.Customers.Add(new CustomerEntity { Id = _grace, Name = "Grace", Orders = [new OrderEntity { Id = 12, Total = 99.99m }] });
        int saved = await shop.SaveChangesAsync();

        Check("save: new entities, and those that they lead to",
        [
            saved.ToString(),
            .. await ReadAsync(client, "customers", "name"),
            .. await ReadAsync(client, "profiles", "id"),
            .. await ReadAsync(client, "orders", "id"),
            .. await ReadAsync(client, "orderLines", "number"),
            .. await ReadAsync(client, "products", "sku"),
            .. await ReadAsync(client, "notes", "id")
        ],
        [
            "14",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","name":"Ada","email":"ada@example.org","home":{"street":"1 Main_St","city":"London"},"level":1,"channels":3,"labels":["first","vip"]}""",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02","name":"Grace","level":0,"channels":0,"labels":[]}""",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","biography":"Wrote the first program.","birthDate":"1815-12-10"}""",
            """{"id":10,"total":20.5,"placedAt":"2026-01-10T08:30:00.0000000Z","delivery":1080000000000,"customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01"}""",
            """{"id":11,"total":5,"placedAt":"2026-02-01T12:00:00.0000000Z","customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01"}""",
            """{"id":12,"total":99.99,"placedAt":"0001-01-01T00:00:00.0000000Z","customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02"}""",
            """{"number":1,"quantity":1,"orderId":"10","productId":"BOOK"}""",
            """{"number":2,"quantity":3,"orderId":"10","productId":"PEN"}""",
            """{"sku":"BOOK","weight":1.5,"sizes":["S","L"],"ratings":[5,null],"levels":[1],"version":1,"categories":["1","2"]}""",
            """{"sku":"PEN","weight":0.1,"sizes":[],"ratings":[],"levels":[],"version":1,"categories":["2"]}""",
            """{"id":1,"subject":"Hello","customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","kind":"mail"}""",
            """{"id":2,"duration":1800000000,"customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","kind":"call"}"""
        ]);
    }

    private static async Task CheckConditionsAsync(DocumentClient client)
    {
        await using ShopContext shop = new(client);
        List<CustomerId> known = [_ada, new(Guid.Empty)];
        string[] names = ["Ada", "Alan"];
        CustomerLevel[] levels = [CustomerLevel.Gold];
        string street = "main_";

        Check("where: a condition on the customer, evaluated in OQL",
        [
            await FindAsync(c => c.Id == _ada),
            await FindAsync(c => c.Id != _ada),
            await FindAsync(c => known.Contains(c.Id)),
            await FindAsync(c => names.Contains(c.Name)),
            await FindAsync(c => names.Contains("Ada") || c.Name == "Grace"),
            await FindAsync(c => c.Level == levels.Max()),
            await FindAsync(c => levels.Contains(c.Level) && c.Level > CustomerLevel.Basic),
            await FindAsync(c => c.Email!.Value == "ada@example.org"),
            await FindAsync(c => c.Home!.Street.Contains(street, StringComparison.OrdinalIgnoreCase) && c.Home.City!.StartsWith("Lon")),
            await FindAsync(c => c.Home == null || c.Name.Length > 4),
            await FindAsync(c => c.Profile!.BirthDate < new DateOnly(1900, 1, 1) && !string.IsNullOrWhiteSpace(c.Profile.Biography)),
            await FindAsync(c => c.Labels.Contains("vip")),
            await FindAsync(c => c.Orders!.Any(o => o.Total > 50)),
            await FindAsync(c => c.Orders!.Sum(o => o.Total) > 25 && c.Orders!.Max(o => o.PlacedAt.Year) == 2026),
            await FindAsync(c => c.Notes!.Count == 2)
        ],
        [
            "Ada", "Grace", "Ada", "Ada", "Ada, Grace", "Ada", "Ada", "Ada", "Ada", "Grace", "Ada", "Ada", "Grace", "Ada", "Ada"
        ]);

        async Task<string> FindAsync(Expression<Func<CustomerEntity, bool>> condition)
            => string.Join(", ", (await shop.Customers.Where(condition).OrderBy(c => c.Name).ToListAsync()).Select(customer => customer.Name));
    }

    private static async Task CheckResultsAsync(DocumentClient client)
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
            "OrderSummary { Id = 10, Title = Ada #10, Double = 41.0, State = sent, Delivery = 1.06:00:00, Level = Gold, Birth = 12/10/1815, Contact = Contact { City = London, Email = ada@example.org }, Size = Size { Lines = 2, Weight = 1.5 } }",
            "OrderSummary { Id = 11, Title = Ada #11, Double = 10, State = open, Delivery = , Level = Gold, Birth = 12/10/1815, Contact = Contact { City = London, Email = ada@example.org }, Size = Size { Lines = 0, Weight = 0 } }",
            "OrderSummary { Id = 12, Title = Grace #12, Double = 199.98, State = open, Delivery = , Level = Basic, Birth = 01/01/0001, Contact = , Size = Size { Lines = 0, Weight = 0 } }"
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
            "Category { Id = 1, Name = Reading }, Category { Id = 2, Name = Writing }"
        ]);
        Check("count: all results, a page of them, and whether there is one",
        [
            $"{await shop.Orders.CountAsync()} {await shop.Orders.OrderBy(o => o.Id).Skip(1).Take(5).CountAsync()}",
            $"{await shop.Orders.Where(o => o.Total > 50).AnyAsync()} {await shop.Orders.Where(o => o.Total > 500).AnyAsync()}"
        ],
        ["3 2", "True False"]);
    }

    private static async Task CheckRelatedEntitiesAsync(DocumentClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity ada = (await shop.Customers
            .Where(c => c.Name == "Ada")
            .Include(c => c.Profile)
            .Include(c => c.Notes!.OrderBy(n => n.Id))
            .Include(c => c.Orders!.OrderByDescending(o => o.Id)).ThenInclude(o => o.Lines!.OrderBy(l => l.Number)).ThenInclude(l => l.Product).ThenInclude(p => p.Categories)
            .FirstOrDefaultAsync())!;
        ProductEntity book = ada.Orders![1].Lines![0].Product!;

        Check("include: related entities, and the same object for the same document",
        [
            $"{ada.Name} {ada.Home} {ada.Level} {ada.Channels} {string.Join("/", ada.Labels)} {ada.Profile!.BirthDate:O}",
            string.Join(", ", ada.Orders.Select(order => $"{order.Id} {order.Total} {order.PlacedAt:O} {order.Delivery}")),
            string.Join(", ", ada.Orders[1].Lines!.Select(line => $"{line.Number} {line.Quantity} {line.Product!.Sku}")),
            string.Join(", ", ada.Notes!.Select(note => note is MailNoteEntity mail ? mail.Subject : $"{((CallNoteEntity)note).Duration}")),
            $"{book.Weight} {string.Join("/", book.Sizes)} {string.Join("/", book.Ratings)} {book.Levels[0]} {string.Join("/", book.Categories!.Select(category => category.Name).Order())}",
            $"{ada.Orders[0].Customer == ada} {ada == await shop.Customers.FindAsync([_ada])} {book == await shop.Products.FindAsync(["BOOK"])}"
        ],
        [
            "Ada Address { Street = 1 Main_St, City = London } Gold Mail, Phone first/vip 1815-12-10",
            "11 5 2026-02-01T12:00:00.0000000+00:00 , 10 20.5 2026-01-10T08:30:00.0000000+00:00 1.06:00:00",
            "1 1 BOOK, 2 3 PEN",
            "Hello, 00:03:00",
            "1.5 S/L 5/ Gold Reading/Writing",
            "True True True"
        ]);
    }

    private static async Task CheckChangesAsync(DocumentClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity ada = (await shop.Customers.Include(c => c.Profile).Include(c => c.Orders!.OrderBy(o => o.Id)).ThenInclude(o => o.Lines!.OrderBy(l => l.Number))
            .Where(c => c.Id == _ada).FirstOrDefaultAsync())!;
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
        grace.Home = new Address("3 Navy Rd", null);
        book.Categories!.RemoveAll(category => category.Id == 1);
        shop.Orders.Remove((await shop.Orders.FindAsync([12]))!);
        shop.Notes.Update(new CallNoteEntity { Id = 2, Duration = TimeSpan.FromMinutes(4) });
        int saved = await shop.SaveChangesAsync();
        int again = await shop.SaveChangesAsync();

        Check("save: what changed in loaded entities",
        [
            $"{saved} {again}",
            .. await ReadAsync(client, "customers", "name"),
            .. await ReadAsync(client, "profiles", "id"),
            .. await ReadAsync(client, "orders", "id"),
            .. await ReadAsync(client, "orderLines", "number"),
            .. await ReadAsync(client, "products", "sku"),
            .. await ReadAsync(client, "notes", "id")
        ],
        [
            "9 0",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","name":"Ada Lovelace","home":{"street":"2 Main St"},"level":1,"channels":3,"labels":["first","vip","changed"]}""",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02","name":"Grace","level":0,"channels":0,"labels":[],"home":{"street":"3 Navy Rd"}}""",
            """{"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","birthDate":"1815-12-10"}""",
            """{"id":10,"total":20.5,"placedAt":"2026-01-10T08:30:00.0000000Z","delivery":1080000000000,"customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01"}""",
            """{"id":11,"total":5,"placedAt":"2026-02-01T12:00:00.0000000Z","customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02"}""",
            """{"number":1,"quantity":1,"orderId":"10","productId":"BOOK"}""",
            """{"number":3,"quantity":7,"orderId":"10","productId":"BOOK"}""",
            """{"sku":"BOOK","weight":1.5,"sizes":["S","L"],"ratings":[5,null],"levels":[1],"version":1,"categories":["2"]}""",
            """{"sku":"PEN","weight":0.1,"sizes":[],"ratings":[],"levels":[],"version":1,"categories":["2"]}""",
            """{"id":1,"subject":"Hello","customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","kind":"mail"}""",
            """{"id":2,"duration":2400000000,"customerId":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","kind":"call"}"""
        ]);
    }

    // The messages come from the resources of the assembly, and they name classes and expressions.
    private static async Task CheckRefusalsAsync(DocumentClient client)
    {
        await using ShopContext shop = new(client);
        shop.Categories.Add(new Category(1, "Again"));
        Check("refused: a key that is taken", [await RefuseAsync(async () => await shop.SaveChangesAsync())],
            ["AlreadyExists: CategoryEntity cannot be saved, because its key, or another value that only one document can have, is taken."]);
        await using ShopContext first = new(client);
        await using ShopContext second = new(client);
        ProductEntity pen = new() { Sku = "PEN", Weight = 0.2, Version = 1 };
        first.Products.Update(pen);
        await first.SaveChangesAsync();
        second.Products.Update(new ProductEntity { Sku = "PEN", Weight = 0.3, Version = 1 });
        Check("refused: a change of a product that another save changed first", [$"{pen.Version}", await RefuseAsync(async () => await second.SaveChangesAsync())],
            ["2", "Outdated: ProductEntity cannot be saved, because its document changed after this version of it was read. Read it again before saving."]);
        await using ShopContext other = new(client);
        other.Products.Add(new ProductEntity { Sku = "DUST", Weight = 1e-30 });
        Check("refused: a number that a document cannot have", [await RefuseAsync(async () => await other.SaveChangesAsync())],
            ["ProductEntity.Weight has a value that cannot be stored. 1E-30 is a number that a document cannot have. Its numbers are decimal: they have at most 28 decimal places, and none is larger than about 7.9E+28."]);
        Check("refused: a function that OQL does not have", [await RefuseAsync(async () => await shop.Customers.Where(c => c.Name.Normalize() == "Ada").ToListAsync())],
            ["OQL cannot evaluate entity.Name.Normalize(). Load the entities first, and evaluate it on the results."]);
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

    private static async Task<IEnumerable<string>> ReadAsync(DocumentClient client, string collection, string order)
    {
        await using DocumentConnection connection = await client.ConnectAsync();
        DocumentResultSet rows = await connection.QueryAsync($"SELECT RAW d FROM {collection} AS d ORDER BY d.{order}");
        return [.. rows.Documents.Select(document => document.GetRawText())];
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
