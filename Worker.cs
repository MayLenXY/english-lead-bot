using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace EnglishLeadBot;

public sealed class TelegramOptions
{
    public string TelegramBotToken { get; set; } = "";
    public string CalendlyUrl { get; set; } = "";
    public string ManagerChatId { get; set; } = "";
}

public sealed class Worker(
    IOptions<TelegramOptions> options,
    IDbContextFactory<LeadDbContext> dbContextFactory,
    ILeadAnalyzer leadAnalyzer,
    ILogger<Worker> logger) : BackgroundService
{
    private const int TelegramMessageLimit = 4096;

    private const string LeadPrompt = """
        {0}

        Расскажите, зачем вам английский, какой у вас примерно уровень и как вы занимались раньше.

        Например, хочу увереннее говорить в поездках, уровень примерно A2, раньше занимался на курсах.
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var db = await dbContextFactory.CreateDbContextAsync(stoppingToken))
            await DatabaseInitializer.InitializeAsync(db, stoppingToken);

        var token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? options.Value.TelegramBotToken;
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("TELEGRAM_BOT_TOKEN is not configured.");

        var bot = new TelegramBotClient(token);
        var me = await bot.GetMe(stoppingToken);
        logger.LogInformation("Telegram bot @{Username} started", me.Username);
        await bot.ReceiveAsync(HandleUpdateAsync, HandleErrorAsync,
            new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.MyChatMember] }, stoppingToken);
    }

    private async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken cancellationToken)
    {
        try
        {
            if (update.MyChatMember is { } membershipUpdate)
            {
                logger.LogInformation("Bot membership changed for chat {ChatId} ({ChatType})", membershipUpdate.Chat.Id, membershipUpdate.Chat.Type);
                return;
            }

            if (update.Message is not { } message || message.From is not { } telegramUser)
                return;

            if (message.Chat.Type != ChatType.Private)
                return;

            if (message.Text?.StartsWith("/start", StringComparison.OrdinalIgnoreCase) == true)
            {
                await StartConversationAsync(bot, message, telegramUser, cancellationToken);
                return;
            }

            if (message.Text?.StartsWith("/reset", StringComparison.OrdinalIgnoreCase) == true)
            {
                await ResetConversationAsync(telegramUser, cancellationToken);
                await bot.SendMessage(message.Chat.Id, "Заявка сброшена. Отправьте /start, чтобы начать заново.", cancellationToken: cancellationToken);
                return;
            }

            await HandleNonCommandMessageAsync(bot, message, telegramUser, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not process Telegram update {UpdateId}", update.Id);
        }
    }

    private async Task StartConversationAsync(ITelegramBotClient bot, Message message, User telegramUser, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(x => x.TelegramUserId == telegramUser.Id, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        if (user is null)
        {
            user = new LeadUser
            {
                TelegramUserId = telegramUser.Id,
                Username = telegramUser.Username,
                FirstName = telegramUser.FirstName,
                ConversationStage = ConversationStage.New,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Users.Add(user);
        }
        else
        {
            UpdateTelegramProfile(user, telegramUser, now);
        }

        if (user.ConversationStage != ConversationStage.Completed)
        {
            if (user.ConversationStage == ConversationStage.New)
                user.ConversationStage = ConversationStage.WaitingForLeadInfo;

            var prompt = user.ConversationStage == ConversationStage.WaitingForClarification
                ? GetClarification(user)
                : string.Format(LeadPrompt, GetGreeting(telegramUser));
            await db.SaveChangesAsync(cancellationToken);
            await bot.SendMessage(message.Chat.Id, prompt, cancellationToken: cancellationToken);
            return;
        }

        await db.SaveChangesAsync(cancellationToken);
        await SendCompletedConversationAsync(bot, message.Chat.Id, user, cancellationToken);
    }

    private async Task HandleNonCommandMessageAsync(ITelegramBotClient bot, Message message, User telegramUser, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(x => x.TelegramUserId == telegramUser.Id, cancellationToken);
        if (user is null || user.ConversationStage == ConversationStage.New)
        {
            await StartConversationAsync(bot, message, telegramUser, cancellationToken);
            return;
        }

        if (user.ConversationStage == ConversationStage.Completed)
            return;

        if (string.IsNullOrWhiteSpace(message.Text))
        {
            await bot.SendMessage(message.Chat.Id, "Пожалуйста, отправьте ответ текстом.", cancellationToken: cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var isClarification = user.ConversationStage == ConversationStage.WaitingForClarification;
        var answer = message.Text.Trim();
        user.RawText = isClarification ? $"{user.RawText}\n\n{answer}" : answer;
        var analysis = await leadAnalyzer.AnalyzeAsync(user.RawText, cancellationToken);
        user.StatedLevel = analysis.StatedLevel ?? (isClarification ? user.StatedLevel : null);
        user.EstimatedLevel = analysis.EstimatedLevel ?? (isClarification ? user.EstimatedLevel : null);
        user.Experience = analysis.Experience ?? (isClarification ? user.Experience : null);
        user.Goal = analysis.Goal ?? (isClarification ? user.Goal : null);
        user.Notes = analysis.Notes ?? (isClarification ? user.Notes : null);
        var needsClarification = !isClarification && analysis.MissingFields is { Count: > 0 } &&
            (string.IsNullOrWhiteSpace(user.Goal) || string.IsNullOrWhiteSpace(user.StatedLevel) ||
             string.IsNullOrWhiteSpace(user.Experience));
        user.ConversationStage = needsClarification ? ConversationStage.WaitingForClarification : ConversationStage.Completed;
        user.CalendlySent = false;
        UpdateTelegramProfile(user, telegramUser, now);
        await db.SaveChangesAsync(cancellationToken);

        if (needsClarification)
        {
            await bot.SendMessage(message.Chat.Id, GetClarification(user), cancellationToken: cancellationToken);
            return;
        }

        await SendCompletedConversationAsync(bot, message.Chat.Id, user, cancellationToken);
    }

    private async Task SendCompletedConversationAsync(ITelegramBotClient bot, long chatId, LeadUser user, CancellationToken cancellationToken)
    {
        var delivered = await NotifyManagerAsync(bot, user, cancellationToken);
        var response = delivered ? "Спасибо! Заявка передана преподавателю." : "Спасибо! Заявка сохранена.";
        var bookingUrl = !user.CalendlySent && Uri.TryCreate(options.Value.CalendlyUrl, UriKind.Absolute, out var url) &&
            (url.Scheme is "https" or "http") ? url : null;
        if (bookingUrl is not null)
            response += $"\n\nВыбрать время для знакомства можно по ссылке.\n{bookingUrl}";

        await bot.SendMessage(chatId, response, cancellationToken: cancellationToken);
        if (bookingUrl is null)
            return;

        user.CalendlySent = true;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.Users.Attach(user);
        db.Entry(user).Property(x => x.CalendlySent).IsModified = true;
        db.Entry(user).Property(x => x.UpdatedAt).IsModified = true;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ResetConversationAsync(User telegramUser, CancellationToken cancellationToken)
    {
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            var user = await db.Users.SingleOrDefaultAsync(x => x.TelegramUserId == telegramUser.Id, cancellationToken);
            if (user is not null)
            {
                user.RawText = null;
                user.StatedLevel = null;
                user.EstimatedLevel = null;
                user.Experience = null;
                user.Goal = null;
                user.Notes = null;
                user.CalendlySent = false;
                user.ManagerNotified = false;
                user.ConversationStage = ConversationStage.New;
                UpdateTelegramProfile(user, telegramUser, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        logger.LogInformation("Reset conversation for Telegram user {TelegramUserId}", telegramUser.Id);
    }

    private async Task<bool> NotifyManagerAsync(ITelegramBotClient bot, LeadUser user, CancellationToken cancellationToken)
    {
        if (user.ManagerNotified)
            return true;

        if (!long.TryParse(options.Value.ManagerChatId, out var managerChatId))
        {
            logger.LogWarning("MANAGER_CHAT_ID is not configured or invalid; manager notification was skipped");
            return false;
        }

        try
        {
            var contactUrl = string.IsNullOrWhiteSpace(user.Username)
                ? $"tg://user?id={user.TelegramUserId}"
                : $"https://t.me/{user.Username}";
            var contact = new InlineKeyboardMarkup(InlineKeyboardButton.WithUrl("Написать ученику", contactUrl));
            await bot.SendMessage(managerChatId, BuildManagerCard(user), replyMarkup: contact, cancellationToken: cancellationToken);
            user.ManagerNotified = true;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            db.Users.Attach(user);
            db.Entry(user).Property(x => x.ManagerNotified).IsModified = true;
            db.Entry(user).Property(x => x.UpdatedAt).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not notify manager about Telegram user {TelegramUserId}", user.TelegramUserId);
            return false;
        }
    }

    private static void UpdateTelegramProfile(LeadUser user, User telegramUser, DateTimeOffset now)
    {
        user.Username = telegramUser.Username;
        user.FirstName = telegramUser.FirstName;
        user.UpdatedAt = now;
    }

    private static string GetGreeting(User telegramUser) =>
        string.IsNullOrWhiteSpace(telegramUser.FirstName) ? "Здравствуйте!" : $"{telegramUser.FirstName}, здравствуйте!";

    private static string GetClarification(LeadUser user)
    {
        if (string.IsNullOrWhiteSpace(user.Goal))
            return "Для чего вам сейчас английский? Например, для работы, поездок или общения.";

        if (string.IsNullOrWhiteSpace(user.StatedLevel))
            return "Какой у вас примерно уровень? Если не знаете, так и напишите.";

        return "Вы уже занимались английским самостоятельно или с преподавателем? Если нет, так и напишите.";
    }

    private static string BuildManagerCard(LeadUser user)
    {
        var name = string.IsNullOrWhiteSpace(user.FirstName) ? "Ученик" : user.FirstName;
        var details = new List<string> { "Новая заявка на английский", "", name };
        if (!string.IsNullOrWhiteSpace(user.Goal))
            details.Add($"Цель — {user.Goal}");
        if (!string.IsNullOrWhiteSpace(user.StatedLevel))
            details.Add($"Уровень со слов ученика — {user.StatedLevel}");
        if (!string.IsNullOrWhiteSpace(user.Experience))
            details.Add($"Опыт — {user.Experience}");

        details.Add("");
        details.Add("Ответ ученика");
        details.Add(user.RawText ?? "");
        var card = string.Join('\n', details);

        if (card.Length <= TelegramMessageLimit)
            return card;

        var previewLength = TelegramMessageLimit - 1;
        if (char.IsHighSurrogate(card[previewLength - 1]))
            previewLength--;

        return card[..previewLength] + "…";
    }

    private Task HandleErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken cancellationToken)
    {
        logger.LogError(exception, "Telegram polling error");
        return Task.CompletedTask;
    }
}
