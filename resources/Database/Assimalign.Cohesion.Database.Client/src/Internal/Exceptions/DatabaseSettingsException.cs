using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Internal;

internal sealed class DatabaseSettingsException : DatabaseClientException
{
    internal DatabaseSettingsException(string message)
        : base(ProtocolErrorCode.Internal, message, [], null)
    {
    }
}
