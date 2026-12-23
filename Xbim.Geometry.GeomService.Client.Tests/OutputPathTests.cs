using Xunit;
using static Xbim.Geometry.GeomService.Client.Tests.FakeServiceTests;

namespace Xbim.Geometry.GeomService.Client.Tests;

/// <summary>
/// The caller chooses the destination (<see cref="MeshingOptions"/>), with the fake service.
/// </summary>
public class OutputPathTests : IDisposable
{
    private readonly DirectoryInfo folder = TestFolder.Create();

    public void Dispose() => TestFolder.Delete(folder);

    private FileInfo Script(params string[] lines)
    {
        var f = new FileInfo(Path.Combine(folder.FullName, "model.ifc"));
        File.WriteAllLines(f.FullName, lines);
        return f;
    }

    private string Existing(string content, string name = "model.xbim")
    {
        var path = Path.Combine(folder.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] FileNames(string? path = null) =>
        Directory.GetFiles(path ?? folder.FullName).Select(Path.GetFileName).OrderBy(n => n).ToArray()!;

    private string Marker => Path.Combine(folder.FullName, "started.txt");

    [Fact]
    public async Task ExistingCallsKeepTheDefaultOutputPath()
    {
        var source = Script("write done");
        var mesher = FakeMesher(V6Multi);

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal(Path.ChangeExtension(source.FullName, "xbim"), result);
        Assert.Equal(GeomServiceMesher.GetDefaultOutputPath(source), result);
        Assert.Equal("done", File.ReadAllText(result));
        Assert.Equal(new[] { "model.ifc", "model.xbim" }, FileNames());
    }

    [Fact]
    public async Task EachAttemptWritesItsOwnTemporaryFileNextToTheDestination()
    {
        var source = Script("write done");
        var mesher = FakeMesher(V6Multi);

        await mesher.EnsureGeometryAsync(source, new MeshingOptions());

        Assert.Contains($"\"/out:{folder.FullName}{Path.DirectorySeparatorChar}.gs-", mesher.SummaryExecution[0]);
    }

    [Fact]
    public async Task ASuccessReplacesTheExistingOutput()
    {
        var destination = Existing("old");
        var source = Script("write new");
        var mesher = FakeMesher(V6Multi);

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions());

        Assert.Equal(destination, result);
        Assert.Equal("new", File.ReadAllText(destination));
        Assert.Equal(new[] { "model.ifc", "model.xbim" }, FileNames());
    }

    [Fact]
    public async Task WhenAllAttemptsFailThePreviousOutputIsUnchangedAndNoTemporaryFilesAreLeft()
    {
        var destination = Existing("previous");
        var source = Script("write partial", "exit -1073741819");
        var mesher = FakeMesher();

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions());

        Assert.Equal("", result);
        Assert.Equal("previous", File.ReadAllText(destination));
        Assert.Equal(new[] { "model.ifc", "model.xbim" }, FileNames());
        Assert.Equal(4, mesher.SummaryExecution.Count(s => s.EndsWith("CRASH")));
    }

    [Fact]
    public async Task TheResultIsTheOutputOfTheSuccessfulAttempt()
    {
        var source = Script(
            "when st=False: write first",
            "when st=False: exit -1073740940",
            "write second");
        var mesher = FakeMesher(V6Multi, V6Single);

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions());

        Assert.Equal("second", File.ReadAllText(result));
        Assert.Equal(new[] { "model.ifc", "model.xbim" }, FileNames());
    }

    [Fact]
    public async Task ACustomDestinationIsUsedAndItsFolderCreated()
    {
        var source = Script("write done");
        var destination = Path.Combine(folder.FullName, "out", "nested", "custom.xbim");
        var mesher = FakeMesher(V6Multi);

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions { OutputPath = destination });

        Assert.Equal(destination, result);
        Assert.Equal("done", File.ReadAllText(destination));
        Assert.Equal(new[] { "model.ifc" }, FileNames());
        Assert.Equal(new[] { "custom.xbim" }, FileNames(Path.GetDirectoryName(destination)));
    }

    [Fact]
    public async Task WithoutOverwriteAnExistingOutputFailsAtOnce()
    {
        var destination = Existing("previous");
        var source = Script($"mark {Marker}", "write new");
        var mesher = FakeMesher(V6Multi);

        var result = await mesher.EnsureGeometryAsync(source, new MeshingOptions { Overwrite = false });

        Assert.Equal("", result);
        Assert.False(File.Exists(Marker), "the service was started");
        Assert.Equal("previous", File.ReadAllText(destination));
        Assert.Contains("Overwrite is false", mesher.SummaryExecution.Single());
    }

    [Fact]
    public async Task ALockedDestinationFailsAtOnce()
    {
        var destination = Existing("previous");
        var source = Script($"mark {Marker}", "write new");
        var mesher = FakeMesher(V6Multi, V6Single);

        string result;
        using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await mesher.EnsureGeometryAsync(source, new MeshingOptions());
        }

        Assert.Equal("", result);
        Assert.False(File.Exists(Marker), "the service was started");
        Assert.StartsWith("DESTINATION LOCKED", mesher.SummaryExecution.Single());
        Assert.Equal("previous", File.ReadAllText(destination));
    }

    [Fact]
    public async Task ADestinationLockedDuringTheConversionIsReportedWithoutTryingOtherEngines()
    {
        var destination = Existing("previous");
        var source = Script("progress 1 Starting", "sleep 1500", "write new");
        var mesher = FakeMesher(V6Multi, V6Single);

        var task = mesher.EnsureGeometryAsync(source, new MeshingOptions());
        await Task.Delay(500);
        string result;
        using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await task;
        }

        Assert.Equal("", result);
        Assert.Contains("DESTINATION LOCKED", mesher.SummaryExecution.Last());
        Assert.Equal(2, mesher.SummaryExecution.Count); // a single attempt
        Assert.Equal("previous", File.ReadAllText(destination));
        Assert.Equal(new[] { "model.ifc", "model.xbim" }, FileNames());
    }

    [Fact]
    public async Task SourceAndCompressedSourceCanHaveDifferentOutputs()
    {
        var ifc = Script("write from ifc");
        var ifczip = new FileInfo(Path.Combine(folder.FullName, "model.ifczip"));
        File.WriteAllLines(ifczip.FullName, new[] { "write from ifczip" });
        var mesher = FakeMesher(V6Multi);

        var r1 = await mesher.EnsureGeometryAsync(ifc, new MeshingOptions { OutputPath = Path.Combine(folder.FullName, "model.ifc.xbim") });
        var r2 = await mesher.EnsureGeometryAsync(ifczip, new MeshingOptions { OutputPath = Path.Combine(folder.FullName, "model.ifczip.xbim") });

        Assert.Equal("from ifc", File.ReadAllText(r1));
        Assert.Equal("from ifczip", File.ReadAllText(r2));
    }
}
