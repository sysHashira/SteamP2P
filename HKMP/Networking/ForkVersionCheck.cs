// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System.Collections.Generic;
using Hkmp.Networking.Packet.Data;

namespace Hkmp.Networking;

/// <summary>
/// Checks that client and server run the same build of the fork (<see cref="Version.ForkVersion"/>).
/// <para>
/// The fork version travels as a marker entry in the addon list of the login packets (<see cref="ClientInfo"/> and
/// the invalid-addons reply of <see cref="ServerInfo"/>). This keeps the wire format of upstream HKMP 3.0.0 and of
/// older fork builds unchanged, so every combination still gets a readable answer:
/// <list type="bullet">
/// <item>new client, new server: the server compares the versions and rejects a mismatch with a message that names
/// both versions;</item>
/// <item>old client, new server: the marker is missing, the server rejects with a message telling to update (old
/// clients display rejection messages as they are);</item>
/// <item>new client, old server: the old server sees an unknown addon and replies "invalid addons" with its own
/// addon list, which lacks the marker, so the client tells the player that the host runs an older build.</item>
/// </list>
/// The marker is removed again before the normal addon checks, so real addons are compared as before.
/// </para>
/// </summary>
internal static class ForkVersionCheck {
    /// <summary>
    /// Identifier of the marker entry in the addon list (at most 20 characters).
    /// </summary>
    public const string MarkerId = "HKMP-SteamP2P";

    /// <summary>
    /// Start of every version rejection message, used to recognise them on the client.
    /// </summary>
    private const string MessagePrefix = "Версия мода";

    /// <summary>
    /// Create a copy of the given addon list with the marker of the local fork version appended.
    /// </summary>
    public static List<AddonData> WithMarker(List<AddonData> addonData) {
        var result = addonData == null ? new List<AddonData>() : new List<AddonData>(addonData);
        result.Add(new AddonData(MarkerId, Version.ForkVersion));
        return result;
    }

    /// <summary>
    /// Find the marker in the given addon list without changing the list.
    /// </summary>
    /// <returns>The fork version in the marker, or null if the list has no marker (upstream or older build).</returns>
    public static string FindVersion(List<AddonData> addonData) {
        if (addonData == null) {
            return null;
        }

        foreach (var addon in addonData) {
            if (addon.Identifier == MarkerId) {
                return addon.Version;
            }
        }

        return null;
    }

    /// <summary>
    /// Remove the marker from the given addon list.
    /// </summary>
    /// <returns>The fork version in the marker, or null if the list has no marker.</returns>
    public static string RemoveMarker(List<AddonData> addonData) {
        var version = FindVersion(addonData);
        addonData?.RemoveAll(addon => addon.Identifier == MarkerId);
        return version;
    }

    /// <summary>
    /// Server side: check the fork version of a connecting client and remove the marker from its addon list.
    /// </summary>
    /// <param name="clientAddonData">The addon list from the client's login packet.</param>
    /// <param name="rejectMessage">The message for the client if the versions differ; otherwise null.</param>
    /// <returns>True if the client runs the same fork build as the server.</returns>
    public static bool CheckClient(List<AddonData> clientAddonData, out string rejectMessage) {
        var clientVersion = RemoveMarker(clientAddonData);

        if (clientVersion == Version.ForkVersion) {
            rejectMessage = null;
            return true;
        }

        rejectMessage = MismatchMessage(Version.ForkVersion, clientVersion);
        return false;
    }

    /// <summary>
    /// The message shown when host and player run different builds.
    /// </summary>
    /// <param name="hostVersion">The fork version of the host, or null if it is unknown (older build).</param>
    /// <param name="playerVersion">The fork version of the joining player, or null if it is unknown.</param>
    public static string MismatchMessage(string hostVersion, string playerVersion) {
        return $"{MessagePrefix} у хоста ({Describe(hostVersion)}) отличается от твоей ({Describe(playerVersion)}). " +
               "Обновите HKMP.dll у обоих.";
    }

    /// <summary>
    /// Whether the given rejection message from a server is a version mismatch message of this fork.
    /// </summary>
    public static bool IsMismatchMessage(string message) {
        return message != null && message.StartsWith(MessagePrefix);
    }

    private static string Describe(string forkVersion) {
        return string.IsNullOrEmpty(forkVersion)
            ? "старая сборка без номера"
            : $"{Version.String}-{forkVersion}";
    }
}
