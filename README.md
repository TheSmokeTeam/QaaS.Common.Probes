# QaaS.Common.Probes

Composable .NET probes for QaaS workflow setup and environment data/state manipulation.

[![CI](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml/badge.svg)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Line Coverage](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/eldarush/230976a49ce4605df251e5d3f0939c16/raw/line-coverage-badge.json)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Branch Coverage](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/eldarush/230976a49ce4605df251e5d3f0939c16/raw/branch-coverage-badge.json)](https://github.com/TheSmokeTeam/QaaS.Common.Probes/actions/workflows/ci.yml)
[![Docs](https://img.shields.io/badge/docs-qaas--docs-blue)](https://thesmoketeam.github.io/qaas-docs/)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

The [solution](./QaaS.Common.Probes.sln) contains the shared NuGet package and its NUnit test project. QaaS workflows use these probes to prepare environments, inspect infrastructure, and clean up resources.

## Packages
| Package | Latest Version | Total Downloads |
|---|---|---|
| [QaaS.Common.Probes](https://www.nuget.org/packages/qaas.common.probes) | [![NuGet](https://img.shields.io/nuget/v/QaaS.Common.Probes?logo=nuget)](https://www.nuget.org/packages/qaas.common.probes) | [![Downloads](https://img.shields.io/nuget/dt/QaaS.Common.Probes?logo=nuget)](https://www.nuget.org/packages/qaas.common.probes) |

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
