using System;
using System.Linq;
using System.Threading;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Tcp.AotSample;
// Sixty-second outer hang guard for the TCP smoke cases and function exchanges; this is not a timing measurement.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
{
    var result = await TcpServerSmoke.RunAsync(model, timeout.Token);
    if (result.Endpoint.Port <= 0 || !result.Responses.SequenceEqual(new[] { ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong }))
    { throw new InvalidOperationException("A database model failed its TCP handshake/Ping smoke."); }
    Console.WriteLine(TcpServerSmoke.Models[model] + ": TCP handshake and Ping passed.");
}
Console.WriteLine("Database.Tcp NativeAOT: 5/5 model servers passed.");
using (var certificate = TcpTestCertificate.Create())
{
    for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
    {
        var result = await TcpServerSmoke.RunAsync(model, timeout.Token, certificate: certificate);
        if (!result.Responses.SequenceEqual(new[] { ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong }))
        { throw new InvalidOperationException($"{TcpServerSmoke.Models[model]} failed its TLS handshake and Ping."); }
    }
}
Console.WriteLine("Database.Tcp NativeAOT: 5/5 model servers passed over TLS.");
for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
{
    var result = await TcpServerSmoke.RunAsync(model, timeout.Token, withPlatformAssignment: true);
    if (!result.Responses.SequenceEqual(new[] { ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong }))
    { throw new InvalidOperationException("An explicit listener failed its TCP handshake/Ping smoke with a platform endpoint assignment present."); }
}
Console.WriteLine("Database.Tcp NativeAOT: 5/5 explicit listeners passed with platform assignments present.");
await HealthEndpointSmoke.RunAsync(timeout.Token);
Console.WriteLine("Database.Tcp NativeAOT: explicit HTTP readiness/liveness and listener release passed.");
await KeyValueFunctionSmoke.RunAsync(timeout.Token);
