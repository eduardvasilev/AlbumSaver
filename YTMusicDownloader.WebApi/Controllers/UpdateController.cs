using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Telegram.Bot;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using YTMusicDownloader.WebApi.Services;

namespace YTMusicDownloader.WebApi.Controllers
{
    [Route("api/[controller]")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class UpdateController : Controller
    {
        private readonly IBotService _botService;

        public UpdateController(IBotService botService)
        {
            _botService = botService;
        }


        [HttpPost()]
        public async Task<IActionResult> Post([FromBody] object request, CancellationToken cancellationToken)
        {

            Update? update;
            try
            {
                update = JsonConvert.DeserializeObject<Update>(request.ToString());

            }
            catch (Exception)
            {
                return Ok();
            }

            if (update is { PreCheckoutQuery: { } })
            {
                var preCheckoutQuery = update.PreCheckoutQuery;
                await _botService.Client.AnswerPreCheckoutQueryAsync(
                    preCheckoutQueryId: preCheckoutQuery.Id, cancellationToken: cancellationToken);
                await _botService.Client.SendTextMessageAsync(-911492578, $"Donate from @{preCheckoutQuery.From.Username}: \n\r{preCheckoutQuery.TotalAmount} {preCheckoutQuery.Currency}", cancellationToken: cancellationToken);
                return Ok();
            }

            const long feedbackChatId = -911492578;
            const string feedbackText = "Please describe your idea or issue.";
            const string feedbackUserIdPrefix = "Feedback user id: ";
            var message = update?.Message ?? update?.ChannelPost;
            var inputText = message?.Text ?? update?.CallbackQuery?.Data;

            if (message?.Chat.Id == feedbackChatId && message.ReplyToMessage?.Text is { } repliedFeedback &&
                message.Text != null && repliedFeedback.StartsWith(feedbackUserIdPrefix, StringComparison.Ordinal))
            {
                var userIdLine = repliedFeedback.Split('\n')[0][feedbackUserIdPrefix.Length..].Trim();
                if (long.TryParse(userIdLine, out var userId))
                {
                    await _botService.Client.SendTextMessageAsync(new ChatId(userId), message.Text, cancellationToken: cancellationToken);
                }

                return Ok();
            }

            if (inputText?.StartsWith("/feedback") == true)
            {
                await _botService.Client.SendTextMessageAsync(message?.Chat.Id ?? update.CallbackQuery.Message.Chat.Id, feedbackText, replyMarkup:
                    new ForceReplyMarkup(), cancellationToken: cancellationToken);
                return Ok();
            }

            if (message?.ReplyToMessage?.Text == feedbackText && message.Text != null)
            {
                await _botService.Client.SendTextMessageAsync(feedbackChatId,
                    $"{feedbackUserIdPrefix}{message.Chat.Id}\nFeedback from @{message.Chat.Username}: \n\r{message.Text}", cancellationToken: cancellationToken);
                return Ok();
            }


            //call and forget
            return Ok();
        }


    }
}
