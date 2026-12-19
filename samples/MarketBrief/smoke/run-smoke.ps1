<#
.SYNOPSIS
    Runs the Market Brief smoke test against a real OpenAI-compatible provider.

.DESCRIPTION
    Reads providers.json and quality.json from this folder: copies of the .example.json files with the model ids, families
    and prices filled in. Each provider key is read from the environment variable the providers file names. This script
    never prints a key and never writes one to a file. The Researcher searches the web with the tool in tools.json. The application's 10 USD money limit caps what the run can spend.
#>
param(
    [string] $Topic = "EU instant payments regulation",
    [string] $Execution = "smoke-" + (Get-Date -Format "yyyyMMdd-HHmmss")
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..\..")
$providers = Join-Path $PSScriptRoot "providers.json"
$quality = Join-Path $PSScriptRoot "quality.json"
$tools = Join-Path $PSScriptRoot "tools.json"

foreach ($file in @($providers, $quality)) {
    if (-not (Test-Path $file)) {
        throw "Missing $file. Copy the matching .example.json file in this folder and fill it in (see README.md)."
    }

    if ((Get-Content $file -Raw) -cmatch "REPLACE-") {
        throw "$file still has REPLACE placeholders. Fill in the model ids and model families first."
    }
}

$keyVariables = (Get-Content $providers -Raw | ConvertFrom-Json).offerings.PSObject.Properties.Value.apiKeyEnv | Sort-Object -Unique
foreach ($variable in $keyVariables) {
    if (-not [Environment]::GetEnvironmentVariable($variable)) {
        throw "Set the environment variable $variable to your provider key first. It is read from the environment, never from a file."
    }
}

Write-Host "Running Market Brief on '$Topic' as execution '$Execution'."
dotnet run --project (Join-Path $root "src/AgentOS.Cli") -- run --local (Join-Path $root "samples/MarketBrief/MarketBrief.aol") `
    --offering brief --input $Topic --providers $providers --quality $quality --tools $tools --execution $Execution
exit $LASTEXITCODE
