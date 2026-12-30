using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using YTMusicDownloader.WebApi.Services.DownloadServices;

namespace YTMusicDownloader.Tests;

public sealed class YtDlpRunnerTests : IDisposable
{
    private const string Url = "https://music.youtube.com/watch?v=test&x=\" --config-location";
    private const string Header = "# Netscape HTTP Cookie File\n";
    private const string Row = ".youtube.com\tTRUE\t/\tTRUE\t0\tSID\t";
    private const string First = Header + "#HttpOnly_" + Row + "first\n";
    private const string Fresh = Header + Row + "fresh\n";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly Clock _clock = new();
    private readonly YtDlpOptions _options;
    private readonly FakeProcess _process = new();
    private readonly YtDlpRunner _runner;

    public YtDlpRunnerTests()
    {
        _options = new() { CookiesPath = Path.Combine(_directory.FullName, "cookies.txt") };
        var provider = new YtDlpCookieProvider(Options.Create(_options), _clock,
            NullLogger<YtDlpCookieProvider>.Instance);
        _runner = new(provider, _process, NullLogger<YtDlpRunner>.Instance);
        Replace(First);
    }

    private void Replace(string contents)
    {
        var staged = _options.CookiesPath + ".new";
        File.WriteAllText(staged, contents);
        File.Move(staged, _options.CookiesPath, true);
    }

    private async Task RunAsync(YtDlpOperation operation = YtDlpOperation.Audio)
    {
        using var output = await _runner.RunAsync(operation, Url, default);
        Assert.Equal(0, output.Position);
        Assert.Equal("success", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData(YtDlpOperation.Metadata, "-j")]
    [InlineData(YtDlpOperation.Playlist, "--flat-playlist")]
    [InlineData(YtDlpOperation.Audio, "--no-playlist")]
    public async Task UsesPrivateCopyForEveryOperation(YtDlpOperation operation, string flag)
    {
        await RunAsync(operation);
        var call = Assert.Single(_process.Calls);
        Assert.Contains(flag, call.Args);
        Assert.Equal(First, call.Cookies);
        Assert.Equal(First, File.ReadAllText(_options.CookiesPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad header\n" + Row + "value")]
    [InlineData(Header + "invalid")]
    [InlineData(Header + ".youtube.com\tTRUE\t/\tTRUE\t1\tSID\texpired")]
    [InlineData(Header + ".youtube.com\tTRUE\t/\tTRUE\tbad\tSID\tbroken")]
    [InlineData(Header + ".example.org\tTRUE\t/\tTRUE\t0\tSID\tother")]
    public async Task UnusableCookiesStartAnonymously(string? contents)
    {
        if (contents == null)
            File.Delete(_options.CookiesPath);
        else
            Replace(contents);
        await RunAsync();
        Assert.Null(Assert.Single(_process.Calls).Cookies);
    }

    [Fact]
    public async Task ExpirationIsRecheckedEvenWhenTheFileDoesNotChange()
    {
        var expiry = _clock.Now.AddSeconds(5).ToUnixTimeSeconds();
        Replace(Header + Row.Replace("\t0\t", $"\t{expiry}\t") + "temporary");
        await RunAsync();
        _clock.Now = _clock.Now.AddSeconds(5);
        await RunAsync();
        Assert.NotNull(_process.Calls.First().Cookies);
        Assert.Null(_process.Calls.Last().Cookies);
    }

    [Fact]
    public async Task MissingFileDuringRenewalFallsBackAnonymously()
    {
        _process.Result = call =>
        {
            if (call.Cookies == null) return null;
            File.Delete(_options.CookiesPath);
            return "HTTP Error 401";
        };
        await RunAsync();
        Assert.Equal(new[] { First, null }, _process.Calls.Select(c => c.Cookies));
    }

    [Fact]
    public async Task DisabledAuthenticationIgnoresFile()
    {
        _options.CookiesEnabled = false;
        await RunAsync();
        Assert.Null(Assert.Single(_process.Calls).Cookies);
    }

    [Theory]
    [InlineData("HTTP Error 401: Unauthorized")]
    [InlineData("Sign in to confirm your age")]
    [InlineData("The provided YouTube account cookies are no longer valid")]
    public async Task RejectionReloadsAtomicReplacementAndDiscardsPartialOutput(string error)
    {
        _process.Result = call =>
        {
            if (call.Cookies != First) return null;
            Replace(Fresh);
            return error;
        };
        await RunAsync();
        Assert.Equal(new[] { First, Fresh }, _process.Calls.Select(c => c.Cookies));
    }

    [Fact]
    public async Task RejectedReplacementFallsBackOnceAndSuppressesItUntilCooldownEnds()
    {
        _process.Result = call =>
        {
            if (call.Cookies == First) Replace(Fresh);
            return call.Cookies == null ? null : "login required";
        };
        await RunAsync();
        await RunAsync(YtDlpOperation.Metadata);
        _clock.Now = _clock.Now.AddMinutes(15);
        _process.Result = _ => null;
        await RunAsync();
        Assert.Equal(new[] { First, Fresh, null, null, Fresh }, _process.Calls.Select(c => c.Cookies));
    }

    [Fact]
    public async Task MissingReplacementFallsBackAndNewContentsBypassCooldown()
    {
        _process.Result = call => call.Cookies == First ? "401 Unauthorized" : null;
        await RunAsync();
        await RunAsync();
        Replace(Fresh);
        await RunAsync();
        Assert.Equal(new[] { First, null, null, Fresh }, _process.Calls.Select(c => c.Cookies));
    }

    [Fact]
    public async Task AnonymousFailureStopsAndRedactsStderr()
    {
        _process.Result = _ => "401 Unauthorized sensitive-value";
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync());
        Assert.DoesNotContain("sensitive-value", failure.Message);
        Assert.Contains("anonymous", failure.Message);
        Assert.Contains("authentication required", failure.Message);
        Assert.Equal(new[] { First, null }, _process.Calls.Select(c => c.Cookies));
    }

    [Fact]
    public async Task UnrelatedErrorDoesNotRetry()
    {
        _process.Result = _ => "HTTP Error 403: Forbidden sensitive-value";
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync());
        Assert.Contains("HTTP Error 403", failure.Message);
        Assert.DoesNotContain("sensitive-value", failure.Message);
        Assert.Single(_process.Calls);
    }

    [Fact]
    public async Task ConcurrentFailuresUseSeparateFilesAndRespectSharedCooldown()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waiting = 0;
        _process.BeforeResult = async call =>
        {
            if (call.Cookies == null) return;
            if (Interlocked.Increment(ref waiting) == 4) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
        _process.Result = call => call.Cookies == null ? null : "401 Unauthorized";
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync()));
        await RunAsync();
        Assert.Equal(4, _process.Calls.Where(c => c.Path != null).Select(c => c.Path).Distinct().Count());
        Assert.Equal(5, _process.Calls.Count(c => c.Cookies == null));
    }

    [Fact]
    public async Task CancellationCleansUpWithoutRetry()
    {
        using var cts = new CancellationTokenSource();
        _process.BeforeResult = _ => { cts.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _runner.RunAsync(YtDlpOperation.Audio, Url, cts.Token));
        Assert.Single(_process.Calls);
    }

    public void Dispose()
    {
        _directory.Delete(true);
        Assert.All(_process.Calls, call => Assert.False(File.Exists(call.Path)));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private record Call(string[] Args, string? Path, string? Cookies);

    private sealed class FakeProcess : IYtDlpProcess
    {
        public ConcurrentQueue<Call> Calls { get; } = new();
        public Func<Call, string?> Result { get; set; } = _ => null;
        public Func<Call, Task> BeforeResult { get; set; } = _ => Task.CompletedTask;

        public async Task<(int ExitCode, string Error)> ExecuteAsync(ProcessStartInfo info, Stream output,
            CancellationToken cancellationToken)
        {
            var args = info.ArgumentList;
            Assert.Contains("--ignore-config", args);
            Assert.Equal("--", args[^2]);
            Assert.Equal(Url, args[^1]);
            var index = args.IndexOf("--cookies");
            var path = index < 0 ? null : args[index + 1];
            Assert.Equal(path == null, args.Contains("--no-cookies"));
            var call = new Call(args.ToArray(), path, path == null ? null : File.ReadAllText(path));
            Calls.Enqueue(call);
            if (path != null)
            {
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                File.WriteAllText(path, "yt-dlp wrote its cookie jar");
            }
            await BeforeResult(call);
            cancellationToken.ThrowIfCancellationRequested();
            var error = Result(call);
            output.Write(Encoding.UTF8.GetBytes(error == null ? "success" : "partial"));
            return error == null ? (0, "") : (1, error);
        }
    }
}
