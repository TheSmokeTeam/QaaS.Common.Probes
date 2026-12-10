using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Probe that scales openshift statefulsets
/// Enable WaitForPodEndpointHealth to require every desired replica (including surviving pods) to be Ready and pass its declared readiness and liveness checks in one round. HTTP requires exactly 200; TCP requires a connection. Scale-to-zero waits for all owned pods to disappear. Runner must be able to list pods, list ReplicaSets for Deployments, and reach each pod IP. The rollout timeout bounds the wait after the update; failure prevents publication of recovery data.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Scaling" />
public class OsScaleStatefulSetPods : BaseOsUpdateStatefulSetWithGlobalDict<OsScalePodsProbeConfig>
{
    private protected override Action<V1StatefulSet>? EndpointHealthWait => Configuration.WaitForPodEndpointHealth
        ? workload => new WorkloadEndpointHealth(Kubernetes!, Configuration.Openshift!.Namespace!, Context.Logger)
            .AfterScale(WorkloadKind, workload.Metadata, Configuration)
        : null;

    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Scale", WorkloadKind);

    protected override V1StatefulSet UpdateReplicaSet(V1StatefulSet replicaSet)
    {
        replicaSet.Spec.Replicas = Configuration.DesiredNumberOfPods;
        return ReplaceWorkload(replicaSet);
    }

    protected override object BuildRecoveryConfigurationPatch(V1StatefulSet replicaSet)
        => new { DesiredNumberOfPods = (int)(replicaSet.Spec.Replicas ?? 0) };

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Scale", WorkloadKind, Configuration.ReplicaSetName!);
}
