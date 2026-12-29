using System.Net;
using System.Text;
using Telegram.Bot;
using Xunit;
using YTMusicDownloader.WebApi.Model;
using YTMusicDownloader.WebApi.Services;
using YTMusicDownloader.WebApi.Services.DownloadServices;

namespace YTMusicDownloader.Tests;

public sealed class DownloadServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrackFetchesMetadataThenSendsOnlyNonemptyAudio(bool hasAudio)
    {
        var telegram = new TelegramHandler();
        using var http = new HttpClient(telegram);
        var runner = new Runner(hasAudio);
        var service = new YTDLPDownloadService(new Bot(http), null!, null!, runner);

        await service.SendTrackAsync(new DownloadRequest
        {
            UserId = 123,
            YouTubeMusicPlaylistUrl = "https://music.youtube.com/watch?v=test"
        }, default);

        Assert.Equal(new[] { YtDlpOperation.Metadata, YtDlpOperation.Audio }, runner.Calls);
        Assert.Equal(hasAudio ? 1 : 0, telegram.Count);
    }

    private sealed class Runner(bool hasAudio) : IYtDlpRunner
    {
        public List<YtDlpOperation> Calls { get; } = new();

        public Task<MemoryStream> RunAsync(YtDlpOperation operation, string url, CancellationToken cancellationToken)
        {
            Calls.Add(operation);
            var contents = operation == YtDlpOperation.Metadata
                ? """{"title":"Test","artist":"Example","duration":5,"thumbnail":"https://example.org/cover.jpg"}"""
                : hasAudio ? "fixture" : "";
            return Task.FromResult(new MemoryStream(Encoding.UTF8.GetBytes(contents)));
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
