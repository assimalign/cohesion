using NameOnlyReferenceLibrary;

namespace NameOnlyReferenceConsumer;

// Compiles only when the project reference written as a name resolved to the library project.
internal sealed class LibraryUser
{
    public LibraryMarker Marker { get; } = new();
}
