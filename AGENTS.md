# AGENTS.md

## What this repo is

- MSFramework: a DDD framework for .NET 10. Package names are `MSFramework.*`, but **namespaces are `MicroserviceFramework.*`** (`RootNamespace` in `src/MSFramework/MSFramework.csproj`).
- Three parts: framework packages in `src/MSFramework*`, a reference DDD app in `src/Sample/Ordering.*` (Domain/Application/Infrastructure/API), and a `dotnet new` template in `template/`.
- `MSFramework.sln` contains only `src/` and `tests/`. `template/` is built/packed only by the verify and publish scripts, never by `dotnet build` on the solution.
- Real CI is GitHub Actions (`.github/workflows/dotnet.yml`) on `master`. `azure-pipelines.yml` triggers on `main`, which does not exist — ignore it.

## Commands

- Build: `dotnet build` at root. Framework projects import `package.props`, which sets `GeneratePackageOnBuild=true`, so Release builds also produce `.nupkg` files.
- Tests (xunit, no external services — EF InMemory/Sqlite):
  - `dotnet test tests/MSFramework.Tests/MSFramework.Tests.csproj`
  - `dotnet test tests/MSFramework.AspNetCore.Test/MSFramework.AspNetCore.Test.csproj`
  - Single test: append `--filter "FullyQualifiedName~<TestName>"`.
- CI order: build → the two test projects above → `bash tests/verify-template.sh`. Run the template verification after any change to `template/` or to packed framework packages: it packs 6 framework projects plus the template into a temp local feed, installs the template into a **custom hive** (does not touch your global `dotnet new` templates), scaffolds an app, restores from the local feed, and runs its tests. Needs python3 and network access to nuget.org.
- `tests/Benchmark` is not run by CI.

## Versioning & release

- The version lives in `version.props` (`PackageVersion`). When bumping, update **both** `version.props` and `MSFrameworkVersion` in `template/Content/Directory.Packages.props` — `tests/verify-template.sh` fails the build if they diverge.
- Release: `publish.sh` needs `NUGET_SERVER`/`NUGET_KEY` env vars. Wrappers: `publish_nuget_packages.sh` (nuget.org), `publish_pt.sh`/`publish_tp.sh` (Gitea), `publish_my_packages.sh` (coding.net). `publish.sh` still references removed projects (`MSFramework.Dapr`, `DotNetCore.CAP.Dapr`) — those push lines fail under its `set -e`. `publish_template.sh` runs template verification before packing.

## Gotchas

- Each `src/*` csproj explicitly imports `../../package.props` (net10.0, packaging, `LangVersion latest`) and `../../version.props`. A new framework project must do the same. NuGet versions are managed centrally in the root `Directory.Packages.props`; csproj files only declare `PackageReference` without `Version`. The template has its own `template/Content/Directory.Packages.props` for scaffolded apps.
- The two source-generator projects (`MSFramework.Analyzers`, `MSFramework.Ef.Analyzers`) target `netstandard2.0`, not net10.0.
- `MSFramework.Ef.Design` is an empty shell kept only for NuGet continuity — do not add code to it.
- Own mediator, not MediatR: requests derive from `MicroserviceFramework.Mediator.Request`/`Request<TResponse>`; handlers implement `IRequestHandler<...>` with `HandleAsync` (not `Handle`).
- The paging extension lives in the `MSFramework.Ef` package but keeps the `MicroserviceFramework.Linq.Expression` namespace (Core must not depend on EF). Referencing Core alone does not provide EF paging.
- Compiled models are dead: `DbContextSettings.UseCompiledModel` is `[Obsolete]`（与软删除、多租户不兼容）and the `LoadModel` options extension is commented out — never wire up `dotnet ef dbcontext optimize`.
- `src/Sample/Ordering.*` is not dead code: `MSFramework.Tests` references `Ordering.Application`, so sample changes can break framework tests.
- The PostgreSql end-to-end test (`tests/MSFramework.AspNetCore.Test/EfPostgreSqlTest/RunTest.cs`) has its `[Fact]` commented out because it needs a live Npgsql server; everything else runs offline.
- Local Dapr run for the sample: `dapr run -f dapr.yaml` (appID `ordering-api`, port 5001, `APP_API_TOKEN=local-dev-token`, components in `dapr/components`).
- Read `docs/domain-modeling-and-ef-mapping.md` before changing aggregate/EF mapping behavior. Key rule: aggregates reference each other by Id only, and `OwnsOne`/`OwnsMany` mean "shared lifetime/value object", not "belongs to aggregate" — entities inside an aggregate keep normal `HasOne`/`HasMany` mapping.

## Code style (from .editorconfig)

- 4-space indent for C#, Allman braces, prefer `var`; primary constructors are the preferred DI style; records for DTOs/commands/queries/events; private fields underscore-prefixed in traditional constructors. No separate lint step — `.editorconfig` is the style contract.

## Conventions

- Conventional commits, frequently with Chinese scopes and subjects: `feat(框架): ...`, `fix(Ef): ...`; breaking changes append `!` (e.g. `feat(框架)!: ...`).
