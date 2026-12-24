#requires -Version 7
<#
.SYNOPSIS
  Periodic audit (docs/性能与资源设计.md, section 7.2): the slow, environment-dependent checks that are not part of every
  tools/check.ps1 run. Run it weekly and before milestones. Items: check, aot, idle-cpu, gpu-budget, sim-cost, packages.
  Budgets come from tools/perf-budget.params. -Ref is passed on to check.ps1 (reference commit of the picture comparison).
.OUTPUTS
  <Out>/audit.txt with one line per item "audit: <item>: pass|FAIL <detail>" (failures followed by their log tail).
  The console shows only failures, then "audit: pass (Ns)" or "audit: N item(s) failed".
  Exit code: 0 pass, 1 an audit item failed, 3 the audit itself could not run (missing tools, script error).
#>
param([string]$Out = 'out/audit', [string]$Ref = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$timer = [Diagnostics.Stopwatch]::StartNew()
$invariant = [Globalization.CultureInfo]::InvariantCulture
$report = [Collections.Generic.List[string]]::new()
$failed = 0

function Add-Result([string]$Item, [bool]$Pass, [string]$Detail, $Log) {
    $status = if ($Pass) { 'pass' } else { 'FAIL' }
    $line = "audit: ${Item}: $status $Detail".TrimEnd()
    $report.Add($line)
    if ($Pass) { return }
    $script:failed++
    Write-Host $line
    $tail = @($Log | ForEach-Object { "  $_" } | Select-Object -Last 40)
    $tail | ForEach-Object { $report.Add($_); Write-Host $_ }
}

# Reads one key of a .params file (key = value, # comments); throws when it is missing or not a number.
function Get-ParamNumber([string]$Path, [string]$Key) {
    foreach ($raw in Get-Content -LiteralPath $Path -Encoding utf8) {
        $line = ($raw -split '#', 2)[0].Trim()
        if ($line -notmatch "^$([regex]::Escape($Key))\s*=\s*(.+)$") { continue }
        return [double]::Parse($Matches[1].Trim(), $invariant)
    }
    throw "$Path has no '$Key'"
}

try {
    Set-Location $root
    # the tools the audit starts (check.ps1, ZCompare) call git themselves: allow this one work tree for this process tree only
    if (-not $env:GIT_CONFIG_COUNT) {
        $env:GIT_CONFIG_COUNT = '1'
        $env:GIT_CONFIG_KEY_0 = 'safe.directory'
        $env:GIT_CONFIG_VALUE_0 = $root -replace '\\', '/'
    }
    $Out = [IO.Path]::GetFullPath((Join-Path $root $Out))
    New-Item -ItemType Directory -Force -Path $Out | Out-Null
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Write-Host 'audit: dotnet not found on PATH'; exit 3 }
    $budgetFile = Join-Path $root 'tools/perf-budget.params'
    $idleMax = Get-ParamNumber $budgetFile 'idle.cpu_fraction_max'
    $gpuMax = Get-ParamNumber $budgetFile 'gpu.frame_ms_max'
    $exe = Join-Path $root 'testbed/ZTestbed/bin/Debug/net10.0/ZTestbed.exe'

    # 1. check: the full gate; exit 2 (pictures differ from the reference) is not a failure of the audit, a human looks
    $log = & pwsh -NoProfile -File (Join-Path $root 'tools/check.ps1') @(if ($Ref) { '-Ref', $Ref }) 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    if ($code -eq 2) {
        Add-Result 'check' $true "(pictures need human review: $(Join-Path $root 'out/check/compare/review.html'))"
    }
    else {
        Add-Result 'check' ($code -eq 0) "(exit $code) $($log | Select-Object -Last 1)" $log
    }

    # 2. aot: Native AOT publish plus headless and window runs of the AOT binary
    $log = & pwsh -NoProfile -File (Join-Path $root 'tools/publish-aot.ps1') 2>&1 | ForEach-Object { "$_" }
    $published = $log | Where-Object { $_ -match '^publish-aot: published' } | Select-Object -First 1
    Add-Result 'aot' ($LASTEXITCODE -eq 0) "(exit $LASTEXITCODE) $published" $log

    # 3. idle-cpu: the window loop must sleep while minimized. 30 s: the measurement includes about 0.2 s of runtime
    # warm-up on other threads (background JIT) right after startup, which is 2 % of a 10 s window and would leave the
    # 5 % limit little room; the steady state is about 1.3 % of one core (measured 2026-12-20).
    if (-not (Test-Path $exe)) {
        Add-Result 'idle-cpu' $false "$exe not found (the check item builds it)"
    }
    else {
        $log = & $exe --scene triangle --start-minimized --exit-after 30 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
        $match = $log | Select-String -Pattern 'window: loop cpu (\d+) ms over (\d+) ms' | Select-Object -First 1
        if ($code -ne 0 -or -not $match) {
            Add-Result 'idle-cpu' $false "ZTestbed exited with $code without a 'window: loop cpu' line" $log
        }
        else {
            $cpuMs = [double]$match.Matches[0].Groups[1].Value
            $wallMs = [double]$match.Matches[0].Groups[2].Value
            $fraction = $cpuMs / [Math]::Max($wallMs, 1)
            $detail = [string]::Format($invariant, 'cpu {0:F0} ms over {1:F0} ms = {2:P1} of one core (max {3:P1})', $cpuMs, $wallMs, $fraction, $idleMax)
            Add-Result 'idle-cpu' ($fraction -le $idleMax) $detail $log
        }
    }

    # 4. gpu-budget: GPU frame time of every testbed scene at 1080p. The timed spans of run.json overlap, so only disjoint
    # ones that together cover the frame are added (testbed/ZTestbed/HeadlessRun.cs, src/ZEngine.Render/Gpu/GpuTimer.cs):
    #   frame = gpu_shadow_ms (first..last shadow pass) + gpu_geometry_to_present_ms (geometry pass start..present end)
    #         + gpu_s5_cull_ms + gpu_s5_grass_sim_ms + gpu_s5_water_sim_ms + gpu_s5_mesh_cull_ms (the compute passes before the shadow pass)
    # lighting, ssao, froxel, fog_apply, particle, taa, bloom and the S5 cards/hiz/grass/water/mesh_late spans lie inside
    # geometry..present, and gpu_froxel_fog_apply_bloom_ms is a sum of three of them; adding any of these would count twice.
    if (-not (Test-Path $exe)) {
        Add-Result 'gpu-budget' $false "$exe not found (the check item builds it)"
    }
    else {
        $frames = [Collections.Generic.List[string]]::new()
        $adapter = ''
        $over = 0
        $unmeasured = $false
        $gpuLog = @()
        $gpuError = ''
        foreach ($scene in Get-ChildItem (Join-Path $root 'testbed/assets') -Filter '*.scene' | Sort-Object Name) {
            $name = $scene.BaseName
            $benchDir = Join-Path $Out "bench/$name"
            $sceneArgs = @('--scene', $scene.FullName)
            $paramsFile = [IO.Path]::ChangeExtension($scene.FullName, '.params')
            if (Test-Path $paramsFile) { $sceneArgs += @('--params', $paramsFile) }
            $log = & $exe --headless --bench --frames 120 --size 1920x1080 @sceneArgs --out $benchDir 2>&1 | ForEach-Object { "$_" }
            $code = $LASTEXITCODE
            $runJson = Join-Path $benchDir 'run.json'
            if ($code -ne 0 -or -not (Test-Path $runJson)) {
                $gpuError = "$name`: ZTestbed exited with $code"
                $gpuLog = $log
                break
            }
            $run = Get-Content -LiteralPath $runJson -Raw | ConvertFrom-Json
            $adapter = $run.adapter
            if (-not $run.gpu_shadow_ms) {
                $unmeasured = $true
                break
            }
            $ms = $run.gpu_shadow_ms.avg + $run.gpu_geometry_to_present_ms.avg
            foreach ($span in 'gpu_s5_cull_ms', 'gpu_s5_grass_sim_ms', 'gpu_s5_water_sim_ms', 'gpu_s5_mesh_cull_ms') {
                if ($run.$span) { $ms += $run.$span.avg }
            }
            if ($ms -gt $gpuMax) { $over++ }
            $frames.Add([string]::Format($invariant, '{0} {1:F3} ms', $name, $ms))
        }
        if ($gpuError) { Add-Result 'gpu-budget' $false $gpuError $gpuLog }
        elseif ($unmeasured) { Add-Result 'gpu-budget' $true "(not measured: no GPU timestamps) on $adapter" }
        else {
            $detail = [string]::Format($invariant, '{0} (max {1:F1} ms) on {2}', ($frames -join ', '), $gpuMax, $adapter)
            Add-Result 'gpu-budget' ($over -eq 0) $detail
        }
    }

    # 5. sim-cost (information only): wall time per tick of the creature simulation and animation on the game's creature scene
    if (-not (Test-Path $exe)) {
        Add-Result 'sim-cost' $false "$exe not found (the check item builds it)"
    }
    else {
        $log = & $exe --headless --scene creatures --out (Join-Path $Out 'sim-cost') 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
        $cost = $log | Where-Object { $_ -like 'cost: *' } | Select-Object -First 1
        if ($code -ne 0 -or -not $cost) { Add-Result 'sim-cost' $false "ZTestbed exited with $code without a 'cost:' line" $log }
        else { Add-Result 'sim-cost' $true $cost }
    }

    # 6. packages: no known vulnerable package, direct or transitive
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    $log = dotnet list ZEngine.slnx package --vulnerable --include-transitive --format json 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $text = $log -join "`n"
    $offline = $text -match 'NU1301|service index|Unable to load|No such host|network'
    $brace = $text.IndexOf('{')
    if ($brace -lt 0 -or $code -ne 0) {
        if ($offline) { Add-Result 'packages' $true '(not checked: offline)' }
        else { Add-Result 'packages' $false "dotnet list package exited with $code" $log }
    }
    else {
        $json = $text.Substring($brace) | ConvertFrom-Json
        $problems = @($json.problems | Where-Object { $_.level -eq 'error' })
        $vulnerable = foreach ($project in $json.projects) {
            foreach ($framework in $project.frameworks) {
                foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
                    if (-not $package.vulnerabilities) { continue }
                    $severity = ($package.vulnerabilities | ForEach-Object severity | Sort-Object -Unique) -join '/'
                    "$($package.id) $($package.resolvedVersion) ($severity) in $([IO.Path]::GetFileName($project.path))"
                }
            }
        }
        $vulnerable = @($vulnerable | Sort-Object -Unique)
        if ($vulnerable.Count -gt 0) { Add-Result 'packages' $false "$($vulnerable.Count) vulnerable package(s)" $vulnerable }
        elseif ($problems.Count -gt 0 -and $offline) { Add-Result 'packages' $true '(not checked: offline)' }
        elseif ($problems.Count -gt 0) { Add-Result 'packages' $false 'dotnet list package reported problems' ($problems | ForEach-Object text) }
        else { Add-Result 'packages' $true "no vulnerable packages in $(@($json.projects).Count) project(s)" }
    }

    $report | Set-Content -LiteralPath (Join-Path $Out 'audit.txt') -Encoding utf8
    if ($failed -gt 0) {
        Write-Host "audit: $failed item(s) failed"
        exit 1
    }
    Write-Host ("audit: pass ({0:F1}s)" -f $timer.Elapsed.TotalSeconds)
    exit 0
}
catch {
    Write-Host "audit: error: $_"
    exit 3
}
