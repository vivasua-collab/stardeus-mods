using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Game.CodeGen;
using Game.Components;
using Game.Constants;
using Game.Data;
using Game.Systems.Crafting;
using Game.Systems.Creatures;
using Game.Systems.Inventory;
using Game.Systems.AI;
using Game.Systems.BodyParts;
using Game.Systems.Creatures.Surgeries;
using Game.Systems.UIUX;
using Game.UI;
using Game.Utils;
using KL.Utils;
using UnityEngine;

namespace Game.FriendlyRobotCoreExtractionMod {
    internal static class CoreExtractionIds {
        internal const byte SafeCoreExtraction = 9;
        internal const string ModId = "FriendlyRobotCoreExtractionMod";
        internal const string ResearchId = "Research/Robotics/SafeCoreExtraction";
        // A welded Core may only leave through this mod, only on an Orbotron, and
        // only after both this research and the Orbotron Slot Repair research are
        // unlocked (the Orbotron mod owns welded-part recovery as a whole).
        internal const string OrbotronSpeciesId = "Orbotron";
        internal const string SlotRepairResearchId = "Research/Robotics/BodySlotRepair";
        internal const string OrbotronProductDefId = "Beings/Orbotron01";
        // Welded Core recovery costs half of a fresh Orbotron (per material, rounded
        // up) and takes four times as long as a regular part replacement. A plain,
        // unwelded Core keeps the original behavior: no cost and no duration change.
        internal const float WeldedCoreCostFraction = 0.5f;
        internal const float WeldedCoreSpeedMultiplier = 0.25f;

        internal static bool IsOrbotron(BeingData being) {
            return being?.Species != null
                && string.Equals(being.Species.Id, OrbotronSpeciesId, StringComparison.Ordinal);
        }

        // A friendly robotic Core that a failed surgery welded into place. CanRemovePart
        // would reject it (the Welded flag), so the plain-core validation does not cover
        // it; the Slot Repair mod's welded op excludes Cores, so there is never a second
        // competing operation for the same slot.
        internal static bool IsWeldedOrbotronCore(BodyPartSlot slot, BeingData being) {
            return slot != null && being != null
                && slot.HoldsMind && slot.Type.Id == "Core"
                && !slot.IsPartRemoved && !slot.IsDestroyed
                && slot.InstalledDef != null && slot.State != null
                && slot.State.IsWelded && slot.Type.IsRemovable
                && being.IsFriendly && being.Species != null
                && !being.Species.IsBiological
                && string.Equals(being.Species.Id, OrbotronSpeciesId,
                    StringComparison.Ordinal);
        }
    }

    // Set only while the welded Core recovery is inside its PerformActionOnBodyPartSlot
    // call. The vanilla Remove path hardcodes canFail:true, so a rolled complication
    // could otherwise weld, cripple or destroy a Core - the failure-roll patches check
    // this flag and keep that from ever reaching the mind holder.
    internal static class WeldedCoreRecovery {
        internal static bool ExtractionInProgress;
    }

    // Atomic material debit for welded Core recovery, following the vanilla
    // all-or-nothing sale pattern (InventorySys.TrySell, STA-1693): count every
    // material first (Available already respects reservations), then take; roll
    // back in reverse if any take comes short, so storage is never left half spent.
    // A local copy of the OrbotronSlotRepairMod helper - the two mods are compiled
    // and shipped independently.
    internal sealed class WeldedRecoveryCost {
        private readonly struct TakeEntry {
            internal readonly IMatStorage Storage;
            internal readonly MatType Type;
            internal readonly int Amount;

            internal TakeEntry(IMatStorage storage, MatType type, int amount) {
                Storage = storage;
                Type = type;
                Amount = amount;
            }
        }

        private readonly List<TakeEntry> taken = new();

        internal bool ConsumedAnything => taken.Count > 0;

        internal bool TryConsume(GameState s, string productDefId, float fraction,
                out string failReason) {
            failReason = null;
            if (s == null || s.Sys?.Inventory == null) {
                failReason = "No material storage system is available.";
                return false;
            }

            Craftable recipe = null;
            foreach (var c in Craftable.All) {
                if (c != null && c.Ingredients != null && c.Ingredients.Length > 0
                        && string.Equals(c.ProductDefId, productDefId,
                            StringComparison.Ordinal)) {
                    recipe = c;
                    break;
                }
            }
            if (recipe == null) {
                failReason = "No crafting recipe found to derive the recovery cost from.";
                return false;
            }

            var costs = new List<(MatType type, int amount)>();
            foreach (var ingredient in recipe.Ingredients) {
                if (ingredient.Type == null) {
                    failReason = "The crafting recipe has an unknown material type.";
                    return false;
                }
                var amount = Mathf.CeilToInt(ingredient.StackSize * fraction);
                if (amount < 1) { continue; }
                costs.Add((ingredient.Type, amount));
            }
            if (costs.Count < 1) {
                failReason = "The crafting recipe has no usable materials.";
                return false;
            }

            var storages = s.Sys.Inventory.Storages;
            if (storages == null || storages.Count < 1) {
                failReason = "No material storages are available.";
                return false;
            }

            foreach (var (type, amount) in costs) {
                var available = 0;
                foreach (var storage in storages) {
                    if (storage == null || !storage.Entity.IsActive) { continue; }
                    available += storage.Available(type);
                }
                if (available < amount) {
                    failReason = $"Not enough materials for the welded Core recovery: "
                        + $"{type.NameT} x{amount}";
                    return false;
                }
            }

            foreach (var (type, amount) in costs) {
                var need = amount;
                foreach (var storage in storages) {
                    if (need < 1) { break; }
                    if (storage == null || !storage.Entity.IsActive) { continue; }
                    var avail = storage.Available(type);
                    if (avail < 1) { continue; }
                    var took = storage.Take(type, null, Mathf.Min(need, avail), null);
                    if (took > 0) {
                        taken.Add(new TakeEntry(storage, type, took));
                        need -= took;
                    }
                }
                if (need > 0) {
                    Rollback();
                    failReason = $"Not enough materials for the welded Core recovery: "
                        + $"{type.NameT} x{amount}";
                    return false;
                }
            }

            foreach (var (type, amount) in costs) {
                s.Sig.MatConsumed.Send(type, amount);
            }
            return true;
        }

        // Return everything taken, in reverse order. A remainder means a storage
        // filled up mid-rollback - logged, nothing else can be done about it.
        internal void Rollback() {
            for (var i = taken.Count - 1; i >= 0; i--) {
                var entry = taken[i];
                if (entry.Storage == null || !entry.Storage.Entity.IsActive) {
                    D.Warn("[FriendlyRobotCoreExtractionMod] Rollback skipped an inactive storage for {0}.",
                        entry.Type?.NameT ?? "?");
                    continue;
                }
                var remainder = entry.Storage.Store(entry.Type, null, entry.Amount, null);
                if (remainder > 0) {
                    D.Warn("[FriendlyRobotCoreExtractionMod] Rollback of {0} x{1} left {2} unstored.",
                        entry.Type?.NameT ?? "?", entry.Amount, remainder);
                }
            }
            taken.Clear();
        }
    }

    public static class FriendlyCoreExtractionModInit {
        [RuntimeInitializeOnLoadMethod]
        private static void Init() {
            if (Harmony.HasAnyPatches(CoreExtractionIds.ModId)) { return; }
            new Harmony(CoreExtractionIds.ModId).PatchAll(typeof(FriendlyCoreExtractionModInit).Assembly);
            D.Warn("[FriendlyRobotCoreExtractionMod] Harmony patches registered.");
        }
    }

    // Build the patient-side transport goal directly, following the vanilla install path.
    // TryOrderRemove is not suitable for these custom procedures: it rejects empty slots
    // (IsPartRemoved) and also refuses a living, non-player patient unless incapacitated.
    internal static class CustomSurgeryGoalFactory {
        internal static bool TryOrder(BodyComp body, SurgicalOperation op, string iconId) {
            var patient = body?.Being;
            if (patient == null || !patient.IsActive || patient.Data == null) {
                op.FailReason = T.NotAvailable;
                return false;
            }
            if (op.TargetBeing != patient.Data || op.TargetSlot == null
                    || op.TargetSlot.Body.Owner != patient.Data) {
                op.FailReason = "Surgical operation target does not match its patient.";
                op.State.Set(SurgicalOpState.Failed);
                return false;
            }
            if (body.HasExistingGoal(false, out var existingReason)) {
                op.FailReason = existingReason;
                return false;
            }
            if (!op.TargetSlot.Body.HasSurgeryFacilities(out var deviceDefIdH)) {
                op.FailReason = $"{T.RequiredDeviceIsNotAvailable}: {Texts.LinkToCodex(deviceDefIdH)}";
                return false;
            }

            var goal = AIGoal.Create(JobTypeIdH.Task, T.PartPerformReplacement, body, G.Ticks)
                .WithIcon(iconId)
                .WithVar(AIGoalVars.BodySlotId_String, op.TargetSlot.Id)
                .WithVar(AIGoalVars.SurgeryType_Int, (int)op.OpType)
                .WithVar(AIGoalVars.SurgeryId, op.Id)
                .WithWorldToDesired(AIVarsH.IsPatientDelivered, false, true)
                .WithOverwritePriority(1)
                .WithPriority(A.BodyPartProcedurePriority)
                .WithRequiredAbilities(AbilityIdH.Move)
                .ByPlayer(true)
                .WriteInitialState();

            // Keep the same hub-availability gate used by vanilla BodyComp surgery goals.
            var checkMethod = AccessTools.Method(typeof(BodyComp), "CanPerformSurgeryNow");
            if (checkMethod == null) {
                op.FailReason = "Could not resolve the vanilla Assembly Hub availability check.";
                return false;
            }
            try {
                goal.CheckDoable = (AIGoal.AIGoalCheck)Delegate.CreateDelegate(
                    typeof(AIGoal.AIGoalCheck), body, checkMethod);
            } catch (Exception ex) {
                D.LogEx(ex, "Failed binding the vanilla surgery availability check.");
                op.FailReason = T.Error;
                return false;
            }

            AIAgentComp forcedAgent = null;
            if (!patient.Motion.IsImmobilized && goal.CanBeDoneBy(patient.AIAgent)) {
                forcedAgent = patient.AIAgent;
            }
            if (body.Entity.TrySetGoal(goal, forcedAgent)) {
                op.AssociatedGoal = goal;
                op.FailReason = null;
                D.Warn("[CustomSurgery] Created patient transport goal for {0}: {1}",
                    patient, op);
                return true;
            }

            op.FailReason = T.AdRejUndefined;
            D.Warn("[CustomSurgery] Could not assign patient transport goal for {0}: {1}",
                patient, op);
            return false;
        }
    }

    // Safe extraction is a custom single-slot action for friendly robots. Do not
    // route it through TryOrderRemove: vanilla harvest rules reject living non-player beings.
    [HarmonyPatch(typeof(BodyComp), nameof(BodyComp.TryOrderOp))]
    internal static class SafeCoreOrderPatch {
        private static bool Prefix(BodyComp __instance, SurgicalOperation op,
                ref bool __result) {
            if ((byte)op.OpType != CoreExtractionIds.SafeCoreExtraction) { return true; }

            var slot = op.TargetSlot;
            var target = op.TargetBeing;

            // A welded Orbotron Core skips CanRemovePart (the Welded flag blocks it),
            // but needs both researches; a plain removable friendly Core keeps the
            // original validation unchanged.
            var weldedCore = CoreExtractionIds.IsWeldedOrbotronCore(slot, target);
            var plainCore = slot != null && slot.HoldsMind && slot.Type.Id == "Core"
                && !slot.IsPartRemoved && !slot.IsDestroyed && slot.InstalledDef != null
                && slot.CanRemovePart(false)
                && target != null && target.IsFriendly
                && target.Species != null && !target.Species.IsBiological;

            if (!weldedCore && !plainCore) {
                op.FailReason = "Target is not a valid removable friendly robotic Core.";
                op.State.Set(SurgicalOpState.Failed);
                __result = false;
                return false;
            }
            if (weldedCore && (!IsResearchUnlocked(CoreExtractionIds.ResearchId)
                    || !IsResearchUnlocked(CoreExtractionIds.SlotRepairResearchId))) {
                op.FailReason =
                    "Welded Core recovery requires both Safe Core Extraction and Orbotron Slot Repair research.";
                op.State.Set(SurgicalOpState.Failed);
                __result = false;
                return false;
            }

            __result = CustomSurgeryGoalFactory.TryOrder(
                __instance, op, IconId.CBodyRemoveOne);
            return false;
        }

        private static bool IsResearchUnlocked(string researchId) {
            var progress = A.S.Research.Get(Hashes.S(researchId));
            return progress != null && progress.IsUnlocked;
        }
    }

    // Make the custom operation behave as a single-slot operation in the vanilla
    // AI action chain, so the selected Core slot is carried into the Assembly Hub.
    [HarmonyPatch(typeof(BodyModSpotComp), "ResolveOpType")]
    internal static class SafeCoreResolveOpTypePatch {
        private static bool Prefix(SurgicalOpType ot, ref bool needsPart,
                ref bool needsBodySlot) {
            if ((byte)ot != CoreExtractionIds.SafeCoreExtraction) { return true; }
            needsPart = false;
            needsBodySlot = true;
            return false;
        }
    }

    // Start the queue head immediately after the player orders it. The stock global
    // queue ticks only every ten minutes and waits while the patient has another goal.
    internal static class SafeCoreQueueKick {
        internal static void TryStartNext(Being being) {
            if (being == null || !being.IsActive) { return; }

            var currentGoal = being.Goal;
            if (currentGoal != null) {
                var operations = A.S.Query.GetAllSurgeries.Ask();
                bool isCurrentSurgery = operations.Any(x => x.TargetBeing == being.Data
                    && (x.State.Value == SurgicalOpState.Preparing
                        || x.State.Value == SurgicalOpState.Ongoing)
                    && x.AssociatedGoal == currentGoal
                    && AIGoal.IsActive(x.AssociatedGoal));
                if (!isCurrentSurgery) {
                    // AIGoal.Interrupt dereferences Agent for non-interruptable goals.
                    // Do not call it when there is no agent or when the agent is not disabled.
                    if (currentGoal.IsNonInterruptable
                            && (currentGoal.Agent == null || !currentGoal.Agent.IsDisabled)) {
                        return;
                    }
                    if (!AIGoal.Interrupt(currentGoal, G.Ticks, T.NounSurgery)) {
                        return;
                    }
                    // Interrupt clears the assigned worker, but does not unset Entity.Goal.
                    // ClearGoal performs the target-side cleanup required by BodyComp.
                    being.ClearGoal(T.NounSurgery);
                }
            }

            if (being.Goal != null || !being.TryGetComponent<BodyComp>(out var body)) {
                return;
            }
            var nextOp = A.S.Query.TryNextSurgicalProcedure.Ask(being.Data);
            if (nextOp != null && body.TryOrderOp(nextOp)) {
                nextOp.State.Set(SurgicalOpState.Preparing);
            }
        }
    }

    // The actual per-slot operation menu is SurgeryChoiceView. The old patch targeted
    // the body diagram construction and created unrelated buttons outside the popup.
    [HarmonyPatch(typeof(SurgeryChoiceView), "LoadPopupContent")]
    internal static class SafeCoreChoicePatch {
        private static void Postfix(SurgeryChoiceView __instance, Lifetime lifetime,
                WGroup wFooter) {
            var slot = AccessTools.Field(typeof(SurgeryChoiceView), "slot")
                ?.GetValue(__instance) as BodyPartSlot;
            if (slot == null || !slot.HoldsMind || slot.Type.Id != "Core") { return; }

            var being = slot.Body.Owner;
            if (being == null || !being.IsFriendly || being.Species == null
                    || being.Species.IsBiological) { return; }

            var weldedCore = CoreExtractionIds.IsWeldedOrbotronCore(slot, being);
            var plainCore = !slot.IsDestroyed && !slot.IsPartRemoved
                && slot.InstalledDef != null;
            if (!weldedCore && !plainCore) { return; }

            if (weldedCore) {
                // Welded Orbotron Core: welded-part recovery belongs to the Orbotron
                // Slot Repair research too, so both nodes must be unlocked.
                if (!IsResearchUnlocked(CoreExtractionIds.ResearchId)
                        || !IsResearchUnlocked(CoreExtractionIds.SlotRepairResearchId)) {
                    return;
                }
            } else if (!IsResearchUnlocked(CoreExtractionIds.ResearchId)) {
                return;
            }

            var index = wFooter.Container.childCount;
            var button = UISpawn.Widget<WButtonText>(lifetime,
                UIPrefabId.WFooterItem_DeleteButton, wFooter.Container, index);
            button.Load("Safe Core Extraction", () => {
                var op = new SurgicalOperation {
                    TargetBeing = being,
                    TargetSlot = slot,
                    OpType = (SurgicalOpType)CoreExtractionIds.SafeCoreExtraction,
                    Icon = IconId.CBodyRemoveOne,
                    Desc = "Safe Core Extraction"
                };
                if (!A.S.Query.RegisterSurgicalOperation.Ask(op, true)) {
                    A.S.Sig.ShowErrorMessage.Send(op.FailReason ?? "Could not queue safe Core extraction.");
                } else {
                    SafeCoreQueueKick.TryStartNext(being.Being);
                    A.S.UIQuery.ShowContextPopup.Ask(__instance, false);
                }
            });
            wFooter.SetActiveFast(true);
        }

        private static bool IsResearchUnlocked(string researchId) {
            var progress = A.S.Research.Get(Hashes.S(researchId));
            return progress != null && progress.IsUnlocked;
        }
    }

    [HarmonyPatch(typeof(SurgicalOperation), nameof(SurgicalOperation.NameFor))]
    internal static class SafeCoreOperationNamePatch {
        private static void Postfix(SurgicalOpType type, ref string __result) {
            if ((byte)type == CoreExtractionIds.SafeCoreExtraction) {
                __result = "Safe Core Extraction";
            }
        }
    }

    [HarmonyPatch]
    internal static class SafeCoreFinalizePatch {
        private static MethodInfo TargetMethod() {
            return AccessTools.Method(typeof(BodyModSpotComp), "FinalizeProcedure");
        }

        private static bool Prefix(object __instance, SurgicalOpType subOpType,
                ref string failReason, ref object __result) {
            if ((byte)subOpType != CoreExtractionIds.SafeCoreExtraction) { return true; }

            var patient = AccessTools.Property(typeof(BodyModSpotComp), "Patient")
                .GetValue(__instance, null) as Being;
            var slotId = AccessTools.Field(typeof(BodyModSpotComp), "bodyPartSlot")
                .GetValue(__instance) as string;
            if (patient == null || string.IsNullOrEmpty(slotId)) {
                failReason = "Safe Core extraction has no patient or target slot.";
                SetOutcome(ref __result, 2);
                return false;
            }

            var slot = patient.Data.Body.Slots.FirstOrDefault(x => x.Id == slotId);
            if (slot == null) {
                failReason = "Safe Core extraction has no matching body slot.";
                SetOutcome(ref __result, 2);
                return false;
            }

            if (CoreExtractionIds.IsWeldedOrbotronCore(slot, patient.Data)) {
                return WeldedCoreProcedure(__instance, slot, patient,
                    ref failReason, ref __result);
            }

            if (!slot.HoldsMind || slot.Type.Id != "Core"
                    || slot.IsPartRemoved || slot.InstalledDef == null
                    || !patient.Data.IsFriendly || patient.Data.Species.IsBiological) {
                failReason = "Target is not a valid friendly robotic Core.";
                SetOutcome(ref __result, 2);
                return false;
            }

            var method = AccessTools.Method(typeof(BodyModSpotComp),
                "PerformActionOnBodyPartSlot");
            var args = new object[] { slot, SurgicalOpType.Remove, null, null };
            var success = method != null && (bool)method.Invoke(__instance, args);
            failReason = args[3] as string;
            SetOutcome(ref __result, success ? 1 : 2);
            return false;
        }

        // Welded Orbotron Core recovery. The safe procedure temporarily lifts only
        // the Welded flag (mind and Core protections stay), spends half of a fresh
        // Orbotron, then runs the vanilla Remove path through the existing
        // PerformActionOnBodyPartSlot - death notice, out-port eject and orphan
        // detach included. The extracted Core is never destroyed: it leaves through
        // the standard exit with its quality, state and mind intact. The emptied
        // slot is restored for reuse the same way Repair Damaged Slot does.
        private static bool WeldedCoreProcedure(object __instance, BodyPartSlot slot,
                Being patient, ref string failReason, ref object __result) {
            var s = AccessTools.Field(__instance.GetType(), "S")
                ?.GetValue(__instance) as GameState;

            // Materials are verified and consumed before any slot change, so a
            // shortfall leaves the Core welded, installed and completely untouched.
            var cost = new WeldedRecoveryCost();
            if (!cost.TryConsume(s, CoreExtractionIds.OrbotronProductDefId,
                    CoreExtractionIds.WeldedCoreCostFraction, out var costFail)) {
                failReason = costFail ?? "Welded Core recovery failed.";
                SetOutcome(ref __result, 2);
                return false;
            }

            var weldedFlags = slot.State.Flags;
            var extracted = false;
            try {
                WeldedCoreRecovery.ExtractionInProgress = true;
                slot.State.Flags = weldedFlags & ~BodyPartStateFlags.Welded;
                var method = AccessTools.Method(typeof(BodyModSpotComp),
                    "PerformActionOnBodyPartSlot");
                var args = new object[] { slot, SurgicalOpType.Remove, null, null };
                var success = method != null && (bool)method.Invoke(__instance, args);
                failReason = args[3] as string;
                if (!success) {
                    // Still installed: refund and put the welded status back
                    // exactly as it was.
                    cost.Rollback();
                    if (slot.InstalledDef != null && slot.State != null) {
                        slot.State.Flags = weldedFlags;
                    }
                    SetOutcome(ref __result, 2);
                    return false;
                }
                extracted = true;

                // The slot is confirmed empty (TryRemovePart cleared InstalledDef
                // and State, and set IsPartRemoved) - clear a destroyed-slot flag
                // the same way Repair Damaged Slot does, so the socket is reusable.
                if (slot.IsDestroyed && slot.IsPartRemoved && slot.InstalledDef == null) {
                    slot.IsDestroyed = false;
                    AccessTools.Method(slot.Body.GetType(), "CheckCondition")
                        ?.Invoke(slot.Body, new object[] { false });
                }

                SetOutcome(ref __result, 1);
                return false;
            } catch (Exception ex) {
                D.LogEx(ex, "Welded Core recovery failed for slot {0}", slot.Id);
                if (!extracted) {
                    // The Core was not extracted: refund and restore the welded
                    // status if it is still installed. Flags never go back into an
                    // empty slot, and an extracted Core is never destroyed here.
                    cost.Rollback();
                    if (slot.InstalledDef != null && slot.State != null) {
                        slot.State.Flags = weldedFlags;
                    }
                }
                failReason = "Welded Core recovery failed.";
                SetOutcome(ref __result, 2);
                return false;
            } finally {
                WeldedCoreRecovery.ExtractionInProgress = false;
            }
        }

        private static void SetOutcome(ref object result, int value) {
            var method = TargetMethod();
            result = Enum.ToObject(method.ReturnType, value);
        }
    }

    // Disable the extraction failure roll for this operation at its source.
    // The final TryRemovePart overload parameters are (.., bool canFail, ..,
    // SurgicalOpType opType, string performerLink). Use a typed ref so Harmony writes
    // the changed value directly back into the original argument list.
    [HarmonyPatch]
    internal static class SafeCoreNoFailureRollPatch {
        private static MethodInfo TargetMethod() {
            return AccessTools.GetDeclaredMethods(typeof(BodyPartSlot))
                .First(m => m.Name == "TryRemovePart" && m.GetParameters().Length == 8
                    && m.GetParameters()[3].ParameterType == typeof(bool)
                    && m.GetParameters()[6].ParameterType == typeof(SurgicalOpType)
                    && m.GetParameters()[7].ParameterType == typeof(string));
        }

        private static void Prefix(BodyPartSlot __instance, ref bool canFail,
                SurgicalOpType opType) {
            if ((byte)opType == CoreExtractionIds.SafeCoreExtraction) {
                if (!__instance.HoldsMind || __instance.Type.Id != "Core") { return; }
                if (__instance.Body.Owner.Species.IsBiological || !__instance.Body.Owner.IsFriendly) { return; }
                D.Warn("[FriendlyRobotCoreExtractionMod] Safe Core extraction: failure roll disabled for slot {0}",
                    __instance.Id);
                canFail = false;
                return;
            }
            // The welded recovery runs through the vanilla Remove path, which
            // hardcodes canFail:true - a rolled complication must never reach the
            // mind holder, so the roll is disabled while the flag is set.
            if (opType == SurgicalOpType.Remove && WeldedCoreRecovery.ExtractionInProgress
                    && __instance.HoldsMind && __instance.Type.Id == "Core") {
                D.Warn("[FriendlyRobotCoreExtractionMod] Welded Core recovery: failure roll disabled for slot {0}",
                    __instance.Id);
                canFail = false;
            }
        }
    }

    // Safety net: even if another call path reaches the failure resolver with canFail=true,
    // a Safe Core Extraction must never apply a wound, cripple, DestroyPart or DestroySlot outcome.
    [HarmonyPatch]
    internal static class SafeCoreFailureOutcomePatch {
        private static MethodInfo TargetMethod() {
            return AccessTools.GetDeclaredMethods(typeof(SurgeryUtils))
                .First(m => m.Name == "ApplySurgicalOpFailure"
                    && m.GetParameters().Length == 8
                    && m.GetParameters()[5].ParameterType == typeof(bool)
                    && m.GetParameters()[6].ParameterType == typeof(SurgicalOpType)
                    && m.GetParameters()[7].ParameterType == typeof(string));
        }

        private static bool Prefix(SurgicalOpType opType, bool isExtract,
                ref SurgicalOpFailureType __result) {
            var covered = (byte)opType == CoreExtractionIds.SafeCoreExtraction
                || (opType == SurgicalOpType.Remove && WeldedCoreRecovery.ExtractionInProgress);
            if (!covered || !isExtract) {
                return true;
            }
            __result = SurgicalOpFailureType.None;
            D.Warn("[FriendlyRobotCoreExtractionMod] Suppressed Core extraction failure outcome.");
            return false;
        }
    }

    // Welded Core recovery takes four times as long as a regular part replacement
    // (a plain unwelded Core keeps the original speed). The stock operationSpeed is
    // computed once in OnConfig from the duration tunable; the multiplier is applied
    // only around each progress tick (the sole place the vanilla code advances
    // opProgress), so the device field keeps its vanilla value for every other
    // operation and the operator speed/efficiency upgrades in the same line keep
    // working untouched.
    [HarmonyPatch(typeof(BodyModSpotComp), "AfterTickGrid")]
    internal static class WeldedCoreSpeedPatch {
        private static readonly FieldInfo SpeedField =
            AccessTools.Field(typeof(BodyModSpotComp), "operationSpeed");
        private static readonly FieldInfo OpTypeField =
            AccessTools.Field(typeof(BodyModSpotComp), "opType");
        private static readonly FieldInfo SlotIdField =
            AccessTools.Field(typeof(BodyModSpotComp), "bodyPartSlot");

        private static void Prefix(BodyModSpotComp __instance, ref float __state) {
            __state = float.NaN;
            if (SpeedField == null || OpTypeField == null) { return; }
            var opType = OpTypeField.GetValue(__instance);
            if (opType == null || !(opType is SurgicalOpType)
                    || (byte)(SurgicalOpType)opType != CoreExtractionIds.SafeCoreExtraction) {
                return;
            }
            // Only a welded Orbotron Core is slowed down; resolve the target slot
            // from the same fields the vanilla procedure uses.
            var slotId = SlotIdField?.GetValue(__instance) as string;
            if (string.IsNullOrEmpty(slotId)) { return; }
            var patient = AccessTools.Property(typeof(BodyModSpotComp), "Patient")
                .GetValue(__instance, null) as Being;
            if (patient == null
                    || !patient.Data.Body.TryGetSlot(slotId, out var slot)
                    || !CoreExtractionIds.IsWeldedOrbotronCore(slot, patient.Data)) {
                return;
            }
            __state = (float)SpeedField.GetValue(__instance);
            SpeedField.SetValue(__instance,
                (1f / (Tunables.BodyPartReplacementDurationHours * Consts.TicksPerHour))
                * 10f * CoreExtractionIds.WeldedCoreSpeedMultiplier);
        }

        private static void Finalizer(BodyModSpotComp __instance, Exception __exception,
                ref float __state) {
            if (float.IsNaN(__state) || SpeedField == null) { return; }
            SpeedField.SetValue(__instance, __state);
            __state = float.NaN;
        }
    }
}
