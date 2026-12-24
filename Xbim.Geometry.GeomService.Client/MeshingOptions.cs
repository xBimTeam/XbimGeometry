using Microsoft.Extensions.Logging;

namespace Xbim.Geometry.GeomService.Client
{
    /// <summary>
    /// Options of <see cref="GeomServiceMesher.EnsureGeometryAsync(System.IO.FileInfo, MeshingOptions, System.Threading.CancellationToken)"/>.
    /// </summary>
    public class MeshingOptions
    {
        /// <summary>
        /// The file to produce. When null, <see cref="GeomServiceMesher.GetDefaultOutputPath(System.IO.FileInfo)"/>
        /// (the source with the <c>.xbim</c> extension). Its folder is created if missing.
        /// </summary>
        public string? OutputPath { get; set; }

        /// <summary>
        /// Whether an existing output file can be replaced (default true). It is only replaced after a successful
        /// conversion; when false and the file exists, the conversion fails at once without starting the service.
        /// </summary>
        public bool Overwrite { get; set; } = true;

        /// <summary>
        /// Folder for the logs of the service (<c>_MeshLog.txt</c> and the detailed log of the model), created if missing.
        /// When null, the run log is written in the working directory and the detailed log next to the source.
        /// </summary>
        public string? LogDirectory { get; set; }

        /// <summary>Adjusts the world coordinate system of the model.</summary>
        public bool AdjustWcs { get; set; }

        /// <summary>An attempt is stopped, and the next one started, when the service uses more memory than this (default 1024 MB).</summary>
        public int MaxMemMb { get; set; } = 1024;

        /// <summary>Skips the generation of the geometry, e.g. to only validate the model.</summary>
        public bool SkipGeom { get; set; }

        /// <summary>Express validation of the model (default none).</summary>
        public ExpressValidation ValidateLevel { get; set; } = ExpressValidation.None;

        /// <summary>Log level of the service (default Debug).</summary>
        public LogLevel LogLevel { get; set; } = LogLevel.Debug;

        /// <summary>Receives the progress reported by the service.</summary>
        public ProgressReport? Progress { get; set; }

        /// <summary>
        /// Esent database format of the output, as a name of <c>Xbim.IO.Esent.EngineFormatVersion</c>.
        /// When null, <see cref="GeomServiceMesher.EsentFormat"/> is used; when that is null too, the service's default.
        /// </summary>
        public string? EsentFormat { get; set; }
    }
}
