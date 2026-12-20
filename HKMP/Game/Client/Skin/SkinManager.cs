// Modified 2026-12 in the HKMP Steam P2P fork (Steam P2P transport and co-op features). See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Skin;

/// <summary>
/// Class that manages skins for player objects.
/// </summary>
internal class SkinManager {
    /// <summary>
    /// Dictionary mapping skin IDs to PlayerSkin objects that store all relevant textures.
    /// </summary>
    private Dictionary<byte, PlayerSkin> _playerSkins;

    /// <summary>
    /// The fallback skin to use.
    /// </summary>
    private PlayerSkin _defaultPlayerSkin;

    public SkinManager() {
        _playerSkins = new Dictionary<byte, PlayerSkin>();

        EffectSkinner.ResolveSkin = networkId => {
            var index = GetCustomKnightIndex();
            return index != null && index.TryGetValue(networkId, out var info) ? info.Id : null;
        };
    }

    /// <summary>
    /// Initialize the skin manager by loading all the skins.
    /// </summary>
    public void Initialize() {
        new SkinLoader().LoadAllSkins(ref _playerSkins, _skinDirectories);
    }

    // Fork: skin file transfer (see SkinTransferClient) - begin

    /// <summary>
    /// Directories of the HKMP skins (Mods/HKMP/Skins) by skin ID.
    /// </summary>
    private readonly Dictionary<byte, string> _skinDirectories = new();

    /// <summary>
    /// Resolves the skin a remote player announced over the network (player ID, network skin ID), or null if it is
    /// not available (yet) and the local skins should be used.
    /// </summary>
    public Func<ushort, byte, NetworkPlayerSkin> NetworkSkinResolver;

    /// <summary>
    /// The HKMP skin ID of the local player, as last confirmed by the server.
    /// </summary>
    public byte LocalSkinId { get; private set; }

    /// <summary>
    /// Get the directory of the HKMP skin with the given ID.
    /// </summary>
    public bool TryGetSkinDirectory(byte skinId, out string directory) {
        return _skinDirectories.TryGetValue(skinId, out directory);
    }

    // Fork: skin file transfer - end

    /// <summary>
    /// Custom Knight skins by their network ID (derived from the skin name), or null if not indexed yet.
    /// </summary>
    private Dictionary<byte, CustomKnightBridge.SkinInfo> _customKnightIndex;

    /// <summary>
    /// Loaded textures of Custom Knight skins by network ID.
    /// </summary>
    private readonly Dictionary<byte, PlayerSkin> _customKnightSkins = new();

    /// <summary>
    /// Whether Custom Knight manages the skins: it skins the local knight and its skins are synced by name.
    /// </summary>
    public static bool UsesCustomKnight => CustomKnightBridge.IsAvailable;

    /// <summary>
    /// Get the network skin ID of a Custom Knight skin: a hash of its name in 1..255, so the same skin gets the
    /// same ID on every client regardless of which other skins are installed. The default skin is 0.
    /// </summary>
    public static byte GetNetworkSkinId(string customKnightSkinId) {
        if (string.IsNullOrEmpty(customKnightSkinId) || customKnightSkinId == CustomKnightBridge.DefaultSkinId) {
            return 0;
        }

        // FNV-1a over the lower-case name
        var hash = 2166136261u;
        foreach (var c in customKnightSkinId.ToLowerInvariant()) {
            hash ^= c;
            hash *= 16777619u;
        }

        return (byte) (hash % 255 + 1);
    }

    /// <summary>
    /// Get the Custom Knight skins with their network IDs, default skin first. Empty if Custom Knight is absent.
    /// </summary>
    public List<KeyValuePair<byte, CustomKnightBridge.SkinInfo>> GetCustomKnightSkins() {
        var result = new List<KeyValuePair<byte, CustomKnightBridge.SkinInfo>>();
        var index = GetCustomKnightIndex();
        if (index == null) {
            return result;
        }

        result.Add(new KeyValuePair<byte, CustomKnightBridge.SkinInfo>(
            0, new CustomKnightBridge.SkinInfo(CustomKnightBridge.DefaultSkinId, CustomKnightBridge.DefaultSkinId)
        ));
        foreach (var pair in index) {
            result.Add(pair);
        }

        return result;
    }

    private Dictionary<byte, CustomKnightBridge.SkinInfo> GetCustomKnightIndex() {
        if (_customKnightIndex != null || !UsesCustomKnight) {
            return _customKnightIndex;
        }

        var skins = CustomKnightBridge.GetSkins();
        if (skins.Count == 0) {
            // Custom Knight has not loaded its skins yet, try again later
            return null;
        }

        var index = new Dictionary<byte, CustomKnightBridge.SkinInfo>();
        foreach (var skin in skins) {
            var networkId = GetNetworkSkinId(skin.Id);
            if (networkId == 0) {
                continue;
            }

            if (index.TryGetValue(networkId, out var other)) {
                Logger.Warn($"Custom Knight skins '{other.Id}' and '{skin.Id}' share network ID {networkId}, " +
                            $"'{skin.Id}' cannot be shown to other players");
                continue;
            }

            index[networkId] = skin;
        }

        Logger.Info($"Indexed {index.Count} Custom Knight skins for multiplayer");
        _customKnightIndex = index;
        return index;
    }

    /// <summary>
    /// Try to get the textures of the Custom Knight skin with the given network ID, loading them on first use.
    /// </summary>
    private bool TryGetCustomKnightSkin(byte networkId, out PlayerSkin playerSkin) {
        if (_customKnightSkins.TryGetValue(networkId, out playerSkin)) {
            return true;
        }

        var index = GetCustomKnightIndex();
        if (index == null || !index.TryGetValue(networkId, out var info)) {
            return false;
        }

        playerSkin = LoadCustomKnightSkin(info.Id);
        if (playerSkin == null) {
            return false;
        }

        _customKnightSkins[networkId] = playerSkin;
        return true;
    }

    /// <summary>
    /// Load the knight and sprint textures of a Custom Knight skin, or null if it has neither.
    /// </summary>
    private static PlayerSkin LoadCustomKnightSkin(string customKnightSkinId) {
        var playerSkin = new PlayerSkin();
        var knight = LoadTextureFromBytes(CustomKnightBridge.GetSkinFile(customKnightSkinId, "Knight.png"));
        if (knight != null) {
            playerSkin.SetKnightTexture(knight);
        }

        var sprint = LoadTextureFromBytes(CustomKnightBridge.GetSkinFile(customKnightSkinId, "Sprint.png"));
        if (sprint != null) {
            playerSkin.SetSprintTexture(sprint);
        }

        if (!playerSkin.HasKnightTexture && !playerSkin.HasSprintTexture) {
            Logger.Warn($"Custom Knight skin '{customKnightSkinId}' has no Knight.png or Sprint.png");
            return null;
        }

        Logger.Info($"Loaded Custom Knight skin '{customKnightSkinId}' for other players");
        return playerSkin;
    }

    private static Texture2D LoadTextureFromBytes(byte[] bytes) {
        if (bytes == null || bytes.Length == 0) {
            return null;
        }

        var texture = new Texture2D(1, 1);
        return texture.LoadImage(bytes, true) ? texture : null;
    }

    /// <summary>
    /// Register hooks for skin-related operations.
    /// </summary>
    public void RegisterHooks() {
        // Only when the local player object is created can we retrieve the default materials from it,
        // so we register this on HeroController Start
        CustomHooks.HeroControllerStartAction += HeroControllerOnStart;
    }

    /// <summary>
    /// Deregister hooks for skin-related operations.
    /// </summary>
    public void DeregisterHooks() {
        CustomHooks.HeroControllerStartAction -= HeroControllerOnStart;
    }

    /// <summary>
    /// Callback method for when the HeroController is started so we can store the default skin and initialize sprites.
    /// </summary>
    private void HeroControllerOnStart() {
        // If we haven't saved the default skin already
        if (_defaultPlayerSkin == null) {
            Logger.Debug("Storing default player skin");
            if (UsesCustomKnight) {
                // Custom Knight may already have skinned the local knight, so take the vanilla textures from its
                // default skin instead of from the hero
                _defaultPlayerSkin = LoadCustomKnightSkin(CustomKnightBridge.DefaultSkinId);
            }

            if (_defaultPlayerSkin == null) {
                StoreDefaultPlayerSkin(HeroController.instance);
            }
        }

        InitializeSpritesOnLocalPlayer(HeroController.instance.gameObject);
    }

    /// <summary>
    /// This method loads the Sprint animation on the local player to ensure that whenever the animation
    /// library is copied for skin purposes, it doesn't lack the instantiations of that animation.
    ///
    /// Note: when expanding the skin system to more sprites, update this method as well.
    /// </summary>
    /// <param name="gameObject">The GameObject of the local player.</param>
    private void InitializeSpritesOnLocalPlayer(GameObject gameObject) {
        var spriteAnimator = gameObject.GetComponent<tk2dSpriteAnimator>();
        if (spriteAnimator == null) {
            Logger.Warn("Tried to initialize sprites on local player, but SpriteAnimator is null");
            return;
        }

        var firstSpriteFrame = spriteAnimator.GetClipByName("Sprint").frames[0];
        spriteAnimator.SetSprite(firstSpriteFrame.spriteCollection, firstSpriteFrame.spriteId);

        firstSpriteFrame = spriteAnimator.GetClipByName("Slug Idle").frames[0];
        spriteAnimator.SetSprite(firstSpriteFrame.spriteCollection, firstSpriteFrame.spriteId);

        Logger.Debug("Initialized sprites on local player");
    }

    /// <summary>
    /// Update the player skin on the given player object with the given skin ID. An ID of 0 or an ID
    /// that doesn't have a valid skin loaded, will result in the default skin being loaded.
    /// </summary>
    /// <param name="playerObject">The GameObject representing the player to update.</param>
    /// <param name="skinId">The ID of the skin to apply.</param>
    public void UpdatePlayerSkin(GameObject playerObject, byte skinId) {
        UpdatePlayerSkin(playerObject, skinId, null);
    }

    /// <summary>
    /// Update the player skin on the given player object. If the skin of the player with the given ID was received
    /// over the network (fork: skin file transfer), that skin is used instead of a local skin with the same ID.
    /// </summary>
    /// <param name="playerObject">The GameObject representing the player to update.</param>
    /// <param name="skinId">The ID of the skin to apply.</param>
    /// <param name="playerId">The ID of the remote player, or null.</param>
    public void UpdatePlayerSkin(GameObject playerObject, byte skinId, ushort? playerId) {
        if (playerObject == null) {
            return;
        }

        NetworkPlayerSkin networkSkin = null;
        if (playerId.HasValue && skinId != 0) {
            networkSkin = NetworkSkinResolver?.Invoke(playerId.Value, skinId);
        }

        EffectSkinner.SetPlayerSkin(playerObject, skinId, networkSkin?.EffectSkinKey);

        var playerSkin = _defaultPlayerSkin;

        if (networkSkin != null) {
            playerSkin = networkSkin.Body;
        } else if (skinId != 0 && !TryGetCustomKnightSkin(skinId, out playerSkin)) {
            if (!_playerSkins.TryGetValue(skinId, out playerSkin)) {
                Logger.Warn($"Tried to update skin with ID: {skinId}, but there was no such skin loaded");

                playerSkin = _defaultPlayerSkin;
            }
        }

        // SetTextureInMaterialBlock(playerObject, playerSkin.KnightTexture);
        var spriteAnimator = playerObject.GetComponent<tk2dSpriteAnimator>();
        if (spriteAnimator == null) {
            Logger.Warn("Tried to update player skin, but SpriteAnimator is null");
            return;
        }

        // Fork: a network skin without one of the textures shows the vanilla one instead of the previous skin's
        var fallback = networkSkin != null ? _defaultPlayerSkin : null;

        if (playerSkin.HasKnightTexture || fallback is { HasKnightTexture: true }) {
            spriteAnimator
                .GetClipByName("Idle")
                .frames[0]
                .spriteCollection
                .spriteDefinitions[0]
                .material
                .mainTexture = playerSkin.HasKnightTexture ? playerSkin.KnightTexture : fallback!.KnightTexture;
        }

        if (playerSkin.HasSprintTexture || fallback is { HasSprintTexture: true }) {
            spriteAnimator
                .GetClipByName("Sprint")
                .frames[0]
                .spriteCollection
                .spriteDefinitions[0]
                .material
                .mainTexture = playerSkin.HasSprintTexture ? playerSkin.SprintTexture : fallback!.SprintTexture;
        }
    }

    /// <summary>
    /// Updates the local player skin to the skin with the given ID.
    /// </summary>
    /// <param name="skinId">The ID of the skin to apply.</param>
    public void UpdateLocalPlayerSkin(byte skinId) {
        LocalSkinId = skinId;

        if (UsesCustomKnight) {
            // Custom Knight skins the local knight itself
            return;
        }

        var heroController = HeroController.instance;
        if (heroController == null) {
            Logger.Warn("Tried to update local player skin, but HeroController instance is null");
            return;
        }

        var localPlayerObject = heroController.gameObject;
        if (localPlayerObject == null) {
            Logger.Warn("Tried to update local player skin, but HeroController object is null");
            return;
        }

        UpdatePlayerSkin(localPlayerObject, skinId);
    }

    /// <summary>
    /// Reset the skin of the given player to the default skin.
    /// </summary>
    /// <param name="playerObject">The GameObject representing the player.</param>
    public void ResetPlayerSkin(GameObject playerObject) {
        UpdatePlayerSkin(playerObject, 0);
    }

    /// <summary>
    /// Reset the local player skin to the default skin.
    /// </summary>
    public void ResetLocalPlayerSkin() {
        if (UsesCustomKnight) {
            return;
        }

        UpdateLocalPlayerSkin(0);
    }

    /// <summary>
    /// Store the default player skin from the given hero controller.
    /// </summary>
    /// <param name="heroController">The HeroController instance.</param>
    private void StoreDefaultPlayerSkin(HeroController heroController) {
        var localPlayerObject = heroController.gameObject;
        var spriteAnimator = localPlayerObject.GetComponent<tk2dSpriteAnimator>();

        if (spriteAnimator == null) {
            return;
        }

        // Get the knight and sprint texture from the sprite definitions of the respective animation clips
        // in the sprite animator of the local HeroController object
        var knightTexture = spriteAnimator
            .GetClipByName("Idle")?
            .frames[0]?
            .spriteCollection
            .spriteDefinitions[0]?
            .material
            .mainTexture as Texture2D;
        var sprintTexture = spriteAnimator
            .GetClipByName("Sprint")?
            .frames[0]?
            .spriteCollection
            .spriteDefinitions[0]?
            .material
            .mainTexture as Texture2D;

        if (knightTexture == null) {
            Logger.Warn("Tried to store default player skin, but knight texture was null");
            return;
        }

        if (sprintTexture == null) {
            Logger.Warn("Tried to store default player skin, but sprint texture was null");
            return;
        }

        _defaultPlayerSkin = new PlayerSkin();
        _defaultPlayerSkin.SetKnightTexture(knightTexture);
        _defaultPlayerSkin.SetSprintTexture(sprintTexture);
    }
}
