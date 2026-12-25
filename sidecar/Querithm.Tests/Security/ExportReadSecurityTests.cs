using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Monitoring;

namespace Querithm.Tests.Security;

/// <summary>
/// Memory audit 2026-11-27 N-S7: <c>export.readChunk</c> hands the webview a staged export in parts. Its path is untrusted
/// RPC input (§13): only the exporter's own files in the app's exports folder are read, never through a link.
/// </summary>
public class ExportReadSecurityTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("qexp-").FullName;
    readonly string _outside = Directory.CreateTempSubdirectory("qexp-out-").FullName;
    string Dir => Path.Combine(_root, "exports");

    public void Dispose()
    {
        // The exporter read and wrote in it: a file that it left open would keep a user's rows on the disk.
        Assert.True(TestFolder.Delete(_root));
        TestFolder.Delete(_outside);
    }

    static byte[] ReadAll(MonitorExporter e, string path, out int parts)
    {
        using var ms = new MemoryStream();
        parts = 0;
        for (long offset = 0; ;)
        {
            var c = e.ReadChunk(path, offset);
            var bytes = Convert.FromBase64String(c.Data);
            Assert.True(bytes.Length <= ExportChunk.MaxBytes);
            ms.Write(bytes);
            parts++;
            Assert.Equal(offset + bytes.Length, c.Next);
            offset = c.Next;
            if (c.Done) break;
        }
        return ms.ToArray();
    }

    [Fact]
    public void A_staged_export_reads_back_whole_in_parts_of_at_most_one_mebibyte()
    {
        var e = new MonitorExporter(Dir);
        var text = new string('x', (int)(2.5 * ExportChunk.MaxBytes)) + "é"; // a multi-byte character across no boundary rule
        var file = e.WriteText("schema-model", ".json", text);
        var bytes = ReadAll(e, file.Path, out var parts);
        Assert.Equal(3, parts);
        Assert.Equal(file.Bytes, bytes.Length);
        Assert.Equal(text, System.Text.Encoding.UTF8.GetString(bytes));

        var empty = e.WriteText("empty", ".json", "");
        var c = e.ReadChunk(empty.Path, 0);
        Assert.True(c.Done);
        Assert.Equal("", c.Data);
    }

    [Fact]
    public void Paths_outside_the_exports_folder_or_not_the_exporter_s_own_files_are_refused()
    {
        var e = new MonitorExporter(Dir);
        var file = e.WriteText("history", ".json", "{}");
        var userFile = Path.Combine(_outside, "secret.json");
        File.WriteAllText(userFile, "the user's own file");
        Directory.CreateDirectory(Path.Combine(Dir, "sub"));
        File.WriteAllText(Path.Combine(Dir, "sub", "nested.json"), "{}");
        File.WriteAllText(Path.Combine(Dir, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(Dir, "cut.json.partial"), "x");

        foreach (var bad in new[]
                 {
                     userFile,
                     Path.Combine(Dir, "..", Path.GetFileName(_outside), "secret.json"),
                     Path.Combine(Dir, "..", "..", Path.GetFileName(_outside), "secret.json"),
                     Path.Combine(Dir, "sub", "nested.json"),
                     Path.Combine(Dir, "notes.txt"),
                     Path.Combine(Dir, "cut.json.partial"),
                     Dir,
                     "",
                     "exports" + Path.DirectorySeparatorChar + Path.GetFileName(file.Path), // relative: resolved against the cwd
                     new string('a', 5000) + ".json",
                     file.Path + ":stream.json", // a Windows alternate data stream of an export
                 })
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => e.ReadChunk(bad, 0)).Code);

        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => e.ReadChunk(file.Path, -1)).Code);
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => e.ReadChunk(file.Path, 3)).Code);
        Assert.Equal("exportGone", Assert.Throws<QuerithmException>(() => e.ReadChunk(Path.Combine(Dir, "gone.json"), 0)).Code);
        Assert.Equal("the user's own file", File.ReadAllText(userFile));
    }

    [Fact]
    public void A_link_in_the_folder_or_a_linked_folder_is_never_read_through()
    {
        var userFile = Path.Combine(_outside, "secret.json");
        File.WriteAllText(userFile, "the user's own file");
        var e = new MonitorExporter(Dir);
        e.WriteText("history", ".json", "{}"); // creates the folder
        var link = Path.Combine(Dir, "link.json");
        if (TryLink(() => File.CreateSymbolicLink(link, userFile))) // Windows without Developer Mode cannot
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => e.ReadChunk(link, 0)).Code);

        var linkedDir = Path.Combine(_root, "exports-linked");
        if (TryLink(() => Directory.CreateSymbolicLink(linkedDir, _outside)))
        {
            var linked = new MonitorExporter(linkedDir);
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => linked.ReadChunk(Path.Combine(linkedDir, "secret.json"), 0)).Code);
        }
    }

    [Fact]
    public async Task Trailing_separator_and_concurrent_writes_succeed_and_null_rpc_params_are_invalid()
    {
        var e = new MonitorExporter(Dir + Path.DirectorySeparatorChar);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() => e.WriteText("schema-model", ".json", $"{{\"n\":{i}}}"))).ToArray();
        var files = await Task.WhenAll(tasks);
        Assert.Equal(8, files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var f in files)
        {
            var bytes = ReadAll(e, f.Path, out _);
            Assert.Equal(f.Bytes, bytes.Length);
        }

        // Null RPC params at the boundary must be "invalid", never a NullReferenceException (InternalError).
        var server = new Querithm.Host.RpcServer(null!, () => { });
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => server.ExportReadChunk(null!));
        Assert.Equal("invalid", ex.Code);
    }

    static bool TryLink(Action create)
    {
        try { create(); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }
}
