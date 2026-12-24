using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Xbim.Geometry.GeomService.Shared;

namespace Xbim.Geometry.GeomService.FakeService;

/// <summary>
/// A stand-in for Xbim.Geometry.GeomService in the client tests. It accepts the same arguments and runs the
/// script found in the /in file, one command per line:
/// <code>
/// progress 50 Doing things       prints a progress line
/// sleep 200                      waits, in milliseconds
/// write some content             writes the output (the /out file, or the input with the .xbim extension);
///                                exits with 3 if the output exists and /overwrite is not true
/// alloc 300                      allocates and touches 300 MB
/// mark C:\some\file              creates the given file (e.g. to show that the process started)
/// exit 1                         exits with the given code
/// when st=False: exit -1         runs the command only when the argument /st has that value (case-insensitive)
/// </code>
/// At the end of the script the process exits with 0. Lines starting with # are comments.
/// The arguments are parsed with the parser of the real service (GeomServiceArguments): when they are invalid
/// the process exits with 1 at once, as the service does, so every test also checks what the client sends.
/// </summary>
internal static class Program
{
    private static readonly List<byte[]> Allocated = [];

    private static int Main(string[] args)
    {
        if (!GeomServiceArguments.TryParse(args, out var parsed, out var error))
        {
            Console.Error.WriteLine(error);
            return (int)ServiceExitCode.ExitCodeParamError;
        }
        // raw values, for the conditions of the script
        var parameters = args
            .Where(a => a.StartsWith("/", StringComparison.Ordinal))
            .Select(a => a.Substring(1).Split([':'], 2))
            .ToDictionary(p => p[0].ToLowerInvariant(), p => p.Length > 1 ? p[1] : "true");

        var input = parsed.Input!;
        if (!File.Exists(input))
            return (int)ServiceExitCode.ExitCodeNotFoundError;
        var output = parsed.Output ?? Path.ChangeExtension(input, "xbim");
        var overwrite = parsed.Overwrite;

        foreach (var raw in File.ReadAllLines(input))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            if (line.StartsWith("when ", StringComparison.OrdinalIgnoreCase))
            {
                var colon = line.IndexOf(':');
                var conditions = line.Substring(5, colon - 5).Split(',');
                line = line.Substring(colon + 1).Trim();
                if (!conditions.All(c => Matches(parameters, c)))
                    continue;
            }
            var parts = line.Split([' '], 2);
            var argument = parts.Length > 1 ? parts[1] : "";
            switch (parts[0].ToLowerInvariant())
            {
                case "progress":
                    Console.WriteLine(argument);
                    Console.Out.Flush();
                    break;
                case "sleep":
                    Thread.Sleep(int.Parse(argument));
                    break;
                case "write":
                    if (File.Exists(output) && !overwrite)
                        return 3;
                    var folder = Path.GetDirectoryName(Path.GetFullPath(output));
                    if (!string.IsNullOrEmpty(folder))
                        Directory.CreateDirectory(folder);
                    File.WriteAllText(output, argument);
                    break;
                case "alloc":
                    var block = new byte[int.Parse(argument) * 1024 * 1024];
                    for (int i = 0; i < block.Length; i += 4096)
                        block[i] = 1;
                    Allocated.Add(block);
                    break;
                case "mark":
                    File.WriteAllText(argument, string.Join(" ", args));
                    break;
                case "exit":
                    return int.Parse(argument);
                default:
                    Console.Error.WriteLine($"Unknown command: {line}");
                    return 99;
            }
        }
        return 0;
    }

    private static bool Matches(Dictionary<string, string> parameters, string condition)
    {
        var kv = condition.Split('=');
        return parameters.TryGetValue(kv[0].Trim().ToLowerInvariant(), out var value)
            && value.Equals(kv[1].Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
