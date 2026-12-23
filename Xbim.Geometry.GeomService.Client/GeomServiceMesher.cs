using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Xbim.Geometry.GeomService.Client
{
    public delegate void ProgressReport(int percent, string message);

    public enum GeometryEngineVersion
    {
        V5,
        V6
    }

    public enum ExpressValidation
    {
        None = 0,
        ValidateOnly = 1,
        ValidateAndLog = 2
    }

    /// <summary>
    /// Passes the meshing call to an external executable in a separate thread.
    /// This one passes the loglevel parameter as appropriate to the external exe.
    /// </summary>
    public class GeomServiceMesher
    {
        private string? ExecutableFullPath = null;

        private const string ExeName = "Xbim.Geometry.GeomService.exe";

        public bool ExecutableFound => ExecutableFullPath != null;

        public GeomServiceMesher()
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;

            // Check in the 'GeomService' subdirectory first (standard NuGet behavior)
            var nugetPath = Path.Combine(baseDir, "GeomService", ExeName);
            if (File.Exists(nugetPath))
            {
                ExecutableFullPath = nugetPath;
            }
            else
            {
                // Fallback to the application root directory
                var rootPath = Path.Combine(baseDir, ExeName);
                if (File.Exists(rootPath))
                {
                    ExecutableFullPath = rootPath;
                }
            }
            // Note: the service ships its own .exe.config with the binding redirects for its own dependency graph;
            // it must not be replaced with the host application's config, whose redirects target different versions.
        }

        public async Task<string> EnsureGeometryAsync(
            FileInfo f, bool adjustWcs, CancellationToken cancellationToken = default,
            ProgressReport? progressDelegate = null, LogLevel logLevel = LogLevel.Debug,
            int maxMemMb = 1024, bool skipGeom = false, ExpressValidation validateLevel = ExpressValidation.None)
        {
            if (ExecutableFullPath == null)
            {
                return "";
            }
            if (f.Extension.ToLowerInvariant() == ".ifc" || f.Extension.ToLowerInvariant() == ".ifczip")
            {
                // needs conversion
                return await ConvertItAsync(f, adjustWcs, cancellationToken, progressDelegate, logLevel, maxMemMb, skipGeom, validateLevel);
            }
            return f.FullName;
        }

        public bool RequestLog { get; set; } = true;

        /// <summary>
        /// Esent database format passed to the service as <c>/esent:</c>, using the names of
        /// <c>Xbim.IO.Esent.EngineFormatVersion</c> (e.g. <c>Default</c>, <c>JET_efvSynchronousLVCleanup</c>).
        /// When null or empty (the default) the parameter is not passed and the service uses its own default.
        /// </summary>
        public string? EsentFormat { get; set; }

        public int TimeOutMilliseconds { get; set; } = 30000; // default 30 seconds timeout

        ProgressReport? reportProgressUp;

        public IReadOnlyList<string> SummaryExecution => summaryExecution.AsReadOnly();

        private List<string> summaryExecution = new List<string>();

        int iIteration = 0;

        int iProcessId = -1;

        string fileProcessDump = "";

        public List<AttemptConfiguration> AttemptSequence { get; set; } = [
                (false, GeometryEngineVersion.V6),
                (true, GeometryEngineVersion.V6),
                (false, GeometryEngineVersion.V5),
                (true, GeometryEngineVersion.V5),
                ];

        private async Task<string> ConvertItAsync(FileInfo ifcfile, bool adjustWcs,
            CancellationToken cancellationToken, ProgressReport? progressDelegate,
            LogLevel logLevel, int maxMemMb, bool skipGeom, ExpressValidation validateLevel)
        {
            var maxMemBytes = maxMemMb * 1024L * 1024L;
            summaryExecution = [];
            reportProgressUp = progressDelegate;
            var xbimFileName = new FileInfo(Path.ChangeExtension(ifcfile.FullName, "xbim"));
            if (xbimFileName.Exists)
                File.Delete(xbimFileName.FullName);
            string infileParam =
                $"""
				"/in:{ifcfile.FullName}"
				""";

            fileProcessDump = Path.ChangeExtension(ifcfile.FullName, "dmp");

            // doing this wrapped in a task.run() to remove the "missing await" warning/error
            string adjustParam = await Task.Run(() => MakeParam("adjust", adjustWcs));
            iIteration = 0;
            foreach (var attempt in AttemptSequence)
            {
                iIteration++;
                string stParam = MakeParam("st", attempt.useSingleThread);
                string stEngine = MakeParam("eng", attempt.engineVer);
                string stLog = MakeParam("log", RequestLog);
                string stLogLevel = MakeParam("ll", logLevel);
                string stProg = MakeParam("progress", true);
                List<string> argsList = [infileParam, adjustParam, stParam, stEngine, stLog, stProg, stLogLevel];
                if (!string.IsNullOrEmpty(EsentFormat))
                {
                    argsList.Add(MakeParam("esent", EsentFormat!));
                }
                if (skipGeom)
                {
                    argsList.Add(MakeParam("skipgeometry", true));
                }
                if (validateLevel != ExpressValidation.None)
                {
                    argsList.Add(MakeParam("validate", validateLevel));
                }
                var thisArguments = string.Join(" ", argsList);
                summaryExecution.Add(thisArguments);
                var tFullCommand = $"{ExecutableFullPath} {thisArguments}";
                Debug.WriteLine(tFullCommand);

                var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = ExecutableFullPath,
                        Arguments = thisArguments,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                    }
                };
                process.OutputDataReceived += ProcessDataReceived;

                process.Start();
                process.BeginOutputReadLine();
                iProcessId = process.Id;

                bool isMainCompleted = false;
                try
                {
                    // we start two tasks, one performs the computation, another for timeout check
                    using var ctsControlTasksCancellation = new CancellationTokenSource();
                    int timeoutMilliseconds = TimeOutMilliseconds;
                    var waitForExitTask = Task.Run(() => process.WaitForExit(), cancellationToken);
                    var timeoutTask = Task.Delay(timeoutMilliseconds, ctsControlTasksCancellation.Token);
                    var memoryCheckTask = Task.Run(() =>
                    {
                        while (!process.HasExited)
                        {
                            try
                            {
                                process.Refresh();
                                DebugMem(process);
                                if (process.WorkingSet64 > maxMemBytes)
                                {
                                    summaryExecution.Add($"{attempt}, cancelling for memory limit, using {FormatBytes(process.WorkingSet64)}");
                                    Debug.WriteLine($"Process {process.Id} is using too much memory: {process.WorkingSet64} bytes. Killing it.");
                                    process.Kill();
                                    break;
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"Error checking memory usage for process {process.Id}: {ex.Message}");
                                break;
                            }
                            Thread.Sleep(1000); // Check every second
                        }
                    }, ctsControlTasksCancellation.Token);
                    var completedTask = await Task.WhenAny(waitForExitTask, timeoutTask, memoryCheckTask);

                    if (completedTask == waitForExitTask)
                    {
                        // Process exited - no timeout, but possible crash
                        isMainCompleted = true;
                        ctsControlTasksCancellation.Cancel(); // Cancel the timeout task and the memory check task
                    }
                    else
                    {
                        // stop occurred, kill the process
                        if (!process.HasExited)
                        {
                            process.Kill();
                            await waitForExitTask; // Ensure process resources are released
                        }
                        summaryExecution.Add($"{attempt}, CANCELLED");
                        continue;
                    }
                }
                catch (Exception)
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit();
                    }
                    if (!isMainCompleted)
                    {
                        iProcessId = -1;
                        throw;
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                    summaryExecution.Add($"{attempt}, CANCELLED");
                    iProcessId = -1;
                    return string.Empty;
                }
                ExitCodes exitCode = ExitCodes.ExitCodeUndefinedError;
                try
                {
                    exitCode = (ExitCodes)process.ExitCode;
                }
                catch { }
                

                var ret = $"{attempt}, {exitCode}, meshed";
                if (exitCode == ExitCodes.ExitCodeOK)
                {
                    summaryExecution.Add(ret);
                    iProcessId = -1;
                    return xbimFileName.FullName;
                }
                else if (exitCode == ExitCodes.ExitCodeInvalidIFC)
                {
                    summaryExecution.Add($"INVALIDFILE PARSING {ifcfile.FullName}");
                    iProcessId = -1;
                    return string.Empty;
                }
                else if (exitCode == ExitCodes.ExitCodeExceptionValidating || exitCode == ExitCodes.ExitCodeParamError)
                {
                    // neither depends on the engine or threading, so retrying with another attempt configuration would not help
                    summaryExecution.Add($"{attempt}, {exitCode}, ABORTED");
                    iProcessId = -1;
                    return string.Empty;
                }
                // check that the process is completed
                if (exitCode == ExitCodes.ExitCodeErrorCopying) // problem copying, we can try to wait a bit longer
                {
                    var s = Stopwatch.StartNew();
                    while (!IsFileReady(xbimFileName.FullName) && s.ElapsedMilliseconds < 5000)
                    {
                        Debug.WriteLine($"Waited {s.ElapsedMilliseconds}msec");
                        Thread.Sleep(1500);
                    }
                    if (IsFileReady(xbimFileName.FullName))
                    {
                        summaryExecution.Add(ret);
                        iProcessId = -1;
                        return xbimFileName.FullName;
                    }
                }
                summaryExecution.Add($"{attempt}, {exitCode}, CRASH");
            }
            summaryExecution.Add($"TOTALCRASH {ifcfile.FullName}");
            iProcessId = -1;
            return string.Empty;
        }

        private void DebugMem(Process process)
        {
            string[] t = [
                FormatBytes(process.WorkingSet64),
                FormatBytes(process.PrivateMemorySize64),
                FormatBytes(process.VirtualMemorySize64)
                ];
            Debug.WriteLine($"mem: {t[0]}, prvt: {t[1]}, vrt: {t[2]}");
        }

        private static string FormatBytes(long bytes)
        {
            return $"{bytes / 1024.0 / 1024.0:F2} MB";
        }

        private readonly Regex regExProgressString = new Regex(@"^(?<percent>[+-]?\d+)(?<description>.*)$", RegexOptions.Compiled);

        private void ProcessDataReceived(object sender, DataReceivedEventArgs args)
        {
            if (args.Data != null && reportProgressUp is not null)
            {
                var m = regExProgressString.Match(args.Data);
                if (m.Success)
                {
                    if (int.TryParse(m.Groups["percent"].Value, out var prog))
                    {
                        reportProgressUp?.Invoke(prog, $"{m.Groups["description"].Value.Trim()}{(iIteration > 1 ? $" ({iIteration})" : "")}");
                    }
                }
            }
        }

        static bool IsFileReady(string filename)
        {
            try
            {
                using FileStream inputStream = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.None);
                return inputStream.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string MakeParam(string paramName, object paramValue)
        {
            return $"/{paramName}:{paramValue}";
        }

        public void RequestDumpStack()
        {
            if (iProcessId == -1)
                return;
            summaryExecution.Add($"Requesting process dump... {fileProcessDump}");
            Process.Start("werfault.exe", $"-u -p {iProcessId}");
        }
    }

    public record struct AttemptConfiguration(bool useSingleThread, GeometryEngineVersion engineVer)
    {
        public static implicit operator (bool useSingleThread, GeometryEngineVersion engineVer)(AttemptConfiguration value)
        {
            return (value.useSingleThread, value.engineVer);
        }

        public static implicit operator AttemptConfiguration((bool useSingleThread, GeometryEngineVersion engineVer) value)
        {
            return new AttemptConfiguration(value.useSingleThread, value.engineVer);
        }

        public override string ToString()
        {
            return $"{engineVer} {(useSingleThread ? "singleThread" : "multiThread")}";
        }
    }

    // Duplicate ExitCodes here so we don't have to reference Xbim.Geometry.GeomService assembly
    public enum ExitCodes
    {
        ExitCodeOK = 0,
        ExitCodeParamError = 1,
        ExitCodeNotFoundError = 2,
        ExitCodeXbimAlreadyFound = 3,
        ExitCodeErrorCopying = 4,
        ExitCodeUndefinedError = 5,
        ExitCodeInvalidIFC = 6,
        ExitCodeExceptionValidating = 7,
    }
}
