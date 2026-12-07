using System.Text;
using System.Text.Json;
using Querithm.Contract;

namespace Querithm.Core.Monitoring;

/// <summary>
/// Files the monitor hands to the user (history JSON, deadlock .xdl): written only under &lt;data dir&gt;/exports (the
/// sidecar never writes into user folders, §13), to a temporary file first and moved into place, so a failed write
/// (disk full) leaves nothing behind (H7). The webview reads the file and saves it where the user picks.
/// </summary>
public sealed class MonitorExporter(string exportDir, Func<string, Stream>? openWrite = null)
{
    readonly object _claimGate = new();

    public string Directory { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(exportDir));

    /// <summary>A file name from data the sidecar controls: letters, digits, '-', '_' only (no separators, no "..": H6).</summary>
    public static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (sb.Length >= 60) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "export" : s;
    }

    /// <summary>An exports folder that is a link could point anywhere: nothing is written to or deleted through it.</summary>
    bool IsLinked => new DirectoryInfo(Directory) is { Exists: true } d && (d.LinkTarget != null || d.Attributes.HasFlag(FileAttributes.ReparsePoint));

    static FileStream OpenTemp(string tmp)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return new FileStream(tmp, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = Store.PrivateFiles.FileMode,
        });
    }

    public MonitorFileResult WriteJson(string baseName, Action<Utf8JsonWriter> write) =>
        Write(baseName, ".json", s =>
        {
            using var w = new Utf8JsonWriter(s, new JsonWriterOptions { Indented = false });
            write(w);
            w.Flush();
        });

    public MonitorFileResult WriteText(string baseName, string extension, string content) =>
        Write(baseName, extension, s =>
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            s.Write(bytes);
        });

    /// <summary>
    /// A part of a staged export (N-S7): the webview appends parts to the user's file, so neither process holds the whole
    /// file. Only a regular top-level file this exporter writes (.json, .xdl) in the exports folder, never through a link;
    /// anything else is refused as if it were not there (the path is untrusted RPC input, §13).
    /// </summary>
    public ExportChunk ReadChunk(string path, long offset)
    {
        static QuerithmException Gone() =>
            new("exportGone", "The exported file is no longer there (staged exports are deleted after 10 minutes). Export it again.");
        if (string.IsNullOrEmpty(path) || path.Length > 4096 || offset < 0) throw QuerithmException.Invalid("Not an export of this app.");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { throw QuerithmException.Invalid("Not an export of this app."); }
        if (!full.StartsWith(Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.GetDirectoryName(full) != Directory
            || Path.GetExtension(full) is not (".json" or ".xdl")
            || Path.GetFileName(full).Contains(':')) // no Windows alternate data stream ("x.json:s.json"); our names have none
            throw QuerithmException.Invalid("Not an export of this app.");
        if (IsLinked) throw QuerithmException.Invalid("The app's exports folder is a link; exports are read only from the app's own folder.");
        var info = new FileInfo(full);
        if (!info.Exists) throw Gone();
        if (info.LinkTarget != null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw QuerithmException.Invalid("Not an export of this app.");
        try
        {
            using var s = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            var len = s.Length;
            if (offset > len) throw QuerithmException.Invalid("The offset is past the end of the export.");
            var count = (int)Math.Min(ExportChunk.MaxBytes, len - offset);
            string data;
            if (count == 0)
            {
                data = "";
            }
            else
            {
                s.Position = offset;
                var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(count);
                try
                {
                    s.ReadExactly(buf.AsSpan(0, count));
                    data = Convert.ToBase64String(buf.AsSpan(0, count));
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf, clearArray: true); }
            }
            var next = offset + count;
            var done = next >= len;
            if (!done)
            {
                // A file being read is in use: the 10-minute sweep counts from the last read, not from when it was written.
                try
                {
                    if (!OperatingSystem.IsWindows()) File.SetLastWriteTimeUtc(s.SafeFileHandle, DateTime.UtcNow);
                    else File.SetLastWriteTimeUtc(full, DateTime.UtcNow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return new ExportChunk { Data = data, Next = next, Done = done };
        }
        catch (FileNotFoundException) { throw Gone(); }
        catch (DirectoryNotFoundException) { throw Gone(); }
        catch (EndOfStreamException) { throw new QuerithmException("exportFailed", "The exported file changed while it was being read. Export it again."); }
        catch (IOException ex) { throw new QuerithmException("exportFailed", $"The exported file could not be read: {ex.Message}"); }
    }

    /// <summary>A staged file older than this was saved (or the save was cancelled) long ago.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Deletes staged exports left behind: the webview copies a file to where the user picks and cannot delete it itself,
    /// and a cancelled save dialog leaves it too. They can hold query text, logins and hosts (user data, §13), so they do
    /// not stay. Only regular top-level files with the exporter's own extensions, never through a link. Run at start and
    /// before each export.
    /// </summary>
    public int Sweep(DateTime? nowUtc = null)
    {
        if (!System.IO.Directory.Exists(Directory) || IsLinked) return 0;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - StaleAfter;
        var deleted = 0;
        foreach (var f in new DirectoryInfo(Directory).EnumerateFiles())
        {
            if (f.LinkTarget != null || f.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (f.Extension is not (".json" or ".xdl" or ".partial") || f.LastWriteTimeUtc > cutoff) continue;
            try { f.Delete(); deleted++; } catch (IOException) { /* in use: next sweep */ } catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }

    MonitorFileResult Write(string baseName, string extension, Action<Stream> body)
    {
        try { Sweep(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* never fails an export */ }
        if (IsLinked) throw QuerithmException.Invalid("The app's exports folder is a link; exports are written only to the app's own folder.");
        Store.PrivateFiles.Folder(Directory);
        if (IsLinked) throw QuerithmException.Invalid("The app's exports folder is a link; exports are written only to the app's own folder.");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string path = "", tmp = "";
        Stream? created = null;
        try
        {
            // Two exports in the same second get distinct names (-2, -3, …); CreateNew claims .partial atomically.
            lock (_claimGate)
            {
                for (var n = 1; ; n++)
                {
                    path = Path.GetFullPath(Path.Combine(Directory, $"{SafeName(baseName)}-{stamp}{(n > 1 ? $"-{n}" : "")}{extension}"));
                    if (!path.StartsWith(Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        throw QuerithmException.Invalid("Exports are written only to the app's exports folder.");
                    if (File.Exists(path)) continue;
                    tmp = path + ".partial";
                    try
                    {
                        created = openWrite?.Invoke(tmp) ?? OpenTemp(tmp);
                        if (File.Exists(path))
                        {
                            created.Dispose();
                            created = null;
                            try { File.Delete(tmp); } catch { }
                            continue;
                        }
                        break;
                    }
                    catch (IOException) when (openWrite == null && (File.Exists(tmp) || File.Exists(path))) { /* taken by another process: try next -n */ }
                }
            }
            using (created) body(created);
            File.Move(tmp, path);
        }
        catch (QuerithmException) { throw; }
        catch (Exception ex)
        {
            if (created != null) try { File.Delete(tmp); } catch { /* best effort */ }
            throw new QuerithmException("exportFailed", $"The export could not be written: {ex.Message}");
        }
        return new MonitorFileResult { Path = path, FileName = Path.GetFileName(path), Bytes = new FileInfo(path).Length };
    }
}
