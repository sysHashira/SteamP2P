// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client.Skin;

/// <summary>
/// Gives effects of other players (slashes, dashes, spells, ...) the textures of their own Custom Knight skin.
/// Effects are copied from the local knight, whose objects Custom Knight skins with the local skin. For every
/// renderer of a copied effect whose texture Custom Knight skins, the texture of the player's skin is set through
/// a MaterialPropertyBlock, so the shared materials (and thus the local knight) are never changed.
/// </summary>
internal static class EffectSkinner {
    /// <summary>
    /// Name of the main texture shader property.
    /// </summary>
    private static readonly int MainTex = Shader.PropertyToID("_MainTex");

    /// <summary>
    /// Network skin IDs of player objects, by instance ID of the player object.
    /// </summary>
    private static readonly Dictionary<int, byte> PlayerSkinIds = new();

    /// <summary>
    /// Custom Knight file name of every material and texture that Custom Knight skins.
    /// </summary>
    private static readonly Dictionary<Material, string> FileByMaterial = new();
    private static readonly Dictionary<Texture, string> FileByTexture = new();

    /// <summary>
    /// The vanilla texture per Custom Knight file name, used when a skin lacks the file.
    /// </summary>
    private static readonly Dictionary<string, Texture> DefaultByFile = new();

    /// <summary>
    /// Loaded textures by Custom Knight skin ID and file name; null if the skin does not have the file.
    /// </summary>
    private static readonly Dictionary<string, Texture2D> SkinTextures = new();

    private static readonly MaterialPropertyBlock PropertyBlock = new();

    /// <summary>
    /// Resolves a network skin ID to a Custom Knight skin ID (null if unknown), set by the skin manager.
    /// </summary>
    public static Func<byte, string> ResolveSkin;

    // Fork: skin file transfer - begin

    /// <summary>
    /// Prefix of skin keys of skins received over the network (instead of a Custom Knight skin ID).
    /// </summary>
    public const string NetworkSkinPrefix = "net:";

    /// <summary>
    /// Keys of skins received over the network, by instance ID of the player object.
    /// </summary>
    private static readonly Dictionary<int, string> PlayerSkinKeys = new();

    /// <summary>
    /// Reads a file (e.g. "VS.png") of a skin received over the network by its skin key, null if it has no such file.
    /// </summary>
    public static Func<string, string, byte[]> NetworkSkinFile;

    /// <summary>
    /// Forget which files of network skins were missing, called when another file has been downloaded.
    /// </summary>
    public static void ForgetMissingNetworkFiles() {
        var missing = new List<string>();
        foreach (var pair in SkinTextures) {
            if (pair.Value == null && pair.Key.StartsWith(NetworkSkinPrefix, StringComparison.Ordinal)) {
                missing.Add(pair.Key);
            }
        }

        foreach (var key in missing) {
            SkinTextures.Remove(key);
        }

        // Sprites may have been made from the fallback texture
        var sprites = new List<(int, string)>();
        foreach (var key in SkinnedSprites.Keys) {
            if (key.Item2.StartsWith(NetworkSkinPrefix, StringComparison.Ordinal)) {
                sprites.Add(key);
            }
        }

        foreach (var key in sprites) {
            SkinnedSprites.Remove(key);
        }
    }

    // Fork: skin file transfer - end

    private static bool _mapStale = true;
    private static float _lastMapBuild = -1000f;
    private static bool _subscribed;

    /// <summary>
    /// Remember the network skin of a player object, called whenever its skin is updated.
    /// </summary>
    /// <param name="playerObject">The player object.</param>
    /// <param name="skinId">The network skin ID.</param>
    /// <param name="networkSkinKey">The key of the skin if it was received over the network, otherwise null.</param>
    public static void SetPlayerSkin(GameObject playerObject, byte skinId, string networkSkinKey = null) {
        if (playerObject == null) {
            return;
        }

        var instanceId = playerObject.GetInstanceID();
        PlayerSkinIds[instanceId] = skinId;
        if (networkSkinKey != null) {
            PlayerSkinKeys[instanceId] = networkSkinKey;
        } else {
            PlayerSkinKeys.Remove(instanceId);
        }
    }

    /// <summary>
    /// Apply the skin of the given player to an effect created for that player.
    /// </summary>
    /// <param name="playerObject">The object of the (remote) player the effect belongs to.</param>
    /// <param name="effect">The created effect object.</param>
    public static void Apply(GameObject playerObject, GameObject effect) {
        if (playerObject == null || effect == null || !SkinManager.UsesCustomKnight || ResolveSkin == null) {
            return;
        }

        // Effects of the local player keep the local skin
        if (HeroController.instance != null && playerObject.transform.IsChildOf(HeroController.instance.transform)) {
            return;
        }

        try {
            ApplyInternal(playerObject, effect);
        } catch (Exception e) {
            Logger.Warn($"Could not apply skin to effect '{effect.name}': {e.GetType().Name}: {e.Message}");
        }
    }

    /// <inheritdoc cref="Apply(GameObject, GameObject)"/>
    public static void Apply(GameObject playerObject, Component effect) {
        if (effect != null) {
            Apply(playerObject, effect.gameObject);
        }
    }

    private static void ApplyInternal(GameObject playerObject, GameObject effect) {
        EnsureMap();
        if (FileByMaterial.Count == 0 && FileByTexture.Count == 0) {
            return;
        }

        // Effects may pass a child of the player object (e.g. its "Effects" or "Spells" object), so look for the
        // nearest ancestor whose skin is known
        byte networkSkinId = 0;
        string networkSkinKey = null;
        for (var t = playerObject.transform; t != null; t = t.parent) {
            var instanceId = t.gameObject.GetInstanceID();
            if (PlayerSkinIds.TryGetValue(instanceId, out networkSkinId)) {
                PlayerSkinKeys.TryGetValue(instanceId, out networkSkinKey);
                break;
            }
        }

        var skinId = networkSkinKey ??
                     (networkSkinId == 0 ? CustomKnightBridge.DefaultSkinId : ResolveSkin(networkSkinId));
        if (skinId == null) {
            // The player's skin is not installed here, so show the effects as vanilla
            skinId = CustomKnightBridge.DefaultSkinId;
        }

        var tracker = effect.GetComponent<EffectSkinTracker>();
        if (tracker == null) {
            tracker = effect.AddComponent<EffectSkinTracker>();
        }
        tracker.Initialize(skinId);
    }

    /// <summary>
    /// Give a renderer the texture of the given skin for the material it currently uses, or clear the override
    /// when Custom Knight does not skin that material.
    /// </summary>
    internal static void SkinRenderer(Renderer renderer, string skinId) {
        // Sprite renderers get their texture from the sprite (Custom Knight swaps the sprites themselves), and share
        // a generic material, so a _MainTex override would draw a wrong atlas over the sprite quad: a white box
        // around the spell that fades out with it. Only renderers that draw a skinned texture directly are changed
        if (renderer is SpriteRenderer spriteRenderer) {
            SkinSpriteRenderer(spriteRenderer, skinId);
            return;
        }

        // Match on the texture the material draws, not on the material: Custom Knight's material list can contain
        // materials shared with unrelated objects
        var material = renderer.sharedMaterial;
        var texture = material != null && material.HasProperty(MainTex) ? material.mainTexture : null;
        string fileName = null;
        if (texture != null && !FileByTexture.TryGetValue(texture, out fileName)) {
            fileName = null;
        }

        if (fileName == null && texture != null) {
            var missKey = "miss|" + renderer.gameObject.name + "|" + texture.name;
            if (LoggedApplications.Add(missKey)) {
                Logger.Info(
                    $"Effect '{renderer.gameObject.name}' ({renderer.GetType().Name}) draws texture '{texture.name}' " +
                    $"(material '{(material != null ? material.name : "none")}'), which Custom Knight does not skin");
            }
        }

        renderer.GetPropertyBlock(PropertyBlock);
        if (fileName == null) {
            if (!PropertyBlock.isEmpty) {
                PropertyBlock.Clear();
                renderer.SetPropertyBlock(PropertyBlock);
            }

            return;
        }

        var target = GetSkinTexture(skinId, fileName);
        if (target == null) {
            // Custom Knight may have prepared more skinables since the last scan
            _mapStale = true;
            return;
        }

        PropertyBlock.SetTexture(MainTex, target);
        renderer.SetPropertyBlock(PropertyBlock);

        var logKey = renderer.gameObject.name + "|" + renderer.GetType().Name + "|" + fileName;
        if (LoggedApplications.Add(logKey)) {
            Logger.Info(
                $"Skinned effect '{renderer.gameObject.name}' ({renderer.GetType().Name}) with '{fileName}' of '{skinId}'");
        }
    }

    /// <summary>
    /// Effect renderers that were already logged as skinned, so every kind is logged once.
    /// </summary>
    private static readonly HashSet<string> LoggedApplications = new();

    /// <summary>
    /// Sprites re-created on another skin's texture, by original sprite and skin.
    /// </summary>
    private static readonly Dictionary<(int, string), Sprite> SkinnedSprites = new();

    /// <summary>
    /// Sprites created by <see cref="SkinSpriteRenderer"/>, so they are not skinned again.
    /// </summary>
    private static readonly HashSet<Sprite> CreatedSprites = new();

    /// <summary>
    /// Sprite based effects: Custom Knight skins them by swapping the sprites of the local knight's objects, so a
    /// clone shows the local skin. Swap the sprite for the same region of the player's skin texture (a material
    /// texture override would draw a wrong atlas over the quad, the earlier "white box").
    /// </summary>
    internal static void SkinSpriteRenderer(SpriteRenderer renderer, string skinId) {
        var sprite = renderer.sprite;
        if (sprite == null || CreatedSprites.Contains(sprite)) {
            return;
        }

        var texture = sprite.texture;
        if (texture == null || !FileByTexture.TryGetValue(texture, out var fileName)) {
            return;
        }

        if (GetSkinTexture(skinId, fileName) is not Texture2D target || target == texture) {
            return;
        }

        var rect = sprite.rect;
        if (target.width < rect.xMax || target.height < rect.yMax) {
            // The skin's texture has another layout, the region would not match
            return;
        }

        var key = (sprite.GetInstanceID(), skinId);
        if (!SkinnedSprites.TryGetValue(key, out var skinned) || skinned == null) {
            skinned = Sprite.Create(
                target,
                rect,
                new Vector2(sprite.pivot.x / rect.width, sprite.pivot.y / rect.height),
                sprite.pixelsPerUnit
            );
            skinned.name = sprite.name;
            SkinnedSprites[key] = skinned;
            CreatedSprites.Add(skinned);
        }

        renderer.sprite = skinned;

        var logKey = renderer.gameObject.name + "|SpriteRenderer|" + fileName;
        if (LoggedApplications.Add(logKey)) {
            Logger.Info($"Skinned effect '{renderer.gameObject.name}' (SpriteRenderer) with '{fileName}' of '{skinId}'");
        }
    }

    /// <summary>
    /// Get the texture of a Custom Knight file for the given skin, falling back to the Default skin and then to
    /// the vanilla texture when the skin does not have the file (as Custom Knight itself does).
    /// </summary>
    private static Texture GetSkinTexture(string skinId, string fileName) {
        var texture = LoadSkinTexture(skinId, fileName);
        if (texture == null && skinId != CustomKnightBridge.DefaultSkinId) {
            texture = LoadSkinTexture(CustomKnightBridge.DefaultSkinId, fileName);
        }

        if (texture != null) {
            return texture;
        }

        return DefaultByFile.TryGetValue(fileName, out var vanilla) ? vanilla : null;
    }

    private static Texture2D LoadSkinTexture(string skinId, string fileName) {
        var key = skinId + "/" + fileName;
        if (SkinTextures.TryGetValue(key, out var cached)) {
            return cached;
        }

        Texture2D texture = null;
        var bytes = skinId.StartsWith(NetworkSkinPrefix, StringComparison.Ordinal)
            ? NetworkSkinFile?.Invoke(skinId, fileName)
            : CustomKnightBridge.GetSkinFile(skinId, fileName);
        if (bytes != null && bytes.Length > 0) {
            texture = new Texture2D(1, 1);
            if (!texture.LoadImage(bytes, true)) {
                Object.Destroy(texture);
                texture = null;
            }
        }

        SkinTextures[key] = texture;
        if (texture != null) {
            Logger.Info($"Loaded effect texture '{fileName}' of skin '{skinId}' for other players");
        }

        return texture;
    }

    /// <summary>
    /// (Re)build the material/texture to file name maps from Custom Knight when they are stale.
    /// </summary>
    private static void EnsureMap() {
        if (!_subscribed) {
            _subscribed = true;
            CustomKnightBridge.SubscribeSkinChanged(() => _mapStale = true);
        }

        // Rebuild at most every few seconds, the map only changes when Custom Knight (re)applies skins
        if (!_mapStale || Time.unscaledTime - _lastMapBuild < 5f) {
            return;
        }

        _mapStale = false;
        _lastMapBuild = Time.unscaledTime;

        FileByMaterial.Clear();
        FileByTexture.Clear();

        foreach (var info in CustomKnightBridge.GetSkinnableTextures()) {
            foreach (var material in info.Materials) {
                if (material != null) {
                    FileByMaterial[material] = info.FileName;
                }
            }

            if (info.CurrentTexture != null) {
                FileByTexture[info.CurrentTexture] = info.FileName;
            }

            if (info.DefaultTexture != null) {
                FileByTexture[info.DefaultTexture] = info.FileName;
                DefaultByFile[info.FileName] = info.DefaultTexture;
            }
        }

        Logger.Debug(
            $"Mapped {FileByMaterial.Count} materials and {FileByTexture.Count} textures of Custom Knight skinables");
    }
}

/// <summary>
/// Keeps the skin of another player on an effect: tk2d animations can switch a renderer to another material
/// (atlas page) while playing, so the texture override is redone whenever a renderer's material changes.
/// </summary>
internal class EffectSkinTracker : MonoBehaviour {
    private string _skinId;
    private Renderer[] _renderers;
    private Material[] _lastMaterials;
    private Sprite[] _lastSprites;

    public void Initialize(string skinId) {
        _skinId = skinId;
        _renderers = GetComponentsInChildren<Renderer>(true);
        _lastMaterials = new Material[_renderers.Length];
        _lastSprites = new Sprite[_renderers.Length];
        Refresh(true);
    }

    private void LateUpdate() {
        Refresh(false);
    }

    private void Refresh(bool force) {
        if (_renderers == null) {
            return;
        }

        for (var i = 0; i < _renderers.Length; i++) {
            var renderer = _renderers[i];
            if (renderer == null) {
                continue;
            }

            var material = renderer.sharedMaterial;
            var sprite = renderer is SpriteRenderer spriteRenderer ? spriteRenderer.sprite : null;
            if (!force && material == _lastMaterials[i] && sprite == _lastSprites[i]) {
                continue;
            }

            _lastMaterials[i] = material;
            try {
                EffectSkinner.SkinRenderer(renderer, _skinId);
                // Remember the sprite after skinning, so the swapped sprite does not count as a change
                _lastSprites[i] = renderer is SpriteRenderer skinnedRenderer ? skinnedRenderer.sprite : null;
            } catch (Exception e) {
                Logger.Warn($"Could not skin renderer of effect '{name}': {e.GetType().Name}: {e.Message}");
                _renderers = null;
                return;
            }
        }
    }
}
