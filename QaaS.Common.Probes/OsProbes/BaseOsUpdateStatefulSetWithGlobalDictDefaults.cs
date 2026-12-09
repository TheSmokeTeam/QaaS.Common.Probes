using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Stateful-set-specific specialization of the OpenShift mutation base with stateful rollout availability checks.
/// </summary>
public abstract class BaseOsUpdateStatefulSetWithGlobalDict<TOsUpdatePodsProbeConfig>
    : BaseOsUpdatePodsProbeWithGlobalDict<TOsUpdatePodsProbeConfig, V1StatefulSet>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    private protected const string WorkloadKind = "StatefulSet";

    protected override bool IsReplicaSetAvailable(V1StatefulSet replicaSet)
        => WorkloadRollout.IsAvailable(replicaSet, Context.Logger, Configuration.ReplicaSetName);

    protected override long? GetReplicaSetGeneration(V1StatefulSet replicaSet) => replicaSet.Metadata?.Generation;

    protected override long? GetObservedGeneration(V1StatefulSet replicaSet) => replicaSet.Status?.ObservedGeneration;

    protected override V1StatefulSet ReadReplicaSet()
    {
        return Kubernetes.ReadNamespacedStatefulSet(Configuration.ReplicaSetName,
            Configuration.Openshift!.Namespace);
    }

    private protected V1StatefulSet ReplaceWorkload(V1StatefulSet workload) =>
        Kubernetes.ReplaceNamespacedStatefulSet(workload, Configuration.ReplicaSetName, Configuration.Openshift!.Namespace);
}
