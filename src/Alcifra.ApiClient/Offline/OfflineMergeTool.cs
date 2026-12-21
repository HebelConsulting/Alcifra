using System.Diagnostics;
using System.Text;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// A configured external merge-tool command (ADR 1230 slice 5). The command line names the executable and its
/// arguments; the placeholders <c>{base}</c>, <c>{local}</c>, <c>{server}</c> and <c>{result}</c> are replaced with the
/// temporary file paths of the three-way merge. Quoting follows the usual single/double quote rules.
/// </summary>
public sealed record OfflineMergeToolCommand(string CommandLine, TimeSpan? Timeout = null)
{
    public const string BasePlaceholder = "{base}";
    public const string LocalPlaceholder = "{local}";
    public const string ServerPlaceholder = "{server}";
    public const string ResultPlaceholder = "{result}";

    public TimeSpan EffectiveTimeout => Timeout is { } timeout && timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMinutes(5);
}

/// <summary>What one external merge-tool run produced: the merged bytes, or why it failed/was cancelled.</summary>
public sealed record OfflineMergeToolResult(bool Succeeded, bool Cancelled, byte[]? Content, int? ExitCode, string? Error)
{
    public static OfflineMergeToolResult Success(byte[] content) => new(true, false, content, 0, null);

    public static OfflineMergeToolResult Failure(string error, int? exitCode = null) => new(false, false, null, exitCode, error);

    public static OfflineMergeToolResult CancelledRun() => new(false, true, null, null, "The merge was cancelled.");
}

/// <summary>
/// Runs the user's configured external three-way merge tool (ADR 1230 slice 5): writes base, local and server content
/// to temp files of the same extension, invokes the command with <c>{base}</c>/<c>{local}</c>/<c>{server}</c>/
/// <c>{result}</c> expanded, waits for its exit status and returns the result file's bytes. A non-zero exit, a missing
/// result file, cancellation or timeout leaves the conflict untouched; temp files are always removed.
/// </summary>
public static class OfflineMergeTool
{
    public static async Task<OfflineMergeToolResult> RunAsync(
        OfflineMergeToolCommand command,
        byte[] baseContent,
        byte[] localContent,
        byte[] serverContent,
        string? fileExtension = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(baseContent);
        ArgumentNullException.ThrowIfNull(localContent);
        ArgumentNullException.ThrowIfNull(serverContent);
        if (string.IsNullOrWhiteSpace(command.CommandLine))
        {
            throw new OfflineMergeToolException("The merge-tool command is empty.");
        }

        var tokens = SplitCommandLine(command.CommandLine);
        if (tokens.Count == 0)
        {
            throw new OfflineMergeToolException("The merge-tool command names no executable.");
        }

        var directory = Directory.CreateTempSubdirectory("alcifra-merge-").FullName;
        try
        {
            var extension = SafeExtension(fileExtension);
            var basePath = Path.Combine(directory, $"base{extension}");
            var localPath = Path.Combine(directory, $"local{extension}");
            var serverPath = Path.Combine(directory, $"server{extension}");
            var resultPath = Path.Combine(directory, $"result{extension}");
            await File.WriteAllBytesAsync(basePath, baseContent, cancellationToken);
            await File.WriteAllBytesAsync(localPath, localContent, cancellationToken);
            await File.WriteAllBytesAsync(serverPath, serverContent, cancellationToken);

            string Expand(string value) => value
                .Replace(OfflineMergeToolCommand.BasePlaceholder, basePath, StringComparison.Ordinal)
                .Replace(OfflineMergeToolCommand.LocalPlaceholder, localPath, StringComparison.Ordinal)
                .Replace(OfflineMergeToolCommand.ServerPlaceholder, serverPath, StringComparison.Ordinal)
                .Replace(OfflineMergeToolCommand.ResultPlaceholder, resultPath, StringComparison.Ordinal);

            var startInfo = new ProcessStartInfo
            {
                FileName = Expand(tokens[0]),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (var index = 1; index < tokens.Count; index++)
            {
                startInfo.ArgumentList.Add(Expand(tokens[index]));
            }

            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return OfflineMergeToolResult.Failure($"The merge tool could not be started: {exception.Message}");
            }

            if (process is null)
            {
                return OfflineMergeToolResult.Failure("The merge tool could not be started.");
            }

            using (process)
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(command.EffectiveTimeout);
                var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
                var stderr = process.StandardError.ReadToEndAsync(limit.Token);
                try
                {
                    await process.WaitForExitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return OfflineMergeToolResult.CancelledRun();
                    }

                    return OfflineMergeToolResult.Failure(
                        $"The merge tool did not finish within {command.EffectiveTimeout.TotalSeconds:0} seconds.");
                }

                _ = await ObserveAsync(stdout);
                var error = await ObserveAsync(stderr);
                if (process.ExitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(error) ? string.Empty : $": {Shorten(error)}";
                    return OfflineMergeToolResult.Failure($"The merge tool exited with code {process.ExitCode}{detail}.", process.ExitCode);
                }

                if (!File.Exists(resultPath))
                {
                    return OfflineMergeToolResult.Failure("The merge tool exited successfully but wrote no result file.", process.ExitCode);
                }

                return OfflineMergeToolResult.Success(await File.ReadAllBytesAsync(resultPath, cancellationToken));
            }
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private static IReadOnlyList<string> SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char quote = '\0';
        foreach (var character in commandLine)
        {
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(character);
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                inToken = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(character);
                inToken = true;
            }
        }

        if (quote != '\0')
        {
            throw new OfflineMergeToolException("The merge-tool command has an unterminated quote.");
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static string SafeExtension(string? fileExtension)
    {
        var extension = (fileExtension ?? string.Empty).Trim();
        if (extension.Length > 0 && !extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        var safe = new string([.. extension.Where(c => char.IsLetterOrDigit(c) || c == '.')]);
        return safe.Length <= 1 ? ".bin" : safe;
    }

    private static async Task<string> ObserveAsync(Task<string> read) =>
        await read.ContinueWith(task => task.IsCompletedSuccessfully ? task.Result : string.Empty, TaskScheduler.Default);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The process ended or could not be signalled; the timeout/cancel result is returned either way.
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a temporary merge directory.
        }
    }

    private static string Shorten(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300] + "…";
    }
}
