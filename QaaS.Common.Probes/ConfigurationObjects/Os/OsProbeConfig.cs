using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Common.Probes.ConfigurationObjects;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public record OsProbeConfig : IUseGlobalDictProbeConfiguration
{
    internal const string EndpointHealthWaitDescription =
        "Set true to wait for all desired, controller-owned replicas to be Ready and pass their declared HTTP(S) or TCP readiness and liveness probes in the same round. " +
        "HTTP requires exactly 200. Discovered HTTPS uses the kubelet certificate policy. TCP requires a successful connection to the pod IP. " +
        "Each pod needs at least one supported check. Exec, gRPC and explicit network hosts are unsupported. " +
        "Runner needs access to pod IPs. TimeoutWaitForDesiredStateSeconds and IntervalBetweenDesiredStateChecksMs " +
        "cover the rollout and checks together. The default is false.";

    [Description("When true, missing OpenShift probe configuration keys can be resolved from the shared global dictionary before local values are applied."),
     DefaultValue(false)]
    public bool UseGlobalDict { get; set; }

    [Required, Description("The openshift environment to perform action in")]
    public Openshift? Openshift { get; set; }
}
