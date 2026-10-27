# Developer Guide

Практическое руководство для поддержки Hard Multiplayer в VS Code. Здесь описано, где
находится логика, какие функции менять и как проверять изменения. Формат сообщений вынесен в
[`PROTOCOL_GUIDE.md`](PROTOCOL_GUIDE.md).

## 1. Карта проекта

| Путь | Что внутри | Когда сюда идти |
| --- | --- | --- |
| `mod/Plugin.cs` | BepInEx-плагин, конфиг, запуск, `Tick()` | Настройки, запуск/остановка мода |
| `mod/Patches.cs` | Harmony postfix на `PlayerRoot.Update` | Если мод перестал тикать |
| `mod/GhostDirector.cs` | Главный цикл, команды, энергия, снапшоты, кадры | Сетевое поведение мода |
| `mod/GameBridge.cs` | Камеры, `GetAim`, PNG, способности, голограммы, спавн | Игровые действия и стрим |
| `mod/RelayClient.cs` | Фоновый WebSocket и очереди | Реконнект, отправка/приём JSON |
| `relay/src/index.ts` | HTTP и WebSocket-сервер | Порт, handshake, `/health` |
| `relay/src/rooms.ts` | Комнаты, проверки, кэш, пересылка | Валидация и маршрутизация |
| `relay/src/static.ts` | Раздача `ghost-app/dist` | 404/SPA/статика |
| `ghost-app/src/main.ts` | Связывание Store, World, Net, UI, Stream | Точка входа браузера |
| `ghost-app/src/world.ts` | Ввод, полёт, камера, aim fallback, голограммы | Движение и плейсхолдеры |
| `ghost-app/src/net.ts` | WebSocket-клиент, реконнект, отправка | Сетевые сообщения браузера |
| `ghost-app/src/state.ts` | Snapshot, энергия, кулдауны, `serverAim` | Состояние UI |
| `ghost-app/src/stream.ts` | PNG-кадры ghost/PiP | Живое видео |
| `ghost-app/src/ui.ts` | Лобби, HUD, журнал, карточки | Интерфейс |
| `shared/ts/protocol.ts` | Источник истины протокола | Любое изменение JSON |
| `shared/csharp/Protocol.cs` | C#-зеркало DTO | Синхронизация с TS |
| `tools/mock-game/src/index.ts` | Фальшивая игра | Разработка без VR |

## 2. Общая модель

1. **Hard Bullet** — Unity 6.5 IL2CPP. Мод не создаёт собственные `MonoBehaviour`, потому что
   BepInEx ClassInjector падает. Вместо этого `Patches.cs` ставит postfix на
   `PlayerRoot.Update`, который вызывает `Plugin.Tick()` → `GhostDirector.Tick()`.
2. **`GhostDirector.Tick()`** разбирает входящие сообщения, обновляет энергию, эффекты,
   отправляет снапшоты и кадры.
3. **`GameBridge`** — единственное место, где мод трогает игровые Unity-объекты. Все методы
   вызываются с главного Unity-потока.
4. **Relay** не знает Unity. Он принимает JSON, проверяет роли/размеры/энергию/кулдауны,
   кэширует `map` и `snapshot`, пересылает всё остальное.
5. **Браузер** не является симуляцией мира. Живой PNG-поток — это настоящая картинка игры.
   three.js-сцена используется только как слой голограмм поверх видео (и как fallback для
   `mock-game`).

## 3. Браузер: движение и камера

### 3.1. Файлы

- `ghost-app/src/world.ts` — вся логика полёта, камеры, ввода и голограмм.
- `ghost-app/src/main.ts` — создаёт `World`, отправляет камеру по таймеру, вызывает `cast()`.
- `ghost-app/src/net.ts` — `sendCamera()`, `sendPreview()`, `sendCmd()`.
- `ghost-app/index.html` — `#view`, `#view-canvas`, `#stream-canvas`, `#lock-hint`.
- `ghost-app/src/styles.css` — pointer-events и z-index слоёв.

### 3.2. Ввод

| Функция / место | Что делает |
| --- | --- |
| `World.bindInput()` (`world.ts`) | Навешивает обработчики `mousedown`, `mousemove`, `keydown`, `keyup`, pointer lock |
| `World.requestLock()` | Запрашивает Pointer Lock у контейнера `#view`, а не у прозрачного canvas |
| `pointerlockchange` | Обновляет `this.locked` и вызывает `onLockChange` |
| `pointerlockerror` | Сбрасывает `locked`/`dragging`; камера остаётся доступна drag-режимом |
| `document.mousemove` | При `locked` или `dragging`: `yaw += movementX * MOUSE_SENSITIVITY`, `pitch -= movementY * MOUSE_SENSITIVITY` |
| `window.keydown` | Добавляет клавишу в `this.keys`, если `canControl()` и фокус не в input |
| `window.keyup` | Удаляет клавишу из `this.keys` |
| `window.blur` | Очищает клавиши и `dragging` |

Константы в начале `world.ts`:

| Константа | Значение | Смысл |
| --- | ---: | --- |
| `WALK_SPEED` | 7 | Базовая скорость полёта |
| `SPRINT_MULTIPLIER` | 2 | Множитель `Shift` |
| `VERTICAL_SPEED` | 5 | Скорость `Space`/`C` |
| `MOUSE_SENSITIVITY` | 0.0022 | Чувствительность мыши |
| `AIM_INTERVAL_MS` | 80 | Частота локального fallback-рейкаста |
| `FLOOR_MARGIN` | 0.45 | Минимальная высота над полом |
| `CEILING_ABOVE_FLOOR` | 18 | Верхний предел по Y |

Оси движения:

- `World.tick()` сначала ставит камеру в `ghostPos`, выставляет rotation
  `(pitch, yaw + Math.PI, 0)` и вызывает `updateMatrixWorld()`.
- `World.move(dt)` берёт `forward` через `camera.getWorldDirection()` и `right` через
  `camera.matrixWorld` (column 0), обнуляет Y и нормализует.
- Поэтому `W/S` идут по взгляду, `A/D` — вправо/влево относительно камеры, а не глобальных осей.
- `shift` включает ускорение; `Space`/`C` — вертикаль.
- `clampGhost()` ограничивает только Y; X/Z не ограничиваются, чтобы призрак не упирался в
  устаревшие границы скана карты.

Отправка камеры:

- `main.ts`, `window.setInterval` (около строки 301): раз в ~90 мс вызывает
  `world.getTransform()` и `net.sendCamera(pos, yaw, pitch)`.
- `World.getTransform()` возвращает `{ pos, yaw, pitch }`.
- `Net.sendCamera()` формирует `camera` и отправляет в relay, либо кладёт в `pendingCamera`,
  пока нет соединения.

Если камера не вращается:

1. Проверь, что клик/кнопка «НАЧАТЬ УПРАВЛЕНИЕ» вызывает `World.requestLock()`.
2. Проверь `document.pointerLockElement` в DevTools. В iframe/предпросмотре Pointer Lock может
   быть запрещён браузером — тогда работает drag-fallback (зажать ЛКМ и вести мышь).
3. Проверь, что `#view` не перекрыт элементом с `pointer-events: auto` (`.map-top`,
   `.lock-hint`, кнопки).
4. Проверь `this.locked`/`this.dragging` в `window.__hm.world.getDebug()`.

## 4. Браузер: прицел, голограммы и спавн

### 4.1. Два источника прицела

| Источник | Где | Когда используется |
| --- | --- | --- |
| Серверный `snapshot.aim` | `GameBridge.GetAim()` → `GhostDirector.SendSnapshot()` | Основной режим v3 |
| Локальный three.js-рейкаст | `World.raycastAim()` | Fallback для mock-game и старых снапшотов |

`Store.setSnapshot()` (`state.ts`) при наличии `snapshot.aim` заполняет `store.aim` и ставит
`store.serverAim = true`. `main.ts` `currentAim()` возвращает `store.aim`, если `serverAim`
включён, иначе — `world.getAim()`.

### 4.2. Голограмма в браузере

- `World.setPreviewOnly(true)` вызывается из `main.ts`. Он скрывает `mapGroup`/`entityGroup`,
  убирает background/fog и оставляет прозрачный canvas только для `previewGroup`.
- `World.updatePreview()`:
  - берёт `store.aim`, если `store.serverAim`, иначе локальный `this.aim`;
  - проверяет `PREVIEW_ABILITIES`, `aim.valid`, `status === "online"`, кулдаун и `canControl()`;
  - вызывает `buildPreview(ability, enemyKind)` при смене способности/типа;
  - ставит `previewGroup.position` в `aim.pos`, а `groundY` — в `aim.groundY`;
  - для бочки поворачивает группу по `snapshot.ghost.yaw`.
- `World.buildPreview()` создаёт:
  - кольцо на полу;
  - капсулу для врага;
  - цилиндр + стрелку для бочки;
  - ромб для телекинеза/полтергейста.
- `World.hidePreview()` вызывается после каста.
- `#view-canvas` имеет `opacity: 1`, `pointer-events: none`, `z-index: 1`; ввод идёт через
  `#view`. `#stream-canvas` лежит ниже, PiP и HUD — выше.

### 4.3. Голограмма в мире игры

- `GhostDirector.ProcessInbound()` принимает `preview`.
- Если способность на кулдауне — `GameBridge.ClearPreview()`.
- Иначе `GameBridge.SetPreview(preview)`.
- `GameBridge.SetPreview()` **игнорирует `preview.pos`** и вызывает `GetAim()`; строит
  голограмму в реальной точке попадания.
- `GameBridge.BuildPreview()` создаёт `HardMultiplayer_Preview` из примитивов;
  `UpdatePreviewTransform()` ставит его в `_previewPos`.
- Через `PreviewLifetime` (1.6 с) без нового preview голограмма гаснет.

### 4.4. Серверный рейкаст

`GameBridge.GetAim()`:

1. `EnsureGhostCamera()` и `ApplyGhostCameraTransform()`.
2. `Physics.Raycast` из позиции камеры по `transform.forward`, дистанция 120 м, слой `~0`,
   `QueryTriggerInteraction.Ignore`.
3. Если попадания нет: `Valid=false`, точка = origin + forward * 25.
4. Если попадание есть:
   - `hit.point`;
   - если `abs(hit.normal.y) < 0.65` (стена/труба), точка сдвигается на
     `WallSpawnOffset` = 0.55 м по нормали;
   - `Valid=true`, `Distance=hit.distance`;
   - если коллайдер принадлежит `EnemyRoot`, заполняются `targetId` и `kind`.

Именно `aim.pos` используют:
- браузерная голограмма (`World.updatePreview`);
- `GhostDirector.ResolveCommandPosition`;
- `GameBridge.SetPreview`;
- `GameBridge.SpawnEnemy` / `ThrowBarrel` / `Telekinesis` / `Poltergeist`.

### 4.5. Спавн и подтверждение

`main.ts` `cast()`:

- берёт `currentAim()`;
- для `point`/`entity` требует `aim.valid`;
- кладёт `args.x/y/z` из текущего aim;
- для спавна добавляет `args.kind` (`store.enemyKind`);
- отправляет `cmd` через `net.sendCmd()`;
- сразу скрывает локальную голограмму и `sendPreview(false)`.

`GhostDirector.HandleCommand()`:

- проверяет способность, кулдаун и энергию;
- вызывает `_game.GetAim()` заново;
- `ResolveCommandPosition(aim, args)`:
  - если `aim.Valid=false` — fallback `ResolvePosition(args)`;
  - если браузер прислал `x/y/z` и они в пределах 2 м от серверного `aim.Pos` — берёт их;
  - иначе — серверный `aim.Pos`.
- вызывает игровое действие;
- при успехе списывает энергию, ставит кулдаун и отправляет `ack`.

`GameBridge.SpawnEnemy()`:

- `EnemyFactory.Factory.GetProduct(pos, rotation, 1f, false, true)`;
- `instantSpawn=false` нужен для нормальной инициализации `EnemyProduct`;
- `PendingSkin` ждёт `IsReadyForSetup`/`IsReadyForUse` и вызывает `ApplyEnemySkin()`;
- `ApplyEnemySkin()` ищет `EnemySetup`, получает скин, пытается собрать `EnemyData` и вызвать
  `EnemyRoot.InjectParameters`;
- `ActivateEnemyAI()` пытается назначить FSM-граф и запустить его.

### 4.6. Если плейсхолдер «улетает» или спавн не там

Проверяй по порядку:

1. `store.serverAim` действительно `true`? Если нет, используется локальный рейкаст, который
   может расходиться с реальной сценой.
2. `store.aim.valid` и `store.aim.x/y/z` в DevTools. Сравни с `snapshot.aim`.
3. `World.updatePreview()` ставит `previewGroup.position` из `aim.groundY`, а не из `aim.y`.
   Если `groundY` странный — смотри `Store.setSnapshot()`; там `groundY = snapshot.aim.pos.y`.
4. `GameBridge.GetAim()`: проверь `WallSpawnOffset` и нормаль. Для пола сдвиг не применяется;
   для вертикальной стены — 0.55 м.
5. `Canvas`/renderer: `setPreviewOnly(true)` должен скрывать `mapGroup` и `entityGroup`;
   `#view-canvas` должен быть прозрачным и не перекрывать ввод.
6. Для спавна: проверь `ResolveCommandPosition` — если точка браузера ушла дальше 2 м от
   серверного aim, мод использует свой aim.
7. Если голограмма видна в браузере, но не в игре — смотри `GameBridge.SetPreview()` и
   `BuildPreview()`; `preview.pos` мод игнорирует.

## 5. VR-камера и стрим (C#)

### 5.1. Камеры

| Метод | Что создаёт | Параметры |
| --- | --- | --- |
| `GameBridge.EnsureGhostCamera()` | `HardMultiplayer_GhostCamera` | FOV 75, near 0.05, far 300, depth -100, HDR/MSAA off, culling mask `~(1 << 31)` |
| `GameBridge.EnsurePlayerCamera()` | `HardMultiplayer_PlayerCamera` | FOV/near/far копируются из `Camera.main`; depth -101, culling `~0` |

- Слой 31 зарезервирован под манифестацию. Камера призрака его не видит, чтобы не смотреть
  изнутри собственного тела.
- `GameBridge.ApplyGhostCameraTransform()` ставит камеру в `_ghostPos` и rotation
  `Quaternion.Euler(-_ghostPitch, _ghostYaw, 0)`.
- `GameBridge.SetGhostCamera(pos, yaw, pitch)` вызывается из `GhostDirector` при `camera`.
- `GameBridge.ResetGhostCamera()` вызывается при смене сцены и уничтожает камеры/RT/текстуры.

### 5.2. Захват кадра

| Метод | Что делает |
| --- | --- |
| `CaptureGhostFrame()` | Применяет позу призрака, вызывает `Capture`, возвращает `FrameMsg` с `stream="ghost"` |
| `CapturePlayerFrame()` | Берёт позицию/rotation из `Camera.main` (fallback — `PlayerRoot.PlayerHead`), копирует FOV/near/far, рендерит |
| `Capture()` | `camera.Render()` → `ReadPixels` → `EncodePng` → base64 |
| `EncodePng()` | `GetPixels32`, переворот строк, RGB24, `ZLibStream`, PNG-чанки, CRC32 |

`ImageConversion.EncodeToJPG` в этой IL2CPP-сборке ломается на
`BlittableArrayWrapper.Unmarshal`, поэтому JPEG не используется. Не заменяй PNG обратно на
`EncodeToJPG` без проверки.

`FrameMsg` всегда `format="png"` (в C# default), размеры — из полей `_streamWidth/Height` и
`_playerWidth/Height`.

### 5.3. Частота и разрешение

Планировщик — `GhostDirector.UpdateStreams(now)`:

- если `_plugin.StreamEnabled.Value == false` — выход;
- если у игры ещё нет игрока (`TryGetPlayer`) — кадры не отправляются;
- ghost: не чаще `1 / GhostHz`;
- player: не чаще `1 / PlayerHz`;
- каждый кадр уходит через `_relay.Send(frame)`.

Конфиг (`mod/Plugin.cs`, секция `[Streaming]`):

| Ключ | Default | Клэмп/смысл |
| --- | ---: | --- |
| `Enabled` | true | Выключает оба потока |
| `GhostHz` | 6 | 1–30 |
| `PlayerHz` | 3 | 1–30 |
| `GhostWidth` | 480 | 160–1280, клэмпится в `GameBridge` |
| `GhostHeight` | 270 | 90–720 |
| `PlayerWidth` | 320 | 160–960 |
| `PlayerHeight` | 180 | 90–540 |
| `PngCompression` | 30 | ≤40 → `CompressionLevel.Fastest`, иначе `Optimal` |

Важно: `RenderTexture` и `Texture2D` создаются один раз в `EnsureGhostCamera`/
`EnsurePlayerCamera`. После изменения разрешения/размера нужно перезапустить игру, а не только
переподключиться.

### 5.4. Производительность

- PNG без потерь дороже JPEG по CPU/размеру; на 480×270 @ 6 Гц обычно приемлемо.
- Если VR лагает: уменьши `GhostHz` до 4–5, `GhostWidth/Height` до 400×225 или
  `PngCompression` до 20–30.
- Если картинка рвётся по сети: уменьши разрешение/частоту; relay не кэширует кадры.
- Лимит relay `MAX_FRAME_DATA = 3_000_000` base64-символов, но WebSocket `maxPayload = 2 МБ`.
  Большие кадры могут быть отброшены на уровне транспорта.

## 6. Relay

- `relay/src/index.ts`: HTTP-сервер, `/health`, `/api/rooms/:code`, WebSocket `/ws`, статика.
- `relay/src/rooms.ts`: `Room`, `RoomManager`, `handleRaw`, `handleCmd`, `handlePreview`,
  `handleCamera`, `handleSnapshot`, `handleChat`, `sanitizeArgs`, `parseHello`.
- `relay/src/static.ts`: раздача `ghost-app/dist`; SPA fallback.
- Комната: 1 game + до 2 ghost. Пустая живёт `ROOM_TTL_MINUTES` (15 по умолчанию).
- Relay кэширует только `lastMap` и `lastSnapshot`; кадры не кэширует.

Проверки relay:

- `PROTOCOL_VERSION === 3`;
- роль: `cmd`, `camera`, `preview` — только ghost;
- `snapshot`, `map`, `event`, `frame`, `ack`, `toast` — только game;
- энергия и кулдаун — по последнему снапшоту, с допуском;
- `frame.data` — 1..3 000 000 символов;
- rate limit 80/с, burst 160;
- числовые аргументы клэмпятся в ±10 000, текст очищается.

## 7. Синхронизация протокола

Порядок изменения:

1. `shared/ts/protocol.ts` — типы, `PROTOCOL_VERSION`, способности.
2. `shared/csharp/Protocol.cs` — зеркало DTO.
3. `relay/src/rooms.ts` — если нужна проверка/маршрутизация.
4. `mod/GhostDirector.cs` / `mod/GameBridge.cs` — обработка.
5. `ghost-app/src/net.ts` / `state.ts` / `main.ts` — браузер.
6. `docs/PROTOCOL_GUIDE.md` — обязательно обновить.

Не меняй только одну сторону. Версия протокола — целое число; несовпадение закрывает
соединение с `protocol_mismatch`.

## 8. Сборка, запуск и перезапуск

### 8.1. Команды

| Задача | Команда |
| --- | --- |
| Установить зависимости | `npm install` |
| Собрать браузер + проверить relay | `npm run build` |
| Typecheck | `npm run typecheck` |
| Typecheck mock | `npm --workspace mock-game run typecheck` |
| Собрать мод | `dotnet build mod/HardMultiplayer.csproj -c Release` |
| Установить мод скриптом | `powershell -ExecutionPolicy Bypass -File tools/scripts/install-mod.ps1 -GameDir "..."` |
| Relay dev | `npm run dev:relay` |
| Relay prod | `npm start` |
| Ghost dev (Vite) | `npm run dev:ghost` |
| Mock game | `npm run dev:mock -- --room=TEST` |

### 8.2. Мод

- Путь к игре: `HARDBULLET_DIR` или `-p:GameDir=...`.
- После сборки `HardMultiplayer.dll` копируется в `BepInEx/plugins`.
- **Останови Hard Bullet перед сборкой**, иначе файл DLL заблокирован.
- Логи: `BepInEx/LogOutput.log`, `BepInEx/ErrorLog.log`, `Player.log` в
  `%USERPROFILE%\AppData\LocalLow\GexagonVR\Hard Bullet\`.
- После изменения C#: остановить игру → `dotnet build` → запустить игру.
- После изменения только конфига: можно перезапустить игру (плагин читает конфиг при загрузке).

### 8.3. Relay

- `npm run dev:relay` — `tsx watch`, сам перезапускается при изменении `relay/src` и
  импортируемых файлов.
- `npm start` — без watch; после правок нужно остановить и запустить снова.
- Проверка: `http://127.0.0.1:8080/health`, `http://127.0.0.1:8080/api/rooms/TEST`.
- При рестарте relay WebSocket-клиенты переподключаются сами (мод и браузер).

### 8.4. Браузер

- Production: `npm run build`, затем открой `http://127.0.0.1:8080/`.
- Dev: `npm run dev:ghost`, открой `http://127.0.0.1:5173/?room=TEST`; Vite проксирует
  `/ws`, `/api`, `/health` на `8080`.
- После изменения `ghost-app/src` production-сборку нужно пересобрать (`npm run build`).

### 8.5. Полный порядок запуска

1. `npm run build` (если менялся браузер/relay).
2. `npm start` или `npm run dev:relay`.
3. `dotnet build ...` (игра должна быть закрыта).
4. Запустить Hard Bullet.
5. Открыть браузер, комнату `TEST`.
6. Проверить `BepInEx/LogOutput.log`: `GhostDirector готов`, `Relay подключён`,
   `Камера призрака создана`, `Карта отправлена`.

## 9. Отладка

### 9.1. Браузер

В консоли доступен `window.__hm`:

| Поле | Что смотреть |
| --- | --- |
| `__hm.store` | `status`, `snapshot`, `aim`, `serverAim`, `selected`, `logs` |
| `__hm.world` | `getDebug()` — pos/yaw/pitch/keys/locked; `getTransform()`, `getAim()` |
| `__hm.net` | `connected`, отправка команд/камеры |
| `__hm.stream` | `hasGhostFrame`, `hasPlayerFrame` |

Типовые проверки:

- нет видео: `__hm.stream.hasGhostFrame`; если `false` — смотри BepInEx `Capture failed`,
  `Streaming/Enabled`, `Камера призрака создана`;
- нет прицела: `__hm.store.serverAim` и `__hm.store.aim.valid`;
- камера не вращается: `__hm.world.getDebug().locked` и `document.pointerLockElement`;
- голограмма не там: `__hm.store.aim` vs `__hm.world.previewGroup.position.toArray()`;
- команда не проходит: `__hm.store.logs`, тосты, `ack.error`.

### 9.2. Мод

Ищи в `LogOutput.log`:

- `GhostDirector готов` — `Tick` создан;
- `Relay подключён` — WebSocket открыт;
- `Карта отправлена: сцена ...` — скан сцены;
- `Камера призрака создана: 480x270` — RT/текстура;
- `Capture failed` — PNG/камера;
- `EnemyFactory.GetProduct не сработал` — спавн вне боевой сцены/фабрика не готова;
- `AI-шаблон ...` / `AI врага: ...` — диагностика FSM;
- `Не удалось назначить скин` — нет `EnemyProduct`/`SkinsChanger`/`EnemySetup`.

### 9.3. Relay

- `GET /health` — комнаты/пиры/uptime;
- `GET /api/rooms/TEST` — есть ли game/ghost;
- логи `[ws]` — join/leave, `[room]` — команды;
- если `room_full` — в комнате уже есть игра/два призрака; смени код или закрой mock.

## 10. Известные ограничения

### AI спавненных врагов

Текущее состояние:

- `EnemyFactory.GetProduct(... false, true)` вызывается;
- `PendingSkin` ждёт инициализации и вызывает `ApplyEnemySkin`;
- `ApplyEnemySkin` получает скин и пытается собрать `EnemyData` с FSM-графом из
  `EnemySpawner`/`Resources.FindObjectsOfTypeAll<FSM>()`;
- `ActivateEnemyAI` назначает граф, `StartBehaviour`, `primeNode`, `EnterState`.

Но в реальной `Action PC` лог показывает, что после назначения runtime-графа
`allNodes.Count` может становиться 0, `currentState` пустой, и враг стоит. Это **не решено**.
Не добавляй костыли с прямым движением `Transform`/`Rigidbody` без проверки: они конфликтуют
с `PuppetMaster`/физикой.

Следующий правильный шаг — воспроизвести штатный путь `EnemySpawner`/`EnemySpawnerFromGenerator`:
получить `EnemyData` из игрового спавнера, вызвать его `Spawn`/`InjectParameters` и проверить,
что runtime-граф содержит узлы и входит в состояние. См. также
[`REVERSE-ENGINEERING.md`](REVERSE-ENGINEERING.md).

### Прочее

- Тип врага (`grunt`/`runner`/`shooter`/`heavy`) пока выбирает скин/метку, но не отдельный
  prefab.
- `fuse` бочки не управляет задержкой; используется штатное поведение `ExplodingBarrel`.
- Манифестация — примитивный гуманоид, не скелетная модель.
- В `Intro PC` фабрика врагов может быть не инициализирована — спавн проверяй в `Action PC`.

## 11. Чек-лист безопасной правки

1. Сначала прочитай `shared/ts/protocol.ts` и `docs/PROTOCOL_GUIDE.md`.
2. Если меняешь JSON — обнови TS, C#, relay и доки.
3. Если меняешь камеру/стрим — проверь `Ensure*Camera`, `Capture*`, `UpdateStreams`, конфиг.
4. Если меняешь прицел/спавн — проверь `GetAim`, `ResolveCommandPosition`, `SpawnEnemy`,
   `World.updatePreview`, `previewGroup`.
5. Если меняешь ввод — проверь `bindInput`, `requestLock`, `tick`, `move`, `getTransform`.
6. После правок:
   - `npm run build`;
   - `npm --workspace mock-game run typecheck`;
   - `dotnet build` при закрытой игре;
   - быстрый E2E: mock + браузер, затем `Action PC` + VR.
7. Коммить логичными кусками: `fix(browser)`, `feat(mod)`, `docs`, `perf`.
