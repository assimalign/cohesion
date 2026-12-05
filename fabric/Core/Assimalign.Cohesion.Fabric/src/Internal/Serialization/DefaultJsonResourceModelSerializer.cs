using Assimalign.Cohesion.Fabric.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

internal class DefaultJsonResourceModelSerializer : ResourceModelSerializer
{
    public override Task<IResourceModel> DeserializeAsync(
        Stream stream, 
        ResourceModelSerializerContext context, 
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }

    public override Task SerializeAsync(
        IResourceModel model, 
        Stream stream,
        ResourceModelSerializerContext context, 
        CancellationToken cancellationToken = default)
    {
        throw new NotImplementedException();
    }
}
