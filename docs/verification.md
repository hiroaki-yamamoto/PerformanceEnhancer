# RimWorld 1.7.5041 Verification and Benchmarking Guide

[![Test](https://github.com/hiroaki-yamamoto/PerformanceEnhancer/actions/workflows/test.yml/badge.svg)](https://github.com/hiroaki-yamamoto/PerformanceEnhancer/actions/workflows/test.yml)

This guide defines the repeatable procedure for validating PerformanceEnhancer
on RimWorld `1.7.5041 rev1065` after building Release binaries.

## 1. Pre-Flight Checks

1. Build Release and run unit tests:
   - `dotnet build PerformanceEnhancer/PerformanceEnhancer.csproj -c Release`
   - `dotnet test PerformanceEnhancer.Tests/PerformanceEnhancer.Tests.csproj`
2. Confirm `1.7/Assemblies/PerformanceEnhancer.dll` is present and no extra
   dependency files were emitted.
3. Confirm active load order in RimWorld:
   - `brrainz.harmony`
   - Core / DLCs
   - `vr.missilegirl` (optional, for compatibility pass)
   - `performanceenhancer.rimworld`

## 2. Startup and Compatibility Smoke Test

1. Launch RimWorld with Dev Mode enabled.
2. Open the Player Log and verify:
   - `[PerformanceEnhancer] Initialized. MissileGirl=<True|False>.`
   - Zero `[PerformanceEnhancer] Module ... failed to apply` errors.
   - Zero Harmony patch exceptions or missing method errors.
3. Open **Options -> Mod Settings -> Performance Enhancer**:
   - Inspect **Compatibility** tab to verify expected statuses (`Active`,
     `Yielded to Missile Girl`, or `Superseded`).
   - Click **Copy Compatibility Summary** and archive the snapshot alongside
     benchmark results.
   - Verify the **Restart required** banner appears when toggling any
     restart-required checkbox and disappears when restored.

## 3. Vanilla Parity Checklist

Test each scenario with PerformanceEnhancer **disabled** (baseline) and
**enabled** (all P0 + P1 toggles on):

| Module | Scenario | Expected Parity |
| --- | --- | --- |
| `OPT-TPS-01` | Multiple colonists hauling/building/tending | No double reservations; stuck pawns = 0 |
| `OPT-TPS-02` | Build wall/floor, add filth, pollute, place multi-tile table | Room/cell beauty readout matches baseline |
| `OPT-TPS-03a/b` | Mood tab updates, Biotech child mood/slavery | Identical mood offsets and labels |
| `OPT-TPS-03c` | Ideology room style dominance overlay | Identical room dominance score |
| `OPT-TPS-04` | Off-map quest pawns, borrowed pawns, caravans | No prematurely GC'd quest pawns |
| `OPT-TPS-05` | Unreachable bills, walled-off targets | Identical chosen jobs and unreachable failure |
| `OPT-TPS-06` | Full stockpiles -> raise priority / free cell | Immediate hauling resumes |
| `OPT-TPS-07` | Swap weapon/apparel, add hediff, gain trait | Pawn stats update immediately |
| `OPT-TPS-08` | Equip/remove parka, xenogene temperature edit | Comfortable temperature range matches |
| `OPT-TPS-09a` | Drafted pawn moves across doors and rooms | Region listers stay exact |
| `OPT-TPS-09b` | Repeated synchronous path requests & map close | Zero retained pawn/map references |
| `OPT-FPS-01` | Terrain edges & substructure props rebuild | Visual parity on corners/loops |
| `OPT-FPS-02` | Mine/build walls triggering edge shadow rebuild | Visual parity of edge shadows |

## 4. TPS / FPS / GC Benchmark Matrix

Capture measurements across three representative saves (60-second settled
window at 3x speed, same camera zoom):

1. Early colony (~20 pawns)
2. Mid colony (~100 pawns)
3. Late colony (~250+ pawns)

Record for both **Vanilla** and **PE (P0+P1)** configurations:

- Mean & p95 tick time (`ms/tick`) and sustained TPS
- Mean & 1% low frame time (`ms/frame`)
- GC Gen0 / Gen1 / Gen2 collection counts and allocated bytes/sec
- Optional: Enable **Debug hit/miss diagnostics** in the Compatibility tab to
  inspect per-module hit ratios (turn off before final TPS numbers).

## 5. Missile Girl Coexistence Pass

1. Enable Missile Girl (`vr.missilegirl`) alongside PerformanceEnhancer.
2. Confirm no module logs duplicate-patch errors.
3. Verify overlapping toggles show `Yielded to Missile Girl` when active in
   Missile Girl, and switch to `Active` once disabled in Missile Girl and
   restarted.
