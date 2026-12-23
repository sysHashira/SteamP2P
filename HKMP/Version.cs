// Modified 2026-12 in the HKMP Steam P2P fork (fork build number). See FORK_CHANGES.md.
namespace Hkmp;

/// <summary>
/// Static class that stores the version.
/// </summary>
internal static class Version {
    /// <summary>
    /// The upstream HKMP version this fork is based on, as a string.
    /// </summary>
    public const string String = "3.0.0";

    /// <summary>
    /// The build number of the Steam P2P fork. Bump this (and only this) whenever a release changes anything that
    /// both sides of a connection must agree on (packets, sync logic, settings), so that players with different
    /// HKMP.dll builds get a clear error on connect instead of strange desyncs.
    /// </summary>
    public const string ForkBuild = "16";

    /// <summary>
    /// The fork version that is exchanged on connect and published in the Steam lobby, e.g. "p2p.12".
    /// At most <see cref="Api.Addon.Addon.MaxVersionLength"/> (10) characters, because it travels in the addon list
    /// of the login packet.
    /// </summary>
    public const string ForkVersion = "p2p." + ForkBuild;

    /// <summary>
    /// The full version shown to players, e.g. "3.0.0-p2p.12".
    /// </summary>
    public const string Full = String + "-" + ForkVersion;
}
