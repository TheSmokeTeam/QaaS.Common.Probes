using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Updates the image of one container in a Kubernetes or OpenShift deployment.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Image rollout" />
public class OsUpdateDeploymentImage
    : BaseOsUpdateDeploymentWithGlobalDict<OsUpdateImageProbeConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Image", WorkloadKind, RecoveryTarget.NamedContainer);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Template =
            replicaSet.Spec.Template.UpdateReplicaSetImage(Configuration.ContainerName!,
                Configuration.ReplicaSetName!, Configuration.DesiredImage!);

        return ReplaceWorkload(replicaSet);
    }

    protected override object? BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => replicaSet.Spec.Template.CaptureImage(Configuration.ContainerName);

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Image", WorkloadKind, Configuration.ReplicaSetName!,
            Configuration.ContainerName!);
}
