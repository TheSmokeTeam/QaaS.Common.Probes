using Microsoft.Extensions.Configuration;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Shared OpenShift mutation probe base that supports probe-global-dictionary defaults and optional recovery payloads.
/// Derived probes update one replica-set-like resource, wait for convergence, and then publish a sparse recovery patch
/// that a later rollback probe can consume when local configuration omits the restore values.
/// </summary>
public abstract class BaseOsUpdatePodsProbeWithGlobalDict<TOsUpdatePodsProbeConfig, TReplicaSet>
    : BaseOsProbeWithGlobalDict<TOsUpdatePodsProbeConfig>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    protected override void RunOsProbe()
    {
        var recoveryConfigurationPatch = WorkloadRollout.UpdateAndWait(this, ReadReplicaSet, UpdateReplicaSet,
            GetReplicaSetGeneration, GetObservedGeneration, IsReplicaSetAvailable, BuildRecoveryConfigurationPatch, EndpointHealthWait);

        // Recovery payloads are written only after the mutation converges so later probes never restore a half-applied state.
        // The alias path is computed lazily so legacy direct Run() tests keep working when global-dictionary support is disabled.
        if (Configuration.UseGlobalDict && recoveryConfigurationPatch != null)
        {
            var recoveryAliasPath = GetRecoveryAliasPath();
            if (recoveryAliasPath.Count != 0)
            {
                SaveGlobalDictionaryPayload("recovery", recoveryConfigurationPatch, recoveryAliasPath);
            }
        }
    }

    private protected virtual Action<TReplicaSet>? EndpointHealthWait => null;

    protected abstract bool IsReplicaSetAvailable(TReplicaSet replicaSet);

    protected abstract long? GetReplicaSetGeneration(TReplicaSet replicaSet);

    protected abstract long? GetObservedGeneration(TReplicaSet replicaSet);

    protected abstract TReplicaSet ReadReplicaSet();

    protected abstract TReplicaSet UpdateReplicaSet(TReplicaSet replicaSet);

    /// <summary>Read a recovery patch only when the local configuration identifies its workload and target.</summary>
    private protected IEnumerable<ProbeGlobalDictReadRequest> ReadRecovery(IConfiguration local, string operation,
        string kind, RecoveryTarget target = RecoveryTarget.Workload)
    {
        var name = local[nameof(OsUpdatePodsProbeConfig.ReplicaSetName)];
        var container = target == RecoveryTarget.Workload ? null : local[nameof(OsChangeEnvVarsConfig.ContainerName)];
        if (string.IsNullOrWhiteSpace(name) || (target == RecoveryTarget.NamedContainer && string.IsNullOrWhiteSpace(container)))
            yield break;

        var alias = target == RecoveryTarget.Workload
            ? RecoveryPath(operation, kind, name)
            : RecoveryPath(operation, kind, name, container ?? "__all__");
        yield return new ProbeGlobalDictReadRequest("recovery", alias);
    }

    private protected IReadOnlyList<string> RecoveryPath(string operation, string kind, string name, params string[] container)
        => BuildGlobalDictionaryAliasPath(["Os", "Recovery", operation, kind, name, .. container]);

    /// <summary>
    /// Builds the sparse configuration patch that can later restore the current replica set.
    /// </summary>
    protected virtual object? BuildRecoveryConfigurationPatch(TReplicaSet replicaSet) => null;

    /// <summary>
    /// Returns the alias path used by related recovery probes to resolve the saved pre-mutation state.
    /// </summary>
    protected virtual IReadOnlyList<string> GetRecoveryAliasPath() => [];
}

internal enum RecoveryTarget { Workload, NamedContainer, OptionalContainer }
