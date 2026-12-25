using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

// The document tells whether an alert is sent by mail or as a text.
internal sealed class AlertContext : DocumentContext
{
    public AlertContext(DocumentClient client)
        : base(client)
    {
    }

    public IOrmQuerySet<InboxEntity> Inboxes => Set<InboxEntity>();

    public IOrmQuerySet<AlertEntity> Alerts => Set<AlertEntity>();

    public IOrmQuerySet<MailAlertEntity> Mails => Set<MailAlertEntity>();

    public IOrmQuerySet<TextAlertEntity> Texts => Set<TextAlertEntity>();

    public IOrmQuerySet<ReceiptEntity> Receipts => Set<ReceiptEntity>();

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
