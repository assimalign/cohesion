using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Defines the closed set of presentation instructions understood by the IDE shells.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ToolNode), "node")]
[JsonDerivedType(typeof(TableView), "table")]
[JsonDerivedType(typeof(PropertiesView), "properties")]
[JsonDerivedType(typeof(TextView), "text")]
[JsonDerivedType(typeof(FormView), "form")]
[JsonDerivedType(typeof(MessagesView), "messages")]
[JsonDerivedType(typeof(FileTransferView), "fileTransfer")]
[JsonDerivedType(typeof(ChoiceView), "choice")]
[JsonDerivedType(typeof(OpenDocumentView), "openDocument")]
public abstract record ToolView
{
    private protected ToolView() { }
}
