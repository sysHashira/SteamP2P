// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;

namespace Hkmp.Networking.Packet.Data;

/// <summary>
/// The kind of a <see cref="SkinTransferMessage"/>.
/// </summary>
internal enum SkinTransferMessageType : byte {
    /// <summary>
    /// The skin a player uses: its name, network skin ID and the files (name, size, SHA-256) it consists of.
    /// Client to server for the own skin, server to client for the skins of other players. An empty file list
    /// means the default skin.
    /// </summary>
    Announce = 0,

    /// <summary>
    /// A request for a range of blocks of the file with the given hash.
    /// </summary>
    Request = 1,

    /// <summary>
    /// A block of the file with the given hash.
    /// </summary>
    Block = 2,

    /// <summary>
    /// The file with the given hash cannot be provided.
    /// </summary>
    Unavailable = 3
}

/// <summary>
/// A file of an announced skin.
/// </summary>
internal class SkinFileEntry {
    /// <summary>
    /// The file name, e.g. "Knight.png". Only used to know what the file is, never as a path.
    /// </summary>
    public string Name;

    /// <summary>
    /// The size of the file in bytes.
    /// </summary>
    public uint Size;

    /// <summary>
    /// The SHA-256 hash of the file contents, which identifies the file in transfers and in the cache.
    /// </summary>
    public byte[] Hash;
}

/// <summary>
/// Packet data for transferring skin files between clients through the server (fork feature). Announce and
/// Unavailable messages are reliable; Request and Block messages are not, the downloader re-requests missing blocks.
/// </summary>
internal class SkinTransferMessage : IPacketData {
    /// <summary>
    /// Length of a SHA-256 hash.
    /// </summary>
    public const int HashLength = 32;

    /// <summary>
    /// Size of a file block; all blocks but the last of a file have exactly this size.
    /// </summary>
    public const int BlockSize = 1024;

    /// <summary>
    /// Maximum number of files in a skin.
    /// </summary>
    public const int MaxFiles = 48;

    /// <summary>
    /// Maximum length of a file or skin name.
    /// </summary>
    public const int MaxNameLength = 64;

    /// <summary>
    /// Maximum total size of the files of a skin.
    /// </summary>
    public const int MaxSkinBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Maximum number of blocks in one update packet. With the regular send rate of ~59 packets per second this
    /// limits a transfer to ~240 KB/s per connection, so gameplay traffic is not starved.
    /// </summary>
    public const int MaxBlocksPerPacket = 4;

    /// <summary>
    /// Maximum number of blocks requested in one Request message.
    /// </summary>
    public const int MaxRequestCount = byte.MaxValue;

    /// <inheritdoc />
    public bool IsReliable => Type is SkinTransferMessageType.Announce or SkinTransferMessageType.Unavailable;

    /// <inheritdoc />
    public bool DropReliableDataIfNewerExists => false;

    /// <summary>
    /// The kind of message.
    /// </summary>
    public SkinTransferMessageType Type { get; set; }

    /// <summary>
    /// Announce: the ID of the player whose skin this is (server to client only, 0 from the client).
    /// </summary>
    public ushort PlayerId { get; set; }

    /// <summary>
    /// Announce: increasing revision, a newer announcement for the same player replaces an older one.
    /// </summary>
    public uint Revision { get; set; }

    /// <summary>
    /// Announce: the network skin ID the player sends in its player settings for this skin.
    /// </summary>
    public byte NetworkSkinId { get; set; }

    /// <summary>
    /// Announce: the name of the skin (e.g. the Custom Knight skin folder name). Only for matching local skins and
    /// for display, never used as a path.
    /// </summary>
    public string SkinName { get; set; } = "";

    /// <summary>
    /// Announce: the files of the skin, in the order they should be downloaded.
    /// </summary>
    public List<SkinFileEntry> Files { get; set; } = new();

    /// <summary>
    /// Request, Block, Unavailable: the SHA-256 hash of the file.
    /// </summary>
    public byte[] Hash { get; set; }

    /// <summary>
    /// Request: the first requested block. Block: the index of the block.
    /// </summary>
    public uint BlockIndex { get; set; }

    /// <summary>
    /// Request: the number of requested blocks.
    /// </summary>
    public byte Count { get; set; }

    /// <summary>
    /// Block: the total size of the file.
    /// </summary>
    public uint FileSize { get; set; }

    /// <summary>
    /// Block: the data of the block.
    /// </summary>
    public byte[] Data { get; set; }

    /// <summary>
    /// Add a message to a collection in an update packet. Fails for a block if the collection already holds
    /// <see cref="MaxBlocksPerPacket"/> blocks, the sender then keeps it for the next packet.
    /// </summary>
    public static bool TryAddTo(PacketDataCollection<SkinTransferMessage> collection, SkinTransferMessage message) {
        if (message.Type == SkinTransferMessageType.Block) {
            var blocks = 0;
            foreach (var instance in collection.DataInstances) {
                if (instance is SkinTransferMessage { Type: SkinTransferMessageType.Block }) {
                    blocks++;
                }
            }

            if (blocks >= MaxBlocksPerPacket) {
                return false;
            }
        }

        collection.DataInstances.Add(message);
        return true;
    }

    /// <inheritdoc />
    public void WriteData(IPacket packet) {
        packet.Write((byte) Type);

        switch (Type) {
            case SkinTransferMessageType.Announce:
                packet.Write(PlayerId);
                packet.Write(Revision);
                packet.Write(NetworkSkinId);
                packet.Write(Truncate(SkinName));

                var count = System.Math.Min(Files?.Count ?? 0, MaxFiles);
                packet.Write((byte) count);
                for (var i = 0; i < count; i++) {
                    var file = Files![i];
                    packet.Write(Truncate(file.Name));
                    packet.Write(file.Size);
                    WriteBytes(packet, file.Hash, HashLength);
                }

                break;
            case SkinTransferMessageType.Request:
                WriteBytes(packet, Hash, HashLength);
                packet.Write(BlockIndex);
                packet.Write(Count);
                break;
            case SkinTransferMessageType.Block:
                WriteBytes(packet, Hash, HashLength);
                packet.Write(FileSize);
                packet.Write(BlockIndex);

                var length = (ushort) System.Math.Min(Data?.Length ?? 0, BlockSize);
                packet.Write(length);
                WriteBytes(packet, Data, length);
                break;
            case SkinTransferMessageType.Unavailable:
                WriteBytes(packet, Hash, HashLength);
                break;
        }
    }

    /// <inheritdoc />
    public void ReadData(IPacket packet) {
        Type = (SkinTransferMessageType) packet.ReadByte();

        switch (Type) {
            case SkinTransferMessageType.Announce:
                PlayerId = packet.ReadUShort();
                Revision = packet.ReadUInt();
                NetworkSkinId = packet.ReadByte();
                SkinName = packet.ReadString(MaxNameLength * 4);

                var count = packet.ReadByte();
                if (count > MaxFiles) {
                    throw new Exception($"Skin announcement has too many files: {count}");
                }

                Files = new List<SkinFileEntry>(count);
                for (var i = 0; i < count; i++) {
                    Files.Add(new SkinFileEntry {
                        Name = packet.ReadString(MaxNameLength * 4),
                        Size = packet.ReadUInt(),
                        Hash = ReadBytes(packet, HashLength)
                    });
                }

                break;
            case SkinTransferMessageType.Request:
                Hash = ReadBytes(packet, HashLength);
                BlockIndex = packet.ReadUInt();
                Count = packet.ReadByte();
                break;
            case SkinTransferMessageType.Block:
                Hash = ReadBytes(packet, HashLength);
                FileSize = packet.ReadUInt();
                BlockIndex = packet.ReadUInt();

                var length = packet.ReadUShort();
                if (length > BlockSize) {
                    throw new Exception($"Skin block is too large: {length}");
                }

                Data = ReadBytes(packet, length);
                break;
            case SkinTransferMessageType.Unavailable:
                Hash = ReadBytes(packet, HashLength);
                break;
            default:
                throw new Exception($"Unknown skin transfer message type: {(byte) Type}");
        }
    }

    private static string Truncate(string value) {
        if (string.IsNullOrEmpty(value)) {
            return "";
        }

        return value.Length > MaxNameLength ? value.Substring(0, MaxNameLength) : value;
    }

    private static void WriteBytes(IPacket packet, byte[] bytes, int length) {
        var data = new byte[length];
        if (bytes != null) {
            Array.Copy(bytes, data, System.Math.Min(bytes.Length, length));
        }

        if (packet is Hkmp.Networking.Packet.Packet rawPacket) {
            rawPacket.Write(data);
            return;
        }

        foreach (var b in data) {
            packet.Write(b);
        }
    }

    private static byte[] ReadBytes(IPacket packet, int length) {
        if (packet is Hkmp.Networking.Packet.Packet rawPacket) {
            return rawPacket.ReadBytes(length);
        }

        var data = new byte[length];
        for (var i = 0; i < length; i++) {
            data[i] = packet.ReadByte();
        }

        return data;
    }
}
