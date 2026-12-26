---
id: optimize_points
title: Optimization Points Analysis (RimWorld 1.7.5041)
type: reference
scope: project
description: >
  Catalog of FPS, TPS, and GC pressure optimization opportunities across
  RimWorld 1.7.5041 game and bundled libraries, with complexity estimates,
  thread-safety notes, and Missile Girl supersession strategy.
created: 2026-12-26
updated: 2026-12-26
tags:
  - performance
  - fps
  - tps
  - gc-pressure
  - reverse-engineering
  - rimworld-1.7
  - waylith
links:
  - "[[req]]"
---

# Overview

This document catalogs verified optimization opportunities for
[[req|PerformanceEnhancer]] targeting RimWorld `1.7.5041 rev1065` running on
the Waylith `.NET 10.0.15-waylithclr.dev` CoreCLR runtime with Brutal.Vulkan.
All metrics were obtained by static ECMA-335 metadata and IL inspection of the
installed binaries, cross-referenced with `RimWorld.runtimeconfig.json`,
`RimWorld.deps.json`, and high-level insights from Overclock (`3828406061`)
and Missile Girl (`3712928623`). No code from either reference mod is reused.

Per [[req]], every implemented optimization must:

- Be independently toggleable from Mod Settings.
- Be thread-safe (`general` skill rule 6).
- Follow explicit time/space trade-off rules (`general` skill rule 2).
- Supersede Missile Girl (`vr.missilegirl`) where a cleaner or faster
  algorithm exists; otherwise cooperate safely when installed.

# Runtime and Patchability Constraints

Inspection of `RimWorld.runtimeconfig.json` reveals critical architectural
facts that govern optimization strategy on RimWorld 1.7:

- **Not Unity/Mono**: `RimWorld.dll` bootstraps `Waylith.dll` and
  `Brutal.Vulkan.dll`. Unity API calls route to `UnityStubs.dll` via
  `WaylithClr.AssemblyNameRedirects` (`UnityEngine*=UnityStubs;...`).
- **Patchable boundary**:
  `WaylithClr.JitPatchableAssemblies` is set to `"Assembly-CSharp"` only, and
  `WaylithClr.JitNoInlinePatchableIntoDynamicMethods` is `true`.
  - **Tier A (Direct Harmony targets)**: `Assembly-CSharp.dll`. Note that
    dynamic-method inlining is disabled, so ultra-fine-grained Prefix/Postfix
    patches carry measurable call overhead; prefer coarse-grained hooks,
    replacement algorithms, or transpilers on tight inner loops.
  - **Tier B (Indirect / Upstream)**: `RimWorld.dll`, `Waylith.dll`,
    `UnityStubs.dll`, `Waylith.UnityCompat.dll`, `Brutal.*.dll`, and
    third-party libraries. Mods should mitigate these by reducing call volume
    and allocations originating from `Assembly-CSharp.dll`, or report upstream
    improvements rather than hooking non-patchable engine internals.
- **Compat runtime flags**:
  `MonoStringHashCode`, `MonoFloatFormatPrecision`, `FieldInjection`
  (`GCDescReserve=4`), `LaxCallvirt`, `LaxInterfaceDispatch`,
  `LaxMemberSignatures`, and `CatchableAccessViolations` are enabled. Avoid
  unnecessary interface dispatch, string hashing, and float formatting on hot
  paths.
- **Bundled zero-alloc library**: `CommunityToolkit.HighPerformance` (`8.4.2`)
  is already present in `RimWorld.deps.json`.

# Library Inventory Summary

Static scan of non-BCL assemblies in
`d:\SteamLibrary\steamapps\common\RimWorld`:

| Assembly | Size | LINQ (`<G>`) | Box | Regex | P/Invoke | Primary Role |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| `Assembly-CSharp.dll` | 15.66 MB | 5,224 | 1,299 | 233 | 0 | Game logic |
| `Waylith.dll` | 1.90 MB | 109 | 104 | 530 | 101 | Engine/Vulkan |
| `UnityStubs.dll` | 1.04 MB | 18 | 104 | 0 | 7 | Unity API shim |
| `RimWorld.dll` | 0.31 MB | 10 | 1 | 0 | 11 | ImGui/VK bridge |
| `Waylith.UnityCompat.dll` | 0.06 MB | 8 | 5 | 0 | 0 | GO/Comp world |
| `Waylith.Windowing.dll` | 2.33 MB | 0 | 278 | 0 | 626 | OS windowing |
| `Brutal.ImGui.dll` | 0.49 MB | 0 | 4 | 0 | 1,146 | ImGui bindings |
| `Brutal.Vulkan.Abstractions.dll` | 0.11 MB | 0 | 22 | 0 | 0 | VK helpers |
| `Brutal.Localization.dll` | 0.09 MB | 0 | 12 | 14 | 0 | L10n strings |
| `Brutal.Core.Strings.dll` | 0.06 MB | 0 | 15 | 0 | 0 | UTF-8/16 tools |
| `AssetsTools.NET.dll` | 0.21 MB | 0 | 93 | 2 | 0 | Asset bundles |
| `AssetRipper.TextureDecoder.dll` | 0.14 MB | 0 | 0 | 0 | 0 | Tex decoders |
| `PsdSharp.dll` | 0.15 MB | 1 | 14 | 0 | 0 | PSD loader |
| `Fmod5Sharp.dll` | 0.92 MB | 1 | 0 | 0 | 0 | Audio decoder |
| `ZstdSharp.dll` | 0.41 MB | 0 | 0 | 0 | 0 | Zstd SIMD |

Other notable assemblies: `RimWorldWaylith.PrepatcherCompat.dll` (66 KB,
0 LINQ/Box), `Waylith.Injection.dll` (56 KB, 3 Box), `Waylith.VideoDecode.dll`
(257 KB, 0 LINQ/Box), `Waylith.AssetBake.dll` (100 KB, 2 Box),
`Brutal.Core.Collections.dll` (34 KB, 3 Box), `Brutal.Core.Memory.dll` (19 KB,
0 Box), `Brutal.Texture.dll` (62 KB, 10 Box), `K4os.Compression.LZ4*.dll`
(1.3.8, native/fast LZ4 already bundled).

Also note: `Assembly-CSharp.dll` contains `1,828` iterator/async state machine
types (`>d__`), `5,144` `String::Concat` calls, `2,464` `Action::.ctor` calls,
`588` `StringBuilder::.ctor` calls, and only `10` `Parallel.For`/`ForEach`
call sites.

# Tier A: Direct Targets in `Assembly-CSharp.dll`

## A1. TPS Optimization Points

### OPT-TPS-01: Reservation Lookup Indexing (`Verse.AI.ReservationManager`)
- **Evidence**:
  - `CanReserve` (IL=609, 1 loop, 47 calls) and `CanReserveStack` (IL=333,
    1 loop, 26 calls) linearly scan the flat reservation list on every query.
  - `Reserve` (IL=739, 2 loops, 59 calls) allocates 2x `Reservation::.ctor`
    and calls `Enumerable::ToList<G>()`.
- **Impact**: High TPS, low-medium GC. Hot on every tick for every pawn
  evaluating work, hauling, and tending.
- **Complexity**:
  - Current: $O(R)$ time per query ($O(P \cdot R)$ per tick), $O(R)$ space.
  - Proposed: Target-keyed bucket index (`Dictionary<LocalTargetInfo, ...>` or
    cell-index/thingID-keyed map) with pooled small lists -> $O(1)$ amortized
    lookup, $O(R)$ extra index space.
- **Trade-off**: Prioritize time complexity (space overhead is tiny relative
  to map size).
- **Thread-safety**: Per-map reader-writer lock or partitioned concurrent
  buckets synced with `Reserve`/`Release`/`ExposeData`.
- **Reference insight**: Overclock reports ~1.15 us -> ~0.35 us per call.
- **Setting key**: `EnableReservationIndex`.

### OPT-TPS-02: Per-Cell Beauty Caching (`RimWorld.BeautyUtility`)
- **Evidence**:
  - `AverageBeautyPerceptible` (IL=179) calls `FillBeautyRelevantCells`
    (IL=292, 3 loops) and `CellBeauty` (IL=377, 1 loop, 21 calls:
    `GetStatValueAbstract`x2, `ThingsListAt`, `GetSlotGroup`, `TerrainAt`,
    `IsPolluted`).
  - Re-evaluates ~230 cells on every pawn beauty update.
- **Impact**: High TPS.
- **Complexity**:
  - Current: $O(C_{rad} \cdot T_{cell})$ per beauty check.
  - Proposed: Flat `float[]` beauty grid + `int[]` stamp/dirty bitset per map
    -> $O(C_{rad})$ with ~1 array load per cell on hit; $O(N_{cells})$ space
    (~250 KB for a 250x250 map).
- **Dirty invalidation**: Invalidate cell on thing spawn/despawn, terrain/roof
  change, pollution change, or slot group change, plus bounded periodic TTL
  (e.g., 1,024 ticks) as a safety net.
- **Thread-safety**: Per-map arrays with atomic version stamps; safe for
  concurrent reads.
- **Missile Girl**: **Supersede & deprecate**. Missile Girl shrinks
  `SampleNumCells_Beauty` using a non-thread-safe `static Pawn curPawn` field,
  altering vanilla results. Exact cell caching is faster and 100% faithful.
- **Setting key**: `EnableBeautyCellCache`.

### OPT-TPS-03: Situational Thought Tracking & Colony Aggregates
- **Evidence**:
  - `RimWorld.SituationalThoughtHandler::UpdateAllMoodThoughts` (IL=352,
    5 loops) linearly scans existing thoughts per precept/thought worker.
  - `CheckRecalculateSocialThoughts` (IL=370, 3 loops) allocates
    `CachedSocialThoughts::.ctor` and a `DefaultInterpolatedStringHandler`.
  - `ThoughtWorker_YoungstersMoodBase::ChildrenWithMoodInColony` (IL=246)
    calls `Enumerable::Where<G>()`, allocating enumerator/delegate objects.
  - `ThoughtWorker_MyChildEnslaved::ChildrenEnslavedCount` (IL=48) calls
    `Enumerable::Count<G>()`.
  - `ThoughtWorker_StyleDominance::PostProcessDescription` (IL=105) calls
    `Enumerable::Select<G>()`.
  - `IdeoUtility::GetStyleDominanceFromCellsCenteredOn` (IL=299, 2 loops)
    recomputes floor style dominance per cell rather than once per floor def.
  - Colony-wide precept checks (e.g., `ThoughtWorker_Precept_AnimalBodySize`)
    walk all colonists per colonist.
- **Impact**: High TPS, medium GC (large colonies / Ideology DLC).
- **Complexity**:
  - Current: $O(S \cdot T)$ thought matching; $O(P^2)$ colony-wide queries;
    $O(C_{scan})$ repeated style lookups.
  - Proposed: `HashSet<ThoughtDef>` / indexed lookup -> $O(S + T)$;
    event-invalidated per-faction/map aggregates (pawn spawn/despawn/death/
    faction change) -> $O(1)$ read; per-scan `TerrainDef` cache ->
    $O(D_{floor})$ lookups.
- **Thread-safety**: Immutable snapshot records swapped via
  `Volatile.Write`/`Read` or per-pawn local scratch buffers.
- **Setting key**: `EnableThoughtCache`, `EnableColonyAggregateCache`,
  `EnableStyleDominanceCache`.

### OPT-TPS-04: WorldPawn Tick & Quest-Reservation Indexing
- **Evidence**:
  - `RimWorld.Planet.WorldPawns::WorldPawnsTick` (IL=673, 3 loops, 55 calls)
    invokes `ProfilerBlock::.ctor`x4, `Object::ToString`x4, and
    `String::Concat`x4 (verify debug guards; high GC risk if unguarded).
  - `GetSituation` (IL=124, 10 calls) runs up to 10 expensive checks including
    `QuestUtility::IsReservedByQuestOrQuestBeingGenerated`,
    `CaravanUtility::IsCaravanMember`, `IsBorrowedByAnyFaction`, and
    `ForSaleBySettlement` repeatedly per off-map pawn.
- **Impact**: High TPS (late-game saves with hundreds of world pawns), medium
  GC.
- **Complexity**:
  - Current: $O(W \cdot K)$ per tick ($K$ = quest/caravan/trade scans).
  - Proposed: Event-maintained `HashSet<Pawn>` (or generation-stamped map) for
    quest-reserved and borrowed pawns -> $O(1)$ membership check.
- **Missile Girl**: **Supersede** `Soyuz` mothball patch. Missile Girl checks
  `defName.EndsWith("Addiction")` / `"Tolerance"` (string-based heuristic that
  can alter gameplay). Prefer exact reservation indexing and optional
  configurable mothball policy.
- **Setting key**: `EnableWorldPawnIndex`.

### OPT-TPS-05: Work Search Ordering & Allocation Reduction
- **Evidence**:
  - `RimWorld.JobGiver_Work::TryIssueJobPackage` (IL=2318, 4 loops, **16
    `newobj`** allocations).
  - `RimWorld.WorkGiver_DoBill::TryFindBestIngredientsHelper` (IL=919, 2 loops,
    6 `newobj`: `RegionEntryPredicate`, `RegionProcessor`, display class,
    collections).
  - `Verse.Reachability::CanReach` (IL=924) calls `GenCollection::Any<G>`x2
    and allocates `new string[]` on error/path branches.
  - Map-wide fallback work scans test `CanReach` before checking cheap job
    validity predicates (confirmed by Overclock: ~3.7x faster with zero vanilla
    diff).
- **Impact**: High TPS, high GC reduction.
- **Complexity**:
  - Current: $O(C_{cand} \cdot (R_{bfs} + V_{cheap}))$.
  - Proposed: Swap check order to $O(C_{cand} \cdot V_{cheap} + C_{valid}
    \cdot R_{bfs})$ where $C_{valid} \ll C_{cand}$; hoist/reuse predicate
    buffers and per-thread scratch lists.
- **Thread-safety**: Use `[ThreadStatic]` scratch lists/buffers rather than
  shared statics.
- **Setting key**: `EnableWorkSearchReorder`.

### OPT-TPS-06: Hauling Storage Filtering & Negative Caching
- **Evidence**:
  - `RimWorld.StoreUtility::TryFindBestBetterStoreCellFor` (IL=203) walks
    every cell of priority-ordered slot groups.
  - `TryFindBestBetterNonSlotGroupStorageFor` (IL=511) calls `CanReach` and
    `IsReservedByAnyoneOf` per destination.
  - `IsGoodStoreCell` (IL=236) runs `NoStorageBlockersIn`, `CanReserveNew`,
    `ContainsStaticFire`, `BlocksConstruction`, and `CanReach`.
  - `RimWorld.ListerHaulables::CellsCheckTick` (IL=188, 2 loops).
- **Impact**: High TPS (busy colonies with large stockpiles).
- **Complexity**:
  - Current: $O(H \cdot G \cdot C_{cells})$ per haul scan.
  - Proposed: Maintain per-slot-group free-cell index (skip full/blocked
    cells) + per-item negative cache keyed by `(Thing, storageVersion)`
    invalidated when storage contents/settings/priority change -> $O(1)$ skip
    for unhaulable items.
- **Thread-safety**: Per-map atomic `storageVersion` counter; lock-free read
  check.
- **Setting key**: `EnableHaulStorageCache`.

### OPT-TPS-07: Stat Calculation Caching (`RimWorld.StatWorker`)
- **Evidence**:
  - `GetValueUnfinalized` (IL=3123, **25 loops**, 184 calls).
  - `GetValue` (IL=222) performs **redundant dictionary lookups**
    (`TryGetValue` + `ContainsKey` + `get_Item` + `set_Item`) and allocates
    `new StatCacheEntry` per miss.
  - `GetOffsetsAndFactorsExplanation` (IL=6138, 15 loops, 9 LINQ calls,
    18 `newobj`) — UI-heavy, optimize only when opened.
- **Impact**: High TPS, medium GC.
- **Complexity**:
  - Current: $O(P_{stats} \cdot L_{modifiers})$ uncached; 3x hash probes on
    cache hit path.
  - Proposed: Single-probe `CollectionsMarshal.GetValueRefOrAddDefault` or
    bounded generational cache invalidated on pawn/equipment/hediff/gene/room
    dirty events -> $O(1)$ single lookup, zero allocation on hit.
- **Thread-safety**: Sharded `ConcurrentDictionary` or per-worker L1 + shared
  versioned L2 (no racy static `Dictionary`).
- **Missile Girl**: **Supersede & deprecate**. Missile Girl's
  `StatWorker_Patch` uses a non-thread-safe static `Dictionary<int,
  CachedUnit>` with fixed tick expiry. Event-driven + thread-safe caching is
  strictly superior.
- **Setting key**: `EnableStatCache`.

### OPT-TPS-08: Temperature Range Caching (`Verse.GenTemperature`)
- **Evidence**:
  - `ComfortableTemperatureRange` overloads (IL=119, IL=132) allocate
    **2x delegate + 2x `Enumerable::Sum<G>` + `new FloatRange`** per call.
  - `EqualizeTemperaturesThroughBuilding` (IL=753, 6 loops, 57 calls).
- **Impact**: Medium TPS, high GC reduction.
- **Complexity**:
  - Current: $O(A_{apparel})$ + heap allocations per call.
  - Proposed: Event-invalidated per-pawn `FloatRange` cache (dirty on apparel,
    hediff, gene, equipment, or life-stage change) -> $O(1)$, zero alloc.
- **Missile Girl**: **Supersede & deprecate**. Missile Girl clears its entire
  non-thread-safe static `Dictionary<int, FloatRange>` every single tick and
  performs double lookup (`ContainsKey` + `Add`).
- **Setting key**: `EnableComfortTempCache`.

### OPT-TPS-09: PathFollower, Region Updates & RimWorld 1.7 PathFinder
- **Evidence**:
  - `Verse.AI.Pawn_PathFollower::PatherTick` (IL=1322, 86 calls) constructs
    **3x `DefaultInterpolatedStringHandler`** (verify conditional guards),
    plus `NeedNewPath` (IL=869, 54 calls), `TryEnterNextPathCell` (IL=701,
    2x `new Stance_Cooldown`), `CostToMoveIntoCell` (IL=436, enumerates a
    dictionary/collection every cell).
  - `Verse.RegionListersUpdater::RegisterInRegions` / `DeregisterInRegions`
    (IL=93 each) remove and re-add pawns even when the region set is unchanged.
  - **RimWorld 1.7 note**: `Verse.PathFinder::FindPathNow` already uses
    `PathFinderMapData::GatherData` (`Parallel.ForEach`) and
    `Unity.Jobs.IJobExtensions::Run` / `Gilzoide.ManagedJobs.ManagedJob`.
    However, it still allocates `new PathRequest[1]` on synchronous calls and
    invokes `ForceCompleteScheduledJobs`.
- **Impact**: Medium-high TPS, medium GC.
- **Complexity**:
  - Region update skip: $O(R_{touch})$ remove+add -> $O(1)$ reference/id check
    when unchanged.
  - PathRequest array pooling: eliminates per-call array allocation.
- **Setting key**: `EnableRegionUpdateSkip`, `EnablePathFinderPooling`.

### OPT-TPS-10: Animal/Mech Filtering, Feeding Lists & Minor Hot Fixes
- **Evidence**:
  - `RimWorld.ListerBuildingsRepairable::UpdateBuilding` (IL=109) calls
    `ListFor` and `HashSetFor` before checking `def.building.repairable` and
    `def.useHitPoints`.
  - `RimWorld.CompDeepDrill::CanDrillNow` (IL=61) calls
    `DeepDrillUtility::GetBaseResource(map, pos)` repeatedly; biome bedrock
    short-circuit avoids extra lookups.
  - `RimWorld.WorkGiver_FeedBabyManually` (IL=200) and
    `WorkGiver_FeedPatient` (IL=239) benefit from once-per-tick hungry pawn
    list caching.
  - `RimWorld.WealthWatcher::CalculateWealthItems` (IL=177) calls
    `ThingOwnerUtility::GetAllThingsRecursively` (3 `box` instructions) and
    allocates a `List<Thing>` + predicate delegate.
  - `RimWorld.SignalManager::SendSignal` (IL=263) dispatches linearly across
    all receivers (Overclock audit notes 208 `ISignalReceiver` overrides).
  - `Verse.TickList::Tick` (IL=599, 5 loops, 3x
    `DefaultInterpolatedStringHandler`, `ToStringSafe`x2) and
    `Verse.TickManager::DoSingleTick` (IL=578, `ToString`x14): audit guards so
    formatting only runs on exceptions.
  - Pawn container caching: cache list of pawns inside containers until a
    holder actually changes (per Overclock insight).
  - Faction animal/mech lists: maintain filtered sub-lists rather than
    scanning all faction pawns.
- **Impact**: Medium TPS, low-medium GC.
- **Missile Girl**: Supersedes `ListerBuildingsRepairable_Patch` and
  `CompDeepDrill_Patch` cleanly with identical early-exit semantics.
- **Setting key**: `EnableRepairableEarlyExit`, `EnableDeepDrillFastPath`,
  `EnableHungryPawnTickCache`, `EnableContainerPawnCache`,
  `EnableFactionPawnTypeCache`, `EnableHotPathDiagnosticGuards`.

### OPT-TPS-11: Alerts Throttling (`RimWorld.AlertsReadout`)
- **Evidence**:
  - `AlertsReadoutUpdate` (IL=1639, **18 loops**, 126 calls, 4x
    `ProfilerBlock`, 1 `new List`).
  - `AlertsReadoutOnGUI` (IL=390, 2 loops, allocates `new Color`).
- **Impact**: Medium TPS & FPS (especially late-game colonies with many
  quest/DLC alerts).
- **Complexity**: Amortizes $O(A \cdot C_{alert})$ over configurable tick/frame
  intervals.
- **Missile Girl**: **Supersede or cooperate** with Proton module. If Missile
  Girl is absent, provide native per-alert interval/disable settings matching
  vanilla UI design ([[req]]).
- **Setting key**: `EnableAlertThrottling`.

### OPT-TPS-12: Experimental Parallel Pawn Ticks
- **Evidence**: `Assembly-CSharp.dll` currently runs pawn ticking on a single
  thread (only 10 `Parallel.For`/`ForEach` sites exist). Overclock reports
  ~175 -> ~490 TPS on a 350-colonist save with parallel pawn ticks (off by
  default due to RNG nondeterminism).
- **Impact**: Very high TPS on multi-core CPUs.
- **Caveat**: High complexity and mod-compatibility risk. Requires thread-safe
  `Rand`, shared collection isolation (see `Overclock/1.7/Audit/
  hazard_sites.txt`: `ThingOwnerUtility`, `ReservationManager`,
  `RegionListersUpdater`, `SituationalThoughtHandler`, `MapPawns`,
  `DesignationManager`, `MapDrawer`, `WealthWatcher`, `MemoryThoughtHandler`,
  `PawnRenderTree`), and deferred main-thread commit queues for unsafe APIs
  (Sound, UI Messages).
- **Setting key**: `EnableParallelPawnTicks` (default: `false`),
  `ParallelPawnTickCores` (default: logical CPU core count, live-updatable).

## A2. FPS & Rendering Optimization Points (`Assembly-CSharp.dll`)

### OPT-FPS-01: Eliminate Enum Boxing in Section Layers
- **Evidence**:
  - `RimWorld.SectionLayer_TerrainEdges`: **44 `box`** total
    (`DrawCorners`: 24x `EdgeDirections`/`CornerDirections`; `DrawLoop`: 18x;
    `ShouldDrawLoop`: 2x).
  - `RimWorld.SectionLayer_SubstructureProps`: **26 `box`** total
    (`DrawCorners`: 24x; `Regenerate`: 2x).
- **Impact**: Medium-high FPS spike reduction during map edits/mining/
  building, eliminates major GC bursts during section rebuilds.
- **Fix**: Replace boxed enum calls (likely `HasFlag`/`ToString`/interface
  dispatch) with unboxed integer bitwise operations (`(mask & flag) != 0`).
- **Complexity**: Same $O(C_{section})$, zero heap allocation per corner/edge.
- **Setting key**: `EnableSectionLayerUnbox`.

### OPT-FPS-02: Section Layer Rebuild Allocations
- **Evidence**:
  - `Verse.SectionLayer_EdgeShadows::Regenerate` (IL=2361, **30 `newobj`/
    `newarr`**, including 3x `new bool[]`, `<>c__DisplayClass9_0`, `Action`,
    24x `Vector3`).
  - `Verse.SectionLayer_Terrain::Regenerate` (IL=1601, 16 `new`).
  - `Verse.SectionLayer_SunShadows::Regenerate` (IL=1451, 12 `new`).
  - `Verse.SectionLayer_LightingOverlay::GenerateLightingOverlay` (IL=1094,
    8 `new`: 2x `new int[]`, `new Color32[]`).
  - `Verse.SectionLayerGeometryMaker_Solid::MakeBaseGeometry`
    (IL=796, 9 `new`).
- **Impact**: Medium FPS smoothness (reduces stutter when dirtying sections).
- **Fix**: Reuse thread-local/layer-local `List<T>` / `ArrayPool<T>` scratch
  arrays and avoid closure allocations.
- **Setting key**: `EnableSectionLayerPooling`.

### OPT-FPS-03: Dynamic Draw & PawnRenderTree Per-Frame Strings
- **Evidence**:
  - `Verse.DynamicDrawManager::DrawDynamicThings` (IL=477) constructs
    **2x `DefaultInterpolatedStringHandler`** and 1x `ProfilerBlock`.
  - `Verse.PawnRenderTree::ParallelPreDraw` (IL=346) allocates an object and
    builds a `DefaultInterpolatedStringHandler` per pawn.
  - `Verse.PawnRenderTree::Draw` (IL=375) creates `ProfilerBlock`x2 and a
    `DefaultInterpolatedStringHandler`.
  - Note: `DrawSilhouettes` (IL=409) already uses `IJobParallelFor` in 1.7.
- **Impact**: Medium FPS & steady per-frame GC reduction (proportional to
  visible pawn count).
- **Fix**: Guard diagnostic/profiler string formatting behind an active-debug
  or profiler-enabled flag; skip redundant `GetHashCode`/`HashCombine` if not
  changed.
- **Setting key**: `EnableDrawStringGuards`.

## A3. Cross-Cutting GC Pressure Points (`Assembly-CSharp.dll`)

### OPT-GC-01: Hot-Path Boxing in `ThingOwner<T>` & `GenCollection`
- **Evidence**:
  - `Verse.ThingOwner<T>::TryAdd` (**10 `box`**), `TryAddRangeOrTransfer`
    (**4 `box`**), `ExposeData` (**2 `box`**).
  - `Verse.ThingOwnerUtility::GetAllThingsRecursively` (**3 `box`**).
  - `Verse.GenCollection::TryRandomElementByWeight` (**3 `box`**, 4 loops) and
    `RandomElementByWeight` (**2 `box`**, 4 loops); `TryRandomElement` (4 LINQ
    calls).
- **Impact**: Medium GC reduction across AI, hauling, inventory, and combat.
- **Fix**: Generic constraints / `EqualityComparer<T>.Default` / loop-based
  weight sampling without iterator/LINQ wrappers.
- **Setting key**: `EnableZeroAllocCollectionHelpers`.

### OPT-GC-02: `GenRadial::RadialCellsAround` Iterator Allocation
- **Evidence**: Overloads allocate `<RadialCellsAround>d__16` / `d__17`
  heap state machines on every call.
- **Impact**: Medium GC reduction during explosions, beauty, cover, fire, and
  placement scans.
- **Fix**: Provide struct enumerator or direct indexed `RadialPattern` loop
  helpers where callers can be transpiled.
- **Setting key**: `EnableZeroAllocRadial`.

### OPT-GC-03: Regex & Grammar Resolver Overhead
- **Evidence**:
  - `Verse.Grammar.Rule_String::.ctor`: **27 Regex calls** (33 total in type).
  - `Verse.Grammar.GrammarResolver::ResolveAllFunctions`: **26 Regex calls**
    (31 total in type); `ResolveUnsafe` (IL=1436, 8 loops, 10 `new`).
  - `Verse.ColoredText::Resolve`: 3 Regex calls, 3 loops; `StripTags`: 2.
  - `Verse.GenTypes::TryGetMixedAssemblyGenericType`: 17 Regex calls, 2 loops.
- **Impact**: Low-medium TPS/FPS, medium GC (quest generation, combat logs,
  rich-text UI rendering).
- **Fix**: Replace hot regex matching with compiled/source-generated regex or
  `ReadOnlySpan<char>` parsers; cache `ColoredText::Resolve` results in a
  bounded LRU cache.
- **Setting key**: `EnableTextAndGrammarCache`.

### OPT-GC-04: XML Load-Time Optimization (`LoadedModManager`)
- **Evidence**: `Verse.LoadedModManager::ParseAndProcessXML` (IL=767, 4 loops,
  5 `new`) calls `String::ToLower()` and `String::Split()` across XML nodes;
  `DirectXmlLoader::XmlAssetsInModFolder` (IL=574, 10 `new`).
- **Impact**: Startup load time only (no runtime TPS/FPS impact).
- **Missile Girl**: Gagarin implements XML caching. Either **cooperate**
  (yield when Gagarin is active) or implement a clean content-hashed binary
  cache (see [[req]]).
- **Setting key**: `EnableXmlLoadCache`.

# Tier B: Engine & Bundled Libraries (Indirect / Upstream)

Because `WaylithClr.JitPatchableAssemblies` only includes `Assembly-CSharp`,
the items below cannot be cleanly Harmony-patched by default. They serve as
(a) guidance for keeping `Assembly-CSharp` call pressure low, and (b) a list
of upstream engine bottlenecks.

## B1. `RimWorld.dll` (Waylith ImGui & Vulkan Render Bridge)
- `RimWorldWaylith.Rendering.TransparentDepthOrder::Compute` (IL=556, 3 loops)
  allocates `new ushort[]`, `new float[]`, and `new int[]` per call -> should
  use `ArrayPool<T>` or persistent per-feature buffers.
- `RimWorldWaylith.Rendering.WorldRenderFeature::CaptureFrame` (IL=891,
  4 loops) allocates `new CameraSlot[]`, `new CameraSlot`, and frame lists.
- `RimWorldWaylith.Rendering.CameraTextureBaker::TryReadPixels` (IL=1083,
  17 `newobj`), `AcquireDepth` (IL=464, `DefaultInterpolatedStringHandler`),
  and `Render` (allocates `List` inside `Monitor.Enter`).
- `RimWorldWaylith.Imgui.TextLayout::Layout` (IL=1216, 4 loops) calls
  `RichText::Parse` twice; `AdvancesFor` allocates `GlyphAdvances`x2 + array.
- `ImGuiVulkanRenderer::UpdateTexture` (IL=1666) and `RecordDraws` (IL=1546,
  8 `new`) plus `ImGuiGuiBackend::DrawText` (IL=1113, 3 loops) and
  `AddImageRect` (IL=650, 6 `new`) dominate UI frame time.
- **Mod-side mitigation**: Minimize redundant `Widgets`/`GUI` text draws,
  avoid unnecessary `PortraitsCache` invalidations, and throttle UI updates.

## B2. `Waylith.dll` (Core Engine, Vulkan, Shaders, Texture Cache)
- **Regex heavy**: `530` Regex calls (`ShaderMetadataParser`: 197; generated
  runners: 302; `RuntimeShaderCompiler`: 8) -> affects shader compile/load
  times.
- **Per-frame engine loop**: `EngineApplication::RunFrame` (IL=2083) allocates
  13 `FrameProfiler::Scope` + 2 `DefaultInterpolatedStringHandler`.
- **Batch rendering**: `MeshBatchRenderer::RecordPass` (IL=901, 7 loops),
  `DrawBatchInstanced` (IL=822, calls `FormatDraw`x3 + `String::Concat`x3),
  `TryWriteMaterialStorage` (IL=326, 3 `newobj` in 2 loops),
  `ResolveTextureBinding` (IL=324, 4 `newobj`).
- **Pipeline cache**: `MeshPipelineCache::GetOrCreatePipeline` (IL=2682,
  8 `newobj`, 19 `AppendLiteral` + 14 `AppendFormatted`).
- **Texture cache**: `TextureCacheStore::StoreLater` spawns a `new Thread`
  instead of using `ThreadPool` or a persistent worker; `Sweep` (IL=1167,
  12 `newobj`, 3 LINQ `Select`).
- **Boxing**: `GraphicsDevice::DebugUtilsCallback` (10 `box`, `Enum::HasFlag`
  x5); `MeshBatchRenderer::Dispose` (1 `box`).
- **LINQ**: `109` calls (`TextureCacheStore`: 16, `RdoMode`: 10,
  `GraphicsDevice`: 9).
- **Texture encoding**: `Bc7BlockEncoder` contains massive CPU loops; prefer
  `TextureBlockEncoder::TryBeginEncodeFromPixelsOnGpu` when available.

## B3. `UnityStubs.dll` & `Waylith.UnityCompat.dll`
- `UnityEngine.Graphics::TryBlitWithMaterial` (IL=465, **15 `newobj`/`newarr`**
  including `new Mesh()` and `new Vector3[]`); `SampleTextureRect` and
  `DownsampleTextureRectBox` allocate `new Color32[]` per call.
- `UnityEngine.Graphics::EnqueueInstancedDirect` and
  `DrawMeshInstancedIndirect` allocate `MeshDrawCommand` and helper lists per
  call.
- `UnityEngine.MaterialPropertyBlock` copy constructor (IL=1004, **10 loops,
  13 `newobj`, 3x `Array::Clone`**).
- `UnityEngine.Mesh`: `RebuildEngineStorage` (IL=1073, 12 `new`),
  `CombineMeshes` (IL=595, 2x `ToArray()` + 5 `new`),
  `DecodeVector3`/`4`/`ColorAttribute` allocate arrays every call.
- `UnityEngine.GUI` (97 `newobj`/`newarr`) & `GUILayoutGroup` (IL=759-914) &
  `TMPro.TextMeshPro::GenerateTextMesh` (IL=1678, 14 `new`).
- **Boxing**: `Unity.Collections.NativeArray`/`NativeHashMap`/`NativeList`/
  `NativeParallelHashMap`/`NativeQueue`/`NativeSlice` (2 `box` each),
  `GUILayout` (9), `Assert` (14).
- `Waylith.UnityCompat.UnityWorld`: `DispatchOnGUI` (IL=341, 2 `new` per
  dispatch), `FindObjectsByType` (IL=255, 3 loops, allocates list),
  `ReleaseGameObject` (`ToArray()`), `InvokeMessagesForActiveBehaviours`
  (locks + copies list).
- **Mod-side mitigation**: Reuse `MaterialPropertyBlock` instances instead of
  copying, avoid `Graphics.Blit` / `Mesh.CombineMeshes` in hot paths, and keep
  active `MonoBehaviour.OnGUI` count minimal.

## B4. Third-Party & Auxiliary Libraries
- **`AssetsTools.NET.dll` (v3.0.0, targets legacy `netstandard`)**:
  - **93 `box` instructions** (`AssetTypeValue`: 23, `ValueBuilder`: 13).
  - Ships pure-C# `LZ4ps.LZ4Codec` instead of using the already-bundled SIMD/
    optimized `K4os.Compression.LZ4` (`1.3.8`).
  - `LZ4BlockStream::Read` allocates 2x `MemoryStream`, `byte[]`, and
    `Lz4DecoderStream` per read; also uses legacy `ArrayList`.
- **`Brutal.ImGui.dll` (2026.6.0)**: `1,146` P/Invokes to `imgui`; minimize
  redundant UI calls and UTF-16 <-> UTF-8 conversions per frame.
- **`Brutal.Core.Strings.dll` (2026.9.0)**: `15` `box` in `Utf8`/`Utf16`.
- **`Brutal.Localization.dll` (2026.5.0)**: `11` `box` in `LString`,
  `14` Regex calls.
- **`Brutal.Vulkan.Abstractions.dll` (2026.9.0)**: `20` `box` in
  `DebugUtilsMessengerCallbacks` (validation/debug path).
- **`AssetRipper.TextureDecoder.dll` (1.3.0)**: `649` + `168` allocs in
  `Bc7Tables`/`Bc6hTables` (static table initialization).
- **`PsdSharp.dll` (1.2.0)**: `31` `MemoryStream` allocs, `14` `box`, load
  time only.
- **`Fmod5Sharp.dll` (3.1.0)**: `44` allocs in `BitStream`, `24`
  `MemoryStream`, load time only.
- **`Waylith.Windowing.dll`**: `278` `box` (mostly X11/Wayland/Win32 event
  paths), `626` P/Invokes (`user32`: 139 on Windows).
- **`RimWorldWaylith.PrepatcherCompat.dll` & `Waylith.Injection.dll`**:
  Reflection-heavy startup (`GetParameters`, `Assembly.GetType`,
  `String::Concat`); load time only.
- **`ZstdSharp.dll` (0.8.8)**: Clean (`0` LINQ, `0` Regex, `0` Box); uses
  `System.Runtime.Intrinsics`.

# Recommended Implementation Priority

| Priority | IDs | Expected Gain | Risk | Missile Girl |
| --- | --- | --- | --- | --- |
| P0 | TPS-01, TPS-02, TPS-03 | Very high TPS | Low | Supersede beauty |
| P0 | TPS-05, TPS-06, TPS-04 | Very high TPS | Low-Med | Supersede mothball |
| P1 | TPS-07, TPS-08, TPS-09 | High TPS, low GC | Low-Med | Supersede |
| P1 | FPS-01, FPS-02, FPS-03 | Smoother FPS | Low | N/A |
| P2 | TPS-10, TPS-11, GC-01..03 | Steady win | Low | Supersede/coop |
| P3 | GC-04 (XML cache) | Faster startup | Med | Coop w/ Gagarin |
| P4 | TPS-12 (Parallel ticks) | Massive TPS | High | Off by default |

# Sources

- RimWorld `1.7.5041 rev1065` installation:
  `d:\SteamLibrary\steamapps\common\RimWorld\` (`Version.txt`,
  `RimWorld.runtimeconfig.json`, `RimWorld.deps.json`, and ECMA-335 IL scans
  of game/engine/third-party DLLs).
- Overclock (`3828406061`): `About\About.xml`, `1.7\Audit\hazard_sites.txt`,
  `1.7\Audit\redirect_methods.txt` (conceptual insights only).
- Missile Girl (`3712928623`): `README.md`, `About\About.xml`, and
  `Source\` optimization/patch structure (conceptual insights and
  compatibility analysis only).
- Project requirements: [[req]].
