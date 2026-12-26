# HKMP Steam P2P fork: changes

This is an unofficial fork of [HKMP](https://github.com/Extremelyd1/HKMP) by Extremelyd1 and contributors,
based on HKMP v3.0.0 (master). It is distributed under the same license, the
[GNU LGPL 2.1](LICENSE). All original copyright notices are kept; files changed or added in this fork carry a
notice in their first line.

Changes made in 2026-12:

## Steam P2P networking
- New address format `steam:<SteamID64>`: players connect through Steam (NAT traversal and relay), no port
  forwarding or public IP needed. UDP addresses keep working as before.
- Uses the legacy `ISteamNetworking` API (`SendP2PPacket`), because Hollow Knight 1.5.78 ships an old
  Steamworks.NET without `SteamNetworkingMessages`.
- The raw transport is abstracted (`IServerChannel`, `ClientDatagramTransport`, `PeerId`), so the server listens on
  UDP and Steam at the same time and DTLS runs on top of either.
- DTLS handshake timeout of 30 s for Steam (relay setup can take several seconds).
- When hosting, the host's Steam address is copied to the clipboard.
- Ban command accepts `steam:<id>` addresses.

## Bug fix: concurrent DTLS handshakes
- Upstream `DtlsServer` accepted one handshake at a time with a shared transport, so two clients connecting at the
  same moment (e.g. the host's own client and a remote player) corrupted each other's handshake
  (`decrypt_error(51)`). Each peer now gets its own transport, TLS server and thread; key and certificate are
  loaded once.

## Co-op features (server settings, also in the in-game menu)
- **Enemy Scaling** / **Enemy Scaling Strength**: with N players standing in the scene, enemy effective HP is
  multiplied by N^1.5 and enemy damage to players by N^0.5 (Lanchester's square law: equal odds compared to solo).
  HP is scaled by dividing incoming damage, so boss phase thresholds stay at the same relative point.
- **Last Hitter Aggro**: enemies simulated by the scene host target the player that hit them last.
- **Spectate On Boss Death**: a player who dies during a boss fight while a teammate is standing becomes an
  invisible spectator following the teammate; revived with half health when the boss is defeated, or dies normally
  when everyone is down.

## Other
- Russian translation of the HKMP settings menus when the game language is Russian.

## Building
Game and Modding API binaries are not included and must not be committed. Copy
`HKMP/LocalBuildProperties_example.props` to `HKMP/LocalBuildProperties.props` and point `References` to the
`hollow_knight_Data/Managed` folder of Hollow Knight 1.5.78 (Steam beta branch `1.5.78.11833`) with the Modding API
installed.

## Custom Knight integration

- `Game/Client/Skin/CustomKnightBridge.cs` (new): optional reflection bridge to Custom Knight (MIT, PrashantMohta); HKMP works without it.
- `SkinManager`: when Custom Knight is present, its skins are synced by name (network ID = FNV-1a hash of the skin folder name, 1..255; default skin = 0) and their Knight/Sprint textures are loaded on demand for remote players. Custom Knight alone skins the local knight.
- `ModMenu`: the client skin option lists Custom Knight skins and switches them; skin changes from Custom Knight's own menu are sent to the server.

## Arena teleport

- `Game/Client/ArenaTeleportManager.cs` (new): when a synced Battle Gate closes, a player outside the arena (the side without living enemies) is moved to a teammate inside. Setting `ArenaTeleport`.

## Steam lobbies

- `Networking/Steam/SteamLobby.cs` (new): the host creates a friends-only Steam lobby (with lobby data `hkmp_host` and rich presence `connect`) when hosting over Steam P2P, and leaves it when the server stops. Joining through the friends list, an invite or `+connect_lobby` on the command line enters the lobby, reads the host's SteamID, leaves the lobby and connects to `steam:<id>`.
- `UiManager`/`ConnectInterface`: Steam join requests open the multiplayer menu and connect (kept pending while in-game); the port may be empty for `steam:` addresses.
- `ModMenu`: "Invite Steam Friends" button opens the Steam overlay invite dialog.
- Also fixed: a destroyed host object no longer aborts scene host initialization (`Entity.InitializeHost`, per-entity try/catch in `EntityManager`); the Custom Knight skin is sent 2 s after connecting.

## Fixes from the 13.12 co-op session logs
- Scene host transfer: `Entity.MakeHost` no longer throws when the host object was already destroyed
  (killed enemy, removed CameraLockArea); `EntityManager.BecomeSceneHost` isolates per-entity failures, so one
  broken entity no longer leaves the rest of the scene frozen for the new scene host.
- Very frequent entity/save/collider messages moved from Info to Debug (ModLogs were ~22 MB per session and
  every line costs a stack walk plus a file write on the main thread).
- Server diagnostics: client timeouts now log which timer fired, and packet handling that takes over 1 s is
  logged as a warning (to track the simultaneous timeout of all clients seen after a server restart).
- `Entity.MakeHost`: if a game action throws while re-entering the snapshot FSM state (seen with DistanceFly on
  Aspid Hunter), the warning is logged, the state's full action list is always restored and the remaining FSMs are
  still restored. Before, the state kept only its continuous actions and the enemy stayed stuck for the new host.

## Per-player effect skins (Custom Knight)
- Effects of other players (slashes, dashes, spells, crystal dash, focus, stun, ...) are cloned from the local
  knight, which Custom Knight skins with the local skin. `EffectSkinner` reads Custom Knight's
  `SkinManager.Skinables` (file name, current/default texture, materials) and, after each `Object.Instantiate`
  in `Animation/Effects`, overrides `_MainTex` of every renderer whose material/texture Custom Knight skins with
  that player's file (e.g. VS.png), through a MaterialPropertyBlock. Shared materials and the local knight are
  untouched.
- Fallback order per file: the player's skin, Custom Knight's Default skin, the vanilla texture. Players with
  the default skin or a skin not installed locally get vanilla effects instead of the local skin.
- `EffectSkinTracker` re-applies the override when a tk2d animation switches a renderer to another material.
- Pooled (`Spawn`) effects and objects that were not instantiated for the effect keep the local look.

## Save fix: other players' progress no longer wiped (full synchronisation)
- Upstream bug: `ModServerManager.OnSaveLocal` wrote the in-memory `ServerSaveData` into the `modded.json` of
  every slot the host saved, hosted or not. Loading the co-op slot without hosting and saving (bench, quit to
  menu) wrote an empty player list and erased the stored progress of every client; saving another slot after
  hosting copied the hosted world's players into it. This erased a client's progress on 2026-12-09.
- Now the player data is bound to a save slot (`GameManager.profileID`): the hosted slot gets the live server
  data (also after the server stops, e.g. on quit to menu), a slot that was only loaded keeps the data it was
  loaded with, and hosting a slot imports stored players only from that same slot. A new game
  (`ModHooks.NewGameHook`) starts without stored players.

## Effect skins: no white box around spells; lighter scaling for regular enemies
- `EffectSkinner` no longer touches `SpriteRenderer`s and matches renderers by the texture their material draws
  instead of by Custom Knight's material list. Overriding `_MainTex` on sprite renderers (shared generic sprite
  material) drew a wrong atlas over the sprite quad: a white area around remote players' spells that faded out.
  Every skinned effect kind is logged once (`Skinned effect ...`).
- Enemy scaling: bosses keep HP × N^(1.5·s); regular enemies now get HP × N^(0.5·s) (×1.41 for two players
  instead of ×2.83), so a 2-hit enemy takes 3 hits instead of 5-6. `CoopSpectatorManager.IsBossEnemy` is reused
  for the boss check (boss entity types, Hall of Gods statue, Godhome boss scene, or >= 200 HP).
- Follow-up fix: the Modding API calls `OnLoadLocal` inside `GameManager.LoadGame` *before* `profileID` is set to
  the loaded slot, so the slot check above saw the previous slot (0) and hosting started with no stored players
  ("Hosting save slot 1 with 0 stored players"), which again handed clients a new game. The slot is now taken
  from hooks on `GameManager.LoadGame` and `GameManager.SaveGame(int, Action<bool>)`; loading logs
  `Loaded save slot N with M stored players`.

## Dream deaths spectate, wider arena detection, /tp to a teammate
- Spectating on death now also works in dream boss fights (Failed Champion, Soul Tyrant, ...) and Godhome: a
  normal death there woke the player up and threw them out while the teammate kept fighting. When nobody is
  left standing the normal (dream) death happens.
- Arena teleport: enemies up to 120 units from the door count for deciding the arena side (was 40, too small
  for wide boss arenas such as Soul Master's) and the window is 15 s (was 6). Each decision is logged.
- New chat command `/tp [name]` (aliases `/тп`, `/teleport`): the server (`TeleportCommand`) replies privately
  with the scene and position of the teammate (a control-character prefixed chat message the client hides). In
  the same scene the knight is moved to the teammate's avatar; in another scene it travels there with the Dream
  Gate entry (dreamGateX/Y temporarily set to the target and restored on arrival), then snaps to the avatar.
  Not from or into dreams, Godhome and cutscenes, and not while spectating.
- Last hitter aggro: an enemy now stays on its target for at least 2.5 s while that target keeps hitting it
  (`AggroLock`). Before, it switched on every hit; with both players hitting, Soul Master flipped target ~10
  times in two seconds, and since bosses pick their target at the start of an attack, they seemed to ignore
  whoever was hitting them. Switches log how many FSM variables were redirected, and the first switch per enemy
  logs which FSM variables track the player.

## Disconnects: packet reassembly fixed; black screen after /tp
- Root cause of the repeated timeouts (and of the host's own client timing out, which ended the session):
  packets over 1200 bytes (e.g. entity data when entering a room with many enemies) are sent as several
  datagrams and reassembled from a leftover buffer. `NetServer` used ONE leftover buffer for all clients, so
  chunks of different clients were glued together; and over an unreliable transport (Steam P2P) a lost chunk
  glued the next datagrams to an incomplete packet. Either way the stream desynchronised, every following
  packet failed to parse, nothing reset the heartbeat, and the connection timed out.
  - The leftover buffer is now per client (`NetServerClient.LeftoverData`).
  - `PacketManager.HandleReceivedData` continues an incomplete packet only with a datagram of exactly the size
    of its next chunk (`SplitChunkSize`), otherwise the incomplete packet is dropped and the datagram is parsed
    on its own, so a lost chunk costs one packet instead of the connection.
  - Heartbeat timeout raised from 5 s to 10 s (`UdpUpdateManager.ConnectionTimeout`) to ride out short stalls.
- `/tp` into another room: the Dream Gate entry does not fade the camera back in, so the screen stayed black
  until the next transition. The camera is now faded in on arrival.

## Thread-safe saving of player data; small fixes from the 20.12 session
- The host's save (`ModServerManager.OnSaveLocal`, game thread) enumerated `ServerSaveData` while the server
  thread stored a client's save update into it: `InvalidOperationException: Collection was modified`, and the
  HKMP part of that save was skipped. `ServerSaveData` now has a `Lock`; save updates, the Steel Soul wipe and
  `GetCurrentSaveData` take it, and the save file is written from `Snapshot()`. Hosting also copies the loaded
  player data instead of sharing the dictionary with it.
- `RotationComponent` skips destroyed objects (NullReferenceException with despawning Colosseum enemies).
- Every modified upstream file carries a modification notice (LGPL-2.1 section 2a).

## Sprite effects get the player's skin; save backups before hosting; stuck arena doors
- Effect skins: sprite based effects (`SpriteRenderer`) were skipped since the "white box" fix, so those effects of
  remote players showed the local player's Custom Knight skin. Custom Knight skins them by swapping sprites, so
  `EffectSkinner.SkinSpriteRenderer` now swaps the sprite for the same region of the player's skin texture
  (cached per sprite and skin; animated sprites are re-skinned when they change). Effects whose texture is not
  skinned by Custom Knight are logged once (`Effect '...' draws texture '...' which Custom Knight does not skin`)
  to find the remaining ones.
- Before hosting, `userN.dat` and `userN.modded.json` are copied to `<save folder>/HKMP_Backups/slotN/<time>/`,
  keeping the newest 10 (`ModServerManager.BackupSaveSlot`).
- Stuck arena doors: if the scene host dies or leaves during an arena fight, the new host's arena controller may
  already consider the battle finished and never open the doors (soft lock at Isma's Tear). The scene host now
  opens "Battle Gate" doors that are closed in an arena whose "Battle Scene" flag is set, with no living enemy
  for 5 s, if it became host by transfer or saw that door open before (so permanently locked doors are left
  alone); if the door's FSM does not react within 3 s, the door is deactivated. Not in the Colosseum.

## Geo transfer (/geo) and teammates on the map / screen-edge arrows
- `/geo <amount|all> [name]` (aliases `/гео`, `/pay`; the name is optional with one other player) is a client
  command (`Game/Client/GeoTransferManager.cs`). It checks the geo in `PlayerData`, deducts it with
  `HeroController.TakeGeo` and sends the internal server command `/hkmp_geo <transferId> <amount> [name]`
  (`Game/Command/Server/GeoTransferCommand.cs`). The server forwards the geo to the recipient and confirms to the
  sender, or tells the sender to refund (recipient not found / not in game / bad amount), with private chat
  messages prefixed by `\u0001HKMP_GEO|` that the client hides. Transfer ids are deduplicated on the server, the
  recipient and the sender, so a duplicated message never adds geo twice. The recipient gets the geo with
  `HeroController.AddGeo` (counter animation) and a chat note. No answer within 30 s while connected means the
  server did not handle it: the geo is refunded. On a disconnect with an unanswered transfer nothing is refunded
  (it may have been delivered) and the player is told. A host without the command broadcasts the request as
  normal chat; the sender recognises it, hides it and refunds.
- New server setting `TeammateMapIcons` (default on, alias `teammatemap`/`coopmap`): map icons of all players
  are always broadcast and shown, without Wayward Compass. Before, the defaults (`AlwaysShowMapIcons` off,
  `OnlyBroadcastMapIconWithWaywardCompass` on) only showed a player when *that* player wore the compass.
  Icons of other players are tinted light blue to tell them from the own compass icon.
- `TeammateArrowManager`: small semi-transparent arrows at the screen edge pointing to teammates in other rooms,
  with the name and a hint (рядом / недалеко / далеко). The direction comes from the teammate's map position
  relative to the local map position (`MapManager.LocalMapPosition`, computed like `GameMap.PositionCompass`);
  the distance hint converts map units to world units with the size of the current room. Hidden for players in
  the local scene, during transitions, pauses and cutscenes. Client setting `ShowTeammateArrows` (default on,
  in the client settings menu).

## Spectating in the Colosseum of Fools
- Dying in a trial (`Room_Colosseum_Bronze/Silver/Gold`) while a teammate is still standing now spectates until
  the trial ends. Before, the spectate check needed an alive boss, which is never there between waves
  ("alive boss: none"), so the player was thrown out of the trial. In the trial scenes the condition is now
  "trial not finished yet" (`CoopSpectatorManager`, Colosseum region); boss fights are unchanged.
- End of the trial is detected from the Colosseum manager FSMs (state names read from the scene data):
  `Battle Control` entering `Final Reset` (it sends WAVES COMPLETED there), `Manager` entering
  `Reward Antic`/`Reward Cheer`/`Give Geo`, `Geo Pool` entering its reward states (`Give`, `Achieve Check`,
  `Open Gates`, ...), `Battle Control` returning to `Idle` after a wave, or the trial's completion bool
  (`colosseumBronzeCompleted`, ...) turning true. FSMs of registered entities are read from the entity's FSM
  snapshot, which mirrors the scene host's FSM on every client (the local client copies are disabled); other
  FSMs with these names are read directly. If no such FSM is found, the trial counts as finished after 30 s
  without a living enemy. Every state change of these FSMs is logged ("Colosseum FSM '...' state: A -> B").
- On the detected end the spectator is revived with half health at the teammate's position, before the reward
  sequence, so geo, the completion bool and the gates work normally. If the teammate falls too, the original
  `HeroController.Die` coroutine runs (normal Colosseum death, respawn outside the arena). If the teammate is
  gone without having fallen (walked out or disconnected), the spectator is revived.
- Avatars of remote players that went down in a trial are shown again only when the trial is detected as
  finished (before, they reappeared in every pause between waves).

## Fork build number and version check; CI build for the fork
- `Version.cs`: `Version.String` stays `3.0.0` (upstream base). New `Version.ForkBuild` (currently `"12"`) is the
  **single constant to bump** for every release whose DLL must match between players; it yields
  `Version.ForkVersion` = `p2p.12` and `Version.Full` = `3.0.0-p2p.12` (shown by the Modding API in the main menu,
  in the log, on the HKMP connect screen and in the Steam rich presence status).
- `Networking/ForkVersionCheck.cs` (new): the fork version travels as a marker entry `HKMP-SteamP2P` in the addon
  list of the login packets, so the wire format of upstream HKMP and of older fork builds is unchanged:
  - `ClientConnectionManager` appends the marker to `ClientInfo`; `ServerManager.OnConnectionRequest` removes it
    before the addon checks and rejects a missing or different version with
    "Версия мода у хоста (3.0.0-p2p.12) отличается от твоей (…). Обновите HKMP.dll у обоих." (older fork
    clients display this message as is).
  - The server also adds its marker to the invalid-addons reply. A reply without it means the host runs upstream
    HKMP or an older fork build (it rejected the unknown marker addon); the client then shows the same message
    with "старая сборка без номера" for the host instead of "Invalid addons" and hides the marker from the
    addon list in chat. Version rejections are also written to chat (the connect screen text hides after 10 s).
- `SteamLobby`: the host lobby carries `hkmp_version` = `Version.ForkVersion`. Joining a friend's lobby with a
  different version does not connect (the host would reject it anyway); `UiManager` writes the message to chat
  and, from the main menu, opens the multiplayer menu with the message. Lobbies without the key (older hosts) are
  joined as before and the login check reports the mismatch.
- `.github/workflows/fork-build.yml` (new): builds HKMP and HKMPServer on GitHub Actions. References come from
  `BadMagic100/setup-hk` (vanilla 1.5.78 Managed folder from files.hk-modding.org + Modding API v77 from
  hk-modding/modlinks), passed as `-p:References=…`; local builds keep using `LocalBuildProperties.props`. A step
  fails with a list of missing assemblies if the downloaded set lacks any. Artifacts are named after
  `Version.Full`. No game binaries are committed. Upstream `dotnet.yml` now only runs in `Extremelyd1/HKMP`
  (its encrypted dependency secret does not exist in forks).

## Skin file transfer (skins stage 2)
- A player now sees a teammate's skin even without that skin folder: the skin files are sent over the network
  through the server and cached on disk. Skins are identified by the SHA-256 of their files, not by a local folder
  index or name, so "same ID, different skin" cannot happen for transferred skins.
- Capability handshake, so peers with an older DLL never receive data they cannot parse: the client sets the new
  flag `PlayerSettingUpdateType.SkinTransfer` (no payload; older servers ignore unknown flag bits) in a player
  setting update after connecting (retried up to 5 times); a supporting server answers with the same flag in a
  self player setting update. Only then are skin transfer packets exchanged in either direction.
- New update packet ID `SkinTransfer` in both directions (`ClientUpdatePacketId` = 19, `ServerUpdatePacketId` = 15;
  `ServerUpdatePacketId` now has 16 values, a 17th would widen its ID flag on the wire from ushort to uint).
  Payload: `PacketDataCollection<SkinTransferMessage>` (`Networking/Packet/Data/SkinTransferMessage.cs`, new) with
  the message types:
  - `Announce` (reliable): player ID (server to client), revision, network skin ID, skin name, file list
    (name, size, SHA-256). Empty list = default skin.
  - `Request` (unreliable): file hash, first block, count (1 KB blocks).
  - `Block` (unreliable): file hash, file size, block index, data.
  - `Unavailable` (reliable): the file cannot be provided.
- Flow: the client announces its skin when the server confirmed support and whenever its skin changes (Custom
  Knight skin or HKMP skin ID, checked every second). The server (`Game/Server/SkinTransferServer.cs`, new, no
  Unity code, also in the standalone server) stores the latest announcement per player, re-stamps it with a
  server-wide revision and relays it to all other supporting clients (and to clients that connect later).
  A receiving client (`Game/Client/Skin/SkinTransferClient.cs`, new) uses, per file: the cache
  (`Mods/HKMP/SkinCache/<sha256>.png`), or an installed Custom Knight skin of the same name whose file has the same
  hash (copied into the cache; if all files match, the installed skin is used as before), or downloads it. Downloads
  request blocks from the server (window of 32 blocks, re-requested after 2 s, failed after 45 s without progress).
  The server pulls a file it does not have from a client that announced it (one file per owner at a time, failover
  to another owner), keeps it in memory by hash (256 MB LRU) and streams blocks to waiting clients while they arrive.
- Rate limit: at most 4 blocks per update packet (`SkinTransferMessage.MaxBlocksPerPacket`), ~240 KB/s per
  connection at the normal send rate and less when HKMP's congestion control lowers the send rate; blocks are added
  by a 15 ms pump, so gameplay data is never delayed by queued blocks.
- Files sent: `Knight.png`, `Sprint.png` (first), then the effect textures Custom Knight skins (its runtime skinable
  list, without HUD/inventory/companion files), smallest first, up to 32 MB per skin and 48 files. HKMP skins
  (without Custom Knight) send `Knight.png`/`Sprint.png` of the skin folder. Every file must be a PNG.
- Applying: as soon as the body files are cached, their textures are loaded and the player shows the body
  (`SkinManager.UpdatePlayerSkin(playerObject, skinId, playerId)` asks `NetworkSkinResolver`; missing body textures
  fall back to vanilla). When all files are cached, `EffectSkinner` gets the skin key `net:<manifest hash>` for the
  player object and reads effect textures through `EffectSkinner.NetworkSkinFile` (effect skinning still requires
  Custom Knight on the receiving side, as before). The network skin is only used while the announced network skin
  ID equals the player's current skin ID.
- Safety: file names must be plain `*.png` names (no paths), cache files are named by hash only, sizes and counts are
  checked, data is verified against the SHA-256 and the PNG signature before it is written (temp file + rename)
  and again when read from the cache. The cache is pruned to 384 MB (least recently used) when it exceeds 512 MB.
- Chat (Russian): start of a download over 512 KB, completion and failure. Log: announcements, start/end of every
  file transfer with size, time and speed.
- Client setting `SkinTransfer` in the HKMP mod settings file (default on) disables sending and receiving.
- Changed: `ClientManager`, `ServerManager`, `PlayerManager`, `SkinManager`, `SkinLoader` (records skin folders),
  `EffectSkinner`, `ModSettings`, `ClientUpdateManager`/`ServerUpdateManager` (`AddSkinTransferMessage`,
  `AddSkinTransferCapability`), packet ID enums and `ClientUpdatePacket`/`ServerUpdatePacket`,
  `PlayerSettingUpdate` (enum value). New: `Game/SkinTransfer/SkinTransferShared.cs` (hashing, validation,
  block download and upload queue shared by client and server).

## In-game update button
- HKMP menu → "Check For Update" (`ModUpdater`): reads `latest.json` from the fork's `updates` branch
  (`raw.githubusercontent.com/sysHashira/SteamP2P/updates/`), compares its `build` with `Version.ForkBuild`, and if
  newer downloads `HKMP.dll` with progress shown in the button description, checks size and SHA-256, and puts it
  in place: the running DLL is renamed to `HKMP.dll.old` (deleted on the next start); if Windows refuses, the new
  file is kept as `HKMP.dll.new` and a hidden script moves it in place after the game exits. Restart required.
- `tools/publish-update.ps1` builds and force-pushes a single commit with `HKMP.dll`, `latest.json` and a README to
  the `updates` branch; it refuses a build number that is not newer than the published one.
- Raw branch files are cached by GitHub's CDN for minutes, so the updater first resolves the branch to its commit
  through the GitHub API and downloads `latest.json` and `HKMP.dll` from that commit (falls back to the branch).
- Fork build bumped to 14.

## Skin transfer: announcements lost on connect
- `PacketManager` now looks up client update packet handlers on the Unity main thread, right before
  invoking them. The handlers are registered there by the connect event, which is queued before any later
  packet. Before, the lookup ran on the network thread, so the packet that followed the server info
  (the `PlayerSetting` and `SkinTransfer` data, including the skin announcements of players already on the
  server) was dropped with "There is no client update packet handler registered". A guest then never got the
  host's skin and drew the host's effects with the default textures.
- The "does not fit in the skin size limit" warning is logged once per file instead of on every local skin
  check (thousands of lines per session).
## Colosseum of Fools: revive after a number of waves
- A player who goes down in a trial while a teammate is still standing (see "Spectating in the Colosseum of
  Fools") now comes back into the running trial after a number of waves, counted from the wave in which they went
  down: Trial of the Warrior (`Room_Colosseum_Bronze`) 2, Trial of the Conqueror (`Room_Colosseum_Silver`) 5,
  Trial of the Fool (`Room_Colosseum_Gold`) 7. Dying in wave k means the revive happens when wave k+N starts.
  The player reappears at the spectated teammate's position with half health and 2 s of invulnerability (the
  game's own `HeroController.Invulnerable` with blinking). Chat: "Возрождение через N волн" when going down and
  whenever the count changes, "Вы возрождены!" on the revive.
- Waves are counted from the `Battle Control` FSM of the Colosseum manager: every state `Wave N` whose number N is
  higher than the last one seen counts as a new wave (`Wave 24 Loop`, pauses such as `w23 Pause`, `Reset 1`,
  `Arena ...`, `GC ...` do not count; a state skipped by the network sync does not stop the counting). The state is
  read from the entity FSM snapshot, which mirrors the scene host's FSM on every client, so the downed player and
  the teammates count the same waves and no network message is needed (state names confirmed in a Trial of the
  Fool log: `Wave 1` … `Wave 50`, then `Lancer Battle`, `Final Reset`).
- Teammates remember the wave count when a remote player's death packet arrives and show that player's avatar
  again (and count them as standing for enemy scaling, aggro and arena teleport) when the same number of waves has
  started; chat: "<имя> возвращается в бой".
- Unchanged: if the trial is won first, the spectator is revived at the end as before; if nobody is left standing,
  the trial fails with the normal death. Final phases that are not `Wave N` states (e.g. `Lancer Battle`) do not
  count. Counters are reset on scene change, disconnect, a real death and every revive; dying again after a
  revive starts a new count. Boss fight spectating is not affected. Each wave start and revive is logged
  ("Colosseum trial ...: wave N started", "... revived after N waves").
## Error fixes from the 20.12 session logs (save updates, entity FSMs, disconnects)
- Save updates: applying a received persistent bool/int to the current scene (`SaveChanges.ApplyPersistentValueSaveChange`)
  uses `SetStateSafe`, which temporarily disables `AudioPlayRandom` actions whose target object variable is unset
  and catches any exception from entering the state (e.g. "Collapser Small" in Deepnest_Spider_Town threw a
  NullReferenceException in `AudioPlayRandom.DoPlayRandomClip`). `SaveManager` also guards the call; the save data
  itself is stored before the scene change is applied.
- Save encoding: "Death Respawn Marker Hegemol" (the only respawn marker in the game data that was missing) is
  appended to `string-data.json`; existing string indices are unchanged. `SaveManager.CheckSendSaveUpdate` now skips
  a single value that cannot be encoded instead of throwing out of the PlayerData update loop.
- Entity host FSM data: when an FSM has no active state (finished/stopped), no state index is sent anymore
  (previously `Array.IndexOf` returned -1 and was sent as 255). The receiver logs 255 from older clients at debug.
- Entity FSM actions: `SetFsmBool`, `SetFsmInt` and `SetVelocity2d` handle `data == null` (client entity
  initialization, `EntityInitializer.InitializeFsm`) by using the action's own values; `SetScale` skips a destroyed
  target; `AudioPlayerOneShot` falls back to the FSM owner when the spawn point variable is unset.
- Client entities: the `Crawler` component is removed from client objects together with their `Rigidbody2D`
  (it threw in `Start` and in its recoil callback). `CameraLockArea.OnTriggerEnter2D` is skipped while the area's
  Start coroutine has not yet assigned its camera references (networked lock areas enabled while the hero is inside).
- "could not update active, because client object is null" is logged at debug (late update for a destroyed object).
- Server: `ProcessPlayerDisconnect` removed the player from the mapping before `HandlePlayerLeaveScene`, so the
  leave-scene handling (including scene host transfer to remaining players) never ran on disconnect. The removal now
  happens at the end of `HandlePlayerLeaveScene` only.


## Packets over 1200 bytes were always lost over Steam P2P (skin files, crowded rooms)
- Packets over 1200 bytes were split into chunks of 1200 bytes, but DTLS makes such a chunk ~1237 bytes. Steam P2P
  limits unreliable datagrams to 1200 bytes, so `SteamNative.Send` sent the full chunks reliably and the shorter last
  chunk unreliably. The chunks arrived out of order and the packet was dropped, every time. For the skin transfer
  this meant that no file over 1 KB arrived, so guests saw the host's spells with the vanilla textures. Large
  gameplay packets were affected as well. `PacketManager.SplitChunkSize` is now 1100.
- Skin transfer: at most 2 blocks per packet (~120 KB/s), a stalled file is tried up to 3 times, and every effect is
  shown as soon as its own file has arrived instead of after the whole skin.

## Void Heart cost 5 notches for guests
- `charmCost_*` is not part of the synchronised save data. A guest gets a fresh `PlayerData` filled with the server's
  values, so Void Heart kept the default cost of 5 (and Carefree Melody 2 instead of 3). `SaveChanges.UpdateCharmCosts`
  derives both costs from `royalCharmState` and `grimmChildLevel` when joining and when one of them changes, and
  recalculates the used notches. The save data mapping and the network format are unchanged.
- Added the respawn marker names "Respawn Trigger" (Godhome waterways), "Respawn Marker" and "Death Respawn Trigger (1)" to the end of `string-data.json`; without it the
  respawn point was not saved on the server.
