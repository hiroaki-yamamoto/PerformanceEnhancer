---
id: spec
title: PerformanceEnhancer Detailed Technical Specification
type: reference
scope: project
description: >
  Detailed engineering specification for the PerformanceEnhancer RimWorld 1.7
  mod, covering architecture, settings schema, optimization module contracts,
  thread-safety rules, Missile Girl interoperability, UI, testing, and
  phased delivery derived from req and optimize_points.
created: 2026-12-26
updated: 2026-12-26
tags:
  - specification
  - architecture
  - performance
  - fps
  - tps
  - gc-pressure
  - rimworld-1.7
  - waylith
  - mod-settings
links:
  - "[[req]]"
  - "[[optimize_points]]"
---

# 1. Purpose and Scope

This document defines the detailed technical specification for
PerformanceEnhancer (hereafter, the MOD), a RimWorld performance optimization
mod targeting RimWorld `1.7.5041 rev1065`. It translates the requirements in
[[req]] and the verified static analysis in [[optimize_points]] into
implementable module contracts, configuration schemas, safety invariants, and
verification criteria.

## 1.1 Objectives

- Improve colony tick throughput (TPS), frame pacing (FPS), garbage collection
  (GC) pressure, and startup load time without altering vanilla gameplay
  semantics by default.
- Expose an independent Mod Settings toggle for every optimization.
- Design every cache, pool, and helper to be thread-safe and structurally
  ready for concurrent execution.
- Provide clean, native RimWorld UI for configuration and compatibility
  notices.
- Supersede Missile Girl (`vr.missilegirl`) optimizations where a faster,
  exact, thread-safe algorithm is possible, and cooperate safely where
  Missile Girl already provides a stronger or complementary approach.

## 1.2 Clean-Room Policy

- Overclock (Workshop ID `3828406061`) and Missile Girl (Workshop ID
  `3712928623`) may be studied solely for high-level concepts, problem
  identification, and compatibility boundaries.
- **No source code, IL, assets, or decompiled implementations** from either
  mod may be copied, adapted, or reused. Every patch and data structure in
  this MOD must be designed and implemented independently.

## 1.3 Non-Goals

- Patching non-patchable engine/third-party assemblies outside
  `Assembly-CSharp.dll` by default.
- Introducing non-native UI frameworks, custom styling themes, or unrequested
  gameplay balance changes.
- Enabling nondeterministic execution (such as parallel pawn ticks) by
  default.

# 2. Runtime Architecture and Constraints

Per [[optimize_points]], RimWorld `1.7.5041` runs on the Waylith
`.NET 10.0.15-waylithclr.dev` CoreCLR runtime with Brutal.Vulkan rather than
Unity/Mono.

## 2.1 Patchability Tiers

`RimWorld.runtimeconfig.json` sets:

- `WaylithClr.JitPatchableAssemblies`: `"Assembly-CSharp"` only.
- `WaylithClr.JitNoInlinePatchableIntoDynamicMethods`: `true`.

This establishes two strict boundaries:

- **Tier A (`Assembly-CSharp.dll`)**: Direct Harmony target. Because
  dynamic-method inlining is disabled, ultra-fine-grained Prefix/Postfix
  hooks incur measurable call overhead. Prefer coarse-grained entry hooks,
  algorithm replacements, or IL transpilers for tight inner loops.
- **Tier B (`RimWorld.dll`, `Waylith.dll`, `UnityStubs.dll`,
  `Waylith.UnityCompat.dll`, `Brutal.*.dll`, third-party libraries)**:
  Indirect/upstream only. Mitigate by lowering call volume and allocations
  originating from Tier A code; do not attempt brittle hooks against Tier B.

## 2.2 Runtime Compatibility Flags

The runtime enables `MonoStringHashCode`, `MonoFloatFormatPrecision`,
`FieldInjection` (`GCDescReserve=4`), `LaxCallvirt`, `LaxInterfaceDispatch`,
`LaxMemberSignatures`, and `CatchableAccessViolations`. Hot paths must avoid
unnecessary interface dispatch, string hashing, and float formatting.

## 2.3 Bundled Dependencies

- `CommunityToolkit.HighPerformance` (`8.4.2`) is already present in
  `RimWorld.deps.json` and may be used for zero-allocation buffer helpers
  where beneficial without adding external runtime bloat.
- `Lib.Harmony` (`3.0.0-rc.11`) is referenced with `ExcludeAssets="runtime"`
  so the game/loader supplies the runtime assembly.
- `Krafs.Rimworld.Ref` (`1.7.5028`) is used for compilation. Verify every
  patched method signature directly against `1.7.5041 rev1065` metadata
  before release, because the reference package trails the installed build.

# 3. Deliverable Layout and Repository Alignment

## 3.1 Required Mod Package Artifacts

Per [[req]], the distributable MOD package must contain:

```text
PerformanceEnhancer/
  About/
    About.xml                 # Mod metadata, packageId, version 1.7
    Preview.png               # Thumbnail texture describing the MOD
  Defs/
    ...                       # Accompanying Def files (runtime metadata)
  Languages/
    English/
      Keyed/
        PerformanceEnhancer.xml
    Japanese/                 # Optional localization matching keyed strings
      Keyed/
        PerformanceEnhancer.xml
  1.7/
    Assemblies/
      PerformanceEnhancer.dll # Release build output (embedded PDB, no deps)
  LoadFolders.xml             # Versioned folder mapping for 1.7
```

- `About.xml` must declare `supportedVersions` containing `1.7`, declare
  load-order metadata relative to Harmony (`brrainz.harmony`), and avoid hard
  dependencies on Missile Girl or Overclock.
- `Preview.png` must clearly represent the MOD as a RimWorld performance
  enhancement tool and follow Steam Workshop thumbnail sizing conventions.
- `Defs/` must include only Defs required by the runtime (e.g., mod-defined
  metadata or configurable throttling descriptors) without injecting gameplay
  entities.

## 3.2 Build and CI Configuration

Current repository build settings (`PerformanceEnhancer.csproj`):

- `TargetFramework`: `net10.0`
- `ImplicitUsings`: `enable`
- `Nullable`: `enable`
- `Version`: `1.7`
- `Release` output: `..\$(Version)\Assemblies\` with `Optimize=true`,
  `DebugType=embedded`, `AppendTargetFrameworkToOutputPath=false`,
  `AppendRuntimeIdentifierToOutputPath=false`, and
  `GenerateDependencyFile=false`.
- CI (`.github/workflows/test.yml`): runs `dotnet restore` and
  `dotnet test --no-restore -c Debug` on `ubuntu-latest`.

> [!WARNING]
> **Known Repository Mismatch**: `RimWorldMod.slnx` currently references
> `Source/Source.csproj`, while the project file on disk is
> `PerformanceEnhancer/PerformanceEnhancer.csproj`. Align the solution path
> (and add a pure-.NET unit test project) before enabling CI enforcement.

# 4. High-Level Architecture

The runtime assembly is organized around small, cohesive subsystems following
SOLID principles. Pure data structures and cache logic are decoupled from
RimWorld/Harmony adapters so they can be unit-tested on `ubuntu-latest` CI
without launching the game.

```mermaid
flowchart TD
  ModEntry["PerformanceEnhancerMod (Mod + UI)"]
    --> Settings["OptimizationSettings (Data)"]
  ModEntry --> Bootstrap["PatchBootstrap (Static Init)"]
  Bootstrap --> Compat["MissileGirlCompat (Runtime Detector)"]
  Bootstrap --> Registry["PatchModuleRegistry (IPatchModule[])"]
  Compat --> Registry
  Settings --> Registry
  Registry --> Harmony["Harmony Host (Per-Module Safe Apply)"]
  Harmony --> TierA["Tier A Patch Adapters (Assembly-CSharp)"]
  TierA --> Core["Core Infrastructure (Pure .NET, Unit-Testable)"]
  Core --> Caches["Map/Global Caches & Indices"]
  Core --> Pools["Scratch Lists, ArrayPools, Struct Helpers"]
  Core --> Lifecycle["Invalidation & Generation Counters"]
```

## 4.1 Core Subsystems

| Subsystem | Responsibility | RimWorld Dependency |
| --- | --- | --- |
| `Settings` | Stores all toggle flags, throttling intervals, and `ExposeData`. | `Verse.ModSettings` |
| `Compat` | Detects `vr.missilegirl` and active submodules; resolves mode. | `ModsConfig`, reflection fallback only at init |
| `Modules` | One `IPatchModule` implementation per optimization group. | Harmony + `Assembly-CSharp` |
| `Core.Caches` | Map-scoped flat arrays, bucket indices, versioned LRU/TTL caches. | None (generic / key-injected) |
| `Core.Pools` | `[ThreadStatic]` scratch lists, `ArrayPool<T>` wrappers. | None |
| `Core.Lifecycle` | Map/faction/pawn lifecycle hooks and atomic generation stamps. | Thin adapter layer |
| `UI` | Native `Listing_Standard` Mod Settings window and notices. | `Verse`, `RimWorld` |
| `Diagnostics` | Optional debug logging and lightweight hit/miss counters. | None (disabled by default) |

## 4.2 Module Contract

Every optimization implements a cohesive module descriptor so registration,
settings binding, compatibility gating, and failure isolation share a single
path:

```csharp
// Illustrative specification contract (not final compiled source).
public interface IPatchModule {
  string Id { get; }
  string SettingKey { get; }
  bool IsEnabled(OptimizationSettings settings);
  bool RequiresRestart { get; }
  CompatDecision ResolveCompat(MissileGirlState compat);
  PatchApplyResult Apply(Harmony harmony, OptimizationSettings settings);
  void OnWorldOrMapReset();
}
```

# 5. Cross-Cutting Engineering Standards

1. **Time/Space Trade-Off Rule**: Prioritize lower time complexity on all hot
   paths unless memory overhead becomes critical (per `general` skill rule 2).
   Bound all caches with explicit capacity, map scope, or generation expiry.
2. **Thread Safety**: Assume concurrent reads and parallel worker access for
   every shared cache, index, and pool (per `general` skill rule 6).
   - Never use unsynchronized static `Dictionary<K, V>` or shared static
     `List<T>` scratch buffers.
   - Use immutable snapshot replacement (`Volatile.Read`/`Write`),
     per-map partitioned locks (`ReaderWriterLockSlim` only where writes are
     rare), atomic version stamps (`Interlocked.Increment`), sharded
     `ConcurrentDictionary`, or `[ThreadStatic]` scratch buffers.
3. **Avoid Reflection on Hot Paths**: Resolve all Harmony targets, field
   refs, and delegate bindings once at patch initialization (per
   `refactoring` skill rule 3). Never invoke `MethodInfo.Invoke` or
   `FieldInfo.GetValue` inside tick or draw loops.
4. **Coarse-Grained Harmony Patching**: Because dynamic-method inlining is
   disabled on Waylith 1.7, avoid tiny high-frequency Prefix/Postfix hooks
   when a transpiler or coarse-grained replacement eliminates the overhead.
5. **Failure Isolation**: Apply each `IPatchModule` inside its own guarded
   initialization block. If a signature mismatch or exception occurs (e.g.,
   due to a game patch or conflicting mod), log a single clear error naming
   the module ID, skip only that module, and leave all other modules active.
6. **Zero Allocation on Cache Hit**: Cache lookup paths must avoid boxing,
   LINQ enumerators, closures, and `DefaultInterpolatedStringHandler`
   formatting.
7. **State Reset Safety**: Clear all map-scoped and world-scoped caches on
   map removal, save load, new game start, and return to main menu to prevent
   leaked references across sessions.
8. **Code Quality**: Follow `.editorconfig` formatting (`utf8`, `lf`,
   `indent_size = 2`, `max_line_length = 79`), SOLID principles, nullable
   reference type hygiene, and XML doc comments on public types/methods.

# 6. Functional Specification: Optimization Modules

All setting keys listed below belong to `OptimizationSettings`. Unless noted
otherwise, `Default` is `true` for low/medium-risk exact optimizations and
`false` for experimental behavior.

## 6.1 TPS Optimizations (`Assembly-CSharp.dll`)

### OPT-TPS-01: Reservation Lookup Indexing
- **Setting Key**: `EnableReservationIndex` (Default: `true`, Restart: Yes).
- **Target**: `Verse.AI.ReservationManager` (`CanReserve`, `CanReserveStack`,
  `Reserve`, `Release`, `ReleaseClaimedBy`, `ReleaseAllForTarget`,
  `Clear`, `ExposeData`).
- **Baseline Issue**: `CanReserve` (IL=609) and `CanReserveStack` (IL=333)
  linearly scan the flat reservation list ($O(R)$ per query, $O(P \cdot R)$
  per tick). `Reserve` (IL=739) allocates 2x `Reservation` and calls
  `Enumerable.ToList`.
- **Specification**:
  - Maintain a per-map target-keyed bucket index mapping a normalized target
    key (packed `(bool isThing, int thingIdOrCellIndex)`) to a small pooled
    list of active `Reservation` entries.
  - Replace `ToList` in `Reserve` with pre-sized or `[ThreadStatic]`
    temporary collection handling.
  - Synchronize index mutations on every add/remove/clear/`ExposeData` call;
    keep the vanilla list consistent for third-party mod inspection.
- **Complexity**: $O(R) \to O(1)$ amortized lookup; $O(R)$ auxiliary space.
- **Thread Safety**: Per-map `ReaderWriterLockSlim` or copy-on-write small
  bucket arrays swapped atomically.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Exact match against vanilla `CanReserve`/`CanReserveStack`
  across Thing targets, cell targets, stack counts, and save/load round-trips.

### OPT-TPS-02: Per-Cell Beauty Caching
- **Setting Key**: `EnableBeautyCellCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.BeautyUtility` (`CellBeauty`,
  `AverageBeautyPerceptible`, `FillBeautyRelevantCells`).
- **Baseline Issue**: Recomputes ~230 cells per pawn beauty check, invoking
  multiple stat, slot-group, terrain, and pollution lookups per cell.
- **Specification**:
  - Allocate a per-map flat `float[] beautyValues` and `int[] cellStamps`
    sized to `map.cellIndices.NumGridCells` (~250 KB for a 250x250 map for
    values, plus matching stamps).
  - Return cached value when stamp matches current map cell version and is
    within a bounded safety TTL (default: `1024` ticks).
  - Invalidate affected cell(s) on thing spawn/despawn, terrain/roof change,
    pollution change, and slot group change.
  - Keep `AverageBeautyPerceptible` sampling identical to vanilla.
- **Complexity**: $O(C_{rad} \cdot T_{cell}) \to O(C_{rad})$ on hit;
  $O(N_{cells})$ space.
- **Thread Safety**: Flat arrays with `Volatile.Read`/`Write` or atomic stamp
  checks; stale-value races resolved safely by version bump before recompute.
- **Missile Girl**: **Supersede & deprecate**. Do not use Missile Girl's
  reduced sample count or non-thread-safe `static Pawn curPawn` field.
- **Verification**: Exact numeric equality (`1e-5` tolerance) with vanilla
  `CellBeauty` after construction, deconstruction, filth, terrain, and
  pollution changes.

### OPT-TPS-03: Situational Thought & Colony Aggregate Caching
- **Setting Keys** (Default: `true`, Restart: Yes):
  - `EnableThoughtCache`
  - `EnableColonyAggregateCache`
  - `EnableStyleDominanceCache`
- **Target**: `RimWorld.SituationalThoughtHandler` (`UpdateAllMoodThoughts`,
  `CheckRecalculateSocialThoughts`), `ThoughtWorker_YoungstersMoodBase`,
  `ThoughtWorker_MyChildEnslaved`, `ThoughtWorker_StyleDominance`,
  `ThoughtWorker_Precept_AnimalBodySize`,
  `IdeoUtility::GetStyleDominanceFromCellsCenteredOn`.
- **Baseline Issue**: Linear scans matching existing thoughts ($O(S \cdot T)$),
  LINQ `Where`/`Count`/`Select` allocations, `DefaultInterpolatedStringHandler`
  allocations, and $O(P^2)$ colony-wide precept queries.
- **Specification**:
  - `EnableThoughtCache`: Index active situational thoughts by `ThoughtDef`
    (`Dictionary<ThoughtDef, Thought_Situational>` or pooled hash index) to
    replace linear matching; remove unnecessary string formatting when not
    logging.
  - `EnableColonyAggregateCache`: Maintain event-invalidated immutable
    snapshot records per `(Faction, Map)` for common colony-wide queries
    (child counts/moods, enslaved children, animal body size aggregates),
    invalidated on pawn spawn, despawn, death, faction change, age stage
    change, or slavery state change.
  - `EnableStyleDominanceCache`: Memoize floor style dominance per
    `TerrainDef` within each scan call rather than recomputing per cell.
- **Complexity**: $O(S \cdot T) \to O(S + T)$; $O(P^2) \to O(1)$ read;
  $O(C_{scan}) \to O(D_{floor})$ lookups.
- **Thread Safety**: Immutable snapshots swapped via `Volatile.Write`/`Read`;
  per-scan scratch maps allocated locally or from `[ThreadStatic]`.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Thought mood offsets and social thoughts match vanilla
  across colony growth, Ideology precepts, and Biotech child events.

### OPT-TPS-04: WorldPawn Tick & Quest-Reservation Indexing
- **Setting Key**: `EnableWorldPawnIndex` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.Planet.WorldPawns` (`WorldPawnsTick`,
  `GetSituation`, `PassToWorld`, `RemovePawn`, `Clear`).
- **Baseline Issue**: `GetSituation` repeatedly executes up to 10 expensive
  membership queries (quests, caravans, borrowed pawns, settlement trade
  lists) per off-map pawn; `WorldPawnsTick` emits `ProfilerBlock`/`ToString`/
  `String.Concat` calls if unguarded.
- **Specification**:
  - Maintain generation-stamped `HashSet<Pawn>` (or `ConcurrentDictionary`
    snapshot) indices for quest-reserved and faction-borrowed pawns, updated
    on quest add/end/state change and pawn world transitions.
  - Guard diagnostic string formatting in `WorldPawnsTick` behind active
    profiler/debug flags.
  - Do **not** adopt heuristic `defName.EndsWith("Addiction")` mothballing.
    Any optional aggressive mothballing policy must be explicitly separate
    and default `false`.
- **Complexity**: $O(W \cdot K) \to O(W)$ per tick.
- **Thread Safety**: Immutable snapshot swap refreshed when quest/world state
  version changes.
- **Missile Girl**: **Supersede** Soyuz mothball heuristics.
- **Verification**: Quest pawns, borrowed pawns, caravan members, and trader
  pawns retain identical `WorldPawnSituation` values to vanilla.

### OPT-TPS-05: Work Search Ordering & Allocation Reduction
- **Setting Key**: `EnableWorkSearchReorder` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.JobGiver_Work::TryIssueJobPackage`,
  `RimWorld.WorkGiver_DoBill::TryFindBestIngredientsHelper`,
  `Verse.Reachability::CanReach`.
- **Baseline Issue**: Map-wide fallback scans call expensive `CanReach` before
  cheap validity predicates; `TryIssueJobPackage` (16 `newobj`) and
  `TryFindBestIngredientsHelper` (6 `newobj`) allocate closures and lists
  frequently; `CanReach` uses `GenCollection.Any` and error string arrays.
- **Specification**:
  - Reorder candidate evaluation so cheap validity predicates (type, stock,
    reservation pre-check, forbidden/bill filters) run before `CanReach`.
  - Hoist/reuse region-search scratch buffers and replace LINQ/closure hot
    paths with `[ThreadStatic]` context structs where safe.
  - Guard error `string[]` allocations in `CanReach` so they execute only on
    failure/logging branches.
- **Complexity**:
  $O(C_{cand} \cdot (R_{bfs} + V_{cheap})) \to O(C_{cand} \cdot V_{cheap} +
  C_{valid} \cdot R_{bfs})$ where $C_{valid} \ll C_{cand}$.
- **Thread Safety**: All scratch buffers and context structs are strictly
  `[ThreadStatic]` or stack-allocated.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Chosen jobs and bill ingredients remain semantically
  equivalent to vanilla under varied work priorities and unreachable targets.

### OPT-TPS-06: Hauling Storage Filtering & Negative Caching
- **Setting Key**: `EnableHaulStorageCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.StoreUtility` (`TryFindBestBetterStoreCellFor`,
  `TryFindBestBetterNonSlotGroupStorageFor`, `IsGoodStoreCell`),
  `RimWorld.ListerHaulables::CellsCheckTick`.
- **Baseline Issue**: Repeatedly walks every cell in priority-ordered slot
  groups and invokes `CanReach`/reservation/fire checks for items with no
  valid destination.
- **Specification**:
  - Track a per-map atomic `storageVersion` counter incremented on storage
    item add/remove, filter/priority change, zone add/remove/resize, and
    reservation release on storage cells.
  - Maintain a per-slot-group free/available-cell bitset or index to skip
    full cells immediately.
  - Maintain a bounded negative cache keyed by `(Thing.thingIDNumber,
    storageVersion, factionId)` so unhaulable items exit in $O(1)$ until
    relevant storage state changes (with short periodic TTL safety fallback).
- **Complexity**: $O(H \cdot G \cdot C_{cells}) \to O(1)$ on negative-cache
  hit and reduced cell scan on positive search.
- **Thread Safety**: Atomic `storageVersion` (`Interlocked.Increment`) and
  sharded `ConcurrentDictionary` for negative cache entries.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Pawns still haul immediately when a stockpile opens,
  priority rises, or a blocking item moves.

### OPT-TPS-07: Stat Calculation Caching
- **Setting Key**: `EnableStatCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.StatWorker` (`GetValue`, `GetValueUnfinalized`,
  `GetOffsetsAndFactorsExplanation`).
- **Baseline Issue**: `GetValue` performs redundant dictionary lookups
  (`TryGetValue` + `ContainsKey` + indexer get/set) and allocates
  `StatCacheEntry` on miss; `GetValueUnfinalized` has 25 loops and 184 calls.
- **Specification**:
  - Replace multi-probe cache lookups with a single-probe lookup
    (`CollectionsMarshal.GetValueRefOrAddDefault` inside a sharded lock, or
    immutable bucket table) storing value structs without per-hit allocations.
  - Key cache entries by `(thingOrDefId, statDefIndex, applyPostProcess,
    relevantVersion)` where version bumps on equipment, apparel, hediff, gene,
    room, or trait changes (plus bounded TTL fallback for dynamic stats).
  - Leave `GetOffsetsAndFactorsExplanation` uncached in gameplay ticks;
    optimize only UI-triggered invocations if profiling warrants it.
- **Complexity**: Single $O(1)$ probe with zero allocation on cache hit.
- **Thread Safety**: Sharded map (`thingId & (Shards - 1)`) with per-shard
  synchronization or L1 `[ThreadStatic]` + versioned L2.
- **Missile Girl**: **Supersede & deprecate** `StatWorker_Patch`.
- **Verification**: Stat values match vanilla across equipment swaps, injuries,
  gene edits, room changes, and quality variations.

### OPT-TPS-08: Comfortable Temperature Range Caching
- **Setting Key**: `EnableComfortTempCache` (Default: `true`, Restart: Yes).
- **Target**: `Verse.GenTemperature::ComfortableTemperatureRange` overloads.
- **Baseline Issue**: Allocates 2x delegate, 2x `Enumerable.Sum`, and
  `new FloatRange` per call.
- **Specification**:
  - Cache `FloatRange` per pawn keyed by `thingIDNumber` and a per-pawn
    temperature-relevant version counter (bumped on apparel wear/remove,
    hediff/gene/equipment/life-stage change).
  - Compute misses using a direct indexed loop over worn apparel (zero LINQ,
    zero delegates).
  - Audit `EqualizeTemperaturesThroughBuilding` (IL=753, 6 loops, 57 calls)
    for follow-up loop/lookup reduction if profiling flags it.
- **Complexity**: $O(A_{apparel}) + \text{alloc} \to O(1)$ zero-alloc hit.
- **Thread Safety**: Sharded concurrent table keyed by `thingIDNumber`; no
  whole-dictionary clear every tick.
- **Missile Girl**: **Supersede & deprecate** Missile Girl's per-tick cleared
  static dictionary.
- **Verification**: Exact `FloatRange` match across apparel changes, pawns
  without apparel, animals, mechs, and Biotech xenotypes.

### OPT-TPS-09: Region Update Skip & PathFinder Pooling
- **Setting Keys** (Default: `true`, Restart: Yes):
  - `EnableRegionUpdateSkip`
  - `EnablePathFinderPooling`
- **Target**: `Verse.RegionListersUpdater` (`RegisterInRegions`,
  `DeregisterInRegions`), `Verse.PathFinder::FindPathNow`,
  `Verse.AI.Pawn_PathFollower::PatherTick`.
- **Baseline Issue**: `RegisterInRegions`/`DeregisterInRegions` remove and
  re-add pawns even when the region set is unchanged; `FindPathNow` allocates
  `new PathRequest[1]` on synchronous calls; `PatherTick` contains 3x
  `DefaultInterpolatedStringHandler` sites (audit guards).
- **Specification**:
  - `EnableRegionUpdateSkip`: Compare previous cached region reference/ID
    before executing deregister/register mutations; skip when unchanged.
  - `EnablePathFinderPooling`: Pool single-element `PathRequest[]` buffers via
    `[ThreadStatic]` slot or `ArrayPool<PathRequest>.Shared`, clearing
    references before return to avoid retaining pawn/map objects.
  - Audit and guard diagnostic string handlers in `PatherTick` behind active
    debug flags.
  - Secondary follow-up targets: `NeedNewPath`, `TryEnterNextPathCell` (2x
    `Stance_Cooldown` allocations), and `CostToMoveIntoCell` (per-cell
    collection enumeration).
- **Complexity**: $O(R_{touch}) \to O(1)$ on unchanged region; eliminates
  per-call `PathRequest[]` allocations.
- **Thread Safety**: Pooled arrays cleared on return and either
  `[ThreadStatic]` or `ArrayPool`-managed.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Region listers stay exact across teleports, door opens,
  and map edits; zero retained references after path calls.

### OPT-TPS-10: Minor Hot-Path Early Exits & Entity Caches
- **Setting Keys** (Default: `true`, Restart: Yes unless noted):
  - `EnableRepairableEarlyExit`
  - `EnableDeepDrillFastPath`
  - `EnableHungryPawnTickCache`
  - `EnableContainerPawnCache`
  - `EnableFactionPawnTypeCache`
  - `EnableHotPathDiagnosticGuards` (covers `TickList`, `TickManager`,
    `WealthWatcher`, and `SignalManager` dispatch audits)
- **Targets**:
  - `RimWorld.ListerBuildingsRepairable::UpdateBuilding`: Check
    `def.building.repairable` and `def.useHitPoints` before calling
    `ListFor` / `HashSetFor`.
  - `RimWorld.CompDeepDrill::CanDrillNow`: Short-circuit using cached biome
    bedrock resource before repeated `DeepDrillUtility.GetBaseResource` calls.
  - `RimWorld.WorkGiver_FeedBabyManually` & `WorkGiver_FeedPatient`: Cache
    hungry baby/patient pawn lists once per tick per map.
  - Container pawn cache: Cache pawns currently held inside containers until
    holder ownership changes.
  - Faction pawn type cache: Maintain filtered animal and mech sub-lists per
    faction rather than scanning all faction pawns.
  - Diagnostic guards & dispatch: Guard `DefaultInterpolatedStringHandler` /
    `ToString` formatting in `Verse.TickList::Tick` and
    `Verse.TickManager::DoSingleTick`; reduce boxing/allocations in
    `WealthWatcher::CalculateWealthItems` via reusable scratch list; skip
    no-op receivers where safe in `SignalManager::SendSignal`.
- **Thread Safety**: Per-map tick-stamped immutable snapshots for tick caches;
  event-synchronized copy-on-write lists for faction/container sub-lists.
- **Missile Girl**: **Supersede** `ListerBuildingsRepairable_Patch` and
  `CompDeepDrill_Patch`.
- **Verification**: Repair lists, deep drill availability, feeding jobs,
  wealth readouts, and signals match vanilla behavior.

### OPT-TPS-11: Alerts Throttling
- **Setting Key**: `EnableAlertThrottling` (Default: `true`, Restart: No).
- **Additional Setting**: `AlertUpdateIntervalTicks` (`int`, Default: `30`,
  Range: `1..240`).
- **Target**: `RimWorld.AlertsReadout` (`AlertsReadoutUpdate`,
  `AlertsReadoutOnGUI`).
- **Baseline Issue**: `AlertsReadoutUpdate` (IL=1639, 18 loops, 126 calls)
  re-evaluates all alerts continuously; `AlertsReadoutOnGUI` allocates
  `new Color` in UI loops.
- **Specification**:
  - Amortize alert recalculation using staggered per-alert tick intervals so
    work spreads evenly across frames/ticks rather than spiking together.
  - Allow per-alert disable/interval overrides in Mod Settings using native
    RimWorld UI controls (per [[req]]).
  - Cache static/computed `Color` structs in `AlertsReadoutOnGUI` to eliminate
    frame allocations.
- **Complexity**: Amortizes $O(A \cdot C_{alert})$ by factor of interval $I$.
- **Thread Safety**: Main-thread UI read; snapshot list swapped cleanly.
- **Missile Girl**: **Supersede or cooperate** with Proton module. When
  Missile Girl Proton is active and user opts to cooperate, defer alert
  throttling to Proton and display a status note in Mod Settings.
- **Verification**: Critical alerts still trigger within the configured
  interval; per-alert toggles persist across restarts.

### OPT-TPS-12: Experimental Parallel Pawn Ticks
- **Setting Key**: `EnableParallelPawnTicks` (Default: `false`, Restart: Yes).
- **Target**: Pawn tick loop (`Verse.TickList` / `Pawn.Tick` orchestration).
- **Baseline Issue**: Only 10 `Parallel.For`/`ForEach` sites exist in
  `Assembly-CSharp.dll`; pawn ticking is single-threaded.
- **Specification**:
  - **Opt-in only** due to RNG nondeterminism and third-party mod risks.
  - Phase 1 (prerequisite): Audit and isolate every known hazard site
    (`ThingOwnerUtility`, `ReservationManager`, `RegionListersUpdater`,
    `SituationalThoughtHandler`, `MapPawns`, `DesignationManager`,
    `MapDrawer`, `WealthWatcher`, `MemoryThoughtHandler`, `PawnRenderTree`).
  - Provide thread-safe `Rand` seeding/isolation per worker.
  - Route unsafe side effects (Sound playback, UI Messages, Letter firing,
    global collection mutations) through deferred main-thread commit queues
    drained immediately after the parallel barrier.
  - Warn users clearly in Mod Settings before enabling, and disable
    automatically if incompatible parallel-tick mods are detected.
- **Thread Safety**: Fork-join barrier per tick; no unsynchronized writes to
  shared map/world state.
- **Missile Girl**: Independent (verify RocketMan/Missile Girl compatibility
  before enabling).
- **Verification**: Multi-hour soak test with 200+ pawns, zero race
  exceptions, zero corrupted `ThingOwner`/reservation state, measurable TPS
  scaling on multi-core CPUs.

## 6.2 FPS and Rendering Optimizations (`Assembly-CSharp.dll`)

### OPT-FPS-01: Eliminate Enum Boxing in Section Layers
- **Setting Key**: `EnableSectionLayerUnbox` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.SectionLayer_TerrainEdges` (44 `box` total:
  `DrawCorners` 24, `DrawLoop` 18, `ShouldDrawLoop` 2) and
  `RimWorld.SectionLayer_SubstructureProps` (26 `box` total: `DrawCorners` 24,
  `Regenerate` 2).
- **Specification**: Transpile or replace boxed enum checks (such as
  `Enum.HasFlag`) with unboxed integer bitwise operations
  (`((int)mask & (int)flag) != 0`).
- **Complexity**: Same $O(C_{section})$, zero heap allocation per corner/edge.
- **Thread Safety**: Stateless pure arithmetic.
- **Verification**: Identical terrain edge and substructure mesh output; zero
  `box` instructions remaining in patched call sites.

### OPT-FPS-02: Section Layer Rebuild Allocation Pooling
- **Setting Key**: `EnableSectionLayerPooling` (Default: `true`,
  Restart: Yes).
- **Target**: `Verse.SectionLayer_EdgeShadows::Regenerate` (30 allocs),
  `Verse.SectionLayer_Terrain::Regenerate` (16 allocs),
  `Verse.SectionLayer_SunShadows::Regenerate` (12 allocs),
  `Verse.SectionLayer_LightingOverlay::GenerateLightingOverlay` (8 allocs),
  `Verse.SectionLayerGeometryMaker_Solid::MakeBaseGeometry` (9 allocs).
- **Specification**: Replace transient `new bool[]`, `new int[]`,
  `new Color32[]`, and closure allocations with `[ThreadStatic]` or
  `ArrayPool<T>` scratch buffers cleared/sliced to exact length before use.
  Do not leak pooled buffers across frames or leave dangling references.
- **Complexity**: Same asymptotic time, drastically reduced GC pauses on
  mining/building/roof edits.
- **Thread Safety**: `[ThreadStatic]` scratch buffers or `ArrayPool<T>`
  rent/return within `try/finally`.
- **Verification**: Visual parity of terrain, shadows, and lighting overlays;
  reduced allocation delta during rapid wall/mining rebuilds.

### OPT-FPS-03: Dynamic Draw & PawnRenderTree String Guards
- **Setting Key**: `EnableDrawStringGuards` (Default: `true`, Restart: Yes).
- **Target**: `Verse.DynamicDrawManager::DrawDynamicThings`,
  `Verse.PawnRenderTree::ParallelPreDraw`, `Verse.PawnRenderTree::Draw`.
- **Baseline Issue**: Per-frame `DefaultInterpolatedStringHandler` and
  `ProfilerBlock` constructions run proportional to visible pawn count.
- **Specification**: Guard profiler/debug string formatting behind an active
  profiler/debug flag; skip redundant hash recomputation when inputs are
  unchanged. Do not alter `DrawSilhouettes` (already uses `IJobParallelFor`
  in RimWorld 1.7).
- **Complexity**: Eliminates per-pawn per-frame string allocations.
- **Thread Safety**: Read-only debug flag check; safe for parallel pre-draw.
- **Verification**: Pawn rendering matches vanilla; profiling tools still show
  labels when explicitly enabled.

## 6.3 GC Pressure and Load-Time Optimizations (`Assembly-CSharp.dll`)

### OPT-GC-01: Zero-Allocation Collection & `ThingOwner` Helpers
- **Setting Key**: `EnableZeroAllocCollectionHelpers` (Default: `true`,
  Restart: Yes).
- **Target**: `Verse.ThingOwner<T>` (`TryAdd`: 10 `box`,
  `TryAddRangeOrTransfer`: 4 `box`, `ExposeData`: 2 `box`),
  `Verse.ThingOwnerUtility::GetAllThingsRecursively` (3 `box`),
  `Verse.GenCollection` (`TryRandomElementByWeight`,
  `RandomElementByWeight`, `TryRandomElement`).
- **Specification**: Replace boxing comparisons and LINQ wrappers with
  generic-constrained operations, `EqualityComparer<T>.Default`, and indexed
  loops (retaining exact `Rand` call count and selection order).
- **Thread Safety**: Stateless helpers with caller-owned or `[ThreadStatic]`
  lists.
- **Verification**: RNG determinism check confirms identical weighted sample
  outcomes for identical `Rand` seeds.

### OPT-GC-02: Zero-Allocation Radial Cell Enumeration
- **Setting Key**: `EnableZeroAllocRadial` (Default: `true`, Restart: Yes).
- **Target**: `Verse.GenRadial::RadialCellsAround` high-frequency callers
  (explosions, beauty, cover, fire, placement).
- **Specification**: Provide an internal `readonly struct
  RadialCellsEnumerator` iterating `GenRadial.RadialPattern` directly, and
  transpile verified hot callers to avoid `<RadialCellsAround>d__16`/`d__17`
  heap state machines.
- **Thread Safety**: Stack-only `struct` enumerator over read-only pattern
  table.
- **Verification**: Exact cell sequence order matches vanilla `GenRadial`.

### OPT-GC-03: Regex, Grammar & Rich-Text Caching
- **Setting Key**: `EnableTextAndGrammarCache` (Default: `true`,
  Restart: Yes).
- **Target**: `Verse.Grammar.Rule_String::.ctor` (27 Regex calls),
  `Verse.Grammar.GrammarResolver::ResolveAllFunctions` (26 Regex calls),
  `Verse.ColoredText::Resolve` / `StripTags`,
  `Verse.GenTypes::TryGetMixedAssemblyGenericType` (17 Regex calls).
- **Specification**:
  - Replace hot regex patterns with compiled/source-generated `Regex` or
    `ReadOnlySpan<char>` parsers.
  - Cache `ColoredText::Resolve` results in a bounded thread-safe LRU cache
    (default capacity: `2,048` entries) keyed by exact input string.
  - Cache resolved mixed-assembly generic type lookups permanently per
    session (type metadata is immutable after load).
- **Thread Safety**: Bounded LRU guarded by lightweight lock or sharded clock
  eviction; `ConcurrentDictionary` for `GenTypes`.
- **Verification**: Grammar output, rich-text formatting, and generic type
  resolution match vanilla on edge cases (nested tags, empty strings).

### OPT-GC-04: XML Load-Time Cache
- **Setting Key**: `EnableXmlLoadCache` (Default: `true`, Restart: Yes).
- **Target**: `Verse.LoadedModManager::ParseAndProcessXML`,
  `Verse.DirectXmlLoader::XmlAssetsInModFolder`.
- **Specification**:
  - Compute a deterministic content hash over active mod list order, mod
    versions, XML file paths/sizes/write times (or contents), and patch files.
  - Persist a versioned binary cache under the mod's config/cache directory;
    fall back transparently to vanilla parsing on any hash mismatch or error.
  - Yield completely when Missile Girl's Gagarin module is active.
- **Thread Safety**: Atomic write-to-temp-then-rename for cache files; safe
  against interrupted startups.
- **Missile Girl**: **Cooperate** (auto-yield when Gagarin is detected).
- **Verification**: Cold load produces valid cache; warm load matches vanilla
  `DefDatabase` output; editing any XML invalidates the cache immediately.

# 7. Tier B Mitigations and Out-of-Scope Boundaries

Because `RimWorld.dll`, `Waylith.dll`, `UnityStubs.dll`,
`Waylith.UnityCompat.dll`, `Brutal.*.dll`, and third-party libraries are
outside `JitPatchableAssemblies`, this MOD will **not** patch them directly.
Instead, it enforces these mod-side mitigations:

- **UI / ImGui (`RimWorld.dll`, `Brutal.ImGui.dll`)**: Minimize redundant
  `Widgets`/`GUI` text draws, avoid unnecessary `PortraitsCache`
  invalidations, and throttle Settings/Alert redraw work.
- **Rendering / Shaders (`Waylith.dll`, `UnityStubs.dll`)**: Reuse
  `MaterialPropertyBlock` instances, avoid `Graphics.Blit` and
  `Mesh.CombineMeshes` on hot paths, and minimize active
  `MonoBehaviour.OnGUI` hooks.
- **Upstream Reporting**: Document verified Tier B bottlenecks (e.g.,
  `TransparentDepthOrder::Compute` allocations, `TextureCacheStore::StoreLater`
  thread spawning, `AssetsTools.NET` legacy `LZ4ps` usage vs bundled
  `K4os.Compression.LZ4`) as upstream feedback rather than unsafe patches.

# 8. Missile Girl Interoperability and Deprecation Policy

Per [[req]], the MOD detects Missile Girl (`vr.missilegirl`) during startup
before applying patches and classifies every overlapping optimization:

| Area | Missile Girl Module | Action | Behavior When MG Is Installed |
| --- | --- | --- | --- |
| Beauty sampling (`TPS-02`) | Beauty patch | **Supersede** | Recommend disabling MG patch; apply PE exact cache if MG patch disabled/overridden. |
| WorldPawn mothball (`TPS-04`) | Soyuz | **Supersede** | Prefer PE exact reservation index; avoid double-patching when Soyuz is active. |
| Stat caching (`TPS-07`) | `StatWorker_Patch` | **Supersede** | Disable duplicate patch; warn user to turn off MG stat cache for PE thread-safe cache. |
| Comfort temp (`TPS-08`) | Temp cache patch | **Supersede** | Disable duplicate patch; warn user to turn off MG temp cache. |
| Repairable / Drill (`TPS-10`) | Repair/Drill patches | **Supersede** | Apply PE early-exit only once (skip duplicate hook if MG already patched). |
| Alert throttling (`TPS-11`) | Proton | **Cooperate / Supersede** | Yield to Proton when MG Proton is active unless user explicitly selects PE mode. |
| XML load cache (`GC-04`) | Gagarin | **Cooperate** | Automatically yield XML caching to Gagarin when detected. |

- **Detection Mechanism**: Check `ModsConfig.IsActive("vr.missilegirl")` once
  at startup, plus read-only checks for active Missile Girl sub-module flags.
- **No Silent Double-Patching**: Never stack two competing replacement
  patches on the same target method.
- **User Visibility**: In Mod Settings, display a concise native-style status
  line next to each affected toggle (`Active`, `Superseded (disable in MG)`,
  or `Yielded to Missile Girl`), plus a button to copy a diagnostic report.

# 9. Mod Settings and Native UI Specification

## 9.1 Native UI Design Rules

Per [[req]], `DoSettingsWindowContents` in `PerformanceEnhancerMod` must
strictly follow RimWorld's native UI style:

- Use `Listing_Standard`, `Widgets.CheckboxLabeled`,
  `Widgets.HorizontalSlider`, `Widgets.ButtonText`, `TabDrawer.DrawTabs`,
  and vanilla `Text.Font` / `GameFont.Small` / `GameFont.Tiny` styles.
- Organize settings into four native tabs to keep scrolling manageable:
  1. **TPS** (`OPT-TPS-01` through `OPT-TPS-11`)
  2. **FPS & GC** (`OPT-FPS-01..03`, `OPT-GC-01..04`)
  3. **Compatibility** (Missile Girl status, conflict hints, diagnostics)
  4. **Experimental** (`OPT-TPS-12` with explicit warning text)
- Show a subtle native restart banner whenever a restart-required setting is
  changed from the value applied at boot.
- Provide two native footer buttons: `Reset Defaults` and `Open Docs / Report`
  (or `Copy Compatibility Summary`).

## 9.2 Complete Settings Schema

| Setting Key | Type | Default | Restart | Group |
| --- | --- | --- | --- | --- |
| `EnableReservationIndex` | `bool` | `true` | Yes | TPS |
| `EnableBeautyCellCache` | `bool` | `true` | Yes | TPS |
| `EnableThoughtCache` | `bool` | `true` | Yes | TPS |
| `EnableColonyAggregateCache` | `bool` | `true` | Yes | TPS |
| `EnableStyleDominanceCache` | `bool` | `true` | Yes | TPS |
| `EnableWorldPawnIndex` | `bool` | `true` | Yes | TPS |
| `EnableWorkSearchReorder` | `bool` | `true` | Yes | TPS |
| `EnableHaulStorageCache` | `bool` | `true` | Yes | TPS |
| `EnableStatCache` | `bool` | `true` | Yes | TPS |
| `EnableComfortTempCache` | `bool` | `true` | Yes | TPS |
| `EnableRegionUpdateSkip` | `bool` | `true` | Yes | TPS |
| `EnablePathFinderPooling` | `bool` | `true` | Yes | TPS |
| `EnableRepairableEarlyExit` | `bool` | `true` | Yes | TPS |
| `EnableDeepDrillFastPath` | `bool` | `true` | Yes | TPS |
| `EnableHungryPawnTickCache` | `bool` | `true` | Yes | TPS |
| `EnableContainerPawnCache` | `bool` | `true` | Yes | TPS |
| `EnableFactionPawnTypeCache` | `bool` | `true` | Yes | TPS |
| `EnableHotPathDiagnosticGuards` | `bool` | `true` | Yes | TPS |
| `EnableAlertThrottling` | `bool` | `true` | No | TPS |
| `AlertUpdateIntervalTicks` | `int` | `30` | No | TPS |
| `PreferPeAlertThrottlingOverMg` | `bool` | `false` | No | Compat |
| `EnableSectionLayerUnbox` | `bool` | `true` | Yes | FPS |
| `EnableSectionLayerPooling` | `bool` | `true` | Yes | FPS |
| `EnableDrawStringGuards` | `bool` | `true` | Yes | FPS |
| `EnableZeroAllocCollectionHelpers` | `bool` | `true` | Yes | GC |
| `EnableZeroAllocRadial` | `bool` | `true` | Yes | GC |
| `EnableTextAndGrammarCache` | `bool` | `true` | Yes | GC |
| `EnableXmlLoadCache` | `bool` | `true` | Yes | Load |
| `EnableParallelPawnTicks` | `bool` | `false` | Yes | Exp |
| `EnableDebugDiagnostics` | `bool` | `false` | No | Compat |

Every setting is persisted via `Scribe_Values.Look` inside `ExposeData`.
All user-facing labels and tooltips are defined in
`Languages/English/Keyed/PerformanceEnhancer.xml`.

# 10. Save Compatibility and Failure Handling

- **Zero Save Footprint**: Caches and indices are strictly transient runtime
  structures. Removing the MOD from an existing save must not leave orphaned
  Def references, custom components, or broken `ExposeData` records.
- **Map/Save Lifecycle**: Hook game init, map finalize, map deconstruct, and
  return-to-menu transitions to clear all scoped caches immediately.
- **Fail-Safe Patching**: Any module whose Harmony patch throws during boot
  is marked `Failed` with the exception message captured for the Compatibility
  tab; gameplay continues using vanilla code for that module.
- **Cache Corruption Guard**: `EnableXmlLoadCache` validates a format magic
  header, MOD version, and content hash; mismatches silently regenerate the
  cache.

# 11. Testing, Benchmarking, and Acceptance Criteria

## 11.1 Automated Unit Tests (CI: `ubuntu-latest`)

Create a pure-`net10.0` test project (wired into `RimWorldMod.slnx` and
`.github/workflows/test.yml`) covering `Core.*` components without RimWorld
runtime dependencies:

- Bucket index add/remove/query/clear invariants (`OPT-TPS-01`).
- Flat grid stamp/TTL invalidation logic (`OPT-TPS-02`).
- Immutable snapshot swap and concurrent read/write stress tests
  (`OPT-TPS-03`, `OPT-TPS-04`, `OPT-TPS-10`).
- Negative cache versioning and eviction (`OPT-TPS-06`).
- Single-probe sharded cache concurrency and zero-leak checks (`OPT-TPS-07`,
  `OPT-TPS-08`).
- Bounded LRU thread-safety and determinism (`OPT-GC-03`).
- XML cache hash invalidation and atomic replacement (`OPT-GC-04`).
- `Settings` round-trip serialization defaults.

## 11.2 In-Game Verification & Benchmarks

Before tagging each release phase:

- Verify exact vanilla equivalence for beauty, reservations, stats, comfort
  temperature, `WorldPawnSituation`, radial sequences, and weighted RNG draws.
- Profile representative colonies (e.g., 20-pawn early game, 100-pawn mid
  game, 250+-pawn late game) measuring:
  - Tick duration (ms/tick and TPS).
  - Frame time (average ms and 1% low ms).
  - GC Gen0/Gen1/Gen2 collections and allocated bytes/sec.
  - Cold vs warm startup duration (for `OPT-GC-04`).
- Run a compatibility pass both standalone and alongside Missile Girl
  (`vr.missilegirl`) to verify zero double-patching errors.

## 11.3 Release Acceptance Criteria

- Every optimization listed in Section 6 has a working, independently
  toggleable Mod Settings entry.
- Zero warnings/errors from Harmony initialization on RimWorld `1.7.5041`.
- All unit tests pass in CI (`dotnet test --no-restore -c Debug`).
- No reused code from Overclock or Missile Girl.
- All UI elements conform strictly to RimWorld native UI styling.

# 12. Phased Implementation Roadmap

Aligned with the priorities in [[optimize_points]]:

| Phase | Included IDs | Deliverables | Exit Criteria |
| --- | --- | --- | --- |
| Foundation | Infra, Settings, Compat, UI | Aligned `.slnx`, `About.xml`, `Preview.png`, `OptimizationSettings`, native tabbed UI, unit test project | Mod loads cleanly in 1.7.5041; CI green |
| P0 (Core TPS) | `TPS-01`, `TPS-02`, `TPS-03`, `TPS-04`, `TPS-05`, `TPS-06` | Reservation/beauty/thought/world-pawn/work/haul optimizations | Vanilla parity verified; major TPS gain measured |
| P1 (High TPS & FPS) | `TPS-07`, `TPS-08`, `TPS-09`, `FPS-01`, `FPS-02`, `FPS-03` | Stat/temp/region/path caches, section unbox/pool, draw guards | MG supersession verified; lower GC & frame spikes |
| P2 (Steady Wins) | `TPS-10`, `TPS-11`, `GC-01`, `GC-02`, `GC-03` | Early exits, alert throttling, zero-alloc helpers, grammar/text cache | Per-alert native UI working; GC reduced |
| P3 (Startup) | `GC-04` | Hash-validated XML load cache w/ Gagarin yield | Warm load faster; invalidation tested |
| P4 (Experimental) | `TPS-12` | Opt-in parallel pawn ticks w/ hazard isolation | Default `false`; 200+ pawn soak test passed |

# 13. Sources and References

- Requirements baseline: [[req]]
- Reverse-engineering and complexity analysis: [[optimize_points]]
- Repository build & CI configuration:
  `PerformanceEnhancer/PerformanceEnhancer.csproj`, `RimWorldMod.slnx`,
  `.github/workflows/test.yml`, `.editorconfig`, `LICENSE.md`
- Project rules: `.agents/skills/general/SKILL.md`,
  `.agents/skills/doc/SKILL.md`, `.agents/skills/refactoring/SKILL.md`
