// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Hkmp.Api.Command.Client;
using Hkmp.Game.Command.Server;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Random = System.Random;

namespace Hkmp.Game.Client;

/// <summary>
/// Give geo to a teammate with the chat command /geo &lt;amount&gt; [name] (aliases /гео, /pay).
/// The geo is deducted locally first and a request with a unique transfer id is sent to the server
/// (<see cref="GeoTransferCommand"/>). The server forwards the geo to the recipient and confirms to the sender, or
/// tells the sender to refund it. Transfer ids are remembered on every side, so a duplicated message never adds the
/// geo twice. Geo changes go through PlayerData, so they are saved like any other geo change.
/// </summary>
internal class GeoTransferManager : IClientCommand {
    /// <summary>
    /// How long to wait for the answer of the server before the geo is refunded.
    /// </summary>
    private const float ReplyTimeout = 30f;

    /// <inheritdoc />
    public string Trigger => "/geo";

    /// <inheritdoc />
    public string[] Aliases => new[] { "/гео", "/pay" };

    private readonly NetClient _netClient;

    private readonly Random _random = new();

    /// <summary>
    /// Transfers that were sent and not yet answered by the server, by transfer id.
    /// </summary>
    private readonly Dictionary<string, Pending> _pending = new();

    /// <summary>
    /// Ids of the transfers that were already finished (confirmed or refunded) or received, so duplicated
    /// messages are ignored.
    /// </summary>
    private readonly HashSet<string> _finished = new();

    private class Pending {
        public int Amount;
        public float Deadline;
        public string Request;
    }

    public GeoTransferManager(NetClient netClient) {
        _netClient = netClient;
    }

    public void RegisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    public void DeregisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
    }

    /// <inheritdoc />
    public void Execute(string[] arguments) {
        if (!_netClient.IsConnected) {
            Say("Передача гео работает только в сетевой игре");
            return;
        }

        var playerData = PlayerData.instance;
        var hero = HeroController.instance;
        var gm = global::GameManager.instance;
        if (playerData == null || hero == null || gm == null || SceneUtil.IsNonGameplayScene(gm.sceneName)) {
            Say("Передать гео можно только в игре");
            return;
        }

        var geo = playerData.GetInt("geo");
        if (arguments.Length < 2) {
            Say($"Используй {Trigger} <количество|все> [имя]. У тебя {geo} гео");
            return;
        }

        int amount;
        var amountText = arguments[1].ToLowerInvariant();
        if (amountText is "все" or "всё" or "all") {
            amount = geo;
        } else if (!int.TryParse(amountText, out amount)) {
            Say($"Неверное количество: {arguments[1]}");
            return;
        }

        if (amount <= 0) {
            Say(geo == 0 ? "У тебя нет гео" : "Количество гео должно быть больше нуля");
            return;
        }

        if (amount > geo) {
            Say($"У тебя только {geo} гео");
            return;
        }

        if (amount > GeoTransferCommand.MaxAmount) {
            Say($"За один раз можно передать не больше {GeoTransferCommand.MaxAmount} гео");
            return;
        }

        if (hero.cState.dead || _pending.Count >= 5) {
            Say("Сейчас передать гео невозможно, попробуй через секунду");
            return;
        }

        var name = string.Join(" ", arguments.Skip(2));
        var transferId = NewTransferId();
        var request = $"{GeoTransferCommand.RequestTrigger} {transferId} {amount}";
        if (name.Length > 0) {
            request += $" \"{name.Replace("\"", "")}\"";
        }

        // Deduct first, so the geo can never exist twice; the server tells us to refund it on failure
        hero.TakeGeo(amount);
        _pending[transferId] = new Pending {
            Amount = amount,
            Deadline = Time.unscaledTime + ReplyTimeout,
            Request = $"{GeoTransferCommand.RequestTrigger} {transferId} "
        };

        Logger.Info($"Sending geo transfer {transferId}: {amount} geo to '{name}'");
        _netClient.UpdateManager.SetChatMessage(request);
    }

    /// <summary>
    /// Handle a chat message from the server if it belongs to a geo transfer.
    /// </summary>
    /// <returns>True if the message must not be shown.</returns>
    public bool TryHandleServerMessage(string message) {
        if (message == null) {
            return false;
        }

        if (!message.StartsWith(GeoTransferCommand.ReplyPrefix)) {
            // A host without the geo transfer command broadcasts the request as a normal chat message.
            // Then the transfer never happens, so refund it and hide the message
            foreach (var pair in _pending) {
                if (message.Contains(pair.Value.Request)) {
                    Finish(pair.Key, false, "хост не поддерживает передачу гео (другая версия мода)");
                    return true;
                }
            }

            return false;
        }

        var parts = message.Substring(GeoTransferCommand.ReplyPrefix.Length).Split(new[] { '|' }, 4);
        if (parts.Length < 4 || !int.TryParse(parts[2], out var amount) || amount <= 0) {
            Logger.Warn($"Malformed geo transfer message: {message}");
            return true;
        }

        switch (parts[0]) {
            case GeoTransferCommand.TypeGive:
                Receive(parts[1], amount, parts[3]);
                break;
            case GeoTransferCommand.TypeConfirm:
                if (_pending.ContainsKey(parts[1])) {
                    Finish(parts[1], true, parts[3]);
                }

                break;
            case GeoTransferCommand.TypeRefund:
                if (_pending.ContainsKey(parts[1])) {
                    Finish(parts[1], false, parts[3]);
                }

                break;
            default:
                Logger.Warn($"Unknown geo transfer message: {message}");
                break;
        }

        return true;
    }

    private void Receive(string key, int amount, string senderName) {
        if (!_finished.Add("in:" + key)) {
            Logger.Info($"Ignoring duplicated incoming geo transfer {key}");
            return;
        }

        AddGeo(amount);
        Logger.Info($"Received geo transfer {key}: {amount} geo from {senderName}");
        Say($"{senderName} передал тебе {amount} гео");
    }

    /// <summary>
    /// Finish a pending outgoing transfer: on success only report it, otherwise refund the geo.
    /// </summary>
    private void Finish(string transferId, bool delivered, string detail) {
        if (!_pending.TryGetValue(transferId, out var pending)) {
            return;
        }

        _pending.Remove(transferId);
        if (!_finished.Add("out:" + transferId)) {
            return;
        }

        if (delivered) {
            Logger.Info($"Geo transfer {transferId} of {pending.Amount} geo delivered to {detail}");
            Say($"Ты передал {pending.Amount} гео игроку {detail}");
            return;
        }

        AddGeo(pending.Amount);
        Logger.Info($"Geo transfer {transferId} refunded ({pending.Amount} geo): {detail}");
        Say($"Гео не передано ({detail}), {pending.Amount} гео возвращено");
    }

    private void OnUpdate() {
        if (_pending.Count == 0) {
            return;
        }

        if (!_netClient.IsConnected) {
            // The request may or may not have reached the server, so neither refund (the teammate may have the geo)
            // nor keep waiting. Report it, so the players can settle it by hand
            foreach (var pair in _pending) {
                Logger.Warn($"Connection lost, geo transfer {pair.Key} of {pair.Value.Amount} geo is unconfirmed");
                Say($"Связь потеряна: передача {pair.Value.Amount} гео не подтверждена");
            }

            _pending.Clear();
            return;
        }

        foreach (var transferId in _pending.Where(p => Time.unscaledTime > p.Value.Deadline).Select(p => p.Key)
                     .ToList()) {
            // Messages are reliable and ordered while connected, so no answer means the server did not handle it
            Finish(transferId, false, "сервер не ответил");
        }
    }

    private string NewTransferId() {
        var bytes = new byte[6];
        _random.NextBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>
    /// Add geo through the hero (shows the counter animation) or, without hero, directly to the player data.
    /// </summary>
    private static void AddGeo(int amount) {
        var hero = HeroController.instance;
        if (hero != null) {
            hero.AddGeo(amount);
        } else if (PlayerData.instance != null) {
            PlayerData.instance.AddGeo(amount);
        } else {
            Logger.Warn($"Could not add {amount} geo, no player data");
        }
    }

    private static void Say(string message) {
        UiManager.InternalChatBox.AddMessage(message);
    }
}
