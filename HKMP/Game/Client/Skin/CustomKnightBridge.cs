// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client.Skin;

/// <summary>
/// Optional bridge to the Custom Knight mod (MIT, by PrashantMohta), accessed through reflection so HKMP keeps
/// working without it. Custom Knight skins the local knight; HKMP uses the bridge to list its skins, read their
/// textures for remote players, switch the local skin and be notified when the skin changes.
/// </summary>
internal static class CustomKnightBridge {
    /// <summary>
    /// The ID of the default (vanilla) skin in Custom Knight.
    /// </summary>
    public const string DefaultSkinId = "Default";

    private static bool _initialized;
    private static Type _skinManagerType;
    private static MethodInfo _getInstalledSkins;
    private static MethodInfo _getCurrentSkin;
    private static MethodInfo _setSkinById;
    private static MethodInfo _getId;
    private static MethodInfo _getName;
    private static MethodInfo _exists;
    private static MethodInfo _getFile;
    private static EventInfo _onSetSkin;

    /// <summary>
    /// A skin as provided by Custom Knight.
    /// </summary>
    public readonly struct SkinInfo {
        public readonly string Id;
        public readonly string Name;

        public SkinInfo(string id, string name) {
            Id = id;
            Name = name;
        }
    }

    /// <summary>
    /// Whether Custom Knight is installed and its API was found.
    /// </summary>
    public static bool IsAvailable {
        get {
            Initialize();
            return _skinManagerType != null;
        }
    }

    private static void Initialize() {
        if (_initialized) {
            return;
        }

        _initialized = true;

        try {
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "CustomKnight");
            if (assembly == null) {
                Logger.Info("Custom Knight not found, using HKMP skins only");
                return;
            }

            var skinManagerType = assembly.GetType("CustomKnight.SkinManager");
            var skinInterface = assembly.GetType("CustomKnight.ISelectableSkin");
            if (skinManagerType == null || skinInterface == null) {
                Logger.Warn("Custom Knight found, but its SkinManager API is missing");
                return;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            _getInstalledSkins = skinManagerType.GetMethod("GetInstalledSkins", flags);
            _getCurrentSkin = skinManagerType.GetMethod("GetCurrentSkin", flags);
            _setSkinById = skinManagerType.GetMethod("SetSkinById", flags);
            _onSetSkin = skinManagerType.GetEvent("OnSetSkin", flags);
            _getId = skinInterface.GetMethod("GetId");
            _getName = skinInterface.GetMethod("GetName");
            _exists = skinInterface.GetMethod("Exists");
            _getFile = skinInterface.GetMethod("GetFile");

            if (_getInstalledSkins == null || _getCurrentSkin == null || _setSkinById == null ||
                _getId == null || _getName == null || _exists == null || _getFile == null) {
                Logger.Warn("Custom Knight found, but part of its skin API is missing");
                return;
            }

            _skinManagerType = skinManagerType;
            Logger.Info($"Custom Knight {assembly.GetName().Version} found, skins are managed through it");
        } catch (Exception e) {
            Logger.Error($"Could not initialize Custom Knight bridge: {e}");
        }
    }

    /// <summary>
    /// Get all skins installed in Custom Knight.
    /// </summary>
    public static List<SkinInfo> GetSkins() {
        var result = new List<SkinInfo>();
        if (!IsAvailable) {
            return result;
        }

        try {
            if (_getInstalledSkins.Invoke(null, null) is not Array skins) {
                return result;
            }

            foreach (var skin in skins) {
                if (skin == null) {
                    continue;
                }

                var id = _getId.Invoke(skin, null) as string;
                var name = _getName.Invoke(skin, null) as string;
                if (!string.IsNullOrEmpty(id)) {
                    result.Add(new SkinInfo(id, string.IsNullOrEmpty(name) ? id : name));
                }
            }
        } catch (Exception e) {
            Logger.Error($"Could not get Custom Knight skins: {e}");
        }

        return result;
    }

    /// <summary>
    /// Read a file (e.g. "Knight.png") of the Custom Knight skin with the given ID.
    /// </summary>
    /// <returns>The file contents, or null if the skin or file does not exist.</returns>
    public static byte[] GetSkinFile(string skinId, string fileName) {
        if (!IsAvailable) {
            return null;
        }

        try {
            var skin = FindSkin(skinId);
            if (skin == null || _exists.Invoke(skin, [fileName]) is not true) {
                return null;
            }

            return _getFile.Invoke(skin, [fileName]) as byte[];
        } catch (Exception e) {
            Logger.Error($"Could not read '{fileName}' of Custom Knight skin '{skinId}': {e}");
            return null;
        }
    }

    private static object FindSkin(string skinId) {
        if (_getInstalledSkins.Invoke(null, null) is not Array skins) {
            return null;
        }

        foreach (var skin in skins) {
            if (skin != null && _getId.Invoke(skin, null) as string == skinId) {
                return skin;
            }
        }

        return null;
    }

    /// <summary>
    /// Get the ID of the skin that Custom Knight currently applies to the local knight.
    /// </summary>
    public static string GetCurrentSkinId() {
        if (!IsAvailable) {
            return null;
        }

        try {
            var skin = _getCurrentSkin.Invoke(null, null);
            return skin == null ? null : _getId.Invoke(skin, null) as string;
        } catch (Exception e) {
            Logger.Error($"Could not get the current Custom Knight skin: {e}");
            return null;
        }
    }

    /// <summary>
    /// Switch the local knight to the Custom Knight skin with the given ID.
    /// </summary>
    public static void SetSkin(string skinId) {
        if (!IsAvailable) {
            return;
        }

        try {
            _setSkinById.Invoke(null, [skinId]);
        } catch (Exception e) {
            Logger.Error($"Could not set Custom Knight skin '{skinId}': {e}");
        }
    }

    /// <summary>
    /// A texture that Custom Knight skins (e.g. "VS.png" for Vengeful Spirit), with the game objects' current
    /// texture, the vanilla texture and the materials it is applied to, as far as Custom Knight exposes them.
    /// </summary>
    public class SkinnableTexture {
        public string FileName;
        public UnityEngine.Texture CurrentTexture;
        public UnityEngine.Texture DefaultTexture;
        public readonly List<UnityEngine.Material> Materials = new();
    }

    /// <summary>
    /// Get the textures Custom Knight skins on the local knight and its effects (its SkinManager.Skinables).
    /// </summary>
    public static List<SkinnableTexture> GetSkinnableTextures() {
        var result = new List<SkinnableTexture>();
        if (!IsAvailable) {
            return result;
        }

        try {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var skinablesMember = (object) _skinManagerType.GetField(
                "Skinables", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            )?.GetValue(null) ?? _skinManagerType.GetProperty(
                "Skinables", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            )?.GetValue(null);

            if (skinablesMember is not System.Collections.IDictionary skinables) {
                Logger.Warn("Custom Knight Skinables not found, effects of other players use the local skin");
                return result;
            }

            foreach (System.Collections.DictionaryEntry entry in skinables) {
                var skinable = entry.Value;
                if (skinable == null) {
                    continue;
                }

                var type = skinable.GetType();
                var ckTex = GetMember(type, "ckTex", all, skinable);
                if (ckTex == null) {
                    continue;
                }

                var texType = ckTex.GetType();
                var fileName = GetMember(texType, "fileName", all, ckTex) as string;
                if (string.IsNullOrEmpty(fileName)) {
                    continue;
                }

                var info = new SkinnableTexture {
                    FileName = fileName,
                    CurrentTexture = GetMember(texType, "currentTexture", all, ckTex) as UnityEngine.Texture,
                    DefaultTexture = GetMember(texType, "defaultTex", all, ckTex) as UnityEngine.Texture
                };

                // Materials the texture is applied to (Skinable_Single.material / Skinable_Multiple.materials).
                // Reading them may throw for skinables whose objects are not loaded yet, which is fine
                try {
                    if (GetMember(type, "material", all, skinable) is UnityEngine.Material material) {
                        info.Materials.Add(material);
                    }
                } catch (Exception) {
                    // Not available right now
                }

                try {
                    if (GetMember(type, "materials", all, skinable) is System.Collections.IEnumerable materials) {
                        foreach (var m in materials) {
                            if (m is UnityEngine.Material mat && mat != null) {
                                info.Materials.Add(mat);
                            }
                        }
                    }
                } catch (Exception) {
                    // Not available right now
                }

                result.Add(info);
            }
        } catch (Exception e) {
            Logger.Error($"Could not read Custom Knight skinables: {e}");
        }

        return result;
    }

    private static object GetMember(Type type, string name, BindingFlags flags, object instance) {
        for (var t = type; t != null; t = t.BaseType) {
            var field = t.GetField(name, flags | BindingFlags.DeclaredOnly);
            if (field != null) {
                return field.GetValue(instance);
            }

            var property = t.GetProperty(name, flags | BindingFlags.DeclaredOnly);
            if (property != null && property.GetIndexParameters().Length == 0) {
                try {
                    return property.GetValue(instance, null);
                } catch (TargetInvocationException e) {
                    throw e.InnerException ?? e;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Subscribe to skin changes made in Custom Knight (from its own menu or through <see cref="SetSkin"/>).
    /// </summary>
    public static void SubscribeSkinChanged(Action callback) {
        if (!IsAvailable || _onSetSkin == null) {
            return;
        }

        try {
            EventHandler<EventArgs> handler = (_, _) => callback();
            _onSetSkin.AddEventHandler(null, handler);
        } catch (Exception e) {
            Logger.Error($"Could not subscribe to Custom Knight skin changes: {e}");
        }
    }
}
