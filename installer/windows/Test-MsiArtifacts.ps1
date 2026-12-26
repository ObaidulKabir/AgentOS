[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $ArtifactRoot,
    [Parameter(Mandatory)][string] $Wix
)

$ErrorActionPreference = 'Stop'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "aos-msi-inspect-$([guid]::NewGuid())"
$installer = New-Object -ComObject WindowsInstaller.Installer
$signatureStates = @()
try {
    foreach ($rid in 'win-x64', 'win-arm64') {
        $stem = "aos-$Version-$rid"
        $artifact = Join-Path $ArtifactRoot $rid
        $msi = (Resolve-Path -LiteralPath (Join-Path $artifact "$stem.msi")).Path
        $zip = (Resolve-Path -LiteralPath (Join-Path $artifact "$stem.zip")).Path
        foreach ($file in $msi, $zip) {
            $expected = ((Get-Content -LiteralPath "$file.sha256" -Raw).Trim() -split '\s+')[0]
            if ((Get-FileHash -LiteralPath $file).Hash -ne $expected) {
                throw "Checksum mismatch for $file."
            }
        }
        foreach ($suffix in '.msi.cdx.json', '.msi.sigstore.json') {
            $null = Get-Content -LiteralPath (Join-Path $artifact "$stem$suffix") -Raw | ConvertFrom-Json
        }

        $info = $installer.SummaryInformation($msi, 0)
        try { $template = $info.Property(7) } # PID_TEMPLATE: architecture and language.
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($info) }
        $platform = if ($rid -eq 'win-x64') { 'x64' } else { 'Arm64' }
        if (($template -split ';')[0] -ne $platform) { throw "Wrong MSI platform for $rid`: $template." }

        $unpackedZip = Join-Path $scratch "$rid/zip"
        $unpackedMsi = Join-Path $scratch "$rid/msi"
        Expand-Archive -LiteralPath $zip -DestinationPath $unpackedZip
        & $Wix msi decompile -x $unpackedMsi -o (Join-Path $scratch "$rid/package.wxs") $msi | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Could not extract $rid MSI." }

        $exe = Join-Path $unpackedZip 'aos.exe'
        $zipHash = (Get-FileHash -LiteralPath $exe).Hash
        $matchingFiles = @(Get-ChildItem -LiteralPath $unpackedMsi -File -Recurse |
            Where-Object { (Get-FileHash -LiteralPath $_.FullName).Hash -eq $zipHash })
        if ($matchingFiles.Count -ne 1) { throw "Expected one copy of the $rid zip's aos.exe in its MSI." }

        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe))
        try {
            $reader.BaseStream.Position = 0x3c
            $reader.BaseStream.Position = $reader.ReadInt32()
            $machine = if ($rid -eq 'win-x64') { 0x8664 } else { 0xaa64 }
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $machine) {
                throw "Wrong executable architecture for $rid."
            }
        } finally { $reader.Dispose() }

        # The hash check above proves the exact executable, including its signature, is inside the MSI.
        $msiSignature = Get-AuthenticodeSignature -LiteralPath $msi
        $exeSignature = Get-AuthenticodeSignature -LiteralPath $exe
        if ($msiSignature.Status -eq 'Valid' -and $exeSignature.Status -eq 'Valid') {
            if ($msiSignature.SignerCertificate.Thumbprint -ne $exeSignature.SignerCertificate.Thumbprint) {
                throw "$rid installer and executable were signed with different certificates."
            }
            $signatureStates += 'signed'
        } elseif ($msiSignature.Status -eq 'NotSigned' -and $exeSignature.Status -eq 'NotSigned') {
            $signatureStates += 'unsigned'
        } else {
            throw "$rid signatures did not match or validate (MSI: $($msiSignature.Status), executable: $($exeSignature.Status))."
        }
        Write-Host "$rid MSI ($template): checksum, SBOM, executable identity and architecture verified; $($signatureStates[-1])."
    }

    if ($signatureStates[0] -ne $signatureStates[1]) { throw 'Windows artifacts have inconsistent signing states.' }
    if ($signatureStates[0] -eq 'signed') {
        'The Windows MSI installers and their bundled executables are Authenticode-signed.'
    } else {
        'The Windows MSI installers and their bundled executables are unsigned (no Authenticode certificate configured).'
    }
} finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
