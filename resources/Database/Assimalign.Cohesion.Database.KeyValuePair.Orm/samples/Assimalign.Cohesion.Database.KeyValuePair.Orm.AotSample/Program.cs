using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample;

/// <summary>
/// Saves and finds the customers of a shop on a real Key-Value engine, as a trimmed application does.
/// </summary>
internal static class Program
{
    private static readonly CustomerId _ada = new(new Guid("6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01"));
    private static readonly CustomerId _grace = new(new Guid("6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02"));
    private static readonly DateOnly _day = new(2026, 1, 10);

    private static int _failures;

    /// <summary>
    /// Saves entities, finds them again, changes them, and reports any difference.
    /// </summary>
    /// <returns>Zero on success or one when a check failed.</returns>
    public static async Task<int> Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        await using KeyValueDatabaseEngine engine = KeyValueDatabaseEngine.Create("shop", new KeyValueDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("shop");
        await using InMemoryConnectionListener listener = new();
        await using KeyValueDatabaseServer server = KeyValueDatabaseServer.Create(engine, new KeyValueDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        await using KeyValueClient client = KeyValueClient.Create(new KeyValueClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "shop", Principal = "sample", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory()
        });

        await CheckNewEntitiesAsync(client);
        await CheckFoundEntitiesAsync(client);
        await CheckChangesAsync(client);
        await CheckRefusalsAsync(client);

        Console.WriteLine(_failures == 0 ? "Database.KeyValuePair.Orm NativeAOT: all checks passed." : $"Database.KeyValuePair.Orm NativeAOT: {_failures} check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task CheckNewEntitiesAsync(KeyValueClient client)
    {
        CustomerEntity ada = new()
        {
            Id = _ada,
            Name = "Ada",
            Email = "ada@example.org",
            Home = new Address("1 Main_St", "London"),
            Channels = Channels.Mail | Channels.Phone,
            Labels = ["first", "vip"],
            Profile = new ProfileEntity { Biography = "Wrote the first program.", BirthDate = new DateOnly(1815, 12, 10), Photo = [1, 2, 255] },
            Carts =
            [
                new CartEntity { Day = _day, Number = 1, Discount = 2.50m, Reserved = TimeSpan.FromHours(30), Items = [new(null, "PEN", 3, 0.1), new(null, "BOOK/2", 1, 1.5)] },
                new CartEntity { Day = _day, Number = 2 }
            ]
        };
        ada.Promote();

        await using ShopContext shop = new(client);
        Check("model: a key and the values for each class", shop.Model.ToString()!.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0),
        [
            "customers/{id} = { id, name, email, homeStreet, homeCity, level, channels, labels, version }",
            "customers/{id}/profile = { biography, birthDate, photo }",
            "customers/{id}/carts/{day}/{number} = { day, number, discount, reserved }",
            "customers/{id}/carts/{day}/{number}/items/{sku} = { sku, quantity, weight }",
            "categories/{id} = { id, name }"
        ]);

        shop.Customers.Add(ada);
        shop.Customers.Add(new CustomerEntity { Id = _grace, Name = "Grace" });
        shop.Categories.Add(new Category(1, "Reading"));
        int saved = await shop.SaveChangesAsync();

        Check("save: new entities, and those under them", [saved.ToString(), .. await ReadAsync(client)],
        [
            "8",
            """categories/1 {"id":1,"name":"Reading"}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01 {"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","name":"Ada","email":"ada@example.org","homeStreet":"1 Main_St","homeCity":"London","level":1,"channels":3,"labels":["first","vip"],"version":1}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1 {"day":"2026-01-10","number":1,"discount":2.50,"reserved":1080000000000}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1/items/BOOK~12 {"sku":"BOOK/2","quantity":1,"weight":1.5}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1/items/PEN {"sku":"PEN","quantity":3,"weight":0.1}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/2 {"day":"2026-01-10","number":2}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/profile {"biography":"Wrote the first program.","birthDate":"1815-12-10","photo":"AQL/"}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02 {"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02","name":"Grace","level":0,"channels":0,"labels":[],"version":1}"""
        ]);
    }

    private static async Task CheckFoundEntitiesAsync(KeyValueClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity grace = (await shop.Customers.FindAsync([_grace]))!;
        CustomerEntity ada = (await shop.Customers.FindWithChildrenAsync([_ada]))!;
        CartEntity cart = ada.Carts![0];

        Check("find: an entity, and everything under it",
        [
            $"{grace.Name} {grace.Email} {grace.Home} {grace.Level} {grace.Labels.Count} {grace.Carts is null}",
            $"{ada.Name} {ada.Email} {ada.Home} {ada.Level} {ada.Channels} {string.Join("/", ada.Labels)}",
            $"{ada.Profile!.Biography} {ada.Profile.BirthDate:O} {Convert.ToHexString(ada.Profile.Photo)}",
            string.Join(", ", ada.Carts.Select(c => $"{c.Day:O} {c.Number} {c.Discount} {c.Reserved} {c.Items!.Count}")),
            string.Join(", ", cart.Items!.Select(item => $"{item.Sku} {item.Quantity} {item.Weight}"))
        ],
        [
            "Grace   Basic 0 True",
            "Ada ada@example.org Address { Street = 1 Main_St, City = London } Gold Mail, Phone first/vip",
            "Wrote the first program. 1815-12-10 0102FF",
            "2026-01-10 1 2.50 1.06:00:00 2, 2026-01-10 2   0",
            "BOOK/2 1 1.5, PEN 3 0.1"
        ]);
        Check("find: the same object for the same entry",
        [
            $"{cart.Customer == ada} {ada.Profile.Customer == ada} {cart.Items![0].Cart == cart}",
            $"{ada == await shop.Customers.FindAsync([_ada])} {ada.Profile == await shop.Profiles.FindAsync([_ada])}",
            $"{cart == await shop.Carts.FindAsync([_ada, _day, 1])} {cart.Items[0] == await shop.Items.FindAsync([new object[] { _ada, _day, 1 }, "BOOK/2"])}",
            $"{await shop.Customers.FindAsync([new CustomerId(Guid.Empty)]) is null} {(Category)(await shop.Categories.FindAsync([1]))!}"
        ],
        ["True True True", "True True", "True True", "True Category { Id = 1, Name = Reading }"]);
    }

    private static async Task CheckChangesAsync(KeyValueClient client)
    {
        await using ShopContext shop = new(client);
        CustomerEntity ada = (await shop.Customers.FindWithChildrenAsync([_ada]))!;
        ada.Name = "Ada Lovelace";
        ada.Email = null;
        ada.Home = new Address("2 Main St", null);
        ada.Labels.Add("changed");
        ada.Profile = null;
        ada.Carts![0].Items!.RemoveAt(1);
        ada.Carts[0].Items!.Add(new CartItemEntity(null, "MUG", 7, 0.4));
        shop.Carts.Remove(ada.Carts[1]);
        shop.Carts.Add(new CartEntity { Day = _day, Number = 3, Customer = new CustomerEntity { Id = new(Guid.Empty), Name = "Linus" } });
        shop.Categories.Update(new Category(1, "Books"));
        int saved = await shop.SaveChangesAsync();
        int again = await shop.SaveChangesAsync();

        Check("save: what changed in loaded entities", [$"{saved} {again}", .. await ReadAsync(client)],
        [
            "8 0",
            """categories/1 {"id":1,"name":"Books"}""",
            """customers/00000000-0000-0000-0000-000000000000 {"id":"00000000-0000-0000-0000-000000000000","name":"Linus","level":0,"channels":0,"labels":[],"version":1}""",
            """customers/00000000-0000-0000-0000-000000000000/carts/2026-01-10/3 {"day":"2026-01-10","number":3}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01 {"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01","name":"Ada Lovelace","homeStreet":"2 Main St","level":1,"channels":3,"labels":["first","vip","changed"],"version":2}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1 {"day":"2026-01-10","number":1,"discount":2.50,"reserved":1080000000000}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1/items/BOOK~12 {"sku":"BOOK/2","quantity":1,"weight":1.5}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a01/carts/2026-01-10/1/items/MUG {"sku":"MUG","quantity":7,"weight":0.4}""",
            """customers/6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02 {"id":"6b0a4d8e-5a0b-4f0e-9d49-2f1f5c1f3a02","name":"Grace","level":0,"channels":0,"labels":[],"version":1}"""
        ]);
    }

    // The messages come from the resources of the assembly, and they name classes and properties.
    private static async Task CheckRefusalsAsync(KeyValueClient client)
    {
        Check("refused: saves that the entries do not allow",
        [
            await RefuseAsync(client, shop => shop.Categories.Add(new Category(1, "Again"))),
            await RefuseAsync(client, shop => shop.Customers.Remove(new CustomerEntity { Id = _ada, Version = 2 })),
            await RefuseAsync(client, shop => shop.Customers.Update(new CustomerEntity { Id = _ada, Name = "Late", Version = 1 })),
            await RefuseAsync(client, shop => shop.Categories.Update(new Category(9, "Gone"))),
            await RefuseAsync(client, shop => shop.Categories.Add(new Category(2, new string('x', 9_000)))),
            await RefuseAsync(client, shop => shop.Items.Add(new CartItemEntity(null, "PEN", 1, 0.1))),
            await RefuseAsync(client, shop => shop.Items.Add(new CartItemEntity(new CartEntity { Customer = new CustomerEntity() }, "PEN", 1, double.NaN)))
        ],
        [
            "AlreadyExists: CategoryEntity cannot be saved, because its key is taken.",
            "StillReferenced: CustomerEntity cannot be removed, because other entries are stored under it. Load them with FindWithChildrenAsync and remove them as well.",
            "Outdated: CustomerEntity cannot be saved, because its entry changed after this version of it was read. Read it again before saving.",
            "NotFound: CategoryEntity cannot be saved, because its entry is not in the database any more.",
            "Unknown: CategoryEntity cannot be saved, because its entry is too large. The inner exception has the size and the limit.",
            "ValueMissing: The key of CartItemEntity has no value.",
            "CartItemEntity.Weight has a value that cannot be stored. JSON has no number for NaN."
        ]);
    }

    private static async Task<string> RefuseAsync(KeyValueClient client, Action<ShopContext> change)
    {
        await using ShopContext shop = new(client);
        change(shop);
        try
        {
            await shop.SaveChangesAsync();
            return "nothing was refused";
        }
        catch (OrmException error)
        {
            return $"{error.Code}: {error.Message}";
        }
        catch (InvalidOperationException error)
        {
            return error.Message;
        }
    }

    private static async Task<IEnumerable<string>> ReadAsync(KeyValueClient client)
    {
        await using KeyValueConnection connection = await client.ConnectAsync();
        IReadOnlyList<KeyValueClientEntry> entries = await connection.ScanAsync(new KeyValueScanRange());
        return [.. entries.Select(entry => $"{Encoding.UTF8.GetString(entry.Key.Span)} {Encoding.UTF8.GetString(entry.Value.Span)}")];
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
