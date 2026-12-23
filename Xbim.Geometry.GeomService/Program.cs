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

namespace Xbim.Geometry.GeomService
{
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

    internal enum ExpressValidation
    {
        None = 0,
        ValidateOnly = 1,
        ValidateAndLog = 2
    }

    internal class Program
    {
        static int Main(string[] args)
        {
            if (args.Length == 1 && 
                    (
                        args[0] == "/help"|| 
                        args[0] == "/?"
                    )
                )
                return PrintHelp();
            FileInfo? ifcfile = null;
            FileInfo? outFile = null;
            string? logDir = null;
            XGeometryEngineVersion engineVer = XGeometryEngineVersion.V6;
            EngineFormatVersion esentFormat = EngineFormatVersion.Default;
            bool singleThread = false;
            bool adjustWcs = false;
            ExpressValidation validateExpress = ExpressValidation.None;
            bool skipGeometry = false;
            bool progress = false;
            bool doLog = false;
            bool overwrite = false;
            LogLevel ll = LogLevel.Debug;
            try
            {
                foreach (string arg in args)
                {
                    if (arg.StartsWith("/in:", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmp = arg.Substring(4);
                        ifcfile = new FileInfo(tmp);
                    }
                    else if (arg.StartsWith("/out:", StringComparison.OrdinalIgnoreCase))
                    {
                        outFile = new FileInfo(arg.Substring(5));
                    }
                    else if (arg.StartsWith("/logdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        logDir = Path.GetFullPath(arg.Substring(8));
                    }
                    else if (arg.StartsWith("/ll:", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmp = arg.Substring(4);
                        if (tmp.Equals("Debug", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Debug;
                        else if (tmp.Equals("Information", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Information;
                        else if (tmp.Equals("Warning", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Warning;
                        else if (tmp.Equals("Error", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Error;
                        else if (tmp.Equals("Critical", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Critical;
                        else if (tmp.Equals("Trace", StringComparison.OrdinalIgnoreCase))
                            ll = LogLevel.Trace;
                    }
                    else if (arg.StartsWith("/eng:", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmp = arg.Substring(5);
                        if (tmp == "V5")
                            engineVer = XGeometryEngineVersion.V5;
                        else if (tmp == "V6")
                            engineVer = XGeometryEngineVersion.V6;
                    }
                    else if (arg.StartsWith("/esent:", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmp = arg.Substring(7);
                        if (Enum.TryParse<EngineFormatVersion>(tmp, ignoreCase: true, out var parsedFormat)
                            && Enum.IsDefined(typeof(EngineFormatVersion), parsedFormat))
                            esentFormat = parsedFormat;
                        else
                            return (int)ExitCodes.ExitCodeParamError;
                    }
                    else if (arg.StartsWith("/validate:", StringComparison.OrdinalIgnoreCase))
                    {
                        var tmp = arg.Substring(10);
                        if (Enum.TryParse<ExpressValidation>(tmp, ignoreCase: true, out var parsedValidation)
                            && Enum.IsDefined(typeof(ExpressValidation), parsedValidation))
                            validateExpress = parsedValidation;
                        else
                            return (int)ExitCodes.ExitCodeParamError;
                    }
                    else if (IsBoolParam(arg, "skipgeometry", out bool skipGeomParam))
                    {
                        skipGeometry = skipGeomParam;
                    }
                    else if (IsBoolParam(arg, "st", out bool thisParamSt))
                    {
                        singleThread = thisParamSt;
                    }
                    else if (IsBoolParam(arg, "adjust", out bool thisParamAdjust))
                    {
                        adjustWcs = thisParamAdjust;
                    }
                    else if (IsBoolParam(arg, "progress", out bool progressPar))
                    {
                        progress = progressPar;
                    }
                    else if (IsBoolParam(arg, "log", out bool thisParamLog))
                    {
                        doLog = thisParamLog;
                    }
                    // e.g.: /overwrite:true
                    else if (IsBoolParam(arg, "overwrite", out bool thisParamOverW))
                    {
                        overwrite = thisParamOverW;
                    }
                }
            }
            catch (Exception)
            {
                return (int)ExitCodes.ExitCodeParamError;
            }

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
            tlog?.WriteLine($"Xbim.Sunshine.GeomService version 2");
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

        private static bool IsBoolParam(string argumentToParse, string paramName, out bool paramSetting)
        {
            if (argumentToParse.StartsWith($"/{paramName}", StringComparison.OrdinalIgnoreCase))
            {
                paramSetting = true;
                var tArr = argumentToParse.Split([":"], StringSplitOptions.RemoveEmptyEntries);
                if (tArr.Length > 1)
                {
                    switch (tArr[1].ToLowerInvariant())
                    {
                        case "true":
                            paramSetting = true;
                            return true;
                        case "false":
                            paramSetting = false;
                            return true;
                    }
                }
            }
            paramSetting = false; // to be ignored
            return false;
        }
    }
}
