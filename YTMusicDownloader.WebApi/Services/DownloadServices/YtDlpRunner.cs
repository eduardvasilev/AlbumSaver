#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace YTMusicDownloader.WebApi.Services.DownloadServices;

public enum YtDlpOperation { Audio, Metadata, Playlist }

public interface IYtDlpRunner
{
    /// <summary>Returns a seekable stream. The caller must dispose it after use.</summary>
    Task<Stream> RunAsync(YtDlpOperation operation, string url, CancellationToken cancellationToken);
}

internal sealed class YtDlpRunner(IYtDlpCookieProvider cookies, IYtDlpProcess process,
    IOptions<YtDlpOptions> options, ILogger<YtDlpRunner> logger) : IYtDlpRunner
{
    // Multiple requests can download tracks at the same time. Keep the number of heavy
    // yt-dlp/Python processes bounded so two parallel requests do not exhaust container memory.
    private readonly SemaphoreSlim _processGate = new(Math.Max(1, options.Value.MaxConcurrentProcesses));

    public async Task<Stream> RunAsync(YtDlpOperation operation, string url, CancellationToken cancellationToken)
    {
        var snapshot = await cookies.LoadAsync(cancellationToken);
        for (int attempt = 0; snapshot != null && attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = await CreateCopyAsync(snapshot, cancellationToken);
            if (path == null)
                break;

            try
            {
                var result = await TryRunAsync(operation, url, path, cancellationToken);
                if (result != null)
                    return result;
            }
            finally
            {
                DeleteCopy(path);
            }

            logger.LogWarning("yt-dlp rejected cookies for {Operation}. Checking for replacement.", operation);
            // Record even the second rejection so subsequent requests respect the cooldown.
            snapshot = await cookies.LoadAsync(cancellationToken, snapshot.Version);
            if (attempt == 0 && snapshot != null)
                logger.LogInformation("Retrying yt-dlp {Operation} with replacement cookies.", operation);
            else
                logger.LogWarning("Cookie renewal unsuccessful for {Operation}. Retrying anonymously.", operation);
        }

        return await TryRunAsync(operation, url, null, cancellationToken)
            ?? throw new InvalidOperationException("Anonymous yt-dlp request failed.");
    }

    // Only a rejected cookie jar is retryable. Never expose raw stderr or reuse partial output.
    private async Task<Stream?> TryRunAsync(YtDlpOperation operation, string url, string? path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _processGate.WaitAsync(cancellationToken);
        Stream? output = null;
        try
        {
            output = CreateTempFile();
            var info = BuildCommand(operation, url, path);
            var (exitCode, error) = await process.ExecuteAsync(info, output, cancellationToken);
            if (exitCode == 0)
            {
                output.Position = 0;
                return output;
            }

            if (path == null || !IsAuthenticationFailure(error))
                throw new InvalidOperationException(
                    $"yt-dlp {operation} failed with exit code {exitCode} ({(path == null ? "anonymous" : "with cookies")}): {FailureReason(error)}.");

            output.Dispose();
            output = null;
            return null;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            _processGate.Release();
        }
    }

    // A retry must start with an empty stream. Keep full payloads off the managed heap
    // and let the existing stream ownership handle cleanup on retries and after upload.
    private static FileStream CreateTempFile()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }

    private static ProcessStartInfo BuildCommand(YtDlpOperation operation, string url, string? path)
    {
        var info = new ProcessStartInfo("yt-dlp")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var args = info.ArgumentList;
        args.Add("--ignore-config");
        // yt-dlp needs a JS runtime to solve YouTube challenges; cookies alone are not enough.
        args.Add("--js-runtimes");
        args.Add("quickjs");
        args.Add(path == null ? "--no-cookies" : "--cookies");
        if (path != null)
            args.Add(path);

        string[] flags = operation switch
        {
            YtDlpOperation.Audio => ["-f", "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]", "--buffer-size",
                "16K", "-o", "-", "--quiet", "--no-playlist"],
            YtDlpOperation.Metadata => ["-j"],
            YtDlpOperation.Playlist => ["--flat-playlist", "-J"],
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        foreach (var flag in flags)
            args.Add(flag);
        args.Add("--");
        args.Add(url);
        return info;
    }

    // Only include known diagnostics. stderr can contain signed media URLs or credentials.
    private static string FailureReason(string error)
    {
        if (IsAuthenticationFailure(error))
            return "authentication required";

        string[] reasons = ["HTTP Error 429", "HTTP Error 403", "challenge solving failed",
            "requested format is not available", "video unavailable", "timed out", "connection reset"];
        return Array.Find(reasons, reason => error.Contains(reason, StringComparison.OrdinalIgnoreCase))
            ?? "unclassified error";
    }

    private static bool IsAuthenticationFailure(string error)
    {
        // CDN 403s and unavailable formats alone are not evidence of an expired session.
        string[] markers = ["HTTP Error 401", "401 Unauthorized", "login required", "sign in to",
            "sign in with", "log in to", "cookies are no longer valid", "cookies have expired",
            "invalid cookies", "expired cookies", "cookies are invalid", "cookies have been invalidated", "cookies may have been rotated",
            "does not look like a Netscape format cookies file"];
        return Array.Exists(markers, marker => error.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string?> CreateCopyAsync(CookieSnapshot snapshot, CancellationToken cancellationToken)
    {
        // yt-dlp writes its jar back on exit. Never share a writable copy between processes.
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        bool created = false;
        try
        {
            await using var file = new FileStream(path, options);
            created = true;
            await file.WriteAsync(snapshot.Contents, cancellationToken);
            return path;
        }
        catch (Exception ex)
        {
            if (created)
                DeleteCopy(path);
            if (ex is not (IOException or UnauthorizedAccessException))
                throw;
            logger.LogWarning("Unable to create private cookie file. Using anonymous access.");
            return null;
        }
    }

    private void DeleteCopy(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Unable to delete temporary yt-dlp cookie file.");
        }
    }
}

internal interface IYtDlpProcess
{
    Task<(int ExitCode, string Error)> ExecuteAsync(ProcessStartInfo info, Stream output,
        CancellationToken cancellationToken);
}

internal sealed class YtDlpProcess : IYtDlpProcess
{
    public async Task<(int ExitCode, string Error)> ExecuteAsync(ProcessStartInfo info, Stream output,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Failed to start yt-dlp.");
        // Process.Dispose leaves redirected readers open once they have been accessed directly.
        using var stdout = child.StandardOutput;
        using var stderr = child.StandardError;
        var error = ReadErrorTailAsync(stderr, cancellationToken);
        try
        {
            await stdout.BaseStream.CopyToAsync(output, cancellationToken);
            await child.WaitForExitAsync(cancellationToken);
            return (child.ExitCode, await error);
        }
        catch
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            // Observe cancellation of the other pipe without masking the original failure.
            await ((Task)error).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    // Drain the whole pipe so the process cannot block on writes, retaining only its last 16 KiB of text.
    private static async Task<string> ReadErrorTailAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[8192];
        int offset = 0;
        bool wrapped = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(offset), token)) > 0)
        {
            offset += read;
            if (offset == buffer.Length)
            {
                offset = 0;
                wrapped = true;
            }
        }

        return wrapped
            ? string.Concat(buffer.AsSpan(offset), buffer.AsSpan(0, offset))
            : new string(buffer, 0, offset);
    }
}
