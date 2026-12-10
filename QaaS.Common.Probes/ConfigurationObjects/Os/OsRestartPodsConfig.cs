using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public record OsRestartPodsConfig : OsProbeConfig
{
    [DefaultValue(false), Description("Wait for every desired replica to be Ready and pass its configured HTTP (exactly 200) and TCP readiness and liveness checks in the same round. Uses the existing rollout timeout and interval; expiry fails the action.")]
    public bool WaitForPodEndpointHealth { get; set; }

    [Required, Description("A list of the k8s labels of the pods to execute the command in, for example: app=test")]
    public string[]? ApplicationLabels { get; set; }

    [Range(0, int.MaxValue), Description(
         "The interval in milliseconds between every check of the pod's state (if they are ready yet)"),
     DefaultValue(1000)]
    public int IntervalBetweenDesiredStateChecksMs { get; set; } = 1000;

    [Range(0, int.MaxValue), Description("Restart deadline in seconds. By default expiry logs an error and continues. With WaitForPodEndpointHealth enabled, expiry fails the action."),
     DefaultValue(300)]
    public int TimeoutWaitForDesiredStateSeconds { get; set; } = 300;
}
