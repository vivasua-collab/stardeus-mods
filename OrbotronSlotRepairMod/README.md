# Orbotron Slot Repair (0.2.2)

Target game: **Stardeus 0.15.11**.

This experimental C# mod adds two operations to the robotic surgery selection UI:

- **Repair Damaged Slot** — restores a destroyed, empty body slot (added in 0.1.0).
- **Remove Welded Part** — destructively recovers a body part that became permanently `Welded` after a failed surgical procedure (added in 0.1.2; destructive with a material cost since 0.2.0).

Both are intentionally restricted to the **Orbotron** body species; they do not apply to other robots or non-biological beings.

## Research unlock

- **Research:** Orbotron Slot Repair
- **ID:** `Research/Robotics/BodySlotRepair`
- **Tier:** 5
- **Prerequisite:** `Research/Robotics/Orbotron` — the Orbotron research node

Both commands are hidden until Orbotron research and this additional research node are both unlocked.

## Eligibility and effect

### Repair Damaged Slot

Unchanged since 0.1.0:

- The target must have body species ID `Orbotron`.
- The target slot must be destroyed (`IsDestroyed = true`) and empty (`IsPartRemoved = true`, `InstalledDef = null`).
- Completion clears only the slot-level `IsDestroyed` flag. The part is not recreated; the slot remains empty and can use the normal installation workflow afterward.
- It does **not** repair a destroyed installed part, clear `Welded` / `Crippled`, heal wounds, or repair a destroyed parent slot.

### Remove Welded Part (destructive recovery since 0.2.0)

- The target must have body species ID `Orbotron`, the research node must be unlocked, and the slot must hold an installed part whose state carries `BodyPartStateFlags.Welded` and whose type allows removal (`BodyPartFlags.Removable`).
- **Core slots are excluded**: a part that holds a mind, or whose slot type is `Core`, never gets this operation. A welded Core can only leave through the separate FriendlyRobotCoreExtractionMod **Safe Core Extraction** procedure, so the two mods never offer competing buttons for the same slot.
- The operation costs **a quarter of a fresh Orbotron**. The exact amount is derived at runtime from the Orbotron crafting recipe (`Craftable.All`, product `Beings/Orbotron01`) — per material, rounded up. With the 0.15.11b recipe that is: 1× Titanium Plate, 3× Gears, 1× Lead Plate, 1× Silicon Wafer, 3× Transistors, 2× Microchips, 2× Copper Wire.
- The materials are verified and consumed **at the Assembly Hub when the operation completes**, not when the window is opened or the order queued. The check counts only **unreserved** units per storage (materials already reserved for other jobs, and material piles a worker is carrying, are never taken) and consumes all-or-nothing: the full set is counted first, then taken; if any take comes short, everything is rolled back — refunded into colony storages, with anything that does not fit spawning as a fresh material pile at the hub's out port. A shortfall aborts the operation with a localized message and leaves the part welded, installed and untouched.
- The operation takes **twice as long** as a regular part replacement. The multiplier is applied around each progress tick; the operator efficiency, hub speed upgrades and the `BodyPartReplacementDurationHours` tunable keep working as in vanilla.
- At the Assembly Hub the operation temporarily lifts only the `Welded` flag so the vanilla `CanRemovePart()` check passes, then performs the **standard** `BodyPartSlot.TryRemovePart` with the surgical failure roll disabled (`canFail: false`) — the extraction cannot weld the part again or roll any other complication.
- **The extracted part is destroyed** through the standard object destruction (`S.Objs.Destroy`). It does not appear at the hub out port. Wounds, quality and remaining flags of the part are irrelevant because the part is condemned.
- Child parts orphaned by the extraction detach through the vanilla `EjectOrphanedParts` path and appear as normal objects.
- The emptied slot is restored for reuse the same way Repair Damaged Slot does: after the confirmed extraction, a destroyed-slot flag (`IsDestroyed`) is cleared and `Body.CheckCondition(false)` refreshes the body, so the normal installation workflow becomes available again.
- If the removal itself fails (not expected after the validations, but protected) or an exception occurs **before** the extraction, the materials are refunded and the `Welded` flag is restored — an installed part never silently loses its welded status. If an exception occurs **after** the extraction, the flags are never put back into the empty slot; the cleanup (orphans, destruction, slot restore) finishes instead, and the operation reports a failure.
- It does **not** heal or repair anything, touch other slots, or modify `ObjData.State` manually — the state transfer is the vanilla routine.

Both operations enforce the species restriction in the UI, when the surgical operation is ordered, and again when the Assembly Hub finalizes it. Other robot types cannot use these operations by opening another UI route or by submitting a custom operation.

## Why these are custom operations

The game's `DestroySlot` surgical failure sets `BodyPartSlot.IsDestroyed`. Unless the failure is `WeldPart`, extraction continues and the removal routine clears `InstalledDef`, sets `IsPartRemoved = true`, and clears the part state. Thus a destroyed slot is already an empty slot, not a removable installed part.

The normal removal operation cannot be reused for either case: it rejects slots already marked as removed, refuses removal from a living non-player being unless the being is incapacitated, and `CanRemovePart()` blocks welded parts outright. The two operations reuse the same research node, the same patient transport goal factory and the same Assembly Hub finalize route, differing only in the operation type (8 and 10) and eligibility checks.

Operation type IDs: Repair Damaged Slot = **8**, Remove Welded Part = **10**. ID 9 belongs to the FriendlyRobotCoreExtractionMod Safe Core Extraction; the mods must be updated together to keep the numbering consistent.

## AI task routing

Each custom operation creates its own patient-side transport goal, following the vanilla part-installation goal pattern. The goal carries the custom operation type, operation ID and target slot ID, requires the `Move` ability (so another robot can carry an immobile patient), and uses the vanilla Assembly Hub availability check.

A custom operation is treated as a slot-targeted action with no part to deliver. The normal `Surgery_GoTo` / `CarryPatient` chain therefore moves the Orbotron to a robotic Assembly Hub. The Assembly Hub still requires its separate `Robotics` operator job.

After completion, the slot is empty and reusable: `InstalledDef` is null, `IsPartRemoved` stays true (the socket has no part, which is correct), any destroyed-slot flag is cleared, and the vanilla install options become available.

## Build and install

The folder includes `.vscode/mod.csproj`. Set its `StardeusManagedPath` property to the game's `Stardeus_Data/Managed` directory if the default Steam path differs, then run:

```powershell
dotnet build .vscode/mod.csproj
```

The build writes the DLL to `Libraries/OrbotronSlotRepairMod.dll`. Copy the complete `OrbotronSlotRepairMod` folder into the game's Mods directory, enable it in Main Menu > Mods, and restart.

Do not test on the only copy of a valuable save. Removing mods that add operations can leave pending operations in saves.

## Test checklist

1. Research **Orbotron**.
2. Research **Orbotron Slot Repair**.
3. On a copied test save, open an Orbotron with a destroyed empty body slot.
4. Confirm **Repair Damaged Slot** appears for that Orbotron.
5. Open an Orbotron with a part welded by a failed surgery and confirm **Remove Welded Part** appears for that slot.
6. Open another robot species with a destroyed empty slot or a welded part and confirm neither command appears.
7. Confirm both commands are hidden while the research node is locked.
8. Queue the Orbotron repair and confirm an Assembly Hub takes the Orbotron.
9. Confirm the slot becomes selectable for normal installation after completion.
10. Queue the welded part removal (including with an immobilized Orbotron that has to be carried) and confirm the operation takes about twice as long as a regular replacement.
11. Confirm **the part does not appear at the out port** (it is destroyed) and that orphaned child parts still detach and appear as objects.
12. Confirm the materials were debited once, at completion, in the amounts listed above — and that the slot is empty and selectable for installation afterward.
13. With insufficient materials in storage, confirm the order cannot complete: a localized "not enough materials" message names the missing material, the part stays welded and installed, and nothing was debited.
14. Open an Orbotron with a **welded Core** and confirm **Remove Welded Part does not appear** (with the FriendlyRobotCoreExtractionMod installed, Safe Core Extraction appears instead).
15. Confirm removing a regular (non-Core) welded part does not transfer or touch any mind, and that wounds/flags of other parts and slots are unchanged.

## Validation status

- Species identity verified against the Stardeus 0.15.11 Core data: `Config/Species/Types/Orbotron.json` resolves the body species as `Orbotron`, with `DefId = Beings/Orbotron01`.
- The previous unrestricted repair operation was confirmed by the user to complete in-game.
- The 0.1.2 welded-part extraction (non-destructive variant) required a fresh local build; see the report ORBOTRON-SLOT-REPAIR-WELDED-01-report.md for what was verified statically.
- The 0.2.0 destructive recovery (cost, destruction, slot restore, welded-core exclusion) is a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see ORBOTRON-SLOT-REPAIR-WELDED-02-report.md.
- The 0.2.1 transaction/exception fixes (reservation-aware cost counting, storage-independent rollback with pile respawn, post-extraction reconcile handler) are a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see ORBOTRON-SLOT-REPAIR-WELDED-03-report.md.
- The 0.2.2 mutation-safe debit (stable storage-list snapshot for the check and the take — fully exhausting a pile removes it from the live list mid-iteration) and exception-safe rollback (a mid-transaction failure refunds what was taken and refuses the operation; the rollback ledger pops per type so nothing is refunded twice, and any unreturned remainder is logged with its exact amount) are a fresh local build: 0 errors / 5 known MSB3277 warnings. In-game validation is pending — see ORBOTRON-SLOT-REPAIR-WELDED-04-report.md.
- `tools/stardeus validate`: **not run**.
