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

        /// <summary>
        /// Converts an IFC file to the default output path (<see cref="GetDefaultOutputPath(FileInfo)"/>).
        /// Same as <see cref="EnsureGeometryAsync(FileInfo, MeshingOptions, CancellationToken)"/> with these options.
        /// </summary>
        /// <returns>The path of the .xbim file, or an empty string if the conversion failed (see <see cref="SummaryExecution"/>).
        /// Files that are not .ifc or .ifczip are returned as they are.</returns>
        public Task<string> EnsureGeometryAsync(
            FileInfo f, bool adjustWcs, CancellationToken cancellationToken = default,
            ProgressReport? progressDelegate = null, LogLevel logLevel = LogLevel.Debug,
            int maxMemMb = 1024, bool skipGeom = false, ExpressValidation validateLevel = ExpressValidation.None)
        {
            var options = new MeshingOptions
            {
                AdjustWcs = adjustWcs,
                Progress = progressDelegate,
                LogLevel = logLevel,
                MaxMemMb = maxMemMb,
                SkipGeom = skipGeom,
                ValidateLevel = validateLevel,
            };
            return EnsureGeometryAsync(f, options, cancellationToken);
        }

        /// <summary>
        /// Converts an IFC file in a separate process, trying each entry of <see cref="AttemptSequence"/> until one succeeds.
        /// Each attempt writes its own temporary file, which replaces the output only when the attempt succeeds:
        /// a failed conversion leaves an existing output unchanged.
        /// </summary>
        /// <returns>The path of the .xbim file, or an empty string if the conversion failed (see <see cref="SummaryExecution"/>).
        /// Files that are not .ifc or .ifczip are returned as they are.</returns>
        public async Task<string> EnsureGeometryAsync(FileInfo source, MeshingOptions options, CancellationToken cancellationToken = default)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));
            if (ExecutableFullPath == null)
            {
                return "";
            }
            if (source.Extension.ToLowerInvariant() == ".ifc" || source.Extension.ToLowerInvariant() == ".ifczip")
            {
                // needs conversion
                return await ConvertItAsync(source, options, cancellationToken).ConfigureAwait(false);
            }
            return source.FullName;
        }

        /// <summary>
        /// The output used when <see cref="MeshingOptions.OutputPath"/> is not set: the source with the <c>.xbim</c> extension.
        /// </summary>
        public static string GetDefaultOutputPath(FileInfo source)
        {
            return Path.ChangeExtension(source.FullName, "xbim");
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
        /// <c>V6 multiThread, ExitCodeOK, meshed</c>, <c>V6 multiThread, TIMEOUT after ...</c>, <c>..., TIMEOUT, no progress for ...</c>, <c>..., MEMORY LIMIT, ...</c>,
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

        private async Task<string> ConvertItAsync(FileInfo ifcfile, MeshingOptions options, CancellationToken cancellationToken)
        {
            var maxMemBytes = options.MaxMemMb * 1024L * 1024L;
            summaryExecution = [];
            reportProgressUp = options.Progress;
            var destination = Path.GetFullPath(options.OutputPath ?? GetDefaultOutputPath(ifcfile));
            var logDirectory = options.LogDirectory is null ? null : Path.GetFullPath(options.LogDirectory);
            fileProcessDump = Path.Combine(logDirectory ?? ifcfile.DirectoryName ?? "", Path.GetFileNameWithoutExtension(ifcfile.Name) + ".dmp");

            if (File.Exists(destination))
            {
                if (!options.Overwrite)
                {
                    summaryExecution.Add($"OUTPUT ALREADY PRESENT {destination}, not replaced because Overwrite is false");
                    return string.Empty;
                }
                var lockReason = GetLockReason(destination);
                if (lockReason is not null)
                {
                    summaryExecution.Add($"DESTINATION LOCKED {destination}: {lockReason}");
                    return string.Empty;
                }
            }
            var destinationFolder = Path.GetDirectoryName(destination)!;
            try
            {
                Directory.CreateDirectory(destinationFolder);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                summaryExecution.Add($"DESTINATION FOLDER NOT CREATED {destinationFolder}: {ex.Message}");
                return string.Empty;
            }
            // Stage next to the destination when it is on a local drive, so that the final move is a rename;
            // for network folders stage in %TEMP%, so that the database is written locally.
            var stagingFolder = IsLocalDirectory(destinationFolder) ? destinationFolder : Path.GetTempPath();
            var esentFormat = options.EsentFormat ?? EsentFormat;

            iIteration = 0;
            foreach (var attempt in AttemptSequence)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    summaryExecution.Add($"{attempt}, CANCELLED by the caller");
                    return string.Empty;
                }
                iIteration++;
                var attemptId = Guid.NewGuid().ToString("N");
                var stagedOutput = Path.Combine(stagingFolder, $".gs-{attemptId}.xbim");
                bool delivered = false;
                try
                {
                    List<string> argsList = [
                        QuotedParam("in", ifcfile.FullName),
                        MakeParam("adjust", options.AdjustWcs),
                        MakeParam("st", attempt.useSingleThread),
                        MakeParam("eng", attempt.engineVer),
                        MakeParam("log", RequestLog),
                        MakeParam("progress", true),
                        MakeParam("ll", options.LogLevel),
                        MakeParam("overwrite", true),
                        QuotedParam("out", stagedOutput),
                        ];
                    if (logDirectory is not null)
                        argsList.Add(QuotedParam("logdir", logDirectory));
                    if (!string.IsNullOrEmpty(esentFormat))
                        argsList.Add(MakeParam("esent", esentFormat!));
                    if (options.SkipGeom)
                        argsList.Add(MakeParam("skipgeometry", true));
                    if (options.ValidateLevel != ExpressValidation.None)
                        argsList.Add(MakeParam("validate", options.ValidateLevel));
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
                            return string.Empty;
                        case AttemptStop.Timeout:
                            summaryExecution.Add($"{attempt}, TIMEOUT after {TimeOutMilliseconds / 1000.0:0.#}s");
                            continue;
                        case AttemptStop.InactivityTimeout:
                            summaryExecution.Add($"{attempt}, TIMEOUT, no progress for {InactivityTimeOutMilliseconds / 1000.0:0.#}s");
                            continue;
                        case AttemptStop.MemoryLimit:
                            summaryExecution.Add($"{attempt}, MEMORY LIMIT, using {FormatBytes(result.WorkingSet)} (limit {options.MaxMemMb} MB)");
                            continue;
                    }

                    var exitCode = (ExitCodes)result.ExitCode;
                    switch (exitCode)
                    {
                        case ExitCodes.ExitCodeOK:
                        case ExitCodes.ExitCodeErrorCopying when await WaitForFileAsync(stagedOutput).ConfigureAwait(false):
                            if (!File.Exists(stagedOutput))
                            {
                                summaryExecution.Add($"{attempt}, {exitCode}, NO OUTPUT produced");
                                continue;
                            }
                            try
                            {
                                MoveOverwrite(stagedOutput, destination);
                            }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                            {
                                // the conversion worked: another engine would not change the outcome
                                summaryExecution.Add($"{attempt}, {exitCode}, DESTINATION LOCKED {destination}: {ex.Message}");
                                return string.Empty;
                            }
                            delivered = true;
                            summaryExecution.Add($"{attempt}, {ExitCodes.ExitCodeOK}, meshed");
                            return destination;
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
                            summaryExecution.Add($"{attempt}, {exitCode}, OUTPUT ALREADY PRESENT {stagedOutput}");
                            continue;
                    }
                    summaryExecution.Add($"{attempt}, {DescribeExitCode(result.ExitCode)}, CRASH");
                }
                finally
                {
                    if (!delivered)
                        DeleteAttemptFiles(stagingFolder, attemptId);
                }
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

        /// <summary>
        /// Removes what an attempt left in the staging folder: its output and, if the service was stopped or crashed,
        /// the service's own staging files, whose names contain the id of the attempt.
        /// </summary>
        private static void DeleteAttemptFiles(string stagingFolder, string attemptId)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(stagingFolder, $"*{attemptId}*"))
                    TryDelete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Debug.WriteLine($"Could not clean {stagingFolder}: {ex.Message}");
            }
        }

        private static async Task<bool> WaitForFileAsync(string path)
        {
            var s = Stopwatch.StartNew();
            while (!IsFileReady(path) && s.ElapsedMilliseconds < 5000)
                await Task.Delay(500).ConfigureAwait(false);
            return IsFileReady(path);
        }

        /// <summary>Moves a file, replacing the destination if it exists (net472 has no File.Move with overwrite).</summary>
        private static void MoveOverwrite(string source, string destination)
        {
#if NET
            File.Move(source, destination, true);
#else
            if (!File.Exists(destination))
                File.Move(source, destination);
            else if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
                File.Replace(source, destination, null, true);
            else
            {
                File.Copy(source, destination, true);
                File.Delete(source);
            }
#endif
        }

        /// <summary>Null when the file can be replaced, otherwise the reason why not.</summary>
        private static string? GetLockReason(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return null;
            }
            catch (IOException ex)
            {
                return ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                return ex.Message;
            }
        }

        private static bool IsLocalDirectory(string? dir)
        {
            if (string.IsNullOrEmpty(dir) || dir!.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            try
            {
                var root = Path.GetPathRoot(dir);
                if (string.IsNullOrEmpty(root))
                    return false;
                return new DriveInfo(root).DriveType != DriveType.Network;
            }
            catch (Exception)
            {
                return false;
            }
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

        private static string QuotedParam(string paramName, string path)
        {
            // a trailing backslash would escape the closing quote
            if (path.EndsWith("\\", StringComparison.Ordinal))
                path += ".";
            return $"\"/{paramName}:{path}\"";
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
