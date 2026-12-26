using System;
using System.Reflection;
using HarmonyLib;
using PerformanceEnhancer.Core.Compat;
using Verse;

namespace PerformanceEnhancer.Compat;

/// <summary>
/// Detects Missile Girl (<c>vr.missilegirl</c>) and its active submodule
/// flags once during startup using read-only checks.
/// </summary>
public static class MissileGirlCompat {
  public const string PackageId = "vr.missilegirl";

  private static MissileGirlState _cached = MissileGirlState.NotInstalled;
  private static bool _initialized;

  /// <summary>
  /// Gets the cached Missile Girl detection state computed at startup.
  /// </summary>
  public static MissileGirlState Current => _cached;

  /// <summary>
  /// Performs one-time read-only detection of Missile Girl and its active
  /// submodules without mutating any foreign mod state.
  /// </summary>
  public static MissileGirlState DetectOnce() {
    if (_initialized) {
      return _cached;
    }
    _initialized = true;

    bool active = false;
    try {
      active = ModsConfig.IsActive(PackageId);
    } catch (Exception ex) {
      Log.Warning(
        $"[PerformanceEnhancer] Could not check {PackageId}: {ex.Message}");
    }

    if (!active) {
      _cached = MissileGirlState.NotInstalled;
      return _cached;
    }

    try {
      Type? settingsType = AccessTools.TypeByName("RocketMan.RocketPrefs");
      bool soyuz = ReadBool(settingsType, "TimeDilation");
      bool proton = ReadBool(settingsType, "AlertThrottling") ||
        ReadBool(settingsType, "Alerts");
      bool gagarin = AccessTools.TypeByName("Gagarin.GagarinEnvironment")
        != null || ReadBool(settingsType, "EnableGagarin");
      bool beauty = ReadBool(settingsType, "BeautyCache");
      bool stat = ReadBool(settingsType, "StatCache");
      bool temp = ReadBool(settingsType, "TempCache");
      bool repair = ReadBool(settingsType, "RepairablePatch");
      bool drill = ReadBool(settingsType, "DeepDrillPatch");

      _cached = new MissileGirlState(
        IsInstalled: true,
        BeautyPatchActive: beauty,
        SoyuzActive: soyuz,
        StatPatchActive: stat,
        TempPatchActive: temp,
        RepairPatchActive: repair,
        DeepDrillPatchActive: drill,
        ProtonActive: proton,
        GagarinActive: gagarin);
    } catch (Exception ex) {
      Log.Warning(
        "[PerformanceEnhancer] Missile Girl inspection failed; assuming " +
        $"conservative compatibility mode: {ex.Message}");
      _cached = new MissileGirlState(
        IsInstalled: true,
        ProtonActive: true,
        GagarinActive: true);
    }

    return _cached;
  }

  private static bool ReadBool(Type? type, string memberName) {
    if (type == null) {
      return false;
    }
    FieldInfo? field = AccessTools.Field(type, memberName);
    if (field != null && field.IsStatic && field.FieldType == typeof(bool)) {
      return (bool)(field.GetValue(null) ?? false);
    }
    PropertyInfo? prop = AccessTools.Property(type, memberName);
    if (prop != null &&
        prop.GetMethod != null &&
        prop.GetMethod.IsStatic &&
        prop.PropertyType == typeof(bool)) {
      return (bool)(prop.GetValue(null) ?? false);
    }
    return false;
  }
}
