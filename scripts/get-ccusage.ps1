# Downloads the ccusage binary pinned in ccusage.pin.toml, checks it against the pinned SHA-512, and unpacks
# ccusage.exe and its licence into ./ccusage (ignored by git). Used by the release workflow and for local runs.
param([string]$Out = (Join-Path $PSScriptRoot '..\ccusage'))
$ErrorActionPreference = 'Stop'
$pin = @{}
foreach ($line in Get-Content (Join-Path $PSScriptRoot '..\ccusage.pin.toml')) {
    if ($line -match '^\s*(\w+)\s*=\s*"([^"]*)"') { $pin[$Matches[1]] = $Matches[2] }
}
foreach ($key in 'version', 'tarball', 'integrity') { if (-not $pin[$key]) { throw "ccusage.pin.toml has no $key" } }
if ($pin.tarball -notmatch '^https://registry\.npmjs\.org/') { throw "tarball isn't on registry.npmjs.org: $($pin.tarball)" }
if ($pin.integrity -notmatch '^sha512-(.+)$') { throw 'integrity should be sha512-<base64>' }
$want = $Matches[1]

$work = Join-Path ([IO.Path]::GetTempPath()) ("ccusage-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $tgz = Join-Path $work 'ccusage.tgz'
    Invoke-WebRequest -Uri $pin.tarball -OutFile $tgz -UseBasicParsing
    $sha = [Security.Cryptography.SHA512]::Create()
    $stream = [IO.File]::OpenRead($tgz)
    try { $have = [Convert]::ToBase64String($sha.ComputeHash($stream)) } finally { $stream.Dispose(); $sha.Dispose() }
    if ($have -cne $want) { throw "The tarball's SHA-512 isn't the pinned one: nothing unpacked.`n  pinned $want`n  got    $have" }
    # Windows' own tar (bsdtar): a GNU tar earlier on PATH reads C: as a remote host.
    & (Join-Path $env:SystemRoot 'System32\tar.exe') -xzf $tgz -C $work
    if ($LASTEXITCODE -ne 0) { throw 'tar could not unpack the tarball' }
    New-Item -ItemType Directory -Path $Out -Force | Out-Null
    Copy-Item (Join-Path $work 'package\bin\ccusage.exe') (Join-Path $Out 'ccusage.exe') -Force
    Copy-Item (Join-Path $work 'package\LICENSE') (Join-Path $Out 'ccusage-LICENSE.txt') -Force
    $said = (& (Join-Path $Out 'ccusage.exe') --version) -join ' '
    if ($said -notmatch [regex]::Escape($pin.version)) { throw "ccusage.exe says '$said', not $($pin.version)" }
    "ccusage $($pin.version) in $((Resolve-Path $Out).Path) (SHA-512 checked)"
}
finally { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
