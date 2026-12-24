namespace Xbim.Geometry.GeomService.Client.Tests;

internal static class TestFolder
{
    public static DirectoryInfo Create()
    {
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "GeomServiceClientTests", Guid.NewGuid().ToString("N")));
        dir.Create();
        return dir;
    }

    public static void Delete(DirectoryInfo dir)
    {
        try
        {
            dir.Refresh();
            if (dir.Exists)
                dir.Delete(true);
        }
        catch (IOException)
        {
            // a process may still hold a file for a moment: leave it to the temp cleanup
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
