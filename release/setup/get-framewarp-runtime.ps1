<#
.SYNOPSIS
  Gets NVIDIA's Frame Warp runtime (nvngx_latewarp.dll) from YOUR OWN Steam copy of THE FINALS (free to play)
  and puts it in your SPT install, for the FrameWarpSpt BepInEx plugin.

.DESCRIPTION
  - Double-click get-framewarp-runtime.cmd: no arguments needed. If DepotDownloader (the open-source Steam
    download tool) is missing, it asks once and installs it with winget.
  - If THE FINALS is already installed on this PC it copies the file from there: no download, no sign-in.
  - Otherwise downloads ONLY nvngx_latewarp.dll (about a few MB) through a file list. Sign-in is by QR code with the
    Steam mobile app: no password is typed, nothing is stored by this script.
  - Checks the Authenticode signature is valid and the signer is NVIDIA Corporation.
  - Prints version and SHA-256 and compares with the tested build (v310.7.0).
  - Finds your SPT folder (argument, common places, or asks you to paste it). It REFUSES a folder that looks
    like a live Battlestate install (BattlEye folder, Battlestate launcher).
  - Backs up an existing copy, then copies the DLL to <SPT>\EscapeFromTarkov_Data\Plugins\x86_64\.
  - -WhatIf shows everything it would do and changes nothing (no download, no copy).

.PARAMETER SptPath     Your SPT folder (the one with EscapeFromTarkov.exe and BepInEx).
.PARAMETER WorkDir     Where the download goes. Default: a "download" folder next to this script.
.PARAMETER DllPath     Use an nvngx_latewarp.dll you already have instead of downloading.
.PARAMETER AcceptUntestedVersion  Continue when the hash differs from the tested build (still needs a valid NVIDIA signature).
.PARAMETER WhatIf      Dry run.
#>
[CmdletBinding()]
param(
    [string]$SptPath,
    [string]$WorkDir,
    [string]$DllPath,
    [switch]$AcceptUntestedVersion,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'

# Tested build (hash prefix 4CD075C1, suffix A893D2).
$script:TestedSha256  = '4CD075C1602458F731480DB39C8C84965FB15C36E77C5ECC3304A6C199A893D2'
$script:TestedVersion = '310.7.0'
$script:FinalsAppId   = 2073850
$script:DllName       = 'nvngx_latewarp.dll'

function Find-DepotDownloader {
    $c = Get-Command DepotDownloader -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($c) { return $c.Source }
    $pk = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path $pk) {
        foreach ($d in Get-ChildItem $pk -Directory -Filter 'SteamRE.DepotDownloader*' -ErrorAction SilentlyContinue) {
            $e = Join-Path $d.FullName 'DepotDownloader.exe'
            if (Test-Path $e) { return $e }
        }
    }
    return $null
}

# Returns @{ Valid; Status; Signer; Subject; Reason }. Valid only if Authenticode says Valid AND the signer is NVIDIA Corporation.
function Test-NvidiaSignature([string]$Path) {
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    $subject = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '' }
    $isNv = $false
    if ($subject) { $isNv = ($subject -match '(^|,\s*)(CN|O)=NVIDIA Corporation(,|$)') }
    $reason = ''
    if ($sig.Status -ne 'Valid') { $reason = "signature status is $($sig.Status)" }
    elseif (-not $isNv) { $reason = "signer is not NVIDIA Corporation ($subject)" }
    [pscustomobject]@{ Valid = ($sig.Status -eq 'Valid' -and $isNv); Status = [string]$sig.Status; Subject = $subject; Reason = $reason }
}

# Decides whether a folder is a usable SPT install. Never touches the folder.
function Test-SptFolder([string]$Folder) {
    $r = [ordered]@{ Ok = $false; Reason = ''; Warnings = @() }
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder -PathType Container)) { $r.Reason = 'folder does not exist'; return [pscustomobject]$r }
    # Live-install markers first: refuse these no matter what else is there.
    $live = @('BattlEye', 'EscapeFromTarkov_BE.exe', 'BattlEye\BEClient_x64.dll', 'BsgLauncher.exe', 'BsgLauncher', 'Battlestate Games Launcher.exe', 'BattlestateGamesLauncher.exe', 'BSGLauncher.exe', 'BSG Launcher')
    foreach ($m in $live) {
        if (Test-Path -LiteralPath (Join-Path $Folder $m)) { $r.Reason = "looks like a LIVE Battlestate install ($m found). This tool is for offline SPT only and will not touch it."; return [pscustomobject]$r }
    }
    $leaf = Split-Path -Leaf (Resolve-Path -LiteralPath $Folder).Path
    if ($leaf -match '(?i)^battlestate' ) { $r.Reason = 'folder name looks like the Battlestate launcher install'; return [pscustomobject]$r }
    if (-not (Test-Path -LiteralPath (Join-Path $Folder 'EscapeFromTarkov.exe'))) { $r.Reason = 'EscapeFromTarkov.exe not found'; return [pscustomobject]$r }
    if (-not (Test-Path -LiteralPath (Join-Path $Folder 'BepInEx') -PathType Container)) { $r.Reason = 'BepInEx folder not found (is SPT installed and started once?)'; return [pscustomobject]$r }
    if (-not (Test-Path -LiteralPath (Join-Path $Folder 'EscapeFromTarkov_Data') -PathType Container)) { $r.Reason = 'EscapeFromTarkov_Data folder not found'; return [pscustomobject]$r }
    $spt = (Test-Path -LiteralPath (Join-Path $Folder 'SPT')) -or (Test-Path -LiteralPath (Join-Path $Folder 'SPT_Data')) -or (Test-Path -LiteralPath (Join-Path $Folder 'BepInEx\plugins\spt')) -or (Test-Path -LiteralPath (Join-Path $Folder 'user'))
    if (-not $spt) { $r.Warnings += 'no SPT markers found (SPT, SPT_Data, user, BepInEx\plugins\spt); make sure this really is your SPT folder' }
    # Positive proof that this is SPT: its own client files. Unzipping this package creates BepInEx, so that folder proves nothing.
    if (-not (Test-Path -LiteralPath (Join-Path $Folder 'BepInEx\plugins\spt\spt-core.dll') -PathType Leaf)) { $r.Reason = 'this is not an SPT install (BepInEx\plugins\spt\spt-core.dll not found). This tool is for offline SPT only.'; return [pscustomobject]$r }
    $r.Ok = $true
    [pscustomobject]$r
}

function Get-SptCandidates {
    $names = 'SPT', 'SPT-AKI', 'SPT-3.11', 'SPTarkov', 'Games\SPT', 'Games\SPT-AKI', 'Tarkov\SPT', 'Games\Tarkov-SPT'
    $roots = @()
    foreach ($d in Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue) { $roots += $d.Root }
    $roots += $env:USERPROFILE, (Join-Path $env:USERPROFILE 'Desktop'), (Join-Path $env:USERPROFILE 'Documents')
    foreach ($root in $roots) { foreach ($n in $names) { $p = Join-Path $root $n; if (Test-Path -LiteralPath $p -PathType Container) { $p } } }
}

function Resolve-SptFolder([string]$Given) {
    if ($Given) {
        $t = Test-SptFolder $Given
        if (-not $t.Ok) { throw "SPT folder rejected: $($t.Reason)" }
        return (Resolve-Path -LiteralPath $Given).Path
    }
    # The zip is usually unpacked into the SPT folder, so this script sits in <SPT>\setup.
    $here = @((Split-Path -Parent $PSScriptRoot), $PSScriptRoot, (Get-Location).Path) | Where-Object { $_ }
    $found = @(@($here) + @(Get-SptCandidates) | Where-Object { (Test-SptFolder $_).Ok } | ForEach-Object { (Resolve-Path -LiteralPath $_).Path } | Select-Object -Unique)
    if ($found.Count -eq 1) { Write-Host "Found SPT install: $($found[0])"; return $found[0] }
    if ($found.Count -gt 1) {
        Write-Host 'Several SPT folders found:'; for ($i = 0; $i -lt $found.Count; $i++) { Write-Host "  [$($i+1)] $($found[$i])" }
        $a = Read-Host 'Number to use, or paste a folder path'
        if ($a -match '^\d+$' -and [int]$a -ge 1 -and [int]$a -le $found.Count) { return $found[[int]$a - 1] }
        $Given = $a
    } else {
        $Given = Read-Host 'Could not find SPT automatically. Paste your SPT folder (the one containing EscapeFromTarkov.exe)'
    }
    $Given = $Given.Trim('"', ' ')
    $t = Test-SptFolder $Given
    if (-not $t.Ok) { throw "SPT folder rejected: $($t.Reason)" }
    foreach ($w in $t.Warnings) { Write-Warning $w }
    return (Resolve-Path -LiteralPath $Given).Path
}

# Looks for the file in a copy of THE FINALS that Steam already installed on this PC (read only, no sign-in needed).
function Find-LocalRuntime {
    $libs = @()
    foreach ($k in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') {
        try { $v = Get-ItemProperty -Path $k -ErrorAction Stop; foreach ($n in 'SteamPath', 'InstallPath') { if ($v.$n) { $libs += ($v.$n -replace '/', '\') } } } catch {}
    }
    foreach ($s in @($libs)) {
        $vdf = [IO.Path]::Combine($s, 'steamapps\libraryfolders.vdf')   # not Join-Path: that fails on a drive that is gone
        if ([IO.File]::Exists($vdf)) { foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') } }
    }
    foreach ($l in ($libs | Select-Object -Unique)) {
        $game = [IO.Path]::Combine($l, 'steamapps\common\The Finals')   # a Steam library on a drive that no longer exists is skipped
        if ([IO.Directory]::Exists($game)) {
            $d = Get-ChildItem -LiteralPath $game -Recurse -Filter $script:DllName -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($d) { return $d.FullName }
        }
    }
    return $null
}

function Get-DllInfo([string]$Path) {
    $h = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    $vi = (Get-Item -LiteralPath $Path).VersionInfo
    [pscustomobject]@{ Path = $Path; Sha256 = $h; Version = $vi.FileVersion; ProductVersion = $vi.ProductVersion; MatchesTested = ($h -eq $script:TestedSha256) }
}

function Invoke-Download([string]$DepotDownloader, [string]$Dir, [switch]$WhatIf) {
    $list = Join-Path $Dir 'filelist.txt'
    $args = @('-app', $script:FinalsAppId, '-qr', '-filelist', $list, '-dir', (Join-Path $Dir 'finals'))
    Write-Host "DepotDownloader command: `"$DepotDownloader`" $($args -join ' ')"
    Write-Host "File list content: regex:(?i)(^|/)nvngx_latewarp\.dll$   (nothing else is downloaded)"
    if ($WhatIf) { Write-Host '[WhatIf] would write the file list and run DepotDownloader (QR sign-in).'; return $null }
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    Set-Content -LiteralPath $list -Value 'regex:(?i)(^|/)nvngx_latewarp\.dll$' -Encoding ASCII
    # The QR code only scans as dark-on-light.
    $oldBg = $Host.UI.RawUI.BackgroundColor; $oldFg = $Host.UI.RawUI.ForegroundColor
    try {
        $Host.UI.RawUI.BackgroundColor = 'White'; $Host.UI.RawUI.ForegroundColor = 'Black'; Clear-Host
        Write-Host 'About the QR code below'
        Write-Host '  - It is Steam''s own sign-in, shown by DepotDownloader'
        Write-Host '    (an open-source Steam download tool by SteamRE).'
        Write-Host '  - It does not come from FrameWarpSpt. This script only starts that tool.'
        Write-Host '    It never sees your Steam name, password or sign-in.'
        Write-Host '  - The sign-in is used for this one download and is not saved.'
        Write-Host ''
        Write-Host 'Scan the QR code with the Steam app on your phone and approve the sign-in.'
        Write-Host 'Your phone will show a normal Steam sign-in request.'
        Write-Host ''
        Write-Host 'If the download is refused: THE FINALS is free. Press Play Game on its'
        Write-Host 'Steam page once (you can cancel the install), then run this again.'
        Write-Host ''
        Write-Host 'Rather do it by hand? Close this window. The steps are in QUICK-START.txt'
        Write-Host 'under GETTING THE NVIDIA FILE.'
        Write-Host ''
        & $DepotDownloader @args | Out-Host     # to the screen as it arrives: this function's only output is the file path
        $rc = $LASTEXITCODE
    } finally { $Host.UI.RawUI.BackgroundColor = $oldBg; $Host.UI.RawUI.ForegroundColor = $oldFg; Clear-Host }
    if ($rc -ne 0) { throw "DepotDownloader exited with code $rc" }
    $dll = Get-ChildItem -LiteralPath (Join-Path $Dir 'finals') -Recurse -Filter $script:DllName -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $dll) { throw "$($script:DllName) was not downloaded. Is THE FINALS in your Steam library?" }
    return $dll.FullName
}

function Install-Runtime([string]$Dll, [string]$Spt, [switch]$WhatIf) {
    # Two copies: next to the game's own DLSS file (NVIDIA's loader looks there) and in the plugin folder (the plugin looks there).
    Install-RuntimeTo $Dll (Join-Path $Spt 'EscapeFromTarkov_Data\Plugins\x86_64') -WhatIf:$WhatIf
    Install-RuntimeTo $Dll (Join-Path $Spt 'BepInEx\plugins\FrameWarpSpt') -WhatIf:$WhatIf
}

function Install-RuntimeTo([string]$Dll, [string]$dest, [switch]$WhatIf) {
    $target = Join-Path $dest $script:DllName
    if (-not (Test-Path -LiteralPath $dest)) { if ($WhatIf) { Write-Host "[WhatIf] would create $dest" } else { New-Item -ItemType Directory -Force -Path $dest | Out-Null } }
    if (Test-Path -LiteralPath $target) {
        $bak = "$target.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        if ($WhatIf) { Write-Host "[WhatIf] would back up existing file to $bak" } else { Copy-Item -LiteralPath $target -Destination $bak; Write-Host "Backed up existing file to $bak" }
    }
    if ($WhatIf) { Write-Host "[WhatIf] would copy $Dll -> $target" } else { Copy-Item -LiteralPath $Dll -Destination $target -Force; Write-Host "Installed $target" }
}

function Invoke-Main {
    Write-Host 'FrameWarpSpt runtime setup. Offline SPT only, never live Tarkov.'
    if ($WhatIf) { Write-Host '*** DRY RUN: nothing will be downloaded, backed up or copied ***' }

    $spt = Resolve-SptFolder $SptPath

    $dll = $DllPath
    if (-not $dll) {
        $local = Find-LocalRuntime
        if ($local) { Write-Host "Found THE FINALS installed on this PC: using its file, no Steam sign-in needed.`n  $local"; $dll = $local }
    }
    if (-not $dll) {
        $dd = Find-DepotDownloader
        if (-not $dd) {
            Write-Host ''
            Write-Host 'DepotDownloader (open-source Steam download tool, from SteamRE) is needed and was not found.'
            if ($WhatIf) { Write-Host '[WhatIf] would ask, then run: winget install SteamRE.DepotDownloader' }
            else {
                $a = Read-Host 'Install it now with winget? [Y/n]'
                if ($a -and $a -notmatch '^(?i)y') { Write-Host 'Stopped. Install it yourself with:  winget install SteamRE.DepotDownloader'; exit 1 }
                if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw 'winget was not found on this PC. Get DepotDownloader from its GitHub page (SteamRE/DepotDownloader), then run this again.' }
                & winget install --id SteamRE.DepotDownloader -e --accept-source-agreements --accept-package-agreements | Out-Host
                $dd = Find-DepotDownloader
                if (-not $dd) { throw 'DepotDownloader still not found after the install. Close this window and run the script again.' }
            }
        }
        if ($dd) {
            if (-not $WorkDir) { $WorkDir = Join-Path $PSScriptRoot 'download' }
            $dll = Invoke-Download $dd $WorkDir -WhatIf:$WhatIf
        }
    } elseif (-not (Test-Path -LiteralPath $dll)) { throw "DllPath does not exist: $dll" }

    if (-not $dll) { Write-Host '[WhatIf] stopping here: no file to verify in a dry run.'; return }

    $sig = Test-NvidiaSignature $dll
    if (-not $sig.Valid) { throw "Refusing: $($sig.Reason). Delete the file and download again." }
    Write-Host "Signature: valid, signer $($sig.Subject)"
    $info = Get-DllInfo $dll
    Write-Host "Version  : $($info.Version)"
    Write-Host "SHA-256  : $($info.Sha256)"
    if ($info.MatchesTested) { Write-Host "This is the tested build (v$script:TestedVersion)." }
    else {
        Write-Warning "Hash differs from the tested build (v$script:TestedVersion, $script:TestedSha256). A newer THE FINALS build may ship a newer runtime; it may or may not work."
        if (-not $AcceptUntestedVersion) {
            if ($WhatIf) { Write-Host '[WhatIf] would ask whether to install the untested version.' }
            else { $a = Read-Host 'It is a genuine NVIDIA file but not the tested version. Install it anyway? [y/N]'; if ($a -notmatch '^(?i)y') { throw 'Stopped: nothing was installed.' } }
        }
    }
    Install-Runtime $dll $spt -WhatIf:$WhatIf
    Write-Host ''
    # The download folder this script made is no longer needed (the file is installed): tidy it away.
    $made = Join-Path $PSScriptRoot 'download'
    if (-not $WhatIf -and (Test-Path -LiteralPath $made)) { try { Remove-Item -LiteralPath $made -Recurse -Force -ErrorAction Stop } catch { Write-Host "Could not remove $made (harmless, delete it yourself)." } }
    if (Test-Path -LiteralPath (Join-Path $spt 'BepInEx\plugins\FrameWarpSpt\FrameWarpSpt.dll')) {
        Write-Host 'Done. The mod and the NVIDIA file are both in place.'
        Write-Host 'Start SPT and go into a raid: the top of the screen should say "Frame Warp ON".'
        Write-Host 'F10 switches it off and on. F12 opens the settings.'
        Write-Host 'You can delete the setup folder now.'
    } else {
        Write-Host 'Done: the NVIDIA file is in place, but the mod itself is not in this SPT folder yet.'
        Write-Host 'Copy the BepInEx folder from the release zip into your SPT folder (merge, nothing is replaced),'
        Write-Host 'then start SPT and go into a raid. F10 switches it off and on.'
    }
}

# Dot-sourcing (tests) only defines the functions.
if ($MyInvocation.InvocationName -ne '.') { Invoke-Main }
