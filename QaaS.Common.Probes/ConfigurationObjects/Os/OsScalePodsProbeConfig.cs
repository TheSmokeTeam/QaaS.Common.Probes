using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public record OsScalePodsProbeConfig : OsUpdatePodsProbeConfig
{
    [DefaultValue(false), Description("Wait for every desired replica to be Ready and pass its configured HTTP (exactly 200) and TCP readiness and liveness checks in the same round. Uses the existing rollout timeout and interval; expiry fails the action.")]
    public bool WaitForPodEndpointHealth { get; set; }

    [Required, Description("Number of replicas to set on the target Deployment or StatefulSet. Set it explicitly; there is no local range validation.")]
    public int DesiredNumberOfPods { get; set; }
}
