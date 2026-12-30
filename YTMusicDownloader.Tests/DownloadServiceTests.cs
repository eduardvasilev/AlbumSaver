using System.Net;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using YTMusicAPI.Abstraction;
using YTMusicAPI.Model;
using YTMusicAPI.Model.Domain;
using YTMusicDownloader.WebApi.Controllers;
using Telegram.Bot;
using Xunit;
using YTMusicDownloader.WebApi.Model;
using YTMusicDownloader.WebApi.Services;
using YTMusicDownloader.WebApi.Services.DownloadServices;
using YTMusicDownloader.WebApi.Services.Telegram;

namespace YTMusicDownloader.Tests;

public sealed class DownloadServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedTrackSkipsYtDlpAndUncachedTrackSendsOnce(bool cached)
    {
        var telegram = new TelegramHandler();
        using var http = new HttpClient(telegram);
        var cache = new Cache(cached);
        var runner = new Runner();
        var service = new YTDLPDownloadService(new Bot(http), null!, null!, cache,
            NullLogger<YTDLPDownloadService>.Instance, runner);

        await service.SendTrackAsync(new DownloadRequest
        {
            UserId = 123,
            YouTubeMusicPlaylistUrl = "https://music.youtube.com/watch?v=test"
        }, default);

        Assert.Equal(1, telegram.Count);
        if (cached)
        {
            Assert.Empty(runner.Calls);
            Assert.Null(cache.Saved);
        }
        else
        {
            Assert.Equal(new[] { YtDlpOperation.Audio, YtDlpOperation.Metadata }, runner.Calls);
            Assert.Equal("sent", cache.Saved);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumContinuesWhenClientDisconnectsAfterSecondTrack(bool missingArtwork)
    {
        using var request = new CancellationTokenSource();
        var telegram = new TelegramHandler { AfterSecondTrack = request.Cancel };
        using var http = new HttpClient(telegram);
        var bot = new Bot(http);
        var log = new TestLogger<YTDLPDownloadService>();
        var controllerLog = new TestLogger<TelegramWebController>();
        var payment = new Payment();
        var service = new YTDLPDownloadService(bot, new AlbumClient(missingArtwork), payment, new Cache(false), log, new Runner());
        var controller = new TelegramWebController(null!, null!, null!, service, bot, null!,
            new Lifetime(default), controllerLog);

        await controller.Download("album", 123, request.Token);

        Assert.True(request.IsCancellationRequested);
        Assert.Equal(4, telegram.Count);
        Assert.Equal(1, payment.Count);
        Assert.Contains(controllerLog.Messages, m => m.Contains("disconnected"));
        Assert.Contains(log.Messages, m => m.Contains("Sent 4/4"));
    }

    [Fact]
    public async Task FailedThirdTrackIsLoggedAndFourthStillSends()
    {
        var telegram = new TelegramHandler();
        using var http = new HttpClient(telegram);
        var log = new TestLogger<YTDLPDownloadService>();
        var runner = new Runner { FailOnCall = 3 };
        var service = new YTDLPDownloadService(new Bot(http), new AlbumClient(), new Payment(),
            new Cache(false), log, runner);

        await service.SendAlbumAsync(new DownloadRequest { UserId = 123 }, default);

        Assert.Equal(4, runner.Calls.Count);
        Assert.Equal(3, telegram.Count);
        Assert.Contains(log.Messages, m => m.Contains("3/4") && m.Contains("failed"));
        Assert.Contains(log.Messages, m => m.Contains("Sent 3/4"));
    }

    [Fact]
    public async Task ShutdownStillCancelsAlbum()
    {
        using var stop = new CancellationTokenSource();
        var telegram = new TelegramHandler { AfterSecondTrack = stop.Cancel };
        using var http = new HttpClient(telegram);
        var bot = new Bot(http);
        var payment = new Payment();
        var service = new YTDLPDownloadService(bot, new AlbumClient(), payment,
            new Cache(false), NullLogger<YTDLPDownloadService>.Instance, new Runner());
        var log = new TestLogger<TelegramWebController>();
        var controller = new TelegramWebController(null!, null!, null!, service, bot, null!,
            new Lifetime(stop.Token), log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Download("album", 123, default));

        Assert.Equal(2, telegram.Count);
        Assert.Equal(0, payment.Count);
        Assert.Contains(log.Messages, m => m.Contains("Shutdown"));
    }

    private sealed class AlbumClient(bool missingArtwork = false) : ITrackClient
    {
        public Task<AlbumTracksResult> GetAlbumTracksAsync(string url, CancellationToken token) =>
            Task.FromResult(new AlbumTracksResult
            {
                Thumbnails = [],
                Tracks = Enumerable.Range(1, 4).Select(n => new Track
                {
                    Id = $"testtrack0{n}", Title = $"Track {n}",
                    Thumbnails = missingArtwork && n == 3 ? null :
                        [new Thumbnail("https://example.org/cover.jpg", new Resolution(120, 120))]
                }).ToList()
            });

        public Task<Track> GetTrackInfoAsync(string url, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Lifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => throw new NotSupportedException();
    }

    private sealed class Payment : IPaymentService
    {
        public int Count { get; private set; }
        public Task SendDonateMessageAsync(long userId)
        {
            Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, ex));
    }

    private sealed class Runner : IYtDlpRunner
    {
        public int FailOnCall { get; init; }
        public List<YtDlpOperation> Calls { get; } = new();

        public Task<Stream> RunAsync(YtDlpOperation operation, string url, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(operation);
            if (Calls.Count == FailOnCall)
                throw new InvalidOperationException("Simulated failure");
            var contents = operation == YtDlpOperation.Metadata
                ? """{"title":"Test","artist":"Example","duration":5}"""
                : "fixture";
            return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(contents)));
        }
    }

    private sealed class Cache(bool cached) : ITelegramFilesService
    {
        public string? Saved { get; private set; }
        public Task<string> GetFileIdAsync(string trackUrl) => Task.FromResult(cached ? "existing" : "");
        public Task SetFileIdAsync(string trackUrl, string fileId)
        {
            Saved = fileId;
            return Task.CompletedTask;
        }
    }

    private sealed class Bot(HttpClient http) : IBotService
    {
        public TelegramBotClient Client { get; } = new("12345:TEST", http);
    }

    private sealed class TelegramHandler : HttpMessageHandler
    {
        public int Count { get; private set; }

        public Action? AfterSecondTrack { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendAudio", StringComparison.OrdinalIgnoreCase))
            {
                Count++;
                if (Count == 2) AfterSecondTrack?.Invoke();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"ok":true,"result":{"message_id":1,"date":1,"chat":{"id":123,"type":"private"},
                    "audio":{"file_id":"sent","file_unique_id":"unique","duration":5}}}
                    """, Encoding.UTF8, "application/json")
            });
        }
    }
}
