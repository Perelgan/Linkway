[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BundleDirectory,
    [string] $Compiler = 'makensis.exe',
    [string] $AppName = 'Linkway'
)

$ErrorActionPreference = 'Stop'
if ($AppName -notmatch '^[A-Za-z0-9](?:[A-Za-z0-9 .-]{0,58}[A-Za-z0-9])?$') {
    throw 'Invalid application name.'
}
if ($Compiler -eq 'makensis.exe' -and !(Get-Command $Compiler -ErrorAction SilentlyContinue)) {
    $cachedCompiler = Join-Path $PSScriptRoot 'build-cache/nsis-compiler/nsis-3.11/makensis.exe'
    if (!(Test-Path -LiteralPath $cachedCompiler -PathType Leaf)) {
        throw 'Install NSIS or pass its makensis.exe path with -Compiler.'
    }
    $Compiler = $cachedCompiler
}
$bundle = (Resolve-Path -LiteralPath $BundleDirectory).Path
$out = Split-Path -Parent $bundle
$manifestPath = Join-Path $out 'VPNDesktop-win-x64.files.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$files = @(Get-ChildItem -LiteralPath $bundle -File -Recurse -Force)
if ($files.Count -ne $manifest.Files.Count) { throw 'The bundle differs from the release manifest.' }

$deletions = [Collections.Generic.List[string]]::new()
$directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $manifest.Files) {
    if ($entry.Path -notmatch '^(?:VPNDesktop\.exe|README\.md|(?:Libraries|Languages|Licenses)/(?:[\w.-]+/)*[\w.-]+)$' -or
        ($entry.Path -split '/') -contains '..') { throw 'Unexpected path in the release manifest.' }
    $file = Get-Item -LiteralPath (Join-Path $bundle $entry.Path)
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -ne $entry.Size -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ine $entry.Sha256) {
        throw "Unexpected bundle file: $($entry.Path)"
    }
    $relative = $entry.Path.Replace('/', '\')
    $deletions.Add(('Delete "$INSTDIR\{0}"' -f $relative))
    for ($directory = Split-Path -Parent $relative; $directory; $directory = Split-Path -Parent $directory) {
        [void] $directories.Add($directory)
    }
}
foreach ($directory in $directories | Sort-Object Length -Descending) {
    $deletions.Add(('RMDir "$INSTDIR\{0}"' -f $directory))
}

$version = (Get-Item -LiteralPath (Join-Path $bundle 'Libraries/VPNDesktop.dll')).VersionInfo.ProductVersion.Split('+')[0]
if ($version -notmatch '^(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?(?:-beta\.(?<beta>\d+))?$') {
    throw 'Unexpected Linkway product version.'
}
$numeric = '{0}.{1}.{2}.{3}' -f $Matches.major, $Matches.minor, ([int] $Matches.patch), ([int] $Matches.beta)
$sizeKib = [long] [Math]::Ceiling(($manifest.Files | Measure-Object -Property Size -Sum).Sum / 1KB)
$installer = Join-Path $out "$($AppName.Replace(' ', '-'))-Setup-$version-win-x64.exe"
$temp = Join-Path $out ('.installer-files-' + [Guid]::NewGuid().ToString('N') + '.nsh')
try {
    Set-Content -LiteralPath $temp -Value $deletions -Encoding UTF8
    $compilerArgs = @('/V2', '/INPUTCHARSET', 'UTF8', "/DAPP_NAME=$AppName", "/DAPP_VERSION=$version",
        "/DFILE_VERSION=$numeric", "/DSIZE_KIB=$sizeKib", "/DSETUP_FILE=$installer", "/DBUNDLE_DIR=$bundle", "/DUNINSTALL_FILES=$temp",
        "/DCHECK_STATE=$(Join-Path $PSScriptRoot 'Installer/Check-InstallState.ps1')", (Join-Path $PSScriptRoot 'Installer/Linkway.nsi'))
    & $Compiler @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed.' }
    $downloadInstaller = Join-Path $out "$($AppName.Replace(' ', '-'))-Setup-win-x64.exe"
    Copy-Item -LiteralPath $installer -Destination $downloadInstaller -Force
    Get-Item -LiteralPath $installer, $downloadInstaller
} finally {
    Remove-Item -LiteralPath $temp -ErrorAction SilentlyContinue
}
