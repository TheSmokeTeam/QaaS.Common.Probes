using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using k8s;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Framework.SDK.DataSourceObjects;
using QaaS.Framework.SDK.Hooks.Probe;
using QaaS.Framework.SDK.Session.SessionDataObjects;

namespace QaaS.Common.Probes.OsProbes;

public abstract class BaseOsProbe<TOsProbeConfig> : BaseProbe<TOsProbeConfig>, IDisposable where
    TOsProbeConfig : OsProbeConfig, new()
{
    protected Kubernetes? Kubernetes;

    [ExcludeFromCodeCoverage]
    protected virtual Kubernetes CreateConnection()
        => OpenshiftAuthentication.CreateKubernetesClient(Configuration.Openshift!);

    public override void Run(IImmutableList<SessionData> sessionDataList, IImmutableList<DataSource> dataSourceList)
        => OsProbeConnection.Run(ref Kubernetes, CreateConnection, RunOsProbe);

    protected abstract void RunOsProbe();

    public void Dispose()
    {
        Kubernetes?.Dispose();
    }
}

internal static class OsProbeConnection
{
    // Keep the connection on the probe so its overrides and IDisposable share the same client.
    internal static void Run(ref Kubernetes? client, Func<Kubernetes> connect, Action run)
    {
        client = connect();
        run();
    }
}
