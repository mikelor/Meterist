using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

/// <summary>Writing a turn export to disk: atomic, never a partial file, never an old file destroyed by a failed write. Uses a temporary folder of its own.</summary>
public sealed class TurnExportFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "meterist-turn-export-" + Guid.NewGuid().ToString("N"));

    public TurnExportFileTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static AssistantTurn Turn(string trace = "trace-1") => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1",
        OccurredAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), UserId = "ann@example.test", PromptText = "synthetic prompt",
    };

    private static IEnumerable<AssistantTurn> FailsAfterOne()
    {
        yield return Turn("a");
        throw new InvalidOperationException("boom while writing");
    }

    private string File1 => Path.Combine(_folder, "out.csv");

    [Fact]
    public void Write_CreatesTheFolderAndTheFile_WithABom_AndCrLf()
    {
        var path = Path.Combine(_folder, "nested", "deeper", "out.csv");

        var (full, count) = TurnExportFile.Write(path, overwrite: false, [Turn()], new TurnCsvOptions());

        Assert.Equal(Path.GetFullPath(path), full);
        Assert.Equal(1, count);
        var bytes = File.ReadAllBytes(full);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);   // a UTF-8 byte-order mark, so Excel reads it as UTF-8
        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("time_utc,trace_id,", text);
        Assert.Contains("\r\n", text);
        Assert.Contains("synthetic prompt", text);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(full)!, "*.tmp"));
    }

    [Fact]
    public void Write_AnExistingFile_IsNotReplacedWithoutOverwrite_AndIsLeftUntouched()
    {
        File.WriteAllText(File1, "OLD CONTENT");

        var error = Assert.Throws<InvalidOperationException>(() => TurnExportFile.Write(File1, overwrite: false, [Turn()], new TurnCsvOptions()));

        Assert.Contains("already exists", error.Message);
        Assert.Equal("OLD CONTENT", File.ReadAllText(File1));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void Write_WithOverwrite_ReplacesTheFileOnlyWhenTheNewOneIsComplete()
    {
        File.WriteAllText(File1, "OLD CONTENT");

        TurnExportFile.Write(File1, overwrite: true, [Turn()], new TurnCsvOptions());

        Assert.DoesNotContain("OLD CONTENT", File.ReadAllText(File1));
        Assert.Contains("trace-1", File.ReadAllText(File1));
    }

    [Fact]
    public void Write_AFailureMidWay_LeavesNoPartialFile_AndTheOldFileIntact()
    {
        File.WriteAllText(File1, "OLD CONTENT");

        Assert.Throws<InvalidOperationException>(() => TurnExportFile.Write(File1, overwrite: true, FailsAfterOne(), new TurnCsvOptions()));

        Assert.Equal("OLD CONTENT", File.ReadAllText(File1));   // not truncated by a write that failed
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Write_AFailureWithNoOldFile_LeavesNothingAtAll()
    {
        Assert.Throws<InvalidOperationException>(() => TurnExportFile.Write(File1, overwrite: false, FailsAfterOne(), new TurnCsvOptions()));

        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void Write_AFolderAsThePath_IsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(() => TurnExportFile.Write(_folder, overwrite: true, [Turn()], new TurnCsvOptions()));

        Assert.Contains("folder", error.Message);
    }

    [Fact]
    public void Write_AnEmptyExport_IsJustTheHeader()
    {
        var (_, count) = TurnExportFile.Write(File1, overwrite: false, [], new TurnCsvOptions());

        Assert.Equal(0, count);
        Assert.Single(File.ReadAllText(File1).Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void WriteText_WritesAtomicallyWithoutABom_AndRemovesItsTempFileOnFailure()
    {
        var path = Path.Combine(_folder, "report.html");

        var full = TurnExportFile.WriteText(path, overwrite: false, byteOrderMark: false, w => w.Write("<html>ok</html>"));

        Assert.Equal(Path.GetFullPath(path), full);
        var bytes = File.ReadAllBytes(full);
        Assert.NotEqual(0xEF, bytes[0]);   // no byte-order mark for HTML
        Assert.Equal("<html>ok</html>", File.ReadAllText(full));

        File.WriteAllText(path, "OLD");
        Assert.Throws<InvalidOperationException>(() => TurnExportFile.WriteText(path, overwrite: true, byteOrderMark: false, w =>
        {
            w.Write("partial");
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal("OLD", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.Throws<InvalidOperationException>(() => TurnExportFile.WriteText(path, overwrite: false, byteOrderMark: false, w => w.Write("x")));
    }
}
