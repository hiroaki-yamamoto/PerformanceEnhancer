using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using RimWorld;
using Verse;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-safety guards for <see cref="MemoryThoughtHandler"/>,
/// <see cref="SituationalThoughtHandler"/>, and <see cref="ThoughtHandler"/>.
///
/// Concurrency design (aligned with the 3-level lock DAG):
/// - <see cref="MemoryThoughtHandler.memories"/>: wait-free copy-on-write
///   (COW) list replacement inside <c>TryGainMemory</c> and
///   <c>RemoveMemory</c> (both already serialized under Level 1
///   <c>SimulationLock</c>). Publishing a new <see cref="List{T}"/> via
///   <see cref="Volatile.Write{T}"/> eliminates the .NET
///   <c>List&lt;T&gt;.Add</c> data race (<c>_size++</c> before
///   <c>_items[size] = item</c>) that causes
///   <see cref="NullReferenceException"/> in
///   <see cref="ThoughtHandler.MoodOffsetOfGroup"/> /
///   <c>GetAllMoodThoughts</c> without adding any locks to hot mood reads.
/// - Wait-free readers: <see cref="MemoryThoughtHandler.Memories"/> uses
///   <see cref="Volatile.Read{T}"/>; <see cref="MemoryThoughtHandler"/> and
///   <see cref="ThoughtHandler.GetMoodThoughtsFor"/> capture the list once
///   per call so concurrent COW swaps never mismatch <c>Count</c> and
///   indexer reads.
/// - Rare mutators (<c>RemoveMemories*</c>, <c>Notify_PawnDiscarded</c>) and
///   <see cref="SituationalThoughtHandler"/> (including
///   <c>AppendSocialThoughts</c>) are serialized under Level 1
///   <c>SimulationLock</c>.
/// - If a foreign transpiler prevents rewriting the COW mutation sites,
///   read paths fall back to Level 1 <c>SimulationLock</c>.
/// </summary>
internal static partial class ParallelHazardGuards {
  private static FieldInfo? _memMemoriesField;
  private static AccessTools.FieldRef<
    MemoryThoughtHandler, List<Thought_Memory>>? _memMemoriesRef;
  private static Action<MemoryThoughtHandler>? _memRemoveExpired;
  private static MethodInfo? _listMemoryAddMethod;
  private static MethodInfo? _listMemoryRemoveMethod;

  private static int _memAddPatched;
  private static int _memRemovePatched;
  private static bool _memoryCowFastPath;

  private static int PatchThoughtConcurrentSafety(Harmony harmony) {
    _memAddPatched = 0;
    _memRemovePatched = 0;
    _memoryCowFastPath = false;

    int count = 0;
    Type sit = typeof(SituationalThoughtHandler);
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      sit,
      "UpdateAllMoodThoughts",
      nameof(SituationalThoughtHandler.AppendMoodThoughts),
      nameof(SituationalThoughtHandler.AppendSocialThoughts));
    count += PatchWrappedSimulationLock(
      harmony, sit, "RemoveExpiredThoughtsFromCache", Type.EmptyTypes);
    count += PatchWrappedSimulationLock(
      harmony, sit, "CheckRecalculateSocialThoughts",
      new[] { typeof(Pawn) });
    count += PatchWrappedSimulationLock(
      harmony, sit,
      nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty),
      Type.EmptyTypes);

    Type mem = typeof(MemoryThoughtHandler);
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemoryFast),
      new[] { typeof(ThoughtDef), typeof(int), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(ThoughtDef), typeof(Pawn), typeof(Precept) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.TryGainMemory),
      new[] { typeof(Thought_Memory), typeof(Pawn) });
    count += PatchWrappedSimulationLock(
      harmony, mem, nameof(MemoryThoughtHandler.RemoveMemory),
      new[] { typeof(Thought_Memory) });
    count += PatchWrappedSimulationLock(
      harmony, mem, "RemoveExpiredMemories", Type.EmptyTypes);
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      mem,
      nameof(MemoryThoughtHandler.RemoveMemoriesOfDefWhereOtherPawnIs),
      nameof(MemoryThoughtHandler.RemoveMemoriesWhereOtherPawnIs),
      nameof(MemoryThoughtHandler.RemoveMemoriesOfDef),
      nameof(MemoryThoughtHandler.RemoveMemoriesOfDefIf),
      nameof(MemoryThoughtHandler.Notify_PawnDiscarded));

    FieldInfo? memoriesField = AccessTools.Field(mem, "memories");
    MethodInfo? removeExpired = AccessTools.Method(
      mem, "RemoveExpiredMemories", Type.EmptyTypes);
    _listMemoryAddMethod = AccessTools.Method(
      typeof(List<Thought_Memory>),
      nameof(List<Thought_Memory>.Add),
      new[] { typeof(Thought_Memory) });
    _listMemoryRemoveMethod = AccessTools.Method(
      typeof(List<Thought_Memory>),
      nameof(List<Thought_Memory>.Remove),
      new[] { typeof(Thought_Memory) });

    if (memoriesField != null &&
        _listMemoryAddMethod != null &&
        _listMemoryRemoveMethod != null) {
      _memMemoriesField = memoriesField;
      _memMemoriesRef = AccessTools.FieldRefAccess<
        MemoryThoughtHandler, List<Thought_Memory>>("memories");
      _memRemoveExpired = removeExpired
        ?.CreateDelegate<Action<MemoryThoughtHandler>>();

      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.TryGainMemory),
        new[] { typeof(Thought_Memory), typeof(Pawn) },
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileMemoryListMutations));
      count += HarmonyPatchHelper.PatchOptional(
        harmony,
        mem,
        nameof(MemoryThoughtHandler.RemoveMemory),
        new[] { typeof(Thought_Memory) },
        typeof(ParallelHazardGuards),
        transpiler: nameof(TranspileMemoryListMutations));

      _memoryCowFastPath =
        Volatile.Read(ref _memAddPatched) != 0 &&
        Volatile.Read(ref _memRemovePatched) != 0;
    }

    if (_memoryCowFastPath) {
      count += PatchMemoryCowReaders(harmony, mem);
    } else {
      count += PatchThoughtReadersFallbackLock(harmony, mem);
    }

    return count;
  }

  private static int PatchMemoryCowReaders(Harmony harmony, Type mem) {
    int count = 0;

    // Make Memories getter an acquire load on all threads (single mov on x64,
    // ldar on ARM64) so every external caller sees a complete immutable list.
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      mem,
      "get_Memories",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      transpiler: nameof(TranspileGetMemoriesVolatile));

    if (_memRemoveExpired != null) {
      count += PatchCowReadOrLock(
        harmony, mem, nameof(MemoryThoughtHandler.MemoryThoughtInterval),
        Type.EmptyTypes, nameof(PrefixMemoryThoughtInterval));
    } else {
      count += PatchWrappedSimulationLock(
        harmony, mem, nameof(MemoryThoughtHandler.MemoryThoughtInterval),
        Type.EmptyTypes);
    }

    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.OldestMemoryInGroup),
      new[] { typeof(Thought_Memory) }, nameof(PrefixOldestMemoryInGroup));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.OldestMemoryOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixOldestMemoryOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.NumMemoriesInGroup),
      new[] { typeof(Thought_Memory) }, nameof(PrefixNumMemoriesInGroup));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.NumMemoriesOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixNumMemoriesOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.GetFirstMemoryOfDef),
      new[] { typeof(ThoughtDef) }, nameof(PrefixGetFirstMemoryOfDef));
    count += PatchCowReadOrLock(
      harmony, mem, nameof(MemoryThoughtHandler.AnyMemoryConcerns),
      new[] { typeof(Pawn) }, nameof(PrefixAnyMemoryConcerns));

    count += PatchCowReadOrLock(
      harmony,
      typeof(ThoughtHandler),
      nameof(ThoughtHandler.GetMoodThoughtsFor),
      new[] { typeof(ThoughtDef), typeof(List<Thought>) },
      nameof(PrefixGetMoodThoughtsFor));

    return count;
  }

  private static int PatchCowReadOrLock(
    Harmony harmony,
    Type target,
    string name,
    Type[] args,
    string prefix) {
    MethodInfo? method = AccessTools.Method(target, name, args);
    if (method == null) {
      return 0;
    }
    if (HarmonyPatchHelper.HasForeignPatches(method)) {
      return PatchWrappedSimulationLock(harmony, target, name, args);
    }
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      target,
      name,
      args,
      typeof(ParallelHazardGuards),
      prefix: prefix,
      prefixPriority: Priority.First);
  }

  private static int PatchThoughtReadersFallbackLock(
    Harmony harmony,
    Type mem) {
    int count = 0;
    count += PatchMethodsWrappedSimulationLock(
      harmony,
      mem,
      nameof(MemoryThoughtHandler.MemoryThoughtInterval),
      nameof(MemoryThoughtHandler.OldestMemoryInGroup),
      nameof(MemoryThoughtHandler.OldestMemoryOfDef),
      nameof(MemoryThoughtHandler.NumMemoriesInGroup),
      nameof(MemoryThoughtHandler.NumMemoriesOfDef),
      nameof(MemoryThoughtHandler.GetFirstMemoryOfDef),
      nameof(MemoryThoughtHandler.AnyMemoryConcerns));

    count += PatchMethodsWrappedSimulationLock(
      harmony,
      typeof(ThoughtHandler),
      nameof(ThoughtHandler.GetAllMoodThoughts),
      nameof(ThoughtHandler.GetMoodThoughtsFor),
      nameof(ThoughtHandler.GetSocialThoughts));
    return count;
  }

  private static IEnumerable<CodeInstruction> TranspileMemoryListMutations(
    IEnumerable<CodeInstruction> instructions) {
    var list = new List<CodeInstruction>(instructions);
    FieldInfo field = _memMemoriesField!;
    MethodInfo listAdd = _listMemoryAddMethod!;
    MethodInfo listRemove = _listMemoryRemoveMethod!;
    MethodInfo cowAdd = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(CowAddMemory));
    MethodInfo cowRemove = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(CowRemoveMemory));

    for (int i = 0; i < list.Count; i++) {
      if (i + 3 < list.Count &&
          list[i].opcode == OpCodes.Ldarg_0 &&
          list[i + 1].opcode == OpCodes.Ldfld &&
          Equals(list[i + 1].operand, field) &&
          list[i + 1].labels.Count == 0 &&
          list[i + 1].blocks.Count == 0 &&
          IsSimpleSingleValueLoad(list[i + 2]) &&
          list[i + 2].labels.Count == 0 &&
          list[i + 2].blocks.Count == 0 &&
          list[i + 3].opcode == OpCodes.Callvirt &&
          list[i + 3].labels.Count == 0 &&
          list[i + 3].blocks.Count == 0) {
        if (Equals(list[i + 3].operand, listAdd)) {
          Volatile.Write(ref _memAddPatched, 1);
          yield return list[i];
          yield return list[i + 2];
          yield return new CodeInstruction(OpCodes.Call, cowAdd);
          i += 3;
          continue;
        }
        if (Equals(list[i + 3].operand, listRemove)) {
          Volatile.Write(ref _memRemovePatched, 1);
          yield return list[i];
          yield return list[i + 2];
          yield return new CodeInstruction(OpCodes.Call, cowRemove);
          i += 3;
          continue;
        }
      }
      yield return list[i];
    }
  }

  private static bool IsSimpleSingleValueLoad(CodeInstruction instr) {
    OpCode op = instr.opcode;
    return op == OpCodes.Ldarg_1 ||
      op == OpCodes.Ldarg_2 ||
      op == OpCodes.Ldarg_3 ||
      op == OpCodes.Ldarg_S ||
      op == OpCodes.Ldarg ||
      op == OpCodes.Ldloc_0 ||
      op == OpCodes.Ldloc_1 ||
      op == OpCodes.Ldloc_2 ||
      op == OpCodes.Ldloc_3 ||
      op == OpCodes.Ldloc_S ||
      op == OpCodes.Ldloc;
  }

  private static IEnumerable<CodeInstruction> TranspileGetMemoriesVolatile(
    IEnumerable<CodeInstruction> instructions) {
    FieldInfo field = _memMemoriesField!;
    MethodInfo getter = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(GetMemoriesReadSafe));
    foreach (CodeInstruction instr in instructions) {
      if (instr.opcode == OpCodes.Ldfld && Equals(instr.operand, field)) {
        yield return new CodeInstruction(OpCodes.Call, getter) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static List<Thought_Memory> GetMemoriesReadSafe(
    MemoryThoughtHandler handler) =>
    Volatile.Read(ref _memMemoriesRef!(handler));

  private static void CowAddMemory(
    MemoryThoughtHandler handler,
    Thought_Memory thought) {
    if (!ParallelTickContext.IsWorkerThread) {
      _memMemoriesRef!(handler).Add(thought);
      return;
    }
    List<Thought_Memory> current =
      Volatile.Read(ref _memMemoriesRef!(handler));
    var next = new List<Thought_Memory>(current.Count + 1);
    next.AddRange(current);
    next.Add(thought);
    Volatile.Write(ref _memMemoriesRef(handler), next);
  }

  private static bool CowRemoveMemory(
    MemoryThoughtHandler handler,
    Thought_Memory thought) {
    if (!ParallelTickContext.IsWorkerThread) {
      return _memMemoriesRef!(handler).Remove(thought);
    }
    List<Thought_Memory> current =
      Volatile.Read(ref _memMemoriesRef!(handler));
    int idx = current.IndexOf(thought);
    if (idx < 0) {
      return false;
    }
    var next = new List<Thought_Memory>(
      current.Count > 1 ? current.Count - 1 : 0);
    for (int i = 0; i < current.Count; i++) {
      if (i != idx) {
        next.Add(current[i]);
      }
    }
    Volatile.Write(ref _memMemoriesRef(handler), next);
    return true;
  }

  // ---- Wait-free single-snapshot read prefixes ----

  private static bool PrefixMemoryThoughtInterval(
    MemoryThoughtHandler __instance) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      list[i].ThoughtInterval();
    }
    _memRemoveExpired!(__instance);
    return false;
  }

  private static bool PrefixOldestMemoryInGroup(
    MemoryThoughtHandler __instance,
    Thought_Memory group,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    Thought_Memory? result = null;
    int maxAge = -9999;
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.GroupsWith(group) && mem.age > maxAge) {
        result = mem;
        maxAge = mem.age;
      }
    }
    __result = result;
    return false;
  }

  private static bool PrefixOldestMemoryOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    Thought_Memory? result = null;
    int maxAge = -9999;
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def && mem.age > maxAge) {
        result = mem;
        maxAge = mem.age;
      }
    }
    __result = result;
    return false;
  }

  private static bool PrefixNumMemoriesInGroup(
    MemoryThoughtHandler __instance,
    Thought_Memory group,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    int total = 0;
    for (int i = 0; i < list.Count; i++) {
      if (list[i].GroupsWith(group)) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixNumMemoriesOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref int __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    int total = 0;
    for (int i = 0; i < list.Count; i++) {
      if (list[i].def == def) {
        total++;
      }
    }
    __result = total;
    return false;
  }

  private static bool PrefixGetFirstMemoryOfDef(
    MemoryThoughtHandler __instance,
    ThoughtDef def,
    ref Thought_Memory? __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def) {
        __result = mem;
        return false;
      }
    }
    __result = null;
    return false;
  }

  private static bool PrefixAnyMemoryConcerns(
    MemoryThoughtHandler __instance,
    Pawn otherPawn,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance));
    for (int i = 0; i < list.Count; i++) {
      if (list[i].otherPawn == otherPawn) {
        __result = true;
        return false;
      }
    }
    __result = false;
    return false;
  }

  private static bool PrefixGetMoodThoughtsFor(
    ThoughtHandler __instance,
    ThoughtDef def,
    List<Thought> thoughts) {
    if (!ParallelTickContext.IsWorkerThread || __instance == null) {
      return true;
    }
    thoughts.Clear();
    List<Thought_Memory> list =
      Volatile.Read(ref _memMemoriesRef!(__instance.memories));
    for (int i = 0; i < list.Count; i++) {
      Thought_Memory mem = list[i];
      if (mem.def == def && mem.MoodOffset() != 0f) {
        thoughts.Add(mem);
      }
    }
    __instance.situational.AppendMoodThoughts(def, thoughts);
    return false;
  }
}
