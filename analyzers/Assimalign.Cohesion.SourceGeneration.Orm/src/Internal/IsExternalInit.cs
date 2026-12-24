// Deviates from the repo Internal-namespace rule per design decision: the compiler binds init
// accessors to this exact name, which netstandard2.0 does not define.
namespace System.Runtime.CompilerServices;

internal static class IsExternalInit
{
}
