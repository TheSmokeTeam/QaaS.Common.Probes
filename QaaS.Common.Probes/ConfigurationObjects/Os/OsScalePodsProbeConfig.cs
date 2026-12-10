using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

/// <summary>Sets the target replica count and optionally checks the endpoints of every resulting replica.</summary>
public record OsScalePodsProbeConfig : OsUpdatePodsProbeConfig
{
    /// <summary>Enables endpoint verification after the mutation. Disabled by default.</summary>
    [DefaultValue(false), Description(EndpointHealthWaitDescription)]
    public bool WaitForPodEndpointHealth { get; set; }

    [Required, Description("Number of replicas to set on the target Deployment or StatefulSet. Set it explicitly; there is no local range validation.")]
    public int DesiredNumberOfPods { get; set; }
}
