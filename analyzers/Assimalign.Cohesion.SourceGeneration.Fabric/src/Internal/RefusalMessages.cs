namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class RefusalMessages
{
    private const string _writeOnce = " A declaration is written once and is not read back or changed on a later line.";

    internal const string ReadMap = "After the = of a map write new() { [\"key\"] = value }." + _writeOnce;
    internal const string ReadList = "After the = of a list write [first, second], or [.. kept] to copy a kept collection." + _writeOnce;
    internal const string ReadBlock = "After the = of a block write new() { ... }." + _writeOnce;
    internal const string ReadEntry = "After the = of an entry write its value: [\"key\"] = value, or [\"key\"] = new() { ... }." + _writeOnce;

    internal const string ConstructList = "A list is written in brackets: [first, second]. new() is for a block or a map.";
    internal const string CopyCollection = "A kept collection is copied when the declaration is written, so a later change to it would be ignored: write [.. kept] to make the copy visible.";
    internal const string ConstructMap = "A map is written new() { [\"key\"] = value }. Brackets are for a list.";

    internal const string BuilderAdd = "A resource is declared through its section: app.Web.Add<Projects.X>(name, new() { ... }), app.Database.Add<Projects.X>(name, new() { ... }), app.Networking.AddExposure(name, new() { ... }).";
    internal const string NestedPlatform = "A platform's section has no platform sections of its own.";
    internal const string NestedInProcess = NestedPlatform + " Write app.InProcess: what is declared through it exists in process only.";
    internal const string NestedKubernetes = NestedPlatform + " Write app.Kubernetes: what is declared through it exists on Kubernetes only.";
    internal const string KubernetesExposure = "An exposure is a portable type: write app.Networking.AddExposure(name, new() { ... }), or app.Kubernetes.Networking.AddExposure(name, new() { ... }) for Kubernetes only.";
    internal const string BuilderNetworkPolicy = "A network policy is a Kubernetes type: write app.Kubernetes.AddNetworkPolicy(name, new() { ... }).";
    internal const string BuilderNetworkPolicyCallback = "A network policy is a Kubernetes type: write app.Kubernetes.AddNetworkPolicy(name, appliesTo, options => { ... }).";
    internal const string NetworkingNetworkPolicy = "A network policy is a Kubernetes type, so it is not in the portable Networking section: write app.Kubernetes.AddNetworkPolicy(name, new() { ... }).";
    internal const string NetworkingNetworkPolicyCallback = "A network policy is a Kubernetes type, so it is not in the portable Networking section: write app.Kubernetes.AddNetworkPolicy(name, appliesTo, options => { ... }).";

    internal const string ProgramInProcess = "A program's InProcess block is written in its hatch: WorkloadHatch = new() { InProcess = new() { ... } }.";
    internal const string ProgramKubernetes = "A program's Kubernetes block is written in its hatch: WorkloadHatch = new() { Kubernetes = new() { ... } }.";
    internal const string TierInProcess = "A tier's InProcess block is written in its hatch: WorkloadHatch = new() { InProcess = new() { ... } }.";
    internal const string TierKubernetes = "A tier's Kubernetes block is written in its hatch: WorkloadHatch = new() { Kubernetes = new() { ... } }.";
    internal const string UnsupportedKubernetes = "This resource type has no Kubernetes block. The places that have one are the WorkloadHatch of a program or a tier, a low-level workload, a gateway, an exposure and a volume.";
    internal const string WorkloadStorage = "A low-level workload has no Storage member. Declare a volume with app.Storage.AddVolume(name, new() { Size = \"10Gi\" }) and mount it: Stateful = true, Mounts = [new(volume, \"/var/lib/data\")].";
    internal const string WorkloadOperableSettings = "A low-level workload has no OperableSettings member: what a setting does there depends on an image the ResourceManager knows nothing about. Changing one of its settings takes the type's write permission, or a deploy.";
    internal const string IdentityHubDatabase = "A hub names its database inside its Store block: write Store = new() { Database = ... } with what app.Database.Add returned. A hub that names no database gets a private one.";
}
