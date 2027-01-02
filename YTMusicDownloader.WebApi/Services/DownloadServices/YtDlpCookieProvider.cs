#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace YTMusicDownloader.WebApi.Services.DownloadServices;

internal sealed class YtDlpOptions
{
    public bool CookiesEnabled { get; set; } = true;
    public string CookiesPath { get; set; } = "/app/cookies/cookies.txt";
    public int CookieRetryCooldownMinutes { get; set; } = 15;
    public int MaxConcurrentProcesses { get; set; } = 1;
}

internal sealed record CookieSnapshot(byte[] Contents, string Version);

internal interface IYtDlpCookieProvider
{
    Task<CookieSnapshot?> LoadAsync(CancellationToken cancellationToken, string? rejectedVersion = null);
}

internal sealed class YtDlpCookieProvider(IOptions<YtDlpOptions> options, TimeProvider clock,
    ILogger<YtDlpCookieProvider> logger) : IYtDlpCookieProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _rejectedVersion;
    private DateTimeOffset _retryAfter;
    private bool _unavailable;

    public async Task<CookieSnapshot?> LoadAsync(CancellationToken cancellationToken, string? rejectedVersion = null)
    {
        var settings = options.Value;
        if (!settings.CookiesEnabled || string.IsNullOrWhiteSpace(settings.CookiesPath))
            return null;

        // Serialize rejection and reload, never the download itself. Check contents even during cooldown.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var bytes = await File.ReadAllBytesAsync(settings.CookiesPath, cancellationToken);
            var version = Convert.ToHexString(SHA256.HashData(bytes));
            var now = clock.GetUtcNow();
            if (version == rejectedVersion)
            {
                _rejectedVersion = version;
                _retryAfter = now.AddMinutes(Math.Max(0, settings.CookieRetryCooldownMinutes));
                return null;
            }

            if (version == _rejectedVersion && now < _retryAfter)
                return null;

            if (!HasUsableCookies(bytes, now.ToUnixTimeSeconds()))
            {
                WarnUnavailable("malformed or expired file");
                return null;
            }

            _unavailable = false;
            return new CookieSnapshot(bytes, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            WarnUnavailable(ex.GetType().Name);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void WarnUnavailable(string reason)
    {
        if (!_unavailable)
            logger.LogWarning("yt-dlp cookies unavailable ({Reason}). Using anonymous access.", reason);
        _unavailable = true;
    }

    private static bool HasUsableCookies(byte[] bytes, long now)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        if (reader.ReadLine() is not ("# Netscape HTTP Cookie File" or "# HTTP Cookie File"))
            return false;

        bool usable = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal))
                line = line["#HttpOnly_".Length..];
            else if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line))
                continue;

            var fields = line.Split('\t');
            if (fields.Length != 7 || fields[0].Length == 0 || fields[5].Length == 0 ||
                fields[1] is not ("TRUE" or "FALSE") || fields[3] is not ("TRUE" or "FALSE") ||
                fields[0].StartsWith('.') != (fields[1] == "TRUE") ||
                !long.TryParse(fields[4].Length == 0 ? "0" : fields[4], out var expiry))
                return false;

            // Netscape uses zero or an empty expiration for browser-session cookies.
            if ((expiry == 0 || expiry > now) && fields[6].Length > 0 &&
                (fields[0].Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                 fields[0].EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)))
                usable = true;
        }

        return usable;
    }
}
