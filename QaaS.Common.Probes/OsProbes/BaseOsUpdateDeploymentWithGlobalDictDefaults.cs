using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Deployment-specific specialization of the OpenShift mutation base with deployment availability semantics.
/// </summary>
public abstract class BaseOsUpdateDeploymentWithGlobalDict<TOsUpdatePodsProbeConfig>
    : BaseOsUpdatePodsProbeWithGlobalDict<TOsUpdatePodsProbeConfig, V1Deployment>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    private protected const string WorkloadKind = "Deployment";

    protected override bool IsReplicaSetAvailable(V1Deployment replicaSet)
        => WorkloadRollout.IsAvailable(replicaSet, Context.Logger, Configuration.ReplicaSetName);

    protected override long? GetReplicaSetGeneration(V1Deployment replicaSet) => replicaSet.Metadata?.Generation;

    protected override long? GetObservedGeneration(V1Deployment replicaSet) => replicaSet.Status?.ObservedGeneration;

    protected override V1Deployment ReadReplicaSet()
    {
        return Kubernetes.ReadNamespacedDeployment(Configuration.ReplicaSetName,
            Configuration.Openshift!.Namespace);
    }

    private protected override Action<V1Deployment>? EndpointHealthWait => RestartPods
        ? workload => WaitForRollout(WorkloadKind, workload.Metadata, workload.Spec.Template, workload.Spec.Replicas)
        : null;

    private protected V1Deployment ReplaceWorkload(V1Deployment workload)
    {
        if (RestartPods && workload.Spec.Paused == true)
            throw new InvalidOperationException("Resume the Deployment before restarting its pods.");
        if (RestartPods) PrepareRollout(workload.Spec.Template);
        return Kubernetes.ReplaceNamespacedDeployment(workload, Configuration.ReplicaSetName, Configuration.Openshift!.Namespace);
    }
}
