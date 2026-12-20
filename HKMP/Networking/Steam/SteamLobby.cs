// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using Hkmp.Logging;
using Steamworks;

namespace Hkmp.Networking.Steam;

/// <summary>
/// Steam lobbies, used only to find a host through Steam: the host of a server reachable over Steam P2P creates a
/// friends-only lobby, so friends can use "Join game" in the Steam friends list or accept an invite. Joining the
/// lobby gives the host's SteamID, after which the normal "steam:&lt;SteamID64&gt;" connection is made.
/// </summary>
internal static class SteamLobby {
    /// <summary>
    /// Command line argument and rich presence connect prefix that Steam uses for lobby joins.
    /// </summary>
    private const string ConnectLobbyArgument = "+connect_lobby";

    /// <summary>
    /// Lobby data key holding the host's SteamID64.
    /// </summary>
    private const string HostKey = "hkmp_host";

    /// <summary>
    /// Lobby data key holding the host's fork version (<see cref="Version.ForkVersion"/>). Missing for lobbies of
    /// fork builds from before the version check.
    /// </summary>
    private const string VersionKey = "hkmp_version";

    private const int MaxLobbyMembers = 16;

    private static bool _initialized;

    // Steam callbacks must be referenced to not be garbage collected
    private static Callback<GameLobbyJoinRequested_t> _lobbyJoinRequested;
    private static Callback<GameRichPresenceJoinRequested_t> _richPresenceJoinRequested;
    private static Callback<LobbyEnter_t> _lobbyEnter;
    private static CallResult<LobbyCreated_t> _lobbyCreated;

    /// <summary>
    /// The lobby that we host, or 0 if none.
    /// </summary>
    private static ulong _hostLobby;

    /// <summary>
    /// Whether we want a host lobby (a lobby being created after hosting stopped is left right away).
    /// </summary>
    private static bool _wantHostLobby;

    /// <summary>
    /// Called on the main thread with the host's SteamID64 when the user asked Steam to join a friend's game.
    /// </summary>
    public static event Action<ulong> JoinHostRequested;

    /// <summary>
    /// Called on the main thread with the host's SteamID64 and fork version instead of
    /// <see cref="JoinHostRequested"/> when the friend's lobby reports another fork build. The connection would be
    /// rejected by the host anyway, so it is not attempted.
    /// </summary>
    public static event Action<ulong, string> JoinHostVersionMismatch;

    /// <summary>
    /// Whether we host a lobby that friends can join.
    /// </summary>
    public static bool IsHostingLobby => _hostLobby != 0;

    /// <summary>
    /// Register the Steam callbacks and handle a lobby join passed on the command line (when Steam started the game
    /// to join a friend). Can be called repeatedly, does nothing once initialized or without Steam.
    /// </summary>
    public static void Initialize() {
        if (_initialized) {
            return;
        }

        try {
            if (!SteamP2P.TryInitialize(out var error)) {
                Logger.Info($"Steam lobbies unavailable: {error}");
                return;
            }

            _lobbyJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnLobbyJoinRequested);
            _richPresenceJoinRequested =
                Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoinRequested);
            _lobbyEnter = Callback<LobbyEnter_t>.Create(OnLobbyEnter);
            _lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _initialized = true;

            Logger.Info("Steam lobbies initialized");

            var commandLineLobby = ParseConnectLobby(string.Join(" ", Environment.GetCommandLineArgs()));
            if (commandLineLobby != 0) {
                Logger.Info($"Joining Steam lobby {commandLineLobby} from the command line");
                JoinLobby(commandLineLobby);
            }
        } catch (Exception e) {
            Logger.Error($"Could not initialize Steam lobbies: {e}");
        }
    }

    /// <summary>
    /// Create a friends-only lobby for the server we host, so friends can join through Steam.
    /// </summary>
    public static void CreateHostLobby() {
        Initialize();
        if (!_initialized) {
            return;
        }

        try {
            LeaveHostLobby();
            _wantHostLobby = true;

            var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, MaxLobbyMembers);
            _lobbyCreated.Set(call);
            Logger.Info("Creating Steam lobby for friends");
        } catch (Exception e) {
            Logger.Error($"Could not create Steam lobby: {e}");
        }
    }

    /// <summary>
    /// Leave the lobby we host, e.g. when the server stops.
    /// </summary>
    public static void CloseHostLobby() {
        _wantHostLobby = false;

        try {
            LeaveHostLobby();
        } catch (Exception e) {
            Logger.Error($"Could not leave Steam lobby: {e}");
        }
    }

    /// <summary>
    /// Open the Steam overlay dialog for inviting friends to the lobby we host.
    /// </summary>
    /// <returns>True if the dialog was opened, false if we do not host a lobby.</returns>
    public static bool OpenInviteDialog() {
        if (_hostLobby == 0) {
            return false;
        }

        try {
            SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(_hostLobby));
            return true;
        } catch (Exception e) {
            Logger.Error($"Could not open Steam invite dialog: {e}");
            return false;
        }
    }

    private static void LeaveHostLobby() {
        if (_hostLobby == 0) {
            return;
        }

        Logger.Info($"Leaving Steam lobby {_hostLobby}");
        SteamMatchmaking.LeaveLobby(new CSteamID(_hostLobby));
        SteamFriends.ClearRichPresence();
        _hostLobby = 0;
    }

    private static void OnLobbyCreated(LobbyCreated_t result, bool ioFailure) {
        if (ioFailure || result.m_eResult != EResult.k_EResultOK) {
            Logger.Warn($"Could not create Steam lobby: {(ioFailure ? "IO failure" : result.m_eResult.ToString())}");
            return;
        }

        var lobby = new CSteamID(result.m_ulSteamIDLobby);
        if (!_wantHostLobby) {
            // Hosting stopped while the lobby was being created
            SteamMatchmaking.LeaveLobby(lobby);
            return;
        }

        _hostLobby = result.m_ulSteamIDLobby;
        SteamMatchmaking.SetLobbyData(lobby, HostKey, SteamP2P.LocalSteamId.ToString());
        SteamMatchmaking.SetLobbyData(lobby, VersionKey, Version.ForkVersion);
        SteamMatchmaking.SetLobbyJoinable(lobby, true);

        // Makes "Join game" in the friends list deliver the lobby to the joining friend
        SteamFriends.SetRichPresence("connect", $"{ConnectLobbyArgument} {_hostLobby}");
        SteamFriends.SetRichPresence("status", $"HKMP {Version.Full}");

        Logger.Info($"Created Steam lobby {_hostLobby}, friends can join through Steam");
    }

    private static void OnLobbyJoinRequested(GameLobbyJoinRequested_t request) {
        Logger.Info($"Steam join request for lobby {request.m_steamIDLobby.m_SteamID} " +
                    $"of friend {request.m_steamIDFriend.m_SteamID}");
        JoinLobby(request.m_steamIDLobby.m_SteamID);
    }

    private static void OnRichPresenceJoinRequested(GameRichPresenceJoinRequested_t request) {
        var lobby = ParseConnectLobby(request.m_rgchConnect);
        Logger.Info($"Steam rich presence join request of friend {request.m_steamIDFriend.m_SteamID}: " +
                    $"'{request.m_rgchConnect}'");
        if (lobby != 0) {
            JoinLobby(lobby);
        }
    }

    private static void JoinLobby(ulong lobby) {
        if (lobby == _hostLobby) {
            return;
        }

        if (_hostLobby != 0) {
            Logger.Warn("Ignoring Steam join request, because we are hosting");
            return;
        }

        SteamMatchmaking.JoinLobby(new CSteamID(lobby));
    }

    private static void OnLobbyEnter(LobbyEnter_t result) {
        if (result.m_ulSteamIDLobby == _hostLobby) {
            // Entering our own lobby after creating it
            return;
        }

        var lobby = new CSteamID(result.m_ulSteamIDLobby);
        // 1 = k_EChatRoomEnterResponseSuccess
        if (result.m_EChatRoomEnterResponse != 1) {
            Logger.Warn($"Could not enter Steam lobby {lobby.m_SteamID}, response: {result.m_EChatRoomEnterResponse}");
            return;
        }

        if (!ulong.TryParse(SteamMatchmaking.GetLobbyData(lobby, HostKey), out var hostId) || hostId == 0) {
            hostId = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
        }

        var hostVersion = SteamMatchmaking.GetLobbyData(lobby, VersionKey);

        // The lobby is only used to find the host, the connection itself goes over Steam P2P
        SteamMatchmaking.LeaveLobby(lobby);

        Logger.Info($"Entered Steam lobby {lobby.m_SteamID}, host: {hostId}, host version: " +
                    $"{(string.IsNullOrEmpty(hostVersion) ? "unknown (older build)" : hostVersion)}, " +
                    $"local version: {Version.ForkVersion}");

        // An empty version means a fork build from before the version check: try anyway, the login handshake
        // then reports the mismatch (see ForkVersionCheck)
        if (!string.IsNullOrEmpty(hostVersion) && hostVersion != Version.ForkVersion) {
            Logger.Warn($"Not joining Steam host {hostId}: fork version {hostVersion} differs from ours");
            JoinHostVersionMismatch?.Invoke(hostId, hostVersion);
            return;
        }

        JoinHostRequested?.Invoke(hostId);
    }

    /// <summary>
    /// Get the lobby ID from a string containing "+connect_lobby &lt;id&gt;", or 0 if there is none.
    /// </summary>
    private static ulong ParseConnectLobby(string text) {
        if (string.IsNullOrEmpty(text)) {
            return 0;
        }

        var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length - 1; i++) {
            if (parts[i] == ConnectLobbyArgument && ulong.TryParse(parts[i + 1], out var lobby)) {
                return lobby;
            }
        }

        return 0;
    }
}
