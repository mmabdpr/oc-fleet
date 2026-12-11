# Core coverage

Verified on 2026-12-10 with a freshly generated coverage report.

## Command

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build -p:CollectCoverage=true
```

The report is written to `artifacts/coverage/dotnet/coverage.cobertura.xml`. The rates below are read from that report.

## Results

| File | Line | Branch | Method |
| --- | --- | --- | --- |
| `src/OcFleet.Core/FleetValues.cs` | 100.00% (530/530) | 100.00% (446/446) | 100.00% (45/45) |
| `src/OcFleet.Core/FleetCapacity.cs` | 100.00% (352/352) | 100.00% (134/134) | 100.00% (32/32) |
| `src/OcFleet.Core/FleetRules.cs` | 100.00% (352/352) | 100.00% (148/148) | 100.00% (43/43) |
| `src/OcFleet.Core/FleetPostmortems.cs` | 100.00% (406/406) | 100.00% (160/160) | 100.00% (62/62) |
| `src/OcFleet.Core/FleetQuota.cs` | 100.00% (322/322) | 100.00% (196/196) | 100.00% (11/11) |
| `src/OcFleet.Core/FleetSyncModels.cs` | 100.00% (230/230) | 100.00% (44/44) | 100.00% (90/90) |
| `src/OcFleet.Core/FleetSyncStore.cs` | 100.00% (228/228) | 100.00% (140/140) | 100.00% (28/28) |

All seven files are at 100% line, branch, and method coverage. The test run passes 205 tests with no failures or skips. No production or test changes were required to reach these rates.

The only coverage exclusion is the generated compiled-model code in `src/OcFleet.Core/CompiledModels/`, configured in `Directory.Build.props`. Hand-written code has no coverage exclusions.
