// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Game.SkinTransfer;

/// <summary>
/// Helpers for the skin file transfer shared by client and server. No Unity code, the standalone server uses it.
/// </summary>
internal static class SkinTransferUtil {
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    /// <summary>
    /// Monotonic time in milliseconds.
    /// </summary>
    public static long NowMs => Clock.ElapsedMilliseconds;

    /// <summary>
    /// The PNG file signature.
    /// </summary>
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static byte[] Sha256(byte[] data) {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    /// <summary>
    /// Lower-case hex of a hash, used as key and as cache file name.
    /// </summary>
    public static string ToHex(byte[] hash) {
        var builder = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) {
            builder.Append(b.ToString("x2"));
        }

        return builder.ToString();
    }

    public static bool HashEquals(byte[] a, byte[] b) {
        if (a == null || b == null || a.Length != b.Length) {
            return false;
        }

        for (var i = 0; i < a.Length; i++) {
            if (a[i] != b[i]) {
                return false;
            }
        }

        return true;
    }

    public static bool HasPngSignature(byte[] data) {
        if (data == null || data.Length < PngSignature.Length) {
            return false;
        }

        for (var i = 0; i < PngSignature.Length; i++) {
            if (data[i] != PngSignature[i]) {
                return false;
            }
        }

        return true;
    }

    public static int BlockCount(long size) => (int) ((size + SkinTransferMessage.BlockSize - 1) / SkinTransferMessage.BlockSize);

    /// <summary>
    /// Whether a file name in an announcement is acceptable: a plain "*.png" name without any path parts.
    /// </summary>
    public static bool IsValidFileName(string name) {
        if (string.IsNullOrEmpty(name) || name.Length > SkinTransferMessage.MaxNameLength) {
            return false;
        }

        if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || name.Contains("..")) {
            return false;
        }

        foreach (var c in name) {
            var ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.' or ' '
                or '(' or ')';
            if (!ok) {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Check an announcement: file count, names, sizes and hashes, and the total size.
    /// </summary>
    public static bool IsValidAnnounce(SkinTransferMessage announce, out string reason) {
        reason = null;
        if (announce.Files == null) {
            reason = "no file list";
            return false;
        }

        if (announce.Files.Count > SkinTransferMessage.MaxFiles) {
            reason = $"too many files ({announce.Files.Count})";
            return false;
        }

        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in announce.Files) {
            if (!IsValidFileName(file.Name)) {
                reason = $"invalid file name '{file.Name}'";
                return false;
            }

            if (!names.Add(file.Name)) {
                reason = $"duplicate file '{file.Name}'";
                return false;
            }

            if (file.Size == 0 || file.Size > SkinTransferMessage.MaxSkinBytes) {
                reason = $"invalid size {file.Size} of '{file.Name}'";
                return false;
            }

            if (file.Hash == null || file.Hash.Length != SkinTransferMessage.HashLength) {
                reason = $"invalid hash of '{file.Name}'";
                return false;
            }

            total += file.Size;
        }

        if (total > SkinTransferMessage.MaxSkinBytes) {
            reason = $"total size {total} exceeds {SkinTransferMessage.MaxSkinBytes}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// A key that identifies the whole set of files of an announcement.
    /// </summary>
    public static string ManifestKey(SkinTransferMessage announce) {
        var builder = new StringBuilder();
        foreach (var file in announce.Files) {
            builder.Append(file.Name.ToLowerInvariant()).Append(':').Append(ToHex(file.Hash)).Append(';');
        }

        return ToHex(Sha256(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public static string FormatSize(long bytes) {
        return bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):0.0} MB"
            : $"{bytes / 1024.0:0.0} KB";
    }
}

/// <summary>
/// Downloads one file in blocks by requesting missing blocks (a window of outstanding requests, re-requested on
/// timeout). Not thread-safe, the owner locks.
/// </summary>
internal class SkinFileDownload {
    /// <summary>
    /// Maximum number of requested blocks that have not arrived yet.
    /// </summary>
    private const int Window = 32;

    /// <summary>
    /// Time after which a requested block is requested again.
    /// </summary>
    private const long RequestTimeoutMs = 2000;

    /// <summary>
    /// Time without any new block after which the download fails.
    /// </summary>
    private const long StallTimeoutMs = 45000;

    public readonly byte[] Hash;
    public readonly string Key;
    public readonly int Size;
    public readonly byte[] Data;
    public readonly long StartedAtMs;

    private readonly bool[] _have;
    private readonly int _blockCount;
    private readonly Dictionary<int, long> _outstanding = new();

    private int _haveCount;
    private int _nextBlock;
    private long _lastProgressMs;

    public SkinFileDownload(byte[] hash, int size) {
        Hash = hash;
        Key = SkinTransferUtil.ToHex(hash);
        Size = size;
        Data = new byte[size];
        _blockCount = SkinTransferUtil.BlockCount(size);
        _have = new bool[_blockCount];
        StartedAtMs = SkinTransferUtil.NowMs;
        _lastProgressMs = StartedAtMs;
    }

    public bool IsComplete => _haveCount == _blockCount;

    public int BlockCountTotal => _blockCount;

    public bool HasBlock(int index) => index >= 0 && index < _blockCount && _have[index];

    /// <summary>
    /// Start over the stall timer, e.g. after switching to another source.
    /// </summary>
    public void ResetTimers() {
        _lastProgressMs = SkinTransferUtil.NowMs;
        _outstanding.Clear();
        _nextBlock = 0;
    }

    public bool IsStalled(long nowMs) => !IsComplete && nowMs - _lastProgressMs > StallTimeoutMs;

    /// <summary>
    /// Store a received block.
    /// </summary>
    /// <returns>True if the block was new and valid.</returns>
    public bool OnBlock(uint index, uint fileSize, byte[] data) {
        if (fileSize != Size || index >= _blockCount || data == null) {
            return false;
        }

        var i = (int) index;
        var offset = i * SkinTransferMessage.BlockSize;
        var expected = System.Math.Min(SkinTransferMessage.BlockSize, Size - offset);
        if (data.Length != expected || _have[i]) {
            return false;
        }

        Array.Copy(data, 0, Data, offset, expected);
        _have[i] = true;
        _haveCount++;
        _outstanding.Remove(i);
        _lastProgressMs = SkinTransferUtil.NowMs;
        return true;
    }

    /// <summary>
    /// Get the data of a block that was received already, or null.
    /// </summary>
    public byte[] GetBlock(uint index) {
        if (!HasBlock((int) index)) {
            return null;
        }

        return Slice(Data, index);
    }

    /// <summary>
    /// Get the data of a block of a complete file.
    /// </summary>
    public static byte[] Slice(byte[] file, uint index) {
        var offset = (long) index * SkinTransferMessage.BlockSize;
        if (offset >= file.Length) {
            return null;
        }

        var length = (int) System.Math.Min(SkinTransferMessage.BlockSize, file.Length - offset);
        var block = new byte[length];
        Array.Copy(file, offset, block, 0, length);
        return block;
    }

    /// <summary>
    /// Get the requests to send now: timed out blocks again and new blocks up to the window.
    /// </summary>
    public List<SkinTransferMessage> CollectRequests(long nowMs) {
        var blocks = new List<int>();

        foreach (var pair in _outstanding) {
            if (nowMs - pair.Value > RequestTimeoutMs) {
                blocks.Add(pair.Key);
            }
        }

        while (_outstanding.Count + CountNew(blocks) < Window && _nextBlock < _blockCount) {
            if (!_have[_nextBlock] && !_outstanding.ContainsKey(_nextBlock)) {
                blocks.Add(_nextBlock);
            }

            _nextBlock++;
        }

        var requests = new List<SkinTransferMessage>();
        if (blocks.Count == 0) {
            return requests;
        }

        foreach (var block in blocks) {
            _outstanding[block] = nowMs;
        }

        blocks.Sort();

        var start = blocks[0];
        var count = 1;
        for (var i = 1; i <= blocks.Count; i++) {
            if (i < blocks.Count && blocks[i] == start + count && count < SkinTransferMessage.MaxRequestCount) {
                count++;
                continue;
            }

            requests.Add(new SkinTransferMessage {
                Type = SkinTransferMessageType.Request,
                Hash = Hash,
                BlockIndex = (uint) start,
                Count = (byte) count
            });

            if (i < blocks.Count) {
                start = blocks[i];
                count = 1;
            }
        }

        return requests;

        int CountNew(List<int> list) {
            var n = 0;
            foreach (var b in list) {
                if (!_outstanding.ContainsKey(b)) {
                    n++;
                }
            }

            return n;
        }
    }

    /// <summary>
    /// Whether the complete data matches the hash and is a PNG file.
    /// </summary>
    public bool Verify() {
        return IsComplete && SkinTransferUtil.HasPngSignature(Data) &&
               SkinTransferUtil.HashEquals(SkinTransferUtil.Sha256(Data), Hash);
    }
}

/// <summary>
/// Queue of blocks to send to one peer. Blocks are added to update packets at most
/// <see cref="SkinTransferMessage.MaxBlocksPerPacket"/> at a time. Not thread-safe, the owner locks.
/// </summary>
internal class SkinBlockUploader {
    /// <summary>
    /// Maximum number of queued blocks; requests beyond it are dropped and re-requested by the peer.
    /// </summary>
    private const int MaxQueued = 1024;

    private readonly Queue<(byte[] Hash, string Key, uint Block)> _queue = new();
    private readonly HashSet<(string, uint)> _queued = new();

    public int Count => _queue.Count;

    public void Enqueue(byte[] hash, string key, uint block) {
        if (_queue.Count >= MaxQueued || !_queued.Add((key, block))) {
            return;
        }

        _queue.Enqueue((hash, key, block));
    }

    public void Clear() {
        _queue.Clear();
        _queued.Clear();
    }

    /// <summary>
    /// Send queued blocks until the current packet is full.
    /// </summary>
    /// <param name="source">Gets the data of a block and the file size, or null if it is not available.</param>
    /// <param name="send">Adds a message to the current packet, false if the packet is full.</param>
    public void Pump(Func<string, uint, (byte[] Data, uint FileSize)?> source, Func<SkinTransferMessage, bool> send) {
        while (_queue.Count > 0) {
            var item = _queue.Peek();
            var block = source(item.Key, item.Block);
            if (block == null) {
                _queue.Dequeue();
                _queued.Remove((item.Key, item.Block));
                continue;
            }

            var message = new SkinTransferMessage {
                Type = SkinTransferMessageType.Block,
                Hash = item.Hash,
                FileSize = block.Value.FileSize,
                BlockIndex = item.Block,
                Data = block.Value.Data
            };
            if (!send(message)) {
                return;
            }

            _queue.Dequeue();
            _queued.Remove((item.Key, item.Block));
        }
    }
}
