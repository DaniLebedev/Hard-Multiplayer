using System.IO.Compression;
using System.Text;
using PngCompressionLevel = System.IO.Compression.CompressionLevel;
using BepInEx.Logging;
using HardMultiplayer.Protocol;
using NodeCanvas.StateMachines;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using PVector3 = HardMultiplayer.Protocol.Vec3;
using UVector3 = UnityEngine.Vector3;

namespace HardMultiplayer;

internal sealed class PlayerInfo
{
    public PVector3 Pos { get; init; } = new();
    public PVector3 Forward { get; init; } = new(0f, 0f, 1f);
    public float Yaw { get; init; }
    public float Hp { get; init; }
    public bool Alive { get; init; }
}

internal sealed class PendingKind
{
    public UVector3 Position;
    public string Kind = "grunt";
    public float ExpiresAt;
}

internal sealed class FlickerEffect
{
    public Light[] Lights = Array.Empty<Light>();
    public float[] Intensities = Array.Empty<float>();
    public bool[] WasEnabled = Array.Empty<bool>();
    public float EndsAt;
    public float NextToggle;
}

internal sealed class PendingSkin
{
    public IProduct<EnemyRoot>? Product;
    public string Kind = "grunt";
    public float CreatedAt;
    public float ExpiresAt;
}

/// <summary>
/// Thin, defensive wrapper around the game's IL2CPP types. Every Unity call is
/// made from the Unity main thread (GhostDirector.Tick, driven by a Harmony patch).
/// </summary>
internal sealed class GameBridge
{
    private const float PreviewLifetime = 1.6f;
    private const float WallSpawnOffset = 0.55f;

    private readonly ManualLogSource _log;

    private readonly Dictionary<IntPtr, int> _enemyIds = new();
    private readonly Dictionary<IntPtr, string> _enemyKinds = new();
    private readonly List<PendingKind> _pendingKinds = new();
    private readonly List<PendingSkin> _pendingSkins = new();
    private readonly HashSet<IntPtr> _skinApplied = new();
    private readonly HashSet<IntPtr> _skinWarned = new();
    private FSM? _enemyBehavior;

    private readonly Dictionary<IntPtr, int> _propIds = new();
    private readonly List<FlickerEffect> _flickers = new();

    private int _nextEnemyId = 1;
    private int _nextPropId = 1;

    private GameObject? _manifestGo;
    private float _manifestEndsAt;
    private readonly List<Material> _manifestMaterials = new();
    private PVector3? _ghostPos;
    private float _ghostYaw;
    private float _ghostPitch;
    private float _overlayClearAt;

    private readonly int _streamWidth;
    private readonly int _streamHeight;
    private readonly PngCompressionLevel _pngCompression;
    private readonly int _playerWidth;
    private readonly int _playerHeight;


    private GameObject? _ghostCamGo;
    private Camera? _ghostCam;
    private RenderTexture? _ghostRt;
    private Texture2D? _ghostTex;
    private int _ghostFrameSeq;

    private GameObject? _playerCamGo;
    private Camera? _playerCam;
    private RenderTexture? _playerRt;
    private Texture2D? _playerTex;
    private int _playerFrameSeq;
    private bool _captureErrorLogged;
    private bool _frameNullLogged;

    private GameObject? _previewRoot;
    private Material? _previewMaterial;
    private string _previewKey = "";
    private string _previewAbility = "";
    private float _previewUntil;
    private PVector3 _previewPos = new();
    private PVector3 _previewDir = new(0f, 0f, 1f);

    private float _lastErrorAt;
    private string _lastError = "";

    public GameBridge(
        ManualLogSource log,
        int streamWidth,
        int streamHeight,
        int pngCompression,
        int playerWidth,
        int playerHeight)
    {
        _log = log;
        _streamWidth = Mathf.Clamp(streamWidth, 160, 1280);
        _streamHeight = Mathf.Clamp(streamHeight, 90, 720);
        _pngCompression = pngCompression <= 40
            ? PngCompressionLevel.Fastest
            : PngCompressionLevel.Optimal;
        _playerWidth = Mathf.Clamp(playerWidth, 160, 960);
        _playerHeight = Mathf.Clamp(playerHeight, 90, 540);
    }

    public bool IsManifested => _manifestGo != null;

    public void SetGhostPosition(PVector3 pos)
    {
        _ghostPos = pos;
    }

    public void SetGhostCamera(PVector3 pos, float yaw, float pitch)
    {
        _ghostPos = pos;
        _ghostYaw = yaw;
        _ghostPitch = Mathf.Clamp(pitch, -1.45f, 1.45f);
        ApplyGhostCameraTransform();
    }

    public void ResetGhostCamera()
    {
        _ghostPos = null;
        _ghostYaw = 0f;
        _ghostPitch = 0f;
        DisposeCameras();
    }

    // -----------------------------------------------------------------------
    // Real cameras / aim / video frames
    // -----------------------------------------------------------------------

    private void EnsureGhostCamera()
    {
        if (_ghostCam != null) return;

        try
        {
            _ghostCamGo = new GameObject("HardMultiplayer_GhostCamera");
            _ghostCam = _ghostCamGo.AddComponent<Camera>();
            _ghostCam.enabled = false;
            _ghostCam.clearFlags = CameraClearFlags.SolidColor;
            _ghostCam.backgroundColor = Color.black;
            _ghostCam.fieldOfView = 75f;
            _ghostCam.nearClipPlane = 0.05f;
            _ghostCam.farClipPlane = 300f;
            _ghostCam.depth = -100f;
            _ghostCam.allowHDR = false;
            _ghostCam.allowMSAA = false;
            // Layer 31 is reserved for the manifest sphere, so the ghost does
            // not end up inside its own glowing body.
            _ghostCam.cullingMask = ~(1 << 31);

            _ghostRt = new RenderTexture(_streamWidth, _streamHeight, 24, RenderTextureFormat.ARGB32);
            _ghostRt.name = "HardMultiplayer_GhostRT";
            _ghostRt.Create();
            _ghostCam.targetTexture = _ghostRt;

            _ghostTex = new Texture2D(_streamWidth, _streamHeight, TextureFormat.RGB24, false);
            _ghostTex.name = "HardMultiplayer_GhostTex";
            _ghostTex.filterMode = FilterMode.Bilinear;
            _ghostTex.wrapMode = TextureWrapMode.Clamp;

            ApplyGhostCameraTransform();
            _log.LogInfo($"Камера призрака создана: {_streamWidth}x{_streamHeight}.");
        }
        catch (Exception ex)
        {
            LogThrottled("ghost-camera", ex);
            _ghostCam = null;
        }
    }

    private void EnsurePlayerCamera()
    {
        if (_playerCam != null) return;

        try
        {
            _playerCamGo = new GameObject("HardMultiplayer_PlayerCamera");
            _playerCam = _playerCamGo.AddComponent<Camera>();
            _playerCam.enabled = false;
            _playerCam.clearFlags = CameraClearFlags.SolidColor;
            _playerCam.backgroundColor = Color.black;
            _playerCam.fieldOfView = 90f;
            _playerCam.nearClipPlane = 0.05f;
            _playerCam.farClipPlane = 300f;
            _playerCam.depth = -101f;
            _playerCam.allowHDR = false;
            _playerCam.allowMSAA = false;
            _playerCam.cullingMask = ~0;

            var main = Camera.main;
            if (main != null)
            {
                _playerCam.fieldOfView = main.fieldOfView;
                _playerCam.nearClipPlane = main.nearClipPlane;
                _playerCam.farClipPlane = main.farClipPlane;
            }

            _playerRt = new RenderTexture(_playerWidth, _playerHeight, 24, RenderTextureFormat.ARGB32);
            _playerRt.name = "HardMultiplayer_PlayerRT";
            _playerRt.Create();
            _playerCam.targetTexture = _playerRt;

            _playerTex = new Texture2D(_playerWidth, _playerHeight, TextureFormat.RGB24, false);
            _playerTex.name = "HardMultiplayer_PlayerTex";
            _playerTex.filterMode = FilterMode.Bilinear;
            _playerTex.wrapMode = TextureWrapMode.Clamp;

            _log.LogInfo($"Камера игрока создана: {_playerWidth}x{_playerHeight}.");
        }
        catch (Exception ex)
        {
            LogThrottled("player-camera", ex);
            _playerCam = null;
        }
    }

    private void ApplyGhostCameraTransform()
    {
        EnsureGhostCamera();
        if (_ghostCam == null || _ghostPos is not { } pos) return;

        _ghostCam.transform.SetPositionAndRotation(
            ToVector3(pos),
            Quaternion.Euler(-_ghostPitch, _ghostYaw, 0f));
    }

    public AimState GetAim()
    {
        var aim = new AimState
        {
            Pos = _ghostPos ?? new PVector3(),
            Distance = 25f,
            Valid = false,
        };

        try
        {
            EnsureGhostCamera();

            UVector3 origin;
            UVector3 forward;
            if (_ghostCam != null)
            {
                ApplyGhostCameraTransform();
                origin = _ghostCam.transform.position;
                forward = _ghostCam.transform.forward;
            }
            else
            {
                origin = _ghostPos is { } pos
                    ? ToVector3(pos)
                    : new UVector3(0f, 1.6f, 0f);
                forward = Quaternion.Euler(-_ghostPitch, _ghostYaw, 0f) * UVector3.forward;
            }

            if (!Physics.Raycast(origin, forward, out var hit, 120f, ~0, QueryTriggerInteraction.Ignore))
            {
                aim.Pos = ToProtocol(origin + forward * 25f);
                return aim;
            }

            var point = hit.point;
            // Do not put the hologram/enemy inside a wall or pipe. Floor and
            // ceiling hits keep their point; vertical surfaces are pushed out
            // along the hit normal.
            if (Mathf.Abs(hit.normal.y) < 0.65f)
            {
                point += hit.normal * WallSpawnOffset;
            }

            aim.Pos = ToProtocol(point);
            aim.Distance = hit.distance;
            aim.Valid = true;

            var enemy = hit.collider != null ? hit.collider.GetComponentInParent<EnemyRoot>() : null;
            if (enemy != null)
            {
                if (!_enemyIds.TryGetValue(enemy.Pointer, out var id))
                {
                    id = _nextEnemyId++;
                    _enemyIds[enemy.Pointer] = id;
                }

                aim.TargetId = id;
                aim.Kind = ResolveKind(enemy.Pointer, enemy.transform.position);
            }
        }
        catch (Exception ex)
        {
            LogThrottled("aim", ex);
        }

        return aim;
    }

    public FrameMsg? CaptureGhostFrame()
    {
        try
        {
            EnsureGhostCamera();
            if (_ghostCam == null || _ghostRt == null || _ghostTex == null) return null;

            ApplyGhostCameraTransform();
            var data = Capture(_ghostCam, _ghostRt, _ghostTex, _streamWidth, _streamHeight);
            if (data == null)
            {
                if (!_frameNullLogged)
                {
                    _frameNullLogged = true;
                    _log.LogWarning("Ghost frame is null (PNG encoding returned no data).");
                }
                return null;
            }

            return new FrameMsg
            {
                Stream = "ghost",
                Seq = ++_ghostFrameSeq,
                Ts = NowMs(),
                Width = _streamWidth,
                Height = _streamHeight,
                Data = data,
            };
        }
        catch (Exception ex)
        {
            LogThrottled("ghost-frame", ex);
            return null;
        }
    }

    public FrameMsg? CapturePlayerFrame()
    {
        try
        {
            EnsurePlayerCamera();
            if (_playerCam == null || _playerRt == null || _playerTex == null) return null;
            if (!TryGetPlayerView(out var pos, out var rotation)) return null;

            var main = Camera.main;
            if (main != null)
            {
                _playerCam.fieldOfView = main.fieldOfView;
                _playerCam.nearClipPlane = main.nearClipPlane;
                _playerCam.farClipPlane = main.farClipPlane;
            }

            _playerCam.transform.SetPositionAndRotation(pos, rotation);
            var data = Capture(_playerCam, _playerRt, _playerTex, _playerWidth, _playerHeight);
            if (data == null) return null;

            return new FrameMsg
            {
                Stream = "player",
                Seq = ++_playerFrameSeq,
                Ts = NowMs(),
                Width = _playerWidth,
                Height = _playerHeight,
                Data = data,
            };
        }
        catch (Exception ex)
        {
            LogThrottled("player-frame", ex);
            return null;
        }
    }

    private bool TryGetPlayerView(out UVector3 position, out Quaternion rotation)
    {
        position = UVector3.zero;
        rotation = Quaternion.identity;

        try
        {
            var main = Camera.main;
            if (main != null)
            {
                position = main.transform.position;
                rotation = main.transform.rotation;
                return true;
            }

            if (PlayerRoot.IsInitialized)
            {
                var head = PlayerRoot.PlayerHead;
                if (head != null)
                {
                    position = head.position;
                    rotation = head.rotation;
                    return true;
                }
            }

            if (TryGetPlayer(out var player))
            {
                position = new UVector3(player.Pos.X, player.Pos.Y + 1.6f, player.Pos.Z);
                rotation = Quaternion.Euler(0f, player.Yaw, 0f);
                return true;
            }
        }
        catch (Exception ex)
        {
            LogThrottled("player-view", ex);
        }

        return false;
    }

    private string? Capture(Camera camera, RenderTexture rt, Texture2D tex, int width, int height)
    {
        var previous = RenderTexture.active;
        try
        {
            camera.targetTexture = rt;
            camera.Render();

            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
            tex.Apply();

            // ImageConversion.EncodeToJPG is broken in this IL2CPP interop
            // build (its BlittableArrayWrapper.Unmarshal tries to instantiate
            // the abstract Il2CppArrayBase). Encode a dependency-free PNG from
            // the pixels instead.
            var png = EncodePng(tex, width, height);
            if (png == null || png.Length == 0) return null;
            return Convert.ToBase64String(png);
        }
        catch (Exception ex)
        {
            if (!_captureErrorLogged)
            {
                _captureErrorLogged = true;
                _log.LogError($"Capture failed: {ex}");
            }
            throw;
        }
        finally
        {
            RenderTexture.active = previous;
        }
    }

    private byte[]? EncodePng(Texture2D tex, int width, int height)
    {
        var pixels = tex.GetPixels32();
        if (pixels == null || pixels.Length < width * height) return null;

        var stride = width * 3 + 1;
        var raw = new byte[stride * height];
        var offset = 0;

        // Unity's pixel rows are bottom-up; PNG expects top-down.
        for (var y = height - 1; y >= 0; y--)
        {
            raw[offset++] = 0; // filter: none
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var color = pixels[row + x];
                raw[offset++] = color.r;
                raw[offset++] = color.g;
                raw[offset++] = color.b;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, _pngCompression, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            idat = compressed.ToArray();
        }

        using var png = new MemoryStream(idat.Length + 64);
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // truecolor RGB
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filtering
        ihdr[12] = 0; // no interlace
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idat);
        WriteChunk(png, "IEND", Array.Empty<byte>());

        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        WriteBigEndian(stream, (uint)data.Length);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes, 0, typeBytes.Length);
        stream.Write(data, 0, data.Length);

        var crc = Crc32(typeBytes, data);
        WriteBigEndian(stream, crc);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteBigEndian(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static uint Crc32(byte[] first, byte[] second)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in first) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in second) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < table.Length; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static long NowMs()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private void DisposeCameras()
    {
        DisposeCamera(ref _ghostCamGo, ref _ghostCam, ref _ghostRt, ref _ghostTex);
        DisposeCamera(ref _playerCamGo, ref _playerCam, ref _playerRt, ref _playerTex);
    }

    private static void DisposeCamera(
        ref GameObject? go,
        ref Camera? camera,
        ref RenderTexture? rt,
        ref Texture2D? tex)
    {
        try
        {
            if (go != null) Object.Destroy(go);
        }
        catch
        {
            // ignore
        }

        try
        {
            if (rt != null)
            {
                rt.Release();
                Object.Destroy(rt);
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            if (tex != null) Object.Destroy(tex);
        }
        catch
        {
            // ignore
        }

        go = null;
        camera = null;
        rt = null;
        tex = null;
    }

    private void ClearManifestMaterials()
    {
        for (var i = 0; i < _manifestMaterials.Count; i++)
        {
            try
            {
                Object.Destroy(_manifestMaterials[i]);
            }
            catch
            {
                // ignore
            }
        }
        _manifestMaterials.Clear();
    }

    // -----------------------------------------------------------------------
    // Player
    // -----------------------------------------------------------------------

    public bool TryGetPlayer(out PlayerInfo info)
    {
        info = new PlayerInfo();
        try
        {
            if (!PlayerRoot.IsInitialized) return false;

            var root = PlayerRoot.Instance;
            if (root == null) return false;

            var foot = PlayerRoot.PlayerFoot;
            var head = PlayerRoot.PlayerHead;
            var direction = PlayerRoot.PlayerDirection;

            var pos = foot != null ? foot.position : root.transform.position;
            var forward = direction != null
                ? direction.forward
                : head != null
                    ? head.forward
                    : root.transform.forward;

            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f) forward = UVector3.forward;
            forward.Normalize();

            var yaw = Mathf.Atan2(forward.x, forward.z);

            var health = PlayerRoot.HealthContainer;
            var hp = 100f;
            var alive = true;
            if (health != null)
            {
                hp = health.CurrentHealth;
                alive = !health.IsHealthContainerEmpty;
            }

            info = new PlayerInfo
            {
                Pos = ToProtocol(pos),
                Forward = ToProtocol(forward),
                Yaw = yaw,
                Hp = hp,
                Alive = alive,
            };
            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("player", ex);
            return false;
        }
    }

    // -----------------------------------------------------------------------
    // Enemies / props
    // -----------------------------------------------------------------------

    public List<EnemyState> GetEnemies(PlayerInfo? player)
    {
        var result = new List<EnemyState>();
        var seen = new HashSet<IntPtr>();

        try
        {
            var enemies = Object.FindObjectsOfType<EnemyRoot>();
            for (var i = 0; i < enemies.Length; i++)
            {
                var enemy = enemies[i];
                if (enemy == null) continue;

                var ptr = enemy.Pointer;
                if (!_enemyIds.TryGetValue(ptr, out var id))
                {
                    id = _nextEnemyId++;
                    _enemyIds[ptr] = id;
                }

                seen.Add(ptr);

                var health = enemy.HealthContainer;
                if (health != null && health.IsHealthContainerEmpty) continue;

                var transform = enemy.transform;
                if (transform == null) continue;

                var pos = transform.position;
                var kind = ResolveKind(ptr, pos);
                var hp = health != null ? health.CurrentHealth : 1f;

                var state = "idle";
                if (player != null)
                {
                    var dx = pos.x - player.Pos.X;
                    var dz = pos.z - player.Pos.Z;
                    var distance = Mathf.Sqrt(dx * dx + dz * dz);
                    state = distance < 2.4f ? "attack" : distance < 35f ? "chase" : "idle";
                }

                result.Add(new EnemyState
                {
                    Id = id,
                    Kind = kind,
                    Pos = ToProtocol(pos),
                    Hp = hp,
                    State = state,
                    Ghost = false,
                });
            }
        }
        catch (Exception ex)
        {
            LogThrottled("enemies", ex);
        }

        foreach (var ptr in _enemyIds.Keys.ToArray())
        {
            if (!seen.Contains(ptr)) _enemyIds.Remove(ptr);
        }
        foreach (var ptr in _enemyKinds.Keys.ToArray())
        {
            if (!seen.Contains(ptr)) _enemyKinds.Remove(ptr);
        }

        _pendingKinds.RemoveAll(p => Time.time > p.ExpiresAt);
        return result;
    }

    private string ResolveKind(IntPtr ptr, UVector3 position)
    {
        if (_enemyKinds.TryGetValue(ptr, out var known)) return known;

        for (var i = 0; i < _pendingKinds.Count; i++)
        {
            var pending = _pendingKinds[i];
            var dx = position.x - pending.Position.x;
            var dz = position.z - pending.Position.z;
            if (dx * dx + dz * dz > 9f) continue;

            _pendingKinds.RemoveAt(i);
            _enemyKinds[ptr] = pending.Kind;
            return pending.Kind;
        }

        return "grunt";
    }

    public List<PropState> GetProps()
    {
        var result = new List<PropState>();
        var seen = new HashSet<IntPtr>();

        try
        {
            var barrels = Object.FindObjectsOfType<ExplodingBarrel>();
            for (var i = 0; i < barrels.Length && result.Count < 30; i++)
            {
                var barrel = barrels[i];
                if (barrel == null) continue;

                var ptr = barrel.Pointer;
                if (!_propIds.TryGetValue(ptr, out var id))
                {
                    id = _nextPropId++;
                    _propIds[ptr] = id;
                }
                seen.Add(ptr);

                var transform = barrel.transform;
                if (transform == null) continue;

                var body = barrel.GetComponent<Rigidbody>();
                var mass = body != null ? body.mass : 20f;

                result.Add(new PropState
                {
                    Id = id,
                    Kind = "barrel",
                    Pos = ToProtocol(transform.position),
                    Mass = mass,
                });
            }
        }
        catch (Exception ex)
        {
            LogThrottled("props", ex);
        }

        foreach (var ptr in _propIds.Keys.ToArray())
        {
            if (!seen.Contains(ptr)) _propIds.Remove(ptr);
        }

        return result;
    }

    // -----------------------------------------------------------------------
    // Intent preview (holograms)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Mirrors the ghost's aim into the world as a translucent hologram. The VR
    /// player sees what the ghost is about to do before the ability is cast.
    /// </summary>
    public void SetPreview(Preview preview)
    {
        if (preview == null || !preview.Active || string.IsNullOrEmpty(preview.Ability))
        {
            ClearPreview();
            return;
        }

        var ability = preview.Ability;
        if (ability != "spawn_enemy" &&
            ability != "throw_barrel" &&
            ability != "telekinesis" &&
            ability != "poltergeist")
        {
            ClearPreview();
            return;
        }

        // The browser no longer sends coordinates: the hologram is placed at
        // the exact point hit by the real ghost camera. This removes the old
        // three.js map / real level mismatch (enemies spawning on pipes, etc.).
        var aim = GetAim();
        if (!aim.Valid)
        {
            ClearPreview();
            return;
        }

        var key = ability + ":" + (preview.Kind ?? "");
        if (_previewRoot == null || key != _previewKey)
        {
            BuildPreview(ability, preview.Kind ?? "grunt");
        }

        _previewUntil = Time.time + PreviewLifetime;
        _previewPos = new PVector3(aim.Pos.X, aim.Pos.Y, aim.Pos.Z);
        _previewDir = ability == "throw_barrel"
            ? new PVector3(Mathf.Sin(_ghostYaw), 0f, Mathf.Cos(_ghostYaw))
            : NormalizeDirection(preview.Dir);
        UpdatePreviewTransform();
    }

    public void ClearPreview()
    {
        if (_previewRoot != null)
        {
            try
            {
                Object.Destroy(_previewRoot);
            }
            catch
            {
                // ignore
            }
            _previewRoot = null;
        }

        if (_previewMaterial != null)
        {
            try
            {
                Object.Destroy(_previewMaterial);
            }
            catch
            {
                // ignore
            }
            _previewMaterial = null;
        }

        _previewKey = "";
        _previewAbility = "";
        _previewUntil = 0f;
    }

    private void BuildPreview(string ability, string kind)
    {
        ClearPreview();

        try
        {
            var color = PreviewColor(ability);
            _previewRoot = new GameObject("HardMultiplayer_Preview");
            _previewRoot.transform.position = ToVector3(_previewPos);
            _previewMaterial = CreateHologramMaterial(color);
            _previewAbility = ability;
            _previewKey = ability + ":" + kind;

            AddPreviewRing();

            switch (ability)
            {
                case "spawn_enemy":
                    AddPreviewCapsule(new UVector3(0f, 0.9f, 0f), new UVector3(0.5f, 0.9f, 0.5f));
                    break;

                case "throw_barrel":
                    AddPreviewCylinder(new UVector3(0f, 0.55f, 0f), new UVector3(0.35f, 0.55f, 0.35f));
                    AddPreviewArrow();
                    break;

                case "telekinesis":
                case "poltergeist":
                    AddPreviewDiamond(new UVector3(0f, 0.9f, 0f), new UVector3(0.4f, 0.4f, 0.4f));
                    break;
            }

            UpdatePreviewTransform();
        }
        catch (Exception ex)
        {
            LogThrottled("preview", ex);
            ClearPreview();
        }
    }

    private void AddPreviewRing()
    {
        var ring = AddPreviewPart(
            PrimitiveType.Cylinder,
            new UVector3(0f, 0.02f, 0f),
            new UVector3(1.2f, 0.015f, 1.2f),
            Quaternion.identity);
        if (ring != null)
        {
            ring.name = "Ring";
        }
    }

    private void AddPreviewCapsule(UVector3 localPos, UVector3 localScale)
    {
        AddPreviewPart(PrimitiveType.Capsule, localPos, localScale, Quaternion.identity);
    }

    private void AddPreviewCylinder(UVector3 localPos, UVector3 localScale)
    {
        AddPreviewPart(PrimitiveType.Cylinder, localPos, localScale, Quaternion.identity);
    }

    private void AddPreviewDiamond(UVector3 localPos, UVector3 localScale)
    {
        var rotation = Quaternion.Euler(0f, 45f, 45f);
        AddPreviewPart(PrimitiveType.Cube, localPos, localScale, rotation);
    }

    private void AddPreviewArrow()
    {
        // Shaft along local +Z, then two chevron wings at the tip.
        AddPreviewPart(
            PrimitiveType.Cube,
            new UVector3(0f, 0.7f, 3f),
            new UVector3(0.09f, 0.09f, 6f),
            Quaternion.identity);

        AddPreviewPart(
            PrimitiveType.Cube,
            new UVector3(0.22f, 0.7f, 5.75f),
            new UVector3(0.08f, 0.08f, 0.9f),
            Quaternion.Euler(0f, 32f, 0f));

        AddPreviewPart(
            PrimitiveType.Cube,
            new UVector3(-0.22f, 0.7f, 5.75f),
            new UVector3(0.08f, 0.08f, 0.9f),
            Quaternion.Euler(0f, -32f, 0f));
    }

    private GameObject? AddPreviewPart(
        PrimitiveType type,
        UVector3 localPos,
        UVector3 localScale,
        Quaternion localRotation)
    {
        if (_previewRoot == null) return null;

        var go = GameObject.CreatePrimitive(type);
        go.name = "Part";

        var collider = go.GetComponent<Collider>();
        if (collider != null) Object.Destroy(collider);

        var transform = go.transform;
        transform.SetParent(_previewRoot.transform, false);
        transform.localPosition = localPos;
        transform.localScale = localScale;
        transform.localRotation = localRotation;

        var renderer = go.GetComponent<MeshRenderer>();
        if (renderer != null)
        {
            if (_previewMaterial != null) renderer.sharedMaterial = _previewMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
        }

        return go;
    }

    private void UpdatePreviewTransform()
    {
        if (_previewRoot == null) return;

        _previewRoot.transform.position = ToVector3(_previewPos);

        if (_previewAbility == "throw_barrel")
        {
            var dir = new UVector3(_previewDir.X, 0f, _previewDir.Z);
            if (dir.sqrMagnitude > 0.0001f)
            {
                _previewRoot.transform.rotation = Quaternion.LookRotation(dir.normalized, UVector3.up);
            }
        }
        else
        {
            _previewRoot.transform.rotation = Quaternion.identity;
        }
    }

    private static Color PreviewColor(string ability)
    {
        return ability switch
        {
            "spawn_enemy" => new Color(1f, 0.36f, 0.36f, 0.34f),
            "throw_barrel" => new Color(1f, 0.7f, 0.28f, 0.34f),
            "telekinesis" => new Color(0.49f, 0.83f, 0.99f, 0.3f),
            "poltergeist" => new Color(0.75f, 0.52f, 0.99f, 0.3f),
            _ => new Color(0.6f, 0.85f, 1f, 0.3f),
        };
    }

    private Material CreateHologramMaterial(Color color)
    {
        // Clone the material that Unity assigns to primitives. This guarantees a
        // shader that actually exists in the player build (URP Lit in Hard Bullet).
        var probe = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Material material;
        try
        {
            var renderer = probe.GetComponent<MeshRenderer>();
            material = renderer != null && renderer.sharedMaterial != null
                ? new Material(renderer.sharedMaterial)
                : new Material(Shader.Find("Universal Render Pipeline/Lit"));
        }
        finally
        {
            Object.Destroy(probe);
        }

        ConfigureHologramMaterial(material, color);
        return material;
    }

    private static void ConfigureHologramMaterial(Material material, Color color)
    {
        try
        {
            if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 1f);
            if (material.HasProperty("_Blend")) material.SetFloat("_Blend", 0f);
            if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (material.HasProperty("_DstBlend"))
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (material.HasProperty("_ZWrite")) material.SetFloat("_ZWrite", 0f);

            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.renderQueue = 3000;

            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            if (material.HasProperty("_EmissionColor"))
            {
                material.EnableKeyword("_EMISSION");
                material.SetColor("_EmissionColor", color * 0.7f);
            }
        }
        catch
        {
            // A missing property on an unknown shader is not worth crashing over.
        }
    }

    private static PVector3 NormalizeDirection(PVector3? dir)
    {
        if (dir == null) return new PVector3(0f, 0f, 1f);

        var length = Mathf.Sqrt(dir.X * dir.X + dir.Z * dir.Z);
        if (length < 0.0001f) return new PVector3(0f, 0f, 1f);

        return new PVector3(dir.X / length, 0f, dir.Z / length);
    }

    // -----------------------------------------------------------------------
    // Abilities
    // -----------------------------------------------------------------------

    public bool SpawnEnemy(PVector3 position, string kind)
    {
        try
        {
            var factory = EnemyFactory.Factory;
            if (factory == null) return false;

            var pos = ToVector3(position);
            var rotation = Quaternion.identity;

            if (TryGetPlayer(out var player))
            {
                var dx = player.Pos.X - pos.x;
                var dz = player.Pos.Z - pos.z;
                if (dx * dx + dz * dz > 0.01f)
                {
                    rotation = Quaternion.LookRotation(new UVector3(dx, 0f, dz), UVector3.up);
                }
            }

            IProduct<EnemyRoot>? product;
            try
            {
                // instantSpawn=false lets EnemyProduct run its normal
                // initialization. The old true/true path skipped skin setup,
                // which left the body invisible while the eyes and mouth still
                // rendered.
                product = factory.GetProduct(pos, rotation, 1f, false, true);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"EnemyFactory.GetProduct не сработал: {ex.Message}");
                return false;
            }

            if (product == null) return false;

            EnemyRoot? enemy = null;
            try
            {
                enemy = product.Product;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"Продукт ещё не инициализирован: {ex.Message}");
            }

            if (enemy != null)
            {
                _enemyKinds[enemy.Pointer] = kind;
            }
            else
            {
                _pendingKinds.Add(new PendingKind
                {
                    Position = pos,
                    Kind = kind,
                    ExpiresAt = Time.time + 4f,
                });
            }

            // Wait until EnemyProduct has finished initialization. Calling
            // InitializeSkin too early leaves the body without a material, so
            // only the eyes/mouth are visible.
            _pendingSkins.Add(new PendingSkin
            {
                Product = product,
                Kind = kind,
                CreatedAt = Time.time,
                ExpiresAt = Time.time + 8f,
            });

            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("spawn", ex);
            return false;
        }
    }

    private void ApplyEnemySkin(EnemyRoot enemy, string kind)
    {
        if (enemy == null) return;

        var ptr = enemy.Pointer;
        if (_skinApplied.Contains(ptr)) return;

        try
        {
            enemy.UseInstantSkinLoading = true;
        }
        catch
        {
            // Optional fast path; the normal routine below still applies skins.
        }

        try
        {
            var product = enemy.GetComponent<EnemyProduct>();
            var skinsChanger = enemy.SkinChanger;
            var setups = Resources.FindObjectsOfTypeAll<EnemySetup>();

            if (product != null && skinsChanger != null && setups.Length > 0)
            {
                var setup = SelectEnemySetup(kind, setups);
                var behavior = FindEnemyBehavior();

                if (behavior != null)
                {
                    var skins = product.GetRandomSkinWithConfig(skinsChanger, setup);
                    var hp = 80f;
                    try
                    {
                        if (enemy.HealthContainer != null) hp = enemy.HealthContainer.CurrentHealth;
                    }
                    catch
                    {
                        // Keep the default if the health container is not ready.
                    }

                    // InjectParameters is what the game's own spawner uses:
                    // it binds the FSM graph, health, scale and skins.
                    var data = new EnemyData(behavior, hp, false, 1f, skins, null, null);
                    enemy.InjectParameters(data);
                    _skinApplied.Add(ptr);
                    _log.LogInfo(
                        $"Враг '{kind}' получил EnemyData и скин из '{setup.name}' " +
                        $"(наборов: {setups.Length}).");
                }
                else
                {
                    product.InitializeSkin(skinsChanger, setup);
                    _skinApplied.Add(ptr);
                    _log.LogInfo(
                        $"Враг '{kind}' получил скин из '{setup.name}' (наборов: {setups.Length}).");
                }
            }
            else if (_skinWarned.Add(ptr))
            {
                _log.LogWarning(
                    $"Не удалось назначить скин врагу '{kind}': " +
                    $"product={product != null}, skinsChanger={skinsChanger != null}, setups={setups.Length}.");
            }
        }
        catch (Exception ex)
        {
            LogThrottled("enemy-skin", ex);
        }

        try
        {
            var renderers = enemy.GetComponentsInChildren<Renderer>(true);
            for (var i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
                if (renderer == null) continue;
                renderer.enabled = true;
                renderer.forceRenderingOff = false;
                if (renderer is SkinnedMeshRenderer skinned)
                {
                    skinned.updateWhenOffscreen = true;
                }
            }
        }
        catch (Exception ex)
        {
            LogThrottled("enemy-renderers", ex);
        }

        ActivateEnemyAI(enemy);
    }

    private void ActivateEnemyAI(EnemyRoot enemy)
    {
        try
        {
            var fsm = enemy.FSMAI;
            if (fsm == null)
            {
                _log.LogWarning("У спавненного врага нет FSMAI — AI не запустится.");
                return;
            }

            fsm.enabled = true;
            if (!enemy.gameObject.activeSelf) enemy.gameObject.SetActive(true);

            // A direct EnemyFactory.GetProduct call does not inject EnemyData,
            // so FSMAI has no graph. Take the behavior template from a real
            // EnemySpawner / loaded FSM asset, like the game's own spawner does.
            var fsmGraph = fsm.graph as FSM;
            if (fsmGraph == null || fsmGraph.allNodes == null || fsmGraph.allNodes.Count == 0)
            {
                var behavior = FindEnemyBehavior();
                if (behavior != null)
                {
                    // Stop the empty runtime graph before replacing it.
                    try
                    {
                        if (fsm.isRunning) fsm.StopBehaviour(false);
                    }
                    catch
                    {
                        // Ignore; the graph may not have started.
                    }

                    fsm.graph = behavior;
                    fsmGraph = fsm.graph as FSM;
                }
            }

            var stateNames = fsmGraph?.GetStateNames();
            var stateList = stateNames != null ? string.Join(",", stateNames) : "";

            // A template can be assigned while its prime node is not set.
            // Without a start state the graph reports running, but no state is
            // entered and the enemy stands still.
            if (fsmGraph != null && fsmGraph.primeNode == null && fsmGraph.allNodes.Count > 0)
            {
                fsmGraph.primeNode = fsmGraph.allNodes[0];
                _log.LogInfo($"AI: назначен primeNode='{fsmGraph.primeNode?.name}'.");
            }

            var wasRunning = fsm.isRunning;
            var wasPaused = fsm.isPaused;

            if (!wasRunning) fsm.StartBehaviour();
            else if (wasPaused) fsm.StartBehaviour();

            if (!fsm.isRunning) fsm.RestartBehaviour();

            var enteredStart = false;
            if (fsmGraph != null && fsmGraph.currentState == null)
            {
                if (fsmGraph.primeNode is FSMState prime)
                {
                    fsmGraph.enterStartStateFlag = true;
                    enteredStart = fsmGraph.EnterState(prime, FSM.TransitionCallMode.Normal);
                }
            }

            _log.LogInfo(
                $"AI врага: running {wasRunning}->{fsm.isRunning}, paused={wasPaused}, " +
                $"initialized={fsm.initialized}, nodes={fsmGraph?.allNodes.Count ?? 0}, " +
                $"prime='{fsmGraph?.primeNode?.name}', entered={enteredStart}, " +
                $"current='{fsmGraph?.currentState?.name}', states='{stateList}', " +
                $"state='{fsm.currentRootStateName}'.");

            var currentStateName = fsmGraph?.currentState?.name ?? "";
            if (string.IsNullOrEmpty(currentStateName) &&
                string.IsNullOrEmpty(fsm.currentRootStateName))
            {
                _log.LogWarning(
                    "AI-граф запущен, но не вошёл в состояние. Нужен дополнительный " +
                    "разбор runtime-графа NodeCanvas.");
            }
        }
        catch (Exception ex)
        {
            LogThrottled("enemy-ai", ex);
        }
    }

    private FSM? FindEnemyBehavior()
    {
        if (_enemyBehavior != null) return _enemyBehavior;

        try
        {
            FSM? best = null;
            var bestScore = 0;
            var seen = new HashSet<IntPtr>();

            void Consider(FSM? candidate, string source)
            {
                if (candidate == null) return;
                if (!seen.Add(candidate.Pointer)) return;

                try
                {
                    var nodes = candidate.allNodes;
                    var nodeCount = nodes?.Count ?? 0;
                    if (nodeCount == 0) return;

                    var names = candidate.GetStateNames();
                    var stateList = "";
                    var score = 0;
                    for (var j = 0; j < names.Length; j++)
                    {
                        var state = names[j] ?? "";
                        if (j > 0) stateList += ",";
                        stateList += state;
                        var lower = state.ToLowerInvariant();
                        if (lower.Contains("chase") ||
                            lower.Contains("attack") ||
                            lower.Contains("search") ||
                            lower.Contains("combat") ||
                            lower.Contains("hunt") ||
                            lower.Contains("aim") ||
                            lower.Contains("shoot") ||
                            lower.Contains("melee") ||
                            lower.Contains("patrol") ||
                            lower.Contains("wander") ||
                            lower.Contains("idle"))
                        {
                            score++;
                        }
                    }

                    _log.LogDebug(
                        $"FSM-кандидат [{source}] '{candidate.name}': узлов {nodeCount}, " +
                        $"prime='{candidate.primeNode?.name}', состояния='{stateList}'.");

                    if (candidate.name.ToLowerInvariant().Contains("soldier")) score += 2;
                    if (candidate.name.ToLowerInvariant().Contains("injured")) score -= 2;
                    if (candidate.name.ToLowerInvariant().Contains("dummy")) score -= 1;

                    if (score > bestScore)
                    {
                        best = candidate;
                        bestScore = score;
                    }
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"FSM-кандидат '{candidate.name}' не прочитан: {ex.Message}");
                }
            }

            var spawners = Object.FindObjectsOfType<EnemySpawner>();
            for (var i = 0; i < spawners.Length; i++)
            {
                if (spawners[i] != null) Consider(spawners[i]._enemyBehavior, "spawner");
            }

            var all = Resources.FindObjectsOfTypeAll<FSM>();
            for (var i = 0; i < all.Length; i++) Consider(all[i], "resource");

            if (best != null)
            {
                _enemyBehavior = best;
                _log.LogInfo($"Выбран AI-шаблон '{best.name}' (совпадений: {bestScore}).");
                return best;
            }

            _log.LogWarning("Не найден FSM с состояниями enemy AI.");
        }
        catch (Exception ex)
        {
            LogThrottled("enemy-ai-find", ex);
        }

        return null;
    }

    private static EnemySetup SelectEnemySetup(string kind, IReadOnlyList<EnemySetup> setups)
    {
        string[] needles = kind switch
        {
            "runner" => new[] { "runner", "fast", "speed" },
            "shooter" => new[] { "shooter", "gun", "range" },
            "heavy" => new[] { "heavy", "tank", "brute" },
            _ => new[] { "grunt", "default", "soldier" },
        };

        for (var i = 0; i < setups.Count; i++)
        {
            var setup = setups[i];
            if (setup == null) continue;
            var name = (setup.name ?? "").ToLowerInvariant();
            for (var j = 0; j < needles.Length; j++)
            {
                if (name.Contains(needles[j], StringComparison.Ordinal)) return setup;
            }
        }

        var index = kind switch
        {
            "runner" => 1,
            "shooter" => 2,
            "heavy" => 3,
            _ => 0,
        };
        return setups[index % setups.Count];
    }

    public bool ThrowBarrel(PVector3 position, PVector3 direction, float speed, float? fuse)
    {
        try
        {
            var barrels = Object.FindObjectsOfType<ExplodingBarrel>();
            ExplodingBarrel? prefab = null;
            for (var i = 0; i < barrels.Length; i++)
            {
                if (barrels[i] != null)
                {
                    prefab = barrels[i];
                    break;
                }
            }

            if (prefab == null) return false;

            var pos = ToVector3(position);
            var horizontal = new UVector3(direction.X, 0f, direction.Z);
            if (horizontal.sqrMagnitude < 0.0001f) horizontal = UVector3.forward;
            horizontal.Normalize();

            var velocity = horizontal * Mathf.Clamp(speed, 4f, 30f) + UVector3.up * 2.2f;
            var rotation = Quaternion.LookRotation(horizontal, UVector3.up);

            try
            {
                var clone = Object.Instantiate(prefab, pos, rotation);
                if (clone != null)
                {
                    clone.transform.position = pos;

                    var body = clone.GetComponent<Rigidbody>();
                    if (body != null)
                    {
                        body.isKinematic = false;
                        body.linearVelocity = velocity;
                        body.angularVelocity = new UVector3(3f, 1.2f, 2.4f);
                    }

                    clone.Trigger();
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"Не удалось клонировать бочку, двигаю существующую: {ex.Message}");
            }

            prefab.transform.position = pos;
            var fallbackBody = prefab.GetComponent<Rigidbody>();
            if (fallbackBody != null)
            {
                fallbackBody.isKinematic = false;
                fallbackBody.linearVelocity = velocity;
            }
            prefab.Trigger();
            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("barrel", ex);
            return false;
        }
    }

    public bool Telekinesis(PVector3 point, int? targetId, float power)
    {
        try
        {
            Rigidbody? target = targetId.HasValue ? FindEnemyBody(targetId.Value) : null;
            target ??= FindNearestBody(point, 9f);
            if (target == null) return false;

            var from = target.transform.position;
            var player = TryGetPlayer(out var info)
                ? new UVector3(info.Pos.X, info.Pos.Y, info.Pos.Z)
                : from + UVector3.forward;

            var direction = player - from;
            direction.y = 0f;
            if (direction.sqrMagnitude < 0.01f) direction = UVector3.forward;
            direction.Normalize();

            var force = direction * Mathf.Clamp(power, 1f, 25f) + UVector3.up * 2.5f;
            target.AddForce(force, ForceMode.Impulse);
            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("telekinesis", ex);
            return false;
        }
    }

    private Rigidbody? FindEnemyBody(int enemyId)
    {
        var enemies = Object.FindObjectsOfType<EnemyRoot>();
        for (var i = 0; i < enemies.Length; i++)
        {
            var enemy = enemies[i];
            if (enemy == null) continue;
            if (!_enemyIds.TryGetValue(enemy.Pointer, out var id) || id != enemyId) continue;

            var body = enemy.GetComponent<Rigidbody>();
            return body != null ? body : enemy.GetComponentInChildren<Rigidbody>();
        }

        return null;
    }

    private Rigidbody? FindNearestBody(PVector3 point, float radius)
    {
        var origin = ToVector3(point);
        var best = (Rigidbody?)null;
        var bestDistance = radius * radius;

        var playerRoot = PlayerRoot.IsInitialized ? PlayerRoot.Instance : null;
        var playerTransform = playerRoot != null ? playerRoot.transform : null;

        var bodies = Object.FindObjectsOfType<Rigidbody>();
        for (var i = 0; i < bodies.Length; i++)
        {
            var body = bodies[i];
            if (body == null || body.isKinematic) continue;

            var transform = body.transform;
            if (transform == null) continue;
            if (playerTransform != null && transform.IsChildOf(playerTransform)) continue;

            var distance = (transform.position - origin).sqrMagnitude;
            if (distance >= bestDistance) continue;

            bestDistance = distance;
            best = body;
        }

        return best;
    }

    public int Poltergeist(PVector3 point, float duration)
    {
        var affected = 0;
        var origin = ToVector3(point);

        try
        {
            var lights = Object.FindObjectsOfType<Light>();
            var chosen = new List<Light>();

            for (var i = 0; i < lights.Length; i++)
            {
                var light = lights[i];
                if (light == null) continue;

                var transform = light.transform;
                if (transform == null) continue;
                if ((transform.position - origin).sqrMagnitude > 225f) continue;

                chosen.Add(light);
                if (chosen.Count >= 12) break;
            }

            if (chosen.Count > 0)
            {
                var effect = new FlickerEffect
                {
                    Lights = chosen.ToArray(),
                    Intensities = new float[chosen.Count],
                    WasEnabled = new bool[chosen.Count],
                    EndsAt = Time.time + Mathf.Clamp(duration, 1f, 10f),
                    NextToggle = 0f,
                };

                for (var i = 0; i < chosen.Count; i++)
                {
                    effect.Intensities[i] = chosen[i].intensity;
                    effect.WasEnabled[i] = chosen[i].enabled;
                }

                _flickers.Add(effect);
                affected += chosen.Count;
            }
        }
        catch (Exception ex)
        {
            LogThrottled("poltergeist-lights", ex);
        }

        try
        {
            var bodies = Object.FindObjectsOfType<Rigidbody>();
            var pushed = 0;

            for (var i = 0; i < bodies.Length && pushed < 8; i++)
            {
                var body = bodies[i];
                if (body == null || body.isKinematic) continue;

                var transform = body.transform;
                if (transform == null) continue;
                if ((transform.position - origin).sqrMagnitude > 64f) continue;

                var force = new UVector3(
                    UnityEngine.Random.Range(-1.5f, 1.5f),
                    UnityEngine.Random.Range(1f, 3f),
                    UnityEngine.Random.Range(-1.5f, 1.5f));

                body.AddForce(force, ForceMode.Impulse);
                pushed++;
            }

            affected += pushed;
        }
        catch (Exception ex)
        {
            LogThrottled("poltergeist-bodies", ex);
        }

        return affected;
    }

    public bool ShowOverlay(string text)
    {
        try
        {
            var value = string.IsNullOrWhiteSpace(text) ? "…" : text.Trim();
            PlayerTextOverlay.SetText(value);
            _overlayClearAt = Time.time + 4f;
            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("overlay", ex);
            return false;
        }
    }

    public bool Manifest(PVector3 position, float duration)
    {
        if (_manifestGo != null) return false;

        try
        {
            // A single primitive sphere looked like a floating lamp. Build a
            // small glowing humanoid instead so the VR player can clearly see
            // the ghost's body, head and eyes.
            var go = new GameObject("HardMultiplayer_Ghost");
            go.layer = 31;
            go.transform.position = ToVector3(position) + UVector3.up * 1.2f;

            var material = CreateHologramMaterial(new Color(0.72f, 0.88f, 1f, 0.78f));
            _manifestMaterials.Add(material);
            try
            {
                if (material.HasProperty("_EmissionColor"))
                {
                    material.EnableKeyword("_EMISSION");
                    material.SetColor("_EmissionColor", new Color(0.45f, 0.72f, 1f) * 1.6f);
                }
            }
            catch
            {
                // Optional shader property.
            }

            AddManifestPart(go, PrimitiveType.Capsule, new UVector3(0f, 0.15f, 0f),
                new UVector3(0.5f, 0.85f, 0.5f), material);
            AddManifestPart(go, PrimitiveType.Sphere, new UVector3(0f, 1.15f, 0f),
                new UVector3(0.52f, 0.52f, 0.52f), material);

            var eyeMaterial = CreateHologramMaterial(new Color(0.03f, 0.06f, 0.1f, 1f));
            _manifestMaterials.Add(eyeMaterial);
            AddManifestPart(go, PrimitiveType.Sphere, new UVector3(-0.16f, 1.2f, 0.43f),
                new UVector3(0.1f, 0.1f, 0.1f), eyeMaterial);
            AddManifestPart(go, PrimitiveType.Sphere, new UVector3(0.16f, 1.2f, 0.43f),
                new UVector3(0.1f, 0.1f, 0.1f), eyeMaterial);

            var light = go.AddComponent<Light>();
            light.type = LightType.Point;
            light.color = new Color(0.55f, 0.75f, 1f, 1f);
            light.range = 10f;
            light.intensity = 2.8f;

            _manifestGo = go;
            _manifestEndsAt = Time.time + Mathf.Clamp(duration, 2f, 20f);
            return true;
        }
        catch (Exception ex)
        {
            LogThrottled("manifest", ex);
            return false;
        }
    }

    private static void AddManifestPart(
        GameObject root,
        PrimitiveType type,
        UVector3 localPos,
        UVector3 localScale,
        Material material)
    {
        var part = GameObject.CreatePrimitive(type);
        part.name = "GhostPart";
        part.layer = 31;

        var collider = part.GetComponent<Collider>();
        if (collider != null) Object.Destroy(collider);

        var transform = part.transform;
        transform.SetParent(root.transform, false);
        transform.localPosition = localPos;
        transform.localScale = localScale;

        var renderer = part.GetComponent<MeshRenderer>();
        if (renderer != null)
        {
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
        }
    }

    // -----------------------------------------------------------------------
    // Timed effects
    // -----------------------------------------------------------------------

    public void UpdateEffects(float now, out bool manifestEnded)
    {
        manifestEnded = false;

        for (var i = _pendingSkins.Count - 1; i >= 0; i--)
        {
            var pending = _pendingSkins[i];
            if (now >= pending.ExpiresAt)
            {
                _pendingSkins.RemoveAt(i);
                continue;
            }

            try
            {
                var enemy = pending.Product?.Product;
                if (enemy == null) continue;

                var product = enemy.GetComponent<EnemyProduct>();
                if (product != null &&
                    !product.IsReadyForSetup &&
                    !product.IsReadyForUse &&
                    now - pending.CreatedAt < 0.75f)
                {
                    continue;
                }

                _enemyKinds[enemy.Pointer] = pending.Kind;
                ApplyEnemySkin(enemy, pending.Kind);
                _pendingSkins.RemoveAt(i);
            }
            catch (Exception ex)
            {
                _log.LogDebug($"Ожидание врага: {ex.Message}");
            }
        }

        if (_overlayClearAt > 0f && now >= _overlayClearAt)
        {
            _overlayClearAt = 0f;
            try
            {
                PlayerTextOverlay.ClearText();
            }
            catch (Exception ex)
            {
                LogThrottled("overlay", ex);
            }
        }

        for (var i = _flickers.Count - 1; i >= 0; i--)
        {
            var effect = _flickers[i];
            if (now >= effect.EndsAt)
            {
                for (var j = 0; j < effect.Lights.Length; j++)
                {
                    var light = effect.Lights[j];
                    if (light == null) continue;
                    light.enabled = effect.WasEnabled[j];
                    light.intensity = effect.Intensities[j];
                }
                _flickers.RemoveAt(i);
                continue;
            }

            if (now < effect.NextToggle) continue;
            effect.NextToggle = now + UnityEngine.Random.Range(0.04f, 0.16f);

            for (var j = 0; j < effect.Lights.Length; j++)
            {
                var light = effect.Lights[j];
                if (light == null) continue;

                var on = UnityEngine.Random.value > 0.35f;
                light.enabled = on;
                light.intensity = on ? effect.Intensities[j] * UnityEngine.Random.Range(0.4f, 1.3f) : 0f;
            }
        }

        if (_previewRoot != null)
        {
            if (now >= _previewUntil)
            {
                ClearPreview();
            }
            else
            {
                var pulse = 1f + Mathf.Sin(now * 6f) * 0.03f;
                _previewRoot.transform.localScale = new UVector3(pulse, pulse, pulse);
            }
        }

        if (_manifestGo != null)
        {
            if (now >= _manifestEndsAt)
            {
                Object.Destroy(_manifestGo);
                _manifestGo = null;
                ClearManifestMaterials();
                manifestEnded = true;
            }
            else if (_ghostPos is { } ghost)
            {
                _manifestGo.transform.position = ToVector3(ghost) + UVector3.up * 1.2f;
            }
        }
    }

    public void Cleanup()
    {
        ClearPreview();

        if (_manifestGo != null)
        {
            try
            {
                Object.Destroy(_manifestGo);
            }
            catch
            {
                // ignore
            }
            _manifestGo = null;
        }
        ClearManifestMaterials();

        DisposeCameras();
        _pendingSkins.Clear();
        _skinApplied.Clear();
        _skinWarned.Clear();

        foreach (var effect in _flickers)
        {
            for (var i = 0; i < effect.Lights.Length; i++)
            {
                var light = effect.Lights[i];
                if (light == null) continue;
                light.enabled = effect.WasEnabled[i];
                light.intensity = effect.Intensities[i];
            }
        }
        _flickers.Clear();

        try
        {
            PlayerTextOverlay.ClearText();
        }
        catch
        {
            // ignore
        }
    }

    // -----------------------------------------------------------------------
    // World helpers
    // -----------------------------------------------------------------------

    public float SnapToGround(float x, float y, float z)
    {
        try
        {
            // Start close above the aim point: a high origin can hit a roof and
            // snap the hologram onto the ceiling instead of the floor.
            var origin = new UVector3(x, y + 2f, z);
            var hits = Physics.RaycastAll(
                origin,
                UVector3.down,
                60f,
                ~0,
                QueryTriggerInteraction.Ignore);

            Transform? player = null;
            try
            {
                if (PlayerRoot.IsInitialized && PlayerRoot.Instance != null)
                {
                    player = PlayerRoot.Instance.transform;
                }
            }
            catch
            {
                // ignore
            }

            var best = float.MaxValue;
            var bestY = y;
            var found = false;

            for (var i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                if (hit.collider == null) continue;
                if (player != null && hit.collider.transform.IsChildOf(player)) continue;
                if (hit.distance >= best) continue;

                best = hit.distance;
                bestY = hit.point.y;
                found = true;
            }

            if (found) return bestY + 0.05f;
        }
        catch (Exception ex)
        {
            LogThrottled("ground", ex);
        }

        return y;
    }

    public string GetSceneName()
    {
        try
        {
            return SceneManager.GetActiveScene().name;
        }
        catch
        {
            return "";
        }
    }

    public MapData ScanMap(PVector3 playerPos, string scene)
    {
        var walls = new List<MapWall>();
        var minX = playerPos.X - 20f;
        var maxX = playerPos.X + 20f;
        var minZ = playerPos.Z - 20f;
        var maxZ = playerPos.Z + 20f;
        var floorY = playerPos.Y;

        try
        {
            var boxes = Object.FindObjectsOfType<BoxCollider>();
            for (var i = 0; i < boxes.Length && walls.Count < 700; i++)
            {
                var box = boxes[i];
                if (box == null || box.isTrigger) continue;

                var layer = box.gameObject.layer;
                if (layer == 2) continue;

                var layerName = LayerMask.LayerToName(layer);
                if (layerName.Contains("Player", StringComparison.OrdinalIgnoreCase) ||
                    layerName.Contains("Enemy", StringComparison.OrdinalIgnoreCase) ||
                    layerName.Contains("Water", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var bounds = box.bounds;
                var size = bounds.size;

                if (size.y < 1.2f) continue;
                if (size.x < 0.25f || size.z < 0.25f) continue;
                if (size.x > 80f || size.z > 80f) continue;

                var center = bounds.center;
                if (center.y > playerPos.Y + 15f || center.y < playerPos.Y - 15f) continue;

                walls.Add(new MapWall
                {
                    X = center.x,
                    Y = center.y,
                    Z = center.z,
                    W = size.x,
                    H = size.y,
                    D = size.z,
                });

                floorY = Mathf.Min(floorY, bounds.min.y);

                minX = Mathf.Min(minX, center.x - size.x * 0.5f);
                maxX = Mathf.Max(maxX, center.x + size.x * 0.5f);
                minZ = Mathf.Min(minZ, center.z - size.z * 0.5f);
                maxZ = Mathf.Max(maxZ, center.z + size.z * 0.5f);
            }
        }
        catch (Exception ex)
        {
            LogThrottled("map", ex);
        }

        return new MapData
        {
            Scene = scene,
            Bounds = new MapBounds
            {
                MinX = minX - 4f,
                MinZ = minZ - 4f,
                MaxX = maxX + 4f,
                MaxZ = maxZ + 4f,
            },
            FloorY = floorY,
            Walls = walls,
            Image = null,
        };
    }

    private void LogThrottled(string area, Exception ex)
    {
        var now = Time.time;
        var text = $"{area}: {ex.GetType().Name}: {ex.Message}";
        if (text == _lastError && now - _lastErrorAt < 10f) return;

        _lastError = text;
        _lastErrorAt = now;
        _log.LogWarning($"Hard Multiplayer API error ({text})");
    }

    public static UVector3 ToVector3(PVector3 value)
    {
        return new UVector3(value.X, value.Y, value.Z);
    }

    public static PVector3 ToProtocol(UVector3 value)
    {
        return new PVector3(value.x, value.y, value.z);
    }
}
