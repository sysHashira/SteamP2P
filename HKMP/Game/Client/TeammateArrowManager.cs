// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System.Collections.Generic;
using Hkmp.Game.Settings;
using Hkmp.Networking.Client;
using Hkmp.Ui.Resources;
using Hkmp.Util;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Hkmp.Game.Client;

/// <summary>
/// Small, semi-transparent arrows at the screen edge that point to teammates in other rooms. Exact positions are only
/// known for players in the local scene, so the direction is computed from map positions: the map icon positions of
/// the other players (see <see cref="MapManager"/>, needs the server setting TeammateMapIcons or global map icons)
/// relative to the local player's own map position. Toggle with the client setting ShowTeammateArrows.
/// </summary>
internal class TeammateArrowManager {
    /// <summary>
    /// Seconds between updates of the arrows.
    /// </summary>
    private const float UpdateInterval = 0.1f;

    /// <summary>
    /// Distance of the arrows to the screen border, in reference pixels (1920x1080).
    /// </summary>
    private const float EdgeMargin = 70f;

    /// <summary>
    /// Map distances below this are treated as "same position" (no reliable direction).
    /// </summary>
    private const float MinMapDistance = 0.01f;

    /// <summary>
    /// World distances (in units, a screen is about 30 wide) for the "close" and "not far" hints.
    /// </summary>
    private const float CloseDistance = 45f;

    private const float MediumDistance = 150f;

    private readonly NetClient _netClient;
    private readonly ModSettings _modSettings;
    private readonly MapManager _mapManager;
    private readonly Dictionary<ushort, ClientPlayerData> _playerData;

    private GameObject _canvasObject;
    private RectTransform _canvasRect;
    private Sprite _arrowSprite;

    private readonly Dictionary<ushort, Arrow> _arrows = new();

    private float _nextUpdate;

    private class Arrow {
        public GameObject Root;
        public RectTransform RootRect;
        public RectTransform ImageRect;
        public Image Image;
        public Text Text;
    }

    public TeammateArrowManager(
        NetClient netClient,
        ModSettings modSettings,
        MapManager mapManager,
        Dictionary<ushort, ClientPlayerData> playerData
    ) {
        _netClient = netClient;
        _modSettings = modSettings;
        _mapManager = mapManager;
        _playerData = playerData;
    }

    public void RegisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent += OnUpdate;
    }

    public void DeregisterHooks() {
        MonoBehaviourUtil.Instance.OnUpdateEvent -= OnUpdate;
        HideAll();
    }

    private void OnUpdate() {
        if (Time.unscaledTime < _nextUpdate) {
            return;
        }

        _nextUpdate = Time.unscaledTime + UpdateInterval;

        if (!ShouldShowArrows()) {
            HideAll();
            return;
        }

        EnsureCanvas();
        if (_canvasObject == null) {
            return;
        }

        var local = _mapManager.LocalMapPosition;
        var worldPerMap = _mapManager.WorldUnitsPerMapUnit;
        var canvasSize = _canvasRect.rect.size;
        var halfWidth = canvasSize.x / 2f - EdgeMargin;
        var halfHeight = canvasSize.y / 2f - EdgeMargin;

        var seen = new HashSet<ushort>();
        foreach (var pair in _mapManager.GetRemoteMapPositions()) {
            var id = pair.Key;
            if (!_playerData.TryGetValue(id, out var player) || player.IsInLocalScene) {
                continue;
            }

            var remote = new Vector2(pair.Value.X, pair.Value.Y);
            if (remote == Vector2.zero) {
                // No map position received yet
                continue;
            }

            var delta = remote - new Vector2(local.x, local.y);
            var mapDistance = delta.magnitude;
            if (mapDistance < MinMapDistance) {
                continue;
            }

            seen.Add(id);
            var arrow = GetOrCreateArrow(id);
            var direction = delta / mapDistance;

            // Place the arrow where the ray from the screen center in this direction meets the (inset) screen border
            var scaleX = Mathf.Abs(direction.x) > 0.0001f ? halfWidth / Mathf.Abs(direction.x) : float.MaxValue;
            var scaleY = Mathf.Abs(direction.y) > 0.0001f ? halfHeight / Mathf.Abs(direction.y) : float.MaxValue;
            arrow.RootRect.anchoredPosition = direction * Mathf.Min(scaleX, scaleY);
            arrow.ImageRect.localRotation =
                Quaternion.Euler(0f, 0f, Mathf.Atan2(direction.y, direction.x) * Mathf.Rad2Deg);

            // Put the label on the inner side of the arrow, so it stays on screen
            arrow.Text.rectTransform.anchoredPosition = -direction * 40f;

            string hint;
            float alpha;
            var worldDistance = worldPerMap > 0f ? mapDistance * worldPerMap : -1f;
            if (worldDistance < 0f) {
                hint = "";
                alpha = 0.6f;
            } else if (worldDistance < CloseDistance) {
                hint = "рядом";
                alpha = 0.75f;
            } else if (worldDistance < MediumDistance) {
                hint = "недалеко";
                alpha = 0.6f;
            } else {
                hint = "далеко";
                alpha = 0.45f;
            }

            arrow.Image.color = new Color(0.55f, 0.85f, 1f, alpha);
            arrow.Text.color = new Color(1f, 1f, 1f, alpha);
            arrow.Text.text = hint.Length > 0 ? $"{player.Username}\n{hint}" : player.Username;
            if (!arrow.Root.activeSelf) {
                arrow.Root.SetActive(true);
            }
        }

        foreach (var pair in _arrows) {
            if (!seen.Contains(pair.Key) && pair.Value.Root != null && pair.Value.Root.activeSelf) {
                pair.Value.Root.SetActive(false);
            }
        }
    }

    /// <summary>
    /// Whether the arrows should be visible at all right now.
    /// </summary>
    private bool ShouldShowArrows() {
        if (!_modSettings.ShowTeammateArrows || !_netClient.IsConnected || !_mapManager.HasLocalMapPosition) {
            return false;
        }

        var gm = global::GameManager.instance;
        var hero = HeroController.instance;
        if (gm == null || hero == null || gm.IsInSceneTransition ||
            gm.gameState != GlobalEnums.GameState.PLAYING || SceneUtil.IsNonGameplayScene(gm.sceneName)) {
            return false;
        }

        return true;
    }

    private void HideAll() {
        foreach (var arrow in _arrows.Values) {
            if (arrow.Root != null && arrow.Root.activeSelf) {
                arrow.Root.SetActive(false);
            }
        }
    }

    /// <summary>
    /// Create the overlay canvas for the arrows if it does not exist (yet or anymore).
    /// </summary>
    private void EnsureCanvas() {
        if (_canvasObject != null) {
            return;
        }

        _arrows.Clear();

        _canvasObject = new GameObject("HKMP Teammate Arrows");
        var canvas = _canvasObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        // Below the HKMP chat UI, above the game
        canvas.sortingOrder = -1;

        var scaler = _canvasObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;

        _canvasRect = _canvasObject.GetComponent<RectTransform>();
        Object.DontDestroyOnLoad(_canvasObject);

        if (_arrowSprite == null) {
            _arrowSprite = CreateArrowSprite();
        }
    }

    private Arrow GetOrCreateArrow(ushort id) {
        if (_arrows.TryGetValue(id, out var existing) && existing.Root != null) {
            return existing;
        }

        var root = new GameObject($"Arrow {id}", typeof(RectTransform));
        root.transform.SetParent(_canvasObject.transform, false);
        var rootRect = root.GetComponent<RectTransform>();
        rootRect.anchorMin = rootRect.anchorMax = new Vector2(0.5f, 0.5f);
        rootRect.sizeDelta = new Vector2(30f, 30f);

        var imageObject = new GameObject("Image", typeof(RectTransform));
        imageObject.transform.SetParent(root.transform, false);
        var image = imageObject.AddComponent<Image>();
        image.sprite = _arrowSprite;
        image.raycastTarget = false;
        var imageRect = imageObject.GetComponent<RectTransform>();
        imageRect.sizeDelta = new Vector2(30f, 30f);

        var textObject = new GameObject("Name", typeof(RectTransform));
        textObject.transform.SetParent(root.transform, false);
        var text = textObject.AddComponent<Text>();
        text.font = FontManager.UIFontRegular;
        text.fontSize = 18;
        text.alignment = TextAnchor.MiddleCenter;
        text.horizontalOverflow = HorizontalWrapMode.Overflow;
        text.verticalOverflow = VerticalWrapMode.Overflow;
        text.raycastTarget = false;
        text.rectTransform.sizeDelta = new Vector2(160f, 44f);
        var outline = textObject.AddComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.6f);

        var arrow = new Arrow {
            Root = root,
            RootRect = rootRect,
            ImageRect = imageRect,
            Image = image,
            Text = text
        };
        _arrows[id] = arrow;
        return arrow;
    }

    /// <summary>
    /// Create a small triangle sprite that points to the right (+x).
    /// </summary>
    private static Sprite CreateArrowSprite() {
        const int size = 32;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false) {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        var pixels = new Color32[size * size];
        for (var y = 0; y < size; y++) {
            for (var x = 0; x < size; x++) {
                // Triangle with the tip at the right center and the base at x = 4
                var px = x + 0.5f;
                var py = y + 0.5f;
                var halfHeightAtX = (size - 2 - px) / (size - 6f) * (size / 2f - 3f);
                var inside = px >= 4f && px <= size - 2 && Mathf.Abs(py - size / 2f) <= halfHeightAtX;
                pixels[y * size + x] = inside ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 0);
            }
        }

        texture.SetPixels32(pixels);
        texture.Apply();
        Object.DontDestroyOnLoad(texture);

        return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
    }

    /// <summary>
    /// Remove the arrow of a player, e.g. when they disconnect.
    /// </summary>
    public void RemovePlayer(ushort id) {
        if (_arrows.TryGetValue(id, out var arrow)) {
            if (arrow.Root != null) {
                Object.Destroy(arrow.Root);
            }

            _arrows.Remove(id);
        }
    }
}
