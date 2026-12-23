using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    /// Passes the meshing call to an external executable (Xbim.Geometry.GeomService), so that native crashes
    /// of the geometry engine do not affect the calling process. Each entry of <see cref="AttemptSequence"/>
    /// is tried in turn until one succeeds.
    /// </summary>
    public class GeomServiceMesher
    {
        private string? ExecutableFullPath = null;

        private const string ExeName = "Xbim.Geometry.GeomService.exe";

        public bool ExecutableFound => ExecutableFullPath != null;

        /// <summary>
        /// Uses the service in the <c>GeomService</c> folder of the application (where the package puts it),
        /// or else next to the application.
        /// </summary>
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

        /// <summary>
        /// Uses the service executable at the given path.
        /// </summary>
        public GeomServiceMesher(string executableFullPath)
        {
            if (File.Exists(executableFullPath))
                ExecutableFullPath = Path.GetFullPath(executableFullPath);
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
                return await ConvertItAsync(f, adjustWcs, cancellationToken, progressDelegate, logLevel, maxMemMb, skipGeom, validateLevel).ConfigureAwait(false);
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

        /// <summary>
        /// Maximum duration of each attempt (default 30 seconds); the next attempt is started when it is exceeded.
        /// Raise it for large models. Zero or less: no limit.
        /// </summary>
        public int TimeOutMilliseconds { get; set; } = 30000;

        /// <summary>
        /// When greater than zero, an attempt is also stopped when the service reports no progress for this long:
        /// a hung service is detected early while a slow one keeps going (within <see cref="TimeOutMilliseconds"/>).
        /// Default zero: not used.
        /// </summary>
        public int InactivityTimeOutMilliseconds { get; set; } = 0;

        /// <summary>
        /// How often a running attempt is checked for the memory limit, the timeout and the cancellation token.
        /// </summary>
        public int MonitorIntervalMilliseconds { get; set; } = 250;

        ProgressReport? reportProgressUp;

        /// <summary>
        /// For each attempt, the arguments passed to the service followed by its outcome, e.g.
        /// <c>V6 multiThread, ExitCodeOK, meshed</c>, <c>V6 multiThread, TIMEOUT, ...</c>, <c>..., MEMORY LIMIT, ...</c>,
        /// <c>..., CANCELLED by the caller</c>, <c>..., CRASH, exit code ...</c> or <c>..., OUTPUT ALREADY PRESENT</c>.
        /// </summary>
        public IReadOnlyList<string> SummaryExecution => summaryExecution.AsReadOnly();

        private List<string> summaryExecution = new List<string>();

        int iIteration = 0;

        int iProcessId = -1;

        string fileProcessDump = "";

        // Stopwatch ticks of the last line received from the running service
        long lastActivityTicks;

        public List<AttemptConfiguration> AttemptSequence { get; set; } = [
                (false, GeometryEngineVersion.V6),
                (true, GeometryEngineVersion.V6),
                (false, GeometryEngineVersion.V5),
                (true, GeometryEngineVersion.V5),
                ];

        private enum AttemptStop
        {
            /// <summary>The process ended by itself: its exit code decides the outcome.</summary>
            Exited,
            Timeout,
            InactivityTimeout,
            MemoryLimit,
            Cancelled,
        }

        private readonly struct AttemptResult
        {
            public AttemptResult(AttemptStop stop, int exitCode, long workingSet)
            {
                Stop = stop;
                ExitCode = exitCode;
                WorkingSet = workingSet;
            }

            public AttemptStop Stop { get; }
            public int ExitCode { get; }
            public long WorkingSet { get; }
        }

        private async Task<string> ConvertItAsync(FileInfo ifcfile, bool adjustWcs,
            CancellationToken cancellationToken, ProgressReport? progressDelegate,
            LogLevel logLevel, int maxMemMb, bool skipGeom, ExpressValidation validateLevel)
        {
            var maxMemBytes = maxMemMb * 1024L * 1024L;
            summaryExecution = [];
            reportProgressUp = progressDelegate;
            var xbimFileName = new FileInfo(Path.ChangeExtension(ifcfile.FullName, "xbim"));
            string infileParam =
                $"""
				"/in:{ifcfile.FullName}"
				""";

            fileProcessDump = Path.ChangeExtension(ifcfile.FullName, "dmp");

            string adjustParam = MakeParam("adjust", adjustWcs);
            iIteration = 0;
            foreach (var attempt in AttemptSequence)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    summaryExecution.Add($"{attempt}, CANCELLED by the caller");
                    return string.Empty;
                }
                iIteration++;
                // a previous attempt may have left its output: every attempt starts from scratch
                if (File.Exists(xbimFileName.FullName))
                    File.Delete(xbimFileName.FullName);

                string stParam = MakeParam("st", attempt.useSingleThread);
                string stEngine = MakeParam("eng", attempt.engineVer);
                string stLog = MakeParam("log", RequestLog);
                string stLogLevel = MakeParam("ll", logLevel);
                string stProg = MakeParam("progress", true);
                List<string> argsList = [infileParam, adjustParam, stParam, stEngine, stLog, stProg, stLogLevel, MakeParam("overwrite", true)];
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
                Debug.WriteLine($"{ExecutableFullPath} {thisArguments}");

                AttemptResult result;
                try
                {
                    result = await RunAttemptAsync(thisArguments, maxMemBytes, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    iProcessId = -1;
                }

                switch (result.Stop)
                {
                    case AttemptStop.Cancelled:
                        summaryExecution.Add($"{attempt}, CANCELLED by the caller");
                        TryDelete(xbimFileName.FullName);
                        return string.Empty;
                    case AttemptStop.Timeout:
                        summaryExecution.Add($"{attempt}, TIMEOUT after {TimeOutMilliseconds / 1000.0:0.#}s");
                        continue;
                    case AttemptStop.InactivityTimeout:
                        summaryExecution.Add($"{attempt}, TIMEOUT, no progress for {InactivityTimeOutMilliseconds / 1000.0:0.#}s");
                        continue;
                    case AttemptStop.MemoryLimit:
                        summaryExecution.Add($"{attempt}, MEMORY LIMIT, using {FormatBytes(result.WorkingSet)} (limit {maxMemMb} MB)");
                        continue;
                }

                var exitCode = (ExitCodes)result.ExitCode;
                switch (exitCode)
                {
                    case ExitCodes.ExitCodeOK:
                        summaryExecution.Add($"{attempt}, {exitCode}, meshed");
                        return xbimFileName.FullName;
                    case ExitCodes.ExitCodeInvalidIFC:
                        summaryExecution.Add($"INVALIDFILE PARSING {ifcfile.FullName}");
                        return string.Empty;
                    case ExitCodes.ExitCodeExceptionValidating:
                    case ExitCodes.ExitCodeParamError:
                    case ExitCodes.ExitCodeNotFoundError:
                        // neither depends on the engine or threading, so retrying with another attempt configuration would not help
                        summaryExecution.Add($"{attempt}, {exitCode}, ABORTED");
                        return string.Empty;
                    case ExitCodes.ExitCodeXbimAlreadyFound:
                        summaryExecution.Add($"{attempt}, {exitCode}, OUTPUT ALREADY PRESENT {xbimFileName.FullName}");
                        continue;
                    case ExitCodes.ExitCodeErrorCopying:
                        // problem copying, we can try to wait a bit longer
                        var s = Stopwatch.StartNew();
                        while (!IsFileReady(xbimFileName.FullName) && s.ElapsedMilliseconds < 5000)
                        {
                            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
                        }
                        if (IsFileReady(xbimFileName.FullName))
                        {
                            summaryExecution.Add($"{attempt}, {exitCode}, meshed");
                            return xbimFileName.FullName;
                        }
                        break;
                }
                summaryExecution.Add($"{attempt}, {DescribeExitCode(result.ExitCode)}, CRASH");
            }
            summaryExecution.Add($"TOTALCRASH {ifcfile.FullName}");
            return string.Empty;
        }

        /// <summary>
        /// Runs one service process. The outcome is decided from what happened to the process, not from the order
        /// in which the waits complete: a process that ended by itself is always judged by its exit code.
        /// </summary>
        private async Task<AttemptResult> RunAttemptAsync(string arguments, long maxMemBytes, CancellationToken cancellationToken)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ExecutableFullPath,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                },
                EnableRaisingEvents = true,
            };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult(true);
            process.OutputDataReceived += ProcessDataReceived;

            Interlocked.Exchange(ref lastActivityTicks, Stopwatch.GetTimestamp());
            var duration = Stopwatch.StartNew();
            process.Start();
            process.BeginOutputReadLine();
            iProcessId = process.Id;

            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stop = AttemptStop.Exited;
            long workingSet = 0;
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                while (true)
                {
                    await Task.WhenAny(exited.Task, cancelled.Task, Task.Delay(MonitorIntervalMilliseconds)).ConfigureAwait(false);
                    if (process.HasExited)
                        break;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        stop = AttemptStop.Cancelled;
                        break;
                    }
                    if (TimeOutMilliseconds > 0 && duration.ElapsedMilliseconds > TimeOutMilliseconds)
                    {
                        stop = AttemptStop.Timeout;
                        break;
                    }
                    if (InactivityTimeOutMilliseconds > 0)
                    {
                        var idle = Stopwatch.GetTimestamp() - Interlocked.Read(ref lastActivityTicks);
                        if (idle * 1000.0 / Stopwatch.Frequency > InactivityTimeOutMilliseconds)
                        {
                            stop = AttemptStop.InactivityTimeout;
                            break;
                        }
                    }
                    try
                    {
                        process.Refresh();
                        workingSet = process.WorkingSet64;
                        DebugMem(process);
                    }
                    catch (InvalidOperationException)
                    {
                        // the process has just exited
                        continue;
                    }
                    if (workingSet > maxMemBytes)
                    {
                        stop = AttemptStop.MemoryLimit;
                        break;
                    }
                }
            }

            if (stop != AttemptStop.Exited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // it exited in the meantime
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // it is exiting
                }
            }
            // waits for the end of the process and of its redirected output
            await exited.Task.ConfigureAwait(false);
            process.WaitForExit();
            var exitCode = process.ExitCode;

            // the process may have completed by itself just before it was stopped for the timeout or the memory limit
            if (exitCode == (int)ExitCodes.ExitCodeOK && (stop == AttemptStop.Timeout || stop == AttemptStop.InactivityTimeout || stop == AttemptStop.MemoryLimit))
                stop = AttemptStop.Exited;
            return new AttemptResult(stop, exitCode, workingSet);
        }

        private static string DescribeExitCode(int exitCode)
        {
            if (Enum.IsDefined(typeof(ExitCodes), exitCode))
                return ((ExitCodes)exitCode).ToString();
            var hex = $"0x{unchecked((uint)exitCode):X8}";
            return exitCode switch
            {
                unchecked((int)0xC0000005) => $"exit code {exitCode} ({hex}, access violation)",
                unchecked((int)0xC0000374) => $"exit code {exitCode} ({hex}, heap corruption)",
                unchecked((int)0xC00000FD) => $"exit code {exitCode} ({hex}, stack overflow)",
                unchecked((int)0xE0434352) => $"exit code {exitCode} ({hex}, unhandled .NET exception)",
                _ => $"exit code {exitCode} ({hex})",
            };
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not delete {path}: {ex.Message}");
            }
        }

        [Conditional("DEBUG")]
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
            if (args.Data == null)
                return;
            Interlocked.Exchange(ref lastActivityTicks, Stopwatch.GetTimestamp());
            if (reportProgressUp is not null)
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
