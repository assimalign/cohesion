using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

// The document tells whether an alert is sent by mail or as a text.
internal sealed class AlertContext : DocumentOrmContext
{
    public AlertContext(DocumentClient client)
        : base(client)
    {
    }

    public IOrmNavigationEntitySet<InboxEntity> Inboxes => Set<InboxEntity>();

    public IOrmNavigationEntitySet<AlertEntity> Alerts => Set<AlertEntity>();

    public IOrmNavigationEntitySet<MailAlertEntity> Mails => Set<MailAlertEntity>();

    public IOrmNavigationEntitySet<TextAlertEntity> Texts => Set<TextAlertEntity>();

    public IOrmNavigationEntitySet<ReceiptEntity> Receipts => Set<ReceiptEntity>();

    protected override void ConfigureModel(DocumentModelBuilder model)
    {
        model.Collection<InboxEntity>();
        model.Collection<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
        model.Collection<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
        model.Collection<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        model.Collection<ReceiptEntity>(receipt => receipt.HasOne(r => r.Mail).WithMany());
    }
}

// It leads to one of the classes only.
[OrmEntity]
internal sealed partial record ReceiptEntity(int Id, MailAlertEntity? Mail);
