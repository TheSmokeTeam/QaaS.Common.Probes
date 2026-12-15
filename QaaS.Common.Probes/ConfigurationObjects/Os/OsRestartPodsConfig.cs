using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

internal interface IPodRestartOptions
{
    bool WaitForPodEndpointHealth { get; }
    string[]? ApplicationLabels { get; }
    int IntervalBetweenDesiredStateChecksMs { get; }
    int TimeoutWaitForDesiredStateSeconds { get; }
}

/// <summary>Selects pods to delete and controls how the probe waits for their replacements.</summary>
public record OsRestartPodsConfig : OsProbeConfig, IPodRestartOptions
{
    /// <summary>Enables endpoint verification after the mutation. Disabled by default.</summary>
    [DefaultValue(false), Description(EndpointHealthWaitDescription)]
    public bool WaitForPodEndpointHealth { get; set; }

    [Required, Description("Pod label selectors in the configured OpenShift namespace, for example app=orders. Each pod matching any selector is restarted once.")]
    public string[]? ApplicationLabels { get; set; }

    [Range(0, int.MaxValue), Description(
         "The interval in milliseconds between every check of the pod's state (if they are ready yet)"),
     DefaultValue(1000)]
    public int IntervalBetweenDesiredStateChecksMs { get; set; } = 1000;

    [Range(0, int.MaxValue), Description("Restart deadline in seconds. By default expiry logs an error and continues. With WaitForPodEndpointHealth enabled, expiry fails the action."),
     DefaultValue(300)]
    public int TimeoutWaitForDesiredStateSeconds { get; set; } = 300;
}
