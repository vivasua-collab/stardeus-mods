# ORBOTRON-SLOT-REPAIR-WELDED-02 — Отчёт: деструктивное восстановление и исключение для Safe Core

**Моды:** OrbotronSlotRepairMod 0.1.2 → **0.2.0**, FriendlyRobotCoreExtractionMod 0.1.0 → **0.2.0**.
**Версия игры:** Stardeus 0.15.11b. **Ветка:** `orbotron-welded-part-recovery-02` (поверх `orbotron-welded-part-removal-01`, HEAD того основания — `cfeae1f`; merge в main не выполнялся — передача владельцу для аудита и игрового теста).

### Коммиты ветки

| SHA | Коммит |
|---|---|
| `d3d160b` | Orbotron Slot Repair 0.2.0: destructive welded recovery with material cost |
| `4a0edbc` | Friendly Robot Core Extraction 0.2.0: welded Orbotron Core recovery |
| `dc2b817` | Add .gitignore and untrack build intermediates |
| `66af72a`+ | Add ORBOTRON-SLOT-REPAIR-WELDED-02 report (+ актуализация списка коммитов; SHA последнего — `git log` / финальное сообщение владельцу) |

## 1. Что сделано (по разделам ТЗ)

| Раздел ТЗ | Реализация |
|---|---|
| §2.1 Деструктивное удаление | `RemoveWeldedProcedure` переписана: извлечение штатным `TryRemovePart(canFail:false)`, затем **уничтожение детали** `S.Objs.Destroy(spawnedPart, true)` (прецедент `CmdRemoveObj.Execute`). Деталь не появляется на выходе: `EjectRemovedPart` для цели больше не вызывается. `ObjData.State` вручную не трогается |
| §2.2 Восстановление слота | После подтверждённого успеха и пустоты слота (`InstalledDef == null && IsPartRemoved && State == null` — гарантировано самим TryRemovePart): `IsDestroyed = false` + `Body.CheckCondition(false)` — тот же механизм, что у Repair Damaged Slot. Слот пуст и пригоден под штатную установку |
| §2.3 Приваренное ядро | Только через FriendlyRobotCoreExtractionMod (см. §3 отчёта). SlotRepair исключает Core: `IsWeldedRemovablePart` дополнен `!slot.HoldsMind && slot.Type.Id != "Core"` — действует во всех точках (UI, заказ, финализация). Никакого разрушительного fallback для ядра нет |
| §3 Стоимость | 25% (обычная деталь) / 50% (Core) рецепта Orbotron. Рецепт — через `Craftable.All` по `ProductDefId == "Beings/Orbotron01"`, ничего не захардкожено. Ceiling по каждому материалу. Атомарно: полная предпроверка `Available()` (резервы учитываются) по всем материалам → списание `Take(type, null, need, null)` → при коротком take откат `Store()` в обратном порядке (паттерн vanilla `TrySell`, STA-1693). Списание — на финализации на Assembly Hub, до изменения слота. После успеха — сигнал `S.Sig.MatConsumed.Send` (прецедент ResearchTree) |
| §4 Длительность | База пересчитывается из `Tunables.BodyPartReplacementDurationHours` (формула OnConfig) и умножается: обычная деталь ×0.5 скорости (×2 времени), welded core ×0.25 (×4 времени), прочие операции — без вмешательства. Множитель применяется временно вокруг каждого тика прогресса (см. §2) |
| §5 ID | `SafeCoreExtraction = 9` (не менялся), `RemoveWeldedPart = 10` (конфликт устранён). Обновлены все перехватчики SlotRepair: OrderPatch, ResolveOpTypePatch, ChoicePatch (через константу), OperationNamePatch (Prefix), FinalizePatch |
| §6 Исключения | try/catch с различением до/после извлечения (см. §4 отчёта) |
| §7 Совместимость | Repair Damaged Slot (8) — код не тронут; обычный Safe Core (незаваренный) — путь байт-в-байт прежний (только добавлен null-check `method != null`); для других рас ничего нового; Mind — только Core-механизм (у обычных частей Core исключён) |
| §8 Документы | README обоих модов переписаны/дополнены; противоречие «no material debit» в README SlotRepair устранено (раздел удалён, стоимость описана); новый отчёт (этот файл); `.gitignore` создан; `.vscode/obj/**` и все PDB сняты с трекинга (`git rm --cached`), распространяемые DLL в `Libraries/` сохранены и обновлены, `.vscode/mod.csproj` не тронуты |

## 2. Механика длительности (почему патч тика, а не LoadPatient)

Инкремент `opProgress += operationSpeed * upgradeSpeed * operatable.OperatorEfficiency` выполняется в единственном месте — `AfterTickGrid` (BodyModSpotComp.cs:410; инкремент больше нигде не встречается, проверено grep). Оба мода ставят Prefix+Finalizer на `AfterTickGrid`:

- Prefix: если поле `opType` устройства — свой тип (10 для SlotRepair; 9 + welded Orbotron core для FriendlyCore) → сохранить текущее `operationSpeed` в `__state` и записать `база × множитель`, где база = `1f / (Tunables.BodyPartReplacementDurationHours * Consts.TicksPerHour) * 10f` (формула OnConfig:1006).
- Finalizer: восстановить сохранённое значение — выполняется всегда, включая исключения.

Свойства решения: (а) поле устройства между тиками всегда держит vanilla-значение — нет «протухшего» множителя для последующих ванильных операций (Prefix на LoadPatient имел бы эту проблему, т.к. vanilla-операции сами поле не пересчитывают); (б) оба мода не конфликтуют — каждый пишет только для своих opType, порядок Harmony-патчей не важен; (в) upgradeSpeed и OperatorEfficiency в той же строке не затронуты — апгрейды хаба и эффективность оператора работают как в vanilla; (г) путь `TryContinueSurgery` (продолжение очереди у хаба) покрывается автоматически, отдельный перехват не нужен.

Множители: `WeldedRemovalSpeedMultiplier = 0.5f` (×2 времени) в SlotRepair; `WeldedCoreSpeedMultiplier = 0.25f` (×4 времени) в FriendlyCore — только для welded-ядра: в тике резолвится слот по `bodyPartSlot` и проверяется `IsWeldedOrbotronCore`; обычное (незаваренное) ядро скорость не меняет.

## 3. Механика welded Core (FriendlyRobotCoreExtractionMod)

- `CoreExtractionIds.IsWeldedOrbotronCore(slot, being)`: HoldsMind, Type.Id == "Core", не удалён/не разрушен, InstalledDef != null, State.IsWelded, Type.IsRemovable, friendly, не биологический, Species.Id == "Orbotron".
- **OrderPatch**: раздельная валидация. Welded core — без `CanRemovePart` (Welded его блокирует) + проверка ОБОИХ исследований (SafeCoreExtraction + BodySlotRepair); plain core — прежняя валидация без изменений.
- **ChoicePatch**: welded core требует оба исследования; plain — только SafeCoreExtraction. С SlotRepair-модом для welded ядра видна ровно одна кнопка (Remove Welded Part исключает Core), для welded не-Core части — только Remove Welded Part.
- **FinalizePatch**: диспетчеризация. Welded core → `WeldedCoreProcedure`: стоимость 50% → снять только бит Welded (исходные флаги сохранены) → штатный `PerformActionOnBodyPartSlot(slot, SurgicalOpType.Remove)` (vanilla-хвост: смерть → EjectRemovedPart → EjectOrphanedParts) → восстановление пустого слота. Неуспех/исключение до извлечения → откат стоимости + восстановление флагов (если деталь ещё установлена); после извлечения — флаги в пустой слот не возвращаются, ядро не уничтожается никогда. Plain core → прежний код без изменений.
- **Защиты от повреждений**: внутри `PerformActionOnBodyPartSlot` вызов `TryRemovePart` получает opType из **поля компонента** (9 — установленный LoadPatient), поэтому существующие `SafeCoreNoFailureRollPatch` (canFail=false) и `SafeCoreFailureOutcomePatch` (None) покрывают welded-путь без изменений. Дополнительно оба патча расширены страховочной веткой `opType == Remove && WeldedCoreExtractionActive` (флаг выставляется только вокруг вызова, try/finally) — вторая линия защиты, если какой-либо путь передаст литеральный Remove; основная логика от неё не зависит.

## 4. Обработка исключений (§6 ТЗ)

`RemoveWeldedProcedure` (SlotRepair) — try/catch вокруг всей последовательности с флагами `extracted` / `orphansDone`:

- **До извлечения** (включая неудачный `TryRemovePart` и исключение): откат стоимости, восстановление `State.Flags` только если `InstalledDef != null && State != null` (флаги никогда не пишутся в пустой слот), outcome Failed.
- **После извлечения**: стоимость остаётся потраченной, деталь осуждена — catch **завершает** очистку (дочерние через `EjectOrphanedParts`, если не успели; уничтожение детали, если не успели; снятие IsDestroyed пустого слота) и сообщает Failed. Повторное уничтожение защищено `spawnedPart.IsActive`.
- Аналогичная схема в `WeldedCoreProcedure`, кроме уничтожения — ядро не уничтожается ни в какой ветке.
- Vanilla-вызов `FinalizeProcedure` обёрнут в try/catch (AfterTickGrid:417-428) — исключение в Prefix не ломает игру; здесь исключения перехватываются раньше, с гарантированной очисткой.

## 5. Расчёт стоимости (контроль ТЗ)

Рецепт `Core/Config/Craftable/AdvancedRobotics/Orbotron01.json`: TitaniumPlate 3, Gears 10, LeadPlate 3, SiliconWafer 3, Transistor 10, Microchip 8, CopperWire 5.

| Материал | 25% (Ceiling) | 50% (Ceiling) |
|---|---|---|
| TitaniumPlate | 0.75 → **1** | 1.5 → **2** |
| Gears | 2.5 → **3** | 10·0.5 → **5** |
| LeadPlate | 0.75 → **1** | 1.5 → **2** |
| SiliconWafer | 0.75 → **1** | 1.5 → **2** |
| Transistor | 2.5 → **3** | 10·0.5 → **5** |
| Microchip | 8·0.25 → **2** | 8·0.5 → **4** |
| CopperWire | 1.25 → **2** | 2.5 → **3** |

Совпадает с контрольными значениями ТЗ (25%: Ti1/Gears3/Lead1/Silicon1/Trans3/Chip2/Copper2; 50%: 2/5/2/2/5/4/3). Значения вычисляются кодом, не захардкожены — при изменении рецепта стоимость следует за ним автоматически.

## 6. Изменённые файлы

**OrbotronSlotRepairMod**: `Code/SlotRepairMod.cs` (ID 10; исключение Core в предикате; класс `WeldedRecoveryCost` с транзакцией и откатом; `WeldedPartSpeedPatch` на AfterTickGrid; `RemoveWeldedProcedure` переписана — деструктивная версия), `Translations/English.csv` + `Russian.csv` (+ключ `orbotron.slotrepair.weldedCostMissing`), `ModInfo.json` (0.2.0), `README.md`, `Libraries/OrbotronSlotRepairMod.dll` (обновлён), новый отчёт.

**FriendlyRobotCoreExtractionMod**: `Code/FriendlyCoreExtractionMod.cs` (константы + предикаты; `WeldedCoreRecovery.ExtractionInProgress`; копия `WeldedRecoveryCost`; OrderPatch/ChoicePatch/FinalizePatch — раздельная валидация; `WeldedCoreProcedure`; расширение двух защитных патчей; `WeldedCoreSpeedPatch` на AfterTickGrid), `ModInfo.json` (0.2.0), `README.md`, `Libraries/FriendlyRobotCoreExtractionMod.dll` (добавлен в трекинг — как у остальных модов).

**Репозиторий**: `.gitignore` (новый: `.vscode/obj/`, `.vscode/bin/`, `*.pdb`); сняты с трекинга `.vscode/obj/**` обоих модов и `Libraries/*.pdb` (DisasemblerEquipment + OrbotronSlotRepairMod) — по ТЗ §8; DLL и `.vscode/mod.csproj` остаются в репо.

Дублирование `WeldedRecoveryCost` в оба мода — сознательное: моды собираются и распространяются независимо (та же схема, что у уже дублированной `CustomSurgeryGoalFactory`).

## 7. Сборка

```
dotnet build OrbotronSlotRepairMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
dotnet build FriendlyRobotCoreExtractionMod/.vscode/mod.csproj -p:StardeusManagedPath="D:\Games\Stardeus v0.15.11b\Stardeus_Data\Managed"
```

- OrbotronSlotRepairMod: **0 ошибок**, 5 предупреждений — известные MSB3277 (конфликты версий Microsoft.CodeAnalysis / Game.dll), не новые.
- FriendlyRobotCoreExtractionMod: **0 ошибок**, 5 предупреждений — те же MSB3277.

## 8. Проверки (статические, без запуска игры)

Выполнено:

1. ✅ Оба проекта собираются против локальных Managed DLL 0.15.11b (0 ошибок каждый).
2. ✅ Конфликт ID устранён: SafeCore=9, RemoveWelded=10; все перехватчики SlotRepair обновлены (проверка grep-ом остаточных ссылок на 9 в контексте RemoveWelded).
3. ✅ Единственное место инкремента прогресса — AfterTickGrid:410 (grep `opProgress`) — патч скорости покрывает все пути входа (LoadPatient, TryContinueSurgery, восстановление из сейва).
4. ✅ Списание одноразовое: транзакция выполняется один раз в финализации; `FinalizeProcedure` вызывается однократно при opProgress>=1; неудача извлечения → откат; повторных списаний нет.
5. ✅ Уничтожается только целевая деталь: `S.Objs.Destroy(spawnedPart, true)` только для объекта, созданного `TryRemovePart` из целевого слота; дочерние — штатный `EjectOrphanedParts`.
6. ✅ Core не уничтожается: исключён в предикате SlotRepair; в FriendlyCore нет ни одного вызова Destroy; ветка исключения ядра только восстанавливает флаги.
7. ✅ Флаги восстанавливаются: все ветки неудачи/исключения до извлечения; после извлечения флаги не пишутся в пустой слот.
8. ✅ Repair Damaged Slot (тип 8): код ветки 8 не изменялся (дифф — только добавление ветки 10 в dispatcher и новых классов).
9. ✅ Обычный Safe Core: plain-ветки OrderPatch/ChoicePatch/FinalizePatch сохраняют прежние условия; множитель скорости к незаваренному ядру не применяется (проверка IsWeldedOrbotronCore в тике).
10. ✅ Стоимость совпадает с контрольными значениями (§5).

⏳ Требуют запуска игры (чек-листы README обоих модов; сводка в §9).

## 9. Игровой чек-лист (сводный, для владельца)

SlotRepair (README, пункты 1-15): кнопки/исследования, разрушение вместо eject, ×2 времени, списание 25% единожды при выполнении, отказ при нехватке без изменений слота, восстановление слота под установку, отсутствие кнопки для welded Core, никаких изменений для чужих рас и типа 8.

FriendlyCore (README, пункты 1-13): welded ядро орботрона — оба исследования, ×4 времени, списание 50%, ядро на выходе с Mind/состоянием, слот переиспользуем, отказ при нехватке без изменений, отсутствие конкурирующих кнопок.

Совместное: обычный Safe Core (незаваренный) — прежние поведение/скорость/без стоимости; Repair Damaged Slot — прежний.

## 10. Непроверенное / риски

- **Игровой прогон не выполнялся** — все проверки выше статические; игровые заявления не делаются.
- `.T()` для модовых ключей из C# использовалось и в 0.1.2 (в игре владельцем ещё не подтверждено) — новый ключ `weldedCostMissing` использует тот же механизм.
- Откат стоимости через `Store(type, null, amt, null)`: если хранилище переполнится между Take и откатом, остаток логируется и теряется (единственный доступный способ открата; вероятность пренебрежима — один тик).
- `WeldedCoreSpeedPatch` резолвит слот каждый тик (рефлексия + TryGetSlot) — только пока opType == 9; накладные расходы ничтожны, но отмечены для ревью.
- Если vanilla когда-нибудь передаст в `TryRemovePart` литеральный `Remove` вместо поля компонента, страховочные ветки с `WeldedCoreExtractionActive` обеспечат ту же защиту (основной путь в текущей ванили — поле компонента).
- Артефакты: пользовательский коммит `cfeae1f` добавил obj/PDB сознательно; по ТЗ §8 они сняты с трекинга при сохранении DLL — при несогласии восстановить `git checkout <sha> -- <paths>`.
