using System;
using System.Buffers.Binary;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol.Tests;

public sealed class ProtocolExecuteMemoryTests
{
    [Fact(DisplayName = "Cohesion Test [KeyValuePair.Protocol] - An impossible count is refused before reservation")]
    public void Decode_TooFewBytesForParameters_ShouldRefuseBeforeAllocation()
    {
        // Arrange
        byte[] payload = ProtocolExecuteMessage.Create("KEYSPACES").Encode();
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(13), 100000);
        Should.Throw<ProtocolException>(() => ProtocolExecuteMessage.Decode(payload));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<ProtocolException>(() => ProtocolExecuteMessage.Decode(payload));
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        bytes.ShouldBeLessThan(64 * 1024);
    }
}
