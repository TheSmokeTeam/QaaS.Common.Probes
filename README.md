# QaaS.Common.Probes

Composable .NET probes for QaaS workflow setup and environment data/state manipulation.

[![CI](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml/badge.svg)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Line Coverage](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/eldarush/230976a49ce4605df251e5d3f0939c16/raw/line-coverage-badge.json)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Branch Coverage](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/eldarush/230976a49ce4605df251e5d3f0939c16/raw/branch-coverage-badge.json)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Docs](https://img.shields.io/badge/docs-qaas--docs-blue)](https://thesmoketeam.github.io/qaas-docs/)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

## Contents
- [Overview](#overview)
- [Packages](#packages)
- [Functionalities](#functionalities)
- [Protocol Support](#protocol-support)
- [Quick Start](#quick-start)
- [Pod HTTP health checks](#pod-http-health-checks)
- [Build and Test](#build-and-test)
- [Documentation](#documentation)

## Overview
This repository contains one solution: [`QaaS.Common.Probes.sln`](./QaaS.Common.Probes.sln).

The solution is split into a publishable NuGet package for shared probe implementations and a dedicated NUnit test project.

## Packages
| Package | Latest Version | Total Downloads |
|---|---|---|
| [QaaS.Common.Probes](https://www.nuget.org/packages/qaas.common.probes) | [![NuGet](https://img.shields.io/nuget/v/QaaS.Common.Probes?logo=nuget)](https://www.nuget.org/packages/qaas.common.probes) | [![Downloads](https://img.shields.io/nuget/dt/QaaS.Common.Probes?logo=nuget)](https://www.nuget.org/packages/qaas.common.probes) |

## Functionalities
### [QaaS.Common.Probes](./QaaS.Common.Probes/)
- OpenShift/Kubernetes probes for pod scaling, image/resource updates, env var mutation, config-map YAML edits, pod restarts, and command execution in containers.
- RabbitMQ probes for queue/exchange create/delete, binding create/delete, queue purge operations, definitions import/export, virtual-host/user management, and permission management through the management API.
- Redis probes for `FLUSHALL`, `FLUSHDB`, chunked key cleanup via `SCAN` + delete, arbitrary command execution, result-aware command chaining, and cursor-driven Redis command loops.
- MongoDB probes for collection cleanup.
- S3 probes for bucket object cleanup (optional prefix) and bucket deletion flows.
- SQL probes for table truncation in MSSQL, PostgreSQL, and Oracle.
- Elastic probes for index cleanup by index pattern and query string.
- Shared configuration objects and extensions used across probe implementations.

### [QaaS.Common.Probes.Tests](./QaaS.Common.Probes.Tests/)
- NUnit test project covering probe logic and branch behavior.
- Uses Moq-based test doubles for protocol/client interaction testing.

## Protocol Support
Supported operational targets in `QaaS.Common.Probes`:

| Family | Implementations |
|---|---|
| Container Orchestration | OpenShift/Kubernetes |
| Messaging / Queueing | RabbitMQ, RabbitMQ Management API |
| Databases / Cache | MongoDB, Redis, MSSQL, PostgreSQL, Oracle |
| Search / Indexing | Elasticsearch |
| Object Storage | S3 |

## Quick Start
Install package:

```bash
dotnet add package QaaS.Common.Probes
```

Update package:

```bash
dotnet add package QaaS.Common.Probes --version 1.0.0-alpha.2
dotnet restore
```

## Pod HTTP health checks

`KubernetesPodHttpHealth` polls the HTTP liveness or readiness endpoints declared on a named pod.
It uses the same OpenShift OAuth login and `Openshift.Namespace` settings as the other OS probes.
The OpenShift user needs permission to get the pod. Runner must also be able to reach its pod IP
and the configured application ports. A Service, ingress, or published port is unnecessary.

```yaml
Sessions:
  - Name: VerifyApi
    Probes:
      - Name: WaitForApiHealth
        Probe: KubernetesPodHttpHealth
        ProbeConfiguration:
          Openshift:
            Cluster: https://api.example.test:6443
            Namespace: payments
            Username: <openshift-user>
            Password: <openshift-password>
            AllowInvalidServerCertificates: false
          PodName: payments-api-0
          ContainerName: api
          Check: Both
          TimeoutSeconds: 60
          PollIntervalMs: 1000
```

Supply credentials through your normal QaaS configuration or set `UseGlobalDict: true` to
consume existing OS defaults. The health check preserves the session's saved defaults.
Omit `ContainerName` for a
single-container pod. Choose `Liveness`, `Readiness`, or `Both` (default). A single mode
requires only its own `httpGet` definition. In `Both` mode, both requests must return HTTP
200–399 in the same polling attempt. Redirect responses count by status and are never followed.
These are direct measurements from Runner; kubelet thresholds and Pod readiness gates do not participate.

The first attempt begins immediately after OpenShift login. Each attempt reads the pod again
and resolves the selected container's numeric or named ports, paths, schemes and HTTP headers.
The destination must be the pod IP. A virtual host can be set with a `Host` header. HTTPS
application endpoints require a certificate trusted by Runner; the OpenShift API certificate
setting applies only to the cluster connection.

`TimeoutSeconds` defaults to 60 and includes API reads, both endpoint requests and polling delays
after login. Each endpoint also has its Kubernetes `timeoutSeconds` (default 1 second).
`PollIntervalMs` defaults to 1000. Both settings must be positive. Missing pods, pending pod IPs,
unhealthy responses and transient connection failures are retried. Invalid probe definitions and
API permission errors fail the action immediately. Expiry raises a QaaS action failure with
the last observed outcome. No pod changes or container exec permissions are required.

### Local verification

Run the NUnit fixture with `dotnet test --filter FullyQualifiedName~KubernetesPodHttpHealthTests`.
It exercises the public hook against loopback OpenShift OAuth, a Kubernetes pod API fixture and
independent application endpoints. To also exercise real HTTP responses from a Docker container
on Windows, run the following from the repository root with Docker Desktop running.

```powershell
$fixture = docker run -d --rm -p 127.0.0.1::80 nginx:alpine
try {
    docker exec $fixture sh -c 'touch /usr/share/nginx/html/live /usr/share/nginx/html/ready'
    $env:QAAS_TEST_POD_HTTP_PORT = (docker port $fixture 80/tcp).Split(':')[-1]
    dotnet test --filter FullyQualifiedName~KubernetesPodHttpHealthTests
} finally {
    Remove-Item Env:QAAS_TEST_POD_HTTP_PORT -ErrorAction SilentlyContinue
    docker stop $fixture
}
```

The Docker test uses the same loopback OAuth and pod API fixtures. To verify a deployed
OpenShift cluster, run the YAML above against a pod with HTTP probes from a Runner with
pod-network access. Check the session action result for both a healthy pod and one whose
readiness endpoint stays unhealthy through the deadline.

## Build and Test
```bash
dotnet restore QaaS.Common.Probes.sln
dotnet build QaaS.Common.Probes.sln -c Release --no-restore
dotnet test QaaS.Common.Probes.sln -c Release --no-build
```

## Documentation
- Official docs: [thesmoketeam.github.io/qaas-docs](https://thesmoketeam.github.io/qaas-docs/)
- CI workflow: [`.github/workflows/ci.yml`](./.github/workflows/ci.yml)
- NuGet package: [QaaS.Common.Probes](https://www.nuget.org/packages/qaas.common.probes)
