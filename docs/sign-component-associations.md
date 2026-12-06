# Sign-component associations

The scanner prepares the cache synchronously when the mounted dataset starts. V2 stores a map-sign UID or PPD instance UID and locator ordinal paired with a single road or prefab UID. GameDataManager publishes native objects during normal window loads, including signs inside compounds.

The 128 m XZ grid finds components within 12.5 m of the GDM road half-widths or PPD navigation lines. Ownership uses the best admissible reference point per component and takes the lowest of those scores across competing components. Window projection resolves each sign's owner and actual dependencies against one GDM publication. The main-loop retry coordinator follows only pending components needed by the current window.

Roads share one set of sign events per direction. Prefabs keep events for each reachable pair of entry and exit lane slots. A route passage takes the intersection by sign identity and uses the shortest sampled lane as the reference for both geometry and stations. The speed-limit and city-entry consumers use that common reference independently of the observed lane.

The archive paths, file stamps, mount order, map path and build version determine which persisted associations can be loaded. Update `SignComponentAssociations.BuildVersion` in the same commit as any change that can alter the pair set for identical inputs. Changes limited to applying traffic rules and projecting onto runtime lanes can reuse the existing associations. The SDK route index keeps its own file format version.

## Probe scans

Nearby scans, `--check-routes`, and `--speech-v1-budget` use the runtime cache format and mount identity by default. Probe stores the cache under `Cache/LinkEts2Nav/SignAssociations` beside its executable and reports cache preparation on stderr. Pass `--no-sign-cache` to skip reading the existing association cache and force the normal rebuild and publication. The startup rebuild preserves the normal runtime window and retry paths.

## Offline audit

```powershell
./scripts/audit-sign-associations.ps1 -GamePath '<ETS2 install>' -CacheDirectory '<empty cache directory>'
```

Pass `-GameLog` with a log captured while a profile is mounted to use its archive and mod order. The default uses installed official archives. Use `-Mode Candidates`, `-Mode Projection`, or `-Mode Cache` to run an individual stage. Use `-NoBuild` after building the Release probe. The cache stage starts two independent processes. An empty directory measures a build followed by a cache hit.

The candidate audit checks a deterministic sample against unindexed ownership enumeration. Fixtures cover the inclusive 12.5 m limit, a one-float step outside it, negative coordinates, a grid line, a native sector crossing, disconnected polylines, input and build-version invalidation, cancellation, PPD placement, and duplicate evidence. The projection audit checks window-order independence and records a digest of route projections. It verifies the surveyed Tordesillas direction, checks that reprojecting published data requires zero additional resource reads, and exercises ordinary neighbor loads. The integration tests resolve the owner after normal publication of the sign in either sector-loading order.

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

## V2 verification on ETS2 1.62.3.3

Starting with only the V1 file present, the probe read 736,618 sign placements and built 454,877 unique associations. The next process used the V2 file. Both produced the same projection digest across six windows. The audit compared 11,933 directed passages, including 1,358 map sign events and 90 PPD events. All 11 initially pending components resolved through normal neighbor loads. Resolving owner dependencies after publication and recomputing published projections added zero resource reads. The windows contained seven active camera hookups on map signs.

The cold preparation completed in 71.572 s at 4,164.2 MiB peak. Cache-hit preparation completed in 3.909 s at 326.8 MiB peak.

## V2.0.1 reference mileage

The main route matcher identifies the visit on the original geometry. City previews and camera speed estimates then project the relevant world positions directly onto the fixed reference of those visits in three dimensions. The cache build version stays at 2.

The projection audit replays the official prefab 4B0EDD58EA2C072D from interface 0 to interface 2 using poses sampled from its two native lane paths. Both slot pairs 2->0 and 2->1 use the shared city-entry station of 62.1014 m. The lane-change replay keeps one city announcement.
