[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string] $Platform,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $ReleaseMsi,
    [Parameter(Mandatory)][string] $WorkDirectory,
    # The last published release's MSI for this platform, installed first so this one is installed over it. Empty when
    # there is none, as for the first release.
    [string] $PreviousMsi = ''
)

$ErrorActionPreference = 'Stop'
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
if ($architecture -ne $Platform) { throw "Expected a native $Platform runner, got $architecture." }

$releasePath = (Resolve-Path -LiteralPath $ReleaseMsi).Path
$work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDirectory)
[void][IO.Directory]::CreateDirectory($work)
# The installed product is "Agent4World Runtime" (AOS-REQ-RUNTIME-INSTALLER-NAME-AND-UNINSTALL). Releases up to v0.1.0
# installed it as "Agent4World": installing over one of those must leave nothing of it behind.
$productName = 'Agent4World Runtime'
$earlierName = 'Agent4World'
$programFiles = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
$startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
$installDir = Join-Path $programFiles $productName
$installedExe = Join-Path $installDir 'aos.exe'
$menuFolder = Join-Path $startMenu $productName
$shortcut = Join-Path $menuFolder "$productName.lnk"
$uninstallShortcut = Join-Path $menuFolder "Uninstall $productName.lnk"
$earlierInstallDir = Join-Path $programFiles $earlierName
$earlierMenuFolder = Join-Path $startMenu $earlierName
# The per-user registry value the Uninstall shortcut's component keeps (see Package.wxs).
$shortcutKey = "HKCU:\Software\$productName"

function Get-InstalledProduct {
    foreach ($view in 'Registry64', 'Registry32') {
        $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)
        try {
            $uninstall = $root.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')
            if ($null -eq $uninstall) { continue }
            try {
                foreach ($id in $uninstall.GetSubKeyNames()) {
                    $key = $uninstall.OpenSubKey($id)
                    if ($null -eq $key) { continue }
                    try {
                        $name = $key.GetValue('DisplayName')
                        if ($name -in $productName, $earlierName) {
                            [pscustomobject]@{ Id = $id; Name = $name; Version = $key.GetValue('DisplayVersion') }
                        }
                    } finally { $key.Dispose() }
                }
            } finally { $uninstall.Dispose() }
        } finally { $root.Dispose() }
    }
}

function Invoke-Installer([string] $Action, [string] $Target, [string] $LogName) {
    $log = Join-Path $work "$LogName.log"
    $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList "$Action `"$Target`" /qn /norestart /l*v `"$log`"" `
        -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "msiexec $Action failed ($($process.ExitCode)); see $log." }
}

function Get-MachinePathEntries {
    [Environment]::GetEnvironmentVariable('Path', 'Machine') -split ';' |
        ForEach-Object { $_.Trim().Trim('"').TrimEnd('\') }
}

# Nothing of the product, under its name or the earlier one, may be on the machine.
function Assert-Clean([string] $When) {
    $pathEntries = @(Get-MachinePathEntries)
    $left = @(
        foreach ($path in $installDir, $earlierInstallDir, $menuFolder, $earlierMenuFolder, $shortcutKey) {
            if (Test-Path -LiteralPath $path) { $path }
        }
        foreach ($directory in $installDir, $earlierInstallDir) {
            if ($directory -in $pathEntries) { "the machine PATH entry $directory" }
        }
        foreach ($entry in @(Get-InstalledProduct)) { "the installed-apps entry '$($entry.Name)'" }
    )
    if ($left.Count -ne 0) { throw "Expected nothing of $productName or $earlierName $When; found $($left -join '; ')." }
}

# "Uninstall Agent4World Runtime" must start Windows Installer's removal of the installed product
# (AOS-REQ-RUNTIME-INSTALLER-NAME-AND-UNINSTALL AC-2). Gives the shortcut's program and arguments.
function Get-UninstallCommand([string] $ProductId) {
    if (-not (Test-Path -LiteralPath $uninstallShortcut -PathType Leaf)) { throw "Expected the shortcut $uninstallShortcut." }
    $shell = New-Object -ComObject WScript.Shell
    try {
        $link = $shell.CreateShortcut($uninstallShortcut)
        $command = [pscustomobject]@{ Target = $link.TargetPath; Arguments = $link.Arguments }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
    $msiexec = Join-Path ([Environment]::GetFolderPath('System')) 'msiexec.exe'
    if ($command.Target -ne $msiexec -or $command.Arguments -ne "/x $ProductId") {
        throw "Expected '$uninstallShortcut' to run '$msiexec /x $ProductId'; it runs '$($command.Target) $($command.Arguments)'."
    }
    $command
}

# Removes the product the way the Uninstall shortcut does, without its confirmation prompt.
function Invoke-UninstallShortcut($Command, [string] $LogName) {
    $log = Join-Path $work "$LogName.log"
    $process = Start-Process -FilePath $Command.Target -ArgumentList "$($Command.Arguments) /qn /norestart /l*v `"$log`"" `
        -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "The Uninstall shortcut's command failed ($($process.ExitCode)); see $log." }
}

# The installed-apps entry and the Start menu shortcut show the icon Windows Installer keeps for the product: it must be
# the Agent4World icon (AOS-REQ-LOGO-BEYOND-WEBSITE). Installed apps take an MSI product's icon from Windows Installer
# (the product's ProductIcon), not from a DisplayIcon value in its uninstall entry, which Windows Installer leaves out.
function Assert-InstalledIcon([string] $ProductId) {
    $expected = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'Agent4World.ico')).Hash
    $installer = New-Object -ComObject WindowsInstaller.Installer
    try {
        $InstalledAppIcon = try { $installer.ProductInfo($ProductId, 'ProductIcon') } catch { "<none: $($_.Exception.Message)>" }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) }
    $shell = New-Object -ComObject WScript.Shell
    try { $shortcutIcon = $shell.CreateShortcut($shortcut).IconLocation }
    finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
    foreach ($location in $InstalledAppIcon, $shortcutIcon) {
        $file = ([string] $location -split ',', 2)[0].Trim().Trim('"')
        if (-not $file -or -not (Test-Path -LiteralPath $file -PathType Leaf) -or
            (Get-FileHash -LiteralPath $file).Hash -ne $expected) {
            throw "Expected the installed-apps entry and the Start menu shortcut to show the Agent4World icon (they name '$InstalledAppIcon' and '$shortcutIcon')."
        }
    }
}

function Assert-Installed([string] $ExpectedVersion) {
    $entries = @(Get-InstalledProduct)
    if ($entries.Count -ne 1 -or $entries[0].Name -ne $productName -or $entries[0].Version -ne ($ExpectedVersion -split '-', 2)[0]) {
        throw "Expected exactly one installed-apps entry, '$productName', at the numeric version of $ExpectedVersion (found: $(($entries | ForEach-Object { "'$($_.Name)' $($_.Version)" }) -join ', '))."
    }
    if ((-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) -or
        (-not (Test-Path -LiteralPath $shortcut -PathType Leaf)) -or
        @((Get-MachinePathEntries) | Where-Object { $_ -eq $installDir }).Count -ne 1) {
        throw "Expected $installedExe, the Start menu shortcut $shortcut and exactly one machine PATH entry for $installDir."
    }
    if ((Test-Path -LiteralPath $earlierInstallDir) -or (Test-Path -LiteralPath $earlierMenuFolder) -or
        $earlierInstallDir -in @(Get-MachinePathEntries)) {
        throw "Expected nothing left of the earlier '$earlierName' install: its program folder, Start menu folder or PATH entry."
    }
    Assert-InstalledIcon $entries[0].Id
    $null = Get-UninstallCommand $entries[0].Id

    # A new child process otherwise inherits the runner's old environment block.
    # Reconstruct the PATH a newly opened terminal would get from Windows.
    $originalPath = $env:Path
    try {
        $env:Path = (@([Environment]::GetEnvironmentVariable('Path', 'Machine'),
                [Environment]::GetEnvironmentVariable('Path', 'User')) | Where-Object { $_ }) -join ';'
        $actual = @(& (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -Command '
            $ErrorActionPreference = "Stop"
            (Get-Command aos.exe -CommandType Application).Source
            aos.exe --version
            exit $LASTEXITCODE
        ')
        if ($LASTEXITCODE -ne 0 -or $actual.Count -ne 2 -or $actual[0].Trim() -ne $installedExe -or
            ($actual[1].Trim() -split '\+', 2)[0] -cne $ExpectedVersion) {
            throw "New shell did not resolve the installed aos $ExpectedVersion`: $($actual -join ' | ')."
        }
    } finally { $env:Path = $originalPath }
    Write-Host "Native $Platform`: one '$productName' installed-apps entry, its Start menu and Uninstall shortcuts, their icon, machine PATH and aos $ExpectedVersion verified."
    $entries[0].Id
}

Assert-Clean 'before the test'
$core = [version]::Parse(($Version -split '-', 2)[0])
$releaseIsUpgrade = $core -eq [version]'255.255.65535'
$testVersion = if ($releaseIsUpgrade) { '255.255.65534-msi-test' }
    elseif ($core.Build -lt 65535) { "$($core.Major).$($core.Minor).$($core.Build + 1)-msi-test" }
    elseif ($core.Minor -lt 255) { "$($core.Major).$($core.Minor + 1).0-msi-test" }
    else { "$($core.Major + 1).0.0-msi-test" }
$testPublish = Join-Path $work 'publish'
$testMsi = Join-Path $work 'upgrade-test.msi'
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
dotnet publish (Join-Path $repoRoot 'src/AgentOS.Cli/AgentOS.Cli.csproj') --configuration Release `
    --runtime "win-$Platform" --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true "-p:Version=$testVersion" -p:ContinuousIntegrationBuild=true --output $testPublish
if ($LASTEXITCODE -ne 0) { throw "Test CLI publish failed ($LASTEXITCODE)." }
& (Join-Path $PSScriptRoot 'Build-Msi.ps1') -Platform $Platform -Version $testVersion `
    -BinaryDirectory $testPublish -OutputFile $testMsi

$firstMsi, $firstVersion, $secondMsi, $secondVersion = if ($releaseIsUpgrade) {
    $testMsi, $testVersion, $releasePath, $Version
} else {
    $releasePath, $Version, $testMsi, $testVersion
}

# The last published release goes in first, unless it is newer than what replaces it, which Windows Installer refuses.
$previousPath = $null
if ($PreviousMsi) {
    if ((Split-Path -Leaf $PreviousMsi) -notmatch '^aos-(\d+\.\d+\.\d+)') { throw "Cannot tell the version of $PreviousMsi." }
    $previousVersion = $Matches[1]
    if ([version] $previousVersion -le [version] ($firstVersion -split '-', 2)[0]) {
        $previousPath = (Resolve-Path -LiteralPath $PreviousMsi).Path
    } else {
        Write-Host "The last published release, $previousVersion, is newer than $firstVersion; installing over it is not exercised."
    }
} else {
    Write-Host 'No earlier release was given; installing over a published release is not exercised.'
}

try {
    if ($previousPath) {
        Invoke-Installer '/i' $previousPath 'previous'
        $earlier = @(Get-InstalledProduct)
        if ($earlier.Count -ne 1) { throw "Expected the last published release, $previousVersion, to add one installed-apps entry." }
        Write-Host "Native $Platform`: installed the last published release, $previousVersion, as '$($earlier[0].Name)'."
    }
    Invoke-Installer '/i' $firstMsi 'install'
    $oldId = Assert-Installed $firstVersion
    if ($previousPath -and $oldId -eq $earlier[0].Id) { throw 'Installing over the last published release did not replace it.' }
    Invoke-Installer '/i' $secondMsi 'upgrade'
    $newId = Assert-Installed $secondVersion
    if ($newId -eq $oldId) { throw 'Upgrade did not replace the old MSI product.' }
    Invoke-UninstallShortcut (Get-UninstallCommand $newId) 'uninstall'
    Assert-Clean 'after removing it with the Uninstall shortcut''s command'
    $over = if ($previousPath) { "install over $previousVersion, " } else { '' }
    Write-Host "Native $Platform`: $($over)install, in-place upgrade and complete removal with the Uninstall shortcut's command passed."
} finally {
    foreach ($entry in @(Get-InstalledProduct)) {
        try { Invoke-Installer '/x' $entry.Id 'cleanup' }
        catch { Write-Warning $_ }
    }
}
