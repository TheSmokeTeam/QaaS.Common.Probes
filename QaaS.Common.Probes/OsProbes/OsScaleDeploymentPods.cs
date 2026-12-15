using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Scales the named Deployment to DesiredNumberOfPods. By default the probe waits for the workload rollout.
/// With WaitForPodEndpointHealth enabled, every desired replica, including surviving pods, must be Ready and
/// pass its declared readiness and liveness checks in one round. HTTP(S) requires status 200 and TCP requires
/// a connection to the pod IP. Scaling to zero waits for all owned pods to disappear.
/// Runner must be able to get and update the Deployment, list its ReplicaSets and pods, and reach their endpoints.
/// TimeoutWaitForDesiredStateSeconds bounds the wait after the update. Recovery data is saved only after success.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Scaling" />
public class OsScaleDeploymentPods : BaseOsUpdateDeploymentWithGlobalDict<OsScalePodsProbeConfig>
{
    private protected override Action<V1Deployment>? EndpointHealthWait => !RestartPods && Configuration.WaitForPodEndpointHealth
        ? workload => new WorkloadEndpointHealth(Kubernetes!, Configuration.Openshift!.Namespace!, Context.Logger)
            .AfterScale(WorkloadKind, workload.Metadata, Configuration)
        : base.EndpointHealthWait;

    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Scale", WorkloadKind);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Replicas = Configuration.DesiredNumberOfPods;
        return ReplaceWorkload(replicaSet);
    }

    protected override object BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => new { DesiredNumberOfPods = (int)(replicaSet.Spec.Replicas ?? 0) };

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Scale", WorkloadKind, Configuration.ReplicaSetName!);
}
