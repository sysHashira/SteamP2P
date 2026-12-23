// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hkmp.Game.Settings;
using Hkmp.Game.SkinTransfer;
using Hkmp.Networking.Client;
using Hkmp.Networking.Packet.Data;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Skin;

/// <summary>
/// A skin of a remote player that was assembled from files received over the network (or found in the cache).
/// </summary>
internal class NetworkPlayerSkin {
    /// <summary>
    /// The knight and sprint textures.
    /// </summary>
    public PlayerSkin Body;

    /// <summary>
    /// The key under which <see cref="EffectSkinner"/> knows this skin ("net:" + part of the manifest key), null
    /// while effect files are still missing (effects then look as without network skin).
    /// </summary>
    public string EffectSkinKey;

    /// <summary>
    /// Key of the set of files of the skin.
    /// </summary>
    public string ManifestKey;

    /// <summary>
    /// Whether all files of the skin are available.
    /// </summary>
    public bool Complete;

    /// <summary>
    /// The name of the skin.
    /// </summary>
    public string Name;

    /// <summary>
    /// The files of the skin by file name.
    /// </summary>
    public Dictionary<string, SkinFileEntry> Files;
}

/// <summary>
/// Client side of the skin file transfer (fork feature). Announces the local skin (its files with SHA-256 hashes) to
/// the server and uploads files the server asks for; for remote players whose skin is not installed locally (or
/// differs from the local skin with the same name), downloads the missing files through the server into
/// Mods/HKMP/SkinCache/&lt;sha256&gt;.png and gives the player the downloaded body textures and effect textures.
/// </summary>
internal class SkinTransferClient {
    private const int TickMs = 15;
    private const long LocalSkinCheckMs = 1000;
    private const long CapabilityRetryMs = 3000;
    private const int CapabilityRetries = 5;
    private const long MaxCacheDirBytes = 512L * 1024 * 1024;
    private const long PrunedCacheDirBytes = 384L * 1024 * 1024;
    private const long ChatMinBytes = 512 * 1024;

    /// <summary>
    /// How often the download of a file is started before giving up on it.
    /// </summary>
    private const int MaxDownloadAttempts = 3;

    /// <summary>
    /// Files of the knight body, always sent first.
    /// </summary>
    private static readonly string[] BodyFiles = ["Knight.png", "Sprint.png"];

    /// <summary>
    /// Custom Knight files that are never shown on other players (HUD, inventory, companions), not sent.
    /// </summary>
    private static readonly HashSet<string> ExcludedFiles = new(StringComparer.OrdinalIgnoreCase) {
        "HUD.png", "OrbFull.png", "Geo.png", "Icon.png", "Compass.png", "Inventory.png", "orbicon.png",
        "SkullLeft.png", "SkullRight.png", "ShadeOrb.png", "Hatchling.png", "Weaver.png", "Grimm.png",
        "DreamArrival.png"
    };

    /// <summary>
    /// Effect files that are tried when Custom Knight's skinable list cannot be read.
    /// </summary>
    private static readonly string[] FallbackEffectFiles = [
        "VS.png", "VoidSpells.png", "Wraiths.png", "Beam.png", "SDCrystalBurst.png", "ShadowDashBlobs.png",
        "DoubleJFeather.png", "Shield.png", "HitPt.png", "Unn.png", "Baldur.png", "Liquid.png", "Leak.png",
        "DungRecharge.png", "Webbed.png"
    ];

    private readonly NetClient _netClient;
    private readonly PlayerManager _playerManager;
    private readonly Dictionary<ushort, ClientPlayerData> _playerData;
    private readonly ModSettings _modSettings;

    /// <summary>
    /// Lock for the state shared by the main thread and the pump timer (connection, uploads, downloads).
    /// </summary>
    private readonly object _lock = new();

    private string _cacheDir;
    private Timer _timer;

    // Shared state, under _lock
    private bool _connected;
    private bool _serverCapable;
    private int _capabilityTries;
    private long _lastCapabilityMs;
    private long _lastLocalCheckMs;
    private bool _localCheckPending;
    private uint _revision;
    private uint _sentRevision;
    private Dictionary<string, byte[]> _localFiles = new();
    private Dictionary<string, byte[]> _previousLocalFiles = new();
    private readonly HashSet<string> _uploadLogged = new();
    private readonly SkinBlockUploader _uploader = new();
    private readonly List<QueuedFile> _downloadQueue = new();
    private QueuedFile _activeFile;
    private SkinFileDownload _activeDownload;
    private readonly HashSet<string> _failedKeys = new();

    // Main thread state
    private string _lastLocalKey;
    private List<string> _effectFileNames;
    private readonly Dictionary<ushort, RemoteSkin> _remoteSkins = new();
    private readonly Dictionary<string, NetworkPlayerSkin> _readySkins = new();
    private readonly Dictionary<string, NetworkPlayerSkin> _readyByEffectKey = new();
    private readonly HashSet<string> _loading = new();

    private enum RemoteState {
        /// <summary>Comparing with an installed skin of the same name.</summary>
        Checking,
        /// <summary>Files are being downloaded, nothing is shown yet.</summary>
        Downloading,
        /// <summary>The body is shown, effect files are still being downloaded.</summary>
        BodyReady,
        /// <summary>All files are available.</summary>
        Ready,
        /// <summary>Identical to the installed skin with the same name, which is used as before.</summary>
        LocalMatch,
        Failed
    }

    private class RemoteSkin {
        public ushort PlayerId;
        public SkinTransferMessage Announce;
        public string ManifestKey;
        public RemoteState State;
        public bool HadDownloads;
    }

    private class QueuedFile {
        public SkinFileEntry Entry;
        public string Key;
        public string Display;
        public int Attempts;
    }

    public SkinTransferClient(
        NetClient netClient,
        PlayerManager playerManager,
        Dictionary<ushort, ClientPlayerData> playerData,
        ModSettings modSettings
    ) {
        _netClient = netClient;
        _playerManager = playerManager;
        _playerData = playerData;
        _modSettings = modSettings;
    }

    /// <summary>
    /// Set up the cache directory and the hooks into the skin manager and effect skinner. Main thread.
    /// </summary>
    public void Initialize() {
        try {
            var modsFolder = SystemInfo.operatingSystemFamily == OperatingSystemFamily.MacOSX
                ? Path.GetFullPath($"{Application.dataPath}/Resources/Data/Managed/Mods")
                : Path.GetFullPath($"{Application.dataPath}/Managed/Mods");
            _cacheDir = Path.Combine(Path.Combine(modsFolder, "HKMP"), "SkinCache");
            Directory.CreateDirectory(_cacheDir);

            var cacheDir = _cacheDir;
            Task.Run(() => PruneCache(cacheDir));
        } catch (Exception e) {
            Logger.Error($"Skin transfer: could not create the skin cache directory, skin transfer disabled:\n{e}");
            _cacheDir = null;
            return;
        }

        _playerManager.SkinManager.NetworkSkinResolver = Resolve;
        EffectSkinner.NetworkSkinFile = ReadNetworkSkinFile;

        _netClient.ConnectEvent += _ => OnConnect();
        _netClient.DisconnectEvent += OnDisconnect;
    }

    #region Connection

    private void OnConnect() {
        if (_cacheDir == null) {
            return;
        }

        lock (_lock) {
            ResetSession();
            _connected = true;

            if (!_modSettings.SkinTransfer) {
                Logger.Info("Skin transfer: disabled in the mod settings");
                return;
            }

            SendCapability();
            _timer ??= new Timer(_ => Tick(), null, TickMs, TickMs);
        }

        _lastLocalKey = null;
    }

    private void OnDisconnect() {
        lock (_lock) {
            ResetSession();
            _connected = false;
            _timer?.Dispose();
            _timer = null;
        }

        RunOnMainThread(() => {
            _remoteSkins.Clear();
            _lastLocalKey = null;
        });
    }

    private void ResetSession() {
        _serverCapable = false;
        _capabilityTries = 0;
        _localCheckPending = false;
        _lastLocalCheckMs = 0;
        _localFiles = new Dictionary<string, byte[]>();
        _previousLocalFiles = new Dictionary<string, byte[]>();
        _uploadLogged.Clear();
        _uploader.Clear();
        _downloadQueue.Clear();
        _activeFile = null;
        _activeDownload = null;
        _failedKeys.Clear();
    }

    private void SendCapability() {
        _netClient.UpdateManager.AddSkinTransferCapability();
        _capabilityTries++;
        _lastCapabilityMs = SkinTransferUtil.NowMs;
    }

    /// <summary>
    /// The server confirmed that it supports the skin transfer. Main thread.
    /// </summary>
    public void OnServerCapable() {
        lock (_lock) {
            if (!_connected || _serverCapable || !_modSettings.SkinTransfer) {
                return;
            }

            _serverCapable = true;
            _lastLocalCheckMs = 0;
        }

        Logger.Info("Skin transfer: the server supports skin transfer");
    }

    #endregion

    #region Pump

    private void Tick() {
        try {
            lock (_lock) {
                if (!_connected) {
                    return;
                }

                var now = SkinTransferUtil.NowMs;

                if (!_serverCapable) {
                    if (_capabilityTries < CapabilityRetries && now - _lastCapabilityMs > CapabilityRetryMs) {
                        SendCapability();
                    }

                    return;
                }

                if (!_localCheckPending && now - _lastLocalCheckMs > LocalSkinCheckMs) {
                    _localCheckPending = true;
                    _lastLocalCheckMs = now;
                    RunOnMainThread(CheckLocalSkin);
                }

                TickDownload(now);

                if (_uploader.Count > 0) {
                    _uploader.Pump(GetLocalBlock, _netClient.UpdateManager.AddSkinTransferMessage);
                }
            }
        } catch (Exception e) {
            Logger.Error($"Skin transfer: exception in client tick:\n{e}");
        }
    }

    private void TickDownload(long now) {
        if (_activeDownload == null) {
            while (_downloadQueue.Count > 0) {
                var next = _downloadQueue[0];
                _downloadQueue.RemoveAt(0);
                if (_failedKeys.Contains(next.Key) || IsCached(next.Entry)) {
                    continue;
                }

                next.Attempts++;
                _activeFile = next;
                _activeDownload = new SkinFileDownload(next.Entry.Hash, (int) next.Entry.Size);
                Logger.Info(
                    $"Skin transfer: downloading '{next.Display}' ({SkinTransferUtil.FormatSize(next.Entry.Size)})");
                break;
            }
        }

        if (_activeDownload == null) {
            return;
        }

        if (_activeDownload.IsStalled(now)) {
            if (_activeFile.Attempts < MaxDownloadAttempts) {
                // Try again after the other files
                Logger.Warn($"Skin transfer: download of '{_activeFile.Display}' stalled, trying again later");
                _downloadQueue.Add(_activeFile);
                _activeDownload = null;
                _activeFile = null;
                return;
            }

            Logger.Warn($"Skin transfer: download of '{_activeFile.Display}' stalled");
            FailActiveDownload();
            return;
        }

        foreach (var request in _activeDownload.CollectRequests(now)) {
            _netClient.UpdateManager.AddSkinTransferMessage(request);
        }
    }

    private void FailActiveDownload() {
        var key = _activeDownload.Key;
        _failedKeys.Add(key);
        _activeDownload = null;
        _activeFile = null;
        RunOnMainThread(() => OnDownloadFailed(key));
    }

    private (byte[] Data, uint FileSize)? GetLocalBlock(string key, uint index) {
        if (!_localFiles.TryGetValue(key, out var file) && !_previousLocalFiles.TryGetValue(key, out file)) {
            return null;
        }

        var block = SkinFileDownload.Slice(file, index);
        return block == null ? null : (block, (uint) file.Length);
    }

    #endregion

    #region Messages

    /// <summary>
    /// Handle a skin transfer message from the server. Main thread.
    /// </summary>
    public void OnMessage(SkinTransferMessage message) {
        lock (_lock) {
            if (!_connected || !_modSettings.SkinTransfer) {
                return;
            }

            // Only a server that supports the transfer sends these, also if its confirmation got lost
            if (!_serverCapable) {
                _serverCapable = true;
                _lastLocalCheckMs = 0;
            }

            switch (message.Type) {
                case SkinTransferMessageType.Request:
                    OnRequest(message);
                    return;
                case SkinTransferMessageType.Block:
                    OnBlock(message);
                    return;
                case SkinTransferMessageType.Unavailable:
                    OnUnavailable(message);
                    return;
            }
        }

        if (message.Type == SkinTransferMessageType.Announce) {
            OnAnnounce(message);
        }
    }

    private void OnRequest(SkinTransferMessage request) {
        if (request.Hash == null || request.Hash.Length != SkinTransferMessage.HashLength) {
            return;
        }

        var key = SkinTransferUtil.ToHex(request.Hash);
        if (!_localFiles.TryGetValue(key, out var file) && !_previousLocalFiles.TryGetValue(key, out file)) {
            _netClient.UpdateManager.AddSkinTransferMessage(new SkinTransferMessage {
                Type = SkinTransferMessageType.Unavailable,
                Hash = request.Hash
            });
            return;
        }

        if (_uploadLogged.Add(key)) {
            Logger.Info($"Skin transfer: uploading a skin file ({SkinTransferUtil.FormatSize(file.Length)}) to the server");
        }

        var blockCount = SkinTransferUtil.BlockCount(file.Length);
        var end = (long) request.BlockIndex + request.Count;
        for (var block = (long) request.BlockIndex; block < end && block < blockCount; block++) {
            _uploader.Enqueue(request.Hash, key, (uint) block);
        }
    }

    private void OnBlock(SkinTransferMessage block) {
        if (_activeDownload == null || block.Hash == null ||
            !SkinTransferUtil.HashEquals(block.Hash, _activeDownload.Hash)) {
            return;
        }

        if (!_activeDownload.OnBlock(block.BlockIndex, block.FileSize, block.Data) || !_activeDownload.IsComplete) {
            return;
        }

        var download = _activeDownload;
        var file = _activeFile;
        _activeDownload = null;
        _activeFile = null;

        var path = CachePath(download.Hash);
        Task.Run(() => FinishDownload(download, file, path));
    }

    private void OnUnavailable(SkinTransferMessage message) {
        if (message.Hash == null) {
            return;
        }

        var key = SkinTransferUtil.ToHex(message.Hash);
        if (_activeDownload != null && _activeDownload.Key == key) {
            Logger.Warn($"Skin transfer: the server cannot provide '{_activeFile.Display}'");
            FailActiveDownload();
            return;
        }

        if (_failedKeys.Add(key)) {
            _downloadQueue.RemoveAll(file => file.Key == key);
            RunOnMainThread(() => OnDownloadFailed(key));
        }
    }

    /// <summary>
    /// Verify and store a completed download. Worker thread.
    /// </summary>
    private void FinishDownload(SkinFileDownload download, QueuedFile file, string path) {
        var ok = false;
        try {
            if (download.Verify()) {
                WriteCacheFile(path, download.Data);
                ok = true;

                var seconds = System.Math.Max(0.001, (SkinTransferUtil.NowMs - download.StartedAtMs) / 1000.0);
                Logger.Info(
                    $"Skin transfer: received '{file.Display}' ({SkinTransferUtil.FormatSize(download.Size)}) in " +
                    $"{seconds:0.0} s ({download.Size / 1024.0 / seconds:0} KB/s)");
            } else {
                Logger.Warn($"Skin transfer: '{file.Display}' does not match its hash or is not a PNG file");
            }
        } catch (Exception e) {
            Logger.Error($"Skin transfer: could not store '{file.Display}':\n{e}");
        }

        var key = download.Key;
        if (!ok) {
            lock (_lock) {
                _failedKeys.Add(key);
            }
        }

        RunOnMainThread(() => {
            if (ok) {
                OnFileCached();
            } else {
                OnDownloadFailed(key);
            }
        });
    }

    #endregion

    #region Remote skins (main thread)

    private void OnAnnounce(SkinTransferMessage announce) {
        var playerId = announce.PlayerId;
        if (_remoteSkins.TryGetValue(playerId, out var existing) && existing.Announce.Revision >= announce.Revision) {
            return;
        }

        if (announce.Files.Count == 0) {
            if (_remoteSkins.Remove(playerId)) {
                _playerManager.RefreshPlayerSkin(playerId);
            }

            return;
        }

        if (!SkinTransferUtil.IsValidAnnounce(announce, out var reason)) {
            Logger.Warn($"Skin transfer: ignoring skin announcement for player {playerId}: {reason}");
            return;
        }

        var remote = new RemoteSkin {
            PlayerId = playerId,
            Announce = announce,
            ManifestKey = SkinTransferUtil.ManifestKey(announce),
            State = RemoteState.Checking
        };
        _remoteSkins[playerId] = remote;

        Logger.Info(
            $"Skin transfer: player {playerId} uses skin '{announce.SkinName}' (network ID {announce.NetworkSkinId}, " +
            $"{announce.Files.Count} files)");

        if (_readySkins.ContainsKey(remote.ManifestKey) || announce.Files.All(IsCached)) {
            BeginDownloads(remote);
            return;
        }

        if (!TryCheckLocalSkin(remote)) {
            BeginDownloads(remote);
        }
    }

    /// <summary>
    /// If a Custom Knight skin with the same name is installed, compare its files with the announced ones on a
    /// worker thread: identical skins are shown from the local skin, identical files are copied into the cache.
    /// </summary>
    private bool TryCheckLocalSkin(RemoteSkin remote) {
        var name = remote.Announce.SkinName;
        // The installed skin is only shown through the regular path if the network skin ID also refers to it
        if (!SkinManager.UsesCustomKnight || string.IsNullOrEmpty(name) ||
            SkinManager.GetNetworkSkinId(name) != remote.Announce.NetworkSkinId ||
            CustomKnightBridge.GetSkins().All(skin => skin.Id != name)) {
            return false;
        }

        var local = new List<(SkinFileEntry Entry, byte[] Data)>();
        foreach (var file in remote.Announce.Files) {
            var data = CustomKnightBridge.GetSkinFile(name, file.Name);
            if (data != null && data.Length == file.Size) {
                local.Add((file, data));
            }
        }

        if (local.Count == 0) {
            return false;
        }

        var total = remote.Announce.Files.Count;
        var paths = local.Select(pair => CachePath(pair.Entry.Hash)).ToList();
        Task.Run(() => {
            var matched = new List<int>();
            for (var i = 0; i < local.Count; i++) {
                if (SkinTransferUtil.HashEquals(SkinTransferUtil.Sha256(local[i].Data), local[i].Entry.Hash)) {
                    matched.Add(i);
                }
            }

            var all = matched.Count == total;
            if (!all) {
                foreach (var i in matched) {
                    try {
                        if (!File.Exists(paths[i])) {
                            WriteCacheFile(paths[i], local[i].Data);
                        }
                    } catch (Exception e) {
                        Logger.Warn($"Skin transfer: could not copy '{local[i].Entry.Name}' into the cache: {e.Message}");
                    }
                }
            }

            var count = matched.Count;
            RunOnMainThread(() => OnLocalSkinChecked(remote, all, count));
        });

        return true;
    }

    private void OnLocalSkinChecked(RemoteSkin remote, bool all, int matched) {
        if (!IsCurrent(remote)) {
            return;
        }

        if (all) {
            remote.State = RemoteState.LocalMatch;
            Logger.Info($"Skin transfer: skin '{remote.Announce.SkinName}' of player {remote.PlayerId} is " +
                        "identical to the installed one");
            return;
        }

        Logger.Info(
            $"Skin transfer: installed skin '{remote.Announce.SkinName}' differs from the one of player " +
            $"{remote.PlayerId} ({matched}/{remote.Announce.Files.Count} files identical)");
        BeginDownloads(remote);
    }

    /// <summary>
    /// Queue the files of a skin that are not cached yet and show whatever is available already.
    /// </summary>
    private void BeginDownloads(RemoteSkin remote) {
        remote.State = RemoteState.Downloading;

        var missing = remote.Announce.Files.Where(file => !IsCached(file)).ToList();
        if (missing.Count > 0) {
            long bytes = 0;
            var failed = false;

            lock (_lock) {
                foreach (var file in missing) {
                    var key = SkinTransferUtil.ToHex(file.Hash);
                    if (_failedKeys.Contains(key)) {
                        failed = true;
                        break;
                    }

                    bytes += file.Size;
                    if (_activeDownload?.Key == key || _downloadQueue.Any(queued => queued.Key == key)) {
                        continue;
                    }

                    _downloadQueue.Add(new QueuedFile {
                        Entry = file,
                        Key = key,
                        Display = $"{remote.Announce.SkinName}/{file.Name}"
                    });
                }
            }

            if (failed) {
                remote.State = RemoteState.Failed;
                NotifyFailed(remote);
                return;
            }

            remote.HadDownloads = true;
            Logger.Info(
                $"Skin transfer: downloading {missing.Count} files ({SkinTransferUtil.FormatSize(bytes)}) of skin " +
                $"'{remote.Announce.SkinName}' of player {remote.PlayerId}");
            if (bytes >= ChatMinBytes) {
                AddChatMessage(
                    $"Загрузка скина «{remote.Announce.SkinName}» игрока {GetUsername(remote.PlayerId)} " +
                    $"({FormatSizeRu(bytes)})...");
            }
        }

        Advance(remote);
    }

    /// <summary>
    /// Move a downloading skin forward: load the body textures as soon as the body files are cached (the body is
    /// shown while the effect files are still downloading), and complete the skin when all files are cached.
    /// </summary>
    private void Advance(RemoteSkin remote) {
        if (remote.State is not (RemoteState.Downloading or RemoteState.BodyReady)) {
            return;
        }

        var all = remote.Announce.Files.All(IsCached);
        if (_readySkins.TryGetValue(remote.ManifestKey, out var skin)) {
            if (all && !skin.Complete) {
                CompleteSkin(skin);
            }

            var state = skin.Complete ? RemoteState.Ready : RemoteState.BodyReady;
            if (state == remote.State) {
                return;
            }

            remote.State = state;
            _playerManager.RefreshPlayerSkin(remote.PlayerId);

            if (state == RemoteState.Ready && remote.HadDownloads) {
                AddChatMessage($"Скин «{remote.Announce.SkinName}» игрока {GetUsername(remote.PlayerId)} загружен");
            }

            return;
        }

        var bodyCached = remote.Announce.Files
            .Where(file => BodyFiles.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
            .ToList() is { Count: > 0 } bodyFiles && bodyFiles.All(IsCached);
        if (all || bodyCached) {
            StartLoading(remote);
        }
    }

    private void OnFileCached() {
        // Effects whose file was not there yet were shown as vanilla, look for their files again
        EffectSkinner.ForgetMissingNetworkFiles();

        foreach (var remote in _remoteSkins.Values.ToList()) {
            Advance(remote);
        }
    }

    private void OnDownloadFailed(string key) {
        foreach (var remote in _remoteSkins.Values.ToList()) {
            if (remote.State is not (RemoteState.Downloading or RemoteState.BodyReady) ||
                remote.Announce.Files.All(file => SkinTransferUtil.ToHex(file.Hash) != key)) {
                continue;
            }

            if (remote.State == RemoteState.BodyReady) {
                // The body is shown already, only (some of) the effects stay as they are
                Logger.Warn($"Skin transfer: effects of skin '{remote.Announce.SkinName}' of player " +
                            $"{remote.PlayerId} are incomplete");
                continue;
            }

            remote.State = RemoteState.Failed;
            NotifyFailed(remote);
        }
    }

    private void NotifyFailed(RemoteSkin remote) {
        Logger.Warn($"Skin transfer: could not get skin '{remote.Announce.SkinName}' of player {remote.PlayerId}");
        AddChatMessage(
            $"Не удалось загрузить скин «{remote.Announce.SkinName}» игрока {GetUsername(remote.PlayerId)}");
    }

    /// <summary>
    /// Load the body textures of a skin from the cache (read and verified on a worker thread).
    /// </summary>
    private void StartLoading(RemoteSkin remote) {
        if (!_loading.Add(remote.ManifestKey)) {
            return;
        }

        var announce = remote.Announce;
        var manifestKey = remote.ManifestKey;
        var body = new List<(SkinFileEntry Entry, string Path)>();
        foreach (var name in BodyFiles) {
            var entry = announce.Files.FirstOrDefault(file =>
                string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase));
            if (entry != null) {
                body.Add((entry, CachePath(entry.Hash)));
            }
        }

        Task.Run(() => {
            var data = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var ok = true;
            try {
                foreach (var (entry, path) in body) {
                    var bytes = File.ReadAllBytes(path);
                    if (!SkinTransferUtil.HashEquals(SkinTransferUtil.Sha256(bytes), entry.Hash)) {
                        Logger.Warn($"Skin transfer: cached '{entry.Name}' is corrupt, deleting it");
                        File.Delete(path);
                        ok = false;
                        continue;
                    }

                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    data[entry.Name] = bytes;
                }
            } catch (Exception e) {
                Logger.Error($"Skin transfer: could not read cached skin files:\n{e}");
                ok = false;
            }

            RunOnMainThread(() => FinishLoading(manifestKey, announce, ok ? data : null));
        });
    }

    private void FinishLoading(string manifestKey, SkinTransferMessage announce, Dictionary<string, byte[]> data) {
        _loading.Remove(manifestKey);

        var players = _remoteSkins.Values.Where(remote => remote.ManifestKey == manifestKey).ToList();
        if (data == null) {
            foreach (var remote in players) {
                if (remote.State is RemoteState.Downloading or RemoteState.BodyReady) {
                    remote.State = RemoteState.Failed;
                    NotifyFailed(remote);
                }
            }

            return;
        }

        var body = new PlayerSkin();
        if (data.TryGetValue("Knight.png", out var knight) && LoadTexture(knight) is { } knightTexture) {
            body.SetKnightTexture(knightTexture);
        }

        if (data.TryGetValue("Sprint.png", out var sprint) && LoadTexture(sprint) is { } sprintTexture) {
            body.SetSprintTexture(sprintTexture);
        }

        // The effect key is set right away, so every effect is shown as soon as its own file has arrived
        var skin = new NetworkPlayerSkin {
            Body = body,
            ManifestKey = manifestKey,
            Name = announce.SkinName,
            EffectSkinKey = EffectSkinner.NetworkSkinPrefix + manifestKey.Substring(0, 16),
            Files = announce.Files.ToDictionary(file => file.Name, file => file, StringComparer.OrdinalIgnoreCase)
        };
        _readySkins[manifestKey] = skin;
        _readyByEffectKey[skin.EffectSkinKey] = skin;
        Logger.Info($"Skin transfer: body textures of skin '{announce.SkinName}' loaded");

        foreach (var remote in players) {
            Advance(remote);
        }
    }

    /// <summary>
    /// All files of a skin are cached.
    /// </summary>
    private void CompleteSkin(NetworkPlayerSkin skin) {
        skin.Complete = true;
        Logger.Info($"Skin transfer: skin '{skin.Name}' is complete ({skin.Files.Count} files)");
    }

    private static Texture2D LoadTexture(byte[] bytes) {
        var texture = new Texture2D(1, 1);
        if (texture.LoadImage(bytes, true)) {
            return texture;
        }

        Object.Destroy(texture);
        return null;
    }

    private bool IsCurrent(RemoteSkin remote) {
        return _remoteSkins.TryGetValue(remote.PlayerId, out var current) && current == remote;
    }

    /// <summary>
    /// Resolve the network skin of a player for the skin manager. Main thread.
    /// </summary>
    private NetworkPlayerSkin Resolve(ushort playerId, byte skinId) {
        if (!_remoteSkins.TryGetValue(playerId, out var remote) ||
            remote.State is not (RemoteState.Ready or RemoteState.BodyReady) ||
            remote.Announce.NetworkSkinId != skinId) {
            return null;
        }

        return _readySkins.TryGetValue(remote.ManifestKey, out var skin) ? skin : null;
    }

    /// <summary>
    /// Read an effect file of a network skin from the cache for the effect skinner. Main thread.
    /// </summary>
    private byte[] ReadNetworkSkinFile(string effectSkinKey, string fileName) {
        if (!_readyByEffectKey.TryGetValue(effectSkinKey, out var skin) ||
            !skin.Files.TryGetValue(fileName, out var entry)) {
            return null;
        }

        try {
            var path = CachePath(entry.Hash);
            if (!File.Exists(path)) {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (!SkinTransferUtil.HashEquals(SkinTransferUtil.Sha256(bytes), entry.Hash)) {
                Logger.Warn($"Skin transfer: cached '{fileName}' of '{skin.Name}' is corrupt, deleting it");
                File.Delete(path);
                return null;
            }

            return bytes;
        } catch (Exception e) {
            Logger.Warn($"Skin transfer: could not read cached '{fileName}' of '{skin.Name}': {e.Message}");
            return null;
        }
    }

    #endregion

    #region Local skin (main thread)

    /// <summary>
    /// Announce the local skin when it changed.
    /// </summary>
    private void CheckLocalSkin() {
        lock (_lock) {
            _localCheckPending = false;
            if (!_connected || !_serverCapable) {
                return;
            }
        }

        if (!TryCollectLocalSkin(out var key, out var name, out var networkSkinId, out var files)) {
            return;
        }

        if (key == _lastLocalKey) {
            return;
        }

        _lastLocalKey = key;

        uint revision;
        lock (_lock) {
            revision = ++_revision;
        }

        Task.Run(() => {
            try {
                AnnounceLocalSkin(revision, name, networkSkinId, files);
            } catch (Exception e) {
                Logger.Error($"Skin transfer: could not announce the local skin:\n{e}");
            }
        });
    }

    /// <summary>
    /// Hash the local skin files and announce them. Worker thread.
    /// </summary>
    private void AnnounceLocalSkin(uint revision, string name, byte networkSkinId, List<(string Name, byte[] Data)> files) {
        var entries = new List<SkinFileEntry>();
        var localFiles = new Dictionary<string, byte[]>();
        long total = 0;
        foreach (var (fileName, data) in files) {
            var hash = SkinTransferUtil.Sha256(data);
            entries.Add(new SkinFileEntry {
                Name = fileName,
                Size = (uint) data.Length,
                Hash = hash
            });
            localFiles[SkinTransferUtil.ToHex(hash)] = data;
            total += data.Length;
        }

        var announce = new SkinTransferMessage {
            Type = SkinTransferMessageType.Announce,
            Revision = revision,
            NetworkSkinId = networkSkinId,
            SkinName = name,
            Files = entries
        };

        lock (_lock) {
            if (!_connected || revision <= _sentRevision) {
                return;
            }

            _sentRevision = revision;
            // Keep the previous skin's files for uploads that are still running
            _previousLocalFiles = _localFiles;
            _localFiles = localFiles;
            _netClient.UpdateManager.AddSkinTransferMessage(announce);
        }

        Logger.Info(
            $"Skin transfer: announced local skin '{name}' (network ID {networkSkinId}, {entries.Count} files, " +
            $"{SkinTransferUtil.FormatSize(total)})");
    }

    /// <summary>
    /// Collect the files of the local skin. An empty list means the default skin.
    /// </summary>
    /// <returns>False if the local skin cannot be determined yet.</returns>
    private bool TryCollectLocalSkin(
        out string key,
        out string name,
        out byte networkSkinId,
        out List<(string Name, byte[] Data)> files
    ) {
        files = new List<(string, byte[])>();
        name = "";
        networkSkinId = 0;

        if (SkinManager.UsesCustomKnight) {
            var skinId = CustomKnightBridge.GetCurrentSkinId();
            if (string.IsNullOrEmpty(skinId)) {
                key = null;
                return false;
            }

            key = "ck:" + skinId;
            networkSkinId = SkinManager.GetNetworkSkinId(skinId);
            if (networkSkinId == 0) {
                return true;
            }

            name = skinId;
            foreach (var fileName in GetCandidateFileNames()) {
                AddLocalFile(files, fileName, CustomKnightBridge.GetSkinFile(skinId, fileName));
            }
        } else {
            var skinManager = _playerManager.SkinManager;
            networkSkinId = skinManager.LocalSkinId;
            key = "hkmp:" + networkSkinId;
            if (networkSkinId == 0 || !skinManager.TryGetSkinDirectory(networkSkinId, out var directory)) {
                networkSkinId = 0;
                return true;
            }

            name = Path.GetFileName(directory) ?? "";
            foreach (var fileName in BodyFiles) {
                var path = Path.Combine(directory, fileName);
                try {
                    AddLocalFile(files, fileName, File.Exists(path) ? File.ReadAllBytes(path) : null);
                } catch (Exception e) {
                    Logger.Warn($"Skin transfer: could not read '{path}': {e.Message}");
                }
            }
        }

        ApplySizeLimit(files);
        if (files.Count == 0) {
            Logger.Warn($"Skin transfer: skin '{name}' has no files that can be sent");
        }

        return true;
    }

    private static void AddLocalFile(List<(string Name, byte[] Data)> files, string fileName, byte[] data) {
        if (data == null || data.Length == 0 || !SkinTransferUtil.IsValidFileName(fileName)) {
            return;
        }

        if (!SkinTransferUtil.HasPngSignature(data)) {
            Logger.Warn($"Skin transfer: '{fileName}' is not a PNG file, not sent");
            return;
        }

        files.Add((fileName, data));
    }

    /// <summary>
    /// Body files first, then the effect files from small to large, dropping files beyond the size limit.
    /// </summary>
    /// <summary>
    /// Files that were already reported as too large, so the warning is not repeated on every check.
    /// </summary>
    private static readonly HashSet<string> OversizeLogged = new();

    private static void ApplySizeLimit(List<(string Name, byte[] Data)> files) {
        var ordered = files
            .OrderBy(file => Array.FindIndex(BodyFiles,
                body => string.Equals(body, file.Name, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0
                ? i
                : BodyFiles.Length)
            .ThenBy(file => file.Data.Length)
            .ToList();

        files.Clear();
        long total = 0;
        foreach (var file in ordered) {
            if (files.Count >= SkinTransferMessage.MaxFiles || total + file.Data.Length > SkinTransferMessage.MaxSkinBytes) {
                // The local skin is checked every second: warn once per file and size
                bool first;
                lock (OversizeLogged) {
                    first = OversizeLogged.Add($"{file.Name}:{file.Data.Length}");
                }

                if (first) {
                    Logger.Warn($"Skin transfer: '{file.Name}' does not fit in the skin size limit, not sent");
                }

                continue;
            }

            files.Add(file);
            total += file.Data.Length;
        }
    }

    /// <summary>
    /// The files of a Custom Knight skin that are sent: the body and the effect textures Custom Knight skins.
    /// </summary>
    private IEnumerable<string> GetCandidateFileNames() {
        if (_effectFileNames == null) {
            var names = CustomKnightBridge.GetSkinnableTextures()
                .Select(info => info.FileName)
                .Where(fileName => !string.IsNullOrEmpty(fileName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (names.Count > 0) {
                _effectFileNames = names;
            }
        }

        var effectNames = _effectFileNames ?? FallbackEffectFiles.ToList();
        var result = new List<string>(BodyFiles);
        foreach (var fileName in effectNames) {
            if (!ExcludedFiles.Contains(fileName) &&
                !result.Contains(fileName, StringComparer.OrdinalIgnoreCase)) {
                result.Add(fileName);
            }
        }

        return result;
    }

    #endregion

    #region Cache

    private string CachePath(byte[] hash) => Path.Combine(_cacheDir, SkinTransferUtil.ToHex(hash) + ".png");

    private bool IsCached(SkinFileEntry file) {
        try {
            var info = new FileInfo(CachePath(file.Hash));
            return info.Exists && info.Length == file.Size;
        } catch (Exception) {
            return false;
        }
    }

    private static void WriteCacheFile(string path, byte[] data) {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, data);
        if (File.Exists(path)) {
            File.Delete(path);
        }

        File.Move(temp, path);
    }

    /// <summary>
    /// Delete leftover temporary files and the least recently used files when the cache is too large.
    /// </summary>
    private static void PruneCache(string cacheDir) {
        try {
            foreach (var temp in Directory.GetFiles(cacheDir, "*.tmp")) {
                File.Delete(temp);
            }

            var files = new DirectoryInfo(cacheDir).GetFiles("*.png").OrderBy(file => file.LastWriteTimeUtc).ToList();
            var total = files.Sum(file => file.Length);
            if (total <= MaxCacheDirBytes) {
                return;
            }

            var deleted = 0;
            foreach (var file in files) {
                if (total <= PrunedCacheDirBytes) {
                    break;
                }

                total -= file.Length;
                file.Delete();
                deleted++;
            }

            Logger.Info($"Skin transfer: pruned {deleted} files from the skin cache");
        } catch (Exception e) {
            Logger.Warn($"Skin transfer: could not prune the skin cache: {e.Message}");
        }
    }

    #endregion

    /// <summary>
    /// Run an action on the main thread; exceptions are logged (ThreadUtil would skip the other queued actions).
    /// </summary>
    private static void RunOnMainThread(Action action) {
        ThreadUtil.RunActionOnMainThread(() => {
            try {
                action();
            } catch (Exception e) {
                Logger.Error($"Skin transfer: exception on the main thread:\n{e}");
            }
        });
    }

    private string GetUsername(ushort playerId) {
        return _playerData.TryGetValue(playerId, out var data) ? data.Username : $"#{playerId}";
    }

    private static void AddChatMessage(string message) {
        try {
            UiManager.InternalChatBox?.AddMessage(message);
        } catch (Exception e) {
            Logger.Warn($"Skin transfer: could not show chat message: {e.Message}");
        }
    }

    private static string FormatSizeRu(long bytes) {
        return bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):0.0} МБ"
            : $"{bytes / 1024.0:0} КБ";
    }
}
