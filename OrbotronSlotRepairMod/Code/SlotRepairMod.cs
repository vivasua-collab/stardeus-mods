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

namespace Game.OrbotronSlotRepairMod {
    internal static class SlotRepairIds {
        internal const byte RepairDestroyedSlot = 8;
        // 9 is taken by the FriendlyRobotCoreExtractionMod Safe Core Extraction.
        internal const byte RemoveWeldedPart = 10;
        internal const string ModId = "OrbotronSlotRepairMod";
        internal const string ResearchId = "Research/Robotics/BodySlotRepair";
        internal const string OrbotronSpeciesId = "Orbotron";
        internal const string OrbotronProductDefId = "Beings/Orbotron01";
        internal const string RemoveWeldedPartKey = "orbotron.slotrepair.removeWeldedPart";
        internal const string WeldedCostMissingKey = "orbotron.slotrepair.weldedCostMissing";
        // Destructive recovery costs a quarter of a fresh Orbotron (per material,
        // rounded up) and takes twice as long as a regular part replacement.
        internal const float WeldedRemovalCostFraction = 0.25f;
        internal const float WeldedRemovalSpeedMultiplier = 0.5f;

        internal static bool IsOrbotron(BeingData being) {
            return being?.Species != null
                && string.Equals(being.Species.Id, OrbotronSpeciesId, StringComparison.Ordinal);
        }

        internal static bool IsWeldedRemovablePart(BodyPartSlot slot) {
            return slot != null && !slot.IsPartRemoved
                && slot.InstalledDef != null && slot.State != null
                && slot.State.IsWelded && slot.Type.IsRemovable
                // A welded Core (mind holder) must never be destroyed; it can only
                // leave through the FriendlyRobotCoreExtractionMod safe procedure.
                && !slot.HoldsMind && slot.Type.Id != "Core";
        }
    }

    public static class SlotRepairModInit {
        [RuntimeInitializeOnLoadMethod]
        private static void Init() {
            if (Harmony.HasAnyPatches(SlotRepairIds.ModId)) { return; }
            new Harmony(SlotRepairIds.ModId).PatchAll(typeof(SlotRepairModInit).Assembly);
            D.Warn("[OrbotronSlotRepairMod] Harmony patches registered.");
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

    // Route repairs through a dedicated patient transport goal. The destroyed socket is
    // already empty, so the vanilla Remove operation is both semantically wrong and rejected.
    [HarmonyPatch(typeof(BodyComp), nameof(BodyComp.TryOrderOp))]
    internal static class SlotRepairOrderPatch {
        private static bool Prefix(BodyComp __instance, SurgicalOperation op,
                ref bool __result) {
            var opType = (byte)op.OpType;
            if (opType != SlotRepairIds.RepairDestroyedSlot
                    && opType != SlotRepairIds.RemoveWeldedPart) { return true; }

            var slot = op.TargetSlot;
            if (opType == SlotRepairIds.RepairDestroyedSlot) {
                if (slot == null || !SlotRepairIds.IsOrbotron(slot.Body.Owner)
                        || !SlotRepairIds.IsOrbotron(op.TargetBeing)
                        || !slot.IsDestroyed || !slot.IsPartRemoved
                        || slot.InstalledDef != null) {
                    op.FailReason = "Target is not an empty destroyed Orbotron body slot.";
                    op.State.Set(SurgicalOpState.Failed);
                    __result = false;
                    return false;
                }
            } else {
                if (slot == null || !SlotRepairIds.IsOrbotron(slot.Body.Owner)
                        || !SlotRepairIds.IsOrbotron(op.TargetBeing)
                        || !SlotRepairIds.IsWeldedRemovablePart(slot)) {
                    op.FailReason = "Target is not a welded removable Orbotron body part.";
                    op.State.Set(SurgicalOpState.Failed);
                    __result = false;
                    return false;
                }
            }

            __result = CustomSurgeryGoalFactory.TryOrder(__instance, op,
                opType == SlotRepairIds.RepairDestroyedSlot
                    ? IconId.CBodyReplaceBad : IconId.CBodyRemoveBad);
            return false;
        }
    }

    // Custom single-slot operations must carry the slot ID through the vanilla
    // Surgery_GoTo / CarryPatient actions and into BodyModSpotComp.LoadPatient.
    [HarmonyPatch(typeof(BodyModSpotComp), "ResolveOpType")]
    internal static class SlotRepairResolveOpTypePatch {
        private static bool Prefix(SurgicalOpType ot, ref bool needsPart,
                ref bool needsBodySlot) {
            if ((byte)ot != SlotRepairIds.RepairDestroyedSlot
                    && (byte)ot != SlotRepairIds.RemoveWeldedPart) { return true; }
            needsPart = false;
            needsBodySlot = true;
            return false;
        }
    }

    // Start the queue head immediately after the player orders it. The stock global
    // queue ticks only every ten minutes and waits while the patient has another goal.
    internal static class SlotRepairQueueKick {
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

    // Body-part operations are selected in SurgeryChoiceView, not in the body diagram
    // builder (SurgeriesHandler.SpawnBodyPartWidgets). A postfix also runs when the
    // vanilla popup returns early, both for a destroyed slot and for a welded part:
    // the welded branch shows the warning and returns before any footer button exists.
    [HarmonyPatch(typeof(SurgeryChoiceView), "LoadPopupContent")]
    internal static class SlotRepairChoicePatch {
        private static void Postfix(SurgeryChoiceView __instance, Lifetime lifetime,
                WGroup wFooter) {
            var slot = AccessTools.Field(typeof(SurgeryChoiceView), "slot")
                ?.GetValue(__instance) as BodyPartSlot;
            if (slot == null || !SlotRepairIds.IsOrbotron(slot.Body.Owner)
                    || !IsResearchUnlocked()) { return; }

            if (slot.IsDestroyed && slot.IsPartRemoved && slot.InstalledDef == null) {
                AddFooterButton(__instance, lifetime, wFooter, "Repair Damaged Slot",
                    IconId.CWrench2, SlotRepairIds.RepairDestroyedSlot, slot);
                return;
            }
            if (SlotRepairIds.IsWeldedRemovablePart(slot)) {
                AddFooterButton(__instance, lifetime, wFooter,
                    SlotRepairIds.RemoveWeldedPartKey.T(), IconId.CBodyRemoveBad,
                    SlotRepairIds.RemoveWeldedPart, slot);
            }
        }

        private static void AddFooterButton(SurgeryChoiceView view, Lifetime lifetime,
                WGroup wFooter, string label, string icon, byte opType, BodyPartSlot slot) {
            var index = wFooter.Container.childCount;
            var button = UISpawn.Widget<WButtonText>(lifetime,
                UIPrefabId.WFooterItem_DeleteButton, wFooter.Container, index);
            button.Load(label, () => {
                var op = new SurgicalOperation {
                    TargetBeing = slot.Body.Owner,
                    TargetSlot = slot,
                    OpType = (SurgicalOpType)opType,
                    Icon = icon,
                    Desc = label
                };
                if (!A.S.Query.RegisterSurgicalOperation.Ask(op, true)) {
                    A.S.Sig.ShowErrorMessage.Send(op.FailReason
                        ?? $"Could not queue the {label} operation.");
                } else {
                    SlotRepairQueueKick.TryStartNext(slot.Body.Owner.Being);
                    A.S.UIQuery.ShowContextPopup.Ask(view, false);
                }
            });
            wFooter.SetActiveFast(true);
        }

        private static bool IsResearchUnlocked() {
            var progress = A.S.Research.Get(Hashes.S(SlotRepairIds.ResearchId));
            return progress != null && progress.IsUnlocked;
        }
    }

    [HarmonyPatch(typeof(SurgicalOperation), nameof(SurgicalOperation.NameFor))]
    internal static class SlotRepairOperationNamePatch {
        private static void Postfix(SurgicalOpType type, ref string __result) {
            if ((byte)type == SlotRepairIds.RepairDestroyedSlot) {
                __result = "Repair Damaged Slot";
            }
        }

        // A prefix, so the vanilla switch does not log "Unhandled name" for the
        // custom type while the repaired-slot postfix above stays untouched.
        private static bool Prefix(SurgicalOpType type, ref string __result) {
            if ((byte)type != SlotRepairIds.RemoveWeldedPart) { return true; }
            __result = SlotRepairIds.RemoveWeldedPartKey.T();
            return false;
        }
    }

    // Atomic material debit for destructive recovery, following the vanilla
    // all-or-nothing sale pattern (InventorySys.TrySell, STA-1693): count every
    // material first, then take; roll back if any take comes short, so storage is
    // never left half spent. Both the check and the take run on a stable snapshot
    // of the storage list, because fully taking a pile removes it from the live
    // list mid-iteration (vanilla Exhaust -> RemoveFromInventory), and the whole
    // debit is exception-safe: a mid-transaction failure refunds what was taken
    // and refuses the operation.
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
                        failReason = string.Format(SlotRepairIds.WeldedCostMissingKey.T(),
                            $"{type.NameT} x{amount}");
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
                        failReason = string.Format(SlotRepairIds.WeldedCostMissingKey.T(),
                            $"{type.NameT} x{amount}");
                        Rollback(s, refundPos);
                        return false;
                    }
                }
            } catch (Exception ex) {
                // The debit died mid-transaction (an unexpected failure while a
                // pile was being exhausted or a storage was updating): refund
                // whatever was already taken and refuse the operation - never
                // continue half-spent, never report a completed consumption.
                D.LogEx(ex, "[OrbotronSlotRepairMod] Material debit failed mid-transaction.");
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
                    D.LogEx(ex, "[OrbotronSlotRepairMod] Refund of {0} failed partway.",
                        type?.NameT ?? "?");
                }

                if (remaining > 0) {
                    D.Err("[OrbotronSlotRepairMod] Refund of {0} x{1} left {2} unit(s) unreturned; the materials are lost.",
                        type?.NameT ?? "?", amount, remaining);
                } else {
                    try {
                        s.Sig.MatProduced.Send(type, amount);
                    } catch (Exception ex2) {
                        D.LogEx(ex2, "[OrbotronSlotRepairMod] The refund signal for {0} x{1} failed.",
                            type?.NameT ?? "?", amount);
                    }
                }
            }
        }
    }

    // The welded recovery takes twice as long as a regular part replacement. The
    // stock operationSpeed is computed once in OnConfig from the duration tunable;
    // the multiplier is applied only around each progress tick (the sole place the
    // vanilla code advances opProgress), so the device field keeps its vanilla
    // value for every other operation and the operator speed/efficiency upgrades
    // in the same line keep working untouched.
    [HarmonyPatch(typeof(BodyModSpotComp), "AfterTickGrid")]
    internal static class WeldedPartSpeedPatch {
        private static readonly FieldInfo SpeedField =
            AccessTools.Field(typeof(BodyModSpotComp), "operationSpeed");
        private static readonly FieldInfo OpTypeField =
            AccessTools.Field(typeof(BodyModSpotComp), "opType");

        internal static float BaseSpeed() {
            return (1f / (Tunables.BodyPartReplacementDurationHours * Consts.TicksPerHour))
                * 10f;
        }

        private static void Prefix(BodyModSpotComp __instance, ref float __state) {
            __state = float.NaN;
            if (SpeedField == null || OpTypeField == null) { return; }
            var opType = OpTypeField.GetValue(__instance);
            if (opType == null || !(opType is SurgicalOpType)
                    || (byte)(SurgicalOpType)opType != SlotRepairIds.RemoveWeldedPart) {
                return;
            }
            __state = (float)SpeedField.GetValue(__instance);
            SpeedField.SetValue(__instance,
                BaseSpeed() * SlotRepairIds.WeldedRemovalSpeedMultiplier);
        }

        private static void Finalizer(BodyModSpotComp __instance, Exception __exception,
                ref float __state) {
            if (float.IsNaN(__state) || SpeedField == null) { return; }
            SpeedField.SetValue(__instance, __state);
            __state = float.NaN;
        }
    }

    [HarmonyPatch]
    internal static class SlotRepairFinalizePatch {
        private static MethodInfo TargetMethod() {
            return AccessTools.Method(typeof(BodyModSpotComp), "FinalizeProcedure");
        }

        private static bool Prefix(object __instance, SurgicalOpType subOpType,
                ref string failReason, ref object __result) {
            if ((byte)subOpType == SlotRepairIds.RemoveWeldedPart) {
                return RemoveWeldedProcedure(__instance, ref failReason, ref __result);
            }
            if ((byte)subOpType != SlotRepairIds.RepairDestroyedSlot) { return true; }

            var patient = AccessTools.Property(typeof(BodyModSpotComp), "Patient")
                .GetValue(__instance, null) as Being;
            var slotId = AccessTools.Field(typeof(BodyModSpotComp), "bodyPartSlot")
                .GetValue(__instance) as string;
            if (patient == null || !SlotRepairIds.IsOrbotron(patient.Data)
                    || string.IsNullOrEmpty(slotId)) {
                failReason = "Repair operation requires an Orbotron patient and a target slot.";
                SetOutcome(ref __result, 2);
                return false;
            }

            var slot = patient.Data.Body.Slots.FirstOrDefault(x => x.Id == slotId);
            if (slot == null || !slot.IsDestroyed) {
                failReason = "Target slot is no longer damaged.";
                SetOutcome(ref __result, 2);
                return false;
            }

            // A destroyed slot is already empty (IsPartRemoved=true, state=null).
            // Clearing this flag makes the ordinary installation path available again.
            slot.IsDestroyed = false;
            AccessTools.Method(slot.Body.GetType(), "CheckCondition")
                ?.Invoke(slot.Body, new object[] { false });

            failReason = null;
            SetOutcome(ref __result, 1);
            return false;
        }

        private static void SetOutcome(ref object result, int value) {
            var method = TargetMethod();
            result = Enum.ToObject(method.ReturnType, value);
        }

        // Destructive recovery: the welded part is extracted through the vanilla
        // removal routine and then destroyed - it never reaches the out port. The
        // emptied slot is restored for reuse the same way Repair Damaged Slot does.
        // A welded Core or any mind-holding part is excluded upstream
        // (IsWeldedRemovablePart) and must only leave through the
        // FriendlyRobotCoreExtractionMod safe procedure, never be destroyed.
        private static bool RemoveWeldedProcedure(object __instance,
                ref string failReason, ref object __result) {
            var patient = AccessTools.Property(typeof(BodyModSpotComp), "Patient")
                .GetValue(__instance, null) as Being;
            var slotId = AccessTools.Field(typeof(BodyModSpotComp), "bodyPartSlot")
                .GetValue(__instance) as string;
            if (patient == null || !SlotRepairIds.IsOrbotron(patient.Data)
                    || string.IsNullOrEmpty(slotId)) {
                failReason = "Welded part removal requires an Orbotron patient and a target slot.";
                SetOutcome(ref __result, 2);
                return false;
            }

            if (!patient.Data.Body.TryGetSlot(slotId, out var slot)
                    || !SlotRepairIds.IsWeldedRemovablePart(slot)) {
                failReason = "Target body part is no longer a welded removable part.";
                SetOutcome(ref __result, 2);
                return false;
            }

            var s = AccessTools.Field(__instance.GetType(), "S")
                ?.GetValue(__instance) as GameState;

            // Where refunded materials go if no storage takes them back: the
            // hub's out port, else the patient's position.
            var refundPos = ResolveRefundPos(__instance, patient);

            // Materials are verified and consumed before any slot change, so a
            // shortfall leaves the part welded, installed and completely untouched.
            var cost = new WeldedRecoveryCost();
            if (!cost.TryConsume(s, SlotRepairIds.OrbotronProductDefId,
                    SlotRepairIds.WeldedRemovalCostFraction, refundPos, out var costFail)) {
                failReason = costFail ?? T.OperationFailed;
                SetOutcome(ref __result, 2);
                return false;
            }

            // Everything from the successful debit on is one transaction: the
            // captures, the vanilla removal, the death notice, the orphan detach,
            // the destruction and the slot restore all run inside the try, and any
            // exception lands in the reconcile handler - which reads the actual
            // slot state instead of trusting which line threw.
            BodyPartStateFlags weldedFlags = default;
            var stateCaptured = false;
            Obj spawnedPart = null;
            BodyPartDef removeDef = null;
            BodyPartState stateBefore = null;
            try {
                weldedFlags = slot.State.Flags;
                removeDef = slot.InstalledDef;
                stateBefore = slot.State;
                stateCaptured = true;
                var operatable = AccessTools.Field(typeof(BodyModSpotComp), "operatable")
                    ?.GetValue(__instance) as OperatableDeviceComp;
                var worker = operatable?.Operator?.Data;
                var wasAlive = slot.Body.IsAlive;

                // Lift only the Welded bit for the duration of the vanilla call:
                // CanRemovePart otherwise rejects welded parts. canFail:false keeps
                // the surgical failure roll out, so the extraction cannot weld the
                // part again or roll any other complication.
                slot.State.Flags = weldedFlags & ~BodyPartStateFlags.Welded;
                var removed = slot.TryRemovePart(s, out spawnedPart, worker,
                    false, out _, false, (SurgicalOpType)SlotRepairIds.RemoveWeldedPart);
                if (!removed) {
                    return ReconcileFailedRemoval(s, __instance, slot, slotId,
                        weldedFlags, stateCaptured, removeDef, stateBefore,
                        spawnedPart, cost, refundPos, null,
                        ref failReason, ref __result);
                }

                // Mirror the vanilla Remove finalize tail: the death notice first,
                // then the orphaned child parts detach through the vanilla path.
                if (wasAlive && !slot.Body.IsAlive) {
                    var performer = worker?.Mind.LinkToShortName ?? T.Unknown;
                    var msg = T.DeathByBodyPartRemovalRobo_V2.F(performer,
                        spawnedPart?.Definition.CodexLink ?? slot.Type.NameT);
                    slot.Body.Owner.Mind.OnDeath(msg, G.Ticks);
                }
                AccessTools.Method(typeof(BodyModSpotComp), "EjectOrphanedParts")
                    ?.Invoke(__instance, new object[] { slot });

                // Destructive recovery: destroy the extracted part through the
                // standard object destruction. It is not ejected to the out port.
                if (spawnedPart != null && spawnedPart.IsActive) {
                    s?.Objs.Destroy(spawnedPart, true);
                }

                // The slot is confirmed empty (TryRemovePart cleared InstalledDef
                // and State, and set IsPartRemoved) - clear a destroyed-slot flag
                // the same way Repair Damaged Slot does, so the socket is reusable.
                if (slot.IsDestroyed && slot.IsPartRemoved && slot.InstalledDef == null) {
                    slot.IsDestroyed = false;
                    AccessTools.Method(slot.Body.GetType(), "CheckCondition")
                        ?.Invoke(slot.Body, new object[] { false });
                }

                failReason = null;
                SetOutcome(ref __result, 1);
                return false;
            } catch (Exception ex) {
                return ReconcileFailedRemoval(s, __instance, slot, slotId,
                    weldedFlags, stateCaptured, removeDef, stateBefore,
                    spawnedPart, cost, refundPos, ex, ref failReason, ref __result);
            }
        }

        // One reconcile handler for every failure after the debit: the vanilla
        // removal returning false, or any exception thrown by the captures, the
        // removal itself, the death notice, the orphan detach, the destruction or
        // the slot restore. It decides from the actual slot state: an exception
        // inside TryRemovePart can leave the slot emptied even though the call
        // never returned normally.
        private static bool ReconcileFailedRemoval(GameState s, object __instance,
                BodyPartSlot slot, string slotId, BodyPartStateFlags weldedFlags,
                bool stateCaptured, BodyPartDef removeDef, BodyPartState stateBefore,
                Obj spawnedPart, WeldedRecoveryCost cost, int refundPos, Exception ex,
                ref string failReason, ref object __result) {
            if (ex != null) {
                D.LogEx(ex, "Welded part recovery failed for slot {0}", slotId);
            }

            var emptied = slot.IsPartRemoved && slot.InstalledDef == null;
            if (!emptied) {
                // Nothing was extracted: refund in full and restore the welded
                // status if the part is still installed. Flags never go back
                // into an empty slot. The restore only runs when the original
                // flags were actually captured - if the capture itself died,
                // nothing was modified and there is nothing to put back.
                cost.Rollback(s, refundPos);
                if (stateCaptured && slot.InstalledDef != null && slot.State != null) {
                    slot.State.Flags = weldedFlags;
                }
                failReason = T.OperationFailed;
                SetOutcome(ref __result, 2);
                return false;
            }

            // The slot was actually emptied - the extraction happened even though
            // the vanilla call did not return normally. The spent materials stay
            // spent (the part is gone and condemned), the welded flag is never
            // written into the empty slot, and the remaining cleanup finishes here.
            try {
                AccessTools.Method(typeof(BodyModSpotComp), "EjectOrphanedParts")
                    ?.Invoke(__instance, new object[] { slot });
            } catch (Exception ex2) {
                D.LogEx(ex2, "Could not detach the orphaned child parts.");
            }

            // Finish the destruction of the extracted part. If the vanilla call
            // died before handing the object out, find it again: its body part
            // state instance is unique to the removed part.
            if (spawnedPart == null || !spawnedPart.IsActive) {
                spawnedPart = FindExtractedPart(s, removeDef, stateBefore);
            }
            try {
                if (spawnedPart != null && spawnedPart.IsActive) {
                    s?.Objs.Destroy(spawnedPart, true);
                }
            } catch (Exception ex2) {
                D.LogEx(ex2, "Could not destroy the extracted welded part.");
            }

            // Restore the emptied slot for reuse, the same way the success path does.
            if (slot.IsDestroyed && slot.IsPartRemoved && slot.InstalledDef == null) {
                slot.IsDestroyed = false;
                AccessTools.Method(slot.Body.GetType(), "CheckCondition")
                    ?.Invoke(slot.Body, new object[] { false });
            }

            failReason = T.OperationFailed;
            SetOutcome(ref __result, 2);
            return false;
        }

        // The vanilla call died before handing out the extracted object. The part
        // object carries the removed part's unique BodyPartState instance
        // (ObjData.BodyPartState), so it can be found again through the object
        // definition associated with the removed BodyPartDef.
        private static Obj FindExtractedPart(GameState s, BodyPartDef removeDef,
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
    }
}
