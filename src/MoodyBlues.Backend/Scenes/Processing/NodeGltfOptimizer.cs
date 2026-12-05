using System.Diagnostics;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Scenes.Processing;

/// <summary>
/// Runs <c>tools/optimize-scene/optimize-scene.mjs</c> (dependencies pinned in its package.json,
/// installed by the Dockerfile) to make an uploaded scene smaller for the dashboard: meshopt
/// geometry and KTX2 textures, matching the decoders the frontend registers in <c>loadScene.ts</c>.
///
/// The script leaves the node hierarchy, node transforms and every node's extras alone, because
/// replays address nodes through <c>extras.objectId</c> and animate them individually; see the
/// header of the script for what it deliberately does not do.
/// The process has a timeout so one pathological upload cannot stall the queue forever.
///
/// The GLB is untrusted input handed to a parser with native and WASM code, so the process is boxed in:
/// an empty environment (no database password, JWT secret or SMTP credentials to read), and Node's
/// permission model, which limits file access to the script and its dependencies (read), the one input
/// file (read), and a private per-run work directory (read and write; also its HOME and TMPDIR). Child
/// processes stay allowed because the script runs the <c>ktx</c> CLI, and native addons because sharp is
/// one; network and worker threads are not allowed. The output is written into the work directory and
/// moved to its destination afterwards, so the process can never write next to other files.
/// </summary>
public sealed class NodeGltfOptimizer(ServerConfig config) : IGltfOptimizer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    /// <summary>The Node command line: permission flags first, then the script and its two paths. All paths absolute.</summary>
    public static IReadOnlyList<string> BuildArguments(string scriptPath, string inputPath, string workDir, string outputPath) =>
    [
        "--permission",
        $"--allow-fs-read={Path.GetDirectoryName(scriptPath)}",
        $"--allow-fs-read={inputPath}",
        $"--allow-fs-read={workDir}",
        $"--allow-fs-write={workDir}",
        "--allow-child-process",
        "--allow-addons",
        scriptPath,
        inputPath,
        outputPath,
    ];

    /// <summary>The environment the optimizer runs with: nothing inherited except PATH (to find <c>ktx</c>).</summary>
    public static IReadOnlyDictionary<string, string> BuildEnvironment(string? path, string workDir, int memoryLimitMb) =>
        new Dictionary<string, string>
        {
            ["PATH"] = string.IsNullOrEmpty(path) ? "/usr/local/bin:/usr/bin:/bin" : path,
            ["HOME"] = workDir,
            ["TMPDIR"] = workDir,
            // The GLB is untrusted input; cap the Node heap so one upload cannot take the whole host.
            ["NODE_OPTIONS"] = $"--max-old-space-size={memoryLimitMb}",
        };

    public async Task<bool> OptimizeAsync(string inputPath, string outputPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(inputPath))
        {
            ConsoleLog.Warn($"Scene processing: input file missing ({inputPath}).");
            return false;
        }

        string inputFull = Path.GetFullPath(inputPath);
        string outputFull = Path.GetFullPath(outputPath);
        string scriptFull = Path.GetFullPath(config.OptimizerScript);

        // Next to the output, so moving the result into place stays on one volume.
        string workDir = Path.Combine(Path.GetDirectoryName(outputFull)!, $".optimize-{Guid.NewGuid():N}");
        string workOutput = Path.Combine(workDir, "optimized.glb");
        Directory.CreateDirectory(workDir);

        try
        {
            return await RunAsync(scriptFull, inputFull, workDir, workOutput, outputFull, cancellationToken);
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConsoleLog.Warn($"Scene processing: could not remove the optimizer work directory {workDir}: {ex.Message}");
            }
        }
    }

    private async Task<bool> RunAsync(
        string scriptFull, string inputFull, string workDir, string workOutput, string outputFull, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "node",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        startInfo.Environment.Clear();
        foreach ((string name, string value) in BuildEnvironment(Environment.GetEnvironmentVariable("PATH"), workDir, config.OptimizerMemoryLimitMb))
        {
            startInfo.Environment[name] = value;
        }

        foreach (string arg in BuildArguments(scriptFull, inputFull, workDir, workOutput))
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();

            Task<string> stdOut = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stdErr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                ConsoleLog.Error($"Scene processing: scene optimizer timed out after {Timeout.TotalMinutes} min for {inputFull}.");
                return false;
            }
            catch (OperationCanceledException)
            {
                // Server shutting down: do not leave the optimizer running without its parent.
                process.Kill(entireProcessTree: true);
                throw;
            }

            if (process.ExitCode != 0)
            {
                ConsoleLog.Error(
                    $"Scene processing: scene optimizer exited {process.ExitCode} for {inputFull}."
                    + $"{Environment.NewLine}stdout: {await stdOut}{Environment.NewLine}stderr: {await stdErr}");
                return false;
            }

            if (!File.Exists(workOutput) || new FileInfo(workOutput).Length == 0)
            {
                return false;
            }

            File.Move(workOutput, outputFull, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ConsoleLog.Error($"Scene processing: failed to run the scene optimizer for {inputFull}.", ex);
            return false;
        }
    }
}
