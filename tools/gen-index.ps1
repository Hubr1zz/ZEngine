#requires -Version 7
<#
.SYNOPSIS
  Regenerates docs/generated/代码索引.md from the source code (tools/ZIndex). Pass --check to only verify it is current.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet run --project (Join-Path $root 'tools/ZIndex/ZIndex.csproj') -c Debug -- @args
exit $LASTEXITCODE
