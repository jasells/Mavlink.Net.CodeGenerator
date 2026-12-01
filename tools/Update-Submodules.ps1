<#
.SYNOPSIS
    Moves the external/ submodules to the latest commit of the branch each one tracks, and updates the
    "What this package bundles" table in the package README to match.

.DESCRIPTION
    For each submodule (all by default):
      1. Fetches its tracked branch: the `branch` set in .gitmodules (pymavlink: mavlink-net/split-layout),
         otherwise the remote's default branch (mavlink: master).
      2. If there is a newer commit, checks it out and lists what came in.
      3. Replaces the old commit hash and date in the README table row that names the old commit.
         BundledSourcesTests fails while the table and the submodules disagree, so the two move together.

    Nothing is staged or committed. Refuses to touch a submodule with uncommitted changes, or one checked
    out on a local branch that has commits its remote does not.

    After updating: run the tests, regenerate the vectors (tools/Generate-Vectors.ps1), bump
    [Release Version] in BuildInfo.txt (minor: a new XML snapshot or generator commit changes output),
    then commit the submodule pointers, README and vectors together.

.PARAMETER Submodule
    Paths of the submodules to update, e.g. external/mavlink. Default: every submodule in .gitmodules.

.PARAMETER Check
    Only report what would change; modify nothing.

.EXAMPLE
    ./tools/Update-Submodules.ps1 -Check
.EXAMPLE
    ./tools/Update-Submodules.ps1 -Submodule external/mavlink
#>
[CmdletBinding()]
param(
    [string[]] $Submodule,
    [switch] $Check
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$readme = Join-Path $repo 'src\MavLink.Net.CodeGen\README.md'

function Invoke-Git {
    param([string] $Directory, [Parameter(ValueFromRemainingArguments)] [string[]] $Arguments)
    # Collect stderr too: under Windows PowerShell a native stderr line would otherwise be an error record.
    $output = & git -C $Directory @Arguments 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) {
        throw "git -C $Directory $($Arguments -join ' ') failed:`n$($output -join "`n")"
    }
    return $output
}

# Submodule paths and their configured branches, from .gitmodules.
$paths = @(Invoke-Git $repo config -f .gitmodules --get-regexp '^submodule\..*\.path$' | ForEach-Object { ($_ -split ' ', 2)[1] })
if ($Submodule) {
    $wanted = $Submodule | ForEach-Object { $_.Replace('\', '/').TrimEnd('/') }
    $unknown = $wanted | Where-Object { $paths -notcontains $_ }
    if ($unknown) { throw "Not a submodule: $($unknown -join ', '). Submodules: $($paths -join ', ')" }
    $paths = $wanted
}

$readmeText = [IO.File]::ReadAllText($readme)
$readmeChanged = $false
$updated = @()

foreach ($path in $paths) {
    $dir = Join-Path $repo $path
    $name = (Invoke-Git $repo config -f .gitmodules --get-regexp '^submodule\..*\.path$' |
             Where-Object { ($_ -split ' ', 2)[1] -eq $path } | Select-Object -First 1) -replace '^submodule\.(.*)\.path .*$', '$1'

    Write-Host ""
    Write-Host "== $path" -ForegroundColor Cyan

    if (-not (Test-Path (Join-Path $dir '.git'))) {
        throw "$path is not checked out. Run: git submodule update --init"
    }

    # Tracked branch: .gitmodules, else the remote's default branch.
    $branch = & git -C $repo config -f .gitmodules --get "submodule.$name.branch" 2>$null
    if (-not $branch) {
        Invoke-Git $dir remote set-head origin --auto | Out-Null
        $branch = ((Invoke-Git $dir symbolic-ref --short refs/remotes/origin/HEAD) -replace '^origin/', '')
    }

    $dirty = @(Invoke-Git $dir status --porcelain --untracked-files=no --ignore-submodules=all)
    if ($dirty.Count -gt 0) {
        Write-Warning "$path has uncommitted changes; skipped. Commit, stash or discard them first:`n$($dirty -join "`n")"
        continue
    }

    $recorded = ((Invoke-Git $repo ls-tree HEAD $path) -split '\s+')[2]
    Write-Host "branch:   $branch"
    Write-Host "recorded: $recorded"

    Invoke-Git $dir fetch --quiet origin $branch | Out-Null
    $latest = (Invoke-Git $dir rev-parse FETCH_HEAD).Trim()

    if ($latest -eq $recorded) {
        Write-Host "up to date."
        continue
    }

    # What came in. A rewritten (force-pushed) branch has no simple range, so say so instead.
    & git -C $dir merge-base --is-ancestor $recorded $latest 2>$null
    if ($LASTEXITCODE -eq 0) {
        $log = @(Invoke-Git $dir log --oneline --no-decorate "$recorded..$latest")
        Write-Host "latest:   $latest  ($($log.Count) new commit(s))"
        $log | Select-Object -First 25 | ForEach-Object { Write-Host "  $_" }
        if ($log.Count -gt 25) { Write-Host "  ... and $($log.Count - 25) more" }
    }
    else {
        Write-Host "latest:   $latest"
        Write-Warning "$branch was rewritten (force-pushed): $($recorded.Substring(0, 8)) is not an ancestor of the new tip."
    }

    if ($Check) { continue }

    # Keep a submodule that is on the tracked local branch attached to it, unless that branch has
    # unpushed commits; otherwise check out the new commit detached, as `git submodule update` does.
    $current = & git -C $dir symbolic-ref --short -q HEAD 2>$null
    if ($current -eq $branch) {
        $unpushed = @(Invoke-Git $dir rev-list "FETCH_HEAD..$branch")
        if ($unpushed.Count -gt 0) {
            Write-Warning "$path : local branch $branch has $($unpushed.Count) commit(s) not on origin; skipped. Push or drop them first."
            continue
        }
        Invoke-Git $dir checkout --quiet -B $branch FETCH_HEAD | Out-Null
    }
    else {
        Invoke-Git $dir checkout --quiet --detach $latest | Out-Null
    }

    # README: the row naming the old commit gets the new commit and its date.
    $date = (Invoke-Git $dir log -1 --format=%ad --date=short $latest).Trim()
    $lines = $readmeText -split "`n"
    $rows = @(for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match "^\|.*$recorded") { $i } })
    if ($rows.Count -eq 1) {
        $i = $rows[0]
        $lines[$i] = ($lines[$i] -replace $recorded, $latest) -replace '\|\s*\d{4}-\d{2}-\d{2}\s*\|(\s*)$', "| $date |`$1"
        $readmeText = $lines -join "`n"
        $readmeChanged = $true
        Write-Host "README:   row updated to $($latest.Substring(0, 8)) ($date)"
    }
    else {
        Write-Warning "README: expected one table row naming $recorded, found $($rows.Count). Update the table by hand."
    }

    $updated += $path
}

if ($readmeChanged) {
    # Preserve the file's encoding style: UTF-8 without BOM.
    [IO.File]::WriteAllText($readme, $readmeText, (New-Object Text.UTF8Encoding($false)))
}

Write-Host ""
if ($Check) {
    Write-Host "Check only: nothing was changed." -ForegroundColor Yellow
}
elseif ($updated.Count -eq 0) {
    Write-Host "Nothing to update." -ForegroundColor Green
}
else {
    Write-Host "Updated: $($updated -join ', '). Nothing is staged or committed. Next:" -ForegroundColor Green
    Write-Host "  dotnet test --solution MavLink.Net.CodeGen.slnx      # includes the README/submodule check"
    Write-Host "  ./tools/Generate-Vectors.ps1                          # vectors from the new XML/generator"
    Write-Host "  bump [Release Version] in BuildInfo.txt (minor)"
    Write-Host "  git add $($updated -join ' ') src/MavLink.Net.CodeGen/README.md vectors BuildInfo.txt"
}
