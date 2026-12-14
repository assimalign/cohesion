using System.Runtime.Serialization;

namespace Assimalign.Cohesion.VisualStudio.Internal;

// Keep the display name and the two ends of each accent together. Only the
// fixed palette below can supply brush values to Remote UI.
[DataContract]
internal sealed record ModelAccent(
    [property: DataMember] string Label,
    [property: DataMember] string Light,
    [property: DataMember] string Dark)
{
    internal const string Resources = "Assimalign.Cohesion.VisualStudio.Internal.ContentStyles.xaml";

    internal static ModelAccent? FromIcon(string? icon) => icon switch
    {
        "model.sql" => new("SQL", "#0067B8", "#70BDFF"),
        "model.documents" => new("Documents", "#19713D", "#79D99E"),
        "model.graph" => new("Graph", "#7542A6", "#CB9FFF"),
        "model.keyvalue" => new("Key-Value", "#AE4800", "#FFA365"),
        "model.blob" => new("Blob", "#866200", "#F3CF59"),
        _ => null
    };
}
