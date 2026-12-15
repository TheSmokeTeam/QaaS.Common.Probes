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

    private protected override Action<V1StatefulSet>? EndpointHealthWait => RestartPods
        ? workload => WaitForRollout(WorkloadKind, workload.Metadata, workload.Spec.Template, workload.Spec.Replicas)
        : null;

    private protected V1StatefulSet ReplaceWorkload(V1StatefulSet workload)
    {
        if (RestartPods && workload.Spec.UpdateStrategy?.RollingUpdate?.Partition > (workload.Spec.Ordinals?.Start ?? 0))
            throw new InvalidOperationException("A full restart cannot leave StatefulSet replicas behind a partition.");
        if (RestartPods) PrepareRollout(workload.Spec.Template);
        return Kubernetes.ReplaceNamespacedStatefulSet(workload, Configuration.ReplicaSetName, Configuration.Openshift!.Namespace);
    }
}
