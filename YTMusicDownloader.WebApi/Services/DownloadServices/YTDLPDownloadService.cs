using System;
using System.Collections.Generic;
using YTMusicDownloader.WebApi.Services.DownloadServices;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using YoutubeExplode.Common;
using YTMusicAPI.Abstraction;
using YTMusicAPI.Model;
using YTMusicAPI.Model.Domain;
using YTMusicDownloader.WebApi.Model;
using Video = YoutubeExplode.Videos.Video;

namespace YTMusicDownloader.WebApi.Services;

public class YTDLPDownloadService(IBotService botService, ITrackClient trackClient,
    IPaymentService paymentService, IYtDlpRunner runner) : IDownloadService
{
    private readonly IBotService _botService = botService;
    private readonly ITrackClient _trackClient = trackClient;
    private readonly IPaymentService _paymentService = paymentService;

    public async Task SendAlbumAsync(DownloadRequest request, CancellationToken cancellationToken)
    {

        AlbumTracksResult result = await _trackClient.GetAlbumTracksAsync(request.YouTubeMusicPlaylistUrl, CancellationToken.None);

        if (result != null && result.Tracks.Any())
        {
            string cover = result.Thumbnails.Skip(1).FirstOrDefault()?.Url;
            if (!string.IsNullOrWhiteSpace(cover))
            {
                InputFileUrl inputOnlineFile = new InputFileUrl(cover);

                await _botService.Client.SendPhotoAsync(request.UserId,
                      inputOnlineFile, caption: result.AlbumTitle);
            }

            foreach (var track in result.Tracks)
            {
                await TrySendWithYTDLP(request.UserId, track, new InputFileUrl(track.Thumbnails.MinBy(x => x.Resolution.Width).Url), cancellationToken);
            }

            await _paymentService.SendDonateMessageAsync(request.UserId);
        }
    }

    public async Task SendTrackAsync(DownloadRequest model, CancellationToken cancellationToken)
    {
        await TrySendTrackYtDlp(model.UserId, model.YouTubeMusicPlaylistUrl, cancellationToken);
    }

    public async Task SendTracksSetAsync(DownloadSetRequest request, CancellationToken cancellationToken)
    {
        foreach (var requestUrl in request.Urls)
        {
            var track = await  _trackClient.GetTrackInfoAsync(requestUrl, cancellationToken);
            await TrySendWithYTDLP(request.UserId, track, new InputFileUrl(track.Thumbnails.MinBy(x => x.Resolution.Width).Url), cancellationToken);

        }

        await _paymentService.SendDonateMessageAsync(request.UserId);
    }

    public async Task SendTrackAsync(long chatId, Video track, CancellationToken cancellationToken)
    {
        InputFileUrl thumbnail = new InputFileUrl((track.Thumbnails.ToList().MinBy(x => x.Resolution.Area)?.Url) ?? track.Thumbnails.ToList().FirstOrDefault().Url);
        var song = await _trackClient.GetTrackInfoAsync(track.Url, cancellationToken);
        await TrySendWithYTDLP(chatId, song, thumbnail, cancellationToken);
    }

    private async Task<bool> TrySendWithYTDLP(long chatId, Track track, InputFileUrl thump, CancellationToken cancellationToken)
    {
        try
        {
            using var memoryStream = await runner.RunAsync(YtDlpOperation.Audio, track.Url, cancellationToken);
            if (memoryStream.Length == 0)
                return false;

            var sendAudioAsync = await _botService.Client.SendAudioAsync(chatId, new InputFileStream(memoryStream, track.Title + ".mp3"),
                cancellationToken: CancellationToken.None,
                duration: (track.Duration.HasValue ? (int?)track.Duration.Value.TotalSeconds : null),
                parseMode: ParseMode.Html, thumbnail: thump, title: track.Title, disableNotification: true,
                performer: track.Author,
                protectContent: false);


            return true;
        }

        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

    }

    private async Task<bool> TrySendTrackYtDlp(long chatId, string track, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await GetVideoMetadataAsync(track, cancellationToken);

            using (var memoryStream = await runner.RunAsync(YtDlpOperation.Audio, track, cancellationToken))
            {
                if (memoryStream.Length == 0)
                    return false;

                var sendAudioAsync = await _botService.Client.SendAudioAsync(chatId,
                    new InputFileStream(memoryStream, metadata["title"].ToString() + ".mp3"),
                    cancellationToken: CancellationToken.None,
                    duration: (int.Parse(metadata["duration"].ToString())),
                    parseMode: ParseMode.Html, thumbnail: new InputFileUrl(metadata["thumbnail"].ToString()),
                    title: metadata["title"].ToString(), disableNotification: true,
                    performer: metadata["artist"].ToString());
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<List<string>> GetPlaylistVideoUrlsAsync(string playlistUrl, CancellationToken cancellationToken)
    {
        using var output = await runner.RunAsync(YtDlpOperation.Playlist, playlistUrl, cancellationToken);
        using var doc = await JsonDocument.ParseAsync(output, cancellationToken: cancellationToken);
        var urls = new List<string>();
        foreach (var entry in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            if (entry.TryGetProperty("url", out var id))
                urls.Add(id.GetString());
        }

        return urls;
    }

    public async Task<Dictionary<string, object>?> GetVideoMetadataAsync(string url,
        CancellationToken cancellationToken = default)
    {
        using var output = await runner.RunAsync(YtDlpOperation.Metadata, url, cancellationToken);
        return await JsonSerializer.DeserializeAsync<Dictionary<string, object>>(output,
            cancellationToken: cancellationToken);
    }
}
