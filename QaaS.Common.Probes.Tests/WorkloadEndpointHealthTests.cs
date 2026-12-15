using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.OsProbes;
using QaaS.Framework.SDK.Hooks.Probe;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class WorkloadEndpointHealthTests
{
    private const string Pods = "/api/v1/namespaces/testing/pods";
    private const string Apps = "/apis/apps/v1/namespaces/testing";
    private const string Sts = Apps + "/statefulsets/orders";
    private const string Deploy = Apps + "/deployments/orders";
    private const string Sets = Apps + "/replicasets";

    private static Openshift Login(TestHttpServer api)
    {
        OsPodEndpointHealthTests.Authenticate(api);
        return new()
        {
            Cluster = api.BaseAddress,
            Namespace = "testing",
            Username = "test",
            Password = "test",
        };
    }

    private static string Workload(string kind, int replicas) =>
        JsonSerializer.Serialize(
            new
            {
                apiVersion = "apps/v1",
                kind,
                metadata = new
                {
                    name = "orders",
                    uid = "workload",
                    generation = 2,
                },
                spec = new
                {
                    replicas,
                    selector = new
                    {
                        matchLabels = new { app = "orders" },
                        matchExpressions = new[]
                        {
                            new
                            {
                                key = "track",
                                @operator = "In",
                                values = new[] { "blue", "green" },
                            },
                        },
                    },
                },
                status = new
                {
                    replicas,
                    readyReplicas = replicas,
                    updatedReplicas = replicas,
                    availableReplicas = replicas,
                    observedGeneration = 2,
                },
            }
        );

    private static object Owner(string kind, string uid) =>
        new
        {
            apiVersion = "apps/v1",
            kind,
            name = "orders",
            uid,
            controller = true,
        };

    private static object Pod(string name, string uid, object owner, int port, int tcpPort) =>
        new
        {
            metadata = new
            {
                name,
                uid,
                ownerReferences = new[] { owner },
            },
            spec = new
            {
                containers = new[]
                {
                    new
                    {
                        name = "app",
                        ports = new[] { new { name = "web", containerPort = port } },
                        readinessProbe = new
                        {
                            httpGet = new
                            {
                                path = "/ready",
                                port = "web",
                                httpHeaders = new[]
                                {
                                    new { name = "X-Probe", value = "ready" },
                                    new { name = "Content-Type", value = "text/plain" },
                                },
                            },
                        },
                        livenessProbe = new { tcpSocket = new { port = tcpPort } },
                    },
                },
            },
            status = new
            {
                podIP = "127.0.0.1",
                conditions = new[] { new { type = "Ready", status = "True" } },
            },
        };

    private static string List(string kind, params object[] items) =>
        JsonSerializer.Serialize(new { kind, items });

    // Only the existing standalone actions without a workload rollout are exempt. New OpenShift
    // probes must expose the documented opt-in even if they introduce a new configuration type.
    private static IEnumerable<Type> OpenShiftProbes => typeof(OsRestartPods).Assembly.GetExportedTypes()
        .Where(t => t.Namespace == typeof(OsRestartPods).Namespace && !t.IsAbstract && typeof(IProbe).IsAssignableFrom(t))
        .Except([typeof(OsEditYamlConfigMap), typeof(OsExecuteCommandsInContainers), typeof(OsPodEndpointHealth)]);

    [TestCaseSource(nameof(OpenShiftProbes))]
    public void EndpointWaitIsDocumentedAndDisabledByDefault(Type probeType)
    {
        var config = probeType.GetProperty("Configuration")!.PropertyType;
        const string flag = nameof(OsUpdatePodsProbeConfig.WaitForPodEndpointHealth);
        var option = config.GetProperty(flag);
        Assert.That(option, Is.Not.Null, probeType.Name);
        Assert.That(option!.GetValue(Activator.CreateInstance(config)), Is.False);
        Assert.That(option.GetCustomAttribute<DefaultValueAttribute>()?.Value, Is.False);
        Assert.That(option.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description,
            Does.Contain("200").And.Contain("TCP").And.Contain("false"));

        var xml = XDocument.Load(Path.ChangeExtension(probeType.Assembly.Location, ".xml"));
        var docs = xml.Descendants("member").Single(m => (string?)m.Attribute("name") == $"T:{probeType.FullName}");
        Assert.That(docs.Element("summary")?.Value, Does.Contain(flag));
        Assert.That(docs.Element("qaas-docs")?.Attribute("group")?.Value, Is.Not.Null.And.Not.Empty);
    }

    private static IEnumerable<TestCaseData> WorkloadMutations()
    {
        foreach (var type in OpenShiftProbes.Where(t =>
            typeof(OsUpdatePodsProbeConfig).IsAssignableFrom(t.GetProperty("Configuration")!.PropertyType)))
        {
            if (type.Name.EndsWith("AndRestart"))
                yield return new TestCaseData(type, false);
            yield return new TestCaseData(type, true);
        }
    }

    [TestCaseSource(nameof(WorkloadMutations))]
    public void MutationRollsOnceAndWaitsForPodsFromThisUpdate(Type probeType, bool verifyEndpoints)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var restart = probeType.Name.EndsWith("AndRestart");
        var deployment = probeType.Name.Contains("Deployment");
        var kind = deployment ? "Deployment" : "StatefulSet";
        var path = deployment ? Deploy : Sts;
        var probe = (IProbe)Activator.CreateInstance(probeType)!;
        using var disposable = (IDisposable)probe;
        probe.Context = Globals.Context;
        var settings = new Dictionary<string, object>
        {
            ["Openshift"] = Login(api), ["ReplicaSetName"] = "orders",
            ["IntervalBetweenDesiredStateChecksMs"] = 1, ["TimeoutWaitForDesiredStateSeconds"] = 5,
        };
        if (verifyEndpoints) settings["WaitForPodEndpointHealth"] = true;
        if (probeType.Name.Contains("Scale"))
            settings["DesiredNumberOfPods"] = 1;
        else
        {
            settings["ContainerName"] = "app";
            if (probeType.Name.Contains("Image")) settings["DesiredImage"] = "same";
            else if (probeType.Name.Contains("Resources")) settings["DesiredResources"] = new { Requests = new { Cpu = "50m" } };
            else settings["EnvVarsToUpdate"] = new { FLAG = "enabled" };
        }
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(settings));
        Assert.That(probe.LoadAndValidateConfiguration(new ConfigurationBuilder().AddJsonStream(json).Build()), Is.Empty);

        var workload = JsonNode.Parse(Workload(kind, 1))!;
        workload["spec"]!["template"] = JsonNode.Parse(
            """{"metadata":{"annotations":{"existing":"keep"}},"spec":{"containers":[{"name":"app","image":"same"}]}}""");
        api.EnqueueJsonResponse("GET", path, workload.ToJsonString());
        const string marker = "qaas.smoketeam.io/last-mutation-id";
        api.Enqueue(async ctx =>
        {
            Assert.That(ctx.Request.HttpMethod, Is.EqualTo("PUT"));
            using var reader = new StreamReader(ctx.Request.InputStream);
            workload = JsonNode.Parse(await reader.ReadToEndAsync())!;
            var template = workload["spec"]!["template"]!;
            Assert.That(template["metadata"]!["annotations"]!["existing"]!.ToString(), Is.EqualTo("keep"));
            if (restart) Assert.That(template["metadata"]!["annotations"]![marker], Is.Not.Null);
            if (settings.ContainsKey("EnvVarsToUpdate")) Assert.That(template.ToString(), Does.Contain("enabled"));
            if (settings.ContainsKey("DesiredResources")) Assert.That(template.ToString(), Does.Contain("50m"));
            await TestHttpServer.WriteResponseAsync(ctx.Response, workload.ToJsonString(), HttpStatusCode.OK);
        });
        var rounds = 0;
        // A Ready pod returning 204 must be retried. A stale marker must never reach the endpoint.
        var requests = 0;
        foreach (var status in new[] { HttpStatusCode.NoContent, HttpStatusCode.OK })
            app.EnqueueJsonResponse("GET", "/ready", "", status, _ => requests++);
        var snapshots = new List<bool>();
        if (restart) snapshots.Add(false);
        if (verifyEndpoints) snapshots.Add(true);
        snapshots.Add(true);
        foreach (var current in snapshots)
        {
            api.Enqueue(ctx => TestHttpServer.WriteResponseAsync(ctx.Response, workload.ToJsonString(), HttpStatusCode.OK));
            if (deployment)
                api.EnqueueJsonResponse("GET", Sets, List("ReplicaSetList", new
                {
                    metadata = new { uid = "rs", ownerReferences = new[] { Owner("Deployment", "workload") } },
                }));
            api.Enqueue(ctx =>
            {
                rounds++;
                var pod = JsonNode.Parse(JsonSerializer.Serialize(Pod("orders-0", "uid",
                    deployment ? Owner("ReplicaSet", "rs") : Owner("StatefulSet", "workload"),
                    new Uri(app.BaseAddress).Port, ((IPEndPoint)tcp.LocalEndpoint).Port)))!;
                if (current)
                    pod["metadata"]!["annotations"] = workload["spec"]!["template"]!["metadata"]!["annotations"]!.DeepClone();
                return TestHttpServer.WriteResponseAsync(ctx.Response, List("PodList", pod), HttpStatusCode.OK);
            });
        }
        probe.Run([], []);
        Assert.That(rounds, Is.EqualTo(snapshots.Count));
        Assert.That(requests, Is.EqualTo(verifyEndpoints ? 2 : 0));
        Assert.That(tcp.Pending(), Is.EqualTo(verifyEndpoints));
    }

    [TestCase("OnDelete")]
    [TestCase("partition")]
    [TestCase("paused")]
    [TestCase("superseded")]
    public void RestartHonorsControllerStrategyAndConcurrentUpdates(string scenario)
    {
        using var api = new TestHttpServer();
        var deployment = scenario == "paused";
        var path = deployment ? Deploy : Sts;
        var resource = JsonNode.Parse(Workload(deployment ? "Deployment" : "StatefulSet", 1))!;
        var spec = resource["spec"]!;
        spec["template"] = JsonNode.Parse("""{"spec":{"containers":[{"name":"app"}]}}""");
        if (deployment) spec["paused"] = true;
        else if (scenario == "partition")
            spec["updateStrategy"] = JsonNode.Parse("""{"type":"RollingUpdate","rollingUpdate":{"partition":1}}""");
        else spec["updateStrategy"] = JsonNode.Parse("""{"type":"OnDelete"}""");
        var config = new OsChangeEnvVarsConfig
        {
            Openshift = Login(api), ReplicaSetName = "orders", EnvVarsToUpdate = new() { ["FLAG"] = "new" },
            IntervalBetweenDesiredStateChecksMs = 1, TimeoutWaitForDesiredStateSeconds = 5,
        };
        IProbe probe = deployment
            ? new OsChangeDeploymentEnvVarsAndRestart { Configuration = config, Context = Globals.Context }
            : new OsChangeStatefulSetEnvVarsAndRestart { Configuration = config, Context = Globals.Context };
        using var disposable = (IDisposable)probe;
        api.EnqueueJsonResponse("GET", path, resource.ToJsonString());
        if (scenario is "partition" or "paused")
        {
            Assert.That(() => probe.Run([], []), Throws.InvalidOperationException);
            return;
        }
        api.Enqueue(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            resource = JsonNode.Parse(await reader.ReadToEndAsync())!;
            resource["status"]!["updatedReplicas"] = 0;
            await TestHttpServer.WriteResponseAsync(ctx.Response, resource.ToJsonString(), HttpStatusCode.OK);
        });
        api.Enqueue(ctx =>
        {
            if (scenario == "superseded") resource["metadata"]!["generation"] = 3;
            return TestHttpServer.WriteResponseAsync(ctx.Response, resource.ToJsonString(), HttpStatusCode.OK);
        });
        if (scenario == "superseded")
        {
            Assert.That(() => probe.Run([], []), Throws.InvalidOperationException.With.Message.Contains("changed"));
            return;
        }
        var owner = Owner("StatefulSet", "workload");
        api.EnqueueJsonResponse("GET", Pods, List("PodList", Pod("orders-0", "old", owner, 1, 1),
            Pod("other-0", "other", Owner("StatefulSet", "unrelated"), 1, 1)));
        var deleted = false;
        api.EnqueueJsonResponse("DELETE", Pods + "/orders-0", "{}", assertBody: body =>
        {
            Assert.That(body, Does.Contain("old"));
            deleted = true;
        });
        api.Enqueue(ctx =>
        {
            resource["status"]!["updatedReplicas"] = 1;
            return TestHttpServer.WriteResponseAsync(ctx.Response, resource.ToJsonString(), HttpStatusCode.OK);
        });
        api.Enqueue(ctx =>
        {
            var pod = JsonNode.Parse(JsonSerializer.Serialize(Pod("orders-0", "new", owner, 1, 1)))!;
            pod["metadata"]!["annotations"] = resource["spec"]!["template"]!["metadata"]!["annotations"]!.DeepClone();
            return TestHttpServer.WriteResponseAsync(ctx.Response, List("PodList", pod), HttpStatusCode.OK);
        });
        probe.Run([], []);
        Assert.That(deleted, Is.True);
    }

    [TestCase("configmaps", "{}", "app=x")]
    [TestCase("configmaps", "{", "app=x")]
    [TestCase("configmaps", "[]", "app=x")]
    [TestCase("../pods", "{\"x\":1}", "app=x")]
    [TestCase("configmaps", "{\"x\":1}", " ")]
    public void InvalidObjectChangesFailDuringConfigurationBinding(string resource, string patch, string selector)
    {
        using var probe = new OsPatchObjectAndRestart { Context = Globals.Context };
        var settings = new OsPatchObjectAndRestartConfig
        {
            Openshift = new() { Cluster = "example", Username = "user", Password = "pass", Namespace = "test" },
            Resource = resource, MergePatch = patch, ApplicationLabels = [selector], Name = "settings",
        };
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(settings));
        Assert.That(probe.LoadAndValidateConfiguration(new ConfigurationBuilder().AddJsonStream(json).Build()), Is.Not.Empty);
    }

    [TestCase("yaml")]
    [TestCase("yaml", true)]
    [TestCase("core")]
    [TestCase("core", true)]
    [TestCase("grouped")]
    [TestCase("write failed")]
    [TestCase("missing path")]
    [TestCase("no pods")]
    public void ObjectChangePreflightsOwnersThenRestartsOnlyAfterSuccessfulWrite(string scenario, bool verifyEndpoints = false)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var requests = 0;
        app.EnqueueJsonResponse("GET", "/ready", "", assertRequest: _ => requests++);
        var settings = Login(api);
        var labels = new[] { "app=orders" };
        var yaml = scenario is "yaml" or "missing path";
        var grouped = scenario == "grouped";
        var owner = Owner("StatefulSet", "workload");
        var old = Pod("orders-0", "old", owner, 1, 1);
        api.EnqueueJsonResponse("GET", Pods, scenario == "no pods" ? List("PodList") : List("PodList", old));
        var deleted = false;
        if (scenario != "no pods")
        {
            api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
            const string mapPath = "/api/v1/namespaces/testing/configmaps/settings";
            const string map = """{"metadata":{"name":"settings"},"data":{"ConfigMap.yml":"feature: old"}}""";
            if (yaml) api.EnqueueJsonResponse("GET", mapPath, map);
            if (scenario != "missing path")
                api.EnqueueJsonResponse(yaml ? "PUT" : "PATCH", grouped ? Apps + "/deployments/settings" : mapPath,
                    map, scenario == "write failed" ? HttpStatusCode.Conflict : HttpStatusCode.OK,
                    assertBody: body => Assert.That(body, Does.Contain("new")));
            api.EnqueueJsonResponse("DELETE", Pods + "/orders-0", "{}", assertBody: body =>
            {
                Assert.That(body, Does.Contain("old"));
                deleted = true;
            });
            api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
            api.EnqueueJsonResponse("GET", Pods, List("PodList", Pod("orders-0", "new", owner,
                new Uri(app.BaseAddress).Port, ((IPEndPoint)tcp.LocalEndpoint).Port)));
        }
        IProbe probe = yaml
            ? new OsEditYamlConfigMapAndRestart
            {
                Context = Globals.Context, Configuration = new()
                {
                    WaitForPodEndpointHealth = verifyEndpoints,
                    Openshift = settings, ApplicationLabels = labels, ConfigMapName = "settings",
                    ValuesToEdit = new() { [scenario == "missing path" ? "missing" : "feature"] = "new" },
                },
            }
            : new OsPatchObjectAndRestart
            {
                Context = Globals.Context, Configuration = new()
                {
                    WaitForPodEndpointHealth = verifyEndpoints,
                    Openshift = settings, ApplicationLabels = labels, Name = "settings",
                    Group = grouped ? "apps" : null, Resource = grouped ? "deployments" : "configmaps",
                    MergePatch = """{"metadata":{"annotations":{"test":"new"}}}""",
                },
            };
        using var disposable = (IDisposable)probe;
        if (scenario is "write failed" or "missing path" or "no pods")
        {
            Assert.That(() => probe.Run([], []), Throws.Exception.With.Message.Contains(scenario switch
            {
                "no pods" => "No pods", "missing path" => "missing", _ => "Conflict",
            }));
            Assert.That(deleted, Is.False);
            return;
        }
        probe.Run([], []);
        Assert.That(deleted, Is.True);
        Assert.That(requests, Is.EqualTo(verifyEndpoints ? 1 : 0));
        Assert.That(tcp.Pending(), Is.EqualTo(verifyEndpoints));
    }

    [Test]
    public void RestartRequiresNewUidAndExact200FromItsDeclaredNamedPort()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        using var probe = new OsRestartPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                WaitForPodEndpointHealth = true,
                TimeoutWaitForDesiredStateSeconds = 10,
                IntervalBetweenDesiredStateChecksMs = 1,
            },
        };
        var old = Pod(
            "orders-0",
            "old",
            Owner("StatefulSet", "workload"),
            new Uri(app.BaseAddress).Port,
            ((IPEndPoint)tcp.LocalEndpoint).Port
        );
        var replacement = Pod(
            "orders-0",
            "new",
            Owner("StatefulSet", "workload"),
            new Uri(app.BaseAddress).Port,
            ((IPEndPoint)tcp.LocalEndpoint).Port
        );
        api.EnqueueJsonResponse("GET", Pods, List("PodList", old));
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
        api.EnqueueJsonResponse(
            "DELETE",
            Pods + "/orders-0",
            "{}",
            assertBody: body =>
                Assert.That(
                    JsonDocument
                        .Parse(body)
                        .RootElement.GetProperty("preconditions")
                        .GetProperty("uid")
                        .GetString(),
                    Is.EqualTo("old")
                )
        );
        foreach (var p in new[] { old, replacement, replacement })
        {
            api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
            api.EnqueueJsonResponse("GET", Pods, List("PodList", p));
        }
        var observed = 0;
        foreach (var code in new[] { HttpStatusCode.NoContent, HttpStatusCode.OK })
            app.EnqueueJsonResponse(
                "GET",
                "/ready",
                "",
                code,
                r =>
                {
                    Assert.That(r.Headers["X-Probe"], Is.EqualTo("ready"));
                    Assert.That(r.ContentType, Is.EqualTo("text/plain"));
                    observed++;
                }
            );
        probe.Run([], []);
        Assert.That(observed, Is.EqualTo(2));
        Assert.That(tcp.Pending(), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ScaleVerifiesDesiredPodsAndIgnoresAnUnrelatedOwner(bool deployment)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var config = new OsScalePodsProbeConfig
        {
            Openshift = Login(api),
            ReplicaSetName = "orders",
            DesiredNumberOfPods = 2,
            WaitForPodEndpointHealth = true,
            TimeoutWaitForDesiredStateSeconds = 10,
            IntervalBetweenDesiredStateChecksMs = 1,
        };
        var path = deployment ? Deploy : Sts;
        var kind = deployment ? "Deployment" : "StatefulSet";
        api.EnqueueJsonResponse("GET", path, Workload(kind, 1));
        api.EnqueueJsonResponse("PUT", path, Workload(kind, 2));
        api.EnqueueJsonResponse("GET", path, Workload(kind, 2));
        if (deployment)
            api.EnqueueJsonResponse(
                "GET",
                Sets,
                List(
                    "ReplicaSetList",
                    new
                    {
                        metadata = new
                        {
                            name = "orders-rs",
                            uid = "rs",
                            ownerReferences = new[] { Owner("Deployment", "workload") },
                        },
                    }
                )
            );
        var owner = deployment ? Owner("ReplicaSet", "rs") : Owner("StatefulSet", "workload");
        object Replica(string name, object parent) =>
            Pod(
                name,
                name,
                parent,
                new Uri(app.BaseAddress).Port,
                ((IPEndPoint)tcp.LocalEndpoint).Port
            );
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                Replica("surviving", owner),
                Replica("added", owner),
                Replica("unrelated", Owner(kind, "other"))
            ),
            assertRequest: r =>
                Assert.That(
                    r.QueryString["labelSelector"],
                    Is.EqualTo("app=orders,track in (blue,green)")
                )
        );
        var observed = 0;
        for (var i = 0; i < 2; i++)
            app.EnqueueJsonResponse("GET", "/ready", "ok", assertRequest: _ => observed++);
        if (deployment)
        {
            using var probe = new OsScaleDeploymentPods
            {
                Context = Globals.Context,
                Configuration = config,
            };
            probe.Run([], []);
        }
        else
        {
            using var probe = new OsScaleStatefulSetPods
            {
                Context = Globals.Context,
                Configuration = config,
            };
            probe.Run([], []);
        }
        Assert.That(observed, Is.EqualTo(2));
        Assert.That(tcp.Pending(), Is.True);
    }

    [Test]
    public void ScaleToZeroSucceedsWithNoOwnedPods()
    {
        using var api = new TestHttpServer();
        using var probe = new OsScaleStatefulSetPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ReplicaSetName = "orders",
                DesiredNumberOfPods = 0,
                WaitForPodEndpointHealth = true,
                TimeoutWaitForDesiredStateSeconds = 5,
            },
        };
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
        api.EnqueueJsonResponse("PUT", Sts, Workload("StatefulSet", 0));
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 0));
        var checkedPods = false;
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List("PodList"),
            assertRequest: _ => checkedPods = true
        );
        probe.Run([], []);
        Assert.That(checkedPods, Is.True);
    }

    [Test]
    public void IndependentSelectionChecksBothEndpointsOfAReplacement()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                SuccessMode = EndpointSuccessMode.Independent,
                Probes = Enumerable
                    .Range(0, 2)
                    .Select(_ => new PodEndpointConfig
                    {
                        Scheme = new()
                        {
                            Http = new() { Port = new Uri(app.BaseAddress).Port, Path = "/ready" },
                        },
                        TimeoutSeconds = 5,
                        PollIntervalMs = 1,
                    })
                    .ToArray(),
            },
        };
        foreach (var uid in new[] { "old", "new", "new", "new", "new" })
            api.EnqueueJsonResponse(
                "GET",
                Pods,
                List(
                    "PodList",
                    new
                    {
                        metadata = new { uid, name = "orders-0" },
                        status = new { podIP = "127.0.0.1" },
                    }
                )
            );
        var checks = 0;
        for (var i = 0; i < 3; i++)
            app.EnqueueJsonResponse("GET", "/ready", "ok", assertRequest: _ => checks++);
        probe.Run([], []);
        Assert.That(checks, Is.EqualTo(3));
    }

    [Test]
    public void AutoDiscoveryRejectsAPodWithoutSupportedChecks()
    {
        using var api = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new() { Openshift = Login(api), ApplicationLabels = ["app=orders"] },
        };
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                new
                {
                    metadata = new { name = "orders-0", uid = "new" },
                    status = new { podIP = "127.0.0.1" },
                    spec = new { containers = new[] { new { name = "app" } } },
                }
            )
        );
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains("orders-0 has no HTTP or TCP")
        );
    }

    [Test]
    public void RestartWithHealthEnabledFailsWhenNoPodsMatch()
    {
        using var api = new TestHttpServer();
        using var probe = new OsRestartPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                WaitForPodEndpointHealth = true,
            },
        };
        api.EnqueueJsonResponse("GET", Pods, List("PodList"));
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains("No pods")
        );
    }

    [Test]
    public void DiscoveryDeadlineExpiresWithNoMatchingPods()
    {
        using var api = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=missing"],
                TimeoutWaitForDesiredStateSeconds = 1,
                IntervalBetweenDesiredStateChecksMs = 10000,
            },
        };
        api.EnqueueJsonResponse("GET", Pods, List("PodList"));
        Assert.That(
            () => probe.Run([], []),
            Throws.TypeOf<TimeoutException>().With.Message.Contains("no matching pods")
        );
    }

    [TestCase("no owner", "no controller")]
    [TestCase("job", "Unsupported restart controller")]
    [TestCase("wrong rs", "no owning Deployment")]
    [TestCase("standalone rs", "no owning Deployment")]
    [TestCase("wrong parent", "no owning Deployment")]
    [TestCase("replaced deployment", "owner of the selected pods changed")]
    public void RestartChecksControllerIdentityBeforeDeleting(string scenario, string message)
    {
        using var api = new TestHttpServer();
        using var probe = new OsRestartPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                WaitForPodEndpointHealth = true,
            },
        };
        var refs = scenario switch
        {
            "no owner" => Array.Empty<object>(),
            "job" => [Owner("Job", "job")],
            _ => [Owner("ReplicaSet", "rs")],
        };
        object Replica(string uid) =>
            new
            {
                metadata = new
                {
                    uid,
                    name = uid,
                    ownerReferences = refs,
                },
            };
        api.EnqueueJsonResponse("GET", Pods, List("PodList", Replica("one"), Replica("two")));
        if (scenario is not ("no owner" or "job"))
        {
            var parent = scenario switch
            {
                "standalone rs" => Array.Empty<object>(),
                "wrong parent" => [Owner("Job", "job")],
                _ => [Owner("Deployment", "previous")],
            };
            api.EnqueueJsonResponse(
                "GET",
                Sets + "/orders",
                JsonSerializer.Serialize(
                    new
                    {
                        metadata = new
                        {
                            uid = scenario == "wrong rs" ? "other" : "rs",
                            ownerReferences = parent,
                        },
                    }
                )
            );
            if (scenario == "replaced deployment")
                api.EnqueueJsonResponse("GET", Deploy, Workload("Deployment", 2));
        }
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains(message)
        );
    }

    [TestCase("replaced", "was replaced")]
    [TestCase("unknown selector", "Unknown workload selector operator")]
    public void ReplacedWorkloadAndInvalidSelectorFailImmediately(string scenario, string message)
    {
        using var api = new TestHttpServer();
        using var client = api.CreateKubernetesClient();
        var json = System.Text.Json.Nodes.JsonNode.Parse(Workload("StatefulSet", 1))!;
        if (scenario == "unknown selector")
            json["spec"]!["selector"]!["matchExpressions"]![0]!["operator"] = "Bad";
        else
            json["metadata"]!["uid"] = "replacement";
        api.EnqueueJsonResponse("GET", Sts, json.ToJsonString());
        var wait = new WorkloadEndpointHealth(client, "testing", Globals.Logger);
        Assert.That(
            () =>
                wait.AfterUpdate(
                    new V1StatefulSet { Metadata = new() { Name = "orders", Uid = "workload" }, Spec = new() },
                    new OsScalePodsProbeConfig { DesiredNumberOfPods = 1, WaitForPodEndpointHealth = true },
                    restartPods: false
                ),
            Throws.InvalidOperationException.With.Message.Contains(message)
        );
    }

    [TestCase("Deployment")]
    [TestCase("StatefulSet")]
    public void ScaleWaitsThroughPartialControllerAndPodStatus(string kind)
    {
        using var api = new TestHttpServer();
        using var client = api.CreateKubernetesClient();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var path = kind == "Deployment" ? Deploy : Sts;
        foreach (
            var snapshot in new[]
            {
                "absent status",
                "zero",
                "wrong desired",
                "behind current",
                "behind update",
                "count",
                "terminating",
                "missing status",
                "missing conditions",
                "not ready",
                "ready",
            }
        )
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(
                Workload(
                    kind,
                    snapshot switch
                    {
                        "zero" => 0,
                        "wrong desired" => 2,
                        _ => 1,
                    }
                )
            )!;
            if (snapshot == "absent status")
                json["status"] = null;
            if (snapshot == "behind current")
                json["metadata"]!["generation"] = 3;
            if (snapshot == "behind update")
            {
                json["metadata"]!["generation"] = null;
                json["status"]!["observedGeneration"] = 1;
            }
            if (snapshot == "absent status")
                json["spec"]!["replicas"] = null;
            if (
                snapshot
                is "count"
                    or "terminating"
                    or "missing status"
                    or "missing conditions"
                    or "not ready"
                    or "ready"
            )
            {
                json["spec"]!["selector"] =
                    snapshot == "count"
                        ? new System.Text.Json.Nodes.JsonObject()
                        : System.Text.Json.Nodes.JsonNode.Parse(
                            """{"matchExpressions":[{"key":"a","operator":"Exists"},{"key":"b","operator":"DoesNotExist"},{"key":"c","operator":"NotIn","values":["d"]}]}"""
                        );
            }
            api.EnqueueJsonResponse("GET", path, json.ToJsonString());
            if (
                snapshot
                is "absent status"
                    or "zero"
                    or "wrong desired"
                    or "behind current"
                    or "behind update"
            )
                continue;
            var owner =
                kind == "Deployment" ? Owner("ReplicaSet", "rs") : Owner("StatefulSet", "workload");
            if (kind == "Deployment")
                api.EnqueueJsonResponse(
                    "GET",
                    Sets,
                    List(
                        "ReplicaSetList",
                        new { metadata = new { uid = "unowned" } },
                        new
                        {
                            metadata = new
                            {
                                uid = "rs",
                                ownerReferences = new[] { Owner(kind, "workload") },
                            },
                        }
                    )
                );
            var pod = JsonSerializer.SerializeToNode(
                Pod(
                    "pod",
                    "uid",
                    owner,
                    new Uri(app.BaseAddress).Port,
                    ((IPEndPoint)tcp.LocalEndpoint).Port
                )
            )!;
            if (snapshot == "terminating")
                pod["metadata"]!["deletionTimestamp"] = DateTime.UtcNow;
            if (snapshot == "missing status")
                pod["status"] = null;
            if (snapshot == "missing conditions")
                pod["status"]!["conditions"] = null;
            if (snapshot == "not ready")
                pod["status"]!["conditions"] = System.Text.Json.Nodes.JsonNode.Parse(
                    """[{"type":"Running","status":"True"},{"type":"Ready","status":"False"}]"""
                );
            api.EnqueueJsonResponse(
                "GET",
                Pods,
                snapshot == "count"
                    ? List("PodList", new { metadata = new { name = "unowned" } })
                    : List("PodList", pod),
                assertRequest: req =>
                    Assert.That(
                        req.QueryString["labelSelector"] ?? "",
                        Is.EqualTo(snapshot == "count" ? "" : "a,!b,c notin (d)")
                    )
            );
        }
        app.EnqueueJsonResponse("GET", "/ready", "ok");
        var metadata = new V1ObjectMeta { Name = "orders", Uid = "workload", Generation = 2 };
        new WorkloadEndpointHealth(client, "testing", Globals.Logger).AfterUpdate(
            kind == "Deployment"
                ? new V1Deployment { Metadata = metadata, Spec = new() }
                : new V1StatefulSet { Metadata = metadata, Spec = new() },
            new OsScalePodsProbeConfig
            {
                DesiredNumberOfPods = 1,
                WaitForPodEndpointHealth = true,
                TimeoutWaitForDesiredStateSeconds = 5,
                IntervalBetweenDesiredStateChecksMs = 1,
            },
            restartPods: false
        );
        Assert.That(tcp.Pending(), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IndependentSelectionRechecksMembershipAfterAllChecksPass(bool terminating)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                SuccessMode = EndpointSuccessMode.Independent,
                Probes = new[] { "/ready", "/live" }
                    .Select(path => new PodEndpointConfig
                    {
                        TimeoutSeconds = 5,
                        PollIntervalMs = 1,
                        Scheme = new()
                        {
                            Http = new() { Path = path, Port = new Uri(app.BaseAddress).Port },
                        },
                    })
                    .ToArray(),
            },
        };
        object Replica(bool deleting) =>
            new
            {
                metadata = new
                {
                    name = "orders",
                    uid = "uid",
                    deletionTimestamp = deleting ? DateTime.UtcNow : (DateTime?)null,
                },
                status = new { podIP = "127.0.0.1" },
            };
        var live = List("PodList", Replica(false));
        api.EnqueueJsonResponse("GET", Pods, live);
        api.EnqueueJsonResponse("GET", Pods, live);
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            terminating ? List("PodList", Replica(true)) : List("PodList")
        );
        var reconciled = false;
        api.EnqueueJsonResponse("GET", Pods, live, assertRequest: _ => reconciled = true);
        for (var i = 0; i < 2; i++)
            app.Enqueue(ctx =>
                TestHttpServer.WriteResponseAsync(ctx.Response, "ok", HttpStatusCode.OK)
            );
        probe.Run([], []);
        Assert.That(reconciled, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SelfSignedHttpsIsAcceptedOnlyForDiscoveredProbes(bool discover)
    {
        using var api = new TestHttpServer();
        using var tls = new TcpListener(IPAddress.Loopback, 0);
        tls.Start();
        var port = ((IPEndPoint)tls.LocalEndpoint).Port;
        var serving = TestHttpServer.ServeSelfSignedHttpsOnce(tls, allowClientRejection: !discover);
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                Probes = discover
                    ? null
                    :
                    [
                        new()
                        {
                            Scheme = new()
                            {
                                Http = new() { Port = port, UseTls = true },
                            },
                            TimeoutSeconds = 3,
                            RequestTimeoutSeconds = 2,
                            PollIntervalMs = 10000,
                        },
                    ],
                TimeoutWaitForDesiredStateSeconds = 3,
                IntervalBetweenDesiredStateChecksMs = 10000,
            },
        };
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                new
                {
                    metadata = new { name = "orders", uid = "uid" },
                    status = new { podIP = "127.0.0.1" },
                    spec = new
                    {
                        containers = new[]
                        {
                            new
                            {
                                name = "app",
                                readinessProbe = new { httpGet = new { scheme = "HTTPS", port } },
                            },
                        },
                    },
                }
            )
        );
        if (discover)
            probe.Run([], []);
        else
            Assert.That(
                () => probe.Run([], []),
                Throws.TypeOf<TimeoutException>().With.Message.Contains("SecureConnectionError")
            );
        await serving;
    }
}
