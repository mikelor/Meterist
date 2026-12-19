<#
.SYNOPSIS
    Pulls each tenant's recent Gemini assistant turns (who asked, in which mode, which model ran,
    the calls and tokens behind it) into the Meterist database. Run it by hand, or from Task
    Scheduler once you decide to schedule it (nothing registers it yet).

.DESCRIPTION
    This is the turn counterpart of RunScheduledExtraction.ps1, which does not pull turns.
    Google keeps the logs and traces that hold them for only 30 days, so a turn nobody pulled in
    that time is gone for good: running this regularly is what keeps the history.

    For each tenant it runs `turns pull --since <LookbackDays>d`. A pull is safe to repeat: turns
    are keyed by the vendor's trace id and a stored turn is never made worse by a later read. The
    overlap is deliberate: a turn whose trace had not arrived yet when it was first read is stored
    with its calls and tokens unknown, and a later pull fills it in. Each tenant is pulled
    separately and one failing does not stop the others. It writes everything to a dated log,
    turns-yyyy-MM-dd.log in -LogDir (a second run on the same day appends), and exits 0 only if
    every tenant's pull succeeded, so Task Scheduler's "Last Run Result" would be a real pass/fail.

    Use it only for test tenants: a tenant whose credential has PromptCapture on has the text of
    every prompt stored, unencrypted, in the Meterist database, and one without turn capture set
    up (no AppId in its credential) makes its pull fail.

    The default lookback is 3 days. After a longer gap (the script was not run for more than that)
    run it once with -LookbackDays 29, the most Google allows. The first pull of a busy tenant
    reads many pages of logs and traces, and waits out Google's read quota, so a 29-day catch-up
    can take a long time; a daily run of 3 days is small.

    Reads Google's logs and traces only; it changes nothing at Google. The only thing it writes is
    the Meterist database (and its log file). -DryRun reads the window and shows what would be
    stored, writing nothing.

.PARAMETER Tenants
    Tenant ids to pull. Defaults to the two onboarded tenants.

.PARAMETER LookbackDays
    How many days back to read (1 to 29). Defaults to 3.

.PARAMETER LogDir
    Where log files go. Defaults to %LOCALAPPDATA%\Meterist\logs.

.PARAMETER DryRun
    Read the window and show what would be stored, writing nothing to the database.

.EXAMPLE
    ./scripts/RunScheduledTurnPull.ps1

.EXAMPLE
    ./scripts/RunScheduledTurnPull.ps1 -LookbackDays 29
#>
param(
    [string[]]$Tenants = @("zelleri", "ecosync"),
    [ValidateRange(1, 29)][int]$LookbackDays = 3,
    [string]$LogDir = (Join-Path $env:LOCALAPPDATA "Meterist\logs"),
    [switch]$DryRun
)

$ErrorActionPreference = "Continue"

if (-not $Tenants -or $Tenants.Count -eq 0) { Write-Host "Give at least one tenant." -ForegroundColor Red; exit 1 }
foreach ($tenant in $Tenants) {
    # Tenant ids go into command lines, so only plain ones are accepted.
    if ($tenant -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$') {
        Write-Host "Tenant '$tenant' is not a plain tenant id (letters, digits, hyphens and underscores)." -ForegroundColor Red
        exit 1
    }
}

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$log = Join-Path $LogDir ("turns-{0}.log" -f (Get-Date).ToString("yyyy-MM-dd"))
$cli = Join-Path $PSScriptRoot "..\src\Meterist.Cli"
$failed = [System.Collections.Generic.List[string]]::new()

Start-Transcript -Path $log -Append | Out-Null
try {
    Write-Host ("[{0}] Meterist turn pull: the last {1} day(s), tenants: {2}{3}" -f (Get-Date -Format "s"), $LookbackDays, ($Tenants -join ", "), $(if ($DryRun) { " (dry run)" } else { "" }))

    foreach ($tenant in $Tenants) {
        Write-Host "`n=== $tenant ===" -ForegroundColor Cyan
        $pullArgs = @("turns", "pull", "--tenant", $tenant, "--since", "${LookbackDays}d")
        if ($DryRun) { $pullArgs += "--dry-run" }
        dotnet run --project $cli -- @pullArgs
        if ($LASTEXITCODE -ne 0) {
            $failed.Add($tenant)
            Write-Host "The turn pull for $tenant failed (exit code $LASTEXITCODE)." -ForegroundColor Red
        }
    }

    if ($failed.Count -eq 0) {
        $summary = "OK: turns were pulled for every tenant."
        $code = 0
    }
    else {
        $summary = "FAILED: the turn pull failed for " + ($failed -join ", ") + "."
        $code = 1
    }

    Write-Host ("`n[{0}] {1} (log: {2})" -f (Get-Date -Format "s"), $summary, $log)
}
finally {
    Stop-Transcript | Out-Null
}

exit $code
