namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Sets the replica count and forces a Deployment rollout in one update.
/// Even when values already match, every owned pod must be replaced and Ready before the timeout.
/// Set ReplicaSetName to the Deployment name. Requires an unpaused Deployment and permission to list ReplicaSets.
/// Scaling to zero waits for all owned pods to disappear. Enable WaitForPodEndpointHealth for HTTP 200 or TCP checks.
/// Runner needs workload get/update and pod list access. Recovery is saved only after the rollout succeeds.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Scaling" />
public sealed class OsScaleDeploymentPodsAndRestart : OsScaleDeploymentPods
{
    private protected override bool RestartPods => true;
}
