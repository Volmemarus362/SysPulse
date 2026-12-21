#Requires -Version 5.1
<#
.SYNOPSIS
  Собирает автономный релиз SysPulse для Windows x64 и готовит архив с контрольной суммой.
.DESCRIPTION
  Публикует self-contained сборку, кладёт рядом документацию, упаковывает publish в dist\SysPulse-<version>-win-x64.zip
  и записывает dist\SHA256SUMS.txt. Пользовательские данные и реальный автозапуск не затрагиваются.
#>
[CmdletBinding()]
param(
    [string]$DotnetPath = '',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'SysPulse.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version | Select-Object -First 1
if (-not $version) { throw 'Не удалось прочитать Version из SysPulse.csproj' }

if (-not $DotnetPath) {
    $candidate = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $candidate) { $DotnetPath = $candidate }
    if (-not $DotnetPath) {
        $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($cmd) { $DotnetPath = $cmd.Source }
    }
}
if (-not $DotnetPath -or -not (Test-Path -LiteralPath $DotnetPath -PathType Leaf)) {
    throw 'Не найден dotnet. Установите .NET SDK 9 или передайте -DotnetPath.'
}

$publish = [System.IO.Path]::GetFullPath((Join-Path $repo 'publish'))
$dist = [System.IO.Path]::GetFullPath((Join-Path $repo 'dist'))
if ([System.IO.Path]::GetDirectoryName($publish) -ne $repo -or [System.IO.Path]::GetDirectoryName($dist) -ne $repo) {
    throw 'Неожиданный путь каталога сборки.'
}

if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
New-Item -ItemType Directory -Path $publish -Force | Out-Null
New-Item -ItemType Directory -Path $dist -Force | Out-Null

Write-Host "SysPulse ${version}: публикация self-contained win-x64..."
& $DotnetPath publish $project -c $Configuration -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false -o $publish -v q -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }

foreach ($doc in @('README.md','CHANGELOG.md','PRIVACY.md','SECURITY.md','THIRD-PARTY-NOTICES.md','RELEASE_NOTES.md')) {
    $source = Join-Path $repo $doc
    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $publish $doc) -Force }
}
if (Test-Path -LiteralPath (Join-Path $repo 'LICENSE')) { Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $publish -Force }

$exe = Join-Path $publish 'SysPulse.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw 'В публикации отсутствует SysPulse.exe' }
$info = (Get-Item -LiteralPath $exe).VersionInfo
if ($info.ProductVersion -and -not $info.ProductVersion.StartsWith($version)) {
    throw "Версия опубликованного EXE ($($info.ProductVersion)) не совпадает с $version"
}

$folderName = "SysPulse-$version-win-x64"
$stagingRoot = Join-Path $dist '_staging'
if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
$dump = Join-Path $stagingRoot $folderName
New-Item -ItemType Directory -Path $dump -Force | Out-Null
Copy-Item -Path (Join-Path $publish '*') -Destination $dump -Recurse -Force
$archive = Join-Path $dist "$folderName.zip"
if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagingRoot, $archive, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -LiteralPath $stagingRoot -Recurse -Force

$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $folderName.zip" | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Готово: $archive"
Write-Host "SHA-256: $hash"
