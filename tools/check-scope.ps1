#requires -Version 7
<#
.SYNOPSIS
  Which part of tools/check.ps1 a set of changed files needs (check.ps1 -Fast). Dot-source this file.
.DESCRIPTION
  Test projects are not listed here: they follow from the project references in the .csproj files of ZEngine.slnx, so a new
  project or reference is covered without editing this file. Only files outside the projects need the rules below, and a
  file no rule knows runs everything. Design: docs/离线测试与检查入口.md section 6.7; tools/verify-check.ps1 tests the rules.
#>

# Text data: nothing compiles it, outside src/ and the test projects.
$scopeText = '.md', '.txt', '.todo', '.params', '.palette', '.materials', '.dressing', '.tiles', '.scene', '.prefab', '.world', '.field', '.replay', '.state', '.sound', '.particle'
# GPU tests, renders: only for the renderer and what it is built on.
$scopeGpu = 'ZEngine.Render', 'ZEngine.WebGPU'

function Read-ScopeProjects([string]$Root) {
    $files = [regex]::Matches((Get-Content (Join-Path $Root 'ZEngine.slnx') -Raw), 'Project Path="([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
    foreach ($file in $files) {
        $directory = [IO.Path]::GetDirectoryName($file) -replace '\\', '/'
        $xml = Get-Content (Join-Path $Root $file) -Raw
        $outside = [regex]::Matches($xml, 'Include="(\.\.[^"*]+)"') | ForEach-Object { [IO.Path]::GetRelativePath($Root, [IO.Path]::GetFullPath((Join-Path $Root $directory $_.Groups[1].Value))) -replace '\\', '/' }
        [pscustomobject]@{ Name = [IO.Path]::GetFileNameWithoutExtension($file); File = $file; Directory = "$directory/"; IsTest = $file.EndsWith('.Tests.csproj'); Uses = @($outside) }
    }
}

# Paths are relative to the repository, with forward slashes.
# Returns Code (false: only text changed), Tests (project files), AllTests, Gpu, and Unknown (files no rule knows).
function Get-CheckScope([string]$Root, [string[]]$Paths) {
    $projects = @(Read-ScopeProjects $Root)
    $build = Get-Content (Join-Path $Root 'Directory.Build.props') -Raw
    $affected = [Collections.Generic.HashSet[string]]::new()
    $unknown = [Collections.Generic.List[string]]::new()
    $code = $false
    $gpu = $false
    $allTests = $false
    foreach ($path in $Paths) {
        $extension = [IO.Path]::GetExtension($path)
        if ($extension -eq '.md' -or $path -match '^(docs|\.claude)/|^tools/[^/]+\.(ps1|py|params)$|^\.git(attributes|ignore)$') { continue }
        $owner = $projects | Where-Object { $path.StartsWith($_.Directory) } | Select-Object -First 1
        if ($path -match '^testbed/|^assets/|^games/[^/]+/assets/' -and $extension -in $scopeText) { continue }
        $code = $true
        if (-not $owner -or $path -match '^games/[^/]+/assets/') {
            $unknown.Add($path)
            continue
        }
        [void]$affected.Add($owner.File)
        $projects | Where-Object { $_.Uses -contains $path } | ForEach-Object { [void]$affected.Add($_.File) }
        # an edited GPU test must run itself
        if ($owner.Name -in $scopeGpu -or ($owner.IsTest -and (Select-String -LiteralPath (Join-Path $Root $path) -SimpleMatch 'Trait("Category", "Gpu")' -Quiet -ErrorAction SilentlyContinue))) { $gpu = $true }
        # the analyzers run on every project; tests read data files of any project by path, which no reference shows
        if ($build.Contains("$($owner.Name).csproj") -or $extension -notin '.cs', '.csproj') { $allTests = $true }
    }
    do {
        $before = $affected.Count
        $projects | Where-Object { $_.Uses | Where-Object { $affected.Contains($_) } } | ForEach-Object { [void]$affected.Add($_.File) }
    } while ($affected.Count -gt $before)
    $allTests = $allTests -or $unknown.Count -gt 0
    $tests = @($projects | Where-Object { $_.IsTest -and ($allTests -or $affected.Contains($_.File)) } | ForEach-Object File)
    return [pscustomobject]@{ Code = $code; Tests = $tests; AllTests = $tests.Count -eq @($projects | Where-Object IsTest).Count; Gpu = $gpu -or $unknown.Count -gt 0; Unknown = $unknown }
}

# Files that differ from the commit, uncommitted and untracked ones included; $null when git fails.
function Get-ChangedPaths([string]$Root, [string]$Commit) {
    $git = @('-C', $Root, '-c', "safe.directory=$($Root -replace '\\', '/')", '-c', 'core.quotepath=false')
    $encoding = [Console]::OutputEncoding
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new() # git prints names in UTF-8
    try {
        $changed = git @git diff --name-only --no-renames $Commit
        if ($LASTEXITCODE -ne 0) { return $null }
        $new = git @git ls-files --others --exclude-standard
        if ($LASTEXITCODE -ne 0) { return $null }
        return , @(@($changed) + @($new) | Where-Object { $_ } | Sort-Object -Unique)
    }
    finally { [Console]::OutputEncoding = $encoding }
}

# True when a file that goes into the build changed after the given time.
function Test-NewerSource([string]$Root, [datetime]$Time) {
    $folders = 'src', 'games', 'testbed/ZTestbed', 'tests', 'tools' | ForEach-Object { Join-Path $Root $_ }
    $files = @(Get-ChildItem $Root -File) + @(Get-ChildItem $folders -Directory | Where-Object Name -notin 'bin', 'obj', 'native', 'assets' | Get-ChildItem -Recurse -File) + @(Get-ChildItem $folders -File)
    return [bool]($files | Where-Object { $_.LastWriteTime -gt $Time -and $_.Extension -notin '.ps1', '.py', '.md' -and $_.FullName -notmatch '[\\/](bin|obj|native)[\\/]' } | Select-Object -First 1)
}
