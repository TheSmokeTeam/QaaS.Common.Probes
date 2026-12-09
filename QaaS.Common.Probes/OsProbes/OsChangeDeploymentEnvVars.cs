using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Probe that changes the environment variables of a deployment
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Environment variables" />
public class OsChangeDeploymentEnvVars :
    BaseOsUpdateDeploymentWithGlobalDict<OsChangeEnvVarsConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "EnvVars", WorkloadKind, RecoveryTarget.OptionalContainer);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Template.UpdateEnvironment(Configuration);
        return ReplaceWorkload(replicaSet);
    }

    protected override object? BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => ReplicaSetUpdateExtensions.CaptureEnvironment(replicaSet.Spec.Template.Spec.Containers, Configuration.ContainerName);

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("EnvVars", WorkloadKind, Configuration.ReplicaSetName!,
            Configuration.ContainerName ?? "__all__");
}
