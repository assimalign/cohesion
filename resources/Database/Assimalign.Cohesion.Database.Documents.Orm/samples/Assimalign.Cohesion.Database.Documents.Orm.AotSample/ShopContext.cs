using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm.AotSample;

internal sealed class ShopContext : DocumentOrmContext
{
    public ShopContext(DocumentClient client)
        : base(client)
    {
    }

    public DocumentOrmEntitySet<CustomerEntity> Customers => Set<CustomerEntity>();

    public DocumentOrmEntitySet<OrderEntity> Orders => Set<OrderEntity>();

    public DocumentOrmEntitySet<ProductEntity> Products => Set<ProductEntity>();

    public DocumentOrmEntitySet<CategoryEntity> Categories => Set<CategoryEntity>();

    public DocumentOrmEntitySet<NoteEntity> Notes => Set<NoteEntity>();

    /// <inheritdoc />
    protected override void ConfigureModel(DocumentModelBuilder model)
    {
        model.Collection<CustomerEntity>(customer =>
        {
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer).HasField<ProfileEntity>("Id");
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
            customer.HasMany(c => c.Notes).WithOne(n => n.Customer);
        });
        model.Collection<ProfileEntity>();
        model.Collection<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
        model.Collection<OrderLineEntity>(line =>
        {
            line.HasKey(l => l.Order, l => l.Number);
            line.HasOne(l => l.Product).WithMany();
        });
        model.Collection<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasVersion(p => p.Version);
            product.HasMany(p => p.Categories).WithMany();
        });
        model.Collection<CategoryEntity>();
        model.Collection<NoteEntity>();
        model.Collection<MailNoteEntity>(mail => mail.HasDiscriminator("kind", "mail"));
        model.Collection<CallNoteEntity>(call => call.HasDiscriminator("kind", "call"));
    }
}
