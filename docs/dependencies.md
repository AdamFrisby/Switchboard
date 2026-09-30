# Dependency and supply-chain review

Reviewed 2026-09-30. Direct runtime dependencies are restricted to three reputable packages from NuGet.org; ASP.NET Core, HTTP, cryptography, JSON and rate limiting use the .NET framework. No queue framework, ORM, logging exporter, agent SDK or test framework was added.

| Direct package | Exact version | Provenance and reason |
| --- | --- | --- |
| Microsoft.Data.Sqlite.Core | 10.0.12 | Microsoft SQLite provider; Core avoids implicitly selecting the old default native bundle |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.5 | Maintained SQLitePCLRaw bundle; selects current native SQLite distribution |
| ModelContextProtocol.AspNetCore | 2.2.0 | Official MCP C# SDK maintained with Microsoft; supports MCP2 2026-07-28 |

The locked net10.0 graph has 10 packages: the three direct packages, ModelContextProtocol/Core 2.2.0, Microsoft.Extensions.AI.Abstractions 10.8.3, SQLite 3.53.4, and SQLitePCLRaw config/core/provider 3.0.5. The AI abstractions are a transitive SDK dependency, not a model runtime or external inference connection.

The old `SQLitePCLRaw.lib.e_sqlite3` dependency line is not present. Selecting a Microsoft root package alone would not validate that native dependency; the explicit maintained bundle is intentional. Lock files record the complete resolved graph and NuGet content hashes. NuGet source mapping allows only the selected package families from NuGet.org. The uninstalled CI template restores in locked mode and treats warnings, including vulnerability/audit-source warnings, as errors.

Executed review commands:

```sh
dotnet restore Switchboard.slnx --locked-mode
dotnet list src/Switchboard/Switchboard.csproj package --vulnerable --include-transitive --format json
dotnet list src/Switchboard/Switchboard.csproj package --deprecated --include-transitive --format json
```

Full transitive vulnerability and deprecation queries were repeated for the operator/client slice on 2026-09-30 and returned no listed findings, and restore completed without audit warnings. This is a current advisory check, not proof that packages contain no defects. Recheck before deployment and after every update. Dependency updates are proposed by Dependabot and require review; template GitHub Actions are pinned to verified commit SHAs and checkout does not persist credentials.

Primary references:
- [Microsoft.Data.Sqlite.Core 10.0.12](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.12)
- [Microsoft custom SQLite guidance](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions)
- [SQLitePCLRaw bundle 3.0.5](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/3.0.5)
- [SQLite 3.53.4 native package](https://www.nuget.org/packages/SQLite/3.53.4)
- [SQLite security information](https://sqlite.org/cves.html)
- [MCP SDK source at pinned package commit](https://github.com/modelcontextprotocol/csharp-sdk/tree/6fa3825973949a9c4f0cd8af344e15a8db09dc35)

Licenses: this repository is MIT; Microsoft provider/abstractions are MIT, MCP SDK and SQLitePCLRaw are Apache-2.0, and SQLite is public domain. See package license metadata for redistribution obligations. No vendored third-party source is copied into the implementation.

The existing GitHub OAuth credential cannot create workflow files. The first push was rejected for missing workflow scope. No permission expansion was attempted; `docs/ci-template.yml` is a reviewed, uninstalled template. Hosted CI has not run. Install it as `.github/workflows/ci.yml` only after the owner authorizes the required workflow access. Local validation remains the current evidence.

Additional local checks: `dotnet nuget verify --all` passed for the three direct packages and native SQLite 3.53.4. The loaded Linux x64 SQLite binary reports version 3.53.4 (source ID `2026-07-24 19:02:57 bf7c7f30031888f4e796e429ab3978879485813aaca6f641c7b33e4e09459bcc`). Signature verification establishes signed package integrity/provenance; it is not a source-code security audit.

Optional real-client acceptance uses an operator-installed official GitHub Copilot CLI, outside the broker dependency graph. The tested 1.0.89 npm installation and integrity/advisory evidence are documented in [Copilot acceptance](copilot.md). No binary or npm dependency is vendored into this repository.
