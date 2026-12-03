using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public interface IStorageResourceExtension : IResourceBinding
{
    ResourceCategory Category => "";
}
