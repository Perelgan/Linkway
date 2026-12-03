[CmdletBinding()]
param([Parameter(Mandatory)][string] $BundleDirectory)

$ErrorActionPreference = 'Stop'
$bundle = (Resolve-Path -LiteralPath $BundleDirectory).Path
$out = Split-Path -Parent $bundle
$legacy = Join-Path $out 'legacy-update/VPNDesktop'
if (Test-Path -LiteralPath $legacy) { throw 'Choose a new legacy update output directory.' }
New-Item -ItemType Directory -Force (Split-Path -Parent $legacy) | Out-Null
Copy-Item -LiteralPath $bundle -Destination $legacy -Recurse
# Old clients enforce these names, including the archive's top-level folder.
Move-Item -LiteralPath (Join-Path $legacy 'Linkway.exe') -Destination (Join-Path $legacy 'VPNDesktop.exe')
Copy-Item -LiteralPath (Join-Path $bundle 'Linkway.exe') -Destination (Join-Path $legacy 'Libraries/Linkway.Launcher.exe')
# The old updater verifies these aliases before it can start the new apphost.
# A renamed .NET apphost still loads its embedded Linkway.dll target.
Copy-Item -LiteralPath (Join-Path $bundle 'Libraries/Linkway.App.exe') -Destination (Join-Path $legacy 'Libraries/VPNDesktop.App.exe')
Copy-Item -LiteralPath (Join-Path $bundle 'Libraries/Linkway.dll') -Destination (Join-Path $legacy 'Libraries/VPNDesktop.dll')
$archive = Join-Path $out 'VPNDesktop-win-x64.zip'
Compress-Archive -LiteralPath $legacy -DestinationPath $archive
& (Join-Path $PSScriptRoot 'write-update-manifest.ps1') -Archive $archive -BundleName 'VPNDesktop'
