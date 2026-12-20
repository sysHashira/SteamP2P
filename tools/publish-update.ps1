# Part of the HKMP Steam P2P fork (2026-12), licensed under LGPL-2.1 like HKMP. See FORK_CHANGES.md.
#
# Publishes the built HKMP.dll for the in-game "Check For Update" button (HKMP/Game/Client/ModUpdater.cs).
# The branch "updates" of the fork always holds exactly one commit with:
#   HKMP.dll     the latest build
#   latest.json  {"build": N, "version": "...", "size": ..., "sha256": "..."}
# The build number is ForkBuild in HKMP/Version.cs: bump it before publishing, otherwise clients will not update.
#
# Usage (from the repository root):  powershell -ExecutionPolicy Bypass -File tools\publish-update.ps1 [-NoBuild] [-Force]
param(
    [string]$Remote = "fork",
    [string]$Branch = "updates",
    [switch]$NoBuild,
    # Republish the same build number (e.g. to fix a broken publish)
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if (-not $NoBuild) {
    dotnet build (Join-Path $root "HKMP") -c Release | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}

$dll = Join-Path $root "HKMP\bin\Release\net472\HKMP.dll"
if (-not (Test-Path $dll)) { throw "HKMP.dll not found at $dll" }

$versionFile = Get-Content (Join-Path $root "HKMP\Version.cs") -Raw
$base = [regex]::Match($versionFile, 'String = "([^"]+)"').Groups[1].Value
$build = [int][regex]::Match($versionFile, 'ForkBuild = "(\d+)"').Groups[1].Value
$version = "$base-p2p.$build"

$bytes = [IO.File]::ReadAllBytes($dll)
$sha = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace("-", "").ToLower()

# Refuse to publish a build number that is not newer than the published one
$remoteUrl = git -C $root remote get-url $Remote
if ($remoteUrl -match 'github\.com[/:]([^/]+)/([^/.]+)') {
    $repo = "$($Matches[1])/$($Matches[2])"
    try {
        # Raw branch files are cached by GitHub's CDN, so read the manifest of the branch's current commit
        $commit = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/commits/$Branch" -UseBasicParsing `
            -Headers @{ Accept = "application/vnd.github.sha"; "User-Agent" = "HKMP-publish" }
        $published = Invoke-RestMethod -Uri "https://raw.githubusercontent.com/$repo/$($commit.Trim())/latest.json" -UseBasicParsing
        if ($published.build -ge $build -and -not $Force) {
            throw "Published build $($published.build) is not older than local build ${build}: bump ForkBuild in HKMP/Version.cs"
        }
    } catch [System.Net.WebException] {
        Write-Host "No published update yet ($($_.Exception.Message))"
    }
}

$work = Join-Path ([IO.Path]::GetTempPath()) "hkmp-updates-$build"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null

Copy-Item $dll (Join-Path $work "HKMP.dll")
[ordered]@{ build = $build; version = $version; size = $bytes.Length; sha256 = $sha } |
    ConvertTo-Json | Set-Content (Join-Path $work "latest.json") -Encoding ascii
@"
# HKMP Steam P2P fork: latest build

This branch only holds the latest HKMP.dll of the fork ($version) for the in-game
"Check For Update" button. Sources: branch steam-p2p. License: LGPL-2.1.
"@ | Set-Content (Join-Path $work "README.md") -Encoding utf8

$name = git -C $root config user.name
$email = git -C $root config user.email

git -C $work init -q -b $Branch
git -C $work config user.name $name
git -C $work config user.email $email
# Use the same credential helper as the source repository (it may be set only there)
$helper = git -C $root config credential.helper
if ($helper) { git -C $work config credential.helper $helper }
git -C $work add -A
git -C $work commit -q -m "HKMP $version"
git -C $work remote add origin $remoteUrl
git -C $work push -f origin "${Branch}:${Branch}"
if ($LASTEXITCODE -ne 0) { throw "Push failed" }

Remove-Item $work -Recurse -Force
Write-Host "Published $version ($($bytes.Length) bytes, sha256 $sha) to $Remote/$Branch"
