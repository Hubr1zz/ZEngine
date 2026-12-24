#requires -Version 7
<#
.SYNOPSIS
  Regenerates docs/generated/能力清单.md, what the engine offers a game, from the code (tools/ZCapabilities). Pass --check to only verify it is current.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet run --project (Join-Path $root 'tools/ZCapabilities/ZCapabilities.csproj') -c Debug -- @args
exit $LASTEXITCODE
