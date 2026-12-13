namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class DatabaseModelIcons
{
    internal static string GetIcon(DatabaseModel? model) => model switch
    {
        DatabaseModel.Sql => "model.sql",
        DatabaseModel.Documents => "model.documents",
        DatabaseModel.Graph => "model.graph",
        DatabaseModel.KeyValue => "model.keyvalue",
        DatabaseModel.Blob => "model.blob",
        _ => "connection",
    };
}
