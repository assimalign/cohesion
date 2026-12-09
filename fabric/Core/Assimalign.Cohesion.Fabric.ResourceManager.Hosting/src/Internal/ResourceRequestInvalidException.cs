using System;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceRequestInvalidException : ArgumentException
{
    internal ResourceRequestInvalidException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }

    internal ResourceRequestInvalidException(ArgumentException exception) : this(MessageWithoutParameter(exception), exception)
    {
    }

    private static string MessageWithoutParameter(ArgumentException exception)
    {
        var message = exception.Message;
        if (string.IsNullOrEmpty(exception.ParamName))
        {
            return message;
        }

        // Let the runtime supply the localized suffix that ArgumentException appends to its message.
        const string marker = "Argument";
        var withParameter = new ArgumentException(marker, exception.ParamName).Message;
        var suffix = withParameter[marker.Length..];
        return message.EndsWith(suffix, StringComparison.Ordinal) ? message[..^suffix.Length] : message;
    }
}
