# Selective testing verification

The comparison started at `483f69e` and used Debug on .NET SDK 10.0.403. Discovery matched the baseline by full test name and multiplicity. The unit project was checked after the lane batch, after the remaining navigation and map moves, and after the speech and UI moves. The integration project was checked before migration and after each batch that moved its files or plugin pages.

| Discovery | Unit | Integration |
| --- | ---: | ---: |
| VSTest, including pre-enumerated theory rows | 2,457 | 25 |
| xUnit console, with each deferred theory represented once | 1,684 | 18 |

Each xUnit case has one registered `Group` matching its source directory and a `TestProject` trait matching its project. Every `CrossModule` case has at least one registered `Interface`. Listing each group independently and joining the results reproduced the unfiltered discovery list for each project.

| Group | Unit cases | Integration cases |
| --- | ---: | ---: |
| MapData | 132 | 0 |
| RouteGeometry | 169 | 0 |
| Lanes | 273 | 0 |
| Maneuvers | 426 | 0 |
| TrafficRules | 236 | 0 |
| GuidancePlayback | 142 | 0 |
| SpeechAssets | 111 | 0 |
| Runtime | 82 | 0 |
| Host | 2 | 11 |
| Replay | 15 | 0 |
| CrossModule | 96 | 7 |

## Regression coverage

The priority inspection covered the following unit classes and all 18 integration methods. The table shows the current method assignments before theory expansion. Each row retains the original test names.

| Unit test class | Module methods | Cross-module methods |
| --- | ---: | ---: |
| NavigationRuntimeTests | 3 | 16 |
| NavigationRouteStateTests | 16 | 1 |
| NavigationPlanningPipelineTests | 1 | 2 |
| NavigationStructurePlanTests | 7 | 8 |
| UnifiedRoutePlanningTests | 0 | 9 |
| WrapperRoundaboutProgressTests | 8 | 3 |
| MainLoopMapPublicationTests | 5 | 1 |
| MainLoopMapRetryTests | 7 | 3 |
| WarningPipelineTests | 8 | 9 |
| WarningPlanningPipelineTests | 1 | 1 |
| GuidanceCoordinatorTests | 14 | 2 |
| SpeechSequenceLifecycleTests | 6 | 3 |
| RouteAuditPlaybackTests | 0 | 4 |
| **Total** | **76** | **62** |

| Failure covered | Evidence after narrowing |
| --- | --- |
| A missing or renumbered prefab interface breaks lane continuity or slope sampling | The lane tests check matching, ambiguity, and exact missing-object keys. The slope sampler checks the same missing dependency and whether the renumbered slot joins the two passages. The roundabout handoff still checks the renumbered ring, permissions, and direction. |
| A map adoption leaves a route query stuck on its previous partial result | `ARealRoadQueryRetainsItsLocalPathThenConsumesTheNewWindowResultAsAWhole` still checks the exact missing road, retry, and completed two-road path. It supplies the route cursor index directly. The route-state and replay regressions cover SDK suffixes and duplicate nodes independently. |
| Paused or stale vehicle input produces a camera warning | The two TrafficRules methods now pass fixed vehicle snapshots to the warning pipeline with an observing planner. They require the pipeline to clear the plan and publish no warning. Both tests failed when the pause and age checks were removed temporarily, then passed with the checks restored. |
| Off-route vehicle position prevents the journey briefing | `StartAndReplanQueueImmediatelyEvenWhenVehicleIsFarOutsideTheRoute` uses a fixed distance and time estimate and still requires the start and replan notices. Distance and time calculation have separate RouteGeometry coverage. |
| A superseded replan affects playback cooldown or leaves an obsolete notice | The replan scenario keeps the journey-to-playback handoff. It reads the playback queue under the worker's lock after the first cue starts, so the test clock advances after the start timestamp is recorded. |
| Turn and camera warnings lose their shared playback priority | `SimultaneousTurnAndCameraUseTheExistingPlaybackPriority` still runs both inputs through the same runtime and playback coordinator. It checks that the turn execution cue precedes the camera warning. |
| SDK route nodes from a recording are rejected, or the Swedish speed limit falls back to the previous value | Each replay regression keeps its original assertions. The two methods are discoverable in RouteGeometry and TrafficRules. |
| The host fails to load the plugin or render the navigation page | Host-only discovery and local pages remain in Host. Loading the plugin and rendering its navigation page run under `HostPluginLoad`. The unit UI cases also exercised the diagnostics bindings, settings browser link, and packaged HTML. |

## Selection checks

- Empty and documentation-only worktrees reported that no tests ran. An unmapped code file in `docs/` reported its path and the explicit group option.
- Staged and unstaged changes and an untracked unit test selected their union. A staged rename between modules selected both paths. A staged deletion selected the old path.
- A committed lane change was selected against an explicit earlier base. An invalid base and a shared build configuration change produced actionable errors.
- The original `Lanes` run passed 395 VSTest cases. The `LaneRouteSeam` filter passed its two handoff cases. A duplicated group matched one execution of the explicitly named case. An unknown group and a valid filter with zero matches both exited with errors.
- The three cases that need a Kokoro model passed when rerun with a local model. That rerun also included the API theory row, for four passing cases.

## Build and execution comparison

For each comparison, a reversible source edit was applied to the same file before both runs. Both runs used Debug, warmed dependencies, `-NoRestore`, and the default configuration for optional model tests. Elapsed time covers the build and test run. The case count includes skips.

| Source change | Selection | Cases | Unit builds | Integration builds | Time |
| --- | --- | ---: | ---: | ---: | ---: |
| `NativeLaneSeamIndex.cs` | Lanes and the two lane interface handoffs | 423 | 1 | 0 | 32.8 s |
| `NativeLaneSeamIndex.cs` | `-TestScope All` | 2,511 | 1 | 1 | 51.3 s |
| `SpeechPackFormat.cs` | SpeechAssets | 166 | 1 | 0 | 36.2 s |
| `SpeechPackFormat.cs` | `-TestScope All` | 2,511 | 1 | 1 | 42.9 s |

MSBuild logged one output per project in each run, including the shared plugin and speech tool projects. Each full run passed 2,508 cases and skipped the same three optional model cases.

A reversible edit to `dev-host/LocalHost.cs` selected Host in both projects and `HostPluginLoad` in the integration project. The run passed two unit cases and 19 integration cases, with one build per project.

## Review follow-up

- The isolated Git fixture exercised staged, unstaged, untracked, renamed, and deleted submodule files. A HashFs source edit selected MapData and `MapArchiveReader`. A nested TruckLib edit required explicit full scope and reported its source path. Generated CSS and Gettext templates alone left the plan empty. Editing the Tailwind input still required full scope. The fixture also checked a changed gitlink and an explicit comparison base.
- Editing only `LaneMergeDetector.cs` selected Lanes and `LaneManeuverSeam`. Filtering that handoff to `RuntimeSchedulesMergeAndResumesRoadGuidanceAfterPassing` passed both theory rows.
- In the review follow-up, the survivor and blinker regressions and the short native merge theory moved to Lanes. The generic reduction guidance case was grouped under CrossModule at that stage. The unfiltered unit discovery names and multiplicity remained unchanged, and the Lanes run passed 399 cases.
- The full Debug run passed 2,508 cases and skipped the three cases that require a local Kokoro model.

## Test intent audit

The audit used the assertions to identify the failure each test covers and checked the originating commits for ambiguous cases. It updated 73 group assignments and five handoff tags. Thirty-five methods moved from CrossModule into their owning group. Two native return cases moved into CrossModule because their assertions follow real route or lane results through action planning and speech.

| Coverage reviewed | Basis for the assignment |
| --- | --- |
| Generic merge wording and a static plan's merge observation | `baccefa` and `0471fa1` introduced these regressions for physical lane reductions and static lane plans. The supplied navigation action and route scene support assertions on lane behavior. |
| Distance and wording of camera and lane previews | `c1f4ad1` distinguished normal camera stages from late discovery, which belongs to TrafficRules. `dad0a3e` introduced independent lane preview planning. Those tests start with a fixed lane action and check Maneuvers behavior. |
| Reuse of cached plans as position or SDK samples change | `6acffab` and `802da30` targeted structure and event plan caching. The tests assert Runtime's build counts and reuse of the existing plan. |
| Preparation and playback of speech | The controlled worker scenarios from `466ec79` assert queue and playback behavior in GuidancePlayback. The real worker request remains under `SpeechToolProtocol`; the tests for stored packs and recording-cache failures belong to SpeechAssets. |

Debug method signatures and bodies matched before and after the audit, as did all 2,482 VSTest discovery entries. The focused Lanes run passed six cases. The focused CrossModule run passed four cases covering lane guidance, the previous action's end, and the real speech worker. The full run passed 2,508 cases and skipped three optional Kokoro cases.
