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
updated: 2026-12-28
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
- `Lib.Harmony` (`3.0.0-rc.13`) is referenced with `ExcludeAssets="runtime"`
  so the game/loader supplies the runtime assembly.
- `Krafs.Rimworld.Ref` (`1.7.5041`) is used for compilation, matching the
  installed `1.7.5041 rev1065` build metadata. Still verify patched method
  signatures whenever RimWorld updates to a newer revision.

# 3. Deliverable Layout and Repository Alignment

## 3.1 Required Mod Package Artifacts

Per [[req]], the distributable MOD package must contain:

```text
PerformanceEnhancer/
  About/
    About.xml                 # Mod metadata, packageId, version 1.7
    Preview.png               # Thumbnail texture describing the MOD
  Defs/
    OptimizationDefs.xml      # Runtime metadata Defs (OptimizationModuleDef)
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
- `RimWorldMod.slnx` wires `PerformanceEnhancer/PerformanceEnhancer.csproj`
  and the pure-`net10.0` unit test project
  `PerformanceEnhancer.Tests/PerformanceEnhancer.Tests.csproj`.
- `PerformanceEnhancer/Defs/OptimizationModuleDef.cs` compiles into
  `PerformanceEnhancer.dll` so RimWorld resolves the
  `<PerformanceEnhancer.Defs.OptimizationModuleDef>` entries in
  `Defs/OptimizationDefs.xml`.
- CI (`.github/workflows/test.yml`): runs `dotnet restore` and
  `dotnet test --no-restore -c Debug` on `ubuntu-latest`.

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
| `Compat` | Lock-free (`Interlocked.CompareExchange`) startup detector for `vr.missilegirl` submodules. | `ModsConfig`, startup reflection only |
| `Defs` | `OptimizationModuleDef` metadata descriptor compiled into the mod DLL. | `Verse.Def` |
| `Modules` | `IPatchModule`, `PatchModuleBase`, `HarmonyPatchHelper` (arity/overload/priority/owner-prefix helpers), lock-free `PatchModuleRegistry` (`FrozenDictionary` + immutable results/modules snapshots), `PawnStatInvalidationHooks`, `ParallelPawnTickModule` (2 partials: Core + `SectionB`), `ParallelHazardGuards` (16 cohesive partials), and concrete modules. | Harmony + `Assembly-CSharp` |
| `Core.Caches` | Map-scoped lock-free AoS per-cell seqlock grids (`StampedFloatGrid`), atomic bucket index, sharded 64-bit versioned/negative caches (`CollectionsMarshal`), array-backed intrusive LRU (wait-free `Count`), zero-alloc SHA-256 XML manifest hashing (`InvariantCulture` scanner). | None (generic / key-injected) |
| `Core.Collections` | Single-pass zero-allocation weighted selection (`stackalloc`/`ArrayPool`) and inlined radial offset struct enumerator. | None |
| `Core.Compat` | Immutable `CompatStatus`, `CompatDecision`, and `MissileGirlState` policy models. | None |
| `Core.Pools` | `[ThreadStatic]` scratch lists and rotating cleared array slots. | None |
| `Core.Lifecycle` | Atomic monotonic `GenerationCounter` stamps. | None |
| `Core.Parallel` | 15 primitives: `DeferredCommitQueue`, `DualListSnapshotCache<T>`, `JobTickGate`, `ListSnapshotCache<T>`, `OptimisticSearchCoordinator`, `ParallelPawnDispatcher` (`Dispatch`/`DispatchIndexed` + adaptive `ChunkIndexCounter`), `ParallelTickContext`, `ParallelWorkerPool` (Dekker `Sleeping` wakeups), `PathFinderTaskCoordinator<TBatch, TState, TOutput>` (lock-free `ConcurrentStack` pool), `SituationalThoughtCoordinator<TThought>` (packed atomic state), `StaggeredAlertScheduler`, `ThreadLocalBfsState<TNode>`, `TickListBucketHelper`, `VersionedSnapshotSlot<T>` (fully lock-free/wait-free), and `WorkerSeedProvider`. | None |
| `Core.Settings` | Centralized setting defaults, bounds, and TTL constants (`SettingsDefaults`). | None |
| `Core.Utils` | Allocation-free bitwise `EnumFlagHelper`. | None |
| `Core.Diagnostics` | Lightweight lock-free hit/miss counters (`ModuleDiagnostics`, inlined disabled fast path, off by default). | None |
| `UI` | Native `Listing_Standard` tabbed Mod Settings window (`SettingsWindowDrawer`). | `Verse`, `RimWorld` |

## 4.2 Module Contract

Every optimization implements `IPatchModule` (via `PatchModuleBase`) so
registration, settings binding, compatibility gating, and failure isolation
share a single path:

```csharp
public interface IPatchModule {
  string Id { get; }
  string SettingKey { get; }
  bool RequiresRestart { get; }
  bool IsEnabled(OptimizationSettings settings);
  CompatDecision ResolveCompat(
    MissileGirlState compat,
    OptimizationSettings settings);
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
- **Target**: `Verse.AI.ReservationManager` (mutation sync postfixes on
  `Reserve`, `Release`, `ReleaseAllForTarget`, `ReleaseClaimedBy`,
  `ReleaseAllClaimedBy`, `ExposeData`; $O(1)$ lookup prefixes on
  `IsReserved`, `ReserversOf`, `IsReservedByAnyoneOf`, `TryGetReserver`;
  fast-exit prefix on `CanReserve` when target bucket is empty).
- **Baseline Issue**: `CanReserve` (IL=609) and `CanReserveStack` (IL=333)
  linearly scan the flat reservation list ($O(R)$ per query, $O(P \cdot R)$
  per tick). `Reserve` (IL=739) allocates 2x `Reservation` and calls
  `Enumerable.ToList`.
- **Specification**:
  - Maintain a per-manager `ReservationBucketIndex<Reservation>` keyed by
    `TargetKey` (packed `bool isThing` + `thingIDNumber` or packed
    `(cell.z & 0xFFFF) << 16 | (cell.x & 0xFFFF)` cell key) mapping to
    immutable copy-on-write `Reservation[]` snapshots, using
    `concurrencyLevel: 1` and single-entry `GroupBuilder` slots to avoid
    intermediate list allocations on single-reservation rebuilds.
  - Keep the vanilla reservation list authoritative for third-party mod
    inspection, reading it directly via the public
    `ReservationManager.ReservationsReadOnly` property (zero field
    reflection); synchronize mutations incrementally via prefix/postfix
    `MutationSnapshot` version checks on `Reserve`, `Release` ($O(1)$ target-
    bucket entry removal), and `ReleaseAllForTarget` (unconditionally marking
    `SyncedCount = -1` on any non-incremental fallback), and trigger an
    atomic $O(R)$ copy-on-write `Rebuild` on mismatches,
    `ReleaseClaimedBy`/`ReleaseAllClaimedBy`, or `ExposeData` without
    exposing an empty window to concurrent readers (and without reallocating
    when already empty).
  - Early-exit `IsReserved` on invalid targets without touching the index,
    and short-circuit `CanReserve` when the target bucket is empty, vanilla
    validity/spawn/stack/interaction-cell/physical-interaction checks pass,
    and `Harmony.GetPatchInfo` confirms no foreign mod patches `CanReserve`
    or `Reserve` (preserving compatibility with mods such as
    `PUAHSharedStorage`).
  - *Deferred follow-up*: Direct `CanReserveStack` indexing, `Clear` hook,
    and replacing `Enumerable.ToList` inside `Reserve`.
- **Complexity**: $O(R) \to O(1)$ amortized lookup; $O(R)$ auxiliary space.
- **Thread Safety**: Lock-free `Volatile.Read` bucket snapshots with
  per-manager `Lock` synchronizing mutations and atomic map swaps on rebuild.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Exact match against vanilla `CanReserve`/`IsReserved`/
  `ReserversOf`/`IsReservedByAnyoneOf`/`TryGetReserver` across Thing targets,
  cell targets, stack counts, and save/load round-trips.

### OPT-TPS-02: Per-Cell Beauty Caching
- **Setting Key**: `EnableBeautyCellCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.BeautyUtility::CellBeauty` plus invalidation hooks on
  `Thing` (`SpawnSetup`, `DeSpawn`), `TerrainGrid` (`DoTerrainChangedEffects`,
  `ResetGrids`), `RoofGrid` (`SetRoof`, `RemoveRoofUnsafe`),
  `PollutionGrid` (`SetPolluted`), and `HaulDestinationManager`
  (`SetCellFor`, `ClearCellFor`).
- **Baseline Issue**: Recomputes ~230 cells per pawn beauty check, invoking
  multiple stat, slot-group, terrain, and pollution lookups per cell.
- **Specification**:
  - Allocate a per-map `StampedFloatGrid` sized to
    `map.cellIndices.NumGridCells` using an array-of-structures `CellSlot[]`
    layout (packing seqlock, value bits, per-cell/global versions, tick, and
    cell version into a single 24-byte slot for cache-line locality and
    single bounds check).
  - Return cached value when stamps match and entry age is within the
    bounded safety TTL (`SettingsDefaults.BeautyCacheMaxAgeTicks = 1024`).
  - Bypass the cache when `countedThings != null` and the cell contains a
    multi-tile thing so vanilla multi-tile deduplication remains exact.
  - Invalidate affected cell(s) on beauty-relevant thing spawn/despawn
    (capturing map/footprint in a `Thing.DeSpawn` prefix and invalidating in
    a finalizer after removal so concurrent readers cannot write back stale
    values mid-despawn; clamping multi-tile `CellRect` footprints to map
    bounds once), terrain/roof/pollution changes, and slot-group changes
    (and `InvalidateAll` on `TerrainGrid.ResetGrids`).
  - Leave `AverageBeautyPerceptible` and `FillBeautyRelevantCells` vanilla.
- **Complexity**: $O(C_{rad} \cdot T_{cell}) \to O(C_{rad})$ on hit;
  $O(N_{cells})$ space.
- **Thread Safety**: Fully lock-free per-cell seqlock readers and CAS writers
  (`StampedFloatGrid`, no write stripes) with full memory barriers
  (`Interlocked.CompareExchange` / `Interlocked.MemoryBarrier`) for strong
  and weak memory models, pre-compute version capture rejecting stale
  writebacks, and volatile `_active` checks ahead of `FieldRef` reads on all
  invalidation hooks.
- **Missile Girl**: **Supersede & deprecate**. Do not use Missile Girl's
  reduced sample count or non-thread-safe `static Pawn curPawn` field.
- **Verification**: Exact numeric equality (`1e-5` tolerance) with vanilla
  `CellBeauty` after construction, deconstruction, filth, terrain, and
  pollution changes.

### OPT-TPS-03: Situational Thought & Colony Aggregate Caching
- **Module IDs & Setting Keys** (Default: `true`, Restart: Yes):
  - `OPT-TPS-03a`: `EnableThoughtCache` (`ThoughtIndexModule`)
  - `OPT-TPS-03b`: `EnableColonyAggregateCache` (`ColonyAggregateCacheModule`)
  - `OPT-TPS-03c`: `EnableStyleDominanceCache` (`StyleDominanceCacheModule`)
- **Target**:
  - `OPT-TPS-03a`: `RimWorld.SituationalThoughtHandler::AppendMoodThoughts`
    (overload taking `ThoughtDef`, `List<Thought>`).
  - `OPT-TPS-03b`:
    `RimWorld.ThoughtWorker_MyChildEnslaved::ChildrenEnslavedCount(Pawn)`.
  - `OPT-TPS-03c`:
    `RimWorld.IdeoUtility::GetStyleDominanceFromCellsCenteredOn`.
- **Baseline Issue**: Repeated scans over cached thoughts, LINQ
  `Where`/`Count`/`Select` allocations, and per-cell repeated floor
  `StyleDominance` stat lookups.
- **Specification**:
  - `EnableThoughtCache` (`OPT-TPS-03a`): Replace `AppendMoodThoughts` by def
    with a direct indexed loop over `cachedThoughts` via compiled `FieldRef`,
    calling `RecalculateState()` on matching active entries and falling back
    to vanilla (`TryCreateThought`) when no active match remains.
  - `EnableColonyAggregateCache` (`OPT-TPS-03b`): Replace LINQ `Count()` in
    `ThoughtWorker_MyChildEnslaved.ChildrenEnslavedCount` with a zero-alloc
    indexed loop over `p.relations.DirectRelations`.
  - `EnableStyleDominanceCache` (`OPT-TPS-03c`): Transpile
    `IdeoUtility.GetStyleDominanceFromCellsCenteredOn` to memoize
    `StatExtension.GetStatValueAbstract(BuildableDef, StatDef, ThingDef)` for
    `StatDefOf.StyleDominance` (when `stuff == null`) per `BuildableDef` in a
    `[ThreadStatic]` dictionary guarded by a re-entrancy depth counter
    (`_scanDepth`) and cleared on outermost entry and finalizer exit.
  - *Deferred follow-up*: `UpdateAllMoodThoughts`,
    `CheckRecalculateSocialThoughts`, `ThoughtWorker_YoungstersMoodBase`, and
    `ThoughtWorker_Precept_AnimalBodySize` colony-wide snapshot caches.
- **Complexity**: Eliminates LINQ/enumerator allocations; reduces style
  dominance stat evaluations from $O(C_{scan})$ to $O(D_{floor})$ per scan.
- **Thread Safety**: Stateless indexed loops (`03a`/`03b`) and strictly
  `[ThreadStatic]` per-scan memoization cleared in `finally`/`finalizer`
  (`03c`).
- **Missile Girl**: Independent (no conflict).
- **Verification**: Thought mood offsets and Ideology style dominance readouts
  match vanilla across colony growth and Biotech/Ideology events.

### OPT-TPS-04: WorldPawn Quest-Reservation Indexing
- **Setting Key**: `EnableWorldPawnIndex` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.QuestManager::IsReservedByAnyQuest(Pawn)` plus
  invalidation postfixes on `QuestManager` (`Add`, `Remove`,
  `Notify_PawnDiscarded`, `Notify_FactionRemoved`, `ExposeData`).
- **Baseline Issue**: `WorldPawns.GetSituation` repeatedly executes expensive
  quest-reservation scans per off-map pawn.
- **Specification**:
  - Memoize exact `QuestManager.IsReservedByAnyQuest(Pawn)` results in a
    per-`QuestManager` `ShardedVersionedCache<int, bool>` (attached via
    `ConditionalWeakTable`, 16 shards, `4,096` max entries, `250`-tick safety
    TTL) keyed by `Pawn.thingIDNumber` (bypassing uninitialized
    `thingIDNumber < 0` pawns) and validated against `GenerationCounter` so
    no strong `Pawn` references are ever pinned.
  - Reject stale writebacks in the postfix whenever `GenerationCounter`
    advanced during computation.
  - Advance the generation counter on quest add/remove, pawn discard, faction
    removal, `ExposeData`, and world/map reset.
  - Do **not** adopt heuristic `defName.EndsWith("Addiction")` mothballing.
  - *Deferred follow-up*: Direct `WorldPawns.WorldPawnsTick` profiler guards
    and separate indices for borrowed/caravan/trader world pawns.
- **Complexity**: $O(W \cdot K_{quest}) \to O(W)$ per tick on cache hit.
- **Thread Safety**: Per-shard `Lock` via `ShardedVersionedCache` and atomic
  `GenerationCounter` with stale-writeback rejection.
- **Missile Girl**: **Supersede** Soyuz mothball heuristics.
- **Verification**: Quest pawns retain identical reservation status and
  `WorldPawnSituation` values to vanilla.

### OPT-TPS-05: Work Search Fast-Exit & Allocation Reduction
- **Setting Key**: `EnableWorkSearchReorder` (Default: `true`, Restart: Yes).
- **Target**: `Verse.Reachability::CanReach` (4-parameter overload taking
  `IntVec3`, `LocalTargetInfo`, `PathEndMode`, `TraverseParms`) and
  `RimWorld.WorkGiver_DoBill::TryFindBestIngredientsHelper`.
- **Baseline Issue**: Expensive BFS/region search setup executes even when
  trivial target/bill validity preconditions fail; `TryIssueJobPackage` and
  `TryFindBestIngredientsHelper` incur high allocation pressure.
- **Specification**:
  - Add a zero-allocation prefix to `Reachability.CanReach` that preserves
    `ReachabilityImmediate.CanReachImmediate` precedence (while passing
    through unspawned/wrong-map pawns and keeping unspawned held things
    whose `MapHeld == map` valid) and exits immediately (`false`) on invalid
    targets, wrong-`MapHeld` Thing targets, or out-of-bounds start/dest cells
    before entering BFS/region traversal.
  - Add an early-exit prefix to `WorkGiver_DoBill.TryFindBestIngredientsHelper`
    short-circuiting null/unspawned/empty-ingredient calls before allocating
    region-search delegates and collections.
  - *Deferred follow-up*: Reordering candidate checks inside
    `JobGiver_Work.TryIssueJobPackage` and hoisting region-search scratch
    buffers.
- **Complexity**: Eliminates BFS/delegate setup for trivially invalid
  reachability and bill queries in $O(1)$ with zero allocations.
- **Thread Safety**: Stateless read-only validation using compiled `FieldRef`.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Chosen jobs, bill ingredients, and reachability outcomes
  remain identical to vanilla.

### OPT-TPS-06: Hauling Storage Negative Caching
- **Setting Key**: `EnableHaulStorageCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.StoreUtility::TryFindBestBetterStoreCellFor` plus
  invalidation hooks on `HaulDestinationManager` (`AddHaulDestination`,
  `RemoveHaulDestination`, `Notify_HaulDestinationChangedPriority`,
  `SetCellFor`, `ClearCellFor`), `StorageSettings` (`set_Priority`,
  `CopyFrom`, `SetFromPreset`), `ReservationManager` (`Release`,
  `ReleaseAllForTarget`, `ReleaseClaimedBy`, `ReleaseAllClaimedBy`), and
  `Thing.DeSpawn`.
- **Baseline Issue**: Repeatedly walks every cell in priority-ordered slot
  groups for unstored items with no valid destination.
- **Specification**:
  - Maintain a per-map `VersionedNegativeCache` (16 shards, `4,096` max
    entries, per-shard `Lock` + `Dictionary<ulong, Stamp>` with
    `CollectionsMarshal` single-probe lookups and exact shard bounds, safety
    TTL `SettingsDefaults.HaulNegativeCacheMaxAgeTicks = 600` ticks) keyed by
    `(Thing.thingIDNumber, factionId)` for `StoragePriority.Unstored` queries
    (bypassing `thingIDNumber < 0`).
  - Invalidate only the affected map's cache on `HaulDestinationManager`,
    `ReservationManager`, and storage-relevant `Thing.DeSpawn` (skipping
    motes, projectiles, filth, gas, ethereals, and pawns; capturing the map
    in a prefix and invalidating in a finalizer after removal to prevent
    stale concurrent misses); invalidate all tracked maps on
    `StorageSettings` changes.
  - *Deferred follow-up*: Per-slot-group free-cell bitset and hooks on
    `TryFindBestBetterNonSlotGroupStorageFor`, `IsGoodStoreCell`, and
    `ListerHaulables.CellsCheckTick`.
- **Complexity**: $O(H \cdot G \cdot C_{cells}) \to O(1)$ on negative-cache
  hit.
- **Thread Safety**: Atomic `Interlocked.Increment` version counter and
  per-shard `Lock` + `CollectionsMarshal` dictionaries with double-checked
  version validation on write (zero node allocations and no count-drift
  races).
- **Missile Girl**: Independent (no conflict).
- **Verification**: Pawns still haul immediately when a stockpile opens,
  priority rises, or a blocking item moves.

### OPT-TPS-07: Stat Calculation Caching
- **Setting Key**: `EnableStatCache` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.StatWorker::GetValue(Thing, bool, int)` plus
  worker-clear hooks (`TryClearCache` and `DeleteStatCache` increment
  `cache.Version` and clear shards; `ClearCacheForThing` increments
  `cache.Version` in $O(1)$ without locking all 16 shards) and shared
  `PawnStatInvalidationHooks` (installed once across `OPT-TPS-07` and
  `OPT-TPS-08`) on `Pawn_ApparelTracker` (`Notify_ApparelChanged`),
  `Pawn_EquipmentTracker` (`Notify_EquipmentAdded`,
  `Notify_EquipmentRemoved`), `Pawn_HealthTracker` (`Notify_HediffChanged`),
  `Pawn_GeneTracker` (`AddGene`, `RemoveGene`, `ClearXenogenes`), and
  `TraitSet` (`GainTrait`, `RemoveTrait`).
- **Baseline Issue**: `GetValue` performs redundant dictionary lookups
  (`TryGetValue` + `ContainsKey` + indexer get/set) and allocates
  `StatCacheEntry` on miss; `GetValueUnfinalized` has 25 loops and 184 calls.
- **Specification**:
  - Attach a `WorkerCache` (`ShardedVersionedCache<(int ThingId, bool
    ApplyPostProcess), float>`, 16 shards, `4,096` capacity, 64-bit `long`
    version stamps) per `StatWorker` via `ConditionalWeakTable`.
  - Combine per-worker and shared pawn mutation versions losslessly as
    `((long)(uint)localVer << 32) | (uint)globalVer` for mutable stats (and
    `(uint)localVer` with `int.MaxValue` TTL for `stat.immutable`).
  - Perform single-probe lookups via `CollectionsMarshal` with zero per-hit
    allocations, bypassing uninitialized `thing.thingIDNumber < 0` things,
    `StatWorker.IGNORE_CACHE`, and non-immutable `cacheStaleAfterTicks <= 0`,
    normalizing non-immutable `applyPostProcess` to `true` (matching vanilla),
    mapping TTL to `cacheStaleAfterTicks - 1` for `<` boundary parity, and
    rejecting stale writebacks in the postfix if the version changed
    mid-computation.
  - Leave `GetOffsetsAndFactorsExplanation` uncached.
- **Complexity**: Single $O(1)$ probe with zero allocation on cache hit.
- **Thread Safety**: Per-shard `Lock` inside `ShardedVersionedCache`,
  atomic version counters (`Interlocked.Increment`), and stale-writeback
  rejection.
- **Missile Girl**: **Supersede & deprecate** `StatWorker_Patch`.
- **Verification**: Stat values match vanilla across equipment swaps, injuries,
  gene edits, and trait changes.

### OPT-TPS-08: Comfortable Temperature Range Caching
- **Setting Key**: `EnableComfortTempCache` (Default: `true`, Restart: Yes).
- **Target**: `Verse.GenTemperature::ComfortableTemperatureRange(Pawn)` plus
  shared `PawnStatInvalidationHooks` on `Pawn_ApparelTracker`,
  `Pawn_EquipmentTracker`, `Pawn_HealthTracker`, `Pawn_GeneTracker`, and
  `TraitSet`.
- **Baseline Issue**: Allocates 2x delegate, 2x `Enumerable.Sum`, and
  `new FloatRange` per call.
- **Specification**:
  - Cache `FloatRange` per pawn `thingIDNumber` (bypassing
    `thingIDNumber < 0`) in a `ShardedVersionedCache` (16 shards, `2,048`
    capacity, `SettingsDefaults.StatCacheMaxAgeTicks = 600`-tick safety TTL)
    validated against `PawnStatInvalidationHooks.CurrentVersion`, rejecting
    stale writebacks if the version changed during computation.
  - Delegate cache misses to vanilla `ComfortableTemperatureRange(Pawn)`.
  - *Deferred follow-up*: Replacing the miss-path apparel loop and auditing
    `EqualizeTemperaturesThroughBuilding`.
- **Complexity**: $O(A_{apparel}) + \text{alloc} \to O(1)$ zero-alloc hit.
- **Thread Safety**: Per-shard `Lock` via `ShardedVersionedCache` and
  stale-writeback rejection; no per-tick whole-dictionary clear.
- **Missile Girl**: **Supersede & deprecate** Missile Girl's per-tick cleared
  static dictionary.
- **Verification**: Exact `FloatRange` match across apparel/equipment changes,
  pawns without apparel, animals, mechs, and Biotech xenotypes.

### OPT-TPS-09: Region Update Skip & PathFinder Pooling
- **Module IDs & Setting Keys** (Default: `true`, Restart: Yes):
  - `OPT-TPS-09a`: `EnableRegionUpdateSkip` (`RegionUpdateSkipModule`)
  - `OPT-TPS-09b`: `EnablePathFinderPooling` (`PathFinderPoolingModule`)
- **Target**: `Verse.RegionListersUpdater` (`RegisterInRegions`,
  `DeregisterInRegions`) and 6-parameter `Verse.PathFinder::FindPathNow`.
- **Baseline Issue**: `RegisterInRegions` uses a shared static list and
  re-scans touchable regions even when a single-cell thing remains in the
  same region; `FindPathNow` allocates `new PathRequest[1]` on synchronous
  calls.
- **Specification**:
  - `EnableRegionUpdateSkip` (`OPT-TPS-09a`): Replace `RegisterInRegions`
    with a prefix using `ThreadStaticLists<Region>` scratch buffers, skipping
    `GetTouchableRegions` when a single-cell thing's valid region and exact
    cell match its atomically stored `(Map, IntVec3, Region)` entry and it is
    already present in `ListerThings`; clear stale stamps whenever a thing
    spans multiple cells/regions or in `DeregisterInRegions` prefix.
  - `EnablePathFinderPooling` (`OPT-TPS-09b`): Transpile 6-parameter
    `PathFinder.FindPathNow` to replace `newarr PathRequest` with a
    `[ThreadStatic]` single-element buffer guarded by a re-entrancy depth
    counter (`_callDepth` via prefix/finalizer) so nested calls fall back to
    fresh allocations and outermost exit always clears the slot.
  - *Deferred follow-up*: `Pawn_PathFollower` (`PatherTick`, `NeedNewPath`,
    `TryEnterNextPathCell`, `CostToMoveIntoCell`).
- **Complexity**: $O(R_{touch}) \to O(1)$ on unchanged single-cell region;
  eliminates per-call `PathRequest[1]` allocations.
- **Thread Safety**: Immutable `RegionEntry` published via `Volatile.Read`/
  `Write` inside a `ConditionalWeakTable`, `[ThreadStatic]` scratch lists and
  pooled single-element buffers cleared on exit.
- **Missile Girl**: Independent (no conflict).
- **Verification**: Region listers stay exact across teleports, door opens,
  and map edits; zero retained references after path calls.

### OPT-TPS-10: Minor Hot-Path Early Exits & Entity Caches
- **Module IDs & Setting Keys** (Default: `true`, Restart: Yes):
  - `OPT-TPS-10a`: `EnableRepairableEarlyExit` (`RepairableEarlyExitModule`)
  - `OPT-TPS-10b`: `EnableDeepDrillFastPath` (`DeepDrillFastPathModule`)
  - `OPT-TPS-10c`: `EnableHungryPawnTickCache` (`HungryPawnTickCacheModule`)
  - `OPT-TPS-10d`: `EnableContainerPawnCache` (`ContainerPawnCacheModule`)
  - `OPT-TPS-10e`: `EnableFactionPawnTypeCache` (`FactionPawnTypeCacheModule`)
  - `OPT-TPS-10f`: `EnableHotPathDiagnosticGuards`
    (`HotPathDiagnosticGuardsModule`)
- **Targets & Current Implementation**:
  - `OPT-TPS-10a`: Prefix on `ListerBuildingsRepairable::UpdateBuilding`
    checking `b.Faction == null`, `!def.useHitPoints`, and
    `!def.building.repairable` before touching faction lists.
  - `OPT-TPS-10b`: Prefix on `CompDeepDrill::CanDrillNow` checking
    `powerComp.PowerOn` and caching immutable `DeepDrillUtility` base-resource
    presence per map cell in a `ConditionalWeakTable<Map,
    ConcurrentDictionary<int, bool>>` (`concurrencyLevel: 2`, capacity `16`).
  - `OPT-TPS-10c`: Prefix/postfix on
    `WorkGiver_FeedBabyManually.PotentialWorkThingsGlobal` and
    `WorkGiver_FeedPatient.PotentialWorkThingsGlobal` caching per-map
    per-tick `Thing[]` snapshots via `SnapshotSlot<Thing[]>`, carrying the
    prefix-captured `SnapshotSlot<Thing[]>` and tick directly into the
    postfix via `TickState`, and fast-pathing `List<Thing>` (`CopyTo`,
    avoiding `LaxInterfaceDispatch`) and `IReadOnlyList<Thing>` before
    falling back to `ThreadStaticLists<Thing>`.
  - `OPT-TPS-10d`: Reserved settings toggle (0 patches; awaiting safe
    container holder-ownership hooks).
  - `OPT-TPS-10e`: Reserved settings toggle (0 patches; awaiting safe faction
    animal/mech lifecycle hooks).
  - `OPT-TPS-10f`: Audit-only module (0 patches; verified RimWorld `1.7.5041`
    `TickList.Tick` diagnostic string handlers already reside in exception
    blocks, avoiding unnecessary high-frequency Prefix overhead).
- **Thread Safety**: Lock-free `SnapshotSlot<Thing[]>` and
  `ConcurrentDictionary` per map; `[ThreadStatic]` scratch lists.
- **Missile Girl**: **Supersede** `ListerBuildingsRepairable_Patch` and
  `CompDeepDrill_Patch`.
- **Verification**: Repair lists, deep drill availability, and feeding jobs
  match vanilla behavior.

### OPT-TPS-11: Alerts Throttling
- **Setting Key**: `EnableAlertThrottling` (Default: `true`, Restart: No
  when booted enabled; Yes if booted disabled and later enabled).
- **Additional Setting**: `AlertUpdateIntervalTicks` (`int`, Default: `30`,
  Range: `1..240`).
- **Target**: `RimWorld.AlertsReadout::AlertsReadoutUpdate`.
- **Baseline Issue**: `AlertsReadoutUpdate` (IL=1639, 18 loops, 126 calls)
  re-evaluates all alerts continuously and triggers all four periodic alert
  scans (`Time.frameCount % 20 == 0`) on the same frame.
- **Specification**:
  - Throttle full `AlertsReadoutUpdate` recalculations via a live-toggleable
    prefix at the configured `AlertUpdateIntervalTicks` cadence (clamped to
    `1..240`), forcing an immediate refresh on map switches or world/map
    resets.
  - On skipped frames, run lightweight `RunSkippedFrameMaintenance` via
    compiled `FieldRef`s (`activeAlerts`, `mouseoverAlertIndex`) so already-
    active alerts still execute `Alert.AlertActiveUpdate()` (preventing
    `Alert_Critical` re-alert spam) and mouseover `TargetHighlighter`
    highlights remain responsive every frame.
  - Transpile the four `Time.frameCount % 20 != 0` periodic scan gates
    (quests, precepts, scenario parts, delayed signal actions) via
    `TranspileStaggerPeriodicChecks` to route through
    `StaggeredAlertScheduler`, spreading them evenly across frames
    (`0, 5, 10, 15`) when `interval <= 1` or round-robin across throttled
    update windows when `interval > 1`.
  - *Deferred follow-up*: Per-alert disable/interval overrides in Mod
    Settings and `AlertsReadoutOnGUI` color caching.
- **Complexity**: Amortizes $O(A \cdot C_{alert})$ by factor of interval $I$
  and eliminates 4-category periodic frame spikes.
- **Thread Safety**: Single atomic 64-bit packed `(mapIndex, tick)` state
  updated via `Volatile.Read` and `Interlocked.CompareExchange` plus a
  wait-free single-counter `StaggeredAlertScheduler` (`long _cycleCounter`).
- **Missile Girl**: **Supersede or cooperate** with Proton module. When
  Missile Girl Proton is active and `PreferPeAlertThrottlingOverMg` is
  `false` (default), yield to Proton; when `true`, apply PE throttling and
  advise disabling Proton (changing `PreferPeAlertThrottlingOverMg` requires
  a restart, flagged by `HasPendingRestart()`).
- **Verification**: Alerts trigger within the configured interval, critical
  alerts do not re-fire on skipped frames, and interval/toggle changes apply
  live when booted enabled.

### OPT-TPS-12: Experimental Parallel Pawn Ticks
- **Setting Key**: `EnableParallelPawnTicks` (Default: `false`, Restart: Yes).
- **Additional Setting**: `ParallelPawnTickCores` (`int`, Default:
  `Environment.ProcessorCount` via
  `SettingsDefaults.DefaultParallelPawnTickCores`, Range:
  `1..Environment.ProcessorCount`, Restart: No).
- **Target**: `Verse.TickList::Tick` (`Normal`, `Rare`, `Long` buckets),
  `MapTemperature.MapTemperatureTick`, `GasGrid.Tick`,
  `WorldPawns.DoMothballProcessing`, `ParallelPawnTickModule` (2 partials:
  Core + `SectionB`), `ParallelHazardGuards` (16 cohesive partials: Core,
  `ConcurrentReads`, `DoBill`, `ForeignMods`, `GrammarResolver`, `JobSearch`,
  `MapAndJobLocks`, `MapPawns`, `Mechanitor`, `PathFinding`,
  `RandAndDeferred`, `ScratchBuffers`, `SearchAndCombatLocks`, `SectionB`,
  `Thoughts`, `WorkSettings`), and 14 `Core.Parallel` primitives.
- **Baseline Issue**: Only 10 `Parallel.For`/`ForEach` sites exist in
  `Assembly-CSharp.dll`; simulation ticking is single-threaded.
- **Specification**:
  - **Opt-in only** due to RNG nondeterminism and third-party mod risks.
  - **Multi-bucket & Section B dispatch**:
    - Intercept `TickList.Tick` across `TickerType.Normal` (`Pawn`,
      `Projectile`, `Building_TurretGun`), `TickerType.Rare` (`Pawn`,
      `Corpse`), and `TickerType.Long` (`Pawn`, `Plant`, preserving
      `DebugSettings.fastEcology`) using `TickListBucketHelper`: apply
      pending registrations/deregistrations and tick non-eligible things
      sequentially on the main thread, preload lazy
      `AbilityDef`/`InteractionDef` textures and `RecordDef`/`WorkGiverDef`/
      `ThoughtDef` workers on the main thread, dispatch eligible items via
      `ParallelPawnDispatcher` (`MinItemsForParallel = 4`, adaptive wait-free
      `ChunkIndexCounter` up to `MaxChunkSize = 8`) and `ParallelWorkerPool`
      (per-worker `AutoResetEvent` with Dekker `Sleeping` flags avoiding
      kernel wakeups for spinning workers + spin-then-`Monitor` join
      barrier), and drain `DeferredCommitQueue` on the main thread afterward.
    - Dispatch `MapTemperature.MapTemperatureTick` and `GasGrid.Tick` in
      parallel across maps (`minItemsForParallel: 2`, shared
      `TryDispatchMultiMapPass<TComponent>` helper, reset in
      `TickManager.DoSingleTick` finalizer) when `Find.Maps.Count >= 2`.
    - Run `WorldPawns.DoMothballProcessing` as map-reduce: evaluate
      `ShouldMothball` concurrently via
      `ParallelPawnDispatcher.DispatchIndexed` into pooled `ArrayPool<bool>`
      slots (`MothballIntervalTicks = 15000`), then apply state mutations
      deterministically on the main thread.
  - Guard **115 unique audited RimWorld 1.7 hazard sites**
    (`ParallelPawnTickModule.AuditedHazardSites`) under a strict **3-level
    lock DAG** with zero-overhead single-branch main-thread fast exits
    (`ParallelTickContext.IsWorkerThread`):
    - **Level 1**: Reentrant `SimulationLock` unifying cyclic simulation
      mutators (`GenSpawn.Spawn`, `Thing`/`Corpse`/`Pawn` teardown,
      `Verb.TryStartCastOn`, `Toils_Recipe.CalculateIngredients`,
      `TradeSession`, `Thing.TakeDamage`, `RoofCollapserImmediate`, static
      AI finder fallbacks, and unspawned/world `MapPawns`/`PawnsFinder`
      fallbacks).
    - **Level 2**: Subsystem-independent and reader-writer locks
      (`LockRecursionPolicy.SupportsRecursion`): per-instance `PatherLocks`
      (`SimulationLock`-free `PatherTick` fast path + `IsPatherPawnValid`),
      per-`PathFinder` `DataLock` (enabling task-parallel `PathFinderJob` A*
      outside `SimulationLock` via `PathFinderTaskCoordinator` with lock-free
      `ConcurrentStack` scratch pooling and zero-closure `Rent<TArg>`),
      per-`Pawn_WorkSettings` `DualListSnapshotCache<WorkGiver>` rebuild
      gate (with lock-free `BeginWrite`/`EndWrite`/`Invalidate` and lock-free
      `GetPriority`), `MapPawnsSpawnedLock` (backing 31 `MapPawns` + 7
      `PawnsFinder` lock-free post-unlock filtered fast paths),
      `ReservationLock`, `CapacityCacheLock` (startup-compiled
      `DynamicMethod` cache reader), `RoomStatsLock` (role/stat/region/
      contained-things/vacuum reads, short-circuiting non-vacuum maps before
      locking, and wait-free `VersionedSnapshotSlot` for
      `BorderCellsCached`), `ListerMergeablesLock`, `ResourceCounterLock`,
      `ListerBuildingsLock` (reading public `allBuildingsColonist` directly),
      per-mechanitor `MechanitorSyncState.Gate` (optimistic COW
      `controlledPawns`, atomic `Hediff_BandNode.RecacheBandNodes` reading
      public `Hediff.pawn`, COW `Pawn_RelationsTracker.directRelations`),
      plus pure-leaf Level 2 locks `TaleManagerLock`, `HiddenItemsLock`,
      `EntityCodexLock` (sibling of `HiddenItemsLock`), and
      `RealtimeMoteLock`.
    - **Level 3 (pure leaf locks)**: `ThingGridLock`, `ListerThingsLock`,
      `PhysicalReservationLock`, `AttackReservationLock`,
      `AttackTargetsLock` (wait-free `VersionedSnapshotSlot` hit path),
      `DesignationLock` (reading public `DesignationManager.map` directly),
      `PawnDestReservationLock` (filtering non-hostile factions via
      `ThreadStaticLists<Faction>` outside the lock), `EnrouteLock`,
      `JobPoolLock`, `PawnPathPoolLock`, per-`PathFinder` `QueueLock` &
      `DeltaLock`, `RegionTopologyLock` & `ReachabilityCacheLock` (paired
      with lock-free `ThreadLocalBfsState<Region>` BFS and
      `OptimisticSearchCoordinator` job selection), `TickListLock`,
      `MapDrawerLock`, `BattleLogLock`, `LoopGuardReportedLock`,
      `HaulSourcesLock`, `BillStackLock`, `MessagesRepeatAvoiderLock`,
      `TileTempCacheLock`, `OmniDomeLock`, `OmniInterceptorLock`,
      `RulePackCacheLock`, per-handler `SituationalThoughtCoordinator` leaf
      gate (packed atomic state, wait-free mood snapshot reads, optimistic
      out-of-lock worker/precept evaluation), and per-handler `MemoryLocks`
      (COW `MemoryThoughtHandler.memories` + unified `CowRemoveMemoriesWhere`
      and wait-free query readers).
  - Keep per-pawn `JobDriver.DriverTick`/`DriverTickInterval` parallel via
    lock-free `JobTickGate` (deferring cross-pawn `EndCurrentJob` outside
    teardown and deferring `ClearToils`).
  - Isolate `Rand` on worker threads via `ParallelTickContext` TLS state
    (`MurmurHash.GetInt`, `NextWorkerIteration`, `WorkerStateStack`) plus
    `ThreadStaticLists<int>` for `Rand.TryRangeInclusiveWhere`, seeded
    deterministically per `(tick, thingIDNumber)` via
    `WorkerSeedProvider.DeriveSeed`.
  - Defer main-thread-only APIs (`SoundStarter`, `Messages`, `LetterStack`,
    `WindowStack`, `Selector`, `LongEventHandler.ExecuteWhenFinished`,
    `MoteMaker` bubbles, `FleckManager`, `BattleLog`, lazy symbol loads) onto
    `DeferredCommitQueue`, and transpile `Sustainer.Maintain()` to
    `MaintainIfNotNull` across 6 vanilla tick paths.
  - Transpile **82** shared RimWorld scratch fields in `ScratchBuffers.cs`
    (77 static collections, 2 instance collections, 3 static flags), **8**
    `WorkGiver_DoBill` scratch fields in `DoBill.cs` (using a startup-
    compiled `DynamicMethod` constructor for `DefCountList`, zero
    `Activator.CreateInstance`, plus lock-free TLS `JobFailReason`), and
    **6** `GrammarResolver` static fields in `GrammarResolver.cs` to
    `[ThreadStatic]` worker buffers cleared in `ClearWorkerBuffers()` after
    each item; transpile `SimplePool<T>.Get`/`Return` at 6 parallel-reachable
    sites to lock-free `SafeSimplePool<T>` (`ConcurrentQueue<T>`).
  - Install optional interoperability guards for **13 third-party mod
    families** when present: Missile Girl (`GenTemperature_Patch`,
    `BeautyUtility_Patch.curPawn` TLS), VEF/MVCF (`JobDriver_Wait`,
    `TargetFinder`), `MVCF.Utilities.ManagedVerbUtility`,
    `AutoTurrets.LoopGuard`, `FullyAutomaticOmniCrafter`
    (`PhantomWallSightHelper`, `OmniForceFieldDomeNetworkManager`,
    `OmniInterceptorTracker`), `PickUpAndHaul`, `Replace_Stuff`,
    `WorkRoles`, `PUAHSharedStorage`, `More Mechanoids Work Modes`,
    `Find / Trade` (`MGAutoSell`), `Bulk Load For Transporters`, and
    `UltimateGeneMachine` (`UGMSpawnGuard`).
  - Expose atomic `MaxDegreeOfParallelism` / `SetMaxDegreeOfParallelism`
    clamped to `1..Environment.ProcessorCount` (updated live from the
    Experimental tab on change without restarting) and lock-free
    `ParallelTickContext` live batch/worker/pawn/deferred/error telemetry.
  - Warn users clearly in the Experimental tab, yield automatically when
    Missile Girl `Soyuz` is active, and skip activation if incompatible
    parallel-tick mods (`rwmt.rimthreaded`, `overclock.performance`) are
    active.
- **Thread Safety**: Strict 3-level lock DAG, wait-free
  `VersionedSnapshotSlot<T>` and `DualListSnapshotCache<T>` reads, lock-free
  `JobTickGate`/`ThreadLocalBfsState`/`PathFinderTaskCoordinator` pool/
  `OptimisticSearchCoordinator`/`SituationalThoughtCoordinator` dirtying,
  COW `MemoryThoughtHandler`/`controlledPawns`/`directRelations`,
  `ListSnapshotCache<T>`, immutable `FrozenSet`/`FrozenDictionary` maps,
  `[ThreadStatic]` RNG/scratch buffers, lock-free `SafeSimplePool<T>` and
  `DeferredCommitQueue`, Dekker-ordered `ParallelWorkerPool`, and atomic
  telemetry counters.
- **Missile Girl**: Yields automatically when Missile Girl `Soyuz` is active;
  wraps `GenTemperature_Patch` and isolates `BeautyUtility_Patch.curPawn`
  per worker thread when active without Soyuz.
- **Verification**: Unit-tested across all 14 `Core.Parallel` primitives
  (including `JobTickGate`, `PathFinderTaskCoordinator`,
  `SituationalThoughtCoordinator`, `DualListSnapshotCache`,
  `VersionedSnapshotSlot`, `ThreadLocalBfsState`,
  `OptimisticSearchCoordinator`, `TickListBucketHelper`, `ListSnapshotCache`,
  `ParallelPawnDispatcher`/`ParallelWorkerPool`, `DeferredCommitQueue`,
  `WorkerSeedProvider`, and `ParallelTickContext`); live colony soak testing
  recommended for heavily modded setups.

## 6.2 FPS and Rendering Optimizations (`Assembly-CSharp.dll`)

### OPT-FPS-01: Eliminate Enum Boxing in Section Layers
- **Setting Key**: `EnableSectionLayerUnbox` (Default: `true`, Restart: Yes).
- **Target**: `RimWorld.SectionLayer_TerrainEdges` (44 `box` total:
  `DrawCorners` 24, `DrawLoop` 18, `ShouldDrawLoop` 2) and
  `RimWorld.SectionLayer_SubstructureProps` (26 `box` total: `DrawCorners` 24,
  `Regenerate` 2).
- **Specification**: Transpile `box` + `ldc.i4*` + `box` + `Enum.HasFlag`
  sequences (verifying both `box` operands reference the same 32-bit-or-
  smaller `Enum` type) into unboxed `EnumFlagHelper.HasFlag(int, int)`
  bitwise checks (`(value & flag) == flag`, exact for both single-bit and
  composite flags).
- **Complexity**: Same $O(C_{section})$, zero heap allocation per corner/edge.
- **Thread Safety**: Stateless pure arithmetic.
- **Verification**: Identical terrain edge and substructure mesh output; zero
  `box` instructions remaining in patched call sites.

### OPT-FPS-02: Section Layer Rebuild Allocation Pooling
- **Setting Key**: `EnableSectionLayerPooling` (Default: `true`,
  Restart: Yes).
- **Target**: `Verse.SectionLayer_EdgeShadows::Regenerate`.
- **Specification**: Transpile `newarr bool` sites in
  `SectionLayer_EdgeShadows.Regenerate` to rent zero-cleared `bool[]` buffers
  from `ThreadStaticArraySlots.RentClearedBoolArray` (4 rotating thread-local
  slots up to length `1,024`, falling back to direct allocation for larger
  lengths) and drop retained slots on world/map reset.
  - *Deferred follow-up*: Pooling allocations in `SectionLayer_Terrain`,
    `SectionLayer_SunShadows`, `SectionLayer_LightingOverlay`, and
    `SectionLayerGeometryMaker_Solid`.
- **Complexity**: Same asymptotic time, eliminates 3 transient `bool[]`
  allocations per edge-shadow rebuild.
- **Thread Safety**: Strictly `[ThreadStatic]` rotating slots; zero lock
  contention.
- **Verification**: Visual parity of edge shadows and reduced allocation
  delta during rapid wall/mining rebuilds.

### OPT-FPS-03: Dynamic Draw & PawnRenderTree String Guards
- **Setting Key**: `EnableDrawStringGuards` (Default: `true`, Restart: Yes).
- **Target**: Audited `Verse.DynamicDrawManager::DrawDynamicThings`,
  `Verse.PawnRenderTree::ParallelPreDraw`, `Verse.PawnRenderTree::Draw`.
- **Specification**: Audit-only module (0 Harmony patches). Static IL
  inspection of RimWorld `1.7.5041` confirmed these diagnostic string
  handlers are already guarded inside error/catch branches, so no
  high-frequency Prefix overhead is injected.
- **Thread Safety**: Stateless no-op audit module.
- **Verification**: Zero added frame overhead and full vanilla draw parity.

## 6.3 GC Pressure and Load-Time Optimizations (`Assembly-CSharp.dll`)

### OPT-GC-01: Zero-Allocation Collection Helpers
- **Setting Key**: `EnableZeroAllocCollectionHelpers` (Default: `true`,
  Restart: Yes).
- **Target**: Pure-.NET helper library
  `Core.Collections.ZeroAllocHelpers::TryRandomByWeight`.
- **Specification**: Provide an allocation-free single-pass indexed-loop
  weighted selection helper (`stackalloc` for `<= 64` items, `ArrayPool`
  above) evaluating `weightSelector` once per element while preserving exact
  single-sample RNG call order and correctly selecting the last positive-
  weight element on floating-point boundary rounding.
  - *Deferred follow-up*: Transpiling `ThingOwner<T>`, `ThingOwnerUtility`,
    and `GenCollection` call sites.
- **Thread Safety**: Stateless pure helper.
- **Verification**: Unit-tested deterministic selection and boundary cases.

### OPT-GC-02: Zero-Allocation Radial Cell Enumeration
- **Setting Key**: `EnableZeroAllocRadial` (Default: `true`, Restart: Yes).
- **Target**: `Core.Collections.RadialOffsetEnumerator` and
  `ZeroAllocRadialModule.RadialCellsEnumerator` over
  `GenRadial.RadialPattern`.
- **Specification**: Provide stack-only struct enumerators avoiding heap
  iterator state machines (`<RadialCellsAround>d__16`/`d__17`).
  - *Deferred follow-up*: Transpiling high-frequency `RadialCellsAround`
    callers in `Assembly-CSharp.dll`.
- **Thread Safety**: Stack-only `struct` enumerators over read-only tables.
- **Verification**: Unit-tested exact cell sequence order.

### OPT-GC-03: Rich-Text & Mixed-Assembly Generic Type Caching
- **Setting Key**: `EnableTextAndGrammarCache` (Default: `true`,
  Restart: Yes).
- **Target**: `Verse.ColoredText::Resolve(TaggedString)`,
  `Verse.ColoredText::ClearCache`, and
  `Verse.GenTypes::TryGetMixedAssemblyGenericType`.
- **Specification**:
  - Cache `ColoredText.Resolve` results in a thread-safe, array-backed
    intrusive `BoundedLruCache<string, string>` (capacity `2,048`, `Ordinal`
    comparer, zero per-node heap allocations, wait-free `Count`, single-probe
    lookups and warm-up inserts via `CollectionsMarshal`) while guarding
    vanilla's static `StringBuilder`s with a `Lock` using double-checked
    locking in the prefix, release in a Harmony finalizer, and a
    `GenerationCounter` version check rejecting stale writebacks across
    concurrent `ColoredText.ClearCache` or world/map resets.
  - Cache `GenTypes.TryGetMixedAssemblyGenericType` lookups per session in a
    lock-free-read bounded `ConcurrentDictionary<string, Type?>` (capacity
    `2,048`, `Ordinal`).
  - *Deferred follow-up*: `Rule_String..ctor`,
    `GrammarResolver.ResolveAllFunctions`, and `ColoredText.StripTags`.
- **Thread Safety**: Per-cache `Lock` + `GenerationCounter` stale-writeback
  guard for `ColoredText.Resolve`, plus lock-free `ConcurrentDictionary`
  reads for `GenTypes`.
- **Verification**: Rich-text rendering and generic type resolution match
  vanilla on nested tags and empty strings; unit-tested LRU thread safety.

### OPT-GC-04: XML Load-Time Manifest Cache
- **Setting Key**: `EnableXmlLoadCache` (Default: `true`, Restart: Yes).
- **Target**: Startup mod XML manifest computation (`XmlLoadCacheModule`,
  `XmlManifestScanner`, `XmlCacheManifest`).
- **Specification**:
  - Compute a deterministic SHA-256 digest (`PE-XML-MANIFEST-V1`) over active
    mod load order, package IDs, names, and sorted `Defs`/`Patches` XML
    relative paths, file sizes, and UTC write ticks using
    `DirectoryInfo.EnumerateFiles` (single-pass metadata scan avoiding extra
    per-file `stat` calls) and stack/pooled UTF-8 buffers.
  - Atomically persist `PerformanceEnhancer_XmlManifest.sha256` under
    `GenFilePaths.ConfigFolderPath` via temp-file-and-replace and report
    manifest match/update status in the Compatibility tab.
  - Yield automatically when Missile Girl's Gagarin module is active.
  - *Deferred follow-up*: Patching `LoadedModManager.ParseAndProcessXML` and
    `DirectXmlLoader.XmlAssetsInModFolder` to serialize/reload parsed binary
    Def payloads.
- **Thread Safety**: Atomic write-to-temp-then-rename; safe against
  interrupted startups.
- **Missile Girl**: **Cooperate** (auto-yield when Gagarin is detected).
- **Verification**: Unit-tested deterministic hashing, XML file change
  detection, and atomic file replacement.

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
| Beauty sampling (`TPS-02`) | `BeautyCache` | **Supersede** | Yields (`YieldedToMissileGirl`) while active in MG and advises disabling MG beauty patch to activate PE's exact cache. |
| WorldPawn mothball (`TPS-04`) | Soyuz (`TimeDilation`) | **Supersede** | Yields while Soyuz is active and advises disabling MG Soyuz to activate PE's exact quest index. |
| Stat caching (`TPS-07`) | `StatCache` | **Supersede** | Yields while active in MG and advises disabling MG stat cache to activate PE's sharded cache. |
| Comfort temp (`TPS-08`) | `TempCache` | **Supersede** | Yields while active in MG and advises disabling MG temp cache. |
| Repairable / Drill (`TPS-10a/b`) | `RepairablePatch` / `DeepDrillPatch` | **Supersede** | Yields while active in MG and advises disabling MG patch to avoid double-patching. |
| Alert throttling (`TPS-11`) | Proton (`AlertThrottling` / `Alerts`) | **Cooperate / Supersede** | Yields to Proton by default; when `PreferPeAlertThrottlingOverMg` is enabled, applies PE throttling (`SupersededAdviseDisableMg`) and advises disabling Proton. |
| Parallel ticks (`TPS-12`) | Soyuz (`TimeDilation`) | **Cooperate** | Automatically yields when Soyuz is active (or when `rwmt.rimthreaded` / `overclock.performance` is active). |
| XML load cache (`GC-04`) | Gagarin (`Gagarin.GagarinEnvironment` / `EnableGagarin`) | **Cooperate** | Automatically yields XML manifest caching to Gagarin when detected. |

- **Detection Mechanism**: `MissileGirlCompat.DetectOnce()` checks
  `ModsConfig.IsActive("vr.missilegirl")` once at startup (lock-free via
  `Interlocked.CompareExchange` + `Volatile`) and inspects read-only static
  bool flags on `RocketMan.RocketPrefs` plus `Gagarin.GagarinEnvironment`
  type presence. If inspection throws, it falls back to conservative
  compatibility mode (`ProtonActive = true`, `GagarinActive = true`).
- **No Silent Double-Patching**: `ResolveSupersede` never stacks competing
  replacement patches on the same target method while Missile Girl's patch is
  active.
- **User Visibility**: In Mod Settings, display a concise native-style status
  badge next to each toggle (`Active`, `Superseded (disable in MG)`,
  `Yielded to Missile Girl`, `Disabled`, or `Failed`), plus a button to copy a
  compatibility summary.

# 9. Mod Settings and Native UI Specification

## 9.1 Native UI Design Rules

Per [[req]], `DoSettingsWindowContents` in `PerformanceEnhancerMod` must
strictly follow RimWorld's native UI style:

- Use `Listing_Standard`, `Widgets.CheckboxLabeled`,
  `Listing_Standard.SliderLabeled`, `Widgets.ButtonText`, `TabDrawer.DrawTabs`,
  cached `TabRecord` entries, cached `Color` structs, dynamic per-tab scroll
  heights, and vanilla `Text.Font` / `GameFont.Small` / `GameFont.Tiny` styles.
- Organize settings into four native tabs to keep scrolling manageable:
  1. **TPS** (`OPT-TPS-01` through `OPT-TPS-11` plus global alert interval
     slider)
  2. **FPS & GC** (`OPT-FPS-01..03`, `OPT-GC-01..04`)
  3. **Compatibility** (Missile Girl status, Proton override, diagnostics
     toggle, per-module apply summary)
  4. **Experimental** (`OPT-TPS-12` with explicit warning text, a live
     `ParallelPawnTickCores` CPU core slider, and live `ParallelTickContext`
     worker/batch/pawn/deferred/error stats shown when enabled)
- Show a subtle native restart banner whenever a restart-required setting is
  changed from the value applied at boot.
- Provide two native footer buttons: `Reset Defaults` and
  `Copy Compatibility Summary` (formatted with `CultureInfo.InvariantCulture`
  and including Missile Girl status, pending restart flag, parallel core count
  and telemetry stats, and per-module results).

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
| `EnableAlertThrottling` | `bool` | `true` | No* | TPS |
| `AlertUpdateIntervalTicks` | `int` | `30` | No | TPS |
| `PreferPeAlertThrottlingOverMg` | `bool` | `false` | Yes | Compat |
| `EnableSectionLayerUnbox` | `bool` | `true` | Yes | FPS |
| `EnableSectionLayerPooling` | `bool` | `true` | Yes | FPS |
| `EnableDrawStringGuards` | `bool` | `true` | Yes | FPS |
| `EnableZeroAllocCollectionHelpers` | `bool` | `true` | Yes | GC |
| `EnableZeroAllocRadial` | `bool` | `true` | Yes | GC |
| `EnableTextAndGrammarCache` | `bool` | `true` | Yes | GC |
| `EnableXmlLoadCache` | `bool` | `true` | Yes | Load |
| `EnableParallelPawnTicks` | `bool` | `false` | Yes | Exp |
| `ParallelPawnTickCores` | `int` | `CPU cores` | No | Exp |
| `EnableDebugDiagnostics` | `bool` | `false` | No | Compat |

Every setting is persisted via `Scribe_Values.Look` inside `ExposeData`.
`*` `EnableAlertThrottling` toggles live when booted enabled, and flags a
pending restart if booted disabled and subsequently enabled.
All user-facing labels and tooltips are defined in
`Languages/English/Keyed/PerformanceEnhancer.xml` (with matching Japanese
translations in `Languages/Japanese/Keyed/PerformanceEnhancer.xml`).

# 10. Save Compatibility and Failure Handling

- **Zero Save Footprint**: Caches and indices are strictly transient runtime
  structures. Removing the MOD from an existing save must not leave orphaned
  Def references, custom components, or broken `ExposeData` records.
- **Map/Save Lifecycle**: Hook `Game.ClearCaches` and
  `Game.DeinitAndRemoveMap(Map, bool)` in `PatchBootstrap` to invoke
  `Registry.ResetAllCaches()` across all modules immediately.
- **Fail-Safe Patching**: Any module whose Harmony patch throws during boot
  is marked `Failed` with the exception message captured for the Compatibility
  tab; gameplay continues using vanilla code for that module.
- **Cache Corruption Guard**: `EnableXmlLoadCache` validates the manifest
  format version (`PE-XML-MANIFEST-V1`) and SHA-256 content digest,
  atomically regenerating the manifest on mismatch or error.

# 11. Testing, Benchmarking, and Acceptance Criteria

## 11.1 Automated Unit Tests (CI: `ubuntu-latest`)

The pure-`net10.0` unit test project `PerformanceEnhancer.Tests` (wired into
`RimWorldMod.slnx` and `.github/workflows/test.yml`) covers `Core.*`
components without RimWorld runtime dependencies:

- Bucket index add/remove/query/clear/atomic-`Rebuild` and concurrency
  invariants (`OPT-TPS-01`).
- Flat grid seqlock stamp/TTL invalidation and concurrent reader consistency
  (`OPT-TPS-02`).
- Immutable `SnapshotSlot`, `GenerationCounter`, and `ModuleDiagnostics`
  (`OPT-TPS-03`, `OPT-TPS-04`, `OPT-TPS-10`).
- Negative cache versioning, TTL, negative-TTL guard, per-shard capacity
  rollover, and concurrent mutation stress (`OPT-TPS-06`).
- Single-probe sharded cache custom comparer, 64-bit `long` versions,
  negative-TTL guard, at-capacity update, and concurrency (`OPT-TPS-07`,
  `OPT-TPS-08`).
- `EnumFlagHelper` and `ThreadStaticArraySlots` reuse/clearing/zero-length
  handling (`OPT-FPS-01`, `OPT-FPS-02`).
- `ZeroAllocHelpers.TryRandomByWeight` determinism, single-pass selector
  evaluation, `ArrayPool` large-list path, single-positive RNG parity,
  boundary selection, and `RadialOffsetEnumerator` order
  (`OPT-GC-01`, `OPT-GC-02`).
- Array-backed bounded LRU determinism, capacity-1, warm-up update, dynamic
  growth, clear recovery, argument validation, and thread safety (`OPT-GC-03`).
- `XmlCacheManifest` deterministic hashing (stack and pooled buffers),
  atomic file replacement, and `XmlManifestScanner` change detection
  (`OPT-GC-04`).
- `StaggeredAlertScheduler` 4-category frame/cycle staggering and reset
  (`OPT-TPS-11`).
- `DeferredCommitQueue`, `WorkerSeedProvider`, `ListSnapshotCache<T>`,
  `DualListSnapshotCache<T>`, `VersionedSnapshotSlot<T>`, `JobTickGate`
  (reentrancy, owner checks, cross-pawn deferral stress),
  `PathFinderTaskCoordinator` (concurrent reads, `Rent<TArg>`, custom
  disposer retention on late returns, disposal guards),
  `SituationalThoughtCoordinator` (packed atomic state, optimistic commits),
  `ThreadLocalBfsState<TNode>`, `OptimisticSearchCoordinator`,
  `TickListBucketHelper`, `ParallelPawnDispatcher`/`ParallelWorkerPool`
  (`Dispatch`, `DispatchIndexed`, adaptive chunking, work stealing, rapid
  batches, alternating core counts, error capture), mechanitor/thought COW
  concurrency patterns, and `ParallelTickContext` TLS RNG isolation
  (`OPT-TPS-12`, 102 automated tests total).
- `MissileGirlState` policy matrix, `SettingsDefaults` clamping, and
  `ThreadStaticLists<T>` reuse and nested re-entrancy.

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

| Phase | Included IDs | Deliverables | Current Status |
| --- | --- | --- | --- |
| Foundation | Infra, Settings, Compat, UI | Aligned `.slnx`, `About.xml`, `Preview.png`, `OptimizationModuleDef`, `OptimizationSettings`, native tabbed UI, `PerformanceEnhancer.Tests` | Implemented & verified |
| P0 (Core TPS) | `TPS-01`, `TPS-02`, `TPS-03a..c`, `TPS-04`, `TPS-05`, `TPS-06` | Reservation/beauty/thought/style/world-pawn/reachability/bill/haul patches | Active (selected follow-up targets deferred as noted in Section 6.1) |
| P1 (High TPS & FPS) | `TPS-07`, `TPS-08`, `TPS-09a..b`, `FPS-01`, `FPS-02`, `FPS-03` | Stat/temp/region/path caches, section unbox/edge-shadow pooling, draw audit | Active (`FPS-03` audited; additional section layers deferred) |
| P2 (Steady Wins) | `TPS-10a..f`, `TPS-11`, `GC-01`, `GC-02`, `GC-03` | Early exits, hungry-pawn tick cache, global + staggered periodic alert throttling, core helpers, `ColoredText`/`GenTypes` cache | Active (`10d`/`10e` reserved, `10f` audited, `GC-01`/`GC-02` core helpers ready) |
| P3 (Startup) | `GC-04` | Deterministic SHA-256 XML manifest cache w/ Gagarin yield | Manifest active; binary Def payload reload deferred |
| P4 (Experimental) | `TPS-12` | Opt-in parallel `TickList.Tick` (`Normal`/`Rare`/`Long`), multi-map `MapTemperature`/`GasGrid`, and map-reduce `WorldPawns` via 14 `Core.Parallel` primitives, 2 module partials, and 16 `ParallelHazardGuards` partials covering 115 unique hazard sites, 3-level lock DAG, TLS `Rand`, 96 isolated scratch fields (82+8+6), `SafeSimplePool<T>`, and 13 foreign-mod guard families | Implemented & active when opted in (default OFF) |

# 13. Sources and References

- Requirements baseline: [[req]]
- Reverse-engineering and complexity analysis: [[optimize_points]]
- Repository build & CI configuration:
  `PerformanceEnhancer/PerformanceEnhancer.csproj`, `RimWorldMod.slnx`,
  `.github/workflows/test.yml`, `.editorconfig`, `LICENSE.md`
- Project rules: `.agents/skills/general/SKILL.md`,
  `.agents/skills/doc/SKILL.md`, `.agents/skills/refactoring/SKILL.md`
