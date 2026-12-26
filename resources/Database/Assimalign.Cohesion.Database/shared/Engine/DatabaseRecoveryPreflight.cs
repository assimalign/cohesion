using System;

// Deviates from the repo RootNamespace rule: model-local shared engine composition.
namespace Assimalign.Cohesion.Database;

internal static class DatabaseRecoveryPreflight
{
    internal static void AssertRecovered(Storage.Storage storage)
    {
        if (storage.Data.CanWrite) { throw new InvalidOperationException(EngineErrorMessages.RecoveryProbeRequired); }
    }
}
