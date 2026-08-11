using System.Diagnostics;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Llm;

public sealed class LlamaServerProcessManager(
    LlmSettings settings,
    IAppLogger logger) : ILlmProcessManager, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private bool _disposed;

    public async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!settings.ManageProcess)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is { HasExited: false })
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(settings.ExecutablePath))
            {
                throw new InvalidDataException("Llm.ManageProcess is enabled but ExecutablePath is empty.");
            }

            var executable = Path.GetFullPath(settings.ExecutablePath);
            if (!File.Exists(executable))
            {
                throw new FileNotFoundException("Configured llama-server executable was not found.", executable);
            }
            var workingDirectory = string.IsNullOrWhiteSpace(settings.WorkingDirectory)
                ? Path.GetDirectoryName(executable)!
                : Path.GetFullPath(settings.WorkingDirectory);
            if (!Directory.Exists(workingDirectory))
            {
                throw new DirectoryNotFoundException($"llama-server working directory does not exist: {workingDirectory}");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = settings.Arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };
            process.OutputDataReceived += ProcessOutputDataReceived;
            process.ErrorDataReceived += ProcessErrorDataReceived;
            process.Exited += ProcessExited;
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("llama-server process could not be started.");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            await logger.WriteAsync(
                AppLogLevel.Information,
                "LLAMA-SERVER",
                $"Started llama-server process {process.Id}: {executable} {settings.Arguments}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        var lockTaken = _gate.Wait(TimeSpan.FromSeconds(Math.Clamp(settings.StartupTimeoutSeconds, 1, 300)));
        if (!lockTaken)
        {
            _ = logger.WriteAsync(
                AppLogLevel.Warning,
                "LLAMA-SERVER",
                "Timed out waiting for llama-server process manager shutdown lock.");
            return;
        }
        try
        {
            if (_process is not null)
            {
                _process.OutputDataReceived -= ProcessOutputDataReceived;
                _process.ErrorDataReceived -= ProcessErrorDataReceived;
                _process.Exited -= ProcessExited;
                if (settings.ShutdownWithAgent && !_process.HasExited)
                {
                    try
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(Math.Clamp(settings.StartupTimeoutSeconds, 1, 300) * 1000);
                    }
                    catch
                    {
                        // Process cleanup is best effort during application shutdown.
                    }
                }
                _process.Dispose();
                _process = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private void ProcessOutputDataReceived(object sender, DataReceivedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.Data))
        {
            _ = logger.WriteAsync(AppLogLevel.Information, "LLAMA-SERVER", args.Data);
        }
    }

    private void ProcessErrorDataReceived(object sender, DataReceivedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.Data))
        {
            _ = logger.WriteAsync(AppLogLevel.Warning, "LLAMA-SERVER", args.Data);
        }
    }

    private void ProcessExited(object? sender, EventArgs args)
    {
        var process = sender as Process;
        var exitCode = process is { HasExited: true } ? process.ExitCode : -1;
        _ = logger.WriteAsync(AppLogLevel.Warning, "LLAMA-SERVER", $"llama-server exited with code {exitCode}.");
    }
}
