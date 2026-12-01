# Sign-component associations V1

The scanner prepares the association cache synchronously when the mounted dataset starts. The cache contains map-sign UID or PPD instance UID and locator ordinal, paired with a road or prefab UID. Both directions are available in memory. The native sector index locates the source records, including signs inside compounds, independently of the association payload.

The build uses the sampled road reference and the individual PPD navigation curves, including instance geometry corrections. It registers each component's padded bounds in the 128 m XZ grid and retains every pair within 18 m of a real segment. At runtime, the scanner retrieves every cached competitor and resolves the sign's rule before it projects onto directed paths and native lanes. For prefabs involved in sign projection, the scanner uses the same player-access geometry for navigation and projection. Road context and region rules remain part of the in-memory projection.

The archive paths, file stamps, mount order, map path and build version determine which persisted associations can be loaded. Update `SignComponentAssociations.BuildVersion` in the same commit as any change that can alter the pair set for identical inputs. Changes limited to applying traffic rules and projecting onto runtime lanes can reuse the existing associations. The native sector index has its own file format version.

## Probe scans

Nearby scans, `--check-routes`, and `--speech-v1-budget` use the runtime cache format and mount identity by default. Probe stores the cache under `Cache/LinkEts2Nav/SignAssociations` beside its executable and reports cache preparation on stderr. Pass `--no-sign-cache` to skip reading the existing association cache and force the normal rebuild and publication. The native UID index remains available for sector lookups.

## Offline audit

```powershell
./scripts/audit-sign-associations.ps1 -GamePath '<ETS2 install>' -CacheDirectory '<empty cache directory>'
```

Pass `-GameLog` with a log captured while a profile is mounted to use its archive and mod order. The default uses installed official archives. Use `-Mode Candidates`, `-Mode Projection`, or `-Mode Cache` to run an individual stage. Use `-NoBuild` after building the Release probe. The cache stage starts two independent processes. An empty directory measures a build followed by a cache hit.

The candidate audit enumerates every sign/component combination with an independent bounds and segment oracle. Fixtures cover the inclusive 18 m limit, a one-float step outside it, negative coordinates, a grid line, a native sector crossing and disconnected polylines. Fixtures also exercise input and build-version invalidation, input changes during construction, cancellation, failed publication, PPD placement and duplicate evidence. The projection audit compares directed events, lane events, actions, world positions, mileage and diagnostics in four map windows. It also repeats projection with reversed window order and with individual components that must supplement their sign sources and competitors by UID. It also repeats the native UID reads with the underlying sectors visited in a different order.

## ETS2 1.62.3.3 measurement

The installed official archive scan compared 736,618 sign positions, including 178,668 PPD locators, against 327,437 components with navigation geometry. Both candidate algorithms produced 1,158,547 identical pairs. The active profile with three mods produced an identical pair payload. Its projection samples exercised 8,507 directed edges, 931 map sign events, 104 PPD events and 31 competitors outside the initial window. The reordered read visited seven native sectors and resolved the same object placements.

| Initialization phase | Cold | Cache hit |
| --- | ---: | ---: |
| Read native map | 24.940 s | |
| Sample geometry and build grid | 2.823 s | |
| Match candidates | 2.044 s | |
| Write and validate association cache | 0.945 s | |
| Read cached pairs | | 0.835 s |
| Prepare native UID index | 28.462 s | 0.409 s |
| Total including shared definitions | 62.210 s | 4.037 s |
| Peak process working set | 3,306.2 MiB | 400.7 MiB |

The probe used the compact readers used by the navigation-only host. The totals include definition preparation and in-memory association indexes.
