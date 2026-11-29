# Friendly Robot Safe Core Extraction Test (0.2.2)

Target game: **Stardeus 0.15.11**.

This is an experimental C# mod. It adds a separate **Safe Core Extraction** order for friendly robotic beings and unlocks it through a new Tier 3 research node. Since 0.2.0 it also recovers a Core that a failed surgery **welded** into place — but only on an Orbotron and only with both related research nodes unlocked.

## Research placement

The Core snapshot identifies **Construction Drone** as `Research/Robotics/Drone`, **Tier 3**. The new research node is also Tier 3 and has a direct prerequisite on that node. This confirms the requested connection to the construction drone research; it is not Tier 4.

## Intended operation

- The order appears only for a friendly robotic being with a mind-holding slot whose type ID is `Core`.
- It is available only after `Research/Robotics/SafeCoreExtraction` is unlocked.
- The operation is queued through the vanilla surgical queue and processed by a robotic BodyModSpot / Assembly Hub.
- The custom operation invokes the vanilla body-part removal procedure.
- During this operation only, surgical extraction failure outcomes are suppressed. The vanilla `TransferMindAfterPartRemoval` path remains in use, so the Mind is transferred into the extracted Core by the game's own code.
- It does not alter extraction rules for enemy robots, non-Core slots, or ordinary surgery.

## Welded Core recovery (new in 0.2.0)

A failed surgical extraction can leave the Core `Welded` (`BodyPartStateFlags.Welded`), which blocks `CanRemovePart()` and makes the plain path fail at the Assembly Hub. The welded recovery:

- Applies **only** to a welded `Core` slot that holds a mind, on a friendly non-biological being of the **Orbotron** species. Other species keep the plain behavior (which fails on welded Cores as before); there is deliberately no destructive fallback.
- Requires **both** research nodes: `Research/Robotics/SafeCoreExtraction` (this mod) and `Research/Robotics/BodySlotRepair` (Orbotron Slot Repair). A plain, unwelded Core still requires only Safe Core Extraction.
- Costs **half of a fresh Orbotron**, derived at runtime from the Orbotron crafting recipe (`Craftable.All`, product `Beings/Orbotron01`) — per material, rounded up. With the 0.15.11b recipe that is: 2× Titanium Plate, 5× Gears, 2× Lead Plate, 2× Silicon Wafers, 5× Transistors, 4× Microchips, 3× Copper Wire. Materials are verified and consumed at the Assembly Hub when the operation completes (all-or-nothing with rollback: only unreserved units are counted, and a refund that no storage accepts spawns as a fresh material pile at the hub's out port); a shortfall aborts with a message and leaves the Core welded, installed and untouched.
- Takes **four times** as long as a regular part replacement; a plain unwelded Core keeps the original speed. Operator efficiency and hub upgrades keep working as in vanilla.
- Temporarily lifts **only** the `Welded` flag (with the original flags put back if the extraction does not happen), then runs the existing vanilla removal path (`PerformActionOnBodyPartSlot`), so the death notice, out-port eject and orphan detach behave exactly as in vanilla. The failure roll stays disabled for the whole call — a rolled complication must never weld, cripple or destroy a mind holder.
- The extracted Core leaves through the standard out port with its quality, state and Mind intact. It is **never destroyed** and never sent to automatic disposal because of its pre-existing condition: the vanilla eject would order a haul to the disposer for a part with an irreparable wound or a condition below 0.1, and the recovery suppresses exactly that order for the recovered Core itself (orphaned parts and every other disposal flow keep vanilla behavior). The Core stays a normal selectable object after the operation.
- The emptied slot is restored for reuse (destroyed-slot flag cleared the same way the Orbotron Slot Repair mod does it).
- The OrbotronSlotRepairMod **Remove Welded Part** operation excludes Core slots, so there is never a second competing button for the same welded Core.

## Preventing damage to the extracted Core

The vanilla extraction path can apply surgical failure outcomes to the installed part. In particular, `SurgeryUtils.ApplySurgicalOpFailure` can add a wound to the part's `BodyPartState`, which is then copied into the extracted object. This can leave the Core marked damaged even though Mind transfer succeeds.

The current revision prevents this in two places, for both the plain and the welded recovery:

- A typed Harmony prefix sets the `canFail` argument of the matching `BodyPartSlot.TryRemovePart` overload to `false`.
- A second guard at `SurgeryUtils.ApplySurgicalOpFailure` returns `None` for extraction operations carrying the Safe Core Extraction type, and — while the welded recovery is in progress — for any Remove-type extraction call on a Core.

The operation therefore preserves the Core's pre-existing `BodyPartState` without adding a new surgery wound or destruction outcome. It does not repair damage that the Core already had before extraction.

## AI task routing

A registered operation needs a patient-side AI goal before the global queue will consider it in progress. The previous implementation reused `BodyComp.TryOrderRemove`; that was incorrect for this operation. Vanilla removal has an intentional eligibility check that rejects a living non-player patient unless it is incapacitated. Safe Core Extraction is specifically intended to work on a living friendly robot, so that path prevented the task from being created.

The current revision creates a custom patient-side transport goal following the vanilla installation-goal pattern. It carries the custom operation type, operation ID and Core slot ID, uses the `Move` ability so another robot can carry an immobile patient, and keeps the vanilla Assembly Hub availability check. It then uses the normal `Surgery_GoTo` / `CarryPatient` path to load the patient into the Assembly Hub.

The vanilla queue skips a patient while `Being.Goal` is occupied; it does not automatically interrupt unrelated work. The mod also attempts to start the queue head immediately after registration, interrupting only an unrelated interruptible goal. An ongoing surgery and a non-interruptible goal are left alone.

The Assembly Hub still requires a separate `Robotics` operator job. The patient-side transport goal and the hub operator task are independent.

## Build and install

The folder includes `.vscode/mod.csproj`. Set its `StardeusManagedPath` property to the game's `Stardeus_Data/Managed` directory if the default Steam path differs, then run:

```powershell
dotnet build .vscode/mod.csproj
```

The build writes the DLL to `Libraries/FriendlyRobotCoreExtractionMod.dll`. Copy the complete `FriendlyRobotCoreExtractionMod` folder into the game's Mods directory, enable it in Main Menu > Mods, and restart.

Do not test on the only copy of a valuable save. Removing mods that add research or operations can leave pending operations in saves.
## Test checklist

1. Research `Drone` (Construction Drone, Tier 3).
2. Research the new `Safe Core Extraction` node.
3. Select a friendly robotic being with an installed Core containing a Mind.
4. Confirm the separate **Safe Core Extraction** order appears for Core only.
5. Queue it and confirm an Assembly Hub takes the robot.
6. Confirm the extracted Core object appears at the hub output and retains the original Mind.
7. Confirm the robot is left with an empty Core slot and no surgical failure message.
8. Confirm hostile robots and non-Core slots do not get this safe operation.
9. Weld a Core on an Orbotron (failed extraction) and confirm **Safe Core Extraction** appears only when both `Safe Core Extraction` and `Orbotron Slot Repair` research are unlocked.
10. Queue the welded recovery and confirm the operation takes about four times as long as a regular replacement, the materials listed above are debited once at completion, and the Core arrives at the hub output with its Mind and condition intact.
11. Confirm the emptied Core slot becomes reusable (installable) afterward.
12. With insufficient materials, confirm nothing is extracted or debited: a message names the missing material and the Core stays welded and installed.
13. With the OrbotronSlotRepairMod installed, confirm a welded Orbotron Core shows only **Safe Core Extraction** (no competing Remove Welded Part button), and a welded non-Core part shows only **Remove Welded Part**.

## Validation status

- Core extraction call path and Mind transfer mapped in the 0.15.11 Core snapshot.
- User-confirmed local C# build (2026-11-25): the tested Safe Core Extraction revision was built against the local Stardeus 0.15.11b Managed assemblies.
- In-game runtime (2026-11-25): the user confirmed that Safe Core Extraction works correctly after the failure-prevention change. The previous issue where the extracted Core was marked damaged is resolved in the tested build.
- The 0.2.0 welded Orbotron Core recovery is a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see the joint report ORBOTRON-SLOT-REPAIR-WELDED-02-report.md in the OrbotronSlotRepairMod folder.
- The 0.2.1 transaction/exception fixes (reservation-aware cost counting, storage-independent rollback with pile respawn, post-extraction reconcile handler, plain-core button gated on `CanRemovePart`) are a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see ORBOTRON-SLOT-REPAIR-WELDED-03-report.md in the OrbotronSlotRepairMod folder.
- The 0.2.2 mutation-safe debit (stable storage-list snapshot for the check and the take), exception-safe rollback (mid-transaction failure refunds what was taken; the rollback ledger pops per type so nothing is refunded twice, any unreturned remainder is logged with its exact amount), and the auto-dispose suppression for the recovered Core are a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see ORBOTRON-SLOT-REPAIR-WELDED-04-report.md in the OrbotronSlotRepairMod folder.
- `tools/stardeus validate`: **not run**.
