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
- [Pod endpoint health checks](#pod-endpoint-health-checks)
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

## Pod endpoint health checks

`OsPodEndpointHealth` opens one connection using the standard `Openshift` settings, reads each
target pod's IP, and checks the endpoints listed in `Probes`. Each entry supplies its own port and
protocol. HTTP paths and status codes come from this configuration, so the endpoints can use
different ports and work even if the pod has no Kubernetes liveness or readiness probes.

```yaml
Sessions:
  - Name: VerifyApi
    Probes:
      - Name: WaitForApiHealth
        Probe: OsPodEndpointHealth
        ProbeConfiguration:
          Openshift:
            Cluster: https://api.example.test:6443
            Namespace: payments
            Username: <openshift-user>
            Password: <openshift-password>
            AllowInvalidServerCertificates: false
          SuccessMode: SameRound
          Probes:
            - PodName: payments-api-0
              ContainerName: api
              Scheme: http
              Path: /health/live
              Port: 8080
              TimeoutSeconds: 60
            - PodName: payments-api-0
              ContainerName: api
              Scheme: https
              Path: /internal/ready
              Port: 8443
              ExpectedStatusCodes: [200, 204]
              RequestTimeoutSeconds: 3
              PollIntervalMs: 500
            - PodName: payments-cache-0
              Scheme: tcp
              Port: 6379
```

**SameRound** (default) checks all entries concurrently and requires all of them to succeed in
the same round. Entries targeting the same pod share that round's API read. The shortest entry
deadline bounds the group, and the longest polling interval separates rounds.

**Independent** starts all entries together. Each stops on its first success and uses its own
deadline and polling interval. The action succeeds once every entry has passed. A permanent
error or an expired deadline fails the action and cancels remaining checks.

| Entry setting | Behavior |
| --- | --- |
| `PodName`, `Port` | Required. Port is a number from 1 to 65535 on the pod IP. |
| `ContainerName` | Optional. When supplied, the probe verifies that the named application container exists. Containers in the pod share its IP. |
| `Scheme` | Defaults to `http`. `http` and `https` send GET requests. `tcp` succeeds when the connection opens. |
| `Path` | HTTP request path, optionally with a query string. Defaults to `/`. Omit for TCP. |
| `ExpectedStatusCodes` | HTTP accepts 200–299 by default. An explicit list replaces that range, e.g. `[202]` or `[200, 204]`. Redirect responses are evaluated directly. Omit for TCP. |
| `TimeoutSeconds` | Total polling budget after OpenShift authentication, including pod reads, attempts and delays. Default 60 seconds. |
| `RequestTimeoutSeconds` | Maximum time for an individual GET or TCP connection, bounded by the polling deadline. Default 1 second. |
| `PollIntervalMs` | Delay after an unsuccessful attempt. Default 1000 milliseconds. |

Supply credentials through your normal QaaS configuration or use `UseGlobalDict: true` to
consume existing OS defaults. The health check preserves those defaults. The OpenShift identity
needs permission to get the target pods in `Openshift.Namespace`. Runner needs network access
to their IPs and ports. HTTPS endpoints must present certificates trusted by Runner for the pod
IP. `Openshift.AllowInvalidServerCertificates` applies only to the cluster connection.

Missing pods, terminating pods, pending IPs, failed connections, and unexpected HTTP statuses
are retried until the deadline. A missing explicitly named container or an API permission error
fails the action immediately. On timeout, inspect the session action failure for the target and
last observation.

### Local verification

Run `dotnet test --filter FullyQualifiedName~OsPodEndpointHealth` for HTTP and TCP loopback tests.
The fixture exercises the public hook through the standard OpenShift login using simulated OAuth
and Kubernetes API responses. To include real nginx HTTP and TCP endpoints in Docker on Windows:

```powershell
$fixture = docker run -d --rm -p 127.0.0.1::80 nginx:alpine
try {
    docker exec $fixture sh -c 'touch /usr/share/nginx/html/live /usr/share/nginx/html/ready'
    $env:QAAS_TEST_POD_HTTP_PORT = (docker port $fixture 80/tcp).Split(':')[-1]
    dotnet test --filter FullyQualifiedName~OsPodEndpointHealth
} finally {
    Remove-Item Env:QAAS_TEST_POD_HTTP_PORT -ErrorAction SilentlyContinue
    docker stop $fixture
}
```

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
