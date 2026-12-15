using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public record OsEditYamlConfigMapConfig : OsProbeConfig
{
    [Required, Description("The config map to edit")]
    public string? ConfigMapName { get; set; }

    [Description("The name of the yaml file inside the config map data"), DefaultValue("ConfigMap.yml")]
    public string ConfigMapYamlFileName { get; set; } = "ConfigMap.yml";

    [Description("Existing JSONPath expressions mapped to replacement values. For example, " +
                 "path.to.yaml.value[0]: new value")]
    public Dictionary<string, object> ValuesToEdit { get; set; } = [];
}

/// <summary>Edits YAML, then replaces pods selected in the same namespace.</summary>
public record OsEditYamlConfigMapAndRestartConfig : OsEditYamlConfigMapConfig
{
    // Keep the public YAML shape flat. A shared options interface shadows inherited schema metadata
    // on OsPatchObjectAndRestart when PackageMirror flattens the configuration hierarchy.
    internal OsRestartPodsConfig RestartOptions() => new()
    {
        ApplicationLabels = ApplicationLabels,
        WaitForPodEndpointHealth = WaitForPodEndpointHealth,
        TimeoutWaitForDesiredStateSeconds = TimeoutWaitForDesiredStateSeconds,
        IntervalBetweenDesiredStateChecksMs = IntervalBetweenDesiredStateChecksMs,
    };

    [Required, MinLength(1), Description("Restart pods matching any selector, for example app=orders. Select all consumers of the ConfigMap.")]
    public string[]? ApplicationLabels { get; set; }

    /// <summary>Require declared readiness and liveness endpoints to pass on every replacement. Defaults to false.</summary>
    [DefaultValue(false), Description(EndpointHealthWaitDescription)]
    public bool WaitForPodEndpointHealth { get; set; }

    [Range(1, int.MaxValue), DefaultValue(1000), Description("Interval in milliseconds between replacement checks.")]
    public int IntervalBetweenDesiredStateChecksMs { get; set; } = 1000;

    [Range(1, int.MaxValue), DefaultValue(300), Description("Deadline in seconds for selection, update, deletion and readiness. Expiry fails the action.")]
    public int TimeoutWaitForDesiredStateSeconds { get; set; } = 300;
}
