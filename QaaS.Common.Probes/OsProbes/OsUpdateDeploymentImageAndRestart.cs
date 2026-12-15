namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Sets the selected container image and forces a Deployment rollout in one update.
/// Even when values already match, every owned pod must be replaced and Ready before the timeout.
/// Set ReplicaSetName to the Deployment name. Requires an unpaused Deployment and permission to list ReplicaSets.
/// Runner needs workload get/update and pod list access. Recovery is saved only after the rollout succeeds.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Image rollout" />
public sealed class OsUpdateDeploymentImageAndRestart : OsUpdateDeploymentImage
{
    private protected override bool RestartPods => true;
}
