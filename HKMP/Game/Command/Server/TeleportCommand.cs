// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Globalization;
using System.Linq;
using Hkmp.Api.Command;
using Hkmp.Api.Command.Server;
using Hkmp.Game.Server;

namespace Hkmp.Game.Command.Server;

/// <summary>
/// Command for teleporting to another player: replies to the requesting client with the scene and position of the
/// target, the client then moves there (see Game.Client.TeammateTeleportManager).
/// </summary>
internal class TeleportCommand : IServerCommand {
    /// <summary>
    /// Prefix of the chat message that carries the reply. Starts with a control character, so it can never be typed
    /// and is never shown in the chat.
    /// </summary>
    public const string ReplyPrefix = "\u0001HKMP_TP|";

    /// <inheritdoc />
    public string Trigger => "/tp";

    /// <inheritdoc />
    public string[] Aliases => new[] { "/тп", "/teleport" };

    /// <inheritdoc />
    public bool AuthorizedOnly => false;

    private readonly ServerManager _serverManager;

    public TeleportCommand(ServerManager serverManager) {
        _serverManager = serverManager;
    }

    /// <inheritdoc />
    public void Execute(ICommandSender commandSender, string[] arguments) {
        if (commandSender is not IPlayerCommandSender playerSender) {
            commandSender.SendMessage("Телепорт доступен только игрокам");
            return;
        }

        var others = _serverManager.Players.Where(p => p.Id != playerSender.Id).ToList();
        if (others.Count == 0) {
            commandSender.SendMessage("Нет других игроков для телепорта");
            return;
        }

        var target = others[0];
        if (arguments.Length > 1) {
            var name = string.Join(" ", arguments.Skip(1));
            target = others.FirstOrDefault(p => string.Equals(p.Username, name, StringComparison.OrdinalIgnoreCase))
                     ?? others.FirstOrDefault(p => p.Username.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (target == null) {
                commandSender.SendMessage($"Игрок '{name}' не найден. Онлайн: {string.Join(", ", others.Select(p => p.Username))}");
                return;
            }
        }

        if (string.IsNullOrEmpty(target.CurrentScene)) {
            commandSender.SendMessage($"{target.Username} ещё не в игре");
            return;
        }

        var x = target.Position.X.ToString(CultureInfo.InvariantCulture);
        var y = target.Position.Y.ToString(CultureInfo.InvariantCulture);
        commandSender.SendMessage($"{ReplyPrefix}{target.Id}|{target.CurrentScene}|{x}|{y}|{target.Username}");
    }
}
