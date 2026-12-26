# Performance Enhancer

Thread-safe, vanilla-faithful performance optimizations for **RimWorld 1.7**.

## Overview

When a colony grows prosperous enough, RimWorld starts rationing
**time itself**.

When TPS drops, the universe stops moving. Colonists lose the basic dignity
of starving to death on schedule, and raiders freeze politely on your
doorstep for eternity. God (your single-threaded CPU) dies of exhaustion, and
the world simply quits advancing—not ending with a bang, just quietly giving
up before it even finishes dying.

When FPS drops as well, your own eyes join the conspiracy. Even if someone is
still burning to death inside the simulation, your retinas only receive an
occasional slideshow. Before long, your thriving settlement becomes a solemn
**death portrait**. Time might still be flowing somewhere behind the glass,
yet anything you cannot observe might as well be dead—though to be fair, the
instant the next frame finally arrives, that corpse of a screen miraculously
resurrects itself as a fresh chorus of red alerts: *Fire*, *Mental break*,
*Starvation*.

Low TPS is **the death of the universe**. Low FPS is **the blindness of the
observer**. If you would rather not turn your colony into a flash-frozen,
blindfolded doomsday museum, the remedy is simple: stop doing redundant math
and stop throwing garbage on the floor.

**Performance Enhancer** targets TPS, FPS, GC pressure, and startup time
without distorting vanilla gameplay rules or outcomes. Every optimization is
independently toggleable in Mod Settings.

## Key Features

- **Vanilla-faithful by default**: Except for opt-in experimental features,
  optimizations rely on exact caching, indexing, and early exits rather than
  rough sampling or gameplay shortcuts.
- **Individual toggles**: Enable or disable every optimization separately
  across four native Mod Settings tabs.
- **Thread-safe architecture**: Caches, indices, and scratch pools are built
  for concurrent access.
- **Zero save-file footprint**: Caches live strictly in runtime memory, so
  adding or removing the mod leaves no orphaned data in saves.
- **Fault isolation**: If a single module fails to patch, only that module is
  skipped while the rest continue running normally.
- **Missile Girl coexistence**: Detects `vr.missilegirl` at startup to prevent
  duplicate patching.
- **Localized UI**: Includes English and Japanese Mod Settings labels.

## Requirements & Load Order

- **RimWorld**: `1.7` (tested against `1.7.5041`)
- **Required**: Harmony (`brrainz.harmony`)
- **Optional (coexistence supported)**: Missile Girl (`vr.missilegirl`)

### Recommended Load Order

1. Harmony (`brrainz.harmony`)
2. Core / DLCs
3. Missile Girl (`vr.missilegirl`) *(if used)*
4. **Performance Enhancer** (`performanceenhancer.rimworld`)

## Installation

1. Install and enable Harmony.
2. Place this mod in your RimWorld `Mods` folder (or add it via your mod
   manager).
3. Enable the mod following the load order above, then restart RimWorld.
4. Open **Options -> Mod Settings -> Performance Enhancer** to review toggles
   and compatibility status.

## Optimization Modules

Every module has its own toggle. Stable items default to **ON**;
`OPT-TPS-12` defaults to **OFF**.

### TPS Tab

| ID | Feature | Notes |
| --- | --- | --- |
| `OPT-TPS-01` | Reservation Lookup Indexing | O(1) target lookups |
| `OPT-TPS-02` | Per-Cell Beauty Caching | Exact invalidation |
| `OPT-TPS-03a` | Situational Thought Indexing | Avoids extra scans |
| `OPT-TPS-03b` | Colony Aggregate Caching | Fewer allocations |
| `OPT-TPS-03c` | Style Dominance Caching | Memoizes floor stats |
| `OPT-TPS-04` | WorldPawn Quest Indexing | Reuses quest checks |
| `OPT-TPS-05` | Work Search Ordering & Pooling | Fast-exits bad jobs |
| `OPT-TPS-06` | Hauling Storage Negative Cache | Skips unhaulable scans |
| `OPT-TPS-07` | Stat Calculation Caching | Sharded single-probe |
| `OPT-TPS-08` | Comfort Temperature Caching | Zero-alloc FloatRange |
| `OPT-TPS-09a` | Region Update Skip | Avoids register churn |
| `OPT-TPS-09b` | PathFinder Request Pooling | Pools request arrays |
| `OPT-TPS-10a` | Repairable Early Exit | Flag check first |
| `OPT-TPS-10b` | Deep Drill Fast Path | Caches bedrock check |
| `OPT-TPS-10c` | Hungry Pawn Tick Cache | Once per tick per map |
| `OPT-TPS-11` | Alerts Throttling | Default 30 ticks |

- **Alert update interval**: Adjustable from `1` to `240` ticks. Changes to
  `OPT-TPS-11` and its interval apply **without restarting**.
- **`OPT-TPS-10d` / `OPT-TPS-10e`**: Reserved toggles awaiting safe
  lifecycle hooks; no patches are injected in the current build.
- **`OPT-TPS-10f`**: Audit-only. In RimWorld `1.7.5041`, the relevant
  `TickList` formatting is already inside exception blocks, so no overhead
  prefix is added.

### FPS & GC Tab

| ID | Feature | Notes |
| --- | --- | --- |
| `OPT-FPS-01` | Section Layer Enum Unboxing | Terrain & substructure |
| `OPT-FPS-02` | Section Layer Buffer Pooling | Edge shadow rebuilds |
| `OPT-FPS-03` | Dynamic Draw String Guards | Audited (no-op) |
| `OPT-GC-01` | Zero-Alloc Collection Helpers | Core helpers ready |
| `OPT-GC-02` | Zero-Alloc Radial Enumeration | Core enumerator ready |
| `OPT-GC-03` | Grammar & Rich-Text Cache | Bounded LRU caches |
| `OPT-GC-04` | XML Load-Time Cache | SHA-256 manifest |

- **`OPT-FPS-03`**: Audit-only. RimWorld `1.7.5041` already guards those
  diagnostic strings inside error/catch branches, so no patch is injected.
- **`OPT-GC-01` / `OPT-GC-02`**: Core zero-allocation helpers are implemented;
  caller transpilers are deferred to follow-up releases.
- **`OPT-GC-04`**: Currently computes and atomically stores a deterministic
  SHA-256 XML manifest; binary Def payload reloading is planned for a later
  release.

### Compatibility Tab

- **Missile Girl detection**: Shows whether `vr.missilegirl` is active along
  with per-module status badges.
- **Prefer PE alert throttling over Missile Girl Proton**: Default **OFF**.
  When enabled, disable Proton in Missile Girl to avoid duplicate work.
- **Enable debug hit/miss diagnostics**: Default **OFF**, live toggle. Adds
  lightweight lock-free counters for inspection (small overhead when on).
- **Copy Compatibility Summary**: Copies current module statuses to the
  clipboard for bug reports and benchmarks.

### Experimental Tab

- **`OPT-TPS-12` (Experimental Parallel Pawn Ticks)**: Default **OFF**.
  Includes a live CPU core limit slider (no restart required). Currently runs
  in **guarded safe mode**—only the barrier infrastructure and conflict
  guards are active, while concurrent `Pawn.Tick` dispatch stays gated until
  hazard-site soak testing is complete.
- Back up your saves before experimenting.
- Automatically stays inactive if Missile Girl `Soyuz`, `rwmt.rimthreaded`,
  or `overclock.performance` is enabled.

## Missile Girl Compatibility

When Missile Girl (`vr.missilegirl`) is installed, Performance Enhancer
inspects its active submodules at startup to avoid double-patching:

| Area | Missile Girl Module | Behavior |
| --- | --- | --- |
| Beauty (`TPS-02`) | `BeautyCache` | Yields while active in MG |
| WorldPawns (`TPS-04`) | Soyuz | Yields while active in MG |
| Stats (`TPS-07`) | `StatCache` | Yields while active in MG |
| Comfort Temp (`TPS-08`) | `TempCache` | Yields while active in MG |
| Repair / Drill (`TPS-10a/b`) | Repair / Drill | Yields while active in MG |
| Alerts (`TPS-11`) | Proton | Yields by default; overrideable |
| Parallel Ticks (`TPS-12`) | Soyuz | Auto-disabled with Soyuz |
| XML Load Cache (`GC-04`) | Gagarin | Auto-yields to Gagarin |

Status badges shown next to each toggle in Mod Settings:

- `Active`
- `Superseded (disable in MG)`
- `Yielded to Missile Girl`
- `Disabled`
- `Failed`

## Notes & Troubleshooting

- Most toggles require a **RimWorld restart** to take effect. A banner
  appears in Mod Settings whenever a restart is pending.
- Alert throttling, alert interval, parallel core limit, and debug hit/miss
  diagnostics apply live without restarting.
- If a module reports `Failed` or behaves unexpectedly, check the Player Log
  and include the output of **Copy Compatibility Summary** when reporting.
- Always back up saves before enabling experimental options or changing large
  mod lists.

## Verification & Development

See [docs/verification.md](docs/verification.md) for build commands, vanilla
parity checklists, benchmarking steps, and Missile Girl coexistence testing.

## License

[MIT License](LICENSE.md) — Copyright 2026- Hiroaki Yamamoto
