[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [switch] $TestOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location -LiteralPath $PSScriptRoot

function Get-PinnedArchive([string] $Url, [string] $File, [string] $Sha256) {
    if (-not (Test-Path -LiteralPath $File) -or (Get-FileHash -LiteralPath $File).Hash -ne $Sha256) {
        Invoke-WebRequest -Uri $Url -OutFile $File
    }
    if ((Get-FileHash -LiteralPath $File).Hash -ne $Sha256) {
        throw "SHA-256 mismatch for $File"
    }
}

New-Item -ItemType Directory -Force '.vendor/exiftool', '.vendor/qpdf', 'tools/exiftool', 'tools/qpdf', 'dist' | Out-Null
Get-PinnedArchive 'https://registry.npmjs.org/exiftool-vendored.exe/-/exiftool-vendored.exe-13.65.0.tgz' '.vendor/exif.tgz' 'F89F8ACA0326F65D5BDA255F476A424CDD108A560E558B641ECB18B47203A12E'
Get-PinnedArchive 'https://github.com/qpdf/qpdf/releases/download/v12.4.3/qpdf-12.4.3-mingw64.zip' '.vendor/qpdf.zip' 'A57BCFB65B55586401A53A70A723C5AB831CBFCD88333ED230E401BA10B885FB'

& "$env:SystemRoot/System32/tar.exe" -xzf '.vendor/exif.tgz' -C '.vendor/exiftool'
Expand-Archive -LiteralPath '.vendor/qpdf.zip' -DestinationPath '.vendor/qpdf' -Force

$exif = '.vendor/exiftool/package'
$qpdf = '.vendor/qpdf/qpdf-12.4.3-mingw64'
Copy-Item "$exif/bin/*" -Destination 'tools/exiftool' -Recurse -Force
Copy-Item "$exif/LICENSE" -Destination 'tools/exiftool/LICENSE-wrapper.txt' -Force
Get-ChildItem "$qpdf/bin" -File | Where-Object { $_.Name -eq 'qpdf.exe' -or $_.Extension -eq '.dll' } | Copy-Item -Destination 'tools/qpdf' -Force
& 'tools/qpdf/qpdf.exe' --copyright | Set-Content -LiteralPath 'tools/qpdf/LICENSE.txt' -Encoding utf8

$toolPath = (Resolve-Path -LiteralPath 'tools').Path
& $Dotnet run --project 'tests/DeskExif.Tests.csproj' --configuration Release -p:TargetPlatformDisplayName=Windows -- $toolPath
if ($TestOnly) { return }

$stage = Join-Path $PSScriptRoot ('dist/package-' + [Guid]::NewGuid().ToString('N'))
$versionNode = ([xml](Get-Content -Raw -LiteralPath 'src/DeskExif.csproj')).Project.PropertyGroup.Version
$zip = Join-Path $PSScriptRoot "dist/Starlit-DeskExif-$versionNode-windows-x64.zip"
try {
    & $Dotnet publish 'src/DeskExif.csproj' -c Release -r win-x64 --self-contained true -p:TargetPlatformDisplayName=Windows -o $stage
    Copy-Item -LiteralPath $toolPath -Destination $stage -Recurse
    Copy-Item -LiteralPath 'README.md', 'LICENSE', 'THIRD-PARTY.md' -Destination $stage
    $dotnetRoot = Split-Path -Parent (Get-Command $Dotnet -CommandType Application).Source
    foreach ($notice in 'LICENSE.txt', 'ThirdPartyNotices.txt') {
        $noticePath = Join-Path $dotnetRoot $notice
        if (Test-Path -LiteralPath $noticePath) {
            Copy-Item -LiteralPath $noticePath -Destination (Join-Path $stage "dotnet-$notice")
        }
    }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path $zip -Leaf)" | Set-Content -LiteralPath 'dist/SHA256SUMS.txt' -Encoding ascii
    Write-Host $zip
    Write-Host "SHA-256 $hash"
}
finally {
    if ((Test-Path -LiteralPath $stage) -and (Resolve-Path -LiteralPath $stage).Path.StartsWith((Join-Path $PSScriptRoot 'dist/package-').Replace('/', '\'), [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
