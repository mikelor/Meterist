<#
.SYNOPSIS
    Generates every client report in one go: for each tenant a weekly report and a monthly
    report over the whole window, and a month-to-date report that includes the Model usage
    section, and optionally the prompt-level evaluator report for the month so far. Optionally
    refreshes the stored assistant turns first.

.DESCRIPTION
    For each tenant (default zelleri and ecosync) it writes, to the output folder (default
    the repo's artifacts folder):

      <tenant>-<to>.html                       weekly spend table, from -From to -To
      <tenant>-<to>-monthly.html               the same window, grouped by calendar month
      model-usage\<tenant>-<to>-model-usage-mtd.html
                                               the month so far (the month that -To is in, from
                                               its first day to -To), with the opt-in Model usage
                                               section (counts only: no prompt, no person)
      evaluation\turns-<tenant>-<to>-mtd.html   with -EvaluatorReports only: the evaluator report
                                               (`turns report`) for the same month so far, one
                                               row per assistant turn with its user, models and
                                               prompt. Never for a client.

    <to> is the -To date as yyyy-MM-dd. -To defaults to yesterday, the last complete day. The
    reports only read the database: run RunScheduledExtraction.ps1 first (the daily task does)
    so it holds the days you want. A coverage check over the window runs first and prints any
    missing day on a seat-priced vendor, because a gap silently understates a report.

    "What changed since the last report" works as for a single report, with two details this
    script takes care of:
      * The weekly and monthly report of one tenant are both compared with the newest earlier
        report of that tenant, chosen before anything is generated. (Left alone, the monthly one
        would be compared with the weekly one written seconds earlier and show nothing.)
      * The month-to-date reports go in their own folder (model-usage), so their short windows
        never become the baseline of the full reports.

    The Model usage section and the evaluator reports read the assistant turns already stored
    (`turns pull`), which the daily run does not refresh. Add -PullTurns to run `turns pull` for
    the month so far first;
    that reads Google's logs and traces (slow when a tenant has many turns, and it waits out
    Google's read quota), so it is off by default. A tenant with no turn capture set up makes the
    pull fail, which is reported but does not stop the reports.

    The reports hold client financial data, and the model-usage ones hold counts of a client's
    assistant use: they stay under the git-ignored artifacts folder and are never committed. The
    evaluator reports hold user identities and prompt text: they are for the evaluation team
    only and must never be sent to a client.

    Exit code: 0 when everything was written, 1 when a report could not be generated, 2 when
    every report was written but -FailOnDecrease found a figure that fell since the last report.

.PARAMETER Tenants
    Tenant ids. Defaults to zelleri and ecosync.

.PARAMETER From
    First day of the full-window reports, yyyy-MM-dd. Defaults to 2026-07-01.

.PARAMETER To
    Last day, yyyy-MM-dd. Defaults to yesterday.

.PARAMETER OutDir
    Output folder. Defaults to the repo's artifacts folder.

.PARAMETER PullTurns
    Run `turns pull` for each tenant for the month so far before the model-usage and evaluator
    reports.

.PARAMETER EvaluatorReports
    Also write the evaluator report (`turns report`) for each tenant for the month so far, to
    the evaluation folder. It holds user identities and prompts: never send it to a client.

.PARAMETER SkipModelUsage
    Leave out the month-to-date model-usage reports. (A turn pull still runs with -PullTurns
    when -EvaluatorReports is given.)

.PARAMETER FailOnDecrease
    Exit with code 2 when a report shows a figure that fell since the previous report. The
    reports are still written.

.PARAMETER DryRun
    Print what would run and run nothing.

.EXAMPLE
    ./scripts/Generate-ClientReports.ps1

.EXAMPLE
    ./scripts/Generate-ClientReports.ps1 -PullTurns -To 2026-12-31

.EXAMPLE
    ./scripts/Generate-ClientReports.ps1 -PullTurns -EvaluatorReports
#>
param(
    [string[]]$Tenants = @("zelleri", "ecosync"),
    [string]$From = "2026-07-01",
    [string]$To = (Get-Date).AddDays(-1).ToString("yyyy-MM-dd"),
    [string]$OutDir = (Join-Path $PSScriptRoot "..\artifacts"),
    [switch]$PullTurns,
    [switch]$EvaluatorReports,
    [switch]$SkipModelUsage,
    [switch]$FailOnDecrease,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$culture = [System.Globalization.CultureInfo]::InvariantCulture
$cli = (Resolve-Path (Join-Path $PSScriptRoot "..\src\Meterist.Cli")).Path
$startedAt = Get-Date

function Stop-Script([string]$message) {
    Write-Host $message -ForegroundColor Red
    exit 1
}

function ConvertTo-Day([string]$text, [string]$name) {
    $parsed = [datetime]::MinValue
    if (-not [datetime]::TryParseExact($text, "yyyy-MM-dd", $culture, [System.Globalization.DateTimeStyles]::None, [ref]$parsed)) {
        Stop-Script "$name '$text' is not a date in the form yyyy-MM-dd."
    }

    return $parsed
}

$fromDay = ConvertTo-Day $From "-From"
$toDay = ConvertTo-Day $To "-To"
if ($fromDay -gt $toDay) { Stop-Script "-From ($From) is after -To ($To)." }
if (-not $Tenants -or $Tenants.Count -eq 0) { Stop-Script "Give at least one tenant." }
foreach ($tenant in $Tenants) {
    # Tenant ids go into command lines and file names, so only plain ones are accepted.
    if ($tenant -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$') { Stop-Script "Tenant '$tenant' is not a plain tenant id (letters, digits, hyphens and underscores)." }
}

$monthStart = Get-Date -Year $toDay.Year -Month $toDay.Month -Day 1 -Hour 0 -Minute 0 -Second 0 -Millisecond 0
if ($monthStart -lt $fromDay) { $monthStart = $fromDay }
$monthStartText = $monthStart.ToString("yyyy-MM-dd", $culture)
$outDirFull = [System.IO.Path]::GetFullPath($OutDir)
$modelUsageDir = Join-Path $outDirFull "model-usage"
$evaluationDir = Join-Path $outDirFull "evaluation"

# The newest earlier report of one tenant: the manifest Meterist itself would pick for it. Chosen up front, so that
# a report generated later in this run can never be mistaken for "the previous report".
function Find-Baseline([string]$Directory, [string]$Tenant) {
    if (-not (Test-Path -LiteralPath $Directory)) { return $null }
    $files = Get-ChildItem -LiteralPath $Directory -Filter "*.manifest.*.json" -File | Sort-Object `
        @{ Expression = { [System.IO.Path]::GetFileNameWithoutExtension($_.Name).Split('.')[-1] }; Descending = $true },
        @{ Expression = { $_.Name }; Descending = $true }
    foreach ($file in $files) {
        try { $manifest = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json } catch { continue }
        if ($manifest.version -ne 1) { continue }
        $ids = @($manifest.tenants | ForEach-Object { $_.tenantId })
        if ($ids.Count -eq 1 -and $ids[0] -ieq $Tenant) { return $file.FullName }
    }

    return $null
}

$results = [System.Collections.Generic.List[object]]::new()

function Invoke-Meterist([string[]]$CliArgs) {
    $shown = "meterist " + ($CliArgs -join " ")
    if ($DryRun) {
        Write-Host "[dry run] $shown"
        return 0
    }

    Write-Host "> $shown" -ForegroundColor DarkGray
    & dotnet run --no-build --project $cli -- @CliArgs | Out-Host
    return $LASTEXITCODE
}

function Add-ReportResult([string]$Name, [string]$Path, [int]$ExitCode, [bool]$CanDecrease = $true) {
    $written = (-not $DryRun) -and (Test-Path -LiteralPath $Path) -and ((Get-Item -LiteralPath $Path).LastWriteTime -ge $startedAt)
    $status = if ($DryRun) { "dry run" }
        elseif ($ExitCode -eq 0) { "written" }
        elseif ($CanDecrease -and $FailOnDecrease -and $written) { "written, a figure fell" }
        else { "FAILED" }
    $results.Add([pscustomobject]@{ Report = $Name; Status = $status; File = (Split-Path -Leaf $Path) })
}

function New-Report([string]$Name, [string[]]$ReportTenants, [string]$ReportFrom, [string]$Path, [string[]]$Extra) {
    $cliArgs = @("report", "generate")
    foreach ($t in $ReportTenants) { $cliArgs += @("--tenant", $t) }
    $cliArgs += @("--from", $ReportFrom, "--to", $To, "--out", $Path) + $Extra
    if ($FailOnDecrease) { $cliArgs += "--fail-on-decrease" }
    $code = Invoke-Meterist $cliArgs
    Add-ReportResult $Name $Path $code
}

# Meterist writes UTF-8 (the box-drawing tables). The output of the commands below is read back through the console's output encoding, which on Windows
# is an OEM code page by default and turns the table borders into "ΓöÇ". So read it as UTF-8, and put the setting back when the script ends.
$previousEncoding = [Console]::OutputEncoding
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {

Write-Host ("Reports for {0}, {1} to {2}; month so far from {3}.`n" -f ($Tenants -join ", "), $From, $To, $monthStartText)

if (-not $DryRun) {
    # Built once, so each command below starts at once and a build error shows here, not nine times.
    Write-Host "Building Meterist..." -ForegroundColor DarkGray
    & dotnet build $cli --nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { Stop-Script "The build failed, so no report was generated." }
}

Write-Host "`n=== Coverage check (a missing day on a seat-priced vendor understates a report) ===" -ForegroundColor Cyan
$tenantArgs = @(); foreach ($t in $Tenants) { $tenantArgs += @("--tenant", $t) }
$coverageCode = Invoke-Meterist (@("audit", "coverage") + $tenantArgs + @("--from", $From, "--to", $To))
if ($coverageCode -ne 0) {
    Write-Host "The coverage check found missing days (above). The reports are generated anyway, but a vendor with a gap shows low totals." -ForegroundColor Yellow
}

foreach ($tenant in $Tenants) {
    Write-Host "`n=== $tenant ===" -ForegroundColor Cyan
    $baseline = Find-Baseline $outDirFull $tenant
    $compare = if ($baseline) { @("--compare-to", $baseline) } else { @() }
    if ($baseline) { Write-Host ("Compared with the earlier report {0}" -f (Split-Path -Leaf $baseline)) -ForegroundColor DarkGray }
    else { Write-Host "No earlier report of $tenant in $outDirFull to compare with." -ForegroundColor DarkGray }

    New-Report "$tenant weekly" @($tenant) $From (Join-Path $outDirFull "$tenant-$To.html") (@("--period", "week") + $compare)
    New-Report "$tenant monthly" @($tenant) $From (Join-Path $outDirFull "$tenant-$To-monthly.html") (@("--period", "month") + $compare)
}

if ((-not $SkipModelUsage) -or $EvaluatorReports) {
    if ($PullTurns) {
        # Google keeps 30 days of logs and traces, so a pull never starts earlier than 29 days back.
        $pullSince = [datetime]::UtcNow.Date.AddDays(-29)
        if ($monthStart -gt $pullSince) { $pullSince = $monthStart }
        foreach ($tenant in $Tenants) {
            Write-Host "`n=== Refreshing $tenant's assistant turns from $($pullSince.ToString('yyyy-MM-dd', $culture)) ===" -ForegroundColor Cyan
            $pullCode = Invoke-Meterist @("turns", "pull", "--tenant", $tenant, "--since", $pullSince.ToString("yyyy-MM-dd", $culture))
            if ($pullCode -ne 0) { Write-Host "The turn pull for $tenant failed (above); the reports below use the turns already stored." -ForegroundColor Yellow }
        }
    }
    else {
        Write-Host "`nThe model-usage and evaluator reports read the assistant turns already stored; add -PullTurns to refresh them from Google first." -ForegroundColor DarkGray
    }
}

if (-not $SkipModelUsage) {
    foreach ($tenant in $Tenants) {
        Write-Host "`n=== $tenant model usage, $monthStartText to $To ===" -ForegroundColor Cyan
        New-Report "$tenant model usage (month so far)" @($tenant) $monthStartText (Join-Path $modelUsageDir "$tenant-$To-model-usage-mtd.html") @("--period", "week", "--include-model-usage")
    }
}

if ($EvaluatorReports) {
    # The same days as the month-to-date reports: from the first of the month up to the end of -To (the end of a turn window is exclusive).
    $until = $toDay.AddDays(1).ToString("yyyy-MM-dd", $culture)
    foreach ($tenant in $Tenants) {
        Write-Host "`n=== $tenant evaluator report, $monthStartText to $To (holds prompts and user identities) ===" -ForegroundColor Cyan
        $path = Join-Path $evaluationDir "turns-$tenant-$To-mtd.html"
        # -Force overwrites an earlier run's file of the same name, as the other reports do.
        $code = Invoke-Meterist @("turns", "report", "--tenant", $tenant, "--since", $monthStartText, "--until", $until, "--out", $path, "--force")
        Add-ReportResult "$tenant evaluator report (month so far)" $path $code $false
    }
}

Write-Host "`n=== Summary ===" -ForegroundColor Cyan
$results | Format-Table -AutoSize | Out-Host
Write-Host "Reports: $outDirFull"
if (-not $SkipModelUsage) { Write-Host "Model usage: $modelUsageDir" }
if ($EvaluatorReports) { Write-Host "Evaluator: $evaluationDir (user identities and prompts: for the evaluation team only, never for a client)" }
Write-Host "These files hold client data: keep them under the git-ignored artifacts folder."

if (($results | Where-Object { $_.Status -eq "FAILED" }).Count -gt 0) { exit 1 }
if (($results | Where-Object { $_.Status -eq "written, a figure fell" }).Count -gt 0) { exit 2 }
exit 0
}
finally {
    [Console]::OutputEncoding = $previousEncoding
}
