# Sign-component associations

The scanner prepares the association cache synchronously when the mounted dataset starts. The cache contains map-sign UID or PPD instance UID and locator ordinal, paired with a road or prefab UID. Both directions are available in memory. The V1 association file is also used by V1.1. Normal window reads publish the native objects through GameDataManager, including signs inside compounds.

The build uses the sampled road reference and the individual PPD navigation curves, including instance geometry corrections. It registers each component's padded bounds in the 128 m XZ grid and retains every pair within 18 m of a real segment. At runtime, the scanner resolves each cached sign, competitor and required node against one GameDataManager publication. A component remains pending until all required lookups are ready. The main-loop retry coordinator follows only the pending components needed by the current window. Normal map loads advance the published data and allow retries to complete. For prefabs involved in sign projection, the scanner uses the same player-access geometry for navigation and projection. Road context and region rules remain part of the in-memory projection.

The archive paths, file stamps, mount order, map path and build version determine which persisted associations can be loaded. Update `SignComponentAssociations.BuildVersion` in the same commit as any change that can alter the pair set for identical inputs. Changes limited to applying traffic rules and projecting onto runtime lanes can reuse the existing associations. The SDK route index keeps its own file format version.

## Probe scans

Nearby scans, `--check-routes`, and `--speech-v1-budget` use the runtime cache format and mount identity by default. Probe stores the cache under `Cache/LinkEts2Nav/SignAssociations` beside its executable and reports cache preparation on stderr. Pass `--no-sign-cache` to skip reading the existing association cache and force the normal rebuild and publication. The startup rebuild preserves the normal runtime window and retry paths.

## Offline audit

```powershell
./scripts/audit-sign-associations.ps1 -GamePath '<ETS2 install>' -CacheDirectory '<empty cache directory>'
```

Pass `-GameLog` with a log captured while a profile is mounted to use its archive and mod order. The default uses installed official archives. Use `-Mode Candidates`, `-Mode Projection`, or `-Mode Cache` to run an individual stage. Use `-NoBuild` after building the Release probe. The cache stage starts two independent processes. An empty directory measures a build followed by a cache hit.

The candidate audit enumerates every sign/component combination with an independent bounds and segment oracle. Fixtures cover the inclusive 18 m limit, a one-float step outside it, negative coordinates, a grid line, a native sector crossing and disconnected polylines. Fixtures also exercise input and build-version invalidation, input changes during construction, cancellation, failed publication, PPD placement and duplicate evidence. The projection audit compares directed events, lane events, actions, world positions and mileage in four map windows against complete native geometry. It exercises ordinary neighbor loads and checks that reprojecting a published window requires zero additional resource reads. The map and retry tests load the sign and competitor in both orders and check that pending projections stay unpublished until the required objects arrive.

## V1 baseline measurements on ETS2 1.62.3.3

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

## V1.1 verification on ETS2 1.62.3.3

The existing V1 file loaded directly. A separate cold rebuild produced a byte-identical file with 1,158,547 pairs. In four map windows, ordinary neighbor loads settled all 16 initially pending components. The complete projections exercised 8,507 directed edges, 931 map sign events, 104 PPD events and 31 cross-sector competitors. Reprojecting the published data added zero resource reads.

The cold probe preparation took 38.903 s at a peak working set of 3,194.3 MiB. The cache-hit preparation took 4.302 s at 404.6 MiB peak.
