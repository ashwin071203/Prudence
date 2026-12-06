using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Prudence.Connectors.Sdk;

/// <summary>Starts a local process and streams its standard output line by line. Abstracted so it can be faked in tests.</summary>
public interface IProcessRunner
{
    /// <summary>
    /// Yields stdout lines. Throws <see cref="ProcessFailedException"/> after the last line when the exit code is not zero.
    /// Cancelling kills the process tree.
    /// </summary>
    IAsyncEnumerable<string> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct);

    /// <summary>Runs to completion and returns stdout; throws <see cref="ProcessFailedException"/> on a non-zero exit.</summary>
    async Task<string> RunToEndAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var sb = new StringBuilder();
        await foreach (var line in RunAsync(fileName, arguments, ct)) sb.AppendLine(line);
        return sb.ToString();
    }
}

public sealed class ProcessFailedException(int exitCode, string stderrTail)
    : Exception($"Process exited with code {exitCode}.")
{
    public int ExitCode { get; } = exitCode;
    public string StandardErrorTail { get; } = stderrTail;
}

public sealed class ProcessRunner : IProcessRunner
{
    private const int StderrTailChars = 4000;

    public async IAsyncEnumerable<string> RunAsync(string fileName, IReadOnlyList<string> arguments, [EnumeratorCancellation] CancellationToken ct)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);

        using var process = new Process { StartInfo = info };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stderr)
            {
                stderr.AppendLine(e.Data);
                if (stderr.Length > StderrTailChars * 2) stderr.Remove(0, stderr.Length - StderrTailChars);
            }
        };
        try
        {
            if (!process.Start()) throw new ProcessFailedException(-1, $"{fileName} could not be started.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ProcessFailedException(-1, $"{fileName} could not be started: {ex.Message}");
        }
        process.StandardInput.Close();
        process.BeginErrorReadLine();

        await using var kill = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        });

        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            yield return line;

        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            string tail;
            lock (stderr) tail = stderr.Length > StderrTailChars ? stderr.ToString(stderr.Length - StderrTailChars, StderrTailChars) : stderr.ToString();
            throw new ProcessFailedException(process.ExitCode, tail.Trim());
        }
    }
}
