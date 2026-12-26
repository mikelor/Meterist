using System.Diagnostics;

namespace Meterist.Core.Tests.Scripts;

/// <summary>
/// Pins the exit-code matrix of scripts/RunScheduledExtraction.ps1 (a sum of independent causes: 1 extraction, 2 coverage
/// gap, 4 roster snapshot, 8 spend-limit snapshot, 16 days held back; so 0 to 31), which is what Task Scheduler's "Last Run
/// Result" shows. The mapping lives in ScheduledRunResult.ps1 so it can be run here without an extraction.
/// </summary>
public class ScheduledRunResultTests
{
    // One row per combination of the five causes. The code is the sum of the bits, so the matrix is generated from them.
    public static TheoryData<bool, bool, bool, bool, bool, int> Matrix()
    {
        var data = new TheoryData<bool, bool, bool, bool, bool, int>();
        for (var code = 0; code <= 31; code++)
        {
            data.Add((code & 1) != 0, (code & 2) != 0, (code & 4) != 0, (code & 8) != 0, (code & 16) != 0, code);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void ExitCodeMatrix_IsTheSumOfTheIndependentCauses(
        bool extractFailed, bool coverageFailed, bool rosterFailed, bool limitsFailed, bool heldBackDays, int expectedCode)
    {
        var output = Map(extractFailed, coverageFailed, rosterFailed, limitsFailed, heldBackDays);

        Assert.Equal(expectedCode, output.Code);
        Assert.Equal(expectedCode == 0, output.Summary.StartsWith("OK", StringComparison.Ordinal));
        // Held-back days alone are a warning: nothing failed, but the run is not clean. Anything else non-zero is a failure.
        Assert.Equal(expectedCode == 16, output.Summary.StartsWith("WARNING", StringComparison.Ordinal));
        Assert.Equal(expectedCode is not (0 or 16), output.Summary.StartsWith("FAILED", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false, false, false, false, "OK")]
    [InlineData(true, false, false, false, false, "FAILED: one or more vendor extractions failed")]
    [InlineData(false, true, false, false, false, "FAILED: extraction succeeded but the coverage check found missing days")]
    [InlineData(true, true, false, false, false, "FAILED: extraction failures and missing days")]
    [InlineData(false, false, true, false, false, "FAILED: extraction and coverage were clean but one or more roster snapshots failed")]
    [InlineData(true, false, true, false, false, "FAILED: extraction failures and roster snapshot failures")]
    [InlineData(false, true, true, false, false, "FAILED: missing days and roster snapshot failures")]
    [InlineData(true, true, true, false, false, "FAILED: extraction failures, missing days and roster snapshot failures")]
    [InlineData(false, false, false, true, false, "FAILED: extraction, coverage and roster snapshots were clean but one or more spend-limit snapshots failed")]
    [InlineData(true, false, false, true, false, "FAILED: extraction failures and spend-limit snapshot failures")]
    [InlineData(false, false, true, true, false, "FAILED: roster snapshot failures and spend-limit snapshot failures")]
    [InlineData(true, true, true, true, false, "FAILED: extraction failures, missing days, roster snapshot failures and spend-limit snapshot failures")]
    [InlineData(false, false, false, false, true, "WARNING: everything else was clean, but a vendor held back days because a cost row could not be read")]
    [InlineData(true, false, false, false, true, "FAILED: extraction failures and held-back days")]
    [InlineData(false, true, false, false, true, "FAILED: missing days and held-back days")]
    [InlineData(true, true, true, true, true, "FAILED: extraction failures, missing days, roster snapshot failures, spend-limit snapshot failures and held-back days")]
    public void TheSummaryNamesWhatHappened(
        bool extractFailed, bool coverageFailed, bool rosterFailed, bool limitsFailed, bool heldBackDays, string summaryStart)
    {
        Assert.StartsWith(summaryStart, Map(extractFailed, coverageFailed, rosterFailed, limitsFailed, heldBackDays).Summary);
    }

    [Theory]
    [InlineData(false, false, false, false, 0)]
    [InlineData(true, false, false, false, 1)]
    [InlineData(true, true, true, true, 15)]
    public void ACallerWrittenBeforeHeldBackDaysExisted_GetsTheSameCodesAsBefore(
        bool extractFailed, bool coverageFailed, bool rosterFailed, bool limitsFailed, int expectedCode)
    {
        var script = FindScript("ScheduledRunResult.ps1");
        var command =
            $". '{script}'; $r = Get-ScheduledRunResult -ExtractFailed ${extractFailed} -CoverageFailed ${coverageFailed} "
            + $"-RosterFailed ${rosterFailed} -LimitsFailed ${limitsFailed}; Write-Output \"$($r.Code)\"";

        Assert.Equal(expectedCode, int.Parse(RunPwsh(command)));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 3)]
    public void ACallerWrittenBeforeRosterSnapshotsExisted_GetsTheSameCodesAsBefore(bool extractFailed, bool coverageFailed, int expectedCode)
    {
        var script = FindScript("ScheduledRunResult.ps1");
        var command =
            $". '{script}'; $r = Get-ScheduledRunResult -ExtractFailed ${extractFailed} -CoverageFailed ${coverageFailed}; "
            + "Write-Output \"$($r.Code)\"";

        Assert.Equal(expectedCode, int.Parse(RunPwsh(command)));
    }

    [Theory]
    [InlineData(false, false, false, 0)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, true, false, 2)]
    [InlineData(false, false, true, 4)]
    [InlineData(true, true, true, 7)]
    public void ACallerWrittenBeforeSpendLimitSnapshotsExisted_GetsTheSameCodesAsBefore(
        bool extractFailed, bool coverageFailed, bool rosterFailed, int expectedCode)
    {
        var script = FindScript("ScheduledRunResult.ps1");
        var command =
            $". '{script}'; $r = Get-ScheduledRunResult -ExtractFailed ${extractFailed} -CoverageFailed ${coverageFailed} "
            + $"-RosterFailed ${rosterFailed}; Write-Output \"$($r.Code)\"";

        Assert.Equal(expectedCode, int.Parse(RunPwsh(command)));
    }

    [Fact]
    public void TheWrapperTakesRosterThenSpendLimitSnapshotsAfterTheCoverageCheck_AndFeedsBothToTheExitCode()
    {
        // The wrapper is an unattended script that cannot be run here without extracting for real, so pin its wiring by text.
        var text = File.ReadAllText(FindScript("RunScheduledExtraction.ps1"));

        var coverage = text.IndexOf("audit coverage", StringComparison.Ordinal);
        var roster = text.IndexOf("roster snapshot-all", StringComparison.Ordinal);
        var limits = text.IndexOf("limits snapshot-all", StringComparison.Ordinal);
        var result = text.IndexOf("Get-ScheduledRunResult", StringComparison.Ordinal);

        Assert.True(
            coverage >= 0 && roster > coverage && limits > roster && result > limits,
            "extract, then coverage, then roster, then spend limits, then the result");
        Assert.Contains("-RosterFailed $rosterFailed", text);
        Assert.Contains("-LimitsFailed $limitsFailed", text);
        Assert.Contains("$rosterFailed = $LASTEXITCODE -ne 0", text);
        Assert.Contains("$limitsFailed = $LASTEXITCODE -ne 0", text);
        // Both must run for every tenant the wrapper was given, like the coverage check does.
        Assert.Contains("roster snapshot-all @tenantArgs", text);
        Assert.Contains("limits snapshot-all @tenantArgs", text);
    }

    // extract's exit code is a sum: 1 = a vendor failed, 2 = nothing failed but days were held back, 3 = both. Anything else is
    // not one of those, so it is a failure and is never read as held-back days (134 and a crash code both have bit 2 set).
    [Theory]
    [InlineData(0, false, false, false)]
    [InlineData(1, true, false, false)]
    [InlineData(2, false, true, false)]
    [InlineData(3, true, true, false)]
    [InlineData(4, true, false, true)]
    [InlineData(5, true, false, true)]
    [InlineData(134, true, false, true)]
    [InlineData(-532462766, true, false, true)]
    public void ExtractionsExitCode_IsReadAsASum_AndAnUnknownCodeIsAFailureNeverHeldBackDays(
        int code, bool failed, bool heldBack, bool unexpected)
    {
        var script = FindScript("ScheduledRunResult.ps1");
        var command =
            $". '{script}'; $o = Get-ExtractionOutcome -Code {code}; Write-Output \"$($o.Failed)|$($o.HeldBack)|$($o.Unexpected)\"";

        var parts = RunPwsh(command).Split('|');
        Assert.Equal(failed, bool.Parse(parts[0]));
        Assert.Equal(heldBack, bool.Parse(parts[1]));
        Assert.Equal(unexpected, bool.Parse(parts[2]));
    }

    [Fact]
    public void TheWrapperReadsExtractionsExitCodeThroughTheOneFunction_AndPassesHeldBackDaysOn()
    {
        // The wrapper cannot run here without extracting for real, so pin its wiring by text; the logic itself is tested above.
        var wrapper = File.ReadAllText(FindScript("RunScheduledExtraction.ps1"));
        Assert.Contains("Get-ExtractionOutcome -Code $LASTEXITCODE", wrapper);
        Assert.Contains("$heldBackDays = $extract.HeldBack", wrapper);
        Assert.Contains("-HeldBackDays $heldBackDays", wrapper);
    }

    // ExtractAllThroughToday.ps1 is run for real, with `dotnet` replaced by a function that returns the next code in a list, one
    // per tenant: nothing is extracted and no database is touched. This is the script's own folding of its tenants, including an
    // unexpected code (not 0 to 3) which must be a failure, exit 1, and never read as held-back days.
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("3", 3)]
    [InlineData("4", 1)]
    [InlineData("5", 1)]
    [InlineData("134", 1)]
    [InlineData("-532462766", 1)]
    [InlineData("0,0", 0)]
    [InlineData("2,0", 2)]
    [InlineData("2,1", 3)]
    [InlineData("0,134", 1)]
    [InlineData("2,134", 3)]
    [InlineData("3,2", 3)]
    public void ExtractAllThroughToday_ExitsWithTheFoldOfItsTenantsCodes_AndAnUnexpectedCodeIsAFailure(string tenantCodes, int expectedExit)
    {
        var script = FindScript("ExtractAllThroughToday.ps1");
        var count = tenantCodes.Split(',').Length;
        var tenants = string.Join(",", Enumerable.Range(1, count).Select(i => $"'t{i}'"));
        var command =
            $"$global:codes = @({tenantCodes}); $global:next = 0; "
            + "function dotnet { $global:LASTEXITCODE = $global:codes[$global:next]; $global:next++ }; "
            + $"& '{script}' -Tenants {tenants} *> $null; Write-Output $LASTEXITCODE";

        Assert.Equal(expectedExit, int.Parse(RunPwsh(command)));
    }

    [Fact]
    public void TheWrapperDoesNotRunTheSeatAudit_WhichNamesPeopleAndDriftsForADayAfterEverySeatChange()
    {
        var text = File.ReadAllText(FindScript("RunScheduledExtraction.ps1"));

        // A mention in the explanatory header is fine; a command is not.
        var commands = string.Join("\n", text.Split('\n').Where(l => !l.TrimStart().StartsWith('#') && l.Contains("dotnet run", StringComparison.Ordinal)));
        Assert.DoesNotContain("audit seats", commands);
    }

    private static (int Code, string Summary) Map(
        bool extractFailed, bool coverageFailed, bool rosterFailed, bool limitsFailed, bool heldBackDays = false)
    {
        var script = FindScript("ScheduledRunResult.ps1");
        var command =
            $". '{script}'; $r = Get-ScheduledRunResult -ExtractFailed ${extractFailed} -CoverageFailed ${coverageFailed} "
            + $"-RosterFailed ${rosterFailed} -LimitsFailed ${limitsFailed} -HeldBackDays ${heldBackDays}; "
            + "Write-Output \"$($r.Code)|$($r.Summary)\"";

        var parts = RunPwsh(command).Split('|', 2);
        return (int.Parse(parts[0]), parts[1]);
    }

    private static string FindScript(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"Could not find scripts/{name} above {AppContext.BaseDirectory}.");
    }

    private static string RunPwsh(string command)
    {
        var info = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", command])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("PowerShell 7 (pwsh) is not installed, so the script mapping can't be exercised.");
            throw;
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"pwsh failed: {error}");
            return output.Trim();
        }
    }
}
