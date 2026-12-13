// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System.Collections.Generic;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Settings;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client;

/// <summary>
/// Moves the local player into an arena when its doors close with the local player outside and a teammate inside.
///
/// Arena doors are "Battle Gate" entities that HKMP already synchronises (full synchronisation), so every client
/// sees a door close. A door counts as closed when its solid collider is enabled. When a door closes, each client
/// checks for itself whether the door separates it from a teammate; the inside of the arena is the side of the door
/// where the living enemies are, which gives the same answer on every client. No extra network traffic is needed.
/// </summary>
internal class ArenaTeleportManager {
    /// <summary>
    /// Seconds between checks of the doors.
    /// </summary>
    private const float CheckInterval = 0.2f;

    /// <summary>
    /// How long after a door closed a teleport may still happen, e.g. while waiting for enemies to spawn or for the
    /// local player to finish a dash or transition.
    /// </summary>
    private const float TeleportWindow = 6f;

    /// <summary>
    /// Maximum distance of an enemy from the door to count for deciding which side is the arena.
    /// </summary>
    private const float EnemySearchRadius = 40f;

    private readonly NetClient _netClient;
    private readonly ServerSettings _serverSettings;
    private readonly PlayerManager _playerManager;
    private readonly EntityManager _entityManager;
    private readonly CoopSpectatorManager _spectatorManager;

    /// <summary>
    /// The last seen closed state of each door.
    /// </summary>
    private readonly Dictionary<GameObject, bool> _gateClosed = new();

    /// <summary>
    /// Doors that closed recently, with the time until which a teleport across them may happen.
    /// </summary>
    private readonly Dictionary<GameObject, float> _recentlyClosed = new();

    private float _nextCheck;

    public ArenaTeleportManager(
        NetClient netClient,
        ServerSettings serverSettings,
        PlayerManager playerManager,
        EntityManager entityManager,
        CoopSpectatorManager spectatorManager
    ) {
        _netClient = netClient;
        _serverSettings = serverSettings;
        _playerManager = playerManager;
        _entityManager = entityManager;
        _spectatorManager = spectatorManager;
    }

    public void RegisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
    }

    public void DeregisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
        Reset();
    }

    private void Reset() {
        _gateClosed.Clear();
        _recentlyClosed.Clear();
    }

    private void OnSceneChanged(UnityEngine.SceneManagement.Scene oldScene, UnityEngine.SceneManagement.Scene newScene) {
        Reset();
    }

    private void OnUpdate() {
        if (Time.unscaledTime < _nextCheck) {
            return;
        }

        _nextCheck = Time.unscaledTime + CheckInterval;

        if (!_netClient.IsConnected || !_serverSettings.ArenaTeleport) {
            return;
        }

        UpdateGateStates();

        if (_recentlyClosed.Count == 0) {
            return;
        }

        List<GameObject> finished = null;
        foreach (var pair in _recentlyClosed) {
            var gate = pair.Key;
            if (gate == null || Time.unscaledTime > pair.Value || !IsClosed(gate) || TryTeleportAcross(gate)) {
                (finished ??= new List<GameObject>()).Add(gate);
            }
        }

        if (finished != null) {
            foreach (var gate in finished) {
                _recentlyClosed.Remove(gate);
            }
        }
    }

    /// <summary>
    /// Detect doors that went from open to closed. The state at first sight is only recorded, so doors that are
    /// closed by default (e.g. permanently locked gates) never trigger a teleport.
    /// </summary>
    private void UpdateGateStates() {
        foreach (var gate in _entityManager.GetVisibleBattleGates()) {
            var closed = IsClosed(gate);
            if (_gateClosed.TryGetValue(gate, out var wasClosed) && !wasClosed && closed) {
                Logger.Info($"Arena door '{gate.name}' closed");
                _recentlyClosed[gate] = Time.unscaledTime + TeleportWindow;
            }

            _gateClosed[gate] = closed;
        }
    }

    /// <summary>
    /// Whether the door blocks the way: it has an enabled solid collider.
    /// </summary>
    private static bool IsClosed(GameObject gate) {
        if (!gate.activeInHierarchy) {
            return false;
        }

        foreach (var collider in gate.GetComponentsInChildren<Collider2D>()) {
            if (collider.enabled && !collider.isTrigger) {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Get the combined bounds of the solid colliders of the door.
    /// </summary>
    private static Bounds GetGateBounds(GameObject gate) {
        var bounds = new Bounds(gate.transform.position, Vector3.zero);
        var first = true;
        foreach (var collider in gate.GetComponentsInChildren<Collider2D>()) {
            if (!collider.enabled || collider.isTrigger) {
                continue;
            }

            if (first) {
                bounds = collider.bounds;
                first = false;
            } else {
                bounds.Encapsulate(collider.bounds);
            }
        }

        return bounds;
    }

    /// <summary>
    /// Teleport the local player to a teammate if the given closed door separates them and the teammate is on the
    /// arena side.
    /// </summary>
    /// <returns>True if the check is finished (teleported or nothing to do), false to try again later.</returns>
    private bool TryTeleportAcross(GameObject gate) {
        var hero = HeroController.instance;
        if (hero == null || _spectatorManager.IsLocalSpectating) {
            return true;
        }

        var state = hero.cState;
        if (state.dead || state.hazardDeath || state.hazardRespawning || state.transitioning) {
            // Not now, try again within the window
            return false;
        }

        var bounds = GetGateBounds(gate);
        // A door taller than wide blocks horizontal movement, so its sides are left and right; otherwise up and down
        var horizontal = bounds.size.y >= bounds.size.x;

        int Side(Vector3 position) {
            var delta = horizontal ? position.x - bounds.center.x : position.y - bounds.center.y;
            return delta >= 0 ? 1 : -1;
        }

        var arenaSide = GetArenaSide(bounds, Side);
        if (arenaSide == 0) {
            // Enemies have not spawned yet, try again
            return false;
        }

        var heroPosition = hero.transform.position;
        if (Side(heroPosition) == arenaSide) {
            // We are inside, nothing to do
            return true;
        }

        foreach (var playerData in _playerManager.GetPlayersInLocalScene()) {
            if (_spectatorManager.IsRemoteDowned(playerData.Id)) {
                continue;
            }

            var playerObject = playerData.PlayerObject;
            if (playerObject == null || !playerObject.activeInHierarchy) {
                continue;
            }

            var target = playerObject.transform.position;
            if (Side(target) != arenaSide) {
                continue;
            }

            Teleport(hero, target);
            Logger.Info($"Teleported into arena behind door '{gate.name}' to player {playerData.Id}");
            UiManager.InternalChatBox.AddMessage($"Двери арены закрылись: ты перенесён к {playerData.Username}");
            return true;
        }

        // No teammate inside the arena, so we were not left behind
        return true;
    }

    /// <summary>
    /// Determine the side of the door that is the arena: the side with the most living enemies near the door.
    /// </summary>
    /// <returns>1 or -1 for the side, or 0 if undetermined.</returns>
    private static int GetArenaSide(Bounds bounds, System.Func<Vector3, int> side) {
        var balance = 0;
        foreach (var healthManager in Object.FindObjectsOfType<HealthManager>()) {
            if (healthManager.isDead || !healthManager.gameObject.activeInHierarchy) {
                continue;
            }

            var position = healthManager.transform.position;
            if (Vector2.Distance(position, bounds.center) > EnemySearchRadius) {
                continue;
            }

            balance += side(position);
        }

        return balance > 0 ? 1 : balance < 0 ? -1 : 0;
    }

    private static void Teleport(HeroController hero, Vector3 target) {
        var rigidbody = hero.GetComponent<Rigidbody2D>();
        if (rigidbody != null) {
            rigidbody.velocity = Vector2.zero;
        }

        hero.transform.position = new Vector3(target.x, target.y + 0.3f, hero.transform.position.z);
    }
}
