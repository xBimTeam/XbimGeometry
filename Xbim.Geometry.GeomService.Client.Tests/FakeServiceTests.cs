using System.Diagnostics;
using Xunit;

namespace Xbim.Geometry.GeomService.Client.Tests;

/// <summary>
/// Client behaviour against a scriptable fake service (see Xbim.Geometry.GeomService.FakeService).
/// </summary>
public class FakeServiceTests : IDisposable
{
    internal readonly DirectoryInfo folder = TestFolder.Create();

    public void Dispose() => TestFolder.Delete(folder);

    internal static readonly string FakeServicePath = typeof(FakeServiceTests).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
        .Cast<System.Reflection.AssemblyMetadataAttribute>()
        .Single(a => a.Key == "FakeServicePath").Value!;

    internal static GeomServiceMesher FakeMesher(params AttemptConfiguration[] attempts)
    {
        var mesher = new GeomServiceMesher(FakeServicePath);
        Assert.True(mesher.ExecutableFound, $"FakeGeomService.exe not found at {FakeServicePath}");
        if (attempts.Length > 0)
            mesher.AttemptSequence = attempts.ToList();
        return mesher;
    }

    internal FileInfo Script(params string[] lines)
    {
        var f = new FileInfo(Path.Combine(folder.FullName, "model.ifc"));
        File.WriteAllLines(f.FullName, lines);
        return f;
    }

    internal static readonly AttemptConfiguration V6Multi = (false, GeometryEngineVersion.V6);
    internal static readonly AttemptConfiguration V6Single = (true, GeometryEngineVersion.V6);

    [Fact]
    public async Task ProcessExitingWithZeroIsNeverReportedAsCancelled()
    {
        // #593 case 1: the end of the process used to race with the memory check, which runs every 250ms
        for (int i = 0; i < 40; i++)
        {
            var sleep = 230 + (i % 5) * 10; // around the first memory check
            var source = Script("progress 10 Starting", $"sleep {sleep}", "write done");
            var mesher = FakeMesher(V6Multi, V6Single);

            var result = await mesher.EnsureGeometryAsync(source, false);

            Assert.True(result != "", $"run {i}: {string.Join(" | ", mesher.SummaryExecution)}");
            Assert.Equal("V6 multiThread, ExitCodeOK, meshed", mesher.SummaryExecution.Last());
            Assert.Equal(2, mesher.SummaryExecution.Count); // arguments and outcome of a single attempt
        }
    }

    [Fact]
    public async Task OutputOfACrashedAttemptIsReplacedByTheNextOne()
    {
        // #593 case 2: the output of an attempt must not make the next ones fail
        var source = Script(
            "when st=False: write first",
            "when st=False: exit -1073740940",
            "write second");
        var mesher = FakeMesher(V6Multi, V6Single);

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal("second", File.ReadAllText(result));
        Assert.Contains(mesher.SummaryExecution, s => s.Contains("heap corruption") && s.EndsWith("CRASH"));
    }

    [Fact]
    public async Task AttemptLongerThanTheTimeoutIsStoppedAlsoWhileReportingProgress()
    {
        // TimeOutMilliseconds is the total duration of an attempt, as in 6.3.897
        var lines = Enumerable.Range(0, 50).SelectMany(i => new[] { $"progress {i} Working", "sleep 100" }).Append("write done");
        var source = Script(lines.ToArray());
        var mesher = FakeMesher(V6Multi);
        mesher.TimeOutMilliseconds = 800;

        var sw = Stopwatch.StartNew();
        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal("", result);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"took {sw.ElapsedMilliseconds}ms");
        Assert.Equal("V6 multiThread, TIMEOUT after 0.8s", mesher.SummaryExecution.Last(s => s.StartsWith("V6")));
    }

    [Fact]
    public async Task InactivityTimeoutStopsAnAttemptWithoutProgress()
    {
        var source = Script("progress 1 Starting", "sleep 20000");
        var mesher = FakeMesher(V6Multi);
        mesher.InactivityTimeOutMilliseconds = 500;

        var sw = Stopwatch.StartNew();
        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal("", result);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"took {sw.ElapsedMilliseconds}ms");
        Assert.Equal("V6 multiThread, TIMEOUT, no progress for 0.5s", mesher.SummaryExecution.Last(s => s.StartsWith("V6")));
    }

    [Fact]
    public async Task InactivityTimeoutRestartsWithProgress()
    {
        // #593 case 6: with the inactivity timeout, a conversion that keeps reporting progress is not stopped
        var lines = Enumerable.Range(0, 8).SelectMany(i => new[] { $"progress {i * 10} Working", "sleep 300" }).Append("write done");
        var source = Script(lines.ToArray());
        var mesher = FakeMesher(V6Multi);
        mesher.InactivityTimeOutMilliseconds = 800;

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.True(result != "", string.Join(" | ", mesher.SummaryExecution));
    }

    [Fact]
    public async Task AttemptOverTheMemoryLimitIsStopped()
    {
        var source = Script("alloc 300", "sleep 20000");
        var mesher = FakeMesher(V6Multi);

        var result = await mesher.EnsureGeometryAsync(source, false, maxMemMb: 100);

        Assert.Equal("", result);
        Assert.Contains(mesher.SummaryExecution, s => s.StartsWith("V6 multiThread, MEMORY LIMIT"));
    }

    [Fact]
    public async Task CancellingStopsTheProcessPromptlyAndLeavesNoOutput()
    {
        var source = Script("progress 1 Starting", "write partial", "sleep 30000");
        var mesher = FakeMesher(V6Multi, V6Single);
        using var cts = new CancellationTokenSource();

        var sw = Stopwatch.StartNew();
        var task = mesher.EnsureGeometryAsync(source, false, cts.Token);
        await Task.Delay(700);
        var cancelledAt = sw.ElapsedMilliseconds;
        cts.Cancel();
        var result = await task;

        Assert.Equal("", result);
        Assert.True(sw.ElapsedMilliseconds - cancelledAt < 1000, $"stopped {sw.ElapsedMilliseconds - cancelledAt}ms after the cancellation");
        Assert.Equal("V6 multiThread, CANCELLED by the caller", mesher.SummaryExecution.Last());
        Assert.Equal(new[] { "model.ifc" }, folder.GetFiles().Select(f => f.Name));
    }

    [Fact]
    public async Task ParameterErrorsAreNotRetried()
    {
        var source = Script("exit 1");
        var mesher = FakeMesher(V6Multi, V6Single);

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal("", result);
        Assert.Equal("V6 multiThread, ExitCodeParamError, ABORTED", mesher.SummaryExecution.Last());
        Assert.Equal(2, mesher.SummaryExecution.Count);
    }

    [Fact]
    public async Task EveryAttemptIsTriedWhenAllCrash()
    {
        var source = Script("exit -1073741819");
        var mesher = FakeMesher();

        var result = await mesher.EnsureGeometryAsync(source, false);

        Assert.Equal("", result);
        Assert.Equal(4, mesher.SummaryExecution.Count(s => s.Contains("access violation")));
        Assert.StartsWith("TOTALCRASH", mesher.SummaryExecution.Last());
    }
}
