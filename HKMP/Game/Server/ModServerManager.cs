// Modified 2026-12 in the HKMP Steam P2P fork (Steam P2P transport and co-op features). See FORK_CHANGES.md.
using Hkmp.Game.Client.Save;
using Hkmp.Game.Command.Server;
using Hkmp.Game.Server.Save;
using Hkmp.Game.Settings;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Server;
using Hkmp.Ui;

using Modding;

namespace Hkmp.Game.Server;

/// <summary>
/// Specialization of <see cref="ServerManager"/> that adds handlers for the mod specific things.
/// </summary>
internal class ModServerManager : ServerManager {
    /// <summary>
    /// The UiManager instance for registering events for starting and stopping a server.
    /// </summary>
    private readonly UiManager _uiManager;
    
    /// <summary>
    /// The mod settings instance for retrieving the auth key of the local player to set player save data when
    /// hosting a server.
    /// </summary>
    private readonly ModSettings _modSettings;

    /// <summary>
    /// The net server instance, for enabling Steam P2P and retrieving the Steam address when hosting.
    /// </summary>
    private readonly NetServer _netServer;
    
    /// <summary>
    /// The settings command.
    /// </summary>
    private readonly SettingsCommand _settingsCommand;
    
    /// <summary>
    /// Save data that was loaded from selecting a save file. Will be retroactively applied to a server, if one was
    /// requested to be started after selecting a save file.
    /// </summary>
    private ServerSaveData _loadedLocalSaveData;

    /// <summary>
    /// The save slot (GameManager profile ID) that <see cref="_loadedLocalSaveData"/> was loaded from, or -1.
    /// </summary>
    private int _loadedLocalSlot = -1;

    /// <summary>
    /// The save slot that was hosted with full synchronisation in this game session, or -1. Its player data lives in
    /// <see cref="ServerManager.ServerSaveData"/> and is written back to this slot only, also after the server stops.
    /// </summary>
    private int _hostedSlot = -1;

    /// <summary>
    /// The slot that GameManager.LoadGame / SaveGame is currently reading or writing, or -1. The Modding API calls
    /// OnLoadLocal before GameManager.profileID is set to the loaded slot, so profileID cannot be used there.
    /// </summary>
    private static int _ioSlot = -1;
    
    public ModServerManager(
        NetServer netServer,
        PacketManager packetManager,
        ServerSettings serverSettings,
        UiManager uiManager,
        ModSettings modSettings
    ) : base(netServer, packetManager, serverSettings) {
        _uiManager = uiManager;
        _modSettings = modSettings;
        _netServer = netServer;
        // Close the Steam lobby for friends whenever the server stops
        _netServer.ShutdownEvent += Hkmp.Networking.Steam.SteamLobby.CloseHostLobby;
        _settingsCommand = new SettingsCommand(this, InternalServerSettings);
    }

    /// <inheritdoc />
    public override void Initialize() {
        base.Initialize();
        
        // Start addon loading once all mods have finished loading
        ModHooks.FinishedLoadingModsHook += AddonManager.LoadAddons;

        // Register handlers for UI events
        _uiManager.RequestServerStartHostEvent += port => OnRequestServerStartHost(port, _modSettings.FullSynchronisation);
        _uiManager.RequestServerStopHostEvent += Stop;

        // Register application quit handler
        ModHooks.ApplicationQuitHook += Stop;

        // A new game starts without stored players
        ModHooks.NewGameHook += OnNewGame;
        On.GameManager.LoadGame += OnGameManagerLoadGame;
        On.GameManager.SaveGame_int_Action1 += OnGameManagerSaveGame;
    }

    /// <summary>
    /// Callback method for when the UI requests the server to be started as a host.
    /// </summary>
    /// <param name="port">The port to start the server on.</param>
    /// <param name="fullSynchronisation">Whether full synchronisation is enabled.</param>
    private void OnRequestServerStartHost(int port, bool fullSynchronisation) {
        BackupSaveSlot(CurrentSlot);

        if (fullSynchronisation) {
            // Get the global save data from the save manager, which obtains the global save data from the loaded
            // save file that the user selected
            ServerSaveData.GlobalSaveData = SaveManager.GetCurrentSaveData(true);

            // Then we import the player save data from the (potentially) loaded modded save file from the user selected
            // save file. Only if it belongs to this slot: otherwise players of another world would be carried over
            // (or, for a slot without HKMP data, the players of the previously hosted slot)
            var slot = CurrentSlot;
            if (_loadedLocalSaveData != null && _loadedLocalSlot == slot) {
                // A copy: the server changes its data while playing, the loaded data must stay as loaded
                ServerSaveData.PlayerSaveData = _loadedLocalSaveData.Snapshot().PlayerSaveData;
            } else {
                ServerSaveData.PlayerSaveData = new System.Collections.Generic.Dictionary<string,
                    System.Collections.Generic.Dictionary<ushort, byte[]>>();
            }

            _hostedSlot = slot;
            Hkmp.Logging.Logger.Info($"Hosting save slot {slot} with {ServerSaveData.PlayerSaveData.Count} stored players");

            // Lastly, we get the player save data from the save manager, which obtains the player save data from the
            // loaded save file that the user selected. We add this data to the server save as the local player
            ServerSaveData.PlayerSaveData[_modSettings.AuthKey] = SaveManager.GetCurrentSaveData(false);
        }

        _netServer.EnableSteamP2P = _modSettings.EnableSteamP2P;

        Start(port, fullSynchronisation);

        var steamAddress = _netServer.SteamAddress;
        if (steamAddress != null) {
            // Copy the Steam address to the clipboard, so the host can paste it to their friends
            UnityEngine.GUIUtility.systemCopyBuffer = steamAddress;
            Hkmp.Logging.Logger.Info($"Hosting over Steam P2P, address copied to clipboard: {steamAddress}");

            // Let friends join through the Steam friends list and invites
            Hkmp.Networking.Steam.SteamLobby.CreateHostLobby();
        }
    }

    /// <inheritdoc />
    protected override void RegisterCommands() {
        base.RegisterCommands();

        CommandManager.RegisterCommand(_settingsCommand);
    }

    /// <inheritdoc />
    protected override void DeregisterCommands() {
        base.DeregisterCommands();
        
        CommandManager.DeregisterCommand(_settingsCommand);
    }

    /// <summary>
    /// Callback for when a local save is loaded.
    /// </summary>
    /// <param name="modSaveFile">The deserialized ModSaveFile instance.</param>
    public void OnLoadLocal(ModSaveFile modSaveFile) {
        _loadedLocalSaveData = modSaveFile?.ToServerSaveData();
        _loadedLocalSlot = _ioSlot >= 0 ? _ioSlot : CurrentSlot;
        Hkmp.Logging.Logger.Info(
            $"Loaded save slot {_loadedLocalSlot} with {_loadedLocalSaveData?.PlayerSaveData.Count ?? 0} stored players");

        // A different slot was loaded, so the player data of a previously hosted slot no longer applies
        if (_hostedSlot != _loadedLocalSlot) {
            _hostedSlot = -1;
        }
    }

    /// <summary>
    /// Callback for when a local save is saved.
    /// </summary>
    /// <returns>The ModSaveFile instance to serialize to file.</returns>
    public ModSaveFile OnSaveLocal() {
        // Fork fix: upstream wrote the server's player data into every saved slot, even when not hosting. Saving a
        // co-op slot offline (or another slot after hosting) then wiped or replaced the progress of the other players
        // stored in it. Now the slot that was hosted gets the live data, any other slot keeps what it was loaded with
        var slot = _ioSlot >= 0 ? _ioSlot : CurrentSlot;
        if (_hostedSlot >= 0 && _hostedSlot == slot) {
            // Snapshot under the lock: the server thread may store a save update at the same time
            var saveFile = ModSaveFile.FromServerSaveData(ServerSaveData.Snapshot());

            // Safety net: never drop players that were stored in this slot, even if the server lost them
            // (Steel Soul intentionally removes dead players, so not there)
            if (_loadedLocalSaveData != null && _loadedLocalSlot == slot && !ServerSaveData.IsSteelSoul()) {
                var stored = ModSaveFile.FromServerSaveData(_loadedLocalSaveData);
                foreach (var pair in stored.PlayerSaveData) {
                    if (!saveFile.PlayerSaveData.ContainsKey(pair.Key)) {
                        Hkmp.Logging.Logger.Warn($"Kept stored player data that the server did not have for slot {slot}");
                        saveFile.PlayerSaveData[pair.Key] = pair.Value;
                    }
                }
            }

            return saveFile;
        }

        if (_loadedLocalSaveData != null && _loadedLocalSlot == slot) {
            return ModSaveFile.FromServerSaveData(_loadedLocalSaveData);
        }

        return ModSaveFile.FromServerSaveData(new ServerSaveData());
    }

    /// <summary>
    /// Called on a new game: the slot starts without stored players.
    /// </summary>
    private void OnNewGame() {
        _loadedLocalSaveData = null;
        _loadedLocalSlot = -1;
        _hostedSlot = -1;
    }

    /// <summary>
    /// Remember the slot being loaded, so OnLoadLocal (called inside LoadGame) knows it.
    /// </summary>
    private static void OnGameManagerLoadGame(On.GameManager.orig_LoadGame orig, global::GameManager self,
        int saveSlot, System.Action<bool> callback) {
        _ioSlot = saveSlot;
        try {
            orig(self, saveSlot, callback);
        } finally {
            _ioSlot = -1;
        }
    }

    /// <summary>
    /// Remember the slot being saved, so OnSaveLocal (called inside SaveGame) knows it.
    /// </summary>
    private static void OnGameManagerSaveGame(On.GameManager.orig_SaveGame_int_Action1 orig, global::GameManager self,
        int saveSlot, System.Action<bool> callback) {
        _ioSlot = saveSlot;
        try {
            orig(self, saveSlot, callback);
        } finally {
            _ioSlot = -1;
        }
    }

    /// <summary>
    /// How many backups to keep per save slot.
    /// </summary>
    private const int MaxBackupsPerSlot = 10;

    /// <summary>
    /// Copy the save files of the given slot (userN.dat and userN.modded.json, the latter holds the progress of the
    /// other players) to HKMP_Backups/slotN/&lt;time&gt; in the save folder before hosting, keeping the newest
    /// <see cref="MaxBackupsPerSlot"/>. Never throws: a failed backup must not prevent hosting.
    /// </summary>
    private static void BackupSaveSlot(int slot) {
        if (slot < 0) {
            return;
        }

        try {
            var saveDir = UnityEngine.Application.persistentDataPath;
            var files = new[] { $"user{slot}.dat", $"user{slot}.modded.json" };

            var slotDir = System.IO.Path.Combine(saveDir, "HKMP_Backups", $"slot{slot}");
            var backupDir = System.IO.Path.Combine(slotDir, System.DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));

            var copied = 0;
            foreach (var file in files) {
                var source = System.IO.Path.Combine(saveDir, file);
                if (!System.IO.File.Exists(source)) {
                    continue;
                }

                System.IO.Directory.CreateDirectory(backupDir);
                System.IO.File.Copy(source, System.IO.Path.Combine(backupDir, file), true);
                copied++;
            }

            if (copied == 0) {
                return;
            }

            // Remove the oldest backups (folder names sort by time)
            var backups = System.IO.Directory.GetDirectories(slotDir);
            System.Array.Sort(backups, System.StringComparer.Ordinal);
            for (var i = 0; i < backups.Length - MaxBackupsPerSlot; i++) {
                System.IO.Directory.Delete(backups[i], true);
            }

            Hkmp.Logging.Logger.Info($"Backed up save slot {slot} to {backupDir}");
        } catch (System.Exception e) {
            Hkmp.Logging.Logger.Warn($"Could not back up save slot {slot}: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// The save slot (profile ID) the game is currently using, or -1 if unknown.
    /// </summary>
    private static int CurrentSlot => global::GameManager.instance != null ? global::GameManager.instance.profileID : -1;
}
