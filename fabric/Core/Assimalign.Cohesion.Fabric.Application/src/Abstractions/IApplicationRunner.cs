using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

public interface IApplicationRunner
{
    /// <summary>
    /// 
    /// </summary>
    /// <param name="application"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task RunAsync(ApplicationDefinition application, CancellationToken cancellationToken = default);
}

