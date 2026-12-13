using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;


// Assimalign.Cohesion.Fabric.Application should not be a reference in Assimalign.Cohesion.Fabric.ResourceManager

/* 
 * 
 * Notes:
 * - Routes with the label [Reserved] are hidden under the resource management layer
 * - The implementer of a IResourceManagerApplication is responsible to implementing all the reserved routes
 * 
 * 
 * Tenant Configuration:
 * 
 * GET      [Reserved]  /tenants/{tenantId}/providers                                       = List the available providers
 * GET      [Reserved]  /tenants/{tenantId}/providers/{category}/{type}/resources           = List the provisioned resources for a given tenant
 * GET      /tenants/{tenantId}/providers/{category}/{type}/resources/{name}
 * 
 * 
 * 
 * Deployments:
 * POST     [Reserved]  /tenants/{tenantId}/applications/{applicationId}                                                = Application --- [Sends the deployment to] ---> ResourceManager
 * PUT      [Reserved]  /tenants/{tenantId}/applications/{applicationId}                                                = Update an existing deployment
 * DELETE   [Reserved]  /tenants/{tenantId}/applications/{applicationId}                                                = Deletes an existing deployment
 * GET      [Reserved]  /tenants/{tenantId}/applications/{applicationId}                                                = Gets a specific deployment
 * GET      [Reserved]  /tenants/{tenantId}/applications                                                                = List the deployments
 * 
 * 
 * Providers:
 * GET      /tenants/{tenantId}/applications/{applicationId}/providers                                      = List the available providers
 * GET      /tenants/{tenantId}/applications/{applicationId}/providers/{category}/{type}/resources          = List the available provider resources
 * GET      /tenants/{tenantId}/applications/{applicationId}/providers/{category}/{type}/resources/{name}   = Gets the resources state for a given provider
 * POST     /tenants/{tenantId}/applications/{applicationId}/providers/{category}/{type}/resources/{name}   = updates the state of providers resource
 * 
 * 
 */


public interface IResourceManagerPipeline
{
    /// <summary>
    /// 
    /// </summary>
    /// <typeparam name="TContext"></typeparam>
    /// <param name="context"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task InvokeAsync<TContext>(TContext context, CancellationToken cancellationToken = default);
}
