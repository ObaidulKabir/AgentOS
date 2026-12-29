[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string] $Platform,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $BinaryDirectory,
    [Parameter(Mandatory)][string] $OutputFile
)

$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid release version: $Version"
}
$msiVersion = [version]::Parse("$($Matches[1]).$($Matches[2]).$($Matches[3])")
if ($msiVersion.Major -gt 255 -or $msiVersion.Minor -gt 255 -or $msiVersion.Build -gt 65535) {
    throw "Version $Version exceeds the Windows Installer limit (255.255.65535)."
}

$binaryPath = (Resolve-Path -LiteralPath $BinaryDirectory).Path
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFile)
$buildPath = Join-Path ([System.IO.Path]::GetTempPath()) "aos-wix-$([guid]::NewGuid())"
try {
    dotnet build (Join-Path $PSScriptRoot 'Agent4World.wixproj') --configuration Release `
        "-p:InstallerPlatform=$Platform" "-p:ProductVersion=$msiVersion" "-p:BinaryDir=$binaryPath" `
        "-p:IntermediateOutputPath=$buildPath/obj/" "-p:OutputPath=$buildPath/out/"
    if ($LASTEXITCODE -ne 0) { throw "WiX build failed ($LASTEXITCODE)." }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $outputPath))
    Copy-Item -LiteralPath (Join-Path $buildPath 'out/Agent4World.msi') -Destination $outputPath
} finally {
    if (Test-Path -LiteralPath $buildPath) { Remove-Item -LiteralPath $buildPath -Recurse -Force }
}
