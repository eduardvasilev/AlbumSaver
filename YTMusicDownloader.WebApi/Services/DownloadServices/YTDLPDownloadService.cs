using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Microsoft.Extensions.Logging;

using YTMusicDownloader.WebApi.Services.DownloadServices;
using YTMusicAPI.Abstraction;
using YTMusicAPI.Model;
using YTMusicAPI.Model.Domain;
using YTMusicDownloader.WebApi.Model;
using YTMusicDownloader.WebApi.Services.Telegram;

using Video = YoutubeExplode.Videos.Video;

namespace YTMusicDownloader.WebApi.Services;

public class YTDLPDownloadService(IBotService botService, ITrackClient trackClient,
    IPaymentService paymentService, ITelegramFilesService telegramFilesService, ILogger<YTDLPDownloadService> logger,
    IYtDlpRunner runner) : IDownloadService

{
    private readonly IBotService _botService = botService;
    private readonly ITrackClient _trackClient = trackClient;
    private readonly IPaymentService _paymentService = paymentService;
    private readonly ITelegramFilesService _telegramFilesService = telegramFilesService;
    private readonly ILogger<YTDLPDownloadService> _logger = logger;



    public async Task SendAlbumAsync(DownloadRequest request, CancellationToken cancellationToken)
    {
        var chatId = request.UserId;
        _logger.LogInformation("Loading album for chat {ChatId}.", chatId);
        var album = await _trackClient.GetAlbumTracksAsync(request.YouTubeMusicPlaylistUrl, cancellationToken);
        if (album?.Tracks is not { Count: > 0 } tracks)
        {
            _logger.LogWarning("Album returned no tracks for chat {ChatId}.", chatId);
            return;
        }

        var cover = album.Thumbnails?.Skip(1).FirstOrDefault()?.Url;
        if (!string.IsNullOrWhiteSpace(cover))
        {
            try
            {
                await _botService.Client.SendPhotoAsync(chatId, new InputFileUrl(cover),
                    caption: album.AlbumTitle, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Unable to send album cover to chat {ChatId}. Continuing with tracks.", chatId);
            }
        }

        var sent = 0;
        for (var index = 0; index < tracks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = tracks[index];
            _logger.LogInformation("Processing album track {Position}/{Total} ({TrackId}) for chat {ChatId}.",
                index + 1, tracks.Count, track?.Id, chatId);
            try
            {
                if (string.IsNullOrWhiteSpace(track?.Id))
                {
                    _logger.LogWarning("Skipping album track {Position}/{Total} without a video ID for chat {ChatId}.",
                        index + 1, tracks.Count, chatId);
                    continue;
                }

                var thumbnail = track.Thumbnails?.Where(t => !string.IsNullOrWhiteSpace(t?.Url))
                    .MinBy(t => t.Resolution?.Width ?? int.MaxValue)?.Url;
                var image = Uri.TryCreate(thumbnail, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                    ? new InputFileUrl(thumbnail) : null;
                if (await TrySendWithYTDLP(chatId, track, image, cancellationToken))
                    sent++;
                else
                    _logger.LogWarning("Album track {Position}/{Total} ({TrackId}) failed for chat {ChatId}.",
                        index + 1, tracks.Count, track.Id, chatId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Failed preparing album track {Position}/{Total} ({TrackId}) for chat {ChatId}.",
                    index + 1, tracks.Count, track?.Id, chatId);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        _logger.LogInformation("Album delivery finished for chat {ChatId}. Sent {Sent}/{Total} tracks.", chatId, sent, tracks.Count);
        await _paymentService.SendDonateMessageAsync(chatId);
    }

    public async Task SendTrackAsync(DownloadRequest model, CancellationToken cancellationToken)
    {
        if (!await TrySendTrackYtDlp(model.UserId, model.YouTubeMusicPlaylistUrl, cancellationToken))
        {
            _logger.LogWarning("Track request failed for {TrackUrl} in chat {ChatId}.",
                model.YouTubeMusicPlaylistUrl, model.UserId);
        }


    }



    public async Task SendTracksSetAsync(DownloadSetRequest request, CancellationToken cancellationToken)
    {
        foreach (var requestUrl in request.Urls)
        {
            var fileId = await GetCachedFileIdAsync(requestUrl);
            if (!string.IsNullOrEmpty(fileId) &&
                await TrySendCachedAudioAsync(request.UserId, requestUrl, fileId, cancellationToken))
            {
                continue;
            }

            var track = await _trackClient.GetTrackInfoAsync(requestUrl, cancellationToken);

            var thumbnail = new InputFileUrl(track.Thumbnails.MinBy(x => x.Resolution.Width).Url);
            if (!await TrySendWithYTDLP(request.UserId, track, thumbnail, cancellationToken))
                _logger.LogWarning("Failed to send track {TrackUrl} to chat {ChatId}.", track.Url, request.UserId);



        }


        await _paymentService.SendDonateMessageAsync(request.UserId);
    }

    public async Task SendTrackAsync(long chatId, Video track, CancellationToken cancellationToken)
    {
        InputFileUrl thumbnail = new InputFileUrl((track.Thumbnails.ToList().MinBy(x => x.Resolution.Area)?.Url) ?? track.Thumbnails.ToList().FirstOrDefault().Url);
        var song = await _trackClient.GetTrackInfoAsync(track.Url, cancellationToken);
        if (!await TrySendWithYTDLP(chatId, song, thumbnail, cancellationToken))
            _logger.LogWarning("Failed to send track {TrackUrl} to chat {ChatId}.", track.Url, chatId);


    }


    private async Task<string> GetCachedFileIdAsync(string trackUrl)

    {
        try
        {
            return await _telegramFilesService.GetFileIdAsync(trackUrl);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to read cached Telegram file ID for {TrackUrl}; downloading track instead.", trackUrl);
            return null;
        }
    }

    private async Task<bool> TrySendCachedAudioAsync(long chatId, string trackUrl, string fileId,
        CancellationToken cancellationToken, int? duration = null, string title = null, string performer = null)
    {
        try
        {
            await _botService.Client.SendAudioAsync(chatId, InputFile.FromFileId(fileId),
                cancellationToken: cancellationToken,
                duration: duration,
                title: title,
                performer: performer,
                disableNotification: true);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Cached Telegram file ID is unusable for {TrackUrl}; sending track from download.", trackUrl);
            return false;
        }
    }

    private async Task SaveFileIdAsync(string trackUrl, string fileId)

    {
        try
        {
            await _telegramFilesService.SetFileIdAsync(trackUrl, fileId);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to save Telegram file ID for {TrackUrl}.", trackUrl);
        }
    }


    private async Task<bool> TrySendWithYTDLP(long chatId, Track track, InputFileUrl thump, CancellationToken cancellationToken)

    {
        var fileId = await GetCachedFileIdAsync(track.Url);

        try
        {
            if (!string.IsNullOrEmpty(fileId) &&
                await TrySendCachedAudioAsync(chatId, track.Url, fileId, cancellationToken,
                    track.Duration.HasValue ? (int?)track.Duration.Value.TotalSeconds : null,
                    track.Title, track.Author))
            {
                return true;
            }


            _logger.LogInformation("Downloading track {TrackId} with yt-dlp for chat {ChatId}.", track.Id, chatId);
            using var audioStream = await runner.RunAsync(YtDlpOperation.Audio, track.Url, cancellationToken);
            if (audioStream.Length == 0)
            {
                _logger.LogWarning("yt-dlp returned empty audio for track {TrackId}.", track.Id);
                return false;
            }

            _logger.LogInformation("Uploading track {TrackId} to Telegram for chat {ChatId}.", track.Id, chatId);

            var sentAudio = await _botService.Client.SendAudioAsync(chatId,
                new InputFileStream(audioStream, track.Title + ".m4a"),
                cancellationToken: cancellationToken,
                duration: track.Duration.HasValue ? (int?)track.Duration.Value.TotalSeconds : null,
                parseMode: ParseMode.Html,
                thumbnail: thump,
                title: track.Title,
                disableNotification: true,
                performer: track.Author,
                protectContent: false);

            await SaveFileIdAsync(track.Url, sentAudio.Audio.FileId);
            return true;

        }

        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(exception, "Failed to send track {TrackUrl} to chat {ChatId}.", track.Url, chatId);
            return false;

        }

    }

    private async Task<bool> TrySendTrackYtDlp(long chatId, string track, CancellationToken cancellationToken)
    {
        var fileId = await GetCachedFileIdAsync(track);
        try
        {
            if (!string.IsNullOrEmpty(fileId) &&
                await TrySendCachedAudioAsync(chatId, track, fileId, cancellationToken))
            {
                return true;
            }

            using var audioStream = await runner.RunAsync(YtDlpOperation.Audio, track, cancellationToken);
            if (audioStream.Length == 0)
                return false;

            var metadata = await GetVideoMetadataAsync(track, cancellationToken);
            var title = metadata?["title"]?.ToString() ?? "audio";
            var artist = metadata?["artist"]?.ToString();
            var duration = metadata != null && int.TryParse(metadata["duration"]?.ToString(), out var seconds)
                ? seconds
                : (int?)null;

            var sentAudio = await _botService.Client.SendAudioAsync(chatId,
                new InputFileStream(audioStream, title + ".m4a"),
                cancellationToken: CancellationToken.None,
                duration: duration,
                title: title,
                disableNotification: true,
                performer: artist);
            await SaveFileIdAsync(track, sentAudio.Audio.FileId);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(exception, "Failed to send track {TrackUrl} to chat {ChatId}.", track, chatId);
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
        using var document = await JsonDocument.ParseAsync(output, cancellationToken: cancellationToken);
        var metadata = new Dictionary<string, object>();
        foreach (var name in new[] { "title", "artist", "duration" })
        {
            if (!document.RootElement.TryGetProperty(name, out var value))
                continue;

            metadata[name] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number when value.TryGetInt32(out var number) => number,
                _ => value.GetRawText()
            };
        }

        return metadata;
    }
}
