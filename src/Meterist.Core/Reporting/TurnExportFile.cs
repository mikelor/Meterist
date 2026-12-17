using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>
/// Writes a turn export to disk without ever leaving a partial file or destroying an old one first: the CSV is written to a temporary
/// file beside the target and moved into place only when every row has been written. A failure, or a cancelled run, removes the
/// temporary file, so a file that may hold prompts is never left half-written, and an existing file that was to be replaced is
/// untouched until the new one is complete. Without <c>overwrite</c> an existing file is never replaced, even if it appears between
/// the check and the move.
/// </summary>
public static class TurnExportFile
{
    /// <summary>Writes the turns as CSV and returns the full path written and the number of turns.</summary>
    /// <exception cref="InvalidOperationException">The path is a directory, or the file exists and <paramref name="overwrite"/> is false.</exception>
    /// <exception cref="IOException">The file or its folder could not be written.</exception>
    public static (string FullPath, int Count) Write(string path, bool overwrite, IEnumerable<AssistantTurn> turns, TurnCsvOptions options)
    {
        var count = 0;
        var full = WriteText(path, overwrite, byteOrderMark: true, writer => count = TurnCsvWriter.Write(writer, turns, options));
        return (full, count);
    }

    /// <summary>
    /// Writes a UTF-8 text file the same safe way: to a temporary file, moved into place only when <paramref name="write"/> has finished.
    /// Returns the full path written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path is a directory, or the file exists and <paramref name="overwrite"/> is false.</exception>
    /// <exception cref="IOException">The file or its folder could not be written.</exception>
    public static string WriteText(string path, bool overwrite, bool byteOrderMark, Action<TextWriter> write)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full))
        {
            throw new InvalidOperationException("--out is a folder, not a file.");
        }

        if (!overwrite && File.Exists(full))
        {
            throw new InvalidOperationException($"{full} already exists. Use --force to overwrite it or --out for another file.");
        }

        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: byteOrderMark)))
            {
                write(writer);
            }

            try
            {
                File.Move(temporary, full, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(full))
            {
                throw new InvalidOperationException($"{full} already exists. Use --force to overwrite it or --out for another file.");
            }

            return full;
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more can be done; the original failure is the one to report.
        }
    }
}
