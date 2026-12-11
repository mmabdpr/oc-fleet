# Core coverage

Verified on 2026-12-10 with a freshly generated coverage report.

## Command

```sh
dotnet restore --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build -p:CollectCoverage=true
```

The report is written to `artifacts/coverage/dotnet/coverage.cobertura.xml`. The rates below are read from that report.

## Results

| File | Line | Branch | Method |
| --- | --- | --- | --- |
| `src/OcFleet.Core/FleetValues.cs` | 100.00% (265/265) | 100.00% (223/223) | 100.00% (45/45) |
| `src/OcFleet.Core/FleetCapacity.cs` | 100.00% (176/176) | 100.00% (67/67) | 100.00% (32/32) |
| `src/OcFleet.Core/FleetRules.cs` | 100.00% (176/176) | 100.00% (74/74) | 100.00% (43/43) |
| `src/OcFleet.Core/FleetPostmortems.cs` | 100.00% (203/203) | 100.00% (80/80) | 100.00% (62/62) |
| `src/OcFleet.Core/FleetQuota.cs` | 100.00% (161/161) | 100.00% (98/98) | 100.00% (11/11) |
| `src/OcFleet.Core/FleetSyncModels.cs` | 100.00% (115/115) | 100.00% (22/22) | 100.00% (90/90) |
| `src/OcFleet.Core/FleetSyncStore.cs` | 100.00% (114/114) | 100.00% (70/70) | 100.00% (28/28) |

All seven files are at 100% line, branch, and method coverage. The test run passes 205 tests with no failures or skips. No production or test changes were required to reach these rates.

The only coverage exclusion is the generated compiled-model code in `src/OcFleet.Core/CompiledModels/`, configured in `Directory.Build.props`. Hand-written code has no coverage exclusions.
