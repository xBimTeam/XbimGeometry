using Xunit;

namespace Xbim.Geometry.GeomService.Client.Tests;

/// <summary>
/// Conversions with the real Xbim.Geometry.GeomService, which the Client project copies to the GeomService folder.
/// </summary>
public class RealServiceTests : IDisposable
{
    private readonly DirectoryInfo folder = TestFolder.Create();

    public void Dispose() => TestFolder.Delete(folder);

    private FileInfo Sample(string name = "model.ifc")
    {
        var target = Path.Combine(folder.FullName, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestFiles", "sample.ifc"), target);
        return new FileInfo(target);
    }

    private static GeomServiceMesher RealMesher()
    {
        var mesher = new GeomServiceMesher { TimeOutMilliseconds = 120000 };
        Assert.True(mesher.ExecutableFound, "the GeomService folder was not copied to the output");
        return mesher;
    }

    [Fact]
    public async Task ConvertsToTheDefaultPath()
    {
        var source = Sample();
        var mesher = RealMesher();

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal(Path.ChangeExtension(source.FullName, "xbim"), result);
        Assert.True(new FileInfo(result).Length > 0, string.Join(" | ", mesher.SummaryExecution));
        Assert.Equal("V6 multiThread, ExitCodeOK, meshed", mesher.SummaryExecution.Last());
        Assert.Empty(folder.GetFiles("*.jfm"));
    }

    [Fact]
    public async Task WritesNothingNextToTheSourceWithACustomDestinationAndLogDirectory()
    {
        var source = Sample();
        var destination = Path.Combine(folder.FullName, "cache", "geometry.xbim");
        var logs = Path.Combine(folder.FullName, "logs");
        var mesher = RealMesher();

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions { OutputPath = destination, LogDirectory = logs });

        Assert.Equal(destination, result);
        Assert.True(new FileInfo(destination).Length > 0, string.Join(" | ", mesher.SummaryExecution));
        Assert.Equal(new[] { "model.ifc" }, folder.GetFiles().Select(f => f.Name));
        Assert.Equal(new[] { "geometry.xbim" }, Directory.GetFiles(Path.GetDirectoryName(destination)!).Select(Path.GetFileName));
        var logFiles = Directory.GetFiles(logs).Select(Path.GetFileName).ToList();
        Assert.Contains(logFiles, f => f!.StartsWith("_MeshLog"));
        Assert.Contains(logFiles, f => f!.StartsWith("model.geom"));
    }

    [Fact]
    public async Task ConvertsWithTheLogTurnedOff()
    {
        // #593 case 5
        var source = Sample();
        var mesher = RealMesher();
        mesher.RequestLog = false;

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.True(result != "", string.Join(" | ", mesher.SummaryExecution));
    }

    [Fact]
    public async Task SimultaneousConversionsFromTheSameWorkingDirectorySucceed()
    {
        // #593 case 4: all the processes share the working directory of the tests, where _MeshLog.txt is written
        var sources = Enumerable.Range(0, 3).Select(i => Sample($"model{i}.ifc")).ToList();
        var meshers = sources.Select(_ => RealMesher()).ToList();

        var results = await Task.WhenAll(sources.Select((s, i) => meshers[i].EnsureGeometryAsync(s, false)));

        for (int i = 0; i < results.Length; i++)
            Assert.True(results[i] != "", string.Join(" | ", meshers[i].SummaryExecution));
    }
}
