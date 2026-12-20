// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Api.Command;
using Hkmp.Api.Command.Server;
using Hkmp.Game.Server;
using Hkmp.Logging;

namespace Hkmp.Game.Command.Server;

/// <summary>
/// Internal server command that relays a geo transfer between two players. It is not typed by users: the client
/// command /geo (see Game.Client.GeoTransferManager) first deducts the geo locally and then sends
/// "/hkmp_geo &lt;transferId&gt; &lt;amount&gt; [name]". The server forwards the geo to the recipient and confirms
/// to the sender, or tells the sender to refund it if the transfer is not possible.
/// </summary>
internal class GeoTransferCommand : IServerCommand {
    /// <summary>
    /// The trigger of the internal request command sent by the client.
    /// </summary>
    public const string RequestTrigger = "/hkmp_geo";

    /// <summary>
    /// Prefix of the chat messages that carry the replies. Starts with a control character, so it can never be typed
    /// and is never shown in the chat.
    /// </summary>
    public const string ReplyPrefix = "\u0001HKMP_GEO|";

    /// <summary>
    /// Reply type for the recipient: add the geo.
    /// </summary>
    public const string TypeGive = "give";

    /// <summary>
    /// Reply type for the sender: the geo was delivered.
    /// </summary>
    public const string TypeConfirm = "ok";

    /// <summary>
    /// Reply type for the sender: the geo was not delivered and must be refunded.
    /// </summary>
    public const string TypeRefund = "refund";

    /// <summary>
    /// The maximum amount of geo in a single transfer.
    /// </summary>
    public const int MaxAmount = 100000;

    /// <inheritdoc />
    public string Trigger => RequestTrigger;

    /// <inheritdoc />
    public string[] Aliases => Array.Empty<string>();

    /// <inheritdoc />
    public bool AuthorizedOnly => false;

    private readonly ServerManager _serverManager;

    /// <summary>
    /// Keys ("senderId:transferId") of the transfers that were already handled, so a duplicated request never
    /// delivers the geo twice.
    /// </summary>
    private readonly HashSet<string> _handledTransfers = new();

    private readonly object _lock = new();

    public GeoTransferCommand(ServerManager serverManager) {
        _serverManager = serverManager;
    }

    /// <inheritdoc />
    public void Execute(ICommandSender commandSender, string[] arguments) {
        if (commandSender is not IPlayerCommandSender playerSender) {
            commandSender.SendMessage("Передача гео доступна только игрокам");
            return;
        }

        // Without a valid transfer id and amount the client cannot refund anything, so this was typed by hand
        if (arguments.Length < 3 || !IsValidTransferId(arguments[1]) || !int.TryParse(arguments[2], out var amount)) {
            commandSender.SendMessage("Используй /geo <количество> [имя]");
            return;
        }

        var transferId = arguments[1];
        var key = $"{playerSender.Id}:{transferId}";
        lock (_lock) {
            if (!_handledTransfers.Add(key)) {
                Logger.Info($"Ignoring duplicated geo transfer {key}");
                return;
            }
        }

        void Refund(string reason) {
            Logger.Info($"Geo transfer {key} of {amount} refused: {reason}");
            commandSender.SendMessage($"{ReplyPrefix}{TypeRefund}|{transferId}|{amount}|{reason}");
        }

        if (amount <= 0 || amount > MaxAmount) {
            Refund("неверное количество гео");
            return;
        }

        var players = _serverManager.Players;
        var sender = players.FirstOrDefault(p => p.Id == playerSender.Id);
        var others = players.Where(p => p.Id != playerSender.Id).ToList();
        if (others.Count == 0) {
            Refund("нет других игроков");
            return;
        }

        var target = others.Count == 1 ? others[0] : null;
        if (arguments.Length > 3) {
            var name = string.Join(" ", arguments.Skip(3));
            target = others.FirstOrDefault(p => string.Equals(p.Username, name, StringComparison.OrdinalIgnoreCase))
                     ?? others.FirstOrDefault(p => p.Username.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (target == null) {
                Refund($"игрок '{name}' не найден. Онлайн: {string.Join(", ", others.Select(p => p.Username))}");
                return;
            }
        } else if (target == null) {
            Refund($"укажи имя. Онлайн: {string.Join(", ", others.Select(p => p.Username))}");
            return;
        }

        if (string.IsNullOrEmpty(target.CurrentScene)) {
            Refund($"{target.Username} ещё не в игре");
            return;
        }

        var senderName = sender?.Username ?? "Игрок";
        try {
            _serverManager.SendMessage(target.Id, $"{ReplyPrefix}{TypeGive}|{key}|{amount}|{senderName}");
        } catch (Exception e) {
            Logger.Warn($"Could not forward geo transfer {key}: {e.Message}");
            Refund($"не удалось передать гео игроку {target.Username}");
            return;
        }

        Logger.Info($"Geo transfer {key}: {amount} geo from {senderName} to {target.Username}");
        commandSender.SendMessage($"{ReplyPrefix}{TypeConfirm}|{transferId}|{amount}|{target.Username}");
    }

    /// <summary>
    /// Whether the given string is a transfer id as generated by the client: 4 to 16 hex characters.
    /// </summary>
    private static bool IsValidTransferId(string transferId) {
        if (transferId.Length < 4 || transferId.Length > 16) {
            return false;
        }

        return transferId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
