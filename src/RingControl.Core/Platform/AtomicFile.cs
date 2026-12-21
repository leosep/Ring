using System.Text;

namespace RingControl.Core.Platform;

/// <summary>
/// Replaces small state files atomically: the new content is written to a temporary file in
/// the same folder and then renamed, so a crash, a power cut or a concurrent reader never
/// sees a truncated file.
/// </summary>
public static class AtomicFile
{
    private const int MoveAttempts = 6;

    /// <param name="ownerOnly">On Unix, creates the file with 0600 permissions from the start.</param>
    public static void WriteAllText(string path, string contents, bool ownerOnly = false)
    {
        var target = Path.GetFullPath(path);

        // Keep symlinked configuration files working: replace what the link points to.
        if (File.Exists(target) && File.ResolveLinkTarget(target, returnFinalTarget: true) is { } resolved)
        {
            target = resolved.FullName;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";

        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };

            if (ownerOnly && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(contents));
                stream.Flush(flushToDisk: true);
            }

            Replace(temporary, target);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // The original error is the useful one.
            }

            throw;
        }
    }

    private static void Replace(string source, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < MoveAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                // On Windows the rename fails while another process is reading the file.
                Thread.Sleep(30 * attempt);
            }
        }
    }
}
