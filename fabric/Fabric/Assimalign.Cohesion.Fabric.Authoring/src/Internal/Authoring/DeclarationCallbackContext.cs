using System;
using System.Globalization;
using System.Threading;

namespace Assimalign.Cohesion.Fabric.Authoring.Internal;

internal sealed class DeclarationCallbackContext : SynchronizationContext
{
    private readonly string _name;
    private readonly SynchronizationContext? _previous;

    internal DeclarationCallbackContext(string name, SynchronizationContext? previous)
    {
        _name = name;
        _previous = previous;
        if (previous?.IsWaitNotificationRequired() == true)
        {
            SetWaitNotificationRequired();
        }
    }

    // AsyncVoidMethodBuilder calls this before the callback's state machine can execute user code.
    public override void OperationStarted()
        => throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.AsyncDeclarationCallback, _name));

    public override void Send(SendOrPostCallback callback, object? state)
    {
        if (_previous is null)
        {
            base.Send(callback, state);
        }
        else
        {
            _previous.Send(callback, state);
        }
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (_previous is null)
        {
            base.Post(callback, state);
        }
        else
        {
            _previous.Post(callback, state);
        }
    }

    public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
        => _previous?.Wait(waitHandles, waitAll, millisecondsTimeout)
            ?? base.Wait(waitHandles, waitAll, millisecondsTimeout);
}
