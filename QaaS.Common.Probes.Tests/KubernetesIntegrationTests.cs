using k8s;
using NUnit.Framework;
using QaaS.Common.Probes.Extensions;
using QaaS.Framework.SDK.Hooks.Probe;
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

        using var client = OpenshiftAuthentication.CreateKubernetesClient(settings);
        string[] PodIds(string selector) => client.CoreV1.ListNamespacedPod(settings.Namespace,
            labelSelector: selector).Items.Select(p => p.Metadata.Uid).ToArray();

        void CheckReplacement(string selector, IProbe probe)
        {
            using var disposable = (IDisposable)probe;
            probe.Context = Globals.Context;
            var before = PodIds(selector);
            Assert.That(before, Has.Length.EqualTo(2));
            probe.Run([], []);
            var after = PodIds(selector);
            Assert.That(after, Has.Length.EqualTo(2));
            Assert.That(after.Intersect(before), Is.Empty, probe.GetType().Name);
        }

        foreach (var name in new[] { "orders", "ledger" })
        {
            var selector = $"app={name}";
            var isDeployment = name == "orders";
            var env = new OsChangeEnvVarsConfig
            {
                Openshift = settings, ReplicaSetName = name, EnvVarsToUpdate = new() { ["FLAG"] = "enabled" },
                WaitForPodEndpointHealth = true,
            };
            CheckReplacement(selector, isDeployment
                ? new OsChangeDeploymentEnvVarsAndRestart { Configuration = env }
                : new OsChangeStatefulSetEnvVarsAndRestart { Configuration = env });
            var image = new OsUpdateImageProbeConfig
            {
                Openshift = settings, ReplicaSetName = name, ContainerName = "nginx", DesiredImage = "nginx:alpine",
                WaitForPodEndpointHealth = true,
            };
            CheckReplacement(selector, isDeployment
                ? new OsUpdateDeploymentImageAndRestart { Configuration = image }
                : new OsUpdateStatefulSetImageAndRestart { Configuration = image });
            var resources = new OsUpdateResourcesProbeConfig
            {
                Openshift = settings, ReplicaSetName = name, ContainerName = "nginx",
                DesiredResources = new() { Requests = new() { Cpu = "10m" } },
                WaitForPodEndpointHealth = true,
            };
            CheckReplacement(selector, isDeployment
                ? new OsUpdateDeploymentResourcesAndRestart { Configuration = resources }
                : new OsUpdateStatefulSetResourcesAndRestart { Configuration = resources });
            CheckReplacement(selector, isDeployment
                ? new OsScaleDeploymentPodsAndRestart { Configuration = Scale(name) }
                : new OsScaleStatefulSetPodsAndRestart { Configuration = Scale(name) });
        }

        CheckReplacement("app=orders", new OsEditYamlConfigMapAndRestart { Configuration = new()
        {
            Openshift = settings, ApplicationLabels = labels, ConfigMapName = "settings",
            ValuesToEdit = new() { ["feature"] = "new" }, WaitForPodEndpointHealth = true,
        } });
        CheckReplacement("app=ledger", new OsPatchObjectAndRestart { Configuration = new()
        {
            Openshift = settings, ApplicationLabels = labels, Resource = "configmaps", Name = "settings",
            MergePatch = """{"data":{"mode":"new"}}""", WaitForPodEndpointHealth = true,
        } });
        exec.Configuration.ApplicationLabels = labels;
        exec.Configuration.Commands = ["sh", "-ec", """test "$FLAG" = enabled && test "$MODE" = new && printf '%s' "$SETTINGS" | grep -qx 'feature: new' """];
        exec.Run([], []);
        health.Run([], []);
    }
}
