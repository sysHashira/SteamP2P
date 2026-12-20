// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System.Globalization;
using Hkmp.Game.Command.Server;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client;

/// <summary>
/// Teleport to a teammate with the chat command /tp [name]. The server replies with the scene and position of the
/// teammate (<see cref="TeleportCommand"/>). In the same scene the knight is moved directly, e.g. into an arena whose
/// doors closed. In another scene the knight travels there like a Dream Gate warp: the arrival position is the
/// teammate's position, then it is corrected to the teammate's avatar once that becomes visible.
/// </summary>
internal class TeammateTeleportManager {
    /// <summary>
    /// How long to wait for the scene transition and the avatar of the teammate.
    /// </summary>
    private const float PendingTimeout = 20f;

    private readonly NetClient _netClient;
    private readonly PlayerManager _playerManager;
    private readonly CoopSpectatorManager _spectatorManager;

    /// <summary>
    /// A teleport to another scene that is in progress.
    /// </summary>
    private class Pending {
        public ushort Id;
        public string Username;
        public string Scene;
        public Vector2 Position;
        public float Deadline;
        public float OldDreamGateX;
        public float OldDreamGateY;
        public bool DreamGateRestored;
        public bool Arrived;
    }

    private Pending _pending;

    public TeammateTeleportManager(NetClient netClient, PlayerManager playerManager,
        CoopSpectatorManager spectatorManager) {
        _netClient = netClient;
        _playerManager = playerManager;
        _spectatorManager = spectatorManager;
    }

    public void RegisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    public void DeregisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
        RestoreDreamGate();
        _pending = null;
    }

    /// <summary>
    /// Handle a chat message from the server if it is a teleport reply.
    /// </summary>
    /// <returns>True if the message was a teleport reply and must not be shown.</returns>
    public bool TryHandleServerMessage(string message) {
        if (message == null || !message.StartsWith(TeleportCommand.ReplyPrefix)) {
            return false;
        }

        var parts = message.Substring(TeleportCommand.ReplyPrefix.Length).Split(new[] { '|' }, 5);
        if (parts.Length < 5 ||
            !ushort.TryParse(parts[0], out var id) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) {
            Logger.Warn($"Malformed teleport reply: {message}");
            return true;
        }

        Teleport(id, parts[1], new Vector2(x, y), parts[4]);
        return true;
    }

    private void Teleport(ushort id, string scene, Vector2 position, string username) {
        var hero = HeroController.instance;
        var gm = global::GameManager.instance;
        if (hero == null || gm == null || !_netClient.IsConnected) {
            return;
        }

        if (_spectatorManager.IsLocalSpectating) {
            Say("Нельзя телепортироваться, пока ты наблюдаешь за боем");
            return;
        }

        var state = hero.cState;
        if (state.dead || state.transitioning || state.hazardDeath || state.hazardRespawning || _pending != null) {
            Say("Сейчас телепорт невозможен, попробуй через секунду");
            return;
        }

        var currentScene = gm.sceneName;
        if (scene == currentScene) {
            var target = FindAvatar(id);
            MoveHero(hero, target != null ? (Vector2) target.transform.position : position);
            Logger.Info($"Teleported to player {id} in the same scene {scene}");
            Say($"Ты перенесён к {username}");
            return;
        }

        var currentZone = gm.GetCurrentMapZone();
        if (currentZone == "DREAM_WORLD" || currentZone == "GODS_GLORY") {
            Say("Из грёз и Годхоума телепорт в другую комнату невозможен");
            return;
        }

        if (scene.StartsWith("Dream_") || scene.StartsWith("GG_") || scene.StartsWith("Cinematic") ||
            scene.StartsWith("Menu") || scene == "Opening_Sequence") {
            Say($"{username} сейчас в грёзах, в Годхоуме или в катсцене, туда телепорт невозможен");
            return;
        }

        if (!hero.acceptingInput || state.onConveyor) {
            Say("Сейчас телепорт невозможен, попробуй через секунду");
            return;
        }

        var playerData = PlayerData.instance;
        _pending = new Pending {
            Id = id,
            Username = username,
            Scene = scene,
            Position = position,
            Deadline = Time.unscaledTime + PendingTimeout,
            OldDreamGateX = playerData.GetFloat("dreamGateX"),
            OldDreamGateY = playerData.GetFloat("dreamGateY")
        };

        // The "dreamGate" entry places the knight at dreamGateX/Y, so the arrival is at the teammate's position
        // instead of at some door. The real Dream Gate location is restored right after the arrival
        playerData.SetFloat("dreamGateX", position.x);
        playerData.SetFloat("dreamGateY", position.y + 0.5f);

        Logger.Info($"Teleporting to player {id} in scene {scene} at {position}");
        Say($"Переносимся к {username} ({scene})...");

        gm.BeginSceneTransition(new global::GameManager.SceneLoadInfo {
            SceneName = scene,
            EntryGateName = "dreamGate",
            HeroLeaveDirection = GlobalEnums.GatePosition.unknown,
            EntryDelay = 0f,
            WaitForSceneTransitionCameraFade = true,
            PreventCameraFadeOut = false,
            Visualization = global::GameManager.SceneLoadVisualizations.Default,
            AlwaysUnloadUnusedAssets = false
        });
    }

    private void OnUpdate() {
        if (_pending == null) {
            return;
        }

        var gm = global::GameManager.instance;
        var hero = HeroController.instance;
        if (Time.unscaledTime > _pending.Deadline || gm == null || hero == null || !_netClient.IsConnected) {
            Logger.Info("Teleport to player finished or timed out");
            RestoreDreamGate();
            _pending = null;
            return;
        }

        if (gm.sceneName != _pending.Scene || hero.cState.transitioning) {
            return;
        }

        // Arrived: the Dream Gate entry has used the position, so restore the real Dream Gate location
        RestoreDreamGate();
        if (!_pending.Arrived) {
            _pending.Arrived = true;
            Logger.Info($"Arrived in scene {_pending.Scene} after teleport");

            // The Dream Gate entry does not fade the camera back in (in the base game the Dream Gate effect does
            // that), which left the screen black until the next room transition
            gm.FadeSceneIn();
        }

        if (!hero.acceptingInput) {
            return;
        }

        // Correct the position to the teammate's avatar, which is more accurate than the server's position
        var avatar = FindAvatar(_pending.Id);
        if (avatar == null) {
            return;
        }

        if (Vector2.Distance(hero.transform.position, avatar.transform.position) > 3f) {
            MoveHero(hero, avatar.transform.position);
        }

        Say($"Ты перенесён к {_pending.Username}");
        _pending = null;
    }

    private void RestoreDreamGate() {
        if (_pending == null || _pending.DreamGateRestored || PlayerData.instance == null) {
            return;
        }

        PlayerData.instance.SetFloat("dreamGateX", _pending.OldDreamGateX);
        PlayerData.instance.SetFloat("dreamGateY", _pending.OldDreamGateY);
        _pending.DreamGateRestored = true;
    }

    private GameObject FindAvatar(ushort id) {
        foreach (var playerData in _playerManager.GetPlayersInLocalScene()) {
            if (playerData.Id == id && playerData.PlayerObject != null && playerData.PlayerObject.activeInHierarchy) {
                return playerData.PlayerObject;
            }
        }

        return null;
    }

    private static void MoveHero(HeroController hero, Vector2 target) {
        var rigidbody = hero.GetComponent<Rigidbody2D>();
        if (rigidbody != null) {
            rigidbody.velocity = Vector2.zero;
        }

        hero.transform.position = new Vector3(target.x, target.y + 0.3f, hero.transform.position.z);
    }

    private static void Say(string message) {
        UiManager.InternalChatBox.AddMessage(message);
    }
}
