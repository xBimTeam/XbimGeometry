// The command line between Xbim.Geometry.GeomService.Client and Xbim.Geometry.GeomService.
//
// This file is compiled into both (and into the fake service and the tests) so that the arguments written by
// the client are the ones the service parses: change it here, not in either project.
// Everything is internal, because an application can reference both assemblies.

using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Xbim.Geometry.GeomService.Shared
{
    /// <summary>Exit codes of the service; mirrored by the public <c>Xbim.Geometry.GeomService.Client.ExitCodes</c>.</summary>
    internal enum ServiceExitCode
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

    /// <summary>Express validation levels; mirrored by the public <c>Xbim.Geometry.GeomService.Client.ExpressValidation</c>.</summary>
    internal enum ServiceValidation
    {
        None = 0,
        ValidateOnly = 1,
        ValidateAndLog = 2,
    }

    /// <summary>Geometry engine versions; mirrored by the public <c>Xbim.Geometry.GeomService.Client.GeometryEngineVersion</c>.</summary>
    internal enum ServiceEngine
    {
        V5,
        V6,
    }

    /// <summary>
    /// The arguments of one run of the service, with <see cref="ToCommandLine"/> for the caller and
    /// <see cref="TryParse"/> for the service. Parsing is strict: an unknown argument or value is an error.
    /// </summary>
    internal sealed class GeomServiceArguments
    {
        public const string InName = "in";
        public const string OutName = "out";
        public const string LogDirName = "logdir";
        public const string EngineName = "eng";
        public const string EsentName = "esent";
        public const string ValidateName = "validate";
        public const string LogLevelName = "ll";
        public const string SkipGeometryName = "skipgeometry";
        public const string SingleThreadName = "st";
        public const string AdjustName = "adjust";
        public const string ProgressName = "progress";
        public const string LogName = "log";
        public const string OverwriteName = "overwrite";

        /// <summary>The IFC file to convert (required).</summary>
        public string? Input { get; set; }

        /// <summary>The output file; when null, the input with the .xbim extension.</summary>
        public string? Output { get; set; }

        /// <summary>Folder of the logs; when null, the run log is in the working directory and the detailed log next to the input.</summary>
        public string? LogDirectory { get; set; }

        public ServiceEngine Engine { get; set; } = ServiceEngine.V6;

        /// <summary>Name of a <c>Xbim.IO.Esent.EngineFormatVersion</c>, checked by the service; null for its default.</summary>
        public string? EsentFormat { get; set; }

        public ServiceValidation Validation { get; set; } = ServiceValidation.None;

        public LogLevel LogLevel { get; set; } = LogLevel.Debug;

        public bool SkipGeometry { get; set; }

        public bool SingleThread { get; set; }

        public bool AdjustWcs { get; set; }

        public bool Progress { get; set; }

        public bool Log { get; set; }

        public bool Overwrite { get; set; }

        /// <summary>
        /// The command line for these arguments. Paths are quoted; every value is written explicitly.
        /// </summary>
        public string ToCommandLine()
        {
            if (string.IsNullOrEmpty(Input))
                throw new InvalidOperationException("The input file is required.");
            var list = new List<string>
            {
                Quoted(InName, Input!),
                Param(AdjustName, AdjustWcs),
                Param(SingleThreadName, SingleThread),
                Param(EngineName, Engine),
                Param(LogName, Log),
                Param(ProgressName, Progress),
                Param(LogLevelName, LogLevel),
                Param(OverwriteName, Overwrite),
            };
            if (Output is not null)
                list.Add(Quoted(OutName, Output));
            if (LogDirectory is not null)
                list.Add(Quoted(LogDirName, LogDirectory));
            if (!string.IsNullOrEmpty(EsentFormat))
                list.Add(Param(EsentName, EsentFormat!));
            if (SkipGeometry)
                list.Add(Param(SkipGeometryName, true));
            if (Validation != ServiceValidation.None)
                list.Add(Param(ValidateName, Validation));
            return string.Join(" ", list);
        }

        /// <summary>
        /// Parses the arguments of the service. Names are case-insensitive; boolean arguments can be given as
        /// <c>/name</c> (true) or <c>/name:true|false</c>; when an argument is repeated the last one counts.
        /// </summary>
        /// <returns>false, with the reason in <paramref name="error"/>, for an unknown argument, an invalid value or a missing input.</returns>
        public static bool TryParse(IEnumerable<string> args, out GeomServiceArguments result, out string? error)
        {
            result = new GeomServiceArguments();
            error = null;
            foreach (var arg in args)
            {
                if (arg.Length < 2 || arg[0] != '/')
                {
                    error = $"Unexpected argument '{arg}'";
                    return false;
                }
                var colon = arg.IndexOf(':');
                var name = (colon < 0 ? arg.Substring(1) : arg.Substring(1, colon - 1)).ToLowerInvariant();
                string? value = colon < 0 ? null : arg.Substring(colon + 1);
                if (!result.TrySet(name, value, out error))
                {
                    error = $"{error} in '{arg}'";
                    return false;
                }
            }
            if (string.IsNullOrEmpty(result.Input))
            {
                error = $"The argument /{InName}:<file> is required";
                return false;
            }
            return true;
        }

        private bool TrySet(string name, string? value, out string? error)
        {
            error = null;
            switch (name)
            {
                case InName:
                    return TryText(value, v => Input = v, out error);
                case OutName:
                    return TryText(value, v => Output = v, out error);
                case LogDirName:
                    return TryText(value, v => LogDirectory = v, out error);
                case EsentName:
                    return TryText(value, v => EsentFormat = v, out error);
                case EngineName:
                    return TryEnum<ServiceEngine>(value, v => Engine = v, out error);
                case ValidateName:
                    return TryEnum<ServiceValidation>(value, v => Validation = v, out error);
                case LogLevelName:
                    return TryEnum<LogLevel>(value, v => LogLevel = v, out error);
                case SkipGeometryName:
                    return TryBool(value, v => SkipGeometry = v, out error);
                case SingleThreadName:
                    return TryBool(value, v => SingleThread = v, out error);
                case AdjustName:
                    return TryBool(value, v => AdjustWcs = v, out error);
                case ProgressName:
                    return TryBool(value, v => Progress = v, out error);
                case LogName:
                    return TryBool(value, v => Log = v, out error);
                case OverwriteName:
                    return TryBool(value, v => Overwrite = v, out error);
                default:
                    error = $"Unknown argument /{name}";
                    return false;
            }
        }

        private static bool TryText(string? value, Action<string> set, out string? error)
        {
            if (string.IsNullOrEmpty(value))
            {
                error = "Missing value";
                return false;
            }
            set(value!);
            error = null;
            return true;
        }

        private static bool TryEnum<T>(string? value, Action<T> set, out string? error) where T : struct
        {
            // names only: numbers would be accepted by Enum.TryParse
            var match = Enum.GetNames(typeof(T)).FirstOrDefault(n => n.Equals(value, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"Invalid value '{value}' (expected {string.Join("|", Enum.GetNames(typeof(T)))})";
                return false;
            }
            set((T)Enum.Parse(typeof(T), match));
            error = null;
            return true;
        }

        private static bool TryBool(string? value, Action<bool> set, out string? error)
        {
            error = null;
            if (value is null || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                set(true);
            else if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
                set(false);
            else
            {
                error = $"Invalid value '{value}' (expected true|false)";
                return false;
            }
            return true;
        }

        private static string Param(string name, object value) => $"/{name}:{value}";

        private static string Quoted(string name, string path)
        {
            // a trailing backslash would escape the closing quote
            if (path.EndsWith("\\", StringComparison.Ordinal))
                path += ".";
            return $"\"/{name}:{path}\"";
        }
    }
}
