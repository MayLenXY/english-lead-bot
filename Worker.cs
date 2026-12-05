using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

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
        {0}, здравствуйте 🤍

        Подскажите, пожалуйста, какой у вас примерно уровень английского, был ли раньше опыт занятий с преподавателем или на курсах и какая сейчас основная цель в изучении языка?

        Если уровень точно не знаете — ничего страшного, можно просто описать, что уже получается и с чем возникают сложности.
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
                await ResetConversationAsync(bot, message, telegramUser, cancellationToken);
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

        if (user.ConversationStage is ConversationStage.New or ConversationStage.WaitingForLeadInfo)
        {
            user.ConversationStage = ConversationStage.WaitingForLeadInfo;
            user.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            await bot.SendMessage(message.Chat.Id, string.Format(LeadPrompt, GetFirstName(telegramUser)), cancellationToken: cancellationToken);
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

        if (user.ConversationStage != ConversationStage.WaitingForLeadInfo)
            return;

        if (string.IsNullOrWhiteSpace(message.Text))
        {
            await bot.SendMessage(message.Chat.Id, "Пожалуйста, расскажите о себе текстовым сообщением 🤍", cancellationToken: cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var analysis = await leadAnalyzer.AnalyzeAsync(message.Text.Trim(), cancellationToken);
        user.RawText = message.Text.Trim();
        user.StatedLevel = analysis.StatedLevel;
        user.EstimatedLevel = analysis.EstimatedLevel;
        user.Experience = analysis.Experience;
        user.Goal = analysis.Goal;
        user.Notes = analysis.Notes;
        user.ConversationStage = ConversationStage.Completed;
        user.CalendlySent = false;
        UpdateTelegramProfile(user, telegramUser, now);
        await db.SaveChangesAsync(cancellationToken);

        await SendCompletedConversationAsync(bot, message.Chat.Id, user, cancellationToken);
    }

    private async Task SendCompletedConversationAsync(ITelegramBotClient bot, long chatId, LeadUser user, CancellationToken cancellationToken)
    {
        if (user.CalendlySent)
        {
            await bot.SendMessage(chatId, "Ссылка на ознакомительный созвон уже была отправлена 🤍", cancellationToken: cancellationToken);
        }
        else if (Uri.TryCreate(options.Value.CalendlyUrl, UriKind.Absolute, out var calendlyUrl) &&
                 (calendlyUrl.Scheme == Uri.UriSchemeHttps || calendlyUrl.Scheme == Uri.UriSchemeHttp))
        {
            var response = $"""
                Спасибо 🤍 Думаю, лучше всего сначала коротко познакомиться с преподавателем, обсудить формат занятий и понять, подойдет ли он под ваши цели.

                Выбрать удобное время для созвона:
                {calendlyUrl}
                """;
            await bot.SendMessage(chatId, response, cancellationToken: cancellationToken);
            user.CalendlySent = true;
            user.UpdatedAt = DateTimeOffset.UtcNow;

            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            db.Users.Attach(user);
            db.Entry(user).Property(x => x.CalendlySent).IsModified = true;
            db.Entry(user).Property(x => x.UpdatedAt).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            logger.LogWarning("CALENDLY_URL is not configured or invalid; no booking link was sent for Telegram user {TelegramUserId}", user.TelegramUserId);
            await bot.SendMessage(chatId, "Спасибо, ваша заявка сохранена 🤍 Ссылка на созвон сейчас недоступна — преподаватель свяжется с вами.", cancellationToken: cancellationToken);
        }

        await NotifyManagerAsync(bot, user, cancellationToken);
    }

    private async Task ResetConversationAsync(ITelegramBotClient bot, Message message, User telegramUser, CancellationToken cancellationToken)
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

    private async Task NotifyManagerAsync(ITelegramBotClient bot, LeadUser user, CancellationToken cancellationToken)
    {
        if (user.ManagerNotified)
            return;

        if (!long.TryParse(options.Value.ManagerChatId, out var managerChatId))
        {
            logger.LogWarning("MANAGER_CHAT_ID is not configured or invalid; manager notification was skipped");
            return;
        }

        try
        {
            await bot.SendMessage(managerChatId, BuildManagerCard(user), cancellationToken: cancellationToken);
            user.ManagerNotified = true;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            db.Users.Attach(user);
            db.Entry(user).Property(x => x.ManagerNotified).IsModified = true;
            db.Entry(user).Property(x => x.UpdatedAt).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not notify manager about Telegram user {TelegramUserId}", user.TelegramUserId);
        }
    }

    private static void UpdateTelegramProfile(LeadUser user, User telegramUser, DateTimeOffset now)
    {
        user.Username = telegramUser.Username;
        user.FirstName = telegramUser.FirstName;
        user.UpdatedAt = now;
    }

    private static string GetFirstName(User telegramUser) =>
        string.IsNullOrWhiteSpace(telegramUser.FirstName) ? "Здравствуйте" : telegramUser.FirstName;

    private static string BuildManagerCard(LeadUser user)
    {
        var card = $"""
            Новый лид

            Имя: {user.FirstName}
            Telegram: {(string.IsNullOrWhiteSpace(user.Username) ? "—" : $"@{user.Username}")}

            Calendly отправлен: {(user.CalendlySent ? "да" : "нет")}
            Заявленный уровень: {user.StatedLevel ?? "—"}
            Предварительная оценка: {user.EstimatedLevel ?? "—"}
            Опыт: {user.Experience ?? "—"}
            Цель: {user.Goal ?? "—"}
            Дополнительно: {user.Notes ?? "—"}

            Ответ пользователя:
            {user.RawText}
            """;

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
