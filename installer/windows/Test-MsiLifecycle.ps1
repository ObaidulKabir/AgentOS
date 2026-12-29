[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string] $Platform,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $ReleaseMsi,
    [Parameter(Mandatory)][string] $WorkDirectory
)

$ErrorActionPreference = 'Stop'
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
if ($architecture -ne $Platform) { throw "Expected a native $Platform runner, got $architecture." }

$releasePath = (Resolve-Path -LiteralPath $ReleaseMsi).Path
$work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDirectory)
[void][IO.Directory]::CreateDirectory($work)
$programFiles = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
$installDir = Join-Path $programFiles 'Agent4World'
$installedExe = Join-Path $installDir 'aos.exe'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Agent4World\Agent4World.lnk'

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
                        if ($key.GetValue('DisplayName') -eq 'Agent4World') {
                            [pscustomobject]@{ Id = $id; Version = $key.GetValue('DisplayVersion') }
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

function Assert-Clean {
    if ((Test-Path -LiteralPath $installDir) -or (Test-Path -LiteralPath $shortcut) -or
        $installDir -in @(Get-MachinePathEntries) -or @(Get-InstalledProduct).Count -ne 0) {
        throw 'Expected no Agent4World program directory, shortcut, machine PATH entry or installed product.'
    }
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
    if ($entries.Count -ne 1 -or $entries[0].Version -ne ($ExpectedVersion -split '-', 2)[0]) {
        throw "Expected exactly one installed-app entry at the numeric version of $ExpectedVersion."
    }
    if ((-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) -or
        (-not (Test-Path -LiteralPath $shortcut -PathType Leaf)) -or
        @((Get-MachinePathEntries) | Where-Object { $_ -eq $installDir }).Count -ne 1) {
        throw 'Expected the installed executable, Start menu shortcut and exactly one machine PATH entry.'
    }
    Assert-InstalledIcon $entries[0].Id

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
    Write-Host "Native $Platform`: one Agent4World installed-app entry, Start menu shortcut, their icon, machine PATH and aos $ExpectedVersion verified."
    $entries[0].Id
}

Assert-Clean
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
try {
    Invoke-Installer '/i' $firstMsi 'install'
    $oldId = Assert-Installed $firstVersion
    Invoke-Installer '/i' $secondMsi 'upgrade'
    $newId = Assert-Installed $secondVersion
    if ($newId -eq $oldId) { throw 'Upgrade did not replace the old MSI product.' }
    Invoke-Installer '/x' $newId 'uninstall'
    Assert-Clean
    Write-Host "Native $Platform`: install, in-place upgrade and complete uninstall passed."
} finally {
    foreach ($entry in @(Get-InstalledProduct)) {
        try { Invoke-Installer '/x' $entry.Id 'cleanup' }
        catch { Write-Warning $_ }
    }
}
