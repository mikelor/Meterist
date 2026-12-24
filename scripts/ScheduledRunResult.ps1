<#
.SYNOPSIS
    Turns the outcomes of a scheduled run into its exit code and summary line.
    Dot-sourced by RunScheduledExtraction.ps1; kept separate so the mapping can be
    tested without running an extraction.

    The code is a sum of independent failures, so it says exactly what went wrong:
      1 = extraction failure
      2 = coverage gap
      4 = roster snapshot failure
      8 = spend-limit snapshot failure
     16 = days held back (nothing failed, but a vendor left days out because a cost row
          could not be read, so they were not updated; a WARNING, not a failure)
    0 = clean; any other value is the sum of what happened, for example
    3 = extraction and coverage, 5 = extraction and roster, 12 = roster and spend limits,
    15 = all four failures, 17 = extraction failure and held-back days, 31 = everything.

    `audit seats` (seat-count drift and idle seats) is deliberately not part of the run or
    its exit code: drift is expected for a day or two after any seat change while the vendor's
    figure catches up, and the idle list names people, which should not go into a log file.
#>
<#
.SYNOPSIS
    Reads the exit code of `extract` (or of ExtractAllThroughToday.ps1, which folds its tenants the same way) into what
    happened. The code is a sum: 1 = a vendor extraction failed, 2 = nothing failed but a vendor held days back.
    Any other bit is not one of those (the CLI itself failed to run, or crashed with a code that happens to have bit 2
    set), so it is a failure, and is never read as held-back days.
#>
function Get-ExtractionOutcome {
    param([Parameter(Mandatory)][int]$Code)

    if (($Code -band -bnot 3) -ne 0) {
        return [pscustomobject]@{ Failed = $true; HeldBack = $false; Unexpected = $true }
    }

    [pscustomobject]@{ Failed = (($Code -band 1) -ne 0); HeldBack = (($Code -band 2) -ne 0); Unexpected = $false }
}

function Get-ScheduledRunResult {
    param(
        [Parameter(Mandatory)][bool]$ExtractFailed,
        [Parameter(Mandatory)][bool]$CoverageFailed,
        # Optional so a caller written before roster snapshots existed keeps working unchanged.
        [bool]$RosterFailed = $false,
        # Likewise for spend-limit snapshots.
        [bool]$LimitsFailed = $false,
        # Likewise for held-back days.
        [bool]$HeldBackDays = $false
    )

    $code = 0
    if ($ExtractFailed) { $code += 1 }
    if ($CoverageFailed) { $code += 2 }
    if ($RosterFailed) { $code += 4 }
    if ($LimitsFailed) { $code += 8 }
    if ($HeldBackDays) { $code += 16 }

    $summary = switch ($code) {
        0 { "OK: all extractions succeeded, coverage is complete and roster and spend-limit snapshots were taken." }
        1 { "FAILED: one or more vendor extractions failed." }
        2 { "FAILED: extraction succeeded but the coverage check found missing days." }
        3 { "FAILED: extraction failures and missing days." }
        4 { "FAILED: extraction and coverage were clean but one or more roster snapshots failed." }
        5 { "FAILED: extraction failures and roster snapshot failures." }
        6 { "FAILED: missing days and roster snapshot failures." }
        7 { "FAILED: extraction failures, missing days and roster snapshot failures." }
        8 { "FAILED: extraction, coverage and roster snapshots were clean but one or more spend-limit snapshots failed." }
        # Held-back days alone: nothing failed, so it is a warning, but it is not OK either. Those days were not updated.
        16 { "WARNING: everything else was clean, but a vendor held back days because a cost row could not be read, so those days were not updated; see the HELD BACK lines in the log." }
        default {
            # Every combination that includes a spend-limit failure or held-back days along with another: name each part.
            $parts = @()
            if ($ExtractFailed) { $parts += "extraction failures" }
            if ($CoverageFailed) { $parts += "missing days" }
            if ($RosterFailed) { $parts += "roster snapshot failures" }
            if ($LimitsFailed) { $parts += "spend-limit snapshot failures" }
            if ($HeldBackDays) { $parts += "held-back days" }
            $last = $parts[-1]
            $head = $parts[0..($parts.Count - 2)] -join ", "
            "FAILED: $head and $last."
        }
    }

    [pscustomobject]@{ Code = $code; Summary = $summary }
}
