using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.OsProbes;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class KubernetesIntegrationTests
{
    [Test, Category("Integration")]
    public void ExecHealthScaleAndRestartRunThroughTheQaasConnection()
    {
        var api = Environment.GetEnvironmentVariable("QAAS_TEST_KIND_API");
        if (string.IsNullOrEmpty(api))
            Assert.Ignore("Requires the disposable cluster in the Kubernetes probe integration workflow.");
        var settings = new Openshift { Cluster = api, Namespace = "qaas-test", Username = "fixture", Password = "fixture" };
        using var exec = new OsExecuteCommandsInContainers { Context = Globals.Context, Configuration = new()
        {
            Openshift = settings, ApplicationLabels = ["app=orders"], ContainerName = "nginx",
            Commands = ["sh", "-c", "echo healthy"],
        } };
        exec.Run([], []);
        exec.Configuration.Commands = ["sh", "-c", "echo failed-check >&2; exit 7"];
        Assert.That(() => exec.Run([], []), Throws.InvalidOperationException.With.Message.Contains("failed-check"));

        var labels = new[] { "app=orders", "app=ledger" };
        using var health = new OsPodEndpointHealth { Context = Globals.Context, Configuration = new()
        {
            Openshift = settings, ApplicationLabels = labels, TimeoutWaitForDesiredStateSeconds = 90,
        } };
        health.Run([], []);
        OsScalePodsProbeConfig Scale(string name) => new()
        {
            Openshift = settings, ReplicaSetName = name, DesiredNumberOfPods = 2,
            WaitForPodEndpointHealth = true, TimeoutWaitForDesiredStateSeconds = 90,
        };
        using var deployment = new OsScaleDeploymentPods { Context = Globals.Context, Configuration = Scale("orders") };
        using var statefulSet = new OsScaleStatefulSetPods { Context = Globals.Context, Configuration = Scale("ledger") };
        deployment.Run([], []);
        statefulSet.Run([], []);
        using var restart = new OsRestartPods { Context = Globals.Context, Configuration = new()
        {
            Openshift = settings, ApplicationLabels = labels, WaitForPodEndpointHealth = true,
            TimeoutWaitForDesiredStateSeconds = 120,
        } };
        restart.Run([], []);
        health.Run([], []);
    }
}
