using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Xbim.Geometry.GeomService.Shared;
using Xunit;

namespace Xbim.Geometry.GeomService.Client.Tests;

/// <summary>
/// The command line between client and service (Shared/GeomServiceArguments.cs, compiled into both).
/// </summary>
public class ArgumentContractTests
{
    [Theory]
    [InlineData(typeof(ExitCodes), typeof(ServiceExitCode))]
    [InlineData(typeof(ExpressValidation), typeof(ServiceValidation))]
    [InlineData(typeof(GeometryEngineVersion), typeof(ServiceEngine))]
    public void PublicEnumsOfTheClientMatchTheService(Type client, Type service)
    {
        static string[] Describe(Type t) => Enum.GetValues(t).Cast<object>().Select(v => $"{v}={Convert.ToInt32(v)}").ToArray();

        Assert.Equal(Describe(service), Describe(client));
    }

    private static IEnumerable<GeomServiceArguments> AllCombinations()
    {
        var paths = new[] { @"C:\Models\model.ifc", @"C:\With spaces\and.dots\model.ifczip" };
        var outputs = new string?[] { null, @"C:\Out put\.gs-0123.xbim" };
        var logDirs = new string?[] { null, @"C:\Log dir", @"C:\Trailing\" };
        foreach (var input in paths)
        foreach (var output in outputs)
        foreach (var logDir in logDirs)
        foreach (var engine in new[] { ServiceEngine.V5, ServiceEngine.V6 })
        foreach (var validation in Enum.GetValues(typeof(ServiceValidation)).Cast<ServiceValidation>())
        foreach (var flags in new[] { 0, 0b111111, 0b101010, 0b010101 })
        {
            yield return new GeomServiceArguments
            {
                Input = input,
                Output = output,
                LogDirectory = logDir,
                Engine = engine,
                Validation = validation,
                EsentFormat = (flags & 1) == 1 ? "JET_efvSynchronousLVCleanup" : null,
                LogLevel = (LogLevel)(flags % 7),
                SkipGeometry = (flags & 1) != 0,
                SingleThread = (flags & 2) != 0,
                AdjustWcs = (flags & 4) != 0,
                Progress = (flags & 8) != 0,
                Log = (flags & 16) != 0,
                Overwrite = (flags & 32) != 0,
            };
        }
    }

    private static readonly GeomServiceArguments[] Combinations = AllCombinations().ToArray();

    public static IEnumerable<object[]> CombinationIndexes() => Enumerable.Range(0, Combinations.Length).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(CombinationIndexes))]
    public void WhatTheClientWritesTheServiceParsesBack(int index)
    {
        var written = Combinations[index];
        var args = SplitLikeWindows(written.ToCommandLine());

        Assert.True(GeomServiceArguments.TryParse(args, out var parsed, out var error), error);
        Assert.Equal(Describe(written), Describe(parsed));
    }

    [Theory]
    [InlineData("/bogus:1", "Unknown argument")]
    [InlineData("/stx", "Unknown argument")]          // the old parser took any argument starting with /st
    [InlineData("/st:maybe", "Invalid value")]
    [InlineData("/eng:V7", "Invalid value")]
    [InlineData("/eng:1", "Invalid value")]           // only names, not numbers
    [InlineData("/ll:Verbose", "Invalid value")]
    [InlineData("/validate:All", "Invalid value")]
    [InlineData("/out:", "Missing value")]
    [InlineData("model.ifc", "Unexpected argument")]
    public void InvalidArgumentsAreRejected(string argument, string reason)
    {
        Assert.False(GeomServiceArguments.TryParse([@"/in:C:\model.ifc", argument], out _, out var error));
        Assert.Contains(reason, error);
    }

    [Fact]
    public void TheInputIsRequired()
    {
        Assert.False(GeomServiceArguments.TryParse(["/st:true"], out _, out var error));
        Assert.Contains("/in", error);
    }

    [Fact]
    public void NamesAndValuesAreCaseInsensitiveAndBooleansCanBeShort()
    {
        Assert.True(GeomServiceArguments.TryParse([@"/IN:C:\model.ifc", "/ST", "/Adjust:TRUE", "/eng:v5", "/LL:warning", "/log:true", "/log:false"], out var parsed, out var error), error);

        Assert.True(parsed.SingleThread);
        Assert.True(parsed.AdjustWcs);
        Assert.Equal(ServiceEngine.V5, parsed.Engine);
        Assert.Equal(LogLevel.Warning, parsed.LogLevel);
        Assert.False(parsed.Log); // the last one counts
    }

    [Fact]
    public void TheServiceRejectsUnknownArguments()
    {
        var (exitCode, output) = RunRealService(@"""/in:C:\does-not-matter.ifc"" /bogus:1");

        Assert.Equal((int)ExitCodes.ExitCodeParamError, exitCode);
        Assert.Contains("Unknown argument /bogus", output);
    }

    [Fact]
    public void TheHelpOfTheServiceListsEveryArgument()
    {
        var (_, help) = RunRealService("/help");

        var names = typeof(GeomServiceArguments).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.Name.EndsWith("Name"))
            .Select(f => (string)f.GetRawConstantValue()!);
        foreach (var name in names)
            Assert.Contains($"/{name}:", help);
    }

    private static (int ExitCode, string Output) RunRealService(string arguments)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "GeomService", "Xbim.Geometry.GeomService.exe");
        using var process = Process.Start(new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "the service did not exit");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private static string Describe(GeomServiceArguments a) => string.Join(" | ",
        a.Input, a.Output, a.LogDirectory is null ? null : Path.GetFullPath(a.LogDirectory).TrimEnd(Path.DirectorySeparatorChar) /* same folder */, a.Engine, a.EsentFormat, a.Validation,
        a.LogLevel, a.SkipGeometry, a.SingleThread, a.AdjustWcs, a.Progress, a.Log, a.Overwrite);

    // The splitting a process started with these arguments sees
    private static string[] SplitLikeWindows(string commandLine)
    {
        var argv = CommandLineToArgvW("program.exe " + commandLine, out var count);
        if (argv == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            return Enumerable.Range(1, count - 1)
                .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!)
                .ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
