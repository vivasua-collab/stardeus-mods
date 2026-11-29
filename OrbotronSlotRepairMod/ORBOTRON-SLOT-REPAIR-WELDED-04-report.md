# ORBOTRON-SLOT-REPAIR-WELDED-04 — Отчёт: Mutation-Safe Material Debit & Core Preservation

**Моды:** OrbotronSlotRepairMod 0.2.1 → **0.2.2**, FriendlyRobotCoreExtractionMod 0.2.1 → **0.2.2**.
**Версия игры:** Stardeus 0.15.11b. **Ветка:** `orbotron-welded-part-recovery-04` (создана от HEAD `0e007f0` ветки `orbotron-welded-part-recovery-03`; merge в main не выполнялся — передача владельцу для отдельного аудита и игрового теста).

Основание: ТЗ WELDED-04. Игровая механика 0.2.1 не переписывалась — устранены две оставшиеся хрупкости транзакции стоимости (мутация живого списка хранилищ; исключение при частичном списании) и добавлена защита извлечённого Core от автоутилизации.

### Коммиты ветки

| SHA | Коммит |
|---|---|
| `edb976a` | Orbotron Slot Repair 0.2.2: mutation-safe material debit and exception-safe rollback |
| `b09cd61` | Friendly Robot Core Extraction 0.2.2: mutation-safe debit and auto-dispose suppression for the recovered Core |
| `%(report_sha)s` | Add ORBOTRON-SLOT-REPAIR-WELDED-04 report |

## 1. Причина ошибки модификации `Inventory.Storages` и способ исправления (§1 ТЗ)

**Причина (подтверждена чтением vanilla-кода 0.15.11b):**

1. `WeldedRecoveryCost.TryConsume` перебирал хранилища foreach по живому списку `InventorySys.Storages` (backing `materialStorages`, `List<IMatStorage>`).
2. `UnstoredMatComp.Take` при изъятии последней единицы оставляет `StackSize < 1` → vanilla вызывает **`Exhaust()`** (`UnstoredMatComp.cs:445`): `S.Objs.Destroy(Obj, false)` + `RemoveFromInventory()`.
3. `InventorySys` в ответ на удаление из инвентаря делает **`materialStorages.RemoveRef(storage)`** (`InventorySys.cs:989`, плюс удаление из `Piles`) — то есть модифицирует тот самый живой `List<IMatStorage>` **прямо внутри foreach мода** → `InvalidOperationException: Collection was modified; enumeration operation may not execute`.

Воспроизводимость: россыпь (`UnstoredMatComp`) содержит ровно нужное количество материала → Take опустошает её в середине цикла → следующая итерация бросает исключение. На списании из крупных хранилищ (`MatStorageComp`) ошибки нет — они не уничтожаются.

**Исправление (оба `WeldedRecoveryCost`):**

- `var snapshot = storages.ToArray();` — стабильный снимок списка хранилищ перед перебором. **Предпроверка и списание итерируют снимок**; живой `Storages` в циклах с `Take()` не используется нигде.
- Уничтоженная куча остаётся в снимке, но повторное обращение к ней безопасно: `UsableAmount` возвращает 0 при `!storage.Entity.IsActive` (проверка 0.2.1), поэтому после Exhaust итерация просто пропускает её и **продолжает обрабатывать остальные** хранилища снимка.
- Списание капится `Mathf.Min(need, usable)` по-прежнему — уничтожение кучи не может привести к перерасходу.
- Snapshot введён также в `Rollback`: spawn кучи через `SpawnRawMaterial` добавляет новый storage в живой список — откат перебирает свой собственный снимок.
- `List<T>.ToArray()` — метод `List`, не LINQ; одна аллокация массива на вызов.
- Не изменено (инварианты ТЗ): `UsableAmount` с исключением резервов; переносимые кучи (`!IsTakeableWithoutWorker`) не учитываются ни в предпроверке, ни в списании, ни в откате.
- Grep-проверка: в обоих модах не осталось ни одного `foreach (var storage in storages)`; все три цикла на мод (предпроверка, списание, откат) — по `snapshot`.

## 2. Обработка исключений во время частичного списания (§2 ТЗ)

- Весь участок списания после предпроверки (ledger `takenTypes`/`takenTotals`, цикл по snapshot, `RecordTake`) обёрнут в try/catch **внутри** `TryConsume`.
- Любое исключение в цикле (включая исключения vanilla `Take`/сигналов) → `D.LogEx(ex, "...Material debit failed mid-transaction.")` → **полный `Rollback(s, refundPos)`** → `failReason` «The material debit was interrupted and rolled back; the recovery cannot continue.» → `return false`. Операция не продолжается; обработчик процедуры получает честную причину отказа.
- **`MatConsumed` не отправляется при незавершённом списании**: сигнал уходит только после успешного завершения всего цикла, после try/catch, при `return true` (поведение 0.2.1 сохранено).
- **Двойной возврат исключён по построению**: `Rollback` работает pop-семантикой — тип снимается с учёта (`takenTypes.RemoveAt` + `takenTotals.Remove`) **до** возврата его единиц. Если сам возврат упал — тип уже снят, повторного возврата не будет; повторный вызов `Rollback` по пустому ledger — no-op. Поэтому сочетание «ошибка списания + ошибка отката» не может вернуть материалы дважды.
- **Если откат сам ошибся** (per-type try/catch вокруг возврата каждого типа): при невозврате остатка — `D.Err("...Refund of {0} x{1} left {2} unit(s) unreturned; the materials are lost.", ...)` с **точным количеством** невозвращённых единиц; `MatProduced` отправляется только при полном возврате типа, в собственном try/catch. `Rollback` никогда не бросает — failReason гарантированно доходит до игрока.
- **Защита снаружи TryConsume**: если исключение происходит уже **после** успешного списания (например, в `MatConsumed.Send`), ledger ещё полон — исключение уходит в транзакционный catch процедуры (0.2.1), reconcile-ветка not-emptied вызывает `cost.Rollback(s, refundPos)` (SlotRepair.cs:737 / FriendlyCore.cs:701) → полный возврат. Pop-семантика гарантирует, что этот «второй» откат не задвоит уже сделанный.

## 3. Возврат материалов при полном уничтожении исходной россыпи (§3 ТЗ)

Сценарий ТЗ «одна малая россыпь содержит ровно нужный материал»:

- Списание из неё изымает последнюю единицу → vanilla `Exhaust()` → `Destroy` + удаление из живого списка — но foreach идёт по снимку, **исключения нет**; `need` достигает 0, цикл завершается штатно, `MatConsumed` уходит один раз, операция продолжает выполнение (списание завершено без исключения — статически прослежено по коду).
- При последующем отказе извлечения (reconcile not-emptied или shortfall) `Rollback` **не ссылается на исходные хранилища** (механика 0.2.1): возврат идёт в актуальные хранилища колонии (`WillAccept` → `Store`), остаток — свежей кучей `SpawnRawMaterial` на out-port хаба. Уничтоженная куча в снимке отката даёт `IsActive=false` → пропуск. Материалы возвращаются полностью независимо от судьбы исходной россыпи.
- Частичное списание из нескольких источников + принудительный отказ: ledger агрегирован по MatType в порядке первого взятия → pop-откат возвращает каждый тип целиком (storages → остаток кучей на out-port), `MatConsumed` не отправлялся. Статически прослежено: сумма возврата равна сумме `RecordTake`.

## 4. Core с тяжёлыми повреждениями без заказа на утилизацию (§3 ТЗ)

**Ванильный риск:** `EjectRemovedPart(Obj part)` (`BodyModSpotComp.cs:799`) телепортирует снятую деталь на out-port хаба и при `WoundSeverity >= Severity.Irreparable || Condition < 0.1f` вызывает `part.TryGetComponent<DisposableComp>` → `disp.TryOrderDispose(false, out _)` — создаёт AI hauling-цель на утилизатор **для самого объекта ядра**. Core наследует DisposableComp, поэтому извлечённое повреждённое ядро уезжало бы на переработку сразу после выдачи.

**Механизм защиты (только FriendlyRobotCoreExtractionMod, только для извлечённого ядра):**

- `WeldedCoreRecovery.ExtractedCore` — захватывается Postfix на 8-параметровой `BodyPartSlot.TryRemovePart` (строка 831) при `ExtractionInProgress && opType ∈ {SafeCoreExtraction(9), Remove}` — это объект, который vanilla только что создал из слота.
- `WeldedCoreRecovery.CoreHandoverActive` — окно «вручаем ядро игроку»: true в течение всей транзакции `WeldedCoreProcedure` (ванильный `EjectRemovedPart` срабатывает внутри окна) и вокруг eject в reconcile-ветке (inner try/finally, `ExtractedCore` выставлен явно после locate).
- Prefix `SafeCoreNoAutoDisposePatch` (строка 880) на **основной 3-параметровой** `DisposableComp.TryOrderDispose(bool, out string, bool)`: блокирует **только** `__instance?.Entity as Obj == ExtractedCore` при активном окне (`__result = false` — hauling-заказ не создаётся, D.Warn в лог). Всё остальное — орфан-части, обычные детали, любые dispose-потоки вне операции — выполняется vanilla.
- **Единый безопасный вывод** в успехе и в reconcile: оба сценария выводят ядро одним и тем же vanilla-методом `EjectRemovedPart` (out-port + штатный телепорт), и в обоих dispose-заказ подавлен одним и тем же Prefix в активном окне.
- **Не тронуто**: ванильная передача Mind и removal path; исходные BodyPartState/Condition/Wounds/качество ядра; DisposableComp не удаляется, состояние ядра не подменяется ради обхода (обход — только внешний Prefix). Обычные части и plain-извлечение незаваренного ядра не затронуты (окно не активно → Prefix пассивен, `return true`).
- Варианты ядра, проверенные статически:
  - **обычное состояние** — ваниль вообще не вызывает `TryOrderDispose` (условие ложно); Prefix не нужен, объект ejected как обычно;
  - **Irreparable wound** — ваниль вызывает dispose → Prefix блокирует (obj == ExtractedCore, окно активно) → hauling-заказа нет, объект остаётся у out-port;
  - **Condition < 0.1** — аналогично, блокировка по второму условию vanilla.
  Во всех трёх случаях ядро остаётся нормальным выбираемым объектом, доступным игроку, без заказа на утилизацию.
- finally процедуры сбрасывает `ExtractedCore`/`CoreHandoverActive`/`ExtractionInProgress` — вне операции ни одна блокировка не активна; орфаны и прочие объекты никогда не попадают под подавление (сравнение по ссылке, не по типу/флагам).

## 5. Сборка (§5 ТЗ)

```
dotnet build OrbotronSlotRepairMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
dotnet build FriendlyRobotCoreExtractionMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
```

- OrbotronSlotRepairMod: **0 ошибок**, 5 предупреждений — известные MSB3277, не новые.
- FriendlyRobotCoreExtractionMod: **0 ошибок**, 5 предупреждений — те же MSB3277.
- DLL в `Libraries/` обоих модов пересобраны и закоммичены (как в 02/03); obj/PDB вне трекинга.

## 6. Статические проверки (без запуска игры)

| # | Сценарий | Проверка |
|---|---|---|
| 1 | Одна малая россыпь = ровно нужный материал | Foreach по snapshot → Exhaust в середине цикла не мутирует перебираемый массив; `need=0` → штатное завершение, один `MatConsumed` (важный тест ТЗ §2) |
| 2 | Частичное списание из нескольких источников + принудительный отказ | Ledger агрегирован по MatType; pop-откат возвращает каждый тип полностью (storages → куча на out-port); `MatConsumed` не отправлялся; повторный Rollback — no-op |
| 3 | Исключение в середине списания | catch → `D.LogEx` → полный Rollback → failReason «interrupted and rolled back» → return false; операция не продолжается |
| 4 | Ошибка самого отката | Per-type try/catch; точный остаток в `D.Err` («left N unit(s) unreturned»); Rollback не бросает — failReason доставляется |
| 5 | Исключение после успешного списания (например, в `MatConsumed.Send`) | Ledger ещё полон → внешний reconcile (not-emptied) → `cost.Rollback` возвращает всё; pop-семантика исключает задвоение |
| 6 | Core — обычное состояние | Ваниль не вызывает dispose; объект ejected через `EjectRemovedPart`, доступен |
| 7 | Core — Irreparable wound | Ваниль вызывает `TryOrderDispose` → Prefix блокирует только для `ExtractedCore` в окне; hauling-заказа нет; объект доступен у out-port |
| 8 | Core — Condition < 0.1 | Аналогично #7 (второе условие vanilla) |
| 9 | Орфаны / обычные части / внеоперационные dispose | Prefix пропускает любой объект != `ExtractedCore` и все вызовы вне окна; SlotRepair-destroy и plain-пути не затронуты |
| 10 | Повторный eject в reconcile | `EjectRemovedPart` идемпотентен (телепорт к тому же out-port со смещением 0.33); окно `CoreHandoverActive` активно во время вызова → повторный dispose-заказ подавлен |

**Инварианты §4 ТЗ (grep/diff-проверки):** ID 8/9/10 не изменены; стоимости 25%/50% (0.25/0.5, SlotRepair:35-36, FriendlyCore:36-37) и множители времени ×2/×4 не изменены; резерв-aware `UsableAmount` — по 5 вхождений в каждом моде (декларация + 3 точки вызова + комментарий), формула и исключение резервов прежние; все циклы хранилищ — по snapshot (SlotRepair 394/406/476, FriendlyCore 179/191/261); в FriendlyCore **ноль** вызовов `Objs.Destroy`; обе копии `WeldedRecoveryCost` логически идентичны (нормализованный diff показывает только формат двух failReason-строк — `string.Format` локализованного ключа vs интерполяция, унаследовано от 03); Core исключён из Remove Welded Part (SlotRepair), Repair Damaged Slot (8) и plain-извлечения незаваренного ядра — без изменений (нулевой дифф по этим патчам).

## 7. Игровой чек-лист (для владельца — §6 ТЗ)

Приоритет — сценарии, которые статикой не покрываются:

1. **Ровно одна куча**: оставьте в колонии одну кучу с точным количеством требуемого материала (остальные хранилища без него) и закажите Remove Welded Part / welded Safe Core Extraction — списание должно пройти без исключения в логе, операция завершиться, материал списан один раз.
2. **Отказ после частичного списания**: несколько куч разных типов, часть извлечения заставить отказать (например, прервав операцию) — вся стоимость должна вернуться в хранилища или кучей у out-port, `MatConsumed` в статистике не должен опережать фактическое завершение.
3. **Core с тяжёлыми повреждениями**: три прогона Safe Core Extraction — нормальное ядро; ядро с Irreparable раной; ядро с Condition < 0.1. После каждого — объект у out-port хаба, выбирается, **не появляется** в очереди утилизатора и не получает hauling-заказа; состояние/Mind/качество соответствуют исходным.
4. **Регресс 0.2.1**: резервы при запасе >20, откат при shortfall, ×2/×4 время, суммы 25%/50%, Repair Damaged Slot, обычный Safe Core — как в чек-листе отчёта 03.

## 8. Непроверенное / риски

- **Игровой прогон не выполнялся** — все проверки статические; игровые заявления не делаются.
- Prefix `TryOrderDispose` подавляет заказ только внутри окна (`ExtractionInProgress || CoreHandoverActive`) и только для ссылки `ExtractedCore`. Если повреждённое ядро каким-то сторонним путём получит dispose-заказ после закрытия окна — это уже ванильное поведение обычного предмета; мод сознательно не «лечит» предмет навсегда (ТЗ: не менять состояние ядра ради обхода).
- Snapshot консервативен: хранилище, появившееся между предпроверкой и списанием, в списании не участвует (перерасход невозможен; возможен только отказ «не хватает» при формально достаточном новом хранилище — до следующей попытки).
- Повторный `EjectRemovedPart` в reconcile: как и в 03 — телепорт к тому же out-port с новым смещением; для повреждённого ядра повторный dispose-заказ подавлен окном (отличие от 03: теперь и этот след подавлен, а не только первичный).
- Локализация: новых ключей нет; failReason-строки прерывания — английские, в стиле уже принятых английских сообщений FriendlyCore (SlotRepair-ключи 02 не тронуты).
- Версии 0.2.2 выставлены в ModInfo обоих модов; README-заголовки и validation-status обновлены (0.2.2 / WELDED-04).
- Ветку не мержить: отдельный аудит владельцем, затем merge — 02+03+04 вместе (04 построена поверх 03).
