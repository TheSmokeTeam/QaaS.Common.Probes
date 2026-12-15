using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Edits existing YAML paths in a ConfigMap, then deletes pods matching any ApplicationLabels selector.
/// Select only consumers of this map. All selected pods must belong to Deployments or StatefulSets.
/// Runner needs ConfigMap get/update, pod list/delete and workload and ReplicaSet read access.
/// The probe waits for replacement UIDs and all replicas to be Ready. Set WaitForPodEndpointHealth
/// for HTTP 200 or TCP checks. A failed restart leaves the edit applied. Recovery is saved after success.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Config maps" />
public sealed class OsEditYamlConfigMapAndRestart : BaseOsEditYamlConfigMap<OsEditYamlConfigMapAndRestartConfig>;
