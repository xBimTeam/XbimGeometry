using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using System.Diagnostics;
using Xbim.Common.Configuration;
using Xbim.Common.Enumerations;
using Xbim.Common.ExpressValidation;
using Xbim.Geometry.Abstractions;
using Xbim.Ifc;
using Xbim.IO.Esent;
using Xbim.ModelGeometry.Scene;

using Xbim.Geometry.GeomService.Shared;
using ExitCodes = Xbim.Geometry.GeomService.Shared.ServiceExitCode;
using ExpressValidation = Xbim.Geometry.GeomService.Shared.ServiceValidation;

namespace Xbim.Geometry.GeomService
{
    internal class Program
    {
        private static string ServiceVersion =>
            typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?? typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown";

        static int Main(string[] args)
        {
            if (args.Length == 1 && 
                    (
                        args[0] == "/help"|| 
                        args[0] == "/?"
                    )
                )
                return PrintHelp();
            if (!GeomServiceArguments.TryParse(args, out var parsed, out var argumentError))
            {
                Console.Error.WriteLine(argumentError);
                Console.Error.WriteLine("Use /help for the list of arguments.");
                return (int)ExitCodes.ExitCodeParamError;
            }
            EngineFormatVersion esentFormat = EngineFormatVersion.Default;
            if (parsed.EsentFormat is not null)
            {
                if (Enum.TryParse<EngineFormatVersion>(parsed.EsentFormat, ignoreCase: true, out var parsedFormat)
                    && Enum.IsDefined(typeof(EngineFormatVersion), parsedFormat))
                    esentFormat = parsedFormat;
                else
                {
                    Console.Error.WriteLine($"Invalid value '{parsed.EsentFormat}' in /esent");
                    return (int)ExitCodes.ExitCodeParamError;
                }
            }
            FileInfo? ifcfile;
            FileInfo? outFile;
            string? logDir;
            try
            {
                ifcfile = new FileInfo(parsed.Input!);
                outFile = parsed.Output is null ? null : new FileInfo(parsed.Output);
                logDir = parsed.LogDirectory is null ? null : Path.GetFullPath(parsed.LogDirectory);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Invalid path: {ex.Message}");
                return (int)ExitCodes.ExitCodeParamError;
            }
            XGeometryEngineVersion engineVer = parsed.Engine == ServiceEngine.V5 ? XGeometryEngineVersion.V5 : XGeometryEngineVersion.V6;
            bool singleThread = parsed.SingleThread;
            bool adjustWcs = parsed.AdjustWcs;
            ExpressValidation validateExpress = parsed.Validation;
            bool skipGeometry = parsed.SkipGeometry;
            bool progress = parsed.Progress;
            bool doLog = parsed.Log;
            bool overwrite = parsed.Overwrite;
            LogLevel ll = parsed.LogLevel;

            if (logDir is not null)
            {
                try
                {
                    Directory.CreateDirectory(logDir);
                }
                catch (Exception)
                {
                    return (int)ExitCodes.ExitCodeParamError;
                }
            }
            StreamWriter? tlog = doLog ? OpenRunLog(logDir ?? Directory.GetCurrentDirectory()) : null;

            tlog?.WriteLine($"== Starting at {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")}");
            tlog?.WriteLine($"Xbim.Geometry.GeomService {ServiceVersion} ({System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {(Environment.Is64BitProcess ? "x64" : "x86")})");
            tlog?.WriteLine($"params {string.Join(" ", args)}");

            if (ifcfile is null)
                return CloseAndReturn(tlog, ExitCodes.ExitCodeParamError);
            if (!ifcfile.Exists)
                return CloseAndReturn(tlog, ExitCodes.ExitCodeNotFoundError);
            LoggerFactory? loggerFactory = null;
            if (doLog)
            {
                LoggerConfiguration? cnf = null;
                switch (ll)
                {
                    case LogLevel.Trace:
                        cnf = new LoggerConfiguration().MinimumLevel.Verbose();
                        break;
                    case LogLevel.Debug:
                        cnf = new LoggerConfiguration().MinimumLevel.Debug();
                        break;
                    case LogLevel.Information:
                        cnf = new LoggerConfiguration().MinimumLevel.Information();
                        break;
                    case LogLevel.Warning:
                        cnf = new LoggerConfiguration().MinimumLevel.Warning();
                        break;
                    case LogLevel.Error:
                        cnf = new LoggerConfiguration().MinimumLevel.Error();
                        break;
                    case LogLevel.Critical:
                        cnf = new LoggerConfiguration().MinimumLevel.Fatal();
                        break;
                    default:
                        cnf = new LoggerConfiguration().MinimumLevel.Debug();
                        break;
                }
                var geomLog = logDir is null
                    ? Path.ChangeExtension(ifcfile.FullName, ".geom.log")
                    : Path.Combine(logDir, Path.GetFileNameWithoutExtension(ifcfile.Name) + ".geom.log");
                cnf.WriteTo.File(geomLog, rollingInterval: RollingInterval.Day, shared: true);
                Log.Logger = cnf.CreateLogger();
                loggerFactory = new LoggerFactory();
                loggerFactory.AddSerilog(Log.Logger);
                // loggerFactory.AddSerilog();
                Log.Logger.Information("============== Starting meshing in GeomService executable ==============");
                Log.Logger.Information($"params: \"{string.Join("\" \"", args)}\"");
            }

            // everything else can be used by default
            //
            var xbimFileName = outFile ?? new FileInfo(Path.ChangeExtension(ifcfile.FullName, "xbim"));
            try
            {
                if (xbimFileName.DirectoryName is not null)
                    Directory.CreateDirectory(xbimFileName.DirectoryName);
            }
            catch (Exception ex)
            {
                tlog?.WriteLine($"Cannot create the output folder: {ex.Message}");
                return CloseAndReturn(tlog, ExitCodes.ExitCodeErrorCopying);
            }
            var attempt = 0;
            while (overwrite && xbimFileName.Exists && attempt++ < 10)
            {
                xbimFileName.Delete();
                xbimFileName.Refresh();
            }
            if (xbimFileName.Exists)
                return CloseAndReturn(tlog, ExitCodes.ExitCodeXbimAlreadyFound);

            ILoggerFactory effectiveLoggerFactory = (ILoggerFactory?)loggerFactory ?? NullLoggerFactory.Instance;
            XbimServices.Current.ConfigureServices(services => services
                .AddXbimToolkit(opt => opt
                    .AddLoggerFactory(effectiveLoggerFactory)
                    .AddEsentModel(x => x.SetFormat(esentFormat))
                    .AddGeometryServices(builder => builder.Configure(c => c.GeometryEngineVersion = engineVer))));

            // Stage to a unique temp filename (avoiding Path.GetTempFileName() which leaks 0-byte .tmp files).
            // On local drives, stage in the destination directory so File.Move is an instant same-volume rename;
            // on UNC network shares or mapped network drives, stage in local %TEMP% so Esent writes locally before moving.
            var destDir = xbimFileName.DirectoryName;
            var stagingDir = IsLocalDirectory(destDir)
                ? destDir!
                : Path.GetTempPath();
            var baseName = Path.GetFileNameWithoutExtension(xbimFileName.Name);
            string tempFileName;
            do
            {
                var guid = Guid.NewGuid().ToString("N");
                tempFileName = Path.Combine(stagingDir, $".{baseName}.{guid}.xbim");
                if (tempFileName.Length >= 250)
                    tempFileName = Path.Combine(stagingDir, $".{guid}.xbim");
                if (tempFileName.Length >= 250)
                    tempFileName = Path.Combine(Path.GetTempPath(), $".{guid}.xbim");
            } while (File.Exists(tempFileName));

            tlog?.WriteLine($"Ifc: {ifcfile.FullName}");
            tlog?.WriteLine($"temp: {tempFileName}");
            tlog?.WriteLine($"xbim: {xbimFileName.FullName}");
            tlog?.Flush();

            Xbim.Common.ReportProgressDelegate? progressDelegate = progress ? ReportProgress : null;

            var sCopy = Stopwatch.StartNew();
            IfcStore? model = null;
            try
            {
                model = IfcStore.Open(ifcfile.FullName, null, null, progressDelegate);
            }
            catch (Exception)
            {
                // if the model cannot be parsed, we return a different error code,
                // so that the caller can decide what to do (e.g. retry, skip, etc.)
                return CloseAndReturn(tlog, ExitCodes.ExitCodeInvalidIFC);
            }

            bool moved = false;
            try
            {
                using (model)
                {
                    if (validateExpress != ExpressValidation.None)
                    {
                        try
                        {
                            ValidateModel(model, validateExpress, progressDelegate, tlog);
                        }
                        catch (Exception ex)
                        {
                            tlog?.WriteLine($"Exception thrown in validation: {ex.Message}");
                            Log.Logger.Error(ex, "Exception thrown in express validation");
                            return CloseAndReturn(tlog, ExitCodes.ExitCodeExceptionValidating);
                        }
                        tlog?.WriteLine($"validation completed at {sCopy.ElapsedMilliseconds}msec");
                    }

                    if (!skipGeometry)
                    {
                        var geomContext = new Xbim3DModelContext(model, effectiveLoggerFactory, engineVersion: engineVer);
                        tlog?.WriteLine($"context initialised at {sCopy.ElapsedMilliseconds}msec");
                        if (singleThread)
                            geomContext.MaxThreads = 1;

                        geomContext.CreateContext(progressDelegate, adjustWcs);
                        tlog?.WriteLine($"context created at {sCopy.ElapsedMilliseconds}msec");
                    }
                    model.SaveAs(tempFileName, null, progressDelegate);
                    tlog?.WriteLine($"model saved at {sCopy.ElapsedMilliseconds}msec");
                    model.Close();
                }
                var s = Stopwatch.StartNew();
                while (!IsFileReady(tempFileName) && s.ElapsedMilliseconds < 30000)
                {
                    tlog?.WriteLine($"Waited temp {s.ElapsedMilliseconds}msec");
                    Thread.Sleep(1000);
                }
                // finally move the file to the destination location
                //
                try
                {
                    File.Move(tempFileName, xbimFileName.FullName);
                    moved = true;
                }
                catch (Exception ex)
                {
                    tlog?.WriteLine($"Error moving staged file: {ex.Message}");
                    Log.Logger.Error(ex, "Error moving staged file {tempFileName} to {xbimFileName}", tempFileName, xbimFileName.FullName);
                    return CloseAndReturn(tlog, ExitCodes.ExitCodeErrorCopying);
                }
                tlog?.WriteLine($"Move finished at {sCopy.ElapsedMilliseconds}msec");

                s = Stopwatch.StartNew();
                while (!IsFileReady(xbimFileName.FullName) && s.ElapsedMilliseconds < 30000)
                {
                    tlog?.WriteLine($"Waited {s.ElapsedMilliseconds}msec");
                    Thread.Sleep(1000);
                }
                if (!IsFileReady(xbimFileName.FullName))
                {
                    tlog?.WriteLine($"Returning copy error");
                    tlog?.WriteLine($"temp IsFileReady: {IsFileReady(tempFileName)}");
                    tlog?.WriteLine($"xbim IsFileReady: {IsFileReady(xbimFileName.FullName)}");
                    return CloseAndReturn(tlog, ExitCodes.ExitCodeErrorCopying);
                }
                tlog?.WriteLine($"Returning ok: {IsFileReady(xbimFileName.FullName)}");
                return CloseAndReturn(tlog, ExitCodes.ExitCodeOK);
            }
            finally
            {
                if (!moved)
                    TryDeleteFile(tempFileName);
                // the Esent checkpoint file is left next to the staged database and is never needed after closing
                TryDeleteFile(Path.ChangeExtension(tempFileName, ".jfm"));
            }
        }

        private static int PrintHelp()
        {
            Console.WriteLine(
                """
                Usage: Xbim.Geometry.GeomService.exe 
                   /in:<inputfile>                                      - IFC file to process (required)
                   [/eng:V5|V6]                                         - geometry engine version (default: V6)
                   [/esent:<EngineFormatVersion>]                       - Esent format version (e.g. Default, JET_efvSynchronousLVCleanup)
                   [/st:true|false]                                     - single thread mode
                   [/adjust:true|false]                                 - adjust WCS
                   [/progress:true|false]                               - show progress in console
                   [/log:true|false]                                    - enable logging 
                   [/overwrite:true|false]                              - overwrite existing xbim file if it exists
                   [/out:<xbimfile>]                                    - output file (default: the input file with the .xbim extension)
                   [/logdir:<folder>]                                   - folder of the logs (default: _MeshLog.txt in the working directory, detailed log next to the input)
                   [/ll:Debug|Information|Warning|Error|Critical|Trace] - Defines the log level
                   [/validate:None|ValidateOnly|ValidateAndLog]         - express validation of the model (default: None)
                   [/skipgeometry:true|false]                           - skip geometry generation
                """
                );
            return 0;
        }

        private static void ValidateModel(IfcStore model, ExpressValidation level, Xbim.Common.ReportProgressDelegate? progressDelegate, StreamWriter? tlog)
        {
            var validator = new Validator()
            {
                ValidateLevel = ValidationFlags.All,
                CreateEntityHierarchy = true
            };

            List<ValidationResult> validationResult = [];
            if (progressDelegate is not null)
            {
                var count = model.Instances.Count;
                long i = 0;
                var lastReport = -1;
                foreach (var item in model.Instances)
                {
                    validationResult.AddRange(validator.Validate(item));
                    var perc = count > 0 ? (int)(i * 100 / count) : 100;
                    if (lastReport != perc)
                    {
                        lastReport = perc;
                        progressDelegate(perc, "Validating");
                    }
                    i++;
                }
                progressDelegate(100, "Validating");
            }
            else
            {
                validationResult = validator.Validate(model).ToList();
            }

            tlog?.WriteLine($"Express validation completed with {validationResult.Count} errors.");
            if (level != ExpressValidation.ValidateAndLog || tlog is null)
                return;
            foreach (var error in validationResult)
            {
                if (error.Details.Any())
                    tlog.WriteLine($"Validation error: {error.Item} ({string.Join(", ", error.Details.Select(x => x.IssueSource))})");
                else
                    tlog.WriteLine($"Validation error: {error.IssueType} - {error.Message}");
            }
        }

        private static void ReportProgress(int percentProgress, object userState)
        {
            Console.WriteLine($"{ percentProgress} {userState}");
        }

        private static int CloseAndReturn(StreamWriter? tlog, ExitCodes exitCode)
        {
            Log.Logger.Information("Closing GeomService executable with return code {exit} ============== ##", exitCode);
            if (tlog != null)
            {
                tlog.Close();
                tlog.Dispose();
            }
            return (int)exitCode;
        }

        static bool IsLocalDirectory(string? dir)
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

        static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "Failed to clean up staging file {path}", path);
            }
        }

        /// <summary>
        /// Opens the run log (<c>_MeshLog.txt</c>) in the given folder, flushed after each line so that it shows how far
        /// a crashed run got. When another conversion is writing it, a log for this process (<c>_MeshLog.&lt;pid&gt;.txt</c>)
        /// is used instead; if neither can be opened the run goes on without it.
        /// </summary>
        static StreamWriter? OpenRunLog(string folder)
        {
            string[] names = ["_MeshLog.txt", $"_MeshLog.{Process.GetCurrentProcess().Id}.txt"];
            foreach (var name in names)
            {
                try
                {
                    var stream = new FileStream(Path.Combine(folder, name), FileMode.Append, FileAccess.Write, FileShare.Read);
                    return new StreamWriter(stream) { AutoFlush = true };
                }
                catch (IOException)
                {
                    // in use by another conversion: try the next name
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }
            return null;
        }

        static bool IsFileReady(string filename)
        {
            try
            {
                using (FileStream inputStream = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.None))
                    return inputStream.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
