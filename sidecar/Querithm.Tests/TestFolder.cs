namespace Querithm.Tests;

/// <summary>Removes a test's own temporary folder.</summary>
public static class TestFolder
{
    /// <summary>
    /// On Windows a file that is still open cannot be deleted, and the test is not always the one that holds it: a virus scanner
    /// reads new files, and <c>SqliteConnection.ClearAllPools</c> of a test beside it may be closing this one's connection. So it
    /// is tried again for about a second, and a folder that stays is left to the system: it says nothing of what was tested.
    /// </summary>
    public static void Delete(string path)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { Directory.Delete(path, true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }
        }
    }
}

public class TestFolderTests
{
    /// <summary>A full run failed on it (2026-12-25): every assertion held, and the store file was still open elsewhere for a moment.</summary>
    [Fact]
    public async Task A_file_that_is_open_for_a_moment_does_not_fail_the_clean_up()
    {
        var dir = Directory.CreateTempSubdirectory("qfold-").FullName;
        var held = new FileStream(Path.Combine(dir, "v3.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var released = Task.Run(async () => { await Task.Delay(120); held.Dispose(); });
        TestFolder.Delete(dir);
        await released;
        Assert.False(Directory.Exists(dir));
    }
}
