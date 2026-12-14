<#
.SYNOPSIS
  Builds the release zip layout from existing build outputs into release\out\ and lints it.
  FAILS (and writes no zip) if anything NVIDIA-owned, any game assembly or any decompiled source would be included.
  Does not build, deploy, publish or touch any game folder.
.PARAMETER Version        Version string used in the zip name.
.PARAMETER SelfTestLint   Proves the lint: stages deliberately forbidden files and expects the lint to fail.
#>
[CmdletBinding()]
param([string]$Version = '0.1.0-draft', [switch]$SelfTestLint)
$ErrorActionPreference = 'Stop'
$rel  = $PSScriptRoot
$root = Split-Path $rel -Parent          # framewarp-spt

# What goes in: source path -> path inside the zip (forward slashes).
$Inputs = [ordered]@{
    (Join-Path $root 'plugin\bin\Release\FrameWarpSpt.dll')       = 'BepInEx/plugins/FrameWarpSpt/FrameWarpSpt.dll'
    (Join-Path $root 'native\out\FwNative.dll')                   = 'BepInEx/plugins/FrameWarpSpt/FwNative.dll'
    (Join-Path $root 'lateinput\out\lateinput_helper.exe')        = 'BepInEx/plugins/FrameWarpSpt/lateinput_helper.exe'
    (Join-Path $rel  'setup\get-framewarp-runtime.ps1')           = 'setup/get-framewarp-runtime.ps1'
    (Join-Path $rel  'setup\get-framewarp-runtime.cmd')           = 'setup/get-framewarp-runtime.cmd'
    (Join-Path $rel  'QUICK-START.txt')                           = 'QUICK-START.txt'
    (Join-Path $rel  'LICENSE')                                   = 'BepInEx/plugins/FrameWarpSpt/LICENSE.txt'
    (Join-Path $rel  'THIRD-PARTY-NOTICES.md')                    = 'BepInEx/plugins/FrameWarpSpt/THIRD-PARTY-NOTICES.md'
    (Join-Path $rel  'licenses\NVIDIA-RTX-SDK-LICENSE.txt')       = 'BepInEx/plugins/FrameWarpSpt/licenses/NVIDIA-RTX-SDK-LICENSE.txt'
}
# LICENSING-NOTES.md is for the author, deliberately NOT shipped.

$AllowedBinaries = 'FrameWarpSpt.dll', 'FwNative.dll', 'lateinput_helper.exe'
$AllowedText     = '.md', '.ps1', '.cmd', '.txt'
$BadNames = @(
    '^nvngx', '^sl\..*\.(dll|json|license|txt)$', '^nvlowlatency', '^nvapi', '^gfsdk', 'latewarp', 'streamline', 'reflex.*\.dll$',
    '^assembly-csharp', '^unityengine', '^unity\.', '^comfort', '^sirenix', '^0harmony', '^bepinex', '^mono\.', '^mscorlib', '^netstandard', '^system\..*\.dll$',
    '^spt', '^aki', '^newtonsoft', '^cinemachine', '^dotween', '^bsg', '^battleye', '^be(client|service)', '^eft', '^escapefromtarkov'
)
$BadExt = '.cs', '.cpp', '.c', '.h', '.hpp', '.pdb', '.obj', '.lib', '.exp', '.il', '.bundle', '.asset', '.pak', '.bin', '.json', '.zip'
$PrivacyPatterns = @('C:\\Users\\')

function Test-StagingLint([hashtable]$Map) {
    # $Map: zipPath -> source file. Returns a list of violation strings.
    $v = New-Object System.Collections.Generic.List[string]
    foreach ($zp in $Map.Keys) {
        $name = [IO.Path]::GetFileName($zp).ToLowerInvariant(); $ext = [IO.Path]::GetExtension($zp).ToLowerInvariant()
        $src = $Map[$zp]
        foreach ($b in $BadNames) {
            if ($name -match $b) {
                # our own plugin/native/helper names legitimately start with fw/lateinput; only block if not on the exact allowlist
                if ($AllowedBinaries -contains [IO.Path]::GetFileName($zp)) { continue }
                if ($name -match '^(get-framewarp-runtime|readme|licensing)') { continue }
                $v.Add("forbidden name '$zp' matches /$b/")
            }
        }
        if ($BadExt -contains $ext) { $v.Add("forbidden file type '$zp'") }
        if ($ext -in '.dll', '.exe') { if ($AllowedBinaries -notcontains [IO.Path]::GetFileName($zp)) { $v.Add("binary not on the allow-list: '$zp'") } }
        elseif ($ext -and $AllowedText -notcontains $ext) { $v.Add("file type not allowed: '$zp'") }
        elseif (-not $ext -and $zp -ne 'LICENSE') { $v.Add("extensionless file not allowed: '$zp'") }
        if (-not (Test-Path -LiteralPath $src)) { $v.Add("missing input: $src"); continue }
        # Content checks. Text files: no private paths. Binaries: no NVIDIA/Unity/game payload signature (PE with its own embedded DLL names is fine).
        if ($ext -in $AllowedText -or $zp -eq 'LICENSE') {
            $t = Get-Content -LiteralPath $src -Raw
            foreach ($p in $PrivacyPatterns) { if ($t -match $p) { $v.Add("private path '$p' inside text file '$zp'") } }
        }
        if ($ext -in '.dll', '.exe') {
            $fi = Get-Item -LiteralPath $src
            if ($fi.Length -gt 2MB) { $v.Add("'$zp' is $([int]($fi.Length/1MB)) MB; too big for one of our own binaries, probably the wrong file") }
            $sig = Get-AuthenticodeSignature -LiteralPath $src
            if ($sig.SignerCertificate -and $sig.SignerCertificate.Subject -match 'NVIDIA|Unity|Battlestate|Microsoft') { $v.Add("'$zp' is signed by a third party ($($sig.SignerCertificate.Subject))") }
            $bytes = [IO.File]::ReadAllBytes($src)
            $ascii = [Text.Encoding]::ASCII.GetString($bytes)
            if ($ascii -match 'C:\\Users\\') { $script:Warnings += "'$zp' embeds a build path (pdb/debug string); harmless but reveals your folder layout" }
        }
    }
    return $v
}

$Warnings = @()

if ($SelfTestLint) {
    $tmp = Join-Path $rel 'test-tmp\lint'; New-Item -ItemType Directory -Force $tmp | Out-Null
    $cases = @{ 'BepInEx/plugins/FrameWarpSpt/nvngx_latewarp.dll' = 'nvngx_latewarp.dll'; 'x/sl.interposer.dll' = 'sl.interposer.dll'; 'x/Assembly-CSharp.dll' = 'Assembly-CSharp.dll'; 'x/Decompiled.cs' = 'Decompiled.cs'; 'x/EscapeFromTarkov.exe' = 'EscapeFromTarkov.exe'; 'x/random.dll' = 'random.dll' }
    $ok = $true
    foreach ($k in $cases.Keys) {
        $f = Join-Path $tmp $cases[$k]; Set-Content $f 'MZ fake'
        $res = @(Test-StagingLint @{ $k = $f })
        if ($res.Count -gt 0) { Write-Host "lint caught  $k  ($($res[0]))" } else { Write-Host "LINT MISSED  $k"; $ok = $false }
    }
    Remove-Item (Join-Path $rel 'test-tmp\lint') -Recurse -Force
    if ($ok) { Write-Host 'LINT SELF-TEST PASSED'; exit 0 } else { Write-Host 'LINT SELF-TEST FAILED'; exit 1 }
}

$map = @{}
foreach ($k in $Inputs.Keys) { $map[$Inputs[$k]] = $k }
$viol = @(Test-StagingLint $map)
if ($viol.Count -gt 0) {
    Write-Host 'PACKAGING REFUSED. Lint violations:' -ForegroundColor Red
    $viol | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

$outDir = Join-Path $rel 'out'; New-Item -ItemType Directory -Force $outDir | Out-Null
$zipPath = Join-Path $outDir "FrameWarpSpt-$Version.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, 'Create')
try { foreach ($zp in ($map.Keys | Sort-Object)) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $map[$zp], $zp, 'Optimal') } } finally { $zip.Dispose() }

# Re-lint what is actually in the zip (names only), so a future edit to $Inputs cannot slip something past.
$zr = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entries = @($zr.Entries | ForEach-Object { $_.FullName })
    $bad = @($entries | Where-Object { $n = [IO.Path]::GetFileName($_).ToLowerInvariant(); $n -match '^nvngx|^sl\.|latewarp\.dll|assembly-csharp|unityengine|\.cs$|\.pdb$' })
} finally { $zr.Dispose() }
if ($bad.Count) { Remove-Item $zipPath; Write-Host "post-zip lint failed: $($bad -join ', ')" -ForegroundColor Red; exit 1 }

(Get-FileHash $zipPath -Algorithm SHA256) | ForEach-Object { "$($_.Hash)  $(Split-Path $zipPath -Leaf)" } | Set-Content (Join-Path $outDir 'SHA256SUMS.txt') -Encoding ASCII
Write-Host "Built $zipPath"
$entries | Sort-Object | ForEach-Object { Write-Host "  $_" }
foreach ($w in $Warnings) { Write-Warning $w }
Write-Host 'Lint passed: no nvngx*/sl.* files, no game assemblies, no source, no private paths in text.'
