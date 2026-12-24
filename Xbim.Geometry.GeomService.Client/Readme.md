# Xbim.Geometry.GeomService.Client

Runs IFC geometry generation in a separate, crash-proof process.

The geometry engine (`Xbim.Geometry.Engine`) runs native OpenCascade code which, with some corrupt or very complex
IFC files, can crash with unmanaged exceptions (such as access violations) that would take the whole application
down. `GeomServiceMesher` runs the conversion in the `Xbim.Geometry.GeomService` executable instead, retries with
other engine settings when an attempt fails, and gives back the path of the `.xbim` file.

The package ships the service for net472 and net8.0, with the native engine for x64 and x86. It is copied to a
`GeomService` folder in the build and publish output of the project that references the package. The client itself
only depends on `Microsoft.Extensions.Logging.Abstractions`.

## Usage

```csharp
using Xbim.Geometry.GeomService.Client;

var mesher = new GeomServiceMesher
{
    TimeOutMilliseconds = 10 * 60 * 1000, // maximum duration of each attempt: the default (30 s) is low for large models
};

using var cts = new CancellationTokenSource();
string xbimPath = await mesher.EnsureGeometryAsync(new FileInfo("model.ifc"), new MeshingOptions
{
    OutputPath = Path.Combine(cacheFolder, "model.xbim"), // default: model.xbim next to the source
    LogDirectory = logFolder,                            // default: working directory and next to the source
    AdjustWcs = true,
    Progress = (percent, message) => Console.WriteLine($"{percent}% {message}"),
}, cts.Token);

if (xbimPath == "")
{
    // every attempt failed, or the conversion could not start: the reasons are in the summary
    foreach (var line in mesher.SummaryExecution)
        Console.WriteLine(line);
}
```

`EnsureGeometryAsync` returns the path of the `.xbim` file, or an empty string when the conversion failed. Files that
are not `.ifc` or `.ifczip` are returned as they are, without conversion. Cancelling the token stops the running
service process at once and returns an empty string.

### Where the output goes

Each attempt writes its own temporary file: next to the destination on local drives, so that the final move is a
rename, and in `%TEMP%` for network folders. The temporary file replaces the destination only when the attempt
succeeds, so:

- a failed conversion leaves an existing output unchanged, and no temporary files are left behind;
- with `Overwrite = false` and an existing output, the conversion fails at once, without starting the service;
- a locked destination is reported, without trying the other engines;
- the folder of the destination is created if missing.

Several conversions can run at the same time, also from the same working directory.

### Existing code

The earlier method is still there and produces the same output path as before, the source with the `.xbim` extension
(`GeomServiceMesher.GetDefaultOutputPath`):

```csharp
string xbimPath = await mesher.EnsureGeometryAsync(new FileInfo("model.ifc"), adjustWcs: true);
```

It calls the new method with `MeshingOptions` built from its arguments. New code should use `MeshingOptions`.

## MeshingOptions

| Property | Default | |
|---|---|---|
| `OutputPath` | `null` | The file to produce; `null`: the source with the `.xbim` extension. |
| `Overwrite` | `true` | Whether an existing output can be replaced (only after a successful conversion). |
| `LogDirectory` | `null` | Folder for the logs of the service (`_MeshLog.txt` and `<model>.geom<date>.log`), created if missing. `null`: the run log in the working directory and the detailed log next to the source. |
| `AdjustWcs` | `false` | Adjusts the world coordinate system of the model. |
| `MaxMemMb` | `1024` | An attempt using more memory than this is stopped, and the next one started. |
| `SkipGeom` | `false` | Skips the generation of the geometry, e.g. to only validate the model. |
| `ValidateLevel` | `None` | Express validation: `ValidateOnly` (error count in the log) or `ValidateAndLog` (each error in the log). Validation errors do not fail the conversion. |
| `LogLevel` | `Debug` | Level of the detailed log. |
| `Progress` | `null` | Receives the progress reported by the service. |
| `EsentFormat` | `null` | Esent database format of the output, as a name of `Xbim.IO.Esent.EngineFormatVersion` (e.g. `JET_efvSynchronousLVCleanup`); `null`: `GeomServiceMesher.EsentFormat`. |

## GeomServiceMesher

| Member | Default | |
|---|---|---|
| `new GeomServiceMesher()` | | Uses the service in the `GeomService` folder of the application, or else next to it. |
| `new GeomServiceMesher(path)` | | Uses the service at the given path. |
| `ExecutableFound` | | Whether the service was found; when false, `EnsureGeometryAsync` returns an empty string. |
| `AttemptSequence` | V6 multi-thread, V6 single-thread, V5 multi-thread, V5 single-thread | Engine and threading of each attempt, tried in order until one succeeds. |
| `TimeOutMilliseconds` | 30 s | Maximum duration of each attempt, also while it reports progress. Zero or less: no limit. |
| `InactivityTimeOutMilliseconds` | off | Also stops an attempt when the service reports no progress for this long: a hung service is detected early while a slow one keeps going. |
| `MonitorIntervalMilliseconds` | 250 ms | How often the memory, the time limits and the cancellation are checked. |
| `RequestLog` | `true` | Whether the service writes its logs. |
| `EsentFormat` | `null` | Esent format used when `MeshingOptions.EsentFormat` is not set; `null`: the service's default. |
| `SummaryExecution` | | The command line and the outcome of each attempt of the last conversion (see below). |
| `RequestDumpStack()` | | Asks Windows Error Reporting for a dump of the running service process. |

A `GeomServiceMesher` runs one conversion at a time: use one instance for each conversion that runs in parallel.

### SummaryExecution

For each attempt, the command line passed to the service, then one of:

| Outcome | | Next |
|---|---|---|
| `V6 multiThread, ExitCodeOK, meshed` | Success. | returns the output |
| `..., TIMEOUT after 30s` | `TimeOutMilliseconds` reached. | next attempt |
| `..., TIMEOUT, no progress for 5s` | `InactivityTimeOutMilliseconds` reached. | next attempt |
| `..., MEMORY LIMIT, using ... (limit ... MB)` | `MaxMemMb` exceeded. | next attempt |
| `..., exit code -1073740940 (0xC0000374, heap corruption), CRASH` | The service crashed or failed; the exit code is named when known. | next attempt |
| `..., ExitCodeXbimAlreadyFound, OUTPUT ALREADY PRESENT ...` | The service found its output file already there. | next attempt |
| `INVALIDFILE PARSING ...` | The IFC file cannot be parsed. | stops |
| `..., ExitCodeParamError, ABORTED` | The service rejected the arguments; also `ExitCodeNotFoundError` (missing source) and `ExitCodeExceptionValidating` (validation threw). | stops |
| `..., DESTINATION LOCKED ...` | The destination could not be replaced. | stops |
| `..., CANCELLED by the caller` | The cancellation token was cancelled. | stops |

When all attempts fail the last line is `TOTALCRASH <source>`. Before any attempt, the conversion can also stop with
`OUTPUT ALREADY PRESENT ..., not replaced because Overwrite is false`, `DESTINATION LOCKED ...` or
`DESTINATION FOLDER NOT CREATED ...`.

## Service command line

The client starts `Xbim.Geometry.GeomService.exe` with these arguments; it can also be run on its own
(`Xbim.Geometry.GeomService.exe /help`). Names are case-insensitive, boolean arguments can be written `/name`
(true) or `/name:true|false`, and an unknown argument or value is an error (exit code 1, with the reason on the
standard error).

| Argument | Default | |
|---|---|---|
| `/in:<file>` | required | IFC file to convert. |
| `/out:<file>` | the input with `.xbim` | Output file; its folder is created if missing. |
| `/logdir:<folder>` | | Folder of `_MeshLog.txt` and of the detailed log; default: the working directory and next to the input. |
| `/eng:V5\|V6` | `V6` | Geometry engine. |
| `/st:true\|false` | `false` | Single-threaded meshing. |
| `/adjust:true\|false` | `false` | Adjust the world coordinate system. |
| `/esent:<format>` | `Default` | Esent format, a name of `Xbim.IO.Esent.EngineFormatVersion`. |
| `/validate:None\|ValidateOnly\|ValidateAndLog` | `None` | Express validation. |
| `/skipgeometry:true\|false` | `false` | Skip geometry generation. |
| `/progress:true\|false` | `false` | Write progress lines (`<percent> <message>`) on the standard output. |
| `/log:true\|false` | `false` | Write the logs. |
| `/ll:Trace\|Debug\|Information\|Warning\|Error\|Critical` | `Debug` | Level of the detailed log. |
| `/overwrite:true\|false` | `false` | Replace an existing output file. |

| Exit code | |
|---|---|
| 0 `ExitCodeOK` | Converted. |
| 1 `ExitCodeParamError` | Invalid arguments. |
| 2 `ExitCodeNotFoundError` | The input file does not exist. |
| 3 `ExitCodeXbimAlreadyFound` | The output exists and `/overwrite` is not true. |
| 4 `ExitCodeErrorCopying` | The output could not be written in place. |
| 6 `ExitCodeInvalidIFC` | The input cannot be parsed. |
| 7 `ExitCodeExceptionValidating` | Express validation threw. |

The run log `_MeshLog.txt` is flushed after each line; when another conversion is writing it, `_MeshLog.<pid>.txt`
is used instead. The arguments are defined once, in `Shared/GeomServiceArguments.cs`, which is compiled into both the
client and the service.
