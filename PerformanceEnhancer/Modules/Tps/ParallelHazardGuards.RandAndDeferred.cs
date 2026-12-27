using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceEnhancer.Core.Parallel;
using PerformanceEnhancer.Core.Pools;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace PerformanceEnhancer.Modules.Tps;

/// <summary>
/// Thread-local <see cref="Rand"/> isolation, deferred main-thread APIs
/// (sound, UI, flecks, battle log, motes), and lazy Def asset guards for
/// <see cref="ParallelHazardGuards"/>.
/// </summary>
internal static partial class ParallelHazardGuards {
  private static AccessTools.FieldRef<AbilityDef, Texture2D>?
    _warmupMoteSymbolCachedRef;
  private static readonly ConcurrentDictionary<AbilityDef, byte>
    PendingAbilitySymbols = new();
  private static AccessTools.FieldRef<InteractionDef, string>?
    _interactionSymbolRef;
  private static AccessTools.FieldRef<InteractionDef, Texture2D>?
    _interactionSymbolTexRef;
  private static readonly ConcurrentDictionary<InteractionDef, byte>
    PendingInteractionSymbols = new();

  // ---- TLS Rand patching ----

  private static int PatchRandTls(Harmony harmony) {
    Type rand = typeof(Rand);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "set_Seed", new[] { typeof(int) }, patch,
      prefix: nameof(PrefixRandSetSeed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_Value", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetValue));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_Int", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetInt));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "get_StateCompressed", Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandGetStateCompressed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, "set_StateCompressed", new[] { typeof(ulong) }, patch,
      prefix: nameof(PrefixRandSetStateCompressed));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.EnsureStateStackEmpty), Type.EmptyTypes,
      patch, prefix: nameof(PrefixRandEnsureStateStackEmpty));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.PushState), Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandPushState));
    count += HarmonyPatchHelper.PatchRequired(
      harmony, rand, nameof(Rand.PopState), Type.EmptyTypes, patch,
      prefix: nameof(PrefixRandPopState));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, rand, nameof(Rand.TryRangeInclusiveWhere),
      new[] {
        typeof(int),
        typeof(int),
        typeof(Predicate<int>),
        typeof(int).MakeByRefType()
      },
      patch,
      prefix: nameof(PrefixRandTryRangeInclusiveWhere));

    return count;
  }

  private static bool PrefixRandSetSeed(int value) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (ParallelTickContext.WorkerStateStack.Count == 0) {
      ParallelPawnTickModule.CommitQueue.Enqueue(static () =>
        Log.ErrorOnce(
          "[PerformanceEnhancer] Rand.Seed set with empty state stack. " +
          "Call PushState() first.",
          825173556));
    }
    ParallelTickContext.WorkerSeed = value;
    ParallelTickContext.WorkerIterations = 0;
    return false;
  }

  private static bool PrefixRandGetValue(ref float __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int iter = ParallelTickContext.NextWorkerIteration(out int seed);
    int hash = MurmurHash.GetInt((uint)seed, (uint)iter);
    __result = (float)(((double)hash - -2147483648.0) / 4294967295.0);
    return false;
  }

  private static bool PrefixRandGetInt(ref int __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int iter = ParallelTickContext.NextWorkerIteration(out int seed);
    __result = MurmurHash.GetInt((uint)seed, (uint)iter);
    return false;
  }

  private static bool PrefixRandGetStateCompressed(ref ulong __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    __result = ParallelTickContext.WorkerStateCompressed;
    return false;
  }

  private static bool PrefixRandSetStateCompressed(ulong value) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelTickContext.SetWorkerStateCompressed(value);
    return false;
  }

  private static bool PrefixRandEnsureStateStackEmpty() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    Stack<ulong> stack = ParallelTickContext.WorkerStateStack;
    if (stack.Count > 0) {
      int leftover = stack.Count;
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        Log.Warning(
          $"[PerformanceEnhancer] Worker Rand state stack had {leftover} " +
          "entries; clearing."));
      stack.Clear();
    }
    return false;
  }

  private static bool PrefixRandPushState() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelTickContext.WorkerStateStack.Push(
      ParallelTickContext.WorkerStateCompressed);
    return false;
  }

  private static bool PrefixRandPopState() {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    Stack<ulong> stack = ParallelTickContext.WorkerStateStack;
    if (stack.Count > 0) {
      ParallelTickContext.SetWorkerStateCompressed(stack.Pop());
    }
    return false;
  }

  private static bool PrefixRandTryRangeInclusiveWhere(
    int from,
    int to,
    Predicate<int> predicate,
    ref int value,
    ref bool __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    int num = to - from + 1;
    if (num <= 0) {
      value = 0;
      __result = false;
      return false;
    }
    int attempts = Mathf.Max(Mathf.RoundToInt(Mathf.Sqrt(num)), 5);
    for (int i = 0; i < attempts; i++) {
      int candidate = NextWorkerRangeInclusive(from, to);
      if (predicate(candidate)) {
        value = candidate;
        __result = true;
        return false;
      }
    }
    List<int> tmp = ThreadStaticLists<int>.Rent();
    try {
      for (int n = from; n <= to; n++) {
        tmp.Add(n);
      }
      for (int i = tmp.Count - 1; i > 0; i--) {
        int swapIdx = NextWorkerRangeInclusive(0, i);
        (tmp[i], tmp[swapIdx]) = (tmp[swapIdx], tmp[i]);
      }
      for (int i = 0; i < tmp.Count; i++) {
        if (predicate(tmp[i])) {
          value = tmp[i];
          __result = true;
          return false;
        }
      }
    } finally {
      ThreadStaticLists<int>.Return(tmp);
    }
    value = 0;
    __result = false;
    return false;
  }

  private static int NextWorkerRangeInclusive(int min, int max) {
    if (max <= min) {
      return min;
    }
    int iter = ParallelTickContext.NextWorkerIteration(out int seed);
    int hash = MurmurHash.GetInt((uint)seed, (uint)iter);
    long range = (long)max - min + 1L;
    long offset = (long)(uint)hash % range;
    return (int)(min + offset);
  }

  // ---- Deferred main-thread UI/Sound APIs ----

  private static int PatchDeferredMainThreadApis(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    Type sound = typeof(SoundStarter);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.PlayOneShot),
      new[] { typeof(SoundDef), typeof(SoundInfo) }, patch,
      prefix: nameof(PrefixPlayOneShot));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.PlayOneShotOnCamera),
      new[] { typeof(SoundDef), typeof(Map) }, patch,
      prefix: nameof(PrefixPlayOneShotOnCamera));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, sound, nameof(SoundStarter.TrySpawnSustainer),
      new[] { typeof(SoundDef), typeof(SoundInfo) }, patch,
      prefix: nameof(PrefixTrySpawnSustainer));

    Type messages = typeof(Messages);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] {
        typeof(string),
        typeof(LookTargets),
        typeof(MessageTypeDef),
        typeof(Quest),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixMessageQuest));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] {
        typeof(string),
        typeof(LookTargets),
        typeof(MessageTypeDef),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixMessageTargets));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) },
      patch, prefix: nameof(PrefixMessageSimple));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, messages, nameof(Messages.Message),
      new[] { typeof(Message), typeof(bool) },
      patch, prefix: nameof(PrefixMessageObj));

    Type letters = typeof(LetterStack);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] {
        typeof(TaggedString),
        typeof(TaggedString),
        typeof(LetterDef),
        typeof(LookTargets),
        typeof(Faction),
        typeof(Quest),
        typeof(List<ThingDef>),
        typeof(string),
        typeof(int),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixReceiveLetterFull));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] {
        typeof(TaggedString),
        typeof(TaggedString),
        typeof(LetterDef),
        typeof(string),
        typeof(int),
        typeof(bool)
      },
      patch, prefix: nameof(PrefixReceiveLetterSimple));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, letters, nameof(LetterStack.ReceiveLetter),
      new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) },
      patch, prefix: nameof(PrefixReceiveLetterObj));

    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(WindowStack), nameof(WindowStack.Add),
      new[] { typeof(Window) }, patch,
      prefix: nameof(PrefixWindowStackAdd));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Selector), nameof(Selector.Select),
      new[] { typeof(object), typeof(bool), typeof(bool) }, patch,
      prefix: nameof(PrefixSelectorSelect));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Selector), nameof(Selector.Deselect),
      new[] { typeof(object) }, patch,
      prefix: nameof(PrefixSelectorDeselect));
    count += HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(LongEventHandler),
      nameof(LongEventHandler.ExecuteWhenFinished),
      new[] { typeof(Action) },
      patch,
      prefix: nameof(PrefixLongEventExecuteWhenFinished));

    return count;
  }

  private static bool PrefixPlayOneShot(SoundDef soundDef, SoundInfo info) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      soundDef.PlayOneShot(info));
    return false;
  }

  private static bool PrefixPlayOneShotOnCamera(
    SoundDef soundDef, Map onlyThisMap) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      soundDef.PlayOneShotOnCamera(onlyThisMap));
    return false;
  }

  private static bool PrefixTrySpawnSustainer(ref Sustainer? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    // Sustainer handles are maintained every tick by callers; skip creation
    // while on worker threads so callers never pile up orphan sustainers.
    __result = null;
    return false;
  }

  private static bool PrefixMessageQuest(
    string text,
    LookTargets lookTargets,
    MessageTypeDef def,
    Quest quest,
    bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, lookTargets, def, quest, historical));
    return false;
  }

  private static bool PrefixMessageTargets(
    string text,
    LookTargets lookTargets,
    MessageTypeDef def,
    bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, lookTargets, def, historical));
    return false;
  }

  private static bool PrefixMessageSimple(
    string text, MessageTypeDef def, bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(text, def, historical));
    return false;
  }

  private static bool PrefixMessageObj(Message msg, bool historical) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      Messages.Message(msg, historical));
    return false;
  }

  private static bool PrefixReceiveLetterFull(
    LetterStack __instance,
    TaggedString label,
    TaggedString text,
    LetterDef textLetterDef,
    LookTargets lookTargets,
    Faction relatedFaction,
    Quest quest,
    List<ThingDef> hyperlinkThingDefs,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(
        label, text, textLetterDef, lookTargets, relatedFaction, quest,
        hyperlinkThingDefs, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixReceiveLetterSimple(
    LetterStack __instance,
    TaggedString label,
    TaggedString text,
    LetterDef textLetterDef,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(
        label, text, textLetterDef, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixReceiveLetterObj(
    LetterStack __instance,
    Letter let,
    string debugInfo,
    int delayTicks,
    bool playSound) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.ReceiveLetter(let, debugInfo, delayTicks, playSound));
    return false;
  }

  private static bool PrefixWindowStackAdd(
    WindowStack __instance, Window window) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.Add(window));
    return false;
  }

  private static bool PrefixSelectorSelect(
    Selector __instance,
    object obj,
    bool playSound,
    bool forceDesignatorDeselect) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (obj != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (obj is Thing { Destroyed: true }) {
          return;
        }
        __instance.Select(obj, playSound, forceDesignatorDeselect);
      });
    }
    return false;
  }

  private static bool PrefixSelectorDeselect(
    Selector __instance, object obj) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    ParallelPawnTickModule.CommitQueue.Enqueue(() =>
      __instance.Deselect(obj));
    return false;
  }

  private static bool PrefixLongEventExecuteWhenFinished(Action action) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (action != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(action);
    }
    return false;
  }

  // ---- Def symbols, MoteMaker bubbles, Sustainer null safety ----

  private static int PatchAbilityWarmupSymbol(Harmony harmony) {
    if (AccessTools.Field(
          typeof(AbilityDef), "warmupMoteSocialSymbolCached") == null) {
      return 0;
    }
    _warmupMoteSymbolCachedRef =
      AccessTools.FieldRefAccess<AbilityDef, Texture2D>(
        "warmupMoteSocialSymbolCached");
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(AbilityDef),
      "get_WarmupMoteSocialSymbol",
      Type.EmptyTypes,
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixAbilityWarmupMoteSocialSymbol));
  }

  private static bool PrefixAbilityWarmupMoteSocialSymbol(
    AbilityDef __instance,
    ref Texture2D? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null ||
        __instance.warmupMoteSocialSymbol.NullOrEmpty()) {
      __result = null;
      return false;
    }
    Texture2D? cached = _warmupMoteSymbolCachedRef!(__instance);
    if (cached != null) {
      __result = cached;
      return false;
    }
    if (PendingAbilitySymbols.TryAdd(__instance, 0)) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        _ = __instance.WarmupMoteSocialSymbol;
      });
    }
    __result = null;
    return false;
  }

  private static int PatchInteractionAndMoteSafety(Harmony harmony) {
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    if (AccessTools.Field(typeof(InteractionDef), "symbol") != null &&
        AccessTools.Field(typeof(InteractionDef), "symbolTex") != null) {
      _interactionSymbolRef =
        AccessTools.FieldRefAccess<InteractionDef, string>("symbol");
      _interactionSymbolTexRef =
        AccessTools.FieldRefAccess<InteractionDef, Texture2D>("symbolTex");
      count += HarmonyPatchHelper.PatchOptional(
        harmony, typeof(InteractionDef), "get_Symbol", Type.EmptyTypes,
        patch, prefix: nameof(PrefixInteractionDefGetSymbol));
    }

    // MoteBubble.SetupMoteBubble calls MaterialPool.MatFrom (main-thread).
    Type mm = typeof(MoteMaker);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeInteractionBubble),
      new[] {
        typeof(Pawn),
        typeof(Pawn),
        typeof(ThingDef),
        typeof(Texture2D),
        typeof(Color?)
      },
      patch, prefix: nameof(PrefixMakeInteractionBubble));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeSpeechBubble),
      new[] { typeof(Pawn), typeof(Texture2D) },
      patch, prefix: nameof(PrefixMakeSpeechBubble));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeMoodThoughtBubble),
      new[] { typeof(Pawn), typeof(Thought) },
      patch, prefix: nameof(PrefixMakeMoodThoughtBubble));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, mm, nameof(MoteMaker.MakeThoughtBubble),
      new[] { typeof(Pawn), typeof(string), typeof(bool) },
      patch, prefix: nameof(PrefixMakeThoughtBubble));

    return count;
  }

  private static bool PrefixInteractionDefGetSymbol(
    InteractionDef __instance,
    ref Texture2D? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance == null ||
        _interactionSymbolRef == null ||
        _interactionSymbolTexRef == null) {
      __result = null;
      return false;
    }
    Texture2D? cached = _interactionSymbolTexRef(__instance);
    if (cached != null) {
      __result = cached;
      return false;
    }
    string path = _interactionSymbolRef(__instance);
    if (path.NullOrEmpty()) {
      __result = null;
      return false;
    }
    if (PendingInteractionSymbols.TryAdd(__instance, 0)) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        Texture2D? tex = ContentFinder<Texture2D>.Get(
          path, reportFailure: false);
        if (tex != null) {
          _interactionSymbolTexRef(__instance) = tex;
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeInteractionBubble(
    Pawn initiator,
    Pawn recipient,
    ThingDef interactionMote,
    Texture2D symbol,
    Color? iconColor,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (symbol != null && initiator != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (initiator.Spawned && !initiator.Destroyed) {
          MoteMaker.MakeInteractionBubble(
            initiator, recipient, interactionMote, symbol, iconColor);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeSpeechBubble(
    Pawn initiator,
    Texture2D symbol,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (symbol != null && initiator != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (initiator.Spawned && !initiator.Destroyed) {
          MoteMaker.MakeSpeechBubble(initiator, symbol);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeMoodThoughtBubble(
    Pawn pawn,
    Thought thought,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (pawn != null && thought != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (pawn.Spawned && !pawn.Destroyed) {
          MoteMaker.MakeMoodThoughtBubble(pawn, thought);
        }
      });
    }
    __result = null;
    return false;
  }

  private static bool PrefixMakeThoughtBubble(
    Pawn pawn,
    string iconPath,
    bool maintain,
    ref MoteBubble? __result) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (pawn != null && !iconPath.NullOrEmpty()) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() => {
        if (pawn.Spawned && !pawn.Destroyed) {
          MoteMaker.MakeThoughtBubble(pawn, iconPath, maintain);
        }
      });
    }
    __result = null;
    return false;
  }

  private static int PatchSustainerMaintainNullSafety(Harmony harmony) {
    // PrefixTrySpawnSustainer returns null on worker threads, but several
    // vanilla tick paths call sustainer.Maintain() unconditionally right
    // after spawning a sustainer.
    Type patch = typeof(ParallelHazardGuards);
    string transpiler = nameof(TranspileSustainerMaintainNullSafe);
    int count = 0;

    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(JobDriver_Meditate), "MeditationTick",
      Type.EmptyTypes, patch, transpiler: transpiler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(Hediff_Shambler), nameof(Hediff_Shambler.TickInterval),
      new[] { typeof(int) }, patch, transpiler: transpiler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(CompCauseHediff_AoE), "MaintainSustainer",
      Type.EmptyTypes, patch, transpiler: transpiler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(CompDeathrestBindable),
      nameof(CompDeathrestBindable.CompTick),
      Type.EmptyTypes, patch, transpiler: transpiler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(CompMoteEmitterProximityScan),
      nameof(CompMoteEmitterProximityScan.CompTick),
      Type.EmptyTypes, patch, transpiler: transpiler);
    count += HarmonyPatchHelper.PatchOptional(
      harmony, typeof(CompProjectileInterceptor),
      nameof(CompProjectileInterceptor.CompTick),
      Type.EmptyTypes, patch, transpiler: transpiler);

    return count;
  }

  private static IEnumerable<CodeInstruction>
    TranspileSustainerMaintainNullSafe(
      IEnumerable<CodeInstruction> instructions) {
    MethodInfo? origMaintain = AccessTools.Method(
      typeof(Sustainer), nameof(Sustainer.Maintain), Type.EmptyTypes);
    MethodInfo safeMaintain = HarmonyPatchHelper.RequireMethod(
      typeof(ParallelHazardGuards), nameof(MaintainIfNotNull));
    foreach (CodeInstruction instr in instructions) {
      if (origMaintain != null &&
          instr.opcode == OpCodes.Callvirt &&
          Equals(instr.operand, origMaintain)) {
        yield return new CodeInstruction(OpCodes.Call, safeMaintain) {
          labels = instr.labels,
          blocks = instr.blocks
        };
        continue;
      }
      yield return instr;
    }
  }

  private static void MaintainIfNotNull(Sustainer? sustainer) {
    sustainer?.Maintain();
  }

  // ---- FleckManager & BattleLog deferred mutations ----

  private static int PatchFleckManagerSafety(Harmony harmony) {
    return HarmonyPatchHelper.PatchOptional(
      harmony,
      typeof(FleckManager),
      nameof(FleckManager.CreateFleck),
      new[] { typeof(FleckCreationData) },
      typeof(ParallelHazardGuards),
      prefix: nameof(PrefixFleckManagerCreateFleck));
  }

  private static bool PrefixFleckManagerCreateFleck(
    FleckManager __instance,
    FleckCreationData fleckData) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.CreateFleck(fleckData));
    }
    return false;
  }

  private static int PatchBattleLogSafety(Harmony harmony) {
    Type bl = typeof(BattleLog);
    Type patch = typeof(ParallelHazardGuards);
    int count = 0;

    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.Add), new[] { typeof(LogEntry) },
      patch, prefix: nameof(PrefixBattleLogAdd));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.RemoveEntry), new[] { typeof(LogEntry) },
      patch, prefix: nameof(PrefixBattleLogRemoveEntry));
    count += HarmonyPatchHelper.PatchOptional(
      harmony, bl, nameof(BattleLog.Notify_PawnDiscarded),
      new[] { typeof(Pawn), typeof(bool) },
      patch, prefix: nameof(PrefixBattleLogNotifyPawnDiscarded));

    count += PatchGuardByName(
      harmony, bl, nameof(BattleLog.IsEntryActive),
      new[] { typeof(LogEntry) },
      nameof(EnterBattleLogLock), nameof(ExitBattleLogLock));
    count += PatchGuardByName(
      harmony, bl, nameof(BattleLog.AnyEntryConcerns),
      new[] { typeof(Pawn) },
      nameof(EnterBattleLogLock), nameof(ExitBattleLogLock));

    return count;
  }

  private static bool PrefixBattleLogAdd(
    BattleLog __instance, LogEntry entry) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && entry != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.Add(entry));
    }
    return false;
  }

  private static bool PrefixBattleLogRemoveEntry(
    BattleLog __instance, LogEntry log) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && log != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.RemoveEntry(log));
    }
    return false;
  }

  private static bool PrefixBattleLogNotifyPawnDiscarded(
    BattleLog __instance, Pawn p, bool silentlyRemoveReferences) {
    if (!ParallelTickContext.IsWorkerThread) {
      return true;
    }
    if (__instance != null && p != null) {
      ParallelPawnTickModule.CommitQueue.Enqueue(() =>
        __instance.Notify_PawnDiscarded(p, silentlyRemoveReferences));
    }
    return false;
  }
}
