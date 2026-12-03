using Assimalign.Cohesion.Fabric.Networking.ResourceModel;
using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public interface INetworkingResource : IResource
{
    int Port { get; }

    ExposureVisibility Visibility { get; }
}
