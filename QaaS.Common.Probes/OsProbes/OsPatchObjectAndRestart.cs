using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Applies a JSON Merge Patch to one namespaced Kubernetes or OpenShift object, then deletes the pods
/// selected by ApplicationLabels with UID preconditions. Select all consumers that should reload the object.
/// Runner needs patch access to the object, pod list/delete and workload and ReplicaSet read access.
/// A failed patch prevents deletion. A later failure leaves the patch applied. No automatic rollback is recorded.
/// Replacement pods must be Ready.
/// WaitForPodEndpointHealth defaults to false. Set it to true to require every desired replica to pass
/// its declared readiness and liveness checks in one polling round. HTTP(S) requires status 200 and TCP
/// requires a connection to the pod IP. Each pod needs a supported check and Runner must reach its endpoints.
/// TimeoutWaitForDesiredStateSeconds bounds the wait, including endpoint checks. Expiry fails the action.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Pod restarts" />
public sealed class OsPatchObjectAndRestart : BaseOsProbeWithGlobalDict<OsPatchObjectAndRestartConfig>
{
    protected override void RunOsProbe()
    {
        if (OsPatchObjectAndRestartConfig.ValidatePatch(Configuration) is { } error)
            throw new ArgumentException(error.ErrorMessage);
        var ns = Configuration.Openshift!.Namespace!;
        using var resource = Configuration.Group == null
            ? new GenericClient(Kubernetes!, Configuration.Version, Configuration.Resource!, disposeClient: false)
            : new GenericClient(Kubernetes!, Configuration.Group, Configuration.Version, Configuration.Resource!, disposeClient: false);
        var patch = new V1Patch(Configuration.MergePatch!, V1Patch.PatchType.MergePatch);
        new WorkloadEndpointHealth(Kubernetes!, ns, Context.Logger).Restart(Configuration,
            token => resource.PatchNamespacedAsync<KubernetesObject>(patch, ns, Configuration.Name!, token));
    }
}
