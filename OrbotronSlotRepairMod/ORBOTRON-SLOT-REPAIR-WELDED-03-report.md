# ORBOTRON-SLOT-REPAIR-WELDED-03 — Отчёт: Transaction & Exception Fixes

**Моды:** OrbotronSlotRepairMod 0.2.0 → **0.2.1**, FriendlyRobotCoreExtractionMod 0.2.0 → **0.2.1**.
**Версия игры:** Stardeus 0.15.11b. **Ветка:** `orbotron-welded-part-recovery-03` (создана от HEAD `3c2d906` ветки `orbotron-welded-part-recovery-02`; merge в main не выполнялся — передача владельцу для аудита и игрового теста).

Основание: аудит ветки `orbotron-welded-part-recovery-02`. Игровая механика не переписывалась — исправлены обнаруженные недостатки: резерв-aware подсчёт стоимости, откат стоимости без зависимости от исходной кучи, транзакционный обработчик после списания, честная кнопка plain-core.

### Коммиты ветки

| SHA | Коммит |
|---|---|
| `69a6dac` | Orbotron Slot Repair 0.2.1: reservation-aware cost and transaction-safe welded recovery |
| `46ed310` | Friendly Robot Core Extraction 0.2.1: transaction-safe welded Core recovery and honest plain-core button |
| `0a285f7` | Add ORBOTRON-SLOT-REPAIR-WELDED-03 report |

## 1. Что сделано (по разделам ТЗ)

### §1 Материальные резервы — оба `WeldedRecoveryCost`

Причина: `MatStorageComp.Available()` при запасе >20 единиц типа **перестаёт вычитать резервы** (возвращает сырой `cnt`), поэтому прежняя проверка `storage.Available(type)` могла считать зарезервированное доступным, а `Take()` (→ `TakeWithoutReservation`) берёт мимо резервов.

- Введён единственный хелпер **`UsableAmount(IMatStorage, MatType)`** — единственное место вычисления доступного количества, общее для предпроверки и списания:
  1. `storage == null || !storage.Entity.IsActive` → 0;
  2. куча (`UnstoredMatComp`) с `!IsTakeableWithoutWorker` (лежит на другом персонаже/неактивна) → 0;
  3. `Mathf.Max(0, AvailableWithoutReservation(type) − ReservedAmt(type))` — каноничная формула vanilla (`AvailableForNanobots`), квирка `Available()` обойдён полностью.
- Списание капится `Mathf.Min(need, usable)` → `Take(type, null, cap, null)` берёт не больше usable — зарезервированные единицы и переносимые кучи не потребляются ни в одной ветке.
- Предпроверка суммирует `UsableAmount` по всем storage; в цикле списания `UsableAmount` вызывается заново для каждого storage — резерв, появившийся между проверкой и списанием, не может привести к перерасходу (единая логика в обеих точках, как требовало ТЗ).

### §2 Надёжный откат — оба `WeldedRecoveryCost`

Причина: прежний `Rollback()` держал ссылки на исходные storage и возвращал туда же. Куча, полностью потреблённая при списании, уничтожается vanilla `UnstoredMatComp.Exhaust()` (`S.Objs.Destroy(Obj, false)`) — откат в неё терял материалы.

- `taken` больше не хранит ссылки на storage: списание агрегируется **по MatType** (`takenTotals` + порядок первого взятия `takenTypes` для логов).
- `Rollback(s, refundPos)` по каждому типу:
  1. цикл по `s.Sys.Inventory.Storages` (актуальный список, не исходные storage): пропускает неактивные и переносимые кучи (то же правило, что при взятии); `WillAccept(type, remaining, out some)` → принимает и при частичном приёме (`some`) → `Store(type, null, remaining, null)` (возвращает remainder) → следующее хранилище;
  2. remainder > 0 → **создание корректной материальной кучи штатным Core API**: `EntityUtils.SpawnRawMaterial(type, remaining, refundPos, 0.1f, true, true)` (та же перегрузка, что использует vanilla; прецедент вызова с OutPort — `DisposerComp.cs:444`) + сигнал `S.Sig.MatProduced.Send(type, amount)` по итогу типа;
  3. remainder всё ещё > 0 (spawn не удался) → `D.Err` с точным количеством — материал не теряется молча.
- `refundPos` — `Tile.Transform.OutPort` хаба (поле `Tile` публично на базовом компоненте, прямая типизированная ссылка), фолбэк `patient.PosIdx`. Тот же out-port, куда vanilla выдаёт извлечённые части (`EjectRemovedPart`).
- Атомарность при частичном списании: сигнал `MatConsumed` отправляется **только после успешного завершения всего цикла**; короткое take любого материала → полный `Rollback` без сигналов потребления. Переносимые кучи исключены и из предпроверки, и из списания, и из целей отката — проверка и списание всегда согласованы.

### §3 Обработка исключений после извлечения — `RemoveWeldedProcedure` + `WeldedCoreProcedure`

Причина: прежние флаги `extracted`/`orphansDone` выставлялись только после нормального возврата метода Core; исключение **внутри** `TryRemovePart` после опустошения слота приводило к ветке «до извлечения» → refund при реально извлечённой детали; исключение в подготовительных захватах (между списанием и try) теряло стоимость без отката.

- **Весь участок от успешного списания до результата — одна транзакция**: захваты (`weldedFlags`, `removeDef`, `stateBefore`, worker, `wasAlive`), подъём Welded-бита, вызов vanilla, хвост (death notice / orphans / уничтожение / восстановление слота) — всё внутри try; catch маршрутизирует в единый reconcile-обработчик. Ветка `!removed` (vanilla вернул false) идёт в тот же обработчик — одна точка сверки для всех отказов.
- **Reconcile решает по фактическому состоянию слота**, а не по месту исключения: `emptied = slot.IsPartRemoved && slot.InstalledDef == null`. Проверено против vanilla `TryRemovePart`: `InstalledDef = null; IsPartRemoved = true` выполняются **до** `state = null` и до создания объекта — mid-exception в любой фазе даёт корректную классификацию.
- **Не emptied** (извлечения не было): полный `Rollback`; восстановление `State.Flags` только при `stateCaptured && InstalledDef != null && State != null` (предохранитель: если упал сам захват флагов — ничего не менялось, и мусорные флаги не пишутся; флаги никогда не пишутся в пустой слот); outcome Failed.
- **Emptied** (слот фактически опустел): стоимость не возвращается, Welded в пустой слот не пишется, повторного извлечения нет (в reconcile нет вызовов `TryRemovePart`/`PerformActionOnBodyPartSlot`); добивается очистка:
  - `EjectOrphanedParts` guarded (try/catch внутри; повторный вызов идемпотентен — отсоединяет только всё ещё приваренные части);
  - **обычная деталь (SlotRepair)**: если `spawnedPart` не дошёл из out-параметра —locate через `Map.TryAllByDef(removeDef.Def)` + фильтр `ObjData.BodyPartState == stateBefore && ObjData.BodyPart == removeDef` (state-инстанс уникален для снятой части; `BodyPartDef.Def` — ассоциированный ObjDef) → обязательное завершение уничтожения `S.Objs.Destroy(spawnedPart, true)`;
  - **Core (FriendlyCore)**: locate тем же способом → `EjectRemovedPart` (vanilla out-port телепорт + условный dispose для повреждённых) через рефлексию; **ядро не уничтожается ни в одной ветке** — в FriendlyCore нет ни одного вызова Destroy (grep-проверка);
  - восстановление пустого слота (`IsDestroyed = false` + `CheckCondition(false)`) — как в успехе, чтобы сокет остался пригодным под установку;
  - outcome Failed с сообщением игроку.
- Vanilla-факт: внутренний `TryRemovePart` возвращает `part == null → false` уже после опустошения слота, и `part.Def == null → false` после опустошения и «потери» детали — оба пути теперь попадают в emptied-ветку reconcile (раньше — refund при потерянной детали). Успешный/обычный/Repair-пути не тронуты.

### §4 UI — `SafeCoreChoicePatch`

- `plainCore` дополнен **`slot.CanRemovePart(false)`** (чистая проверка: InstalledDef / не Welded / Removable — без побочных эффектов при `warn:false`): приваренное ядро чужой расы больше **не получает кнопку**, которая гарантированно падала бы при заказе; welded-ветка остаётся строго `IsWeldedOrbotronCore` + оба исследования.
- Обычное незаваренное ядро любого дружественного робота: `CanRemovePart` = true → кнопка как раньше (регресса нет).
- `SafeCoreOrderPatch` уже содержал `CanRemovePart(false)` в plainCore — не менялся; теперь order и choice согласованы.

## 2. Изменённые файлы

**OrbotronSlotRepairMod**: `Code/SlotRepairMod.cs` (`WeldedRecoveryCost` — `UsableAmount`, агрегированный откат с respawn'ом кучи, `refundPos`; `RemoveWeldedProcedure` — транзакционный try/catch, `ReconcileFailedRemoval`, `FindExtractedPart`, `ResolveRefundPos`), `Libraries/OrbotronSlotRepairMod.dll` (пересобран), `ModInfo.json` (0.2.1), `README.md` (точность про резервы/откат, версия, статус), этот отчёт.

**FriendlyRobotCoreExtractionMod**: `Code/FriendlyCoreExtractionMod.cs` (идентичные правки копии `WeldedRecoveryCost`; `WeldedCoreProcedure` — транзакционный try/catch + `ReconcileFailedCoreRecovery` + `FindExtractedCore` + `ResolveRefundPos`; `SafeCoreChoicePatch` — `plainCore` + `CanRemovePart(false)`), `Libraries/FriendlyRobotCoreExtractionMod.dll` (пересобран), `ModInfo.json` (0.2.1), `README.md` (точность про резервы/откат, версия, статус).

Дублирование `WeldedRecoveryCost`/хелперов в оба мода — как и прежде, сознательное: моды собираются и распространяются независимо.

## 3. Сборка

```
dotnet build OrbotronSlotRepairMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
dotnet build FriendlyRobotCoreExtractionMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
```

- OrbotronSlotRepairMod: **0 ошибок**, 5 предупреждений — известные MSB3277, не новые.
- FriendlyRobotCoreExtractionMod: **0 ошибок**, 5 предупреждений — те же MSB3277.

## 4. Статические проверки (11 сценариев ТЗ — все без запуска игры)

| # | Сценарий | Проверка |
|---|---|---|
| 1 | Запас >20 с резервами | `UsableAmount` = `Max(0, AvailableWithoutReservation − ReservedAmt)`; `Available()` в модах больше не вызывается (grep). Take капится usable → резервы не трогаются |
| 2 | Полное потребление кучи + отказ извлечения | Rollback не ссылается на исходные storage: refund в актуальные хранилища (`WillAccept`/`Store`), остаток — `SpawnRawMaterial` на out-port; при отказе извлечения (reconcile not-emptied) откат выполняется полностью |
| 3 | Переносимая рабочим куча | `IsTakeableWithoutWorker=false` → 0 в предпроверке, в списании и в целях отката — единое правило во всех трёх точках |
| 4 | Частичное списание нескольких материалов + полный откат | Агрегация по MatType; короткое take материала B → Rollback возвращает всё по A (storages → куча на out-port); `MatConsumed` не отправлялся (только после полного успеха) |
| 5 | Исключение до извлечения | catch → not-emptied → refund + восстановление флагов (только при `stateCaptured` и установленной детали); захваты внутри try — потери стоимости без отката больше нет |
| 6 | Исключение после изменения состояния слота до возврата метода | `InstalledDef=null; IsPartRemoved=true` идут до `state=null` в vanilla — reconcile классифицирует emptied по слоту → без refund, очистка добивается, слот восстанавливается, Failed |
| 7 | Исключение после создания извлечённого объекта | `spawnedPart` из out-параметра или locate по `TryAllByDef(removeDef.Def)` + уникальный state-инстанс → уничтожение (обычная деталь) / `EjectRemovedPart` (Core) |
| 8 | Исключение при отделении дочерних частей | `EjectOrphanedParts` в reconcile обёрнут в try/catch, лог, очистка продолжается; повторный вызов отсоединяет только оставшиеся |
| 9 | Welded-ядро другого робота — кнопка недоступна | `plainCore` + `CanRemovePart(false)` = false (Welded), welded-ветка = false (не Orbotron) → кнопки нет ни в choice, ни в order |
| 10 | Обычное ядро другого дружественного робота | `CanRemovePart`=true → прежний plain-путь без изменений (order/finalize/speed не тронуты — нулевой дифф по патчам скорости и plain-веткам) |
| 11 | Welded-ядро Orbotron — сохранность объекта и Mind | В FriendlyCore нет ни одного `Objs.Destroy`; reconcile-ветка при опустевшем слоте — locate + `EjectRemovedPart`; Mind переносится vanilla до точки исключения и остаётся в найденном объекте; `ExtractionInProgress` снимается в finally |

Дополнительно (инварианты grep-ом): ID 8/9/10 не изменены; 25%/50% и ×2/×4 не изменены; `MatConsumed` только после полного успеха; `MatProduced` только в откате; единственная точка извлечения в каждом моде; в reconcile нет повторного извлечения/списания; патчи скорости (AfterTickGrid), защитные патчи failure-roll, ветка Repair Damaged Slot (8), plain-ветки Safe Core — без изменений.

## 5. Игровой чек-лист (для владельца)

Приоритет — сценарии, которые статической проверкой не покрываются:

1. Колония с заполненными резервами: закажите несколько крафтов/переносов, затем welded-removal при запасе >20 — операция должна либо отказаться по «не хватает» (если незарезервированного меньше стоимости), либо пройти, не тронув зарезервированное.
2. Отказ извлечения/исключение после полного потребления кучи — после отката материалы должны вернуться в хранилища или появиться кучей у out-port хаба.
3. Уложите рабочим нужный материал в кучу и держите в руках — стоимость не должна считаться из этой кучи.
4. Welded-ядро **не-Orbotron** робота — кнопки Safe Core Extraction быть не должно (раньше была и падала при заказе).
5. Регресс: обычный Safe Core, Repair Damaged Slot, ×2/×4 время, суммы 25%/50% — как в чек-листах 02-й ветки.

## 6. Непроверенное / риски

- **Игровой прогон не выполнялся** — все проверки статические; игровые заявления не делаются.
- `EjectRemovedPart` в reconcile-ветке Core: если vanilla успел eject'нуть до исключения, повторный вызов просто телепортирует объект к тому же out-port с новым случайным смещением (0.33) и для сильно повреждённого ядра может повторно заказать dispose — последствия признаны приемлемыми (vanilla `TryOrderDispose` на объекте с уже существующим заказом сводится к нему же), альтернатива — ядро могло остаться невидимым.
- `SpawnRawMaterial` при откате: `allowMerge=true` может слить остаток в существующую кучу рядом (штатное поведение vanilla-дропов); сигнал `MatProduced` отправляется на полную возвращённую сумму типа.
- Если между Take и Rollback все хранилища переполнятся и `SpawnRawMaterial` вернёт null (вне границ/STATE-lock) — `D.Err` с точным количеством; материал теряется только в этом сочетании (раньше терялся в любом исчерпании кучи).
- Локализация: новых ключей нет; `weldedCostMissing` используется как в 02.
- Версии 0.2.1 выставлены в ModInfo; README-заголовки обновлены. Артефакты: DLL в `Libraries/` обновлены (в трекинге, как в 02); obj/PDB по-прежнему вне трекинга (.gitignore ветки 02).
- Ветку не мержить: проверка владельцем, затем merge — 02+03 вместе (03 построена поверх 02).
