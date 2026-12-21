<#
.SYNOPSIS
    Translates English into Bangla with the Translator sample.

.DESCRIPTION
    Run it alone to type or paste the English, one text after another. Or give it with -Text, or as a UTF-8 text file with
    -File. Reads providers.local.json and quality.local.json from this
    folder: copies of the .example.json files, filled in. The provider key is read from the environment. If it is not set there, the script
    asks for it with hidden typing and forgets it when it ends. It is never printed or saved.
    The translation is shown and saved to output/<execution>.txt. The application's 2 USD limit caps what each text can spend.
#>
param(
    [string] $Text,
    [string] $File,
    [string] $Execution
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..\..")
$providers = Join-Path $PSScriptRoot "providers.local.json"
$quality = Join-Path $PSScriptRoot "quality.local.json"

if ($Text -and $File) {
    throw "Give the English with -Text or with -File, not both."
}

$ask = -not $PSBoundParameters.ContainsKey("Text") -and -not $File

if ($File) {
    $Text = Get-Content $File -Raw -Encoding utf8
}

if (-not $ask -and [string]::IsNullOrWhiteSpace($Text)) {
    throw "There is no English text to translate."
}

foreach ($settings in @($providers, $quality)) {
    if (-not (Test-Path $settings)) {
        throw "Missing $settings. Copy the matching .example.json file in this folder and fill it in (see ../README.md)."
    }

    if ((Get-Content $settings -Raw) -cmatch "REPLACE-") {
        throw "$settings still has REPLACE placeholders. Fill in the model ids and model families first."
    }
}

$keyVariables = (Get-Content $providers -Raw | ConvertFrom-Json).offerings.PSObject.Properties.Value.apiKeyEnv | Sort-Object -Unique
# Reads lines until one that says END, so a pasted text may have empty lines. Null means there is nothing more to translate.
function Read-English {
    Write-Host "`nType or paste the English. Then type END on a line of its own to translate it, or QUIT to stop."
    $typed = [System.Collections.Generic.List[string]]::new()
    while ($true) {
        $line = Read-Host
        if ($null -eq $line -or $line.Trim() -ceq "QUIT") {
            return $null
        }

        if ($line.Trim() -ceq "END") {
            $english = ($typed -join "`n").Trim()
            if ($english) {
                return $english
            }

            Write-Host "There is no text yet. Type some, or QUIT to stop."
            continue
        }

        $typed.Add($line)
    }
}

# Translates one text, shows it and saves it. Returns whether it was published.
function Invoke-Translation([string] $English, [string] $Name) {
    Write-Host "Translating as execution '$Name'. This can take a few minutes."
    $lines = @(dotnet $app run --local (Join-Path $PSScriptRoot "../Translator.aol") `
        --offering translator --input $English --providers $providers --quality $quality --execution $Name)
    if ($LASTEXITCODE -ne 0) {
        return $false
    }

    # The run prints each work item's output under its heading, and then the events.
    $printed = $lines -join "`n"
    $found = [regex]::Match($printed, "(?s)\nwork translate by Translator\noffering [^\n]*\n(.*?)\nevent 1 Execution\.Started")
    if (-not $found.Success) {
        Write-Host $printed
        throw "The run finished, but its translation was not found in the output above."
    }

    $translation = $found.Groups[1].Value.Trim()
    $folder = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot "output")
    $saved = Join-Path $folder "$Name.txt"
    Set-Content $saved $translation -Encoding utf8BOM
    Write-Host "`n$translation`n"
    Write-Host "Drafts checked: $([regex]::Matches($printed, 'Quality\.GateDecided').Count). Saved to $saved"
    return $true
}

# The console's default code page has no Bangla letters, and would turn them into question marks.
$encoding = [Console]::OutputEncoding
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$asked = @()
try {
    # Built once here, so that each text does not wait for a build check.
    Write-Host "Preparing the translator."
    $app = dotnet build (Join-Path $root "src/AgentOS.Cli") --nologo -v q -getProperty:TargetPath -t:Build
    if ($LASTEXITCODE -ne 0) {
        Write-Host ($app -join "`n")
        throw "AgentOS could not be built, so nothing was translated."
    }

    foreach ($variable in $keyVariables) {
        if (-not [Environment]::GetEnvironmentVariable($variable)) {
            if ([Console]::IsInputRedirected) {
                throw "Set the environment variable $variable to your provider key first: there is no keyboard here to ask for it."
            }

            Write-Host "Your provider key ($variable) is not set. Paste it here and press Enter. It is hidden, and forgotten when this ends."
            $key = "$(Read-Host -MaskInput "Provider key")".Trim()
            if (-not $key) {
                throw "No provider key was given, so nothing was translated."
            }

            $asked += $variable
            [Environment]::SetEnvironmentVariable($variable, $key)
        }
    }

    for ($number = 1; ; $number++) {
        $english = $ask ? (Read-English) : $Text
        if (-not $english) {
            break
        }

        $name = $Execution ? $Execution : "translate-" + (Get-Date -Format "yyyyMMdd-HHmmss")
        if ($Execution -and $number -gt 1) {
            $name = "$Execution-$number"
        }

        $published = Invoke-Translation $english $name
        if (-not $ask) {
            exit ($published ? 0 : 1)
        }

        if (-not $published) {
            Write-Host "That text was not translated; the reason is above. You can try it again or enter another."
        }
    }
}
finally {
    foreach ($variable in $asked) {
        [Environment]::SetEnvironmentVariable($variable, $null)
    }

    [Console]::OutputEncoding = $encoding
}
