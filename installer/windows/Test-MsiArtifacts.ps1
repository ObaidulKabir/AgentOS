[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $ArtifactRoot,
    [Parameter(Mandatory)][string] $Wix
)

$ErrorActionPreference = 'Stop'

# The Agent4World icon (AOS-REQ-LOGO-BEYOND-WEBSITE), drawn by website/scripts/brand.mjs. The installer's Start menu
# shortcut and installed-apps entry must name it, and the Windows aos.exe must carry every image of it.
$iconName = 'Agent4World.ico'
$iconPath = Join-Path $PSScriptRoot $iconName
$iconBytes = [IO.File]::ReadAllBytes($iconPath)
# The installed product's name, and the Start menu shortcut that removes it (AOS-REQ-RUNTIME-INSTALLER-NAME-AND-UNINSTALL).
$productName = 'Agent4World Runtime'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class Agent4WorldIconCheck
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, IntPtr[] large, IntPtr[] small, uint count);

    // How many icons Windows finds in a program file.
    public static uint IconCount(string file) => ExtractIconExW(file, -1, null, null, 0);

    // Sizes of the images in an .ico file that a program file does not hold byte for byte.
    public static string MissingImages(byte[] program, byte[] icon)
    {
        var missing = new System.Collections.Generic.List<string>();
        int count = BitConverter.ToUInt16(icon, 4);
        for (int index = 0; index < count; index++)
        {
            int entry = 6 + 16 * index;
            int size = icon[entry] == 0 ? 256 : icon[entry];
            int length = (int)BitConverter.ToUInt32(icon, entry + 8);
            int offset = (int)BitConverter.ToUInt32(icon, entry + 12);
            if (program.AsSpan().IndexOf(icon.AsSpan(offset, length)) < 0) missing.Add(size + " px");
        }
        return string.Join(", ", missing);
    }
}
'@

function Invoke-MsiQuery($Database, [string] $Query) {
    $view = $Database.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($null -ne ($record = $view.Fetch())) {
            try { $record.StringData(1) } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

# The first column of a query on one table. A package leaves out the tables it does not use, and asking for one of
# those is an SQL error, so a missing table gives no values.
function Get-MsiValues($Database, [string] $Table, [string] $Query) {
    if (@(Invoke-MsiQuery $Database "SELECT ``Name`` FROM ``_Tables`` WHERE ``Name`` = '$Table'").Count -eq 0) { return }
    Invoke-MsiQuery $Database $Query
}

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

        $database = $installer.OpenDatabase($msi, 0)
        try {
            $icons = @(Get-MsiValues $database 'Icon' 'SELECT `Name` FROM `Icon`')
            $shortcutIcons = @(Get-MsiValues $database 'Shortcut' 'SELECT `Icon_` FROM `Shortcut`')
            $productIcon = @(Get-MsiValues $database 'Property' 'SELECT `Value` FROM `Property` WHERE `Property` = ''ARPPRODUCTICON''')
            $names = @(Get-MsiValues $database 'Property' 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductName''')
            $uninstall = @(
                Get-MsiValues $database 'Shortcut' 'SELECT `Name` FROM `Shortcut` WHERE `Shortcut` = ''UninstallShortcut'''
                Get-MsiValues $database 'Shortcut' 'SELECT `Target` FROM `Shortcut` WHERE `Shortcut` = ''UninstallShortcut'''
                Get-MsiValues $database 'Shortcut' 'SELECT `Arguments` FROM `Shortcut` WHERE `Shortcut` = ''UninstallShortcut'''
            )
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) }
        if ($icons.Count -ne 1 -or $icons[0] -ne $iconName) {
            throw "$rid MSI must hold the icon $iconName and no other (holds: $($icons -join ', '))."
        }
        if ($shortcutIcons.Count -eq 0 -or @($shortcutIcons | Where-Object { $_ -ne $iconName }).Count -ne 0) {
            throw "$rid MSI Start menu shortcut must name the icon $iconName (names: $($shortcutIcons -join ', '))."
        }
        if ($productIcon.Count -ne 1 -or $productIcon[0] -ne $iconName) {
            throw "$rid MSI installed-apps entry (ARPPRODUCTICON) must name the icon $iconName."
        }
        if ($names.Count -ne 1 -or $names[0] -cne $productName) {
            throw "$rid MSI must install '$productName' (it installs '$($names -join ', ')')."
        }
        # A shortcut's Name is 'SHORT~1|Long name' or just the long name.
        if ($uninstall.Count -ne 3 -or ($uninstall[0] -split '\|')[-1] -cne "Uninstall $productName" -or
            $uninstall[1] -ne '[System64Folder]msiexec.exe' -or $uninstall[2] -ne '/x [ProductCode]') {
            throw "$rid MSI must have a Start menu shortcut 'Uninstall $productName' running '[System64Folder]msiexec.exe /x [ProductCode]' (has: $($uninstall -join ' | '))."
        }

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

        if ([Agent4WorldIconCheck]::IconCount($exe) -lt 1) { throw "$rid aos.exe has no icon." }
        $missingImages = [Agent4WorldIconCheck]::MissingImages([IO.File]::ReadAllBytes($exe), $iconBytes)
        if ($missingImages) { throw "$rid aos.exe does not carry the $iconName images of $missingImages." }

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
        Write-Host "$rid MSI ($template): checksum, SBOM, executable identity and architecture, icons, name and Uninstall shortcut verified; $($signatureStates[-1])."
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
