using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

using Assimalign.Cohesion.Database.Documents.Orm;
using Assimalign.Cohesion.Database.Graph.Orm;
using Assimalign.Cohesion.Database.KeyValuePair.Orm;
using Assimalign.Cohesion.Database.Sql.Orm;

namespace Assimalign.Cohesion.Orm.AotSample;

/// <summary>
/// Exercises the generated metadata, selectors and resources that a trimmed application depends on.
/// </summary>
internal static class Program
{
    private static int _failures;

    /// <summary>
    /// Checks the generated code, the four layouts and the refusals, and reports any difference.
    /// </summary>
    /// <returns>Zero on success or one when a check failed.</returns>
    public static int Main()
    {
        CheckClasses();
        CheckValues();
        CheckConversions();
        CheckFilters();
        CheckSql();
        CheckGraph();
        CheckDocuments();
        CheckKeyValue();
        CheckRefusals();

        Console.WriteLine(_failures == 0 ? "Orm AOT sample: all checks passed." : "Orm AOT sample: " + _failures + " check(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    private static string[] Describe(IOrmModel model)
    {
        string description = model.ToString() ?? string.Empty;
        Console.WriteLine(description);
        return description.Split(Environment.NewLine);
    }

    private static IEnumerable<string> DescribeClass<TEntity>() where TEntity : class, IOrmEntity<TEntity>
    {
        foreach (var (path, type, stored, required) in TEntity.Members)
        {
            string value = stored is not null && stored != type ? $"{type.Name} as {stored.Name}" : type.Name;
            yield return $"{path}: {value}{(required ? "" : "?")}";
        }

        yield return $"relationships: {string.Join(", ", TEntity.Navigations)}";
    }

    private static void CheckClasses()
    {
        Check("class: a base class, value objects and an enum", DescribeClass<CustomerEntity>(),
        [
            "Id: CustomerId as Guid",
            "Name: PersonName",
            "Name.First: String",
            "Name.Last: String",
            "Address: Address?",
            "Address.Street: String",
            "Address.Location: Coordinates?",
            "Address.Location.Latitude: Double",
            "Address.Location.Longitude: Double",
            "Status: CustomerStatus",
            "relationships: Purchases, Referrals, ReferredBy",
        ]);
        Check("class: a private setter and a nullable value", DescribeClass<PurchaseEntity>(),
        [
            "Id: PurchaseId as Guid",
            "Total: Decimal",
            "ShippedAt: DateTimeOffset?",
            "relationships: Customer, Products",
        ]);
        Check("class: a list", DescribeClass<SurveyEntity>(), ["Id: Int32", "Answers: List`1 as String[]", "relationships: "]);
    }

    private static void CheckValues()
    {
        object?[] values = [Guid.Empty, "Ada", "Lovelace", "Main Street 1", 1.5, 2.5, CustomerStatus.Closed];
        CustomerEntity customer = Create<CustomerEntity>(values);
        Check("entity: created from its stored values, with a setter that only the base class can call",
            [$"{customer.Name} {customer.Address?.Location} {customer.Status} {customer.Purchases is null}"],
            ["PersonName { First = Ada, Last = Lovelace } Coordinates { Latitude = 1.5, Longitude = 2.5 } Closed True"]);
        Check("entity: read back", Read(customer).Zip(values, StructuralComparisons.StructuralEqualityComparer.Equals).Select(same => same.ToString()),
            [.. values.Select(_ => bool.TrueString)]);

        SurveyEntity survey = Create<SurveyEntity>([17, new[] { "yes", "no" }]);
        Check("entity: a list created and read back", [string.Join(", ", survey.Answers), string.Join(", ", (string[])Read(survey)[1]!)],
            ["yes, no", "yes, no"]);

        static TEntity Create<TEntity>(object?[] values) where TEntity : class, IOrmEntity<TEntity> => TEntity.Create(values);

        static object?[] Read<TEntity>(TEntity entity) where TEntity : class, IOrmEntity<TEntity>
        {
            object?[] values = new object?[TEntity.Members.Count(member => member.StoredType is not null)];
            TEntity.GetValues(entity, values);
            return values;
        }
    }

    private static void CheckConversions()
    {
        Subscriber subscriber = new(17, "reader@example.org");
        SubscriberEntity entity = subscriber;
        Subscriber restored = entity;
        Check("model and entity conversions", DescribeClass<SubscriberEntity>().Append($"{entity.Id} {(string)restored.Email}"),
        [
            "Id: Int32",
            "Email: Email as String",
            "relationships: ",
            "17 reader@example.org",
        ]);
    }

    private static void CheckFilters()
    {
        Expression<Func<PurchaseEntity, bool>> large = purchase => purchase.Total > 100;
        Expression<Func<PurchaseEntity, bool>> doubled = purchase => purchase.Total * 2 > 100;
        var comparison = (BinaryExpression)large.Body;
        var product = (BinaryExpression)((BinaryExpression)doubled.Body).Left;

        Check("decimal operators in query filters", [comparison.Method!.Name, product.Method!.Name], ["op_GreaterThan", "op_Multiply"]);
    }

    private static void CheckSql()
    {
        SqlModelBuilder model = new();
        model.Table<CustomerEntity>(customer =>
        {
            customer.Member(c => c.Name.First).HasName("FirstName");
            customer.Member(c => c.Address!.Location!.Value.Latitude).HasName("Latitude");
            customer.Column(c => c.Status, "VARCHAR(20)");
            customer.SplitToTable("CustomerAddress", c => c.Address);
            customer.HasMany(c => c.Purchases).WithOne(p => p.Customer);
        });
        model.Table<PurchaseEntity>(purchase => purchase.HasMany(p => p.Products).WithMany(p => p.Purchases).HasJoinTable("PurchaseLine"));
        model.Table<ProductEntity>("Catalog", product => product.HasKey(p => p.Sku));
        model.Table<ReferralEntity>(referral =>
        {
            referral.HasKey(r => r.Referrer, r => r.Referred);
            referral.HasOne(r => r.Referrer).WithMany(c => c.Referrals);
            referral.HasOne(r => r.Referred).WithMany(c => c.ReferredBy);
        });
        model.Table<SurveyEntity>();

        Check("sql: tables, columns, a second table, foreign keys and a join table", Describe(model.Build()),
        [
            "Customer (Id, FirstName, NameLast, Status VARCHAR(20)) key (Id)",
            "CustomerAddress (CustomerId, Street, Latitude, LocationLongitude) key (CustomerId)",
            "Purchase (Id, Total, ShippedAt, CustomerId -> Customer) key (Id)",
            "Catalog (Sku) key (Sku)",
            "Referral (Since, ReferrerId -> Customer, ReferredId -> Customer) key (ReferrerId, ReferredId)",
            "Survey (Id, Answers) key (Id)",
            "PurchaseLine (ProductsSku -> Catalog, PurchasesId -> Purchase) key (ProductsSku, PurchasesId)",
        ]);
    }

    private static void CheckGraph()
    {
        GraphModelBuilder model = new();
        model.Node<CustomerEntity>(customer => customer.HasMany(c => c.Purchases).WithOne(p => p.Customer).ToEdge("BOUGHT"));
        model.Node<PurchaseEntity>(purchase => purchase.HasMany(p => p.Products).WithMany(p => p.Purchases));
        model.Node<ProductEntity>(product => product.HasKey(p => p.Sku));
        model.Edge<ReferralEntity>(referral =>
        {
            referral.From(r => r.Referrer, c => c.Referrals);
            referral.To(r => r.Referred, c => c.ReferredBy);
        });

        Check("graph: nodes, edges and an edge with data", Describe(model.Build()),
        [
            "(:Customer {id, nameFirst, nameLast, addressStreet, addressLocationLatitude, addressLocationLongitude, status}) key (id)",
            "(:Purchase {id, total, shippedAt}) key (id)",
            "(:Product {sku}) key (sku)",
            "(:Customer)-[:BOUGHT]->(:Purchase)",
            "(:Purchase)-[:PRODUCTS]->(:Product)",
            "(:Customer)-[:REFERRAL {since}]->(:Customer) key (from, to)",
        ]);
    }

    private static void CheckDocuments()
    {
        DocumentModelBuilder model = new();
        model.Collection<CustomerEntity>(customer => customer.HasMany(c => c.Purchases).WithOne(p => p.Customer));
        model.Collection<PurchaseEntity>(purchase => purchase.HasMany(p => p.Products).WithMany(p => p.Purchases));
        model.Collection<ProductEntity>("catalog", product => product.HasKey(p => p.Sku));
        model.Collection<ReferralEntity>(referral =>
        {
            referral.HasKey(r => r.Referrer, r => r.Referred);
            referral.HasOne(r => r.Referrer).WithMany(c => c.Referrals);
            referral.HasOne(r => r.Referred).WithMany(c => c.ReferredBy).HasField("to");
        });
        model.Collection<SurveyEntity>();

        model.Collection<NotificationEntity>("notifications");
        model.Collection<EmailNotificationEntity>(email => email.HasDiscriminator("kind", "email"));
        model.Collection<SmsNotificationEntity>(sms => sms.HasDiscriminator("kind", "sms"));

        Check("documents: collections, nested objects and references", Describe(model.Build()),
        [
            "customers { id, name.first, name.last, address.street, address.location.latitude, address.location.longitude, status } key (id)",
            "purchases { id, total, shippedAt, customerId, products[] } key (id)",
            "catalog { sku } key (sku)",
            "referrals { since, referrerId, to } key (referrerId, to)",
            "surveys { id, answers } key (id)",
            "notifications { id, kind } key (id)",
            "notifications { id, kind = email, address } key (id)",
            "notifications { id, kind = sms, phone } key (id)",
        ]);
    }

    private static void CheckKeyValue()
    {
        KeyValueModelBuilder model = new();
        model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
        model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));

        Check("key-value: an entry under the key of another one", Describe(model.Build()),
        [
            "carts/{id} = { id }",
            "carts/{id}/items/{sku} = { sku, quantity }",
        ]);
    }

    // The messages come from the resources of each assembly, and they name what the generator or a selector read.
    private static void CheckRefusals()
    {
        CheckRefusal("refused: a relationship that is not declared", () =>
        {
            SqlModelBuilder model = new();
            model.Table<CartEntity>();
            model.Build();
        }, "CartEntity.Items is not part of any relationship. Name it in the WithOne or WithMany of the relationship that leads back to it. "
            + "When there is none, declare it with HasOne or HasMany followed by WithOne or WithMany. If the build added this property to lead back "
            + "from a list, a property leading to the same entity in your partial class replaces it.");

        CheckRefusal("refused: a selector that is not a property", () =>
        {
            SqlModelBuilder model = new();
            model.Table<CartItemEntity>(item => item.Member(i => i.Sku.Trim()));
        }, "Select one property of CartItemEntity in each lambda, as in entity => entity.Name.");

        CheckRefusal("refused: a join table for a foreign key in sql", () =>
        {
            SqlModelBuilder model = new();
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasJoinTable("CartLine"));
        }, "CartEntity and CartItemEntity are not many-to-many, so a foreign key holds the relationship. Name it with HasForeignKey.");

        CheckRefusal("refused: an edge with one end in graph", () =>
        {
            GraphModelBuilder model = new();
            model.Edge<ReferralEntity>(referral => referral.From(r => r.Referrer));
        }, "ReferralEntity has no To end. An edge needs both.");

        CheckRefusal("refused: a list in a node", () =>
        {
            GraphModelBuilder model = new();
            model.Node<SurveyEntity>();
            model.Build();
        }, "SurveyEntity.Answers is stored as String[], and a Graph database has no property of this type. "
            + "Store it as a text, a number, a date, a GUID or binary data. A list needs nodes of its own.");

        CheckRefusal("refused: a document reference in a field of another type", () =>
        {
            DocumentModelBuilder model = new();
            model.Collection<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasField("sku"));
            model.Collection<CartItemEntity>(item => item.HasKey(i => i.Sku));
            model.Build();
        }, "CartItemEntity.Sku cannot be the reference of CartEntity.Items, because it is stored as String and the key of CartEntity as Guid. Give both the same type, or name another field with HasField.");

        CheckRefusal("refused: a many-to-many relationship in key-value", () =>
        {
            KeyValueModelBuilder model = new();
            model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithMany());
            model.Entry<CartItemEntity>(item =>
            {
                item.HasKey(i => i.Sku);
                item.HasOne(i => i.Cart).WithOne();
            });
            model.Build();
        }, "CartEntity and CartItemEntity are many-to-many, and a key can only sit under one parent. Keep the keys of the other entities in a property and take the relationship out of both classes.");
    }

    private static void CheckRefusal(string name, Action action, string message)
    {
        string refusal;
        try
        {
            action();
            refusal = "nothing was refused";
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            refusal = exception.Message;
        }

        Check(name, [refusal], [message]);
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
