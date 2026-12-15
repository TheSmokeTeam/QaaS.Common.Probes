using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Edits existing YAML paths in a ConfigMap, then deletes pods matching any ApplicationLabels selector.
/// Select only consumers of this map. All selected pods must belong to Deployments or StatefulSets.
/// Runner needs ConfigMap get/update, pod list/delete and workload and ReplicaSet read access.
/// The probe waits for replacement UIDs and all replicas to be Ready.
/// A failed restart leaves the edit applied. Recovery is saved after success.
/// WaitForPodEndpointHealth defaults to false. Set it to true to require every desired replica to pass
/// its declared readiness and liveness checks in one polling round. HTTP(S) requires status 200 and TCP
/// requires a connection to the pod IP. Each pod needs a supported check and Runner must reach its endpoints.
/// TimeoutWaitForDesiredStateSeconds bounds the wait, including endpoint checks. Expiry fails the action.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Config maps" />
public sealed class OsEditYamlConfigMapAndRestart : BaseOsEditYamlConfigMap<OsEditYamlConfigMapAndRestartConfig>;
