using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace HardMultiplayer;

[BepInPlugin(Guid, "Hard Multiplayer", "0.1.0")]
public sealed class Plugin : BasePlugin
{
    public const string Guid = "hardmultiplayer.ghost";

    private const string RoomAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    internal static Plugin Instance { get; private set; } = null!;

    internal GhostDirector? Director { get; private set; }

    private Harmony? _harmony;

    public ConfigEntry<bool> Enabled = null!;
    public ConfigEntry<string> RelayUrl = null!;
    public ConfigEntry<string> Room = null!;
    public ConfigEntry<string> Token = null!;
    public ConfigEntry<string> GhostName = null!;
    public ConfigEntry<float> SnapshotHz = null!;
    public ConfigEntry<float> MaxEnergy = null!;
    public ConfigEntry<float> EnergyRegen = null!;
    public ConfigEntry<bool> StreamEnabled = null!;
    public ConfigEntry<float> StreamHz = null!;
    public ConfigEntry<float> PlayerStreamHz = null!;
    public ConfigEntry<int> StreamWidth = null!;
    public ConfigEntry<int> StreamHeight = null!;
    public ConfigEntry<int> PngCompression = null!;
    public ConfigEntry<int> PlayerStreamWidth = null!;
    public ConfigEntry<int> PlayerStreamHeight = null!;

    private RelayClient? _relay;

    public override void Load()
    {
        Instance = this;

        Enabled = Config.Bind(
            "General",
            "Enabled",
            true,
            "Включить мост Hard Multiplayer. Если выключено, мод только пишет сообщение в лог.");

        RelayUrl = Config.Bind(
            "Relay",
            "Url",
            "ws://127.0.0.1:8080/ws",
            "WebSocket-адрес relay-сервера. Для игры через интернет укажи публичный адрес, например wss://ghost.example.com/ws.");

        Room = Config.Bind(
            "Relay",
            "Room",
            "TEST",
            "Код комнаты (4-8 символов A-Z/0-9). Друг вводит этот же код в браузере.");

        Token = Config.Bind(
            "Relay",
            "Token",
            "",
            "Необязательный токен игры. Должен совпадать с RELAY_TOKEN на relay-сервере.");

        GhostName = Config.Bind(
            "Relay",
            "Name",
            "Призрак",
            "Имя, которое игра показывает остальным участникам комнаты.");

        SnapshotHz = Config.Bind(
            "Tuning",
            "SnapshotHz",
            10f,
            new ConfigDescription(
                "Сколько раз в секунду игра отправляет состояние призраку.",
                new AcceptableValueRange<float>(1f, 30f)));

        MaxEnergy = Config.Bind(
            "Tuning",
            "MaxEnergy",
            100f,
            new ConfigDescription(
                "Максимальный запас энергии призрака.",
                new AcceptableValueRange<float>(20f, 500f)));

        EnergyRegen = Config.Bind(
            "Tuning",
            "EnergyRegen",
            6f,
            new ConfigDescription(
                "Сколько энергии восстанавливается в секунду.",
                new AcceptableValueRange<float>(0f, 50f)));

        StreamEnabled = Config.Bind(
            "Streaming",
            "Enabled",
            true,
            "Передавать в браузер живое видео с камеры призрака и от первого лица игрока.");

        StreamHz = Config.Bind(
            "Streaming",
            "GhostHz",
            10f,
            new ConfigDescription(
                "Частота кадров камеры призрака. Больше — плавнее, но дороже для VR.",
                new AcceptableValueRange<float>(1f, 30f)));

        PlayerStreamHz = Config.Bind(
            "Streaming",
            "PlayerHz",
            5f,
            new ConfigDescription(
                "Частота кадров камеры от первого лица игрока.",
                new AcceptableValueRange<float>(1f, 30f)));

        StreamWidth = Config.Bind(
            "Streaming",
            "GhostWidth",
            640,
            new ConfigDescription(
                "Ширина кадра камеры призрака.",
                new AcceptableValueRange<int>(160, 1280)));

        StreamHeight = Config.Bind(
            "Streaming",
            "GhostHeight",
            360,
            new ConfigDescription(
                "Высота кадра камеры призрака.",
                new AcceptableValueRange<int>(90, 720)));

        PngCompression = Config.Bind(
            "Streaming",
            "PngCompression",
            70,
            new ConfigDescription(
                "PNG-сжатие: 20–40 быстрее, 41–95 меньше размер. Потери отсутствуют.",
                new AcceptableValueRange<int>(20, 95)));

        PlayerStreamWidth = Config.Bind(
            "Streaming",
            "PlayerWidth",
            320,
            new ConfigDescription(
                "Ширина кадра от первого лица игрока.",
                new AcceptableValueRange<int>(160, 960)));

        PlayerStreamHeight = Config.Bind(
            "Streaming",
            "PlayerHeight",
            180,
            new ConfigDescription(
                "Высота кадра от первого лица игрока.",
                new AcceptableValueRange<int>(90, 540)));

        if (!Enabled.Value)
        {
            Log.LogInfo("Hard Multiplayer выключен в конфиге.");
            return;
        }

        if (!Uri.TryCreate(RelayUrl.Value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            Log.LogError($"Некорректный Relay.Url: '{RelayUrl.Value}'. Ожидался ws:// или wss:// адрес.");
            return;
        }

        var room = NormalizeRoom(Room.Value);
        if (room is null)
        {
            room = RandomRoomCode();
            Log.LogWarning($"Код комнаты '{Room.Value}' некорректен. Использую случайный: {room}");
        }

        var name = string.IsNullOrWhiteSpace(GhostName.Value) ? "Призрак" : GhostName.Value.Trim();
        _relay = new RelayClient(Log, uri, room, Token.Value.Trim(), name);

        try
        {
            var bridge = new GameBridge(
                Log,
                StreamWidth.Value,
                StreamHeight.Value,
                PngCompression.Value,
                PlayerStreamWidth.Value,
                PlayerStreamHeight.Value);
            Director = new GhostDirector();
            Director.Initialize(this, _relay, bridge);

            // BepInEx 6 + Unity 6 currently crashes inside ClassInjector, so the
            // mod must not inject managed MonoBehaviour types. Tick the director
            // from an existing per-frame game method instead.
            _harmony = new Harmony(Guid);
            _harmony.PatchAll(typeof(Plugin).Assembly);

            _relay.Start();

            Log.LogInfo("Hard Multiplayer загружен.");
            Log.LogInfo($"Комната: {room}. Relay: {uri}");
            Log.LogInfo($"Передай другу код {room} и адрес браузерного клиента.");
        }
        catch (Exception ex)
        {
            Log.LogError($"Не удалось запустить Hard Multiplayer: {ex}");
            _relay = null;
            Director = null;
            _harmony = null;
        }
    }

    internal void Tick()
    {
        Director?.Tick();
    }

    public override bool Unload()
    {
        Director?.Shutdown();
        Director = null;

        _harmony?.UnpatchSelf();
        _harmony = null;

        _relay?.Stop();
        _relay = null;
        return true;
    }

    private static string? NormalizeRoom(string value)
    {
        var room = (value ?? string.Empty).Trim().ToUpperInvariant();
        if (room.Length < 4 || room.Length > 8) return null;
        foreach (var ch in room)
        {
            if (!(ch >= 'A' && ch <= 'Z') && !(ch >= '0' && ch <= '9')) return null;
        }
        return room;
    }

    private static string RandomRoomCode()
    {
        Span<char> chars = stackalloc char[4];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = RoomAlphabet[RandomNumberGenerator.GetInt32(RoomAlphabet.Length)];
        }
        return new string(chars);
    }
}
