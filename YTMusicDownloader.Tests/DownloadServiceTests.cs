using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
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

    private sealed class Runner : IYtDlpRunner
    {
        public List<YtDlpOperation> Calls { get; } = new();

        public Task<MemoryStream> RunAsync(YtDlpOperation operation, string url, CancellationToken cancellationToken)
        {
            Calls.Add(operation);
            var contents = operation == YtDlpOperation.Metadata
                ? """{"title":"Test","artist":"Example","duration":5}"""
                : "fixture";
            return Task.FromResult(new MemoryStream(Encoding.UTF8.GetBytes(contents)));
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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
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
