# Protocol Guide

Полное описание JSON-протокола Hard Multiplayer v3: кто кому что отправляет, какие поля
обязательны и что проверяет relay. Этот файл нужно обновлять при **любом** изменении
сетевых сообщений.

Источник истины:

- `shared/ts/protocol.ts` — TypeScript-типы и `PROTOCOL_VERSION`;
- `shared/csharp/Protocol.cs` — C#-зеркало для мода.

Обе стороны должны иметь одинаковую версию. Текущая версия — **3**.

## 1. Транспорт и роли

| Параметр | Значение |
| --- | --- |
| Транспорт | WebSocket, текстовые JSON-фреймы |
| Endpoint | `ws://<host>:8080/ws` или `wss://<host>/ws` |
| HTTP | `http://<host>:8080/` раздаёт `ghost-app/dist` |
| Версия | `3` |
| Роли | `game` (мод) и `ghost` (браузер) |
| Комната | 1 `game` + до 2 `ghost` |
| Handshake | первое сообщение — `hello`, таймаут 10 с |
| Relay WS limit | `maxPayload = 2 МБ`, `perMessageDeflate = false` |
| Relay frame limit | `frame.data` до 3 000 000 символов |
| Rate limit | 80 сообщений/с, burst 160 |
| Ping | WebSocket ping relay каждые 30 с; прикладной `ping`/`pong` — по желанию |

Relay принимает upgrade только по `/ws`. Остальные пути отдают HTTP-статусы или статику.

### 1.1. Направления

| Направление | Сообщения |
| --- | --- |
| browser → relay | `hello`, `cmd`, `camera`, `preview`, `chat`, `ping` |
| relay → game | `welcome`, `cmd`, `camera`, `preview`, `chat`, `pong` |
| game → relay | `hello`, `snapshot`, `map`, `event`, `frame`, `ack`, `toast`, `ping` |
| relay → browser | `welcome`, `snapshot`, `map`, `event`, `frame`, `ack`, `toast`, `peer`, `error`, `chat`, `pong` |

Relay не создаёт игровые сообщения, кроме `welcome`, `peer`, `error`, `pong` и `ack` при
собственной ошибке. `snapshot`, `map`, `event`, `frame`, `toast` и `ack` от игры он пересылает.

## 2. Конверт

У каждого сообщения есть строковое поле `t`. Остальные поля зависят от типа.

```json
{ "t": "ping", "ts": 1760000000000 }
```

В C# JSON сериализуется с `PropertyNamingPolicy = CamelCase`, `null`-поля не пишутся.
В TypeScript имена полей уже camelCase.

## 3. Handshake

```
browser/game                 relay
    │── hello ──────────────►│ проверка t, protocol, room, role, token
    │◄─ welcome ─────────────│ peerId, peers, serverTime
    │◄─ cached map ──────────│ только ghost
    │◄─ cached snapshot ─────│ только ghost
    │◄─ peer(joined) ────────│ остальным участникам
```

### 3.1. `hello`

Отправляет и игра, и браузер первым сообщением.

```json
{
  "t": "hello",
  "protocol": 3,
  "room": "TEST",
  "role": "ghost",
  "name": "Аня"
}
```

| Поле | Тип | Обяз. | Описание |
| --- | --- | --- | --- |
| `protocol` | number | да | Должен быть `3` |
| `room` | string | да | 4–8 символов `A–Z`, `0–9`; верхний регистр |
| `role` | `"game"` \| `"ghost"` | да | Роль |
| `token` | string | нет | Только для `game`, если на relay задан `RELAY_TOKEN` |
| `name` | string | нет | До 24 символов, управляющие символы вырезаются |

Ответы при ошибках: `bad_hello`, `protocol_mismatch`, `bad_room`, `bad_token`, `room_full`,
`handshake_timeout`.

### 3.2. `welcome` (relay → участник)

```json
{
  "t": "welcome",
  "protocol": 3,
  "room": "TEST",
  "peerId": "p_1a2b3c4d",
  "peers": [{ "id": "p_9f8e7d6c", "role": "game", "name": "VR" }],
  "serverTime": 1760000000000
}
```

| Поле | Описание |
| --- | --- |
| `protocol` | Версия relay |
| `room` | Код комнаты |
| `peerId` | ID этого участника |
| `peers` | Остальные участники на момент входа |
| `serverTime` | Unix-время relay, мс |

### 3.3. `peer` (relay → всем)

```json
{ "t": "peer", "event": "joined", "peerId": "p_1a2b3c4d", "role": "ghost", "name": "Аня" }
```

`event` — `joined` или `left`. `name` может отсутствовать.

### 3.4. `error` (relay → участник)

```json
{ "t": "error", "code": "bad_token", "message": "Неверный токен relay." }
```

Коды ошибок см. в разделе 10.

## 4. Состояние игры

### 4.1. `snapshot` (game → relay → ghost)

Отправляется с частотой `Tuning/SnapshotHz` (по умолчанию 10 Гц).

```json
{
  "t": "snapshot",
  "seq": 412,
  "ts": 1760000000123,
  "scene": "Action PC",
  "player": {
    "pos": { "x": -56.26, "y": 3.5, "z": -43.59 },
    "yaw": -3.141,
    "vel": { "x": 0, "y": 0, "z": 0 },
    "hp": 100,
    "alive": true
  },
  "ghost": {
    "pos": { "x": -56.26, "y": 3.1, "z": -39.59 },
    "yaw": -3.141,
    "pitch": -0.1,
    "manifested": false,
    "stunned": false
  },
  "aim": {
    "pos": { "x": -56.4, "y": 3.1, "z": -37.4 },
    "distance": 2.72,
    "valid": true,
    "targetId": 7,
    "kind": "runner"
  },
  "enemies": [
    {
      "id": 7,
      "kind": "runner",
      "pos": { "x": -56.4, "y": 3.1, "z": -37.4 },
      "hp": 45,
      "state": "chase",
      "ghost": false
    }
  ],
  "props": [
    { "id": 3, "kind": "barrel", "pos": { "x": -2, "y": 0, "z": 5 }, "mass": 20 }
  ],
  "energy": 62.4,
  "maxEnergy": 100,
  "cooldowns": { "spawn_enemy": 3.4 },
  "stats": { "scares": 4, "kills": 2, "spawns": 5, "barrels": 1, "sessionTime": 143.2 }
}
```

| Поле | Описание |
| --- | --- |
| `seq` | Монотонный номер снапшота |
| `ts` | Unix-время мода, мс |
| `scene` | Имя активной сцены Unity |
| `player.pos` | Позиция игрока |
| `player.yaw` | Направление взгляда в плоскости XZ, радианы |
| `player.vel` | Сглаженная скорость |
| `player.hp` / `alive` | Здоровье и признак жизни |
| `ghost.pos` | Позиция реальной камеры призрака (или fallback за игроком) |
| `ghost.yaw` / `pitch` | Поворот камеры |
| `ghost.manifested` | Активна ли манифестация |
| `ghost.stunned` | Зарезервировано, сейчас всегда `false` |
| `aim.pos` | Точка попадания реального рейкаста; для стены сдвинута по нормали |
| `aim.distance` | Дистанция до попадания; при промахе — 25 |
| `aim.valid` | `false`, если луч ни во что не попал |
| `aim.targetId` | ID врага, если луч попал во врага |
| `aim.kind` | Тип врага, если луч попал во врага |
| `enemies` | До 60 ближайших живых врагов |
| `enemies[].state` | `idle`, `chase`, `attack`, `dead` — вычисляется по дистанции до игрока |
| `props` | До 30 взрывных бочек |
| `energy` / `maxEnergy` | Энергия призрака |
| `cooldowns` | Оставшиеся секунды по способностям |
| `stats` | Счётчики сессии |

Особенности:

- `aim.pos` — **авторитетная** точка. Браузер использует её для голограммы, а мод — для
  способностей.
- `aim.pos` не всегда лежит ровно на поверхности: для вертикальных стен она сдвинута на
  0.55 м по нормали.
- `ghost.pos` может быть позицией за игроком, пока браузер не прислал первый `camera`.

### 4.2. `map` (game → relay → ghost)

Карта нужна как fallback и для отладки. Основной вид в v3 — поток, а не three.js-карта.

```json
{
  "t": "map",
  "scene": "Action PC",
  "bounds": { "minX": -70, "minZ": -60, "maxX": 20, "maxZ": 20 },
  "floorY": 0,
  "walls": [
    { "x": 0, "y": 2, "z": 30, "w": 60, "h": 4, "d": 1 }
  ],
  "image": null
}
```

| Поле | Описание |
| --- | --- |
| `bounds` | Прямоугольник карты |
| `floorY` | Мировой Y пола |
| `walls` | До 700 прямоугольников: центр `x/y/z`, размеры `w/h/d` |
| `image` | Зарезервировано, в v3 `null` |

Relay кэширует последнюю карту и отдаёт её новому призраку. Карта обновляется при смене сцены.

### 4.3. `event` (game → relay → ghost)

```json
{
  "t": "event",
  "kind": "enemy_spawned",
  "data": { "kind": "runner", "x": 4, "z": 2 },
  "ts": 1760000000123
}
```

| `kind` | `data` |
| --- | --- |
| `enemy_spawned` | `kind`, `x`, `z` |
| `barrel_exploded` | зарезервировано; мод отправляет `scare` с `type: "barrel"` |
| `player_hit` | `damage`, `hp` |
| `player_died` | `hp` |
| `ghost_stunned` | зарезервировано |
| `manifest_start` | `x`, `y`, `z` |
| `manifest_end` | — |
| `scare` | `type`: `barrel`, `telekinesis`, `poltergeist`; координаты/доп. поля |
| `scene_changed` | `scene` |
| `info` | произвольные данные |

### 4.4. `toast` (game → relay → ghost)

```json
{ "t": "toast", "text": "Игрок потерял 20 HP", "level": "warn" }
```

`level` — `info`, `warn` или `good`.

### 4.5. `pong` (relay → участник)

```json
{ "t": "pong", "ts": 1760000000000 }
```

Возвращает тот же `ts`, что был в `ping`.

## 5. Команды и способности

### 5.1. `cmd` (ghost → relay → game)

```json
{
  "t": "cmd",
  "id": "c_17",
  "ability": "spawn_enemy",
  "args": {
    "kind": "grunt",
    "x": -56.4,
    "y": 3.1,
    "z": -37.4
  },
  "ts": 1760000000000
}
```

| Поле | Описание |
| --- | --- |
| `id` | Уникальный ID команды, до 64 символов; по нему приходит `ack` |
| `ability` | Один из фиксированных ID |
| `args` | Аргументы; relay очищает и клэмпит |
| `ts` | Время отправки, мс |

### 5.2. `ack` (game → relay → ghost)

```json
{ "t": "ack", "id": "c_17", "ok": true, "energy": 37.4, "cooldown": 8 }
```

При ошибке:

```json
{ "t": "ack", "id": "c_17", "ok": false, "error": "cooldown" }
```

`cooldown` — длительность кулдауна в секундах при успехе. `energy` — остаток энергии.

Возможные `error` от мода: `unknown_ability`, `cooldown`, `not_enough_energy`, `no_aim`,
`failed`. Relay также может ответить `bad_id`, `unknown_ability`, `no_game`,
`not_enough_energy`, `cooldown`.

### 5.3. `CmdArgs`

| Поле | Тип | Где используется | Смысл |
| --- | --- | --- | --- |
| `kind` | string | `spawn_enemy` | `grunt`, `runner`, `shooter`, `heavy` |
| `x`, `y`, `z` | number | точечные/сущностные | Точка, которую видит браузер. Мод принимает её только если она в пределах 2 м от своего `aim` |
| `dirX`, `dirZ` | number | `throw_barrel` | Горизонтальное направление; мод в v3 использует yaw камеры, но поле принимается |
| `targetId` | number | `telekinesis` | ID врага из снапшота; иначе ближайшее тело |
| `power` | number | `throw_barrel`, `telekinesis` | Сила/скорость, клэмпится модом |
| `duration` | number | `poltergeist`, `manifest` | Секунды |
| `fuse` | number | `throw_barrel` | Зарезервировано, задержкой не управляет |
| `mode` | string | — | Зарезервировано |

### 5.4. Способности

| ID | Название | Цена | Кулдаун | Наведение | Клавиша |
| --- | --- | ---: | ---: | --- | --- |
| `spawn_enemy` | Спавн врага | 25 | 8 с | точка | 1 |
| `throw_barrel` | Взрывная бочка | 15 | 4 с | точка | 2 |
| `telekinesis` | Телекинез | 10 | 2 с | сущность | 3 |
| `poltergeist` | Полтергейст | 8 | 6 с | точка | 4 |
| `manifest` | Манифестация | 30 | 0 с | на себя | 5 |

Манифестация не имеет кулдауна; ограничение — энергия и длительность.

## 6. Preview (намерение)

### 6.1. `preview` (ghost → relay → game)

```json
{
  "t": "preview",
  "active": true,
  "ability": "spawn_enemy",
  "kind": "grunt",
  "ts": 1760000000000
}
```

| Поле | Описание |
| --- | --- |
| `active` | `true` — показывать голограмму, `false` — убрать |
| `ability` | `spawn_enemy`, `throw_barrel`, `telekinesis`, `poltergeist` или `null` |
| `pos` | Необязательно; в v3 мод игнорирует и использует свой `GetAim()` |
| `dir` | Необязательно; мод использует yaw камеры |
| `kind` | Только для `spawn_enemy`: тип врага |

Правила:

- браузер отправляет preview примерно 10 раз в секунду, пока способность выбрана, прицел
  валиден и кулдаун не активен;
- relay проверяет `active`, `ability`, координаты и нормализует `dir`;
- мод ставит голограмму в точку **своего** рейкаста;
- без нового preview голограмма гаснет через 1.6 с;
- после каста, кулдауна, разрыва или смены сцены мод вызывает `ClearPreview()`;
- preview не тратит энергию и не создаёт игровых объектов.

## 7. Камера, кадры, чат, ping

### 7.1. `camera` (ghost → relay → game)

```json
{
  "t": "camera",
  "pos": { "x": -56.26, "y": 3.1, "z": -39.59 },
  "yaw": -3.141,
  "pitch": -0.1,
  "ts": 1760000000000
}
```

Браузер отправляет позу при движении и примерно раз в 90 мс. Мод применяет её к реальной
камере призрака. `pitch` клэмпится в `GameBridge.SetGhostCamera` до ±1.45 рад.

### 7.2. `frame` (game → relay → ghost)

```json
{
  "t": "frame",
  "stream": "ghost",
  "seq": 42,
  "ts": 1760000000123,
  "width": 480,
  "height": 270,
  "format": "png",
  "data": "iVBORw0KGgo..."
}
```

| Поле | Описание |
| --- | --- |
| `stream` | `ghost` или `player` |
| `seq` | Номер кадра в своём потоке |
| `ts` | Unix-время мода, мс |
| `width` / `height` | Размер кадра |
| `format` | `png` (текущий); `jpeg` оставлен для совместимости |
| `data` | Base64-байты изображения |

Ограничения:

- relay принимает `frame` только от `game`;
- `data` должна быть непустой и не длиннее 3 000 000 символов;
- WebSocket `maxPayload` — 2 МБ, поэтому реальный предел меньше 3 млн base64-символов;
- relay **не кэширует** кадры;
- браузер декодирует не более одного кадра на поток одновременно, лишние кадры отбрасывает.

### 7.3. `chat` (any → relay → others)

```json
{ "t": "chat", "from": "ghost", "text": "Бу!", "ts": 1760000000000 }
```

Relay рассылает чат всем, кроме отправителя. Мод показывает текст призрака через
`PlayerTextOverlay`.

### 7.4. `ping` / `pong`

```json
{ "t": "ping", "ts": 1760000000000 }
{ "t": "pong", "ts": 1760000000000 }
```

Relay отвечает `pong` с тем же `ts`. Мод также отправляет `ping` раз в 5 секунд.

## 8. Пример полного обмена

```
browser → relay: hello(ghost, TEST, v3)
relay → browser: welcome
relay → browser: map (из кэша)
relay → browser: snapshot (из кэша)
browser → relay: camera(pos, yaw, pitch)
relay → game:    camera(...)
browser → relay: preview(spawn_enemy)
relay → game:    preview(...)
game → relay:    snapshot(aim, ghost, ...)
relay → browser: snapshot(...)
browser → relay: cmd(spawn_enemy, x/y/z/kind)
relay → game:    cmd(...)
game → relay:    ack(ok, energy, cooldown)
relay → browser: ack(...)
game → relay:    event(enemy_spawned)
relay → browser: event(...)
game → relay:    frame(ghost, png, base64)
relay → browser: frame(...)
game → relay:    frame(player, png, base64)
relay → browser: frame(...)
```

## 9. Проверки relay

Relay (`relay/src/rooms.ts`) проверяет:

- `protocol` при handshake;
- код комнаты 4–8 символов;
- роли: `cmd`/`camera`/`preview` — только ghost;
- `snapshot`/`map`/`event`/`frame`/`ack`/`toast` — только game;
- наличие game в комнате для `cmd`;
- энергию по последнему снапшоту;
- кулдаун по последнему снапшоту с допуском 250 мс;
- `frame.data` длина 1..3 000 000;
- rate limit;
- аргументы `cmd`: числа ±10 000, `kind`/`mode` до 24 символов, `targetId` — целое;
- `preview`: `ability` из набора, `pos` ±10 000, `dir` нормализуется, `kind` из четырёх типов;
- `camera`: `x/z` обязательны, `y` по умолчанию 0, всё ±10 000;
- `chat`: до 240 символов.

Relay не проверяет игровые коллизии, LOS, HP и реальный урон — это делает мод.

## 10. Ошибки и коды закрытия

### 10.1. `error.code`

| Код | Когда |
| --- | --- |
| `bad_hello` | Первое сообщение не `hello`/не JSON-объект |
| `protocol_mismatch` | Версия не 3 |
| `bad_room` | Код комнаты не 4–8 `A–Z/0–9` |
| `bad_token` | Неверный `RELAY_TOKEN` |
| `room_full` | В комнате уже есть игра или два призрака |
| `handshake_timeout` | `hello` не пришёл за 10 с |
| `bad_message` | Нет JSON-объекта или поля `t` |
| `unknown_message` | Неизвестный `t` |
| `rate_limited` | Превышен rate limit |
| `bad_role` | Роль не может отправлять этот тип |
| `bad_id` | Пустой `cmd.id` |
| `no_game` | В комнате нет игры |

### 10.2. `ack.error`

| Код | Причина |
| --- | --- |
| `unknown_ability` | Способность не входит в набор |
| `cooldown` | Кулдаун ещё не истёк |
| `not_enough_energy` | Энергии меньше стоимости |
| `no_aim` | Луч не попал в поверхность/врага |
| `failed` | Игровой API не смог выполнить действие |

### 10.3. Close codes

| Код | Причина |
| ---: | --- |
| `4000` | handshake timeout / bad hello |
| `4001` | protocol mismatch |
| `4002` | bad room |
| `4003` | bad token |
| `4004` | room full |

## 11. Совместимость и чек-лист

- Версия протокола — целое число. Несовпадение закрывает соединение.
- Новые необязательные поля можно добавлять без смены версии, если старые клиенты их
  игнорируют.
- Удаление/переименование поля, изменение смысла координат или формата кадра требует новой
  версии.
- При изменении протокола обнови:
  1. `shared/ts/protocol.ts`;
  2. `shared/csharp/Protocol.cs`;
  3. `relay/src/rooms.ts`;
  4. `mod/GhostDirector.cs` / `mod/GameBridge.cs`;
  5. `ghost-app/src/net.ts` / `state.ts` / `main.ts`;
  6. этот файл и `README.md` при необходимости.
- Не меняй `format` на `jpeg` без проверки браузера: мод сейчас отдаёт PNG.
- Не убирай `aim` из снапшота: на нём держатся голограмма, спавн и прицел v3.
- Не доверяй `cmd.args.x/y/z` без проверки: мод принимает их только рядом со своим `aim`.
