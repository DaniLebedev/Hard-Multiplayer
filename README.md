# Hard Multiplayer

Асимметричный мультиплеер для **Hard Bullet**: игрок в VR проходит игру как обычно, а второй
человек без копии игры открывает браузер и играет за **призрака**. Призрак летает по реальной
сцене, видит её через настоящую игровую камеру, спавнит врагов, бросает бочки, дёргает
предметы, шумит и на время манифестируется.

В v3 браузер показывает **живой PNG-поток** с камеры призрака внутри игры. В правом нижнем
углу идёт PiP с камеры от первого лица VR-игрока. Прицел, голограммы и точка спавна считаются
модом по реальным коллайдерам сцены, а не по приблизительной карте.

Перед применением способности VR-игрок видит в мире голограмму намерения: где появится враг,
куда полетит бочка, что дёрнет телекинез. Это даёт игроку шанс среагировать.

## Компоненты

| Часть | Где работает | Основные файлы | Ответственность |
| --- | --- | --- | --- |
| **Мод** | В Hard Bullet, BepInEx 6 IL2CPP | `mod/Plugin.cs`, `mod/Patches.cs`, `mod/GhostDirector.cs`, `mod/GameBridge.cs`, `mod/RelayClient.cs` | Камеры, прицел, энергия, кулдауны, игровые действия, голограммы, PNG-кадры, снапшоты |
| **Relay** | Node.js на любом хосте | `relay/src/index.ts`, `relay/src/rooms.ts`, `relay/src/static.ts` | Комнаты, WebSocket-мост, проверки, кэш карты/снапшота, раздача браузерного клиента |
| **Клиент призрака** | Браузер друга | `ghost-app/src/main.ts`, `world.ts`, `net.ts`, `state.ts`, `stream.ts`, `ui.ts` | Живое видео, PiP игрока, ввод, голограммы, HUD, звук |
| **Общий протокол** | TS + C# | `shared/ts/protocol.ts`, `shared/csharp/Protocol.cs` | Единые DTO и версия протокола |

Другой человек **не должен владеть Hard Bullet и не должен устанавливать мод**. Ему нужен только
браузер и код комнаты.

## Архитектура

```
┌──────────────────────────────────────────────────────────────────────────────┐
│                         Компьютер VR-игрока                                 │
│                                                                              │
│  Hard Bullet (Unity 6.5, IL2CPP)                                             │
│  ┌────────────────────────────────────────────────────────────────────────┐  │
│  │ BepInEx 6                                                              │  │
│  │  └─ HardMultiplayer.dll                                                │  │
│  │      ├─ Plugin.cs        конфиг, запуск, Harmony, Tick()               │  │
│  │      ├─ Patches.cs       postfix на PlayerRoot.Update                  │  │
│  │      ├─ RelayClient.cs   исходящий WebSocket + очереди                 │  │
│  │      ├─ GhostDirector.cs команды, энергия, снапшоты, кадры             │  │
│  │      └─ GameBridge.cs    камеры, GetAim, PNG, способности, голограммы  │  │
│  └────────────────────────────────────────────────────────────────────────┘  │
│                                      │ ws:// или wss://                      │
└──────────────────────────────────────┼───────────────────────────────────────┘
                                       │ JSON: snapshot, map, event, frame,
                                       │ ack, toast, ping
                                       ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                         Relay (Node.js + ws)                                 │
│                                                                              │
│  HTTP :8080                                                                  │
│   ├─ /                 ghost-app/dist (статика + SPA fallback)               │
│   ├─ /health           статус relay                                          │
│   └─ /api/rooms/:code  есть ли игра/призраки в комнате                       │
│                                                                              │
│  WebSocket /ws                                                               │
│   ├─ handshake и проверка PROTOCOL_VERSION                                   │
│   ├─ комнаты: 1 game + до 2 ghost                                            │
│   ├─ мягкая проверка энергии/кулдаунов и санитайзинг аргументов              │
│   ├─ пересылка frame без кэширования                                         │
│   └─ кэш последней map и snapshot для опоздавших                             │
└──────────────────────────────────────┬───────────────────────────────────────┘
                                       │ WebSocket + HTTP
                                       ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                         Браузер друга (ghost-app)                            │
│                                                                              │
│  Vite + TypeScript + Canvas + three.js (только слой голограмм)               │
│   ├─ net.ts        WebSocket, reconnect, отправка cmd/camera/preview         │
│   ├─ state.ts      snapshot, энергия, кулдауны, цель, логи                   │
│   ├─ world.ts      ввод, полёт, камера, aim, слой голограмм                  │
│   ├─ stream.ts     приём PNG-кадров и отрисовка ghost/PiP                    │
│   └─ ui.ts         лобби, карточки способностей, журнал, HUD                 │
└──────────────────────────────────────────────────────────────────────────────┘
```

### Кто авторитетен

- **Мод — источник истины.** Энергия, кулдауны, прицел, спавн, урон, бочки и манифестация
  считаются в игре.
- **Relay — транспорт и мягкий валидатор.** Он может отклонить команду по последнему
  снапшоту, но не заменяет игровую логику.
- **Браузер — только ввод и отображение.** Он отправляет позу камеры, намерение и команду,
  но не двигает объекты игры напрямую.
- **Кадры видео идут только game → relay → ghost.** Браузер не может подделать картинку или
  прицел.

### Поток данных

Ниже — основные маршруты сообщений. Полный формат каждого JSON-сообщения описан в
[`docs/PROTOCOL_GUIDE.md`](docs/PROTOCOL_GUIDE.md).

#### 1. Подключение

```
ghost-app                relay                         мод (game)
   │                       │                              │
   │── HTTP GET / ────────►│                              │
   │◄─ index.html + JS ────│                              │
   │                       │◄──── WS /ws ─────────────────│
   │                       │◄──── hello(game, v3) ────────│
   │                       │──── welcome ────────────────►│
   │                       │◄──── map (после скана) ──────│
   │── WS /ws ────────────►│                              │
   │── hello(ghost, v3) ──►│                              │
   │◄─ welcome ────────────│                              │
   │◄─ cached map ─────────│                              │
   │◄─ cached snapshot ────│                              │
   │                       │──── peer joined ────────────►│
```

#### 2. Поза камеры и серверный прицел

```
browser World.getTransform()
   │  camera { pos, yaw, pitch } каждые ~90 мс
   ▼
relay rooms.handleCamera()
   ▼
mod GhostDirector: _cameraPos/_cameraYaw/_cameraPitch
   ▼
GameBridge.SetGhostCamera() → ApplyGhostCameraTransform()
   ▼
GameBridge.GetAim() → Physics.Raycast из камеры
   ▼
snapshot { ghost, aim } каждые ~100 мс
   ▼
browser Store.setSnapshot() → currentAim()/World.updatePreview()
```

Браузерный three.js-рейкаст (`World.raycastAim`) остаётся только как fallback для мок-игры и
старых снапшотов. Если в снапшоте есть `aim`, интерфейс и голограмма используют его
(`store.serverAim = true`).

#### 3. Голограмма намерения

```
browser main.sendPreview() каждые ~100 мс
   ▼
relay rooms.handlePreview()
   ▼
mod GhostDirector: preview → GameBridge.SetPreview()
   ▼
голограмма в мире игры (VR-игрок видит её в сцене)
```

Параллельно браузер рисует свою голограмму в `World.updatePreview()` поверх живого видео.
Она ставится в `snapshot.aim.pos` и нужна другу, чтобы понимать, куда придёт способность.

#### 4. Применение способности

```
browser main.cast()
   ├─ currentAim() → args.x/y/z (точка, которую видит друг)
   ├─ args.kind / power / targetId / duration
   ▼
relay rooms.handleCmd(): роль, энергия, кулдаун, санитайзинг
   ▼
mod GhostDirector.HandleCommand()
   ├─ GetAim() заново
   ├─ ResolveCommandPosition(): координаты браузера принимаются,
   │  только если они в пределах 2 м от серверного aim
   └─ GameBridge.SpawnEnemy / ThrowBarrel / Telekinesis / ...
   ▼
ack { ok, energy, cooldown } + event
   ▼
browser Net.handleAck() / Store
```

#### 5. Видео

```
GameBridge.EnsureGhostCamera()/EnsurePlayerCamera()
   ▼
Camera.Render() → RenderTexture → Texture2D.ReadPixels()
   ▼
EncodePng() → base64
   ▼
FrameMsg { stream, seq, width, height, format: "png", data }
   ▼
RelayClient.Send() → relay rooms.handleRaw("frame")
   ▼
browser Net.onFrame → StreamView.push()
   ▼
canvas #stream-canvas / #player-feed
```

Relay **не кэширует кадры**. Если браузер не успевает декодировать кадр, `StreamView`
пропускает промежуточные кадры, а не строит очередь.

## Быстрый старт

### 1. BepInEx и interop

Hard Bullet работает на Unity 6.5 с metadata v107, поэтому обычная авто-генерация BepInEx не
подходит. Подробности — в [`docs/SETUP.md`](docs/SETUP.md).

```powershell
powershell -ExecutionPolicy Bypass -File tools/scripts/setup-interop.ps1 `
  -GameDir "D:\SteamLibrary\steamapps\common\Hard Bullet\bin"
```

После первого запуска BepInEx **обязательно** выставь в
`BepInEx\config\BepInEx.cfg`:

```ini
[Logging]
UnityLogListening = false
```

Без этого BepInEx 6.0.0-be.791 падает на Unity 6.5 ещё до загрузки плагинов.
`tools/scripts/install-mod.ps1` делает это автоматически.

### 2. Сборка

```powershell
npm install
npm run build
dotnet build mod/HardMultiplayer.csproj -c Release
```

Мод копируется в `BepInEx/plugins` автоматически, если в проекте указан правильный путь к игре.
Путь задаётся `HARDBULLET_DIR` или `-p:GameDir=...`. Альтернатива:
`tools/scripts/install-mod.ps1`.

**Перед `dotnet build` останови Hard Bullet**, иначе DLL заблокирована процессом игры.

### 3. Relay

```powershell
npm start
```

По умолчанию relay слушает `http://0.0.0.0:8080`, WebSocket — `ws://127.0.0.1:8080/ws`,
браузерный клиент — `http://127.0.0.1:8080/`.

### 4. Игра

В `BepInEx/config/hardmultiplayer.ghost.cfg`:

```ini
[Relay]
Url = ws://127.0.0.1:8080/ws
Room = TEST
```

Запусти Hard Bullet. Код комнаты появится в `BepInEx/LogOutput.log` и на несколько секунд
текстом в игре.

### 5. Друг

Друг открывает `http://<адрес-relay>:8080/`, вводит код комнаты и имя.

Для игры через интернет подними relay на VPS или используй Cloudflare Tunnel — см.
[`docs/SETUP.md`](docs/SETUP.md).

## Стриминг и конфиг мода

Секция `[Streaming]` в `BepInEx/config/hardmultiplayer.ghost.cfg`:

```ini
[Streaming]
Enabled = true
GhostHz = 6
PlayerHz = 3
GhostWidth = 480
GhostHeight = 270
PlayerWidth = 320
PlayerHeight = 180
PngCompression = 30
```

- `GhostHz` / `PlayerHz` — частота кадров камер призрака и игрока.
- `GhostWidth` / `GhostHeight` — разрешение камеры призрака (клэмпится в `GameBridge`).
- `PlayerWidth` / `PlayerHeight` — разрешение PiP игрока.
- `PngCompression`: 20–40 — быстрее, 41–95 — меньше размер; PNG без потерь.

Изменение разрешения/частоты применяется после перезапуска игры, потому что `RenderTexture`
и `Texture2D` создаются в `GameBridge.EnsureGhostCamera()` / `EnsurePlayerCamera()` один раз.

## Что уже работает

- [x] Протокол v3 и общие DTO на TypeScript и C#.
- [x] Relay: комнаты, handshake, rate limit, энергия/кулдауны, кэш map/snapshot, preview,
      кадры, статика, `/health`, `/api/rooms/:code`.
- [x] Браузерный клиент: лобби, PNG-поток, PiP, полёт, мышиный обзор, серверный прицел,
      голограммы, пять способностей, энергия/кулдауны, журнал, звук, авто-реконнект.
- [x] Мод: камеры, `GetAim`, PNG-кодирование, спавн со скином, бочки, телекинез, полтергейст,
      манифестация-гуманоид, снапшоты, голограммы в мире.
- [x] Обход краша BepInEx ClassInjector: мод не добавляет собственные MonoBehaviour, а
      тикает из Harmony-патча на `PlayerRoot.Update`.
- [ ] AI спавненных врагов: граф и `EnemyData` назначаются, но FSM не входит в состояние;
      враги могут стоять. Это известное ограничение, см. `docs/DEVELOPER_GUIDE.md`.
- [ ] Полная визуальная проверка в VR на боевой сцене.

## Структура репозитория

```
shared/            протокол: TypeScript + C# DTO
relay/             WebSocket-сервер и раздача ghost-app
ghost-app/         браузерный клиент призрака (Vite + TypeScript + Canvas/three.js)
mod/               BepInEx-мод (C# / .NET 6 / IL2CPP)
tools/mock-game/   фальшивая игра для тестов без VR
tools/scripts/     PowerShell-скрипты сборки и запуска
docs/              архитектура, протокол, гайд разработчика, setup, RE, troubleshooting
```

## Документация

- [`docs/DEVELOPER_GUIDE.md`](docs/DEVELOPER_GUIDE.md) — **основной гайд для поддержки кода**:
  где движение, прицел, спавн, камеры, стрим, сборка и отладка.
- [`docs/PROTOCOL_GUIDE.md`](docs/PROTOCOL_GUIDE.md) — **все JSON-сообщения** между модом,
  relay и браузером.
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) — более подробно о компонентах и решениях.
- [`docs/PROTOCOL.md`](docs/PROTOCOL.md) — краткая историческая версия протокола.
- [`docs/GAMEPLAY.md`](docs/GAMEPLAY.md) — как играть за призрака.
- [`docs/SETUP.md`](docs/SETUP.md) — BepInEx, interop, сборка, хостинг relay.
- [`docs/REVERSE-ENGINEERING.md`](docs/REVERSE-ENGINEERING.md) — Unity 6.5 / metadata v107 и
  найденные игровые API.
- [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md) — диагностика.

## Требования

- Windows 10/11, Steam-версия Hard Bullet.
- VR-шлем (для реальной игры; для разработки клиента хватает мок-игры).
- .NET SDK 10 для Cpp2IL master; для сборки мода достаточно .NET 6+.
- Node.js 20+.
- BepInEx 6.0.0-be.791 Unity.IL2CPP x64 и сгенерированные interop-сборки.
- `UnityLogListening = false` в `BepInEx.cfg`.

## Важно

- Проект не распространяет файлы игры. Interop-сборки генерируются локально и не коммитятся.
- Мод авторитетен: клиент призрака не может напрямую двигать объекты, он только просит игру.
- Relay делает мягкие проверки, но окончательное решение — за модом.
- Голограммы preview не тратят энергию и не создают игровых объектов.
- Кадры видео идут только от игры к браузеру; браузер не может подделать картинку или прицел.
- Не используй мод в соревновательных/античит-режимах, где он запрещён.
