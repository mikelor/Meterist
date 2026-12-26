<#
.SYNOPSIS
    Re-runs extraction for every tenant, catching each one up from -From
    through -To (defaults to today). Extraction is idempotent (upsert by
    tenant/vendor/date natural key), so it's safe to re-run this repeatedly
    as the reporting window advances.

.DESCRIPTION
    Each tenant is extracted with --configured-only, so a tenant that uses
    only some of the vendors (it has credentials for them alone) runs just
    those and shows the others as Skipped, rather than failing on the rest.
    The exit code is a sum, like the CLI's: 1 if any vendor extraction failed for
    any tenant, 2 if nothing failed but a vendor held days back (it left days out
    because a cost row could not be read, so they were not updated), 3 for both.
    A scheduled run can tell the two apart. See RunScheduledExtraction.ps1 for the
    unattended wrapper (dated log file plus coverage check).

.PARAMETER To
    End date for every extraction, yyyy-MM-dd. Defaults to today.

.PARAMETER From
    Start date for every extraction, yyyy-MM-dd. Defaults to 2026-07-01.

.PARAMETER Tenants
    Tenant ids to extract. Defaults to the two onboarded tenants. Add a new
    tenant here (or pass it) once its credentials are stored.

.NOTES
    Run from the scripts folder or anywhere: paths resolve from the script's
    own location.
#>
param(
    [string]$To = (Get-Date).ToString("yyyy-MM-dd"),
    [string]$From = "2026-07-01",
    [string[]]$Tenants = @("zelleri", "ecosync")
)

. (Join-Path $PSScriptRoot "ScheduledRunResult.ps1")

$ErrorActionPreference = "Stop"
$cli = Join-Path $PSScriptRoot "..\src\Meterist.Cli"
$anyFailed = $false
$anyHeldBack = $false

foreach ($tenant in $Tenants) {
    Write-Host "`n=== $tenant : $From to $To ===" -ForegroundColor Cyan
    dotnet run --project $cli -- extract --tenant $tenant --from $From --to $To --configured-only
    $code = $LASTEXITCODE

    # The CLI's exit code is a sum: 1 = a vendor failed, 2 = days were held back (a cost row could not be read).
    $outcome = Get-ExtractionOutcome -Code $code
    if ($outcome.Unexpected) {
        Write-Host "Extraction exited with an unexpected code $code for $tenant." -ForegroundColor Red
    }
    elseif ($outcome.Failed) {
        Write-Host "Extraction reported failures for $tenant (exit code $code)." -ForegroundColor Red
    }
    if ($outcome.HeldBack) {
        Write-Host "Extraction held back days for $tenant (exit code $code): see the HELD BACK line above." -ForegroundColor Yellow
    }
    # An unexpected code is a failure: Get-ExtractionOutcome reports Failed for it (and never HeldBack), so it lands here.
    if ($outcome.Failed) { $anyFailed = $true }
    if ($outcome.HeldBack) { $anyHeldBack = $true }
}

$exitCode = 0
if ($anyFailed) { $exitCode += 1 }
if ($anyHeldBack) { $exitCode += 2 }
exit $exitCode
