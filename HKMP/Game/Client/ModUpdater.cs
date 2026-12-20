// Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Hkmp.Util;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;
using Logger = Hkmp.Logging.Logger;

namespace Hkmp.Game.Client;

/// <summary>
/// "Check for update" button in the mod menu: compares the fork build number with the one published on the fork's
/// "updates" branch on GitHub, downloads the newer HKMP.dll with progress, verifies its size and SHA-256 and puts
/// it in place of the running DLL. The new version is used from the next game start.
///
/// The published files are (branch "updates" of the fork repository):
///   latest.json  {"build": 13, "version": "3.0.0-p2p.13", "size": 123, "sha256": "..."}
///   HKMP.dll
/// </summary>
internal static class ModUpdater {
    /// <summary>
    /// Where the update files are published. Only this fixed location is used.
    /// </summary>
    private const string RawUrl = "https://raw.githubusercontent.com/sysHashira/SteamP2P/";

    /// <summary>
    /// GitHub API URL that returns the commit of the "updates" branch. Raw files of a branch are cached by GitHub's
    /// CDN for minutes (ignoring query strings), so the files are read from that exact commit instead.
    /// </summary>
    private const string BranchApiUrl = "https://api.github.com/repos/sysHashira/SteamP2P/commits/updates";

    /// <summary>
    /// The branch the update files are published on.
    /// </summary>
    private const string Branch = "updates";

    /// <summary>
    /// Largest DLL that is accepted.
    /// </summary>
    private const long MaxDllSize = 32L * 1024 * 1024;

    /// <summary>
    /// Whether a check or download is running.
    /// </summary>
    private static bool _busy;

    /// <summary>
    /// The build number of an update that was installed in this session (it runs after a restart), or 0.
    /// </summary>
    private static int _installedBuild;

    /// <summary>
    /// The fork build number of the running DLL.
    /// </summary>
    public static int CurrentBuild => int.TryParse(Version.ForkBuild, out var build) ? build : 0;

    /// <summary>
    /// Start a check, reporting progress and the result as text.
    /// </summary>
    public static void CheckForUpdate(Action<string> status) {
        if (_busy) {
            return;
        }

        if (_installedBuild > 0) {
            status($"Обновление p2p.{_installedBuild} уже загружено, перезапустите игру!");
            return;
        }

        MonoBehaviourUtil.Instance.StartCoroutine(CheckRoutine(status));
    }

    /// <summary>
    /// Remove the previous DLL left behind by an earlier update (it was renamed while it was loaded).
    /// </summary>
    public static void CleanUpOldFiles() {
        try {
            var target = GetDllPath();
            if (target != null && File.Exists(target + ".old")) {
                File.Delete(target + ".old");
            }
        } catch (Exception e) {
            Logger.Debug($"Could not remove old HKMP.dll: {e.Message}");
        }
    }

    private static IEnumerator CheckRoutine(Action<string> status) {
        _busy = true;
        try {
            status("Проверка обновлений...");

            // Resolve the branch to its current commit, so the manifest and the DLL come from the same, uncached
            // commit. If the API is unavailable (e.g. rate limit), fall back to the branch
            var reference = Branch;
            using (var commitRequest = UnityWebRequest.Get(BranchApiUrl)) {
                commitRequest.timeout = 20;
                commitRequest.SetRequestHeader("Accept", "application/vnd.github.sha");
                commitRequest.SetRequestHeader("User-Agent", "HKMP-SteamP2P-Updater");
                yield return commitRequest.SendWebRequest();

                var sha = commitRequest.result == UnityWebRequest.Result.Success
                    ? commitRequest.downloadHandler.text?.Trim()
                    : null;
                if (sha != null && sha.Length == 40) {
                    reference = sha;
                } else {
                    Logger.Info($"Could not resolve the update commit ({commitRequest.error}), using the branch");
                }
            }

            var baseUrl = $"{RawUrl}{reference}/";
            using var manifestRequest = UnityWebRequest.Get($"{baseUrl}latest.json");
            manifestRequest.timeout = 20;
            yield return manifestRequest.SendWebRequest();

            if (manifestRequest.result != UnityWebRequest.Result.Success) {
                Logger.Warn($"Update check failed: {manifestRequest.error}");
                status($"Не удалось проверить обновление: {manifestRequest.error}");
                yield break;
            }

            int build;
            string version;
            long size;
            string sha256;
            try {
                var manifest = JObject.Parse(manifestRequest.downloadHandler.text);
                build = manifest.Value<int>("build");
                version = manifest.Value<string>("version") ?? $"p2p.{build}";
                size = manifest.Value<long>("size");
                sha256 = (manifest.Value<string>("sha256") ?? "").ToLowerInvariant();
            } catch (Exception e) {
                Logger.Warn($"Update manifest could not be read: {e.Message}");
                status("Не удалось прочитать данные обновления");
                yield break;
            }

            Logger.Info($"Update check: installed build {CurrentBuild} ({Version.Full}), published build {build} ({version})");

            if (build <= CurrentBuild) {
                status($"У вас установлена актуальная версия ({Version.Full})");
                yield break;
            }

            if (size <= 0 || size > MaxDllSize || sha256.Length != 64) {
                status("Данные обновления повреждены, попробуйте позже");
                yield break;
            }

            using var dllRequest = UnityWebRequest.Get($"{baseUrl}HKMP.dll");
            dllRequest.timeout = 120;
            var operation = dllRequest.SendWebRequest();
            while (!operation.isDone) {
                status($"Загрузка {version}... {Mathf.FloorToInt(dllRequest.downloadProgress * 100f)}%");
                yield return null;
            }

            if (dllRequest.result != UnityWebRequest.Result.Success) {
                Logger.Warn($"Update download failed: {dllRequest.error}");
                status($"Ошибка загрузки: {dllRequest.error}");
                yield break;
            }

            var bytes = dllRequest.downloadHandler.data;
            if (bytes == null || bytes.Length != size || !string.Equals(Sha256(bytes), sha256)) {
                Logger.Warn($"Downloaded HKMP.dll does not match the manifest (size {bytes?.Length ?? 0}, expected {size})");
                status("Загруженный файл повреждён, обновление не установлено");
                yield break;
            }

            if (!Install(bytes, out var restartNeeded)) {
                status("Не удалось установить обновление, подробности в ModLog");
                yield break;
            }

            _installedBuild = build;
            Logger.Info($"Update {version} installed{(restartNeeded ? ", replaced when the game exits" : "")}");
            status("Обновление успешно, перезапустите игру!");
        } finally {
            _busy = false;
        }
    }

    /// <summary>
    /// Put the downloaded DLL in place of the running one. Windows usually allows renaming a loaded DLL, so the
    /// current file is renamed to HKMP.dll.old and the new one takes its name. If that is not allowed, the new file
    /// is stored as HKMP.dll.new and a small script replaces the DLL as soon as the game has exited.
    /// </summary>
    private static bool Install(byte[] bytes, out bool deferred) {
        deferred = false;

        var target = GetDllPath();
        if (target == null) {
            Logger.Error("Could not find the location of HKMP.dll");
            return false;
        }

        var newPath = target + ".new";
        var oldPath = target + ".old";
        try {
            File.WriteAllBytes(newPath, bytes);
        } catch (Exception e) {
            Logger.Error($"Could not write {newPath}: {e}");
            return false;
        }

        try {
            if (File.Exists(oldPath)) {
                File.Delete(oldPath);
            }

            File.Move(target, oldPath);
            try {
                File.Move(newPath, target);
                return true;
            } catch {
                // Put the original back, then fall back to replacing on exit
                File.Move(oldPath, target);
                throw;
            }
        } catch (Exception e) {
            Logger.Info($"HKMP.dll is locked ({e.GetType().Name}), replacing it when the game exits");
        }

        try {
            ScheduleReplaceOnExit(newPath, target);
            deferred = true;
            return true;
        } catch (Exception e) {
            Logger.Error($"Could not schedule the update: {e}");
            return false;
        }
    }

    /// <summary>
    /// Start a hidden script that waits for the game process to exit and then moves the new DLL into place.
    /// </summary>
    private static void ScheduleReplaceOnExit(string newPath, string target) {
        var pid = Process.GetCurrentProcess().Id;
        var script = Path.Combine(Path.GetTempPath(), "hkmp_update.cmd");
        File.WriteAllText(script,
            "@echo off\r\n" +
            ":wait\r\n" +
            $"tasklist /FI \"PID eq {pid}\" | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
            $"move /y \"{newPath}\" \"{target}\" >nul\r\n"
        );

        Process.Start(new ProcessStartInfo {
            FileName = "cmd.exe",
            Arguments = $"/c \"{script}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    /// <summary>
    /// The path of the running HKMP.dll.
    /// </summary>
    private static string GetDllPath() {
        var location = typeof(ModUpdater).Assembly.Location;
        if (!string.IsNullOrEmpty(location) && File.Exists(location)) {
            return location;
        }

        var fallback = Path.Combine(Path.Combine(Path.Combine(Application.dataPath, "Managed"), "Mods"), "HKMP");
        fallback = Path.Combine(fallback, "HKMP.dll");
        return File.Exists(fallback) ? fallback : null;
    }

    private static string Sha256(byte[] bytes) {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(bytes);
        var chars = new char[hash.Length * 2];
        for (var i = 0; i < hash.Length; i++) {
            var text = hash[i].ToString("x2");
            chars[i * 2] = text[0];
            chars[i * 2 + 1] = text[1];
        }

        return new string(chars);
    }
}
