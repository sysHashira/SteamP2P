// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.Threading;
using Hkmp.Api.Server;
using Hkmp.Game.SkinTransfer;
using Hkmp.Logging;
using Hkmp.Networking.Packet.Data;
using Hkmp.Networking.Server;

namespace Hkmp.Game.Server;

/// <summary>
/// Server side of the skin file transfer: stores the skin announcements of players and relays them, and serves skin
/// files to clients that do not have them. Files are pulled on demand from a client that announced them, kept in
/// memory by SHA-256 hash and streamed to the requesting clients while they arrive.
/// Only clients that signalled support (player setting update type <see cref="PlayerSettingUpdateType.SkinTransfer"/>)
/// get skin transfer packets, so clients with an older DLL are never sent data they cannot parse.
/// No Unity code: also runs in the standalone server.
/// </summary>
internal class SkinTransferServer {
    /// <summary>
    /// Maximum memory for cached skin files.
    /// </summary>
    private const long MaxCacheBytes = 256L * 1024 * 1024;

    /// <summary>
    /// How long a failed file is remembered before it may be tried again.
    /// </summary>
    private const long FailedRetryMs = 30000;

    /// <summary>
    /// Interval of the send/request pump.
    /// </summary>
    private const int TickMs = 15;

    private readonly NetServer _netServer;
    private readonly object _lock = new();

    /// <summary>
    /// Clients that support the skin transfer.
    /// </summary>
    private readonly HashSet<ushort> _capable = new();

    /// <summary>
    /// The latest announcement per player, with the server revision in <see cref="SkinTransferMessage.Revision"/>.
    /// </summary>
    private readonly Dictionary<ushort, SkinTransferMessage> _announces = new();

    /// <summary>
    /// The revision of the latest announcement as sent by the client, per player.
    /// </summary>
    private readonly Dictionary<ushort, uint> _clientRevisions = new();

    /// <summary>
    /// Cached (or downloading) files by hash key.
    /// </summary>
    private readonly Dictionary<string, CachedFile> _files = new();

    /// <summary>
    /// Keys of files waiting to be downloaded from an owner, per owner; one download per owner at a time.
    /// </summary>
    private readonly Dictionary<ushort, List<string>> _ownerQueues = new();

    private readonly Dictionary<ushort, SkinBlockUploader> _uploaders = new();

    private uint _revisionCounter;
    private Timer _timer;

    private class CachedFile {
        public SkinFileDownload Download;
        public string Name;
        public ushort Owner;
        public bool Active;
        public bool Complete;
        public long FailedAtMs = -1;
        public long LastUseMs;
        public readonly HashSet<ushort> ExcludedOwners = new();
        public readonly Dictionary<uint, HashSet<ushort>> Waiting = new();
    }

    public SkinTransferServer(NetServer netServer, IServerManager serverManager) {
        _netServer = netServer;

        serverManager.PlayerDisconnectEvent += player => OnPlayerDisconnect(player.Id);
        netServer.ShutdownEvent += Clear;
    }

    /// <summary>
    /// A client signalled that it supports the skin transfer: confirm it and send it the skins of other players.
    /// </summary>
    public void OnClientCapable(ushort id) {
        lock (_lock) {
            _netServer.GetUpdateManagerForClient(id)?.AddSkinTransferCapability();

            if (!_capable.Add(id)) {
                return;
            }

            Logger.Info($"Skin transfer: client {id} supports skin transfer");

            foreach (var pair in _announces) {
                if (pair.Key != id) {
                    Send(id, pair.Value);
                }
            }

            _timer ??= new Timer(_ => Tick(), null, TickMs, TickMs);
        }
    }

    /// <summary>
    /// Handle a skin transfer message from a client.
    /// </summary>
    public void OnMessage(ushort id, SkinTransferMessage message) {
        lock (_lock) {
            if (!_capable.Contains(id)) {
                return;
            }

            switch (message.Type) {
                case SkinTransferMessageType.Announce:
                    OnAnnounce(id, message);
                    break;
                case SkinTransferMessageType.Request:
                    OnRequest(id, message);
                    break;
                case SkinTransferMessageType.Block:
                    OnBlock(id, message);
                    break;
                case SkinTransferMessageType.Unavailable:
                    OnUnavailable(id, message);
                    break;
            }
        }
    }

    private void OnAnnounce(ushort id, SkinTransferMessage announce) {
        if (_clientRevisions.TryGetValue(id, out var clientRevision) && announce.Revision <= clientRevision) {
            return;
        }

        if (!SkinTransferUtil.IsValidAnnounce(announce, out var reason)) {
            Logger.Warn($"Skin transfer: ignoring skin announcement of client {id}: {reason}");
            return;
        }

        _clientRevisions[id] = announce.Revision;

        // Re-stamp with a server-wide revision, so a reused player ID never looks older than a stale entry
        var stored = new SkinTransferMessage {
            Type = SkinTransferMessageType.Announce,
            PlayerId = id,
            Revision = ++_revisionCounter,
            NetworkSkinId = announce.NetworkSkinId,
            SkinName = announce.SkinName,
            Files = announce.Files
        };
        _announces[id] = stored;

        long total = 0;
        foreach (var file in announce.Files) {
            total += file.Size;
        }

        Logger.Info(
            $"Skin transfer: client {id} uses skin '{announce.SkinName}' (network ID {announce.NetworkSkinId}, " +
            $"{announce.Files.Count} files, {SkinTransferUtil.FormatSize(total)})");

        foreach (var other in _capable) {
            if (other != id) {
                Send(other, stored);
            }
        }
    }

    private void OnRequest(ushort id, SkinTransferMessage request) {
        if (request.Hash == null || request.Hash.Length != SkinTransferMessage.HashLength) {
            return;
        }

        var key = SkinTransferUtil.ToHex(request.Hash);
        var now = SkinTransferUtil.NowMs;

        if (_files.TryGetValue(key, out var file) && file.FailedAtMs >= 0) {
            if (now - file.FailedAtMs < FailedRetryMs) {
                SendUnavailable(id, request.Hash);
                return;
            }

            RemoveFile(key);
            file = null;
        }

        if (file == null) {
            if (!TryFindOwner(request.Hash, id, null, out var owner, out var size, out var name)) {
                SendUnavailable(id, request.Hash);
                return;
            }

            EvictFor(size);

            file = new CachedFile {
                Download = new SkinFileDownload(request.Hash, (int) size),
                Name = name,
                Owner = owner
            };
            _files[key] = file;
            QueueDownload(owner, key);
        }

        file.LastUseMs = now;

        var uploader = GetUploader(id);
        var end = (long) request.BlockIndex + request.Count;
        for (var block = (long) request.BlockIndex; block < end && block < file.Download.BlockCountTotal; block++) {
            var index = (uint) block;
            if (file.Download.HasBlock((int) index)) {
                uploader.Enqueue(request.Hash, key, index);
            } else {
                if (!file.Waiting.TryGetValue(index, out var waiting)) {
                    waiting = new HashSet<ushort>();
                    file.Waiting[index] = waiting;
                }

                waiting.Add(id);
            }
        }
    }

    private void OnBlock(ushort id, SkinTransferMessage block) {
        if (block.Hash == null) {
            return;
        }

        var key = SkinTransferUtil.ToHex(block.Hash);
        if (!_files.TryGetValue(key, out var file) || file.Complete || file.FailedAtMs >= 0 || file.Owner != id) {
            return;
        }

        if (!file.Download.OnBlock(block.BlockIndex, block.FileSize, block.Data)) {
            return;
        }

        if (file.Waiting.TryGetValue(block.BlockIndex, out var waiting)) {
            file.Waiting.Remove(block.BlockIndex);
            foreach (var client in waiting) {
                GetUploader(client).Enqueue(block.Hash, key, block.BlockIndex);
            }
        }

        if (!file.Download.IsComplete) {
            return;
        }

        file.Active = false;
        if (!file.Download.Verify()) {
            Logger.Warn($"Skin transfer: '{file.Name}' from client {id} does not match its hash, trying another source");
            file.ExcludedOwners.Add(id);
            FailOver(key, file);
            StartNextDownload(id);
            return;
        }

        file.Complete = true;
        var seconds = (SkinTransferUtil.NowMs - file.Download.StartedAtMs) / 1000.0;
        Logger.Info(
            $"Skin transfer: received '{file.Name}' ({SkinTransferUtil.FormatSize(file.Download.Size)}) from client " +
            $"{id} in {seconds:0.0} s");
        StartNextDownload(id);
    }

    private void OnUnavailable(ushort id, SkinTransferMessage message) {
        if (message.Hash == null) {
            return;
        }

        var key = SkinTransferUtil.ToHex(message.Hash);
        if (!_files.TryGetValue(key, out var file) || file.Complete || file.Owner != id) {
            return;
        }

        Logger.Info($"Skin transfer: client {id} cannot provide '{file.Name}'");
        file.ExcludedOwners.Add(id);
        file.Active = false;
        FailOver(key, file);
        StartNextDownload(id);
    }

    /// <summary>
    /// Continue a file download with another owner, or fail it.
    /// </summary>
    private void FailOver(string key, CachedFile file) {
        if (TryFindOwner(file.Download.Hash, ushort.MaxValue, file.ExcludedOwners, out var owner, out var size, out _) &&
            size == file.Download.Size) {
            file.Owner = owner;
            file.Active = false;
            file.Download.ResetTimers();
            QueueDownload(owner, key);
            return;
        }

        Logger.Warn($"Skin transfer: no client can provide '{file.Name}'");
        file.FailedAtMs = SkinTransferUtil.NowMs;
        file.Active = false;

        foreach (var waiting in file.Waiting.Values) {
            foreach (var client in waiting) {
                SendUnavailable(client, file.Download.Hash);
            }
        }

        file.Waiting.Clear();
    }

    private bool TryFindOwner(
        byte[] hash,
        ushort requester,
        HashSet<ushort> excluded,
        out ushort owner,
        out uint size,
        out string name
    ) {
        foreach (var pair in _announces) {
            if (pair.Key == requester || !_capable.Contains(pair.Key) || excluded != null && excluded.Contains(pair.Key)) {
                continue;
            }

            foreach (var file in pair.Value.Files) {
                if (SkinTransferUtil.HashEquals(file.Hash, hash)) {
                    owner = pair.Key;
                    size = file.Size;
                    name = $"{pair.Value.SkinName}/{file.Name}";
                    return true;
                }
            }
        }

        owner = 0;
        size = 0;
        name = null;
        return false;
    }

    private void QueueDownload(ushort owner, string key) {
        if (!_ownerQueues.TryGetValue(owner, out var queue)) {
            queue = new List<string>();
            _ownerQueues[owner] = queue;
        }

        if (!queue.Contains(key)) {
            queue.Add(key);
        }

        StartNextDownload(owner);
    }

    private void StartNextDownload(ushort owner) {
        if (!_ownerQueues.TryGetValue(owner, out var queue)) {
            return;
        }

        foreach (var file in _files.Values) {
            if (file.Active && file.Owner == owner) {
                return;
            }
        }

        while (queue.Count > 0) {
            var key = queue[0];
            queue.RemoveAt(0);

            if (!_files.TryGetValue(key, out var file) || file.Complete || file.FailedAtMs >= 0 || file.Owner != owner) {
                continue;
            }

            file.Active = true;
            file.Download.ResetTimers();
            Logger.Info(
                $"Skin transfer: requesting '{file.Name}' ({SkinTransferUtil.FormatSize(file.Download.Size)}) from " +
                $"client {owner}");
            return;
        }
    }

    private void Tick() {
        try {
            lock (_lock) {
                var now = SkinTransferUtil.NowMs;

                foreach (var pair in new List<KeyValuePair<string, CachedFile>>(_files)) {
                    var file = pair.Value;
                    if (!file.Active) {
                        continue;
                    }

                    if (file.Download.IsStalled(now)) {
                        Logger.Warn($"Skin transfer: download of '{file.Name}' from client {file.Owner} stalled");
                        var owner = file.Owner;
                        file.ExcludedOwners.Add(owner);
                        file.Active = false;
                        FailOver(pair.Key, file);
                        StartNextDownload(owner);
                        continue;
                    }

                    foreach (var request in file.Download.CollectRequests(now)) {
                        Send(file.Owner, request);
                    }
                }

                foreach (var pair in _uploaders) {
                    if (pair.Value.Count == 0) {
                        continue;
                    }

                    var updateManager = _netServer.GetUpdateManagerForClient(pair.Key);
                    if (updateManager == null) {
                        pair.Value.Clear();
                        continue;
                    }

                    pair.Value.Pump(GetBlock, updateManager.AddSkinTransferMessage);
                }
            }
        } catch (Exception e) {
            Logger.Error($"Skin transfer: exception in server tick:\n{e}");
        }
    }

    private (byte[] Data, uint FileSize)? GetBlock(string key, uint index) {
        if (!_files.TryGetValue(key, out var file)) {
            return null;
        }

        var data = file.Download.GetBlock(index);
        if (data == null) {
            return null;
        }

        file.LastUseMs = SkinTransferUtil.NowMs;
        return (data, (uint) file.Download.Size);
    }

    private SkinBlockUploader GetUploader(ushort id) {
        if (!_uploaders.TryGetValue(id, out var uploader)) {
            uploader = new SkinBlockUploader();
            _uploaders[id] = uploader;
        }

        return uploader;
    }

    /// <summary>
    /// Evict the least recently used complete or failed files until a new file of the given size fits.
    /// </summary>
    private void EvictFor(long size) {
        while (true) {
            long total = 0;
            foreach (var file in _files.Values) {
                total += file.Download.Size;
            }

            if (total + size <= MaxCacheBytes) {
                return;
            }

            string oldestKey = null;
            long oldestUse = long.MaxValue;
            foreach (var pair in _files) {
                if (pair.Value.Active || !pair.Value.Complete && pair.Value.FailedAtMs < 0) {
                    continue;
                }

                if (pair.Value.LastUseMs < oldestUse) {
                    oldestUse = pair.Value.LastUseMs;
                    oldestKey = pair.Key;
                }
            }

            if (oldestKey == null) {
                return;
            }

            RemoveFile(oldestKey);
        }
    }

    private void RemoveFile(string key) {
        _files.Remove(key);
        foreach (var queue in _ownerQueues.Values) {
            queue.Remove(key);
        }
    }

    private void OnPlayerDisconnect(ushort id) {
        lock (_lock) {
            _capable.Remove(id);
            _announces.Remove(id);
            _clientRevisions.Remove(id);
            _uploaders.Remove(id);
            _ownerQueues.Remove(id);

            foreach (var pair in new List<KeyValuePair<string, CachedFile>>(_files)) {
                var file = pair.Value;
                foreach (var waiting in file.Waiting.Values) {
                    waiting.Remove(id);
                }

                if (!file.Complete && file.FailedAtMs < 0 && file.Owner == id) {
                    file.ExcludedOwners.Add(id);
                    file.Active = false;
                    FailOver(pair.Key, file);
                }
            }
        }
    }

    private void Clear() {
        lock (_lock) {
            _capable.Clear();
            _announces.Clear();
            _clientRevisions.Clear();
            _files.Clear();
            _ownerQueues.Clear();
            _uploaders.Clear();
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Send(ushort id, SkinTransferMessage message) {
        _netServer.GetUpdateManagerForClient(id)?.AddSkinTransferMessage(message);
    }

    private void SendUnavailable(ushort id, byte[] hash) {
        Send(id, new SkinTransferMessage {
            Type = SkinTransferMessageType.Unavailable,
            Hash = hash
        });
    }
}
