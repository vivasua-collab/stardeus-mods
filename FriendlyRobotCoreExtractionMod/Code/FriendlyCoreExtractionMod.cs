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

        // The extracted Core object, captured by the TryRemovePart postfix while
        // the vanilla Remove tail ejects it. The auto-dispose guard checks this
        // reference so only the recovered Core itself is protected - orphan
        // ejects and every other disposal order keep vanilla behavior.
        internal static Obj ExtractedCore;

        // Set while the recovery is handing out the extracted Core - either the
        // vanilla eject inside PerformActionOnBodyPartSlot (extraction in
        // progress) or the reconcile handler's own eject after an exception. The
        // auto-dispose guard is active in both windows; this is the same safe
        // output path for both scenarios.
        internal static bool CoreHandoverActive;
    }

    // Atomic material debit for welded Core recovery, following the vanilla
    // all-or-nothing sale pattern (InventorySys.TrySell, STA-1693): count every
    // material first, then take; roll back if any take comes short, so storage is
    // never left half spent. Both the check and the take run on a stable snapshot
    // of the storage list, because fully taking a pile removes it from the live
    // list mid-iteration (vanilla Exhaust -> RemoveFromInventory), and the whole
    // debit is exception-safe: a mid-transaction failure refunds what was taken
    // and refuses the operation. A local copy of the OrbotronSlotRepairMod
    // helper - the two mods are compiled and shipped independently.
    //
    // Reservation-aware by design: MatStorageComp.Available() stops subtracting
    // reservations once a storage holds more than 20 units of a type, so it is
    // never used here. Both the pre-check and the take go through UsableAmount
    // (raw count minus reservations, floored at zero) and the take is capped at
    // that amount, so a reserved unit can never be consumed. A material pile that
    // a worker is carrying is neither counted nor taken: its carrier may spend it
    // elsewhere before the surgery completes.
    //
    // The rollback does not depend on the storages the materials were taken from
    // (an exhausted pile is destroyed by the vanilla Exhaust() between take and
    // rollback): the refund goes to any active colony storage that accepts the
    // material, and whatever no storage takes is spawned as a fresh pile through
    // the standard EntityUtils.SpawnRawMaterial near the hub's out port. Nothing
    // is silently lost, and a partial take is refunded in full.
    internal sealed class WeldedRecoveryCost {
        private readonly List<MatType> takenTypes = new();
        private readonly Dictionary<MatType, int> takenTotals = new();

        // The only place a usable material amount is computed, shared by the
        // pre-check and the take.
        private static int UsableAmount(IMatStorage storage, MatType type) {
            if (storage == null || !storage.Entity.IsActive) { return 0; }
            if (storage is UnstoredMatComp pile && !pile.IsTakeableWithoutWorker) {
                return 0;
            }
            var raw = storage.AvailableWithoutReservation(type);
            if (raw < 1) { return 0; }
            return Mathf.Max(0, raw - storage.ReservedAmt(type));
        }

        internal bool TryConsume(GameState s, string productDefId, float fraction,
                int refundPos, out string failReason) {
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

            // Work on a stable snapshot of the storage list: fully taking a pile
            // destroys it, and the vanilla UnstoredMatComp.Exhaust() ->
            // RemoveFromInventory() removes that storage from the live
            // Inventory.Storages list mid-iteration, which throws
            // InvalidOperationException in a plain foreach. The snapshot fixes the
            // storage set for both the pre-check and the take; an already
            // destroyed storage simply reports a usable amount of 0 (UsableAmount
            // checks Entity.IsActive), so the remaining storages keep being
            // processed after a pile disappears.
            var snapshot = storages.ToArray();

            try {
                foreach (var (type, amount) in costs) {
                    var available = 0;
                    foreach (var storage in snapshot) {
                        available += UsableAmount(storage, type);
                    }
                    if (available < amount) {
                        failReason = $"Not enough materials for the welded Core recovery: "
                            + $"{type.NameT} x{amount}";
                        return false;
                    }
                }

                foreach (var (type, amount) in costs) {
                    var need = amount;
                    foreach (var storage in snapshot) {
                        if (need < 1) { break; }
                        // Same computation as the pre-check, so a reservation that
                        // appeared in between cannot make this take overdraw.
                        var avail = UsableAmount(storage, type);
                        if (avail < 1) { continue; }
                        var took = storage.Take(type, null, Mathf.Min(need, avail), null);
                        if (took > 0) {
                            RecordTake(type, took);
                            need -= took;
                        }
                    }
                    if (need > 0) {
                        failReason = $"Not enough materials for the welded Core recovery: "
                            + $"{type.NameT} x{amount}";
                        Rollback(s, refundPos);
                        return false;
                    }
                }
            } catch (Exception ex) {
                // The debit died mid-transaction (an unexpected failure while a
                // pile was being exhausted or a storage was updating): refund
                // whatever was already taken and refuse the operation - never
                // continue half-spent, never report a completed consumption.
                D.LogEx(ex, "[FriendlyRobotCoreExtractionMod] Material debit failed mid-transaction.");
                Rollback(s, refundPos);
                failReason = "The material debit was interrupted and rolled back; the recovery cannot continue.";
                return false;
            }

            foreach (var (type, amount) in costs) {
                s.Sig.MatConsumed.Send(type, amount);
            }
            return true;
        }

        private void RecordTake(MatType type, int amount) {
            if (takenTotals.TryGetValue(type, out var current)) {
                takenTotals[type] = current + amount;
            } else {
                takenTypes.Add(type);
                takenTotals[type] = amount;
            }
        }

        // Return everything taken, aggregated per material type (in reverse take
        // order). First through the colony storages that accept it, then - whatever
        // no storage can take - as a fresh pile at the refund position (the hub's
        // out port or the patient's position). A pile destroyed mid-operation
        // (vanilla Exhaust) can no longer lose the refund: nothing here refers to
        // the original storages.
        //
        // Never throws and never returns anything twice: each type is removed from
        // the ledger before it is refunded, so a refund that fails is logged with
        // the exact unreturned amount and a repeated Rollback call is a no-op.
        internal void Rollback(GameState s, int refundPos) {
            var storages = s?.Sys?.Inventory?.Storages;
            // Snapshot for the same reason as in TryConsume: refunding materials
            // can spawn a fresh pile, which adds a storage to the live list.
            var snapshot = storages?.ToArray();
            while (takenTypes.Count > 0) {
                var type = takenTypes[takenTypes.Count - 1];
                takenTypes.RemoveAt(takenTypes.Count - 1);
                var amount = takenTotals.TryGetValue(type, out var taken) ? taken : 0;
                takenTotals.Remove(type);
                if (amount < 1) { continue; }

                var remaining = amount;
                try {
                    if (snapshot != null) {
                        foreach (var storage in snapshot) {
                            if (remaining < 1) { break; }
                            if (storage == null || !storage.Entity.IsActive) { continue; }
                            // Same rule as the take: a carried pile is not a target.
                            if (storage is UnstoredMatComp carried
                                    && !carried.IsTakeableWithoutWorker) {
                                continue;
                            }
                            if (!storage.WillAccept(type, remaining, out var some)
                                    && !some) { continue; }
                            remaining = storage.Store(type, null, remaining, null);
                        }
                    }
                    if (remaining > 0 && refundPos != 0) {
                        var spawned = EntityUtils.SpawnRawMaterial(type, remaining,
                            refundPos, 0.1f, true, true);
                        if (spawned != null) {
                            remaining = 0;
                        }
                    }
                } catch (Exception ex) {
                    D.LogEx(ex, "[FriendlyRobotCoreExtractionMod] Refund of {0} failed partway.",
                        type?.NameT ?? "?");
                }

                if (remaining > 0) {
                    D.Err("[FriendlyRobotCoreExtractionMod] Refund of {0} x{1} left {2} unit(s) unreturned; the materials are lost.",
                        type?.NameT ?? "?", amount, remaining);
                } else {
                    try {
                        s.Sig.MatProduced.Send(type, amount);
                    } catch (Exception ex2) {
                        D.LogEx(ex2, "[FriendlyRobotCoreExtractionMod] The refund signal for {0} x{1} failed.",
                            type?.NameT ?? "?", amount);
                    }
                }
            }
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
            // CanRemovePart keeps the plain button honest: a welded Core of any
            // other species fails both this check and the welded branch (which is
            // Orbotron-only), so such a Core gets no button at all instead of one
            // that always fails when the operation is ordered.
            var plainCore = !slot.IsDestroyed && !slot.IsPartRemoved
                && slot.InstalledDef != null && slot.CanRemovePart(false);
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

            // Where refunded materials go if no storage takes them back: the
            // hub's out port, else the patient's position.
            var refundPos = ResolveRefundPos(__instance, patient);

            // Materials are verified and consumed before any slot change, so a
            // shortfall leaves the Core welded, installed and completely untouched.
            var cost = new WeldedRecoveryCost();
            if (!cost.TryConsume(s, CoreExtractionIds.OrbotronProductDefId,
                    CoreExtractionIds.WeldedCoreCostFraction, refundPos, out var costFail)) {
                failReason = costFail ?? "Welded Core recovery failed.";
                SetOutcome(ref __result, 2);
                return false;
            }

            // Everything from the successful debit on is one transaction: the
            // captures, the flag lift, the vanilla removal, the orphan detach and
            // the slot restore all run inside the try, and any exception lands in
            // the reconcile handler - which reads the actual slot state instead of
            // trusting which line threw.
            BodyPartStateFlags weldedFlags = default;
            var stateCaptured = false;
            BodyPartDef removeDef = null;
            BodyPartState stateBefore = null;
            try {
                WeldedCoreRecovery.ExtractionInProgress = true;
                WeldedCoreRecovery.CoreHandoverActive = true;
                weldedFlags = slot.State.Flags;
                removeDef = slot.InstalledDef;
                stateBefore = slot.State;
                stateCaptured = true;

                // Lift only the Welded bit: CanRemovePart otherwise rejects welded
                // parts. The failure-roll patches keep the vanilla Remove path from
                // rolling any complication against the mind holder.
                slot.State.Flags = weldedFlags & ~BodyPartStateFlags.Welded;
                var method = AccessTools.Method(typeof(BodyModSpotComp),
                    "PerformActionOnBodyPartSlot");
                var args = new object[] { slot, SurgicalOpType.Remove, null, null };
                var success = method != null && (bool)method.Invoke(__instance, args);
                failReason = args[3] as string;
                if (!success) {
                    return ReconcileFailedCoreRecovery(s, __instance, slot,
                        weldedFlags, stateCaptured, removeDef, stateBefore,
                        cost, refundPos, null, ref failReason, ref __result);
                }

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
                return ReconcileFailedCoreRecovery(s, __instance, slot,
                    weldedFlags, stateCaptured, removeDef, stateBefore,
                    cost, refundPos, ex, ref failReason, ref __result);
            } finally {
                WeldedCoreRecovery.CoreHandoverActive = false;
                WeldedCoreRecovery.ExtractedCore = null;
                WeldedCoreRecovery.ExtractionInProgress = false;
            }
        }

        // One reconcile handler for every failure after the debit: the vanilla
        // removal returning false, or any exception thrown by the captures, the
        // flag lift, the removal itself, the orphan detach or the slot restore.
        // It decides from the actual slot state: an exception inside the vanilla
        // call can leave the slot emptied even though the call never returned.
        private static bool ReconcileFailedCoreRecovery(GameState s,
                object __instance, BodyPartSlot slot, BodyPartStateFlags weldedFlags,
                bool stateCaptured, BodyPartDef removeDef, BodyPartState stateBefore,
                WeldedRecoveryCost cost, int refundPos, Exception ex,
                ref string failReason, ref object __result) {
            if (ex != null) {
                D.LogEx(ex, "Welded Core recovery failed for slot {0}", slot.Id);
            }

            var emptied = slot.IsPartRemoved && slot.InstalledDef == null;
            if (!emptied) {
                // Nothing was extracted: refund in full and restore the welded
                // status if the Core is still installed. Flags never go back into
                // an empty slot. The restore only runs when the original flags
                // were actually captured - if the capture itself died, nothing
                // was modified and there is nothing to put back.
                cost.Rollback(s, refundPos);
                if (stateCaptured && slot.InstalledDef != null && slot.State != null) {
                    slot.State.Flags = weldedFlags;
                }
                failReason = "Welded Core recovery failed.";
                SetOutcome(ref __result, 2);
                return false;
            }

            // The slot was actually emptied - the extraction happened even though
            // the vanilla call did not return normally. The spent materials stay
            // spent (the Core is out and must not be re-extracted), the welded flag
            // is never written into the empty slot, and the remaining cleanup
            // finishes here. The Core is never destroyed in any branch: finish the
            // missing handover instead.
            try {
                AccessTools.Method(typeof(BodyModSpotComp), "EjectOrphanedParts")
                    ?.Invoke(__instance, new object[] { slot });
            } catch (Exception ex2) {
                D.LogEx(ex2, "Could not detach the orphaned child parts.");
            }

            // If the vanilla call died before ejecting the Core, find it again: its
            // body part state instance is unique to the removed Core. Then send it
            // through the same safe out-port eject the success path uses, with the
            // auto-dispose guard active for the Core.
            var coreObj = FindExtractedCore(s, removeDef, stateBefore);
            if (coreObj != null && coreObj.IsActive) {
                WeldedCoreRecovery.ExtractedCore = coreObj;
                WeldedCoreRecovery.CoreHandoverActive = true;
                try {
                    AccessTools.Method(typeof(BodyModSpotComp), "EjectRemovedPart")
                        ?.Invoke(__instance, new object[] { coreObj });
                } catch (Exception ex2) {
                    D.LogEx(ex2, "Could not eject the extracted Core through the out port.");
                } finally {
                    WeldedCoreRecovery.ExtractedCore = null;
                    WeldedCoreRecovery.CoreHandoverActive = false;
                }
            }

            // Restore the emptied slot for reuse, the same way the success path does.
            if (slot.IsDestroyed && slot.IsPartRemoved && slot.InstalledDef == null) {
                slot.IsDestroyed = false;
                AccessTools.Method(slot.Body.GetType(), "CheckCondition")
                    ?.Invoke(slot.Body, new object[] { false });
            }

            failReason = "Welded Core recovery failed.";
            SetOutcome(ref __result, 2);
            return false;
        }

        // The vanilla call died before handing out the extracted Core. The Core
        // object carries the removed part's unique BodyPartState instance
        // (ObjData.BodyPartState), so it can be found again through the object
        // definition associated with the removed BodyPartDef.
        private static Obj FindExtractedCore(GameState s, BodyPartDef removeDef,
                BodyPartState stateBefore) {
            if (s?.Map == null || removeDef?.Def == null || stateBefore == null) {
                return null;
            }
            if (!s.Map.TryAllByDef(removeDef.Def, out var byDef) || byDef == null) {
                return null;
            }
            foreach (var entity in byDef.Values) {
                if (entity is Obj obj && obj.IsActive && obj.Data != null
                        && obj.Data.BodyPartState == stateBefore
                        && obj.Data.BodyPart == removeDef) {
                    return obj;
                }
            }
            return null;
        }

        private static int ResolveRefundPos(object __instance, Being patient) {
            try {
                var device = __instance as BodyModSpotComp;
                var outPort = device?.Tile?.Transform?.OutPort ?? 0;
                if (outPort != 0) { return outPort; }
            } catch { /* reflection-free access; fall through on any surprise */ }
            return patient?.PosIdx ?? 0;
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

        // Capture the extracted Core object so the auto-dispose guard can
        // recognize it while the vanilla eject runs. Inside the welded recovery
        // the TryRemovePart opType comes from the component field (the Safe Core
        // Extraction type set by LoadPatient); the literal Remove covers any
        // other path that reaches the removal directly.
        private static void Postfix(Obj spawnedPart, SurgicalOpType opType) {
            if (!WeldedCoreRecovery.ExtractionInProgress) { return; }
            var covered = (byte)opType == CoreExtractionIds.SafeCoreExtraction
                || opType == SurgicalOpType.Remove;
            if (!covered) { return; }
            WeldedCoreRecovery.ExtractedCore =
                spawnedPart != null && spawnedPart.IsActive ? spawnedPart : null;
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

    // The vanilla eject (BodyModSpotComp.EjectRemovedPart) orders auto-disposal for
    // any part with an irreparable wound or a condition below 0.1, and the robotic
    // Core carries a DisposableComp. A recovered welded Core must never be sent to
    // a disposer because of its pre-existing condition: the whole point of the safe
    // procedure is to hand the Core - with its mind, state, wounds and quality
    // intact - back to the colony. The guard covers only the recovered Core object
    // itself and only while the handover is in progress (the vanilla eject during
    // the extraction, or the reconcile handler's own eject after an exception);
    // orphaned parts and every other disposal flow keep vanilla behavior. The
    // Disposable component stays on the object and the Core's state is never
    // altered to dodge the check - the haul-to-disposer goal is simply not placed
    // for this object in this window.
    [HarmonyPatch]
    internal static class SafeCoreNoAutoDisposePatch {
        private static MethodInfo TargetMethod() {
            return AccessTools.GetDeclaredMethods(typeof(DisposableComp))
                .First(m => m.Name == "TryOrderDispose"
                    && m.GetParameters().Length == 3
                    && m.GetParameters()[0].ParameterType == typeof(bool)
                    && m.GetParameters()[1].ParameterType == typeof(string).MakeByRefType()
                    && m.GetParameters()[2].ParameterType == typeof(bool));
        }

        private static bool Prefix(DisposableComp __instance, ref bool __result) {
            if (!WeldedCoreRecovery.ExtractionInProgress
                    && !WeldedCoreRecovery.CoreHandoverActive) {
                return true;
            }
            var obj = __instance?.Entity as Obj;
            if (obj == null || obj != WeldedCoreRecovery.ExtractedCore) {
                return true;
            }
            D.Warn("[FriendlyRobotCoreExtractionMod] Suppressed auto-dispose order for the recovered Core.");
            __result = false;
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
