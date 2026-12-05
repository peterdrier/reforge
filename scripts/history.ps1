<#
.SYNOPSIS
    Builds a reforge history: one `snapshot --by-assembly` per sampled commit, appended to a CSV.

.DESCRIPTION
    Samples the commit history of -Repo weekly for -Weeks weeks back from today, then monthly back
    to -Since (default: the first commit). For each sampled date it takes the last first-parent
    commit before the end of that day and, in a separate git worktree (your working copy is never
    touched):

      1. checks the commit out and deletes every untracked file (git clean -ffdx), so no bin/, obj/
         or packages/ from another era leaks in
      2. deletes global.json when it pins an SDK that is not installed
      3. restores: nuget.exe restore (or msbuild -t:restore -p:RestorePackagesConfig=true) when any
         packages.config exists, then msbuild -restore for legacy (non-SDK) projects or
         dotnet restore otherwise
      4. builds: msbuild for legacy solutions, dotnet build --no-restore otherwise
      5. runs reforge snapshot --by-assembly --append <Output>

    Every step's exit code is checked. A failed restore or build, or a snapshot that refuses a
    degraded build (exit 2), skips the date: one line goes to the skipped log with the step and the
    reason, and reforge's output is kept under <Output>-logs. After each snapshot the new rows are
    read back and must all say clean=true; any that do not are removed and the date is logged as
    skipped. No row from an unclean build stays in the history.

    Re-running resumes: a commit already in the CSV or in the skipped log is not done again
    (-RetrySkipped retries the skipped ones).

.EXAMPLE
    ./history.ps1 -Repo C:\src\App -Solution App.sln -Output C:\history\app.csv

.EXAMPLE
    ./history.ps1 -Repo C:\src\App -Solution src\App.Score.slnf -Output app.csv -Weeks 26 -Since 2018-01-01
#>
[CmdletBinding()]
param(
    # The repository to sample. Only read: the work happens in a separate worktree.
    [Parameter(Mandatory)] [string] $Repo,
    # Solution (.sln, .slnx or .slnf), relative to the repository root.
    [Parameter(Mandatory)] [string] $Solution,
    # History CSV. Created with a header if missing; appended to otherwise.
    [Parameter(Mandatory)] [string] $Output,
    # Weekly samples back from today, before switching to monthly.
    [int] $Weeks = 52,
    # Oldest date to sample. Default: the date of the first commit.
    [datetime] $Since,
    # The branch or commit to walk back from. Resolved once at the start.
    [string] $Ref = 'HEAD',
    # Skipped-dates log. Default: <Output name>-skipped.csv next to the output.
    [string] $SkippedLog,
    # Where the worktree goes. Default: a fresh folder under the temp directory.
    [string] $Worktree,
    # The reforge command (a path or a name on PATH).
    [string] $Reforge = 'reforge',
    # MSBuild.exe for legacy solutions. Default: msbuild on PATH, else the newest found by vswhere.
    [string] $MSBuild,
    [string] $Configuration = 'Debug',
    # Extra arguments for reforge snapshot, e.g. @('--no-score').
    [string[]] $ReforgeArgs = @(),
    # Retry commits the skipped log already lists.
    [switch] $RetrySkipped,
    # Leave the worktree in place at the end (it is removed by default).
    [switch] $KeepWorktree
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

if ($ReforgeArgs -contains '--allow-degraded') {
    throw '--allow-degraded is not allowed here: the history must never hold a row from an unclean build.'
}

$Repo = (Resolve-Path $Repo).Path
$Output = [IO.Path]::GetFullPath($Output)
if (-not $SkippedLog) {
    $SkippedLog = Join-Path ([IO.Path]::GetDirectoryName($Output)) ([IO.Path]::GetFileNameWithoutExtension($Output) + '-skipped.csv')
}
$SkippedLog = [IO.Path]::GetFullPath($SkippedLog)
$LogDir = Join-Path ([IO.Path]::GetDirectoryName($Output)) ([IO.Path]::GetFileNameWithoutExtension($Output) + '-logs')
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
if (-not $Worktree) { $Worktree = Join-Path ([IO.Path]::GetTempPath()) ('reforge-history-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }
$Worktree = [IO.Path]::GetFullPath($Worktree)

# --- helpers ---------------------------------------------------------------------------------

# Runs a native command with its output (stdout and stderr) going to a log file. Returns the exit
# code. Stderr must not become a terminating error under 'Stop', so the preference is relaxed here.
function Invoke-Logged([string] $Log, [string] $Exe, [string[]] $Arguments, [string] $WorkDir) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    Push-Location $WorkDir
    try {
        "> $Exe $($Arguments -join ' ')" | Out-File -FilePath $Log -Append -Encoding utf8
        & $Exe @Arguments 2>&1 | ForEach-Object { "$_" } | Out-File -FilePath $Log -Append -Encoding utf8
        return $LASTEXITCODE
    }
    finally {
        Pop-Location
        $ErrorActionPreference = $saved
    }
}

function Invoke-Git([string[]] $Arguments) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & git @Arguments 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $($out -join ' ')" }
        return $out
    }
    finally { $ErrorActionPreference = $saved }
}

# The first line of a log that looks like a cause, for the skipped log's reason column.
function Get-Reason([string] $Log) {
    $lines = Get-Content -Path $Log -ErrorAction SilentlyContinue
    if (-not $lines) { return '' }
    $hit = $lines | Where-Object { $_ -match '^ERROR:|\berror\b|\bCS\d{4}\b|NU\d{4}|MSB\d{4}|not found|failed' } | Select-Object -First 1
    if (-not $hit) { $hit = $lines | Select-Object -Last 1 }
    return ($hit.Trim() -replace '\s+', ' ')
}

function ConvertTo-CsvCell([string] $Value) {
    if ($Value -match '[,"\r\n]') { return '"' + ($Value -replace '"', '""') + '"' }
    return $Value
}

# UTF-8 without a byte order mark, which Windows PowerShell's -Encoding utf8 would add.
$Utf8 = New-Object System.Text.UTF8Encoding($false)

function Write-Skipped([string] $Date, [string] $Sha, [string] $Step, [int] $ExitCode, [string] $Reason) {
    if (-not (Test-Path $SkippedLog)) {
        [IO.File]::AppendAllText($SkippedLog, "date,commit,step,exit_code,reason`n", $Utf8)
    }
    [IO.File]::AppendAllText($SkippedLog, ((@($Date, $Sha, $Step, $ExitCode, (ConvertTo-CsvCell $Reason)) -join ',') + "`n"), $Utf8)
    Write-Host "  SKIPPED ($Step, exit $ExitCode): $Reason" -ForegroundColor Yellow
}

# Commits a CSV already holds, read from its 'commit' column.
function Get-Commits([string] $Path) {
    $set = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    if (Test-Path $Path) {
        foreach ($row in (Import-Csv -Path $Path)) { if ($row.commit) { [void]$set.Add($row.commit) } }
    }
    return , $set
}

function Find-MSBuild {
    if ($MSBuild) { return $MSBuild }
    $onPath = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ($pf86) {
        $vswhere = Join-Path $pf86 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path $vswhere) {
            $found = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
            if ($found) { return $found }
        }
    }
    return $null
}

# A legacy project is one MSBuild has to build the old way: packages.config, or a csproj with no SDK.
function Test-Legacy([string] $Root) {
    if (Get-ChildItem -Path $Root -Recurse -File -Filter packages.config -ErrorAction SilentlyContinue | Select-Object -First 1) { return $true }
    foreach ($proj in Get-ChildItem -Path $Root -Recurse -File -Filter *.csproj -ErrorAction SilentlyContinue) {
        $text = Get-Content -Raw -Path $proj.FullName
        if ($text -notmatch '<Project[^>]*\sSdk\s*=' -and $text -notmatch '<Sdk\s' -and $text -notmatch 'Sdk\.props') { return $true }
    }
    return $false
}

# nuget.exe cannot restore a .slnf; the solution it filters lists every project it needs.
function Get-RestoreSolution([string] $Path) {
    if ([IO.Path]::GetExtension($Path) -ne '.slnf') { return $Path }
    $filter = Get-Content -Raw -Path $Path | ConvertFrom-Json
    return [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetDirectoryName($Path)) $filter.solution.path))
}

# --- the dates -------------------------------------------------------------------------------

$tip = (Invoke-Git @('-C', $Repo, 'rev-parse', '--verify', "$Ref^{commit}")) | Select-Object -First 1
if (-not $Since) {
    $first = (Invoke-Git @('-C', $Repo, 'log', '--reverse', '--format=%cs', $tip)) | Select-Object -First 1
    $Since = [datetime]::ParseExact($first, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
}

$today = (Get-Date).Date
$dates = New-Object System.Collections.Generic.List[datetime]
for ($i = 0; $i -lt $Weeks; $i++) { $dates.Add($today.AddDays(-7 * $i)) }
$monthly = $today.AddDays(-7 * $Weeks)
while ($monthly -ge $Since.Date) { $dates.Add($monthly); $monthly = $monthly.AddMonths(-1) }
$dates = @($dates | Where-Object { $_ -ge $Since.Date })

$done = Get-Commits $Output
$skipped = if ($RetrySkipped) { Get-Commits '' } else { Get-Commits $SkippedLog }
$seen = New-Object 'System.Collections.Generic.HashSet[string]'
$slnInTree = Join-Path $Worktree $Solution

Write-Host "Sampling $($dates.Count) dates from $($dates[0].ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)) back to $($dates[-1].ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)) on $tip"
Write-Host "Worktree: $Worktree"

Invoke-Git @('-C', $Repo, 'worktree', 'add', '--detach', '--force', $Worktree, $tip) | Out-Null
$counts = @{ added = 0; skipped = 0; known = 0 }
try {
    foreach ($date in $dates) {
        $day = $date.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
        $sha = (Invoke-Git @('-C', $Repo, 'rev-list', '-1', '--first-parent', "--before=$day 23:59:59", $tip)) | Select-Object -First 1
        if (-not $sha) { Write-Host "$day  no commit before this date; stopping"; break }
        if (-not $seen.Add($sha)) { continue }  # same commit as a later sampled date
        if ($done.Contains($sha) -or $skipped.Contains($sha)) { $counts.known++; continue }

        Write-Host "$day  $($sha.Substring(0, 10))"
        $log = Join-Path $LogDir "$day-$($sha.Substring(0, 10))"

        Invoke-Git @('-C', $Worktree, 'checkout', '-q', '--force', '--detach', $sha) | Out-Null
        Invoke-Git @('-C', $Worktree, 'clean', '-q', '-ffdx') | Out-Null

        if (-not (Test-Path $slnInTree)) {
            Write-Skipped $day $sha 'solution' 0 "$Solution does not exist at this commit"; $counts.skipped++; continue
        }

        # A global.json pinning an SDK that is not installed makes every dotnet call fail.
        $globalJson = Join-Path $Worktree 'global.json'
        if (Test-Path $globalJson) {
            $code = Invoke-Logged "$log-sdk.log" 'dotnet' @('--version') $Worktree
            if ($code -ne 0) { Remove-Item $globalJson -Force; Write-Host '  removed global.json (pinned SDK not installed)' }
        }

        $legacy = Test-Legacy $Worktree
        $hasPackagesConfig = [bool](Get-ChildItem -Path $Worktree -Recurse -File -Filter packages.config -ErrorAction SilentlyContinue | Select-Object -First 1)
        $msbuildExe = if ($legacy) { Find-MSBuild } else { $null }
        if ($legacy -and -not $msbuildExe) {
            Write-Skipped $day $sha 'restore' 0 'legacy projects need MSBuild (Visual Studio or Build Tools); none found'; $counts.skipped++; continue
        }

        # Restore. packages.config first: SDK-style restore does not read it.
        $failed = $false
        if ($hasPackagesConfig) {
            $nuget = Get-Command nuget -ErrorAction SilentlyContinue
            $code = if ($nuget) {
                Invoke-Logged "$log-restore.log" $nuget.Source @('restore', (Get-RestoreSolution $slnInTree), '-NonInteractive') $Worktree
            } else {
                Invoke-Logged "$log-restore.log" $msbuildExe @($slnInTree, '-t:restore', '-p:RestorePackagesConfig=true', '-nologo', '-v:m') $Worktree
            }
            if ($code -ne 0) { Write-Skipped $day $sha 'restore' $code (Get-Reason "$log-restore.log"); $counts.skipped++; $failed = $true }
        }
        if (-not $failed) {
            $code = if ($legacy) {
                Invoke-Logged "$log-restore.log" $msbuildExe @($slnInTree, '-t:restore', '-nologo', '-v:m') $Worktree
            } else {
                Invoke-Logged "$log-restore.log" 'dotnet' @('restore', $slnInTree, '-v', 'q') $Worktree
            }
            if ($code -ne 0) { Write-Skipped $day $sha 'restore' $code (Get-Reason "$log-restore.log"); $counts.skipped++; $failed = $true }
        }
        if ($failed) { continue }

        # Build. Generated code (XAML, resources, source generators) only exists after one.
        $code = if ($legacy) {
            Invoke-Logged "$log-build.log" $msbuildExe @($slnInTree, '-m', '-nologo', '-v:m', "-p:Configuration=$Configuration") $Worktree
        } else {
            Invoke-Logged "$log-build.log" 'dotnet' @('build', $slnInTree, '--no-restore', '-nologo', '-v', 'q', '-c', $Configuration) $Worktree
        }
        if ($code -ne 0) { Write-Skipped $day $sha 'build' $code (Get-Reason "$log-build.log"); $counts.skipped++; continue }

        # Snapshot. Exit 2 is reforge refusing a degraded build; it writes no row then.
        $code = Invoke-Logged "$log-reforge.log" $Reforge (@('snapshot', '--by-assembly', '--solution', $slnInTree, '--append', $Output) + $ReforgeArgs) $Worktree
        if ($code -ne 0) {
            $step = if ($code -eq 2) { 'degraded' } else { 'reforge' }
            Write-Skipped $day $sha $step $code (Get-Reason "$log-reforge.log"); $counts.skipped++; continue
        }

        # Read the rows back. Reforge refuses unclean builds itself; this makes sure of it.
        $rows = @(Import-Csv -Path $Output | Where-Object { $_.commit -eq $sha })
        $unclean = @($rows | Where-Object { $_.clean -ne 'true' })
        if ($rows.Count -eq 0 -or $unclean.Count -gt 0) {
            $keep = @(Get-Content -Path $Output | Where-Object { $_ -notmatch [regex]::Escape(",$sha,") })
            [IO.File]::WriteAllLines($Output, [string[]]$keep, $Utf8)
            $reason = if ($rows.Count -eq 0) { 'snapshot exited 0 but appended no row' } else { "$($unclean.Count) row(s) not clean; removed" }
            Write-Skipped $day $sha 'verify' 0 $reason; $counts.skipped++; continue
        }
        $counts.added++
    }
}
finally {
    if (-not $KeepWorktree) {
        Invoke-Git @('-C', $Repo, 'worktree', 'remove', '--force', $Worktree) | Out-Null
    }
}

Write-Host "Done: $($counts.added) added, $($counts.skipped) skipped, $($counts.known) already recorded. History: $Output  Skipped: $SkippedLog"
