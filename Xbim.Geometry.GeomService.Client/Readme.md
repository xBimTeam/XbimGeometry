# Xbim.Geometry.GeomService.Client

Provides a client API to run IFC geometry generation in an isolated, crash-proof child process.

The underlying geometry engine (`Xbim.Geometry.Engine`) invokes native C++ OpenCascade code which, under certain corrupt or highly complex IFC files, can crash with unmanaged memory exceptions (such as Access Violations). Spawning the meshing task in a separate process via `Xbim.Geometry.GeomService` ensures that any native crash does not result in the crash of the parent application process.

The package ships the `Xbim.Geometry.GeomService` executable (net472 and net8.0, with the native engine for x64 and x86); it is copied to a `GeomService` folder in the build and publish output of the consuming project. The client itself only depends on `Microsoft.Extensions.Logging.Abstractions`.

## Usage

```csharp
using Xbim.Geometry.GeomService.Client;

var mesher = new GeomServiceMesher
{
    TimeOutMilliseconds = 5 * 60 * 1000,
};

string xbimPath = await mesher.EnsureGeometryAsync(
    new FileInfo("model.ifc"),
    adjustWcs: true
);
// xbimPath is empty if every attempt failed; see mesher.SummaryExecution for the details
```

### Choosing the output

By default the output is the source with the `.xbim` extension (`GeomServiceMesher.GetDefaultOutputPath`).
With `MeshingOptions` the application decides where the file goes and whether it can be replaced:

```csharp
string xbimPath = await mesher.EnsureGeometryAsync(new FileInfo("model.ifc"), new MeshingOptions
{
    OutputPath = Path.Combine(cacheFolder, "model.xbim"), // folder created if missing
    Overwrite = true,                                    // false: fail at once if the file exists
    LogDirectory = logFolder,                            // nothing is written next to the source
    AdjustWcs = true,
});
```

Each attempt writes its own temporary file (next to the destination on local drives, in `%TEMP%` for network
folders), which replaces the destination only when the attempt succeeds: a failed conversion leaves an existing
file unchanged, and no temporary files are left. A locked destination is reported without trying the other engines.

## Options

- `TimeOutMilliseconds` (default 30 s): the maximum duration of each attempt, also while it reports progress. The default is low for large models: raise it as needed (zero: no limit).
- `InactivityTimeOutMilliseconds` (default off): also stops an attempt when the service reports no progress for this long, so a hung service is detected early while a slow one keeps going.
- `new GeomServiceMesher(path)`: uses the service at the given path instead of the `GeomService` folder of the application.
- `SummaryExecution`: the arguments and the outcome of each attempt: `meshed`, `TIMEOUT after ...`, `TIMEOUT, no progress for ...`, `MEMORY LIMIT`, `CANCELLED by the caller`, `CRASH` with the exit code, `OUTPUT ALREADY PRESENT`, `ABORTED`.
- `AttemptSequence`: the engine version / threading combinations tried in order until one succeeds (default: V6 multi-thread, V6 single-thread, V5 multi-thread, V5 single-thread).
- `maxMemMb` (argument): the child process is killed, and the next attempt started, when its working set exceeds this limit.
- `skipGeom` and `validateLevel` (arguments): skip geometry generation and/or run Express validation (`ValidateOnly`, `ValidateAndLog`) on the model.
- `EsentFormat`: the Esent database format of the produced `.xbim` file, as a name of `Xbim.IO.Esent.EngineFormatVersion` (default: not passed, the service's default is used).
- `RequestLog` (default `true`): makes the service append a `_MeshLog.txt` in the current directory and write a detailed log next to the model.
- `RequestDumpStack()`: asks Windows Error Reporting for a dump of the running service process.

Attempts are not retried when the IFC cannot be parsed, when validation throws, when the source is missing, or when the service rejects its parameters.
Cancelling the token stops the running service process at once.
