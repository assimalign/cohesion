using Microsoft.Extensions.Logging;

namespace FrameworkExtensionsConsumer;

// Names a type the .NET 11 shared framework carries. The Cohesion SDK hides it from the compiler.
internal sealed class LoggerUser(ILogger logger)
{
    public ILogger Logger { get; } = logger;
}
