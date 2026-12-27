namespace Querithm.Tests;

/// <summary>Removes a test's own temporary folder.</summary>
public static class TestFolder
{
    /// <summary>
    /// On Windows a file that is still open cannot be deleted, and the test is not always the one that holds it: a virus scanner
    /// reads new files, and <c>SqliteConnection.ClearAllPools</c> of a test beside it may be closing this one's connection. So it
    /// is tried again for three seconds, and a folder that stays is left to the system.
    /// </summary>
    /// <returns>False when it stayed. A test asserts this where the product had the files open: then a handle leaked.</returns>
    public static bool Delete(string path)
    {
        for (var tried = System.Diagnostics.Stopwatch.StartNew(); ; Thread.Sleep(50))
        {
            try { Directory.Delete(path, true); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tried.Elapsed > TestTime.Of(TimeSpan.FromSeconds(3))) return false;
            }
        }
    }
}

public class TestFolderTests
{
    /// <summary>A full run failed on it (2026-12-25): every assertion held, and the store file was still open elsewhere for a moment.</summary>
    [Fact]
    public void A_file_that_is_open_for_a_moment_does_not_fail_the_clean_up()
    {
        var dir = Directory.CreateTempSubdirectory("qfold-").FullName;
        var held = new FileStream(Path.Combine(dir, "v3.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        // A thread of its own: on a CI machine with two cores the pool, busy with the tests beside this one, did not get to it within the three seconds.
        var release = new Thread(() => { Thread.Sleep(120); held.Dispose(); }) { IsBackground = true };
        release.Start();
        Assert.True(TestFolder.Delete(dir));
        release.Join();
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void A_folder_whose_file_stays_open_is_reported()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be deleted
        var dir = Directory.CreateTempSubdirectory("qfold-").FullName;
        using (new FileStream(Path.Combine(dir, "v3.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None)) Assert.False(TestFolder.Delete(dir));
        Assert.True(TestFolder.Delete(dir));
    }
}
