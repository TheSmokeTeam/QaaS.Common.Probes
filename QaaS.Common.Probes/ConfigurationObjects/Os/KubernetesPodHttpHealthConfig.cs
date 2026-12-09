using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public enum PodHttpCheck
{
    Both,
    Liveness,
    Readiness,
}

public record KubernetesPodHttpHealthConfig : OsProbeConfig
{
    [Required, Description("Name of the pod in Openshift.Namespace.")]
    public string? PodName { get; set; }

    [Description(
        "Name of the application container. Required when the pod has more than one container."
    )]
    public string? ContainerName { get; set; }

    [
        EnumDataType(typeof(PodHttpCheck)),
        DefaultValue(PodHttpCheck.Both),
        Description(
            "HTTP probe definitions to check in each attempt: Liveness, Readiness, or Both."
        )
    ]
    public PodHttpCheck Check { get; set; } = PodHttpCheck.Both;

    [
        Range(1, 4294967),
        DefaultValue(60),
        Description(
            "Total polling time in seconds after OpenShift authentication, including pod reads and HTTP requests."
        )
    ]
    public int TimeoutSeconds { get; set; } = 60;

    [
        Range(1, int.MaxValue),
        DefaultValue(1000),
        Description("Milliseconds between unsuccessful polling attempts.")
    ]
    public int PollIntervalMs { get; set; } = 1000;
}
