module FSharp.Analyzers.Cli.ProjectLoading

open System
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open GlobExpressions
open Microsoft.Extensions.Logging
open Ionide.ProjInfo
open Ionide.ProjInfo.Types

/// <summary>
/// Whether the compiler option is one of the <c>--warnaserror</c> flags, such as the ones <c>TreatWarningsAsErrors</c> passes.
/// </summary>
/// <remarks>
/// They give a warning error severity, so a project with a warning would look as if it did not type check,
/// while its typed tree is complete. Analyzers do not need them, so the CLI removes them before type checking.
/// </remarks>
let isWarnAsError (option: string) =
    option.StartsWith("--warnaserror", StringComparison.Ordinal)

/// <summary>Runs MSBuild to create FSharpProjectOptions based on the projPaths.</summary>
/// <returns>Returns only the FSharpProjectOptions based on the projPaths and not any referenced projects.</returns>
let loadProjects
    (logger: ILogger)
    toolsPath
    properties
    (projPaths: string list)
    (binLogPath: DirectoryInfo option)
    =
    async {
        let projPaths =
            projPaths
            |> List.map (fun proj ->
                Path.Combine(Environment.CurrentDirectory, proj)
                |> Path.GetFullPath
            )

        for proj in projPaths do
            logger.LogInformation("Loading project {0}", proj)

        let loader = WorkspaceLoader.Create(toolsPath, properties)

        binLogPath
        |> Option.iter (fun path ->
            logger.LogInformation("Using binary log path: {0}", path.FullName)
        )

        let binLogConfig =
            binLogPath
            |> Option.map (fun path -> BinaryLogGeneration.Within path)
            |> Option.defaultValue BinaryLogGeneration.Off

        let projectOptions = loader.LoadProjects(projPaths, [], binaryLog = binLogConfig)

        let failedLoads =
            projPaths
            |> Seq.filter (fun path ->
                not (
                    projectOptions
                    |> Seq.exists (fun p -> p.ProjectFileName = path)
                )
            )
            |> Seq.toList

        if Seq.length failedLoads > 0 then
            logger.LogError("Failed to load project '{0}'", failedLoads)
            exit (int ExitErrorCodes.FailedToLoadProject)

        // Removed before mapping, so a project and the projects referencing it agree on its options.
        // Otherwise FCS would type check a referenced project twice.
        let projectOptions =
            projectOptions
            |> Seq.map (fun p ->
                { p with
                    OtherOptions =
                        p.OtherOptions
                        |> List.filter (isWarnAsError >> not)
                }
            )

        let loaded =
            FCS.mapManyOptions projectOptions
            |> Seq.filter (fun p ->
                projPaths
                |> List.exists (fun x -> x = p.ProjectFileName)
            ) // We only want to analyze what was passed in
            |> Seq.toList

        return loaded
    }

let fsharpFiles =
    set
        [|
            ".fs"
            ".fsi"
            ".fsx"
        |]

let isFSharpFile (file: string) =
    Set.exists (fun (ext: string) -> file.EndsWith(ext, StringComparison.Ordinal)) fsharpFiles

/// <summary>Reads FSC compiler arguments from a response (RSP) file.</summary>
/// <remarks>
/// RSP files contain compiler arguments, with each argument on a separate line.
/// Lines starting with '#' are treated as comments and ignored.
/// Empty lines are ignored.
/// </remarks>
let readFscArgsFromFile (logger: ILogger) (filePath: string) : string =
    if not (File.Exists filePath) then
        logger.LogError("FSC args file not found: {0}", filePath)
        exit (int ExitErrorCodes.EmptyFscArgs)

    logger.LogInformation("Reading FSC arguments from file: {0}", filePath)

    let args =
        File.ReadAllLines(filePath)
        |> Array.choose (fun line ->
            let trimmed = line.Trim()

            if
                String.IsNullOrWhiteSpace trimmed
                || trimmed.StartsWith("#")
            then
                None
            else
                Some trimmed
        )
        |> String.concat ";"

    if String.IsNullOrWhiteSpace args then
        logger.LogError("No valid FSC arguments found in file: {0}", filePath)
        exit (int ExitErrorCodes.EmptyFscArgs)

    args

let private requireMatch error =
    function
    | [] -> Error error
    | files -> Ok files

/// Keep the first occurrence of each file, or report every argument that failed.
let private resolvePaths (resolve: string -> Result<string list, 'error>) paths =
    let resolved = List.map resolve paths

    let errors =
        resolved
        |> List.choose (
            function
            | Error error -> Some error
            | Ok _ -> None
        )

    match errors with
    | [] ->
        resolved
        |> List.choose Result.toOption
        |> List.concat
        |> List.distinct
        |> Ok
    | _ -> Error errors

type ProjectPathError =
    | UnmatchedProject of path: string
    | InvalidProjectPattern of path: string * message: string

/// <summary>Expand project globs, giving existing literal paths such as App[1].fsproj precedence.</summary>
let resolveProjectPaths (cwd: DirectoryInfo) (paths: string list) =
    let wildcards = "*?[{".ToCharArray()

    let resolve (path: string) =
        let literal = Path.Combine(cwd.FullName, path)
        let wildcard = path.IndexOfAny wildcards

        if File.Exists literal then
            Ok [ Path.GetFullPath literal ]
        elif wildcard < 0 then
            Error(UnmatchedProject path)
        else
            // Keep the literal prefix (including a drive or ../) outside the glob.
            let normalized =
                path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)

            let start =
                normalized.LastIndexOf(Path.DirectorySeparatorChar, wildcard)
                + 1

            let root = DirectoryInfo(Path.Combine(cwd.FullName, normalized.Substring(0, start)))

            try
                root.GlobFiles(normalized.Substring start)
                |> Seq.filter (fun file ->
                    file.Extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
                )
                |> Seq.map (fun file -> file.FullName)
                |> Seq.sort
                |> Seq.toList
                |> requireMatch (UnmatchedProject path)
            with :? GlobPatternException as ex ->
                Error(InvalidProjectPattern(path, ex.Message))

    resolvePaths resolve paths

/// <summary>Resolves `--script` arguments, which may be globs, to absolute file paths.</summary>
/// <returns>Each matched path once, or the arguments that match no file.</returns>
let resolveScriptPaths
    (cwd: DirectoryInfo)
    (scriptGlobs: string list)
    : Result<string list, string list>
    =
    let beginsWithCurrentPath (path: string) =
        path.StartsWith("./")
        || path.StartsWith(".\\")

    let resolve (path: string) =
        let scriptGlob = path

        let root, scriptGlob =
            if Path.IsPathRooted scriptGlob then
                // Glob can't handle absolute paths, so we need to make sure the scriptGlob is a relative path
                let root = Path.GetPathRoot scriptGlob
                let glob = scriptGlob.Substring(root.Length)
                DirectoryInfo root, glob
            else if beginsWithCurrentPath scriptGlob then
                // Glob can't handle relative paths starting with "./" or ".\", so we need trim it
                let relativeGlob = scriptGlob.Substring(2) // remove "./" or ".\"
                cwd, relativeGlob
            else
                cwd, scriptGlob

        root.GlobFiles scriptGlob
        |> Seq.map (fun file -> file.FullName)
        |> Seq.toList
        |> requireMatch path

    resolvePaths resolve scriptGlobs

/// <summary>
/// Locates the assembly that gives a script its <c>fsi</c> object (<c>fsi.CommandLineArgs</c>, <c>fsi.EventLoop</c>, ...).
/// </summary>
/// <remarks>
/// <c>dotnet fsi</c> references FSharp.Compiler.Interactive.Settings.dll implicitly, and FCS looks for it next to its
/// own binaries. For a dotnet tool those are the tool's own files, which do not include it, so every use of
/// <c>fsi</c> fails to type check and takes the surrounding expressions down with it through error recovery.
/// The assembly ships in the <c>FSharp</c> folder of the SDK that toolsPath points into.
/// See https://github.com/ionide/FSharp.Analyzers.SDK/issues/334
/// </remarks>
let fsiSettingsFlags (logger: ILogger) (ToolsPath toolsPath) =
    // Init.init resolves toolsPath to the MSBuild.dll of a single SDK version.
    let assembly =
        Path.Combine(
            Path.GetDirectoryName(toolsPath: string),
            "FSharp",
            "FSharp.Compiler.Interactive.Settings.dll"
        )

    if File.Exists assembly then
        [| $"-r:%s{assembly}" |]
    else
        logger.LogWarning("Could not find {0}. Scripts using `fsi` will not type check.", assembly)

        Array.empty

/// Creates FSharpProjectOptions for each script, together with the errors from loading it.
/// A <c>#load</c> or <c>#r</c> that cannot be resolved is an error here and not in the type check of the script,
/// so the code it would have brought in is missing without anything in the typed tree to show for it.
let loadScripts
    (logger: ILogger)
    (toolsPath: ToolsPath)
    (checker: FSharpChecker)
    (defines: string list)
    (scripts: string list)
    =
    let otherFlags =
        if List.isEmpty scripts then
            Array.empty
        else
            [|
                yield! fsiSettingsFlags logger toolsPath
                for define in defines do
                    $"--define:%s{define}"
            |]

    scripts
    |> List.map (fun script ->
        async {
            let! fileContent =
                File.ReadAllTextAsync script
                |> Async.AwaitTask

            let sourceText = SourceText.ofString fileContent
            // GetProjectOptionsFromScript cannot be run in parallel, it is not thread-safe.
            let! options, diagnostics =
                checker.GetProjectOptionsFromScript(
                    script,
                    sourceText,
                    // Without these, the script is resolved against the .NET Framework reference assemblies.
                    // FSharp.Core then fails to load and every construct that comes from it (printfn, string, int, ...)
                    // becomes an error-recovery node in the typed tree, which analyzers silently skip.
                    // See https://github.com/ionide/FSharp.Analyzers.SDK/issues/332
                    assumeDotNetFramework = false,
                    useSdkRefs = true,
                    otherFlags = otherFlags
                )

            // The errors are logged with the type errors of the script, by runProject.
            let loadErrors, otherDiagnostics =
                diagnostics
                |> List.partition (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)

            for d in otherDiagnostics do
                logger.LogWarning(
                    "Script {0} has a diagnostic: {1} at {2}",
                    script,
                    d.Message,
                    d.Range
                )

            return options, loadErrors
        }
    )
    |> Async.Sequential
