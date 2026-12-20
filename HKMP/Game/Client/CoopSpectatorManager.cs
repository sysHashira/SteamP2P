// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Hkmp.Game.Client.Entity;
using Hkmp.Game.Settings;
using Hkmp.Networking.Client;
using Hkmp.Ui;
using Hkmp.Util;
using UnityEngine;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client;

/// <summary>
/// Spectator mode for boss fights. When the local player dies while a boss is alive and another player in the
/// scene is still standing, the death is postponed: the knight becomes invisible and intangible and the camera
/// follows a teammate. When all bosses in the scene are dead, the spectator is revived with half health. When no
/// teammate is left standing, the postponed death happens for real (shade, bench respawn).
///
/// In the Colosseum of Fools trials there is no boss between waves, so there the condition is "trial still running"
/// instead: the spectator is revived when the trial is detected as finished (see the Colosseum region).
///
/// The "down" state of other players is derived from the existing PlayerDeath packet (which also hides their
/// avatar) and is cleared when they leave the scene or when the boss dies, so no new network packet is needed.
/// </summary>
internal class CoopSpectatorManager {
    /// <summary>
    /// Seconds between scans of the scene for living bosses.
    /// </summary>
    private const float BossScanInterval = 0.25f;

    private static readonly FieldInfo UnlockBossSceneField =
        typeof(HealthManager).GetField("unlockBossScene", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MethodInfo DieMethod =
        typeof(HeroController).GetMethod("Die", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly NetClient _netClient;
    private readonly ServerSettings _serverSettings;
    private readonly PlayerManager _playerManager;
    private readonly EntityManager _entityManager;

    /// <summary>
    /// IDs of remote players that went down in the current scene.
    /// </summary>
    private readonly HashSet<ushort> _downedPlayers = new();

    /// <summary>
    /// Cache of whether a health manager belongs to a boss.
    /// </summary>
    private readonly Dictionary<HealthManager, bool> _isBossCache = new();

    /// <summary>
    /// Whether the local player is currently spectating.
    /// </summary>
    public bool IsLocalSpectating { get; private set; }

    /// <summary>
    /// The ID of the player being spectated.
    /// </summary>
    private ushort? _spectatedId;

    /// <summary>
    /// The position where the local player went down, used as shade position on a real death.
    /// </summary>
    private Vector3 _downPosition;

    /// <summary>
    /// The layer of the knight before going down.
    /// </summary>
    private int _originalLayer;

    private float _nextBossScan;
    private bool _bossAliveCached;

    public CoopSpectatorManager(
        NetClient netClient,
        ServerSettings serverSettings,
        PlayerManager playerManager,
        EntityManager entityManager
    ) {
        _netClient = netClient;
        _entityManager = entityManager;
        _serverSettings = serverSettings;
        _playerManager = playerManager;
    }

    public void RegisterHooks() {
        _instance = this;
        IL.HeroController.TakeDamage += HeroControllerTakeDamageIL;
        On.HealthManager.Die += HealthManagerOnDie;
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
    }

    public void DeregisterHooks() {
        IL.HeroController.TakeDamage -= HeroControllerTakeDamageIL;
        On.HealthManager.Die -= HealthManagerOnDie;
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;

        if (IsLocalSpectating) {
            var hero = HeroController.instance;
            if (global::GameManager.instance != null &&
                global::GameManager.instance.gameState == GlobalEnums.GameState.PLAYING) {
                // Disconnected while spectating in-game, finish the death so the game state stays consistent
                RealDeath();
            } else if (hero != null) {
                // Quitting to the menu, only undo the spectator changes to the knight
                RestoreHero(hero);
                hero.RegainControl();
            } else {
                IsLocalSpectating = false;
            }
        }

        _downedPlayers.Clear();
        _isBossCache.Clear();
        _diedHealthManagers.Clear();
        ResetColosseumState();
    }

    /// <summary>
    /// Whether the remote player with the given ID is down (dead or spectating) in the current scene.
    /// </summary>
    public bool IsRemoteDowned(ushort id) {
        return _downedPlayers.Contains(id);
    }

    /// <summary>
    /// Called when a PlayerDeath packet for a remote player is received.
    /// </summary>
    public void OnRemotePlayerDeath(ushort id) {
        _downedPlayers.Add(id);
        Logger.Info($"Player {id} went down");

        // In a running Colosseum trial, remember the wave so the avatar comes back with the player (wave revive)
        if (IsInColosseumTrial() && !_colosseumFinished && GetColosseumReviveWaves() > 0) {
            _remoteDownWaveCounts[id] = _colosseumWavesStarted;
            Logger.Info(
                $"  Colosseum trial {_colosseumScene}: went down at wave {_colosseumLastWaveNumber}, " +
                $"comes back after {GetColosseumReviveWaves()} waves"
            );
        }
    }

    /// <summary>
    /// Called when a remote player leaves the local scene.
    /// </summary>
    public void OnRemotePlayerLeftScene(ushort id) {
        _downedPlayers.Remove(id);
        _remoteDownWaveCounts.Remove(id);
    }

    private void OnSceneChanged(UnityEngine.SceneManagement.Scene oldScene, UnityEngine.SceneManagement.Scene newScene) {
        _downedPlayers.Clear();
        _isBossCache.Clear();
        _diedHealthManagers.Clear();
        _firstSeenHp.Clear();
        ResetColosseumState();
    }

    /// <summary>
    /// Get the player object of a remote player in the scene that is still standing, preferring the given ID.
    /// </summary>
    public GameObject GetStandingRemotePlayer(ushort? preferredId, out ushort id) {
        if (preferredId.HasValue && IsStanding(preferredId.Value, out var preferred)) {
            id = preferredId.Value;
            return preferred;
        }

        foreach (var playerData in _playerManager.GetPlayersInLocalScene()) {
            if (IsStanding(playerData.Id, out var playerObject)) {
                id = playerData.Id;
                return playerObject;
            }
        }

        id = 0;
        return null;
    }

    private bool IsStanding(ushort id, out GameObject playerObject) {
        playerObject = null;
        if (_downedPlayers.Contains(id)) {
            return false;
        }

        playerObject = _playerManager.GetPlayerObject(id);
        return playerObject != null && playerObject.activeInHierarchy;
    }

    /// <summary>
    /// HKMP entity types that are bosses (or boss-like mini-bosses).
    /// </summary>
    private static readonly HashSet<EntityType> BossTypes = new() {
        EntityType.FalseKnight, EntityType.FalseKnightHead, EntityType.GruzMother, EntityType.BroodingMawlek,
        EntityType.BroodingMawlekHead, EntityType.MassiveMossCharger, EntityType.VengeflyKing, EntityType.Hornet,
        EntityType.Uumuu, EntityType.MantisLord, EntityType.SoulWarrior, EntityType.SoulMaster,
        EntityType.SoulMasterPhase2, EntityType.WatcherKnight, EntityType.TheCollector, EntityType.DungDefender,
        EntityType.Flukemarm, EntityType.CrystalGuardian, EntityType.EnragedGuardian, EntityType.Nosk,
        EntityType.BrokenVessel, EntityType.LostKin, EntityType.TraitorLord, EntityType.Oblobble, EntityType.Zote,
        EntityType.Tamer, EntityType.Beast, EntityType.Xero, EntityType.Gorb, EntityType.ElderHu, EntityType.Marmu,
        EntityType.NoEyes, EntityType.Galien, EntityType.Markoth, EntityType.HollowKnight, EntityType.Radiance,
        EntityType.GreyPrinceZote, EntityType.WhiteDefender, EntityType.Grimm, EntityType.NightmareKingGrimm,
        EntityType.HiveKnight, EntityType.PaleLurker, EntityType.SoulTyrant, EntityType.SoulTyrantPhase2,
        EntityType.Oro, EntityType.Mato, EntityType.Sheo, EntityType.Sly, EntityType.PureVessel,
        EntityType.WingedNosk, EntityType.AbsoluteRadiance, EntityType.Kingsmould
    };

    /// <summary>
    /// HP that an enemy has when first seen, at or above which it is considered a boss if no other information is
    /// available (e.g. without full synchronisation).
    /// </summary>
    private const int BossHpThreshold = 200;

    /// <summary>
    /// The HP of each health manager when it was first seen.
    /// </summary>
    private readonly Dictionary<HealthManager, int> _firstSeenHp = new();

    private float _nextHpRecord;

    /// <summary>
    /// Whether the given health manager belongs to a boss: a registered boss entity, a boss that unlocks a Hall of
    /// Gods statue, a boss in a Godhome boss scene, or an enemy with a lot of HP.
    /// </summary>
    public bool IsBossEnemy(HealthManager healthManager) => healthManager != null && IsBoss(healthManager, out _);

    private bool IsBoss(HealthManager healthManager, out string reason) {
        reason = null;
        if (_isBossCache.TryGetValue(healthManager, out var cached) && cached) {
            reason = "cached";
            return true;
        }

        if (_entityManager.TryGetEntityType(healthManager.gameObject, out var type) && BossTypes.Contains(type)) {
            reason = $"entity {type}";
        } else if (UnlockBossSceneField != null &&
                   UnlockBossSceneField.GetValue(healthManager) is Object o && o != null) {
            reason = "statue";
        } else if (BossSceneController.IsBossScene && BossSceneController.Instance != null &&
                   BossSceneController.Instance.bosses != null &&
                   System.Array.IndexOf(BossSceneController.Instance.bosses, healthManager) >= 0) {
            reason = "godhome";
        } else if (_firstSeenHp.TryGetValue(healthManager, out var hp) ? hp >= BossHpThreshold
                       : healthManager.hp >= BossHpThreshold) {
            reason = "hp";
        }

        if (reason == null) {
            // Not cached, since the entity might not be registered yet
            return false;
        }

        _isBossCache[healthManager] = true;
        return true;
    }

    /// <summary>
    /// Remember the HP of enemies when they are first seen, so the HP heuristic is not fooled by a damaged boss.
    /// </summary>
    private void RecordFirstSeenHp() {
        if (Time.unscaledTime < _nextHpRecord) {
            return;
        }

        _nextHpRecord = Time.unscaledTime + 1f;
        foreach (var healthManager in Object.FindObjectsOfType<HealthManager>()) {
            if (!_firstSeenHp.ContainsKey(healthManager)) {
                _firstSeenHp[healthManager] = healthManager.hp;
            }
        }
    }

    /// <summary>
    /// Find an alive and active boss in the current scene.
    /// </summary>
    private HealthManager FindAliveBoss(out string reason) {
        reason = null;
        foreach (var healthManager in Object.FindObjectsOfType<HealthManager>()) {
            if (!healthManager.isDead && !_diedHealthManagers.Contains(healthManager) &&
                healthManager.gameObject.activeInHierarchy &&
                IsBoss(healthManager, out reason)) {
                return healthManager;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a boss is alive and active in the current scene.
    /// </summary>
    private bool IsBossAlive() {
        if (Time.unscaledTime < _nextBossScan) {
            return _bossAliveCached;
        }

        _nextBossScan = Time.unscaledTime + BossScanInterval;
        _bossAliveCached = FindAliveBoss(out _) != null;

        return _bossAliveCached;
    }

    /// <summary>
    /// The active instance, used by the IL-patched death call.
    /// </summary>
    private static CoopSpectatorManager _instance;

    /// <summary>
    /// Health managers on which Die was called. Bosses with a special death (e.g. Hornet, who flees) never get
    /// isDead set, so the call itself marks the end of the fight.
    /// </summary>
    private readonly HashSet<HealthManager> _diedHealthManagers = new();

    private void HealthManagerOnDie(
        On.HealthManager.orig_Die orig,
        HealthManager self,
        float? attackDirection,
        AttackTypes attackType,
        bool ignoreEvasion
    ) {
        _diedHealthManagers.Add(self);
        orig(self, attackDirection, attackType, ignoreEvasion);
    }

    /// <summary>
    /// Replace the calls to HeroController.Die() inside TakeDamage with <see cref="DieOrSpectate"/>. Hooking Die
    /// itself does not work reliably, because the tiny iterator stub gets inlined into TakeDamage by the JIT.
    /// </summary>
    private static void HeroControllerTakeDamageIL(ILContext il) {
        try {
            var c = new ILCursor(il);
            var count = 0;
            while (c.TryGotoNext(
                       MoveType.Before,
                       i => i.MatchCall<HeroController>("Die") || i.MatchCallvirt<HeroController>("Die")
                   )) {
                c.Remove();
                c.EmitDelegate<Func<HeroController, IEnumerator>>(DieOrSpectate);
                count++;
            }

            Logger.Info($"Patched {count} death calls in HeroController.TakeDamage for spectating");
        } catch (Exception e) {
            Logger.Error($"Could not patch HeroController.TakeDamage for spectating: {e}");
        }
    }

    /// <summary>
    /// Called instead of HeroController.Die() when the local player takes lethal damage.
    /// </summary>
    private static IEnumerator DieOrSpectate(HeroController hero) {
        var instance = _instance;
        if (instance != null) {
            if (instance.IsLocalSpectating) {
                // Already down, a stray hit must not kill the spectator
                return EmptyEnumerator();
            }

            if (instance.ShouldSpectate()) {
                instance.StartSpectating(hero);
                return EmptyEnumerator();
            }
        }

        return (IEnumerator) DieMethod.Invoke(hero, null);
    }

    private static IEnumerator EmptyEnumerator() {
        yield break;
    }

    private bool ShouldSpectate() {
        Logger.Info(
            $"Local player died, checking spectate: connected={_netClient.IsConnected}, " +
            $"setting={_serverSettings.SpectateOnBossDeath}"
        );
        if (!_netClient.IsConnected || !_serverSettings.SpectateOnBossDeath) {
            return false;
        }

        // Dream boss fights (Failed Champion, Soul Tyrant, ...) and Godhome fights also spectate while a teammate is
        // still fighting: a normal death there wakes the player up and throws them out of the fight. If nobody is
        // left standing, the normal (dream) death happens
        var mapZone = global::GameManager.instance.GetCurrentMapZone();
        Logger.Info($"  Map zone: {mapZone}");

        var standing = GetStandingRemotePlayer(null, out var standingId);

        // Colosseum of Fools trials: there is no boss between waves, so the condition is "trial still running"
        if (IsInColosseumTrial()) {
            UpdateColosseumState();
            Logger.Info(
                $"  Colosseum trial {_colosseumScene}: standing teammate: " +
                $"{(standing != null ? standingId.ToString() : "none")}, trial finished: {_colosseumFinished}, " +
                $"FSM states: {DescribeColosseumStates()}"
            );

            return standing != null && !_colosseumFinished;
        }

        var boss = FindAliveBoss(out var reason);
        Logger.Info(
            $"  Standing teammate: {(standing != null ? standingId.ToString() : "none")}, " +
            $"alive boss: {(boss != null ? $"{boss.name} ({reason})" : "none")}"
        );

        return standing != null && boss != null;
    }

    private void StartSpectating(HeroController hero) {
        IsLocalSpectating = true;
        _downPosition = hero.transform.position;
        _originalLayer = hero.gameObject.layer;

        var target = GetStandingRemotePlayer(null, out var id);
        _spectatedId = id;

        hero.RelinquishControl();
        hero.StopAnimationControl();
        hero.AffectedByGravity(false);
        hero.ResetHardLandingTimer();

        var rigidbody = hero.GetComponent<Rigidbody2D>();
        rigidbody.velocity = Vector2.zero;
        rigidbody.isKinematic = true;

        HeroBox.inactive = true;
        PlayerData.instance.SetBool("isInvincible", true);
        hero.GetComponent<MeshRenderer>().enabled = false;
        // Ignore Raycast, so enemies, hazards and transitions do not interact with the knight
        hero.gameObject.layer = 2;

        // Let the other players know we went down, this plays the death animation and hides our avatar
        _netClient.UpdateManager.SetDeath();

        _spectatingInColosseum = IsInColosseumTrial();
        _colosseumQuietSince = Time.unscaledTime;
        _colosseumNoFsmLogged = false;

        if (_spectatingInColosseum) {
            Logger.Info($"Local player went down in Colosseum trial {_colosseumScene}, spectating player {id}");
            UiManager.InternalChatBox.AddMessage(
                $"Ты пал. Наблюдаешь за {GetUsername(id)}, пока испытание не закончится"
            );
            OnLocalDownInColosseum();
        } else {
            Logger.Info($"Local player went down in a boss fight, spectating player {id}");
            UiManager.InternalChatBox.AddMessage(
                $"Ты пал. Наблюдаешь за {GetUsername(id)}, пока бой не закончится"
            );
        }

        if (target != null) {
            hero.transform.position = target.transform.position;
        }
    }

    private void OnUpdate() {
        if (_netClient.IsConnected) {
            RecordFirstSeenHp();
        }

        var inColosseumTrial = IsInColosseumTrial();
        if (inColosseumTrial && _netClient.IsConnected) {
            UpdateColosseumState();
            UpdateRemoteWaveRevives();
        }

        if (IsLocalSpectating) {
            UpdateSpectating();
        } else if (_downedPlayers.Count > 0 && (inColosseumTrial ? _colosseumFinished : !IsBossAlive())) {
            ReviveDownedRemotePlayers();
        }
    }

    private void UpdateSpectating() {
        var hero = HeroController.instance;
        if (hero == null) {
            return;
        }

        if (_spectatingInColosseum) {
            if (IsColosseumSpectateOver()) {
                Revive(hero);
                return;
            }
        } else if (!IsBossAlive()) {
            Revive(hero);
            return;
        }

        var target = GetStandingRemotePlayer(_spectatedId, out var id);
        if (target == null && _spectatingInColosseum && !AnyRemotePlayerDownedInScene()) {
            // Nobody fell, the teammate is just gone: the arena is locked during a trial, so they either walked out
            // after winning it or disconnected. Either way, give the local player their knight back
            Logger.Info(
                "Colosseum: no teammate standing, but none of them fell (left the arena or disconnected), " +
                "reviving local player"
            );
            Revive(hero);
            return;
        }

        if (target == null) {
            Logger.Info("No player left standing, local player dies");
            UiManager.InternalChatBox.AddMessage("Все пали");
            RealDeath();
            return;
        }

        if (_spectatingInColosseum && IsLocalWaveReviveDue()) {
            // Enough waves were started since the local player went down and a teammate is still standing
            WaveRevive(hero, target);
            return;
        }

        if (_spectatedId != id) {
            _spectatedId = id;
            UiManager.InternalChatBox.AddMessage($"Наблюдаешь за {GetUsername(id)}");
        }

        // The camera follows the knight, so keep the invisible knight on the spectated player
        hero.transform.position = target.transform.position;
    }

    /// <summary>
    /// Remote players that went down in a boss fight that has now been won are revived on their side, so show
    /// their avatar again.
    /// </summary>
    private void ReviveDownedRemotePlayers() {
        foreach (var id in _downedPlayers) {
            var playerObject = _playerManager.GetPlayerObject(id);
            if (playerObject != null) {
                playerObject.SetActive(true);
            }
        }

        _downedPlayers.Clear();
        _remoteDownWaveCounts.Clear();
    }

    private void RestoreHero(HeroController hero) {
        IsLocalSpectating = false;
        _spectatingInColosseum = false;
        _spectatedId = null;
        _localDownWaveCount = -1;
        _localReviveAnnounced = -1;

        hero.gameObject.layer = _originalLayer;
        hero.GetComponent<MeshRenderer>().enabled = true;
        HeroBox.inactive = false;
        PlayerData.instance.SetBool("isInvincible", false);

        var rigidbody = hero.GetComponent<Rigidbody2D>();
        rigidbody.isKinematic = false;
        rigidbody.velocity = Vector2.zero;

        hero.StartAnimationControl();
    }

    private void Revive(HeroController hero) {
        var colosseum = _spectatingInColosseum;
        _spectatingInColosseum = false;
        RestoreHero(hero);
        ReviveDownedRemotePlayers();

        hero.AffectedByGravity(true);
        hero.RegainControl();

        var playerData = PlayerData.instance;
        var health = Mathf.Max(1, (playerData.GetInt("maxHealth") + 1) / 2);
        hero.AddHealth(health - playerData.GetInt("health"));

        if (colosseum) {
            Logger.Info($"Colosseum trial {_colosseumScene} over, local player revived with {health} health");
            UiManager.InternalChatBox.AddMessage("Испытание пройдено! Ты возрождён");
        } else {
            Logger.Info("Boss defeated, local player revived");
            UiManager.InternalChatBox.AddMessage("Босс повержен! Ты возрождён");
        }
    }

    private void RealDeath() {
        _spectatingInColosseum = false;
        var hero = HeroController.instance;
        if (hero == null) {
            IsLocalSpectating = false;
            return;
        }

        RestoreHero(hero);
        // The shade appears where the player went down
        hero.transform.position = _downPosition;

        // Give control back first, so the normal death and respawn flow starts from a regular state
        hero.RegainControl();
        hero.StartCoroutine((IEnumerator) DieMethod.Invoke(hero, null));
    }

    #region Colosseum of Fools

    /// <summary>
    /// The Colosseum trial scenes, mapped to the PlayerData bool that the game sets when the trial is completed.
    /// </summary>
    private static readonly Dictionary<string, string> ColosseumTrialScenes = new() {
        { "Room_Colosseum_Bronze", "colosseumBronzeCompleted" },
        { "Room_Colosseum_Silver", "colosseumSilverCompleted" },
        { "Room_Colosseum_Gold", "colosseumGoldCompleted" }
    };

    /// <summary>
    /// Names of the FSMs of the Colosseum manager that are watched. "Battle Control" runs the waves and sends
    /// WAVES COMPLETED from its "Final Reset" state, "Manager" then plays the reward sequence and "Geo Pool" throws
    /// the geo, sets the completion bool and opens the gates. (State names read from the scene data.)
    /// </summary>
    private static readonly HashSet<string> ColosseumFsmNames = new() { "Battle Control", "Manager", "Geo Pool" };

    /// <summary>
    /// States of the watched FSMs that are only reached after the last wave was beaten.
    /// </summary>
    private static readonly HashSet<string> ColosseumFinishStates = new() {
        // Battle Control
        "Final Reset",
        // Manager
        "Reward Antic", "Reward Cheer", "Give Geo",
        // Geo Pool
        "Give", "Achieve Check", "Bronze", "Silver", "Gold", "Give Shiny?", "Geo Given Pause", "Open Gates"
    };

    /// <summary>
    /// Fallback if no Colosseum FSM can be found: seconds without any living enemy after which the trial is
    /// considered finished. Pauses between waves are much shorter than this.
    /// </summary>
    private const float ColosseumQuietTimeout = 30f;

    private static readonly FieldInfo EntitiesField =
        typeof(EntityManager).GetField("_entities", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo EntityFsmsField =
        typeof(Entity.Entity).GetField("_fsms", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo EntitySnapshotsField =
        typeof(Entity.Entity).GetField("_fsmSnapshots", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// A watched Colosseum FSM and how to read its current state.
    /// </summary>
    private class ColosseumFsmSource {
        public string Key;
        public string FsmName;
        public Func<string> GetState;
    }

    /// <summary>
    /// The trial scene the Colosseum state belongs to, or null.
    /// </summary>
    private string _colosseumScene;

    /// <summary>
    /// Whether the current trial was detected as finished (latched until the scene changes).
    /// </summary>
    private bool _colosseumFinished;

    /// <summary>
    /// Whether the local player is spectating in a Colosseum trial (instead of a boss fight).
    /// </summary>
    private bool _spectatingInColosseum;

    /// <summary>
    /// The value of the completion bool of the trial when the scene was entered.
    /// </summary>
    private bool? _colosseumCompletedAtStart;

    /// <summary>
    /// Whether Battle Control was seen running a wave.
    /// </summary>
    private bool _colosseumSawWave;

    private float _colosseumQuietSince;
    private float _nextColosseumFsmRefresh;
    private float _nextColosseumEnemyScan;
    private bool _colosseumEnemyAliveCached;
    private bool _colosseumNoFsmLogged;
    private bool _colosseumReflectionErrorLogged;

    private readonly List<ColosseumFsmSource> _colosseumFsms = new();
    private readonly Dictionary<string, string> _colosseumLastStates = new();

    private void ResetColosseumState() {
        _colosseumScene = null;
        _colosseumFinished = false;
        _colosseumCompletedAtStart = null;
        _colosseumSawWave = false;
        _colosseumWavesStarted = 0;
        _colosseumLastWaveNumber = 0;
        _localDownWaveCount = -1;
        _localReviveAnnounced = -1;
        _remoteDownWaveCounts.Clear();
        _nextColosseumFsmRefresh = 0f;
        _nextColosseumEnemyScan = 0f;
        _colosseumFsms.Clear();
        _colosseumLastStates.Clear();
    }

    /// <summary>
    /// Whether the local player is in one of the Colosseum trial arenas.
    /// </summary>
    private bool IsInColosseumTrial() {
        var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (sceneName == null || !ColosseumTrialScenes.ContainsKey(sceneName)) {
            return false;
        }

        if (_colosseumScene != sceneName) {
            ResetColosseumState();
            _colosseumScene = sceneName;
        }

        return true;
    }

    private void MarkColosseumFinished(string reason) {
        if (_colosseumFinished) {
            return;
        }

        _colosseumFinished = true;
        Logger.Info($"Colosseum trial {_colosseumScene} detected as finished: {reason}");
    }

    /// <summary>
    /// Track the states of the Colosseum FSMs and the completion bool to detect the end of the trial. Every state
    /// change is logged, so the detection can be tuned from the mod log.
    /// </summary>
    private void UpdateColosseumState() {
        if (_colosseumScene == null || !ColosseumTrialScenes.TryGetValue(_colosseumScene, out var completedBool)) {
            return;
        }

        var playerData = PlayerData.instance;
        if (playerData != null) {
            var completed = playerData.GetBool(completedBool);
            if (_colosseumCompletedAtStart == null) {
                _colosseumCompletedAtStart = completed;
                Logger.Info($"Colosseum trial {_colosseumScene} entered, {completedBool}={completed}");
            } else if (_colosseumCompletedAtStart == false && completed) {
                MarkColosseumFinished($"{completedBool} became true");
            }
        }

        RefreshColosseumFsms();

        foreach (var source in _colosseumFsms) {
            string state;
            try {
                state = source.GetState();
            } catch (Exception) {
                // Destroyed FSM, the list is refreshed soon
                continue;
            }

            if (string.IsNullOrEmpty(state)) {
                continue;
            }

            _colosseumLastStates.TryGetValue(source.Key, out var lastState);
            if (lastState == state) {
                continue;
            }

            _colosseumLastStates[source.Key] = state;
            Logger.Info($"Colosseum FSM '{source.Key}' state: {lastState ?? "<none>"} -> {state}");

            if (ColosseumFinishStates.Contains(state)) {
                MarkColosseumFinished($"FSM '{source.Key}' entered state '{state}'");
            } else if (source.FsmName == "Battle Control") {
                if (state.StartsWith("Wave")) {
                    _colosseumSawWave = true;
                    OnColosseumWaveState(state);
                } else if (state == "Idle" && _colosseumSawWave) {
                    MarkColosseumFinished("Battle Control returned to Idle after the waves");
                }
            }
        }
    }

    /// <summary>
    /// Collect the Colosseum FSMs in the scene. FSMs of registered entities are read from the entity's FSM snapshot,
    /// which holds the state of the scene host's FSM on every client (the local client copies are disabled). Other
    /// FSMs with a matching name run locally and are read directly.
    /// </summary>
    private void RefreshColosseumFsms() {
        if (Time.unscaledTime < _nextColosseumFsmRefresh) {
            return;
        }

        _nextColosseumFsmRefresh = Time.unscaledTime + 1f;
        _colosseumFsms.Clear();

        var entityFsms = new HashSet<PlayMakerFSM>();
        try {
            if (EntitiesField?.GetValue(_entityManager) is Dictionary<ushort, Entity.Entity> entities &&
                EntityFsmsField != null && EntitySnapshotsField != null) {
                foreach (var entity in entities.Values) {
                    var fsms = EntityFsmsField.GetValue(entity) as HostClientPair<List<PlayMakerFSM>>;
                    var snapshots = EntitySnapshotsField.GetValue(entity) as List<FsmSnapshot>;
                    if (fsms?.Host == null || snapshots == null) {
                        continue;
                    }

                    foreach (var fsm in fsms.Host) {
                        entityFsms.Add(fsm);
                    }

                    if (fsms.Client != null) {
                        foreach (var fsm in fsms.Client) {
                            entityFsms.Add(fsm);
                        }
                    }

                    for (var i = 0; i < fsms.Host.Count && i < snapshots.Count; i++) {
                        var fsm = fsms.Host[i];
                        if (fsm == null || !ColosseumFsmNames.Contains(fsm.FsmName)) {
                            continue;
                        }

                        var snapshot = snapshots[i];
                        _colosseumFsms.Add(new ColosseumFsmSource {
                            Key = $"{fsm.FsmName}@{entity.Type}#{entity.Id}",
                            FsmName = fsm.FsmName,
                            GetState = () => snapshot.CurrentState
                        });
                    }
                }
            } else if (!_colosseumReflectionErrorLogged) {
                _colosseumReflectionErrorLogged = true;
                Logger.Warn("Colosseum: could not access entity FSM snapshots, only local FSMs are watched");
            }
        } catch (Exception e) {
            if (!_colosseumReflectionErrorLogged) {
                _colosseumReflectionErrorLogged = true;
                Logger.Warn($"Colosseum: reading entity FSM snapshots failed: {e.GetType().Name}: {e.Message}");
            }
        }

        foreach (var fsm in Object.FindObjectsOfType<PlayMakerFSM>()) {
            if (fsm == null || !fsm.enabled || !ColosseumFsmNames.Contains(fsm.FsmName) ||
                entityFsms.Contains(fsm)) {
                continue;
            }

            var localFsm = fsm;
            _colosseumFsms.Add(new ColosseumFsmSource {
                Key = $"{fsm.FsmName}@{fsm.gameObject.name}",
                FsmName = fsm.FsmName,
                GetState = () => localFsm != null ? localFsm.ActiveStateName : null
            });
        }
    }

    /// <summary>
    /// Whether the local spectating in a Colosseum trial should end with a revive.
    /// </summary>
    private bool IsColosseumSpectateOver() {
        if (!IsInColosseumTrial()) {
            Logger.Info("Colosseum: local spectator is no longer in a trial scene, reviving");
            return true;
        }

        if (_colosseumFinished) {
            return true;
        }

        if (_colosseumFsms.Count > 0) {
            return false;
        }

        // Fallback without any FSM: the trial is over once no enemy was alive for a long time
        if (!_colosseumNoFsmLogged) {
            _colosseumNoFsmLogged = true;
            Logger.Warn(
                $"Colosseum: no colosseum FSM found, the trial counts as finished after {ColosseumQuietTimeout} s " +
                "without enemies"
            );
        }

        if (IsAnyEnemyAlive()) {
            _colosseumQuietSince = Time.unscaledTime;
        } else if (Time.unscaledTime - _colosseumQuietSince > ColosseumQuietTimeout) {
            MarkColosseumFinished($"no enemy alive for {ColosseumQuietTimeout} s");
            return true;
        }

        return false;
    }

    private bool IsAnyEnemyAlive() {
        if (Time.unscaledTime < _nextColosseumEnemyScan) {
            return _colosseumEnemyAliveCached;
        }

        _nextColosseumEnemyScan = Time.unscaledTime + 0.5f;
        _colosseumEnemyAliveCached = false;
        foreach (var healthManager in Object.FindObjectsOfType<HealthManager>()) {
            if (!healthManager.isDead && !_diedHealthManagers.Contains(healthManager) &&
                healthManager.gameObject.activeInHierarchy) {
                _colosseumEnemyAliveCached = true;
                break;
            }
        }

        return _colosseumEnemyAliveCached;
    }

    private string DescribeColosseumStates() {
        RefreshColosseumFsms();
        if (_colosseumFsms.Count == 0) {
            return "none found";
        }

        var parts = new List<string>();
        foreach (var source in _colosseumFsms) {
            string state;
            try {
                state = source.GetState();
            } catch (Exception) {
                state = "<destroyed>";
            }

            parts.Add($"{source.Key}={state}");
        }

        return string.Join(", ", parts.ToArray());
    }

    /// <summary>
    /// Whether any remote player in the local scene is down.
    /// </summary>
    private bool AnyRemotePlayerDownedInScene() {
        foreach (var playerData in _playerManager.GetPlayersInLocalScene()) {
            if (_downedPlayers.Contains(playerData.Id)) {
                return true;
            }
        }

        return false;
    }

    #endregion

    #region Colosseum wave revive

    /// <summary>
    /// Number of waves, counted from the wave in which a player went down, after which that player comes back into
    /// the trial: Trial of the Warrior 2, Trial of the Conqueror 5, Trial of the Fool 7.
    /// </summary>
    private static readonly Dictionary<string, int> ColosseumReviveWaves = new() {
        { "Room_Colosseum_Bronze", 2 },
        { "Room_Colosseum_Silver", 5 },
        { "Room_Colosseum_Gold", 7 }
    };

    /// <summary>
    /// Seconds of invulnerability after a revive in the middle of a trial.
    /// </summary>
    private const float WaveReviveInvulnerability = 2f;

    private static readonly MethodInfo InvulnerableMethod =
        typeof(HeroController).GetMethod("Invulnerable", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// How many new waves ("Wave N" states of Battle Control with a higher N than before) were started in the
    /// current trial. The FSM state comes from the scene host (entity FSM snapshot), so every client in the scene
    /// counts the same waves.
    /// </summary>
    private int _colosseumWavesStarted;

    /// <summary>
    /// The number N of the last "Wave N" state seen.
    /// </summary>
    private int _colosseumLastWaveNumber;

    /// <summary>
    /// The value of <see cref="_colosseumWavesStarted"/> when the local player went down in a trial, or -1.
    /// </summary>
    private int _localDownWaveCount = -1;

    /// <summary>
    /// The number of remaining waves last announced in chat to the local spectator, or -1.
    /// </summary>
    private int _localReviveAnnounced = -1;

    /// <summary>
    /// The value of <see cref="_colosseumWavesStarted"/> when each remote player went down in the current trial.
    /// </summary>
    private readonly Dictionary<ushort, int> _remoteDownWaveCounts = new();

    /// <summary>
    /// Called when Battle Control enters a state starting with "Wave". Only "Wave N" with a number higher than the
    /// last one counts as a new wave, so "Wave 24 Loop" and repeated snapshots are ignored, and a state that was
    /// skipped by the network sync does not stop the counting.
    /// </summary>
    private void OnColosseumWaveState(string state) {
        if (state.Length <= 5 || state[4] != ' ' ||
            !int.TryParse(state.Substring(5), out var number) || number <= _colosseumLastWaveNumber) {
            return;
        }

        _colosseumLastWaveNumber = number;
        _colosseumWavesStarted++;
        Logger.Info($"Colosseum trial {_colosseumScene}: wave {number} started ({_colosseumWavesStarted} so far)");
    }

    /// <summary>
    /// Number of waves after which a player who went down in the current trial is revived, or 0 if unknown.
    /// </summary>
    private int GetColosseumReviveWaves() {
        return _colosseumScene != null && ColosseumReviveWaves.TryGetValue(_colosseumScene, out var waves)
            ? waves
            : 0;
    }

    /// <summary>
    /// Waves still to go until a player who went down at the given wave count is revived, or -1 if not applicable.
    /// </summary>
    private int GetRemainingReviveWaves(int downWaveCount) {
        var reviveWaves = GetColosseumReviveWaves();
        if (reviveWaves <= 0 || downWaveCount < 0 || _colosseumFinished) {
            return -1;
        }

        return Mathf.Max(0, reviveWaves - (_colosseumWavesStarted - downWaveCount));
    }

    /// <summary>
    /// Remember the wave at which the local player went down in a trial and tell them when they come back.
    /// </summary>
    private void OnLocalDownInColosseum() {
        _localDownWaveCount = _colosseumWavesStarted;
        _localReviveAnnounced = -1;
        AnnounceLocalReviveWaves();
    }

    /// <summary>
    /// Write "Возрождение через N волн" to chat when the number of remaining waves changed.
    /// </summary>
    private void AnnounceLocalReviveWaves() {
        var remaining = GetRemainingReviveWaves(_localDownWaveCount);
        if (remaining <= 0 || remaining == _localReviveAnnounced) {
            return;
        }

        _localReviveAnnounced = remaining;
        UiManager.InternalChatBox.AddMessage($"Возрождение через {remaining} {WavesWord(remaining)}");
    }

    /// <summary>
    /// Whether the local spectator in a trial has waited enough waves to be revived.
    /// </summary>
    private bool IsLocalWaveReviveDue() {
        AnnounceLocalReviveWaves();
        return GetRemainingReviveWaves(_localDownWaveCount) == 0;
    }

    /// <summary>
    /// Bring the local spectator back into the running trial at the position of the spectated teammate.
    /// </summary>
    private void WaveRevive(HeroController hero, GameObject target) {
        var waves = _colosseumWavesStarted - _localDownWaveCount;
        _spectatingInColosseum = false;
        _localDownWaveCount = -1;
        _localReviveAnnounced = -1;
        RestoreHero(hero);

        if (target != null) {
            hero.transform.position = target.transform.position;
        }

        hero.AffectedByGravity(true);
        hero.RegainControl();

        var playerData = PlayerData.instance;
        var health = Mathf.Max(1, (playerData.GetInt("maxHealth") + 1) / 2);
        hero.AddHealth(health - playerData.GetInt("health"));

        // A short invulnerability with the usual blinking, the arena is full of enemies
        if (InvulnerableMethod != null) {
            try {
                hero.StartCoroutine((IEnumerator) InvulnerableMethod.Invoke(hero, new object[] { WaveReviveInvulnerability }));
            } catch (Exception e) {
                Logger.Warn($"Colosseum: could not make the revived player invulnerable: {e.GetType().Name}: {e.Message}");
            }
        }

        Logger.Info(
            $"Colosseum trial {_colosseumScene}: local player revived after {waves} waves " +
            $"(wave {_colosseumLastWaveNumber}) with {health} health"
        );
        UiManager.InternalChatBox.AddMessage("Вы возрождены!");
    }

    /// <summary>
    /// Show the avatars of remote players that went down in the trial again once they waited enough waves; their
    /// own client counts the same waves and revives them at the same moment.
    /// </summary>
    private void UpdateRemoteWaveRevives() {
        if (_remoteDownWaveCounts.Count == 0 || _colosseumFinished) {
            return;
        }

        List<ushort> revived = null;
        foreach (var pair in _remoteDownWaveCounts) {
            if (GetRemainingReviveWaves(pair.Value) == 0) {
                revived ??= new List<ushort>();
                revived.Add(pair.Key);
            }
        }

        if (revived == null) {
            return;
        }

        foreach (var id in revived) {
            _remoteDownWaveCounts.Remove(id);
            if (!_downedPlayers.Remove(id)) {
                continue;
            }

            var playerObject = _playerManager.GetPlayerObject(id);
            if (playerObject != null) {
                playerObject.SetActive(true);
            }

            Logger.Info($"Colosseum trial {_colosseumScene}: player {id} revived (wave {_colosseumLastWaveNumber})");
            UiManager.InternalChatBox.AddMessage($"{GetUsername(id)} возвращается в бой");
        }
    }

    /// <summary>
    /// Russian word for "waves" after a number (1 волну, 2 волны, 5 волн).
    /// </summary>
    private static string WavesWord(int n) {
        var mod100 = n % 100;
        var mod10 = n % 10;
        if (mod10 == 1 && mod100 != 11) {
            return "волну";
        }

        if (mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14)) {
            return "волны";
        }

        return "волн";
    }

    #endregion

    private string GetUsername(ushort id) {
        foreach (var playerData in _playerManager.GetPlayersInLocalScene()) {
            if (playerData.Id == id) {
                return playerData.Username;
            }
        }

        return $"игроком {id}";
    }
}
