using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;

using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SentinelKnowledgebase.Application.DTOs.Capture;
using SentinelKnowledgebase.Application.DTOs.Integrations;
using SentinelKnowledgebase.Application.DTOs.Labels;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Domain.Enums;
using SentinelKnowledgebase.Infrastructure.Data;

namespace SentinelKnowledgebase.Application.Services.Telegram;

public sealed class TelegramIntegrationService : ITelegramIntegrationService
{
    private static readonly Regex UrlRegex = new(@"https?://\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly ApplicationDbContext _dbContext;
    private readonly ICaptureService _captureService;
    private readonly ICaptureProcessingAdminService _captureProcessingAdminService;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TelegramIntegrationOptions _options;
    private readonly ILogger<TelegramIntegrationService> _logger;

    public TelegramIntegrationService(
        ApplicationDbContext dbContext,
        ICaptureService captureService,
        ICaptureProcessingAdminService captureProcessingAdminService,
        IBackgroundJobClient backgroundJobClient,
        IHttpClientFactory httpClientFactory,
        IOptions<TelegramIntegrationOptions> options,
        ILogger<TelegramIntegrationService> logger)
    {
        _dbContext = dbContext;
        _captureService = captureService;
        _captureProcessingAdminService = captureProcessingAdminService;
        _backgroundJobClient = backgroundJobClient;
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<TelegramLinkStatusDto> GetStatusAsync(Guid ownerUserId)
    {
        var link = await _dbContext.TelegramChatLinks
            .Where(item => item.OwnerUserId == ownerUserId && item.UnlinkedAt == null)
            .OrderByDescending(item => item.LinkedAt)
            .FirstOrDefaultAsync();
        var pendingCode = await _dbContext.TelegramLinkCodes
            .Where(item => item.OwnerUserId == ownerUserId && item.ConsumedAt == null && item.ExpiresAt > DateTimeOffset.UtcNow)
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefaultAsync();

        return new TelegramLinkStatusDto
        {
            IsLinked = link != null,
            TelegramChatId = link?.TelegramChatId,
            ChatDisplayName = link?.ChatDisplayName,
            SenderDisplayName = link?.SenderDisplayName,
            LinkedAt = link?.LinkedAt,
            PendingCode = pendingCode == null ? null : new TelegramLinkCodeResponseDto
            {
                Code = pendingCode.Code,
                ExpiresAt = pendingCode.ExpiresAt
            }
        };
    }

    public async Task<TelegramLinkCodeResponseDto> IssueLinkCodeAsync(Guid ownerUserId)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await LockOwnerAsync(ownerUserId, CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        var activeCode = await _dbContext.TelegramLinkCodes
            .Where(item => item.OwnerUserId == ownerUserId && item.ConsumedAt == null && item.ExpiresAt > now)
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefaultAsync();
        if (activeCode != null)
        {
            await transaction.CommitAsync();
            return new TelegramLinkCodeResponseDto { Code = activeCode.Code, ExpiresAt = activeCode.ExpiresAt };
        }

        var expiredCodes = await _dbContext.TelegramLinkCodes
            .Where(item => item.OwnerUserId == ownerUserId && item.ConsumedAt == null)
            .ToListAsync();
        foreach (var expiredCode in expiredCodes)
        {
            expiredCode.ConsumedAt = now;
        }

        var code = $"SNT-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var expiresAt = now.AddMinutes(_options.LinkCodeTtlMinutes);
        _dbContext.TelegramLinkCodes.Add(new TelegramLinkCode
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerUserId,
            Code = code,
            CreatedAt = now,
            ExpiresAt = expiresAt
        });
        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();

        return new TelegramLinkCodeResponseDto { Code = code, ExpiresAt = expiresAt };
    }

    public async Task UnlinkAsync(Guid ownerUserId)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await LockOwnerAsync(ownerUserId, CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        var activeLinks = await _dbContext.TelegramChatLinks
            .Where(item => item.OwnerUserId == ownerUserId && item.UnlinkedAt == null)
            .ToListAsync();
        var pendingCodes = await _dbContext.TelegramLinkCodes
            .Where(item => item.OwnerUserId == ownerUserId && item.ConsumedAt == null)
            .ToListAsync();

        foreach (var link in activeLinks)
        {
            link.UnlinkedAt = now;
        }

        foreach (var pendingCode in pendingCodes)
        {
            pendingCode.ConsumedAt = now;
        }

        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task PollAndIngestAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BotToken))
        {
            return;
        }

        await EnsureIngestionStateAsync(cancellationToken);
        await EnqueuePendingCapturesAsync(cancellationToken);
        var lastProcessedUpdateId = await _dbContext.TelegramIngestionStates
            .AsNoTracking()
            .Where(item => item.Id == TelegramIngestionState.SingletonId)
            .Select(item => item.LastProcessedUpdateId)
            .SingleAsync(cancellationToken);

        var endpoint = $"https://api.telegram.org/bot{_options.BotToken}/getUpdates?offset={lastProcessedUpdateId + 1}&timeout={_options.PollTimeoutSeconds}&limit={_options.PollLimit}";
        var httpClient = _httpClientFactory.CreateClient(TelegramIntegrationOptions.HttpClientName);
        using var response = await httpClient.GetAsync(endpoint, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var updates = json.RootElement
            .GetProperty("result")
            .EnumerateArray()
            .OrderBy(update => update.GetProperty("update_id").GetInt64())
            .ToList();

        foreach (var update in updates)
        {
            await ProcessUpdateAsync(update, cancellationToken);
        }

        await EnqueuePendingCapturesAsync(cancellationToken);
    }

    private async Task ProcessUpdateAsync(JsonElement update, CancellationToken cancellationToken)
    {
        var updateId = update.GetProperty("update_id").GetInt64();
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            var state = await _dbContext.TelegramIngestionStates
                .FromSqlInterpolated($$"""
                    SELECT *
                    FROM "TelegramIngestionStates"
                    WHERE "Id" = {{TelegramIngestionState.SingletonId}}
                    FOR UPDATE
                    """)
                .SingleAsync(cancellationToken);

            if (updateId <= state.LastProcessedUpdateId)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            await ProcessUpdateContentAsync(update, updateId, cancellationToken);

            state.LastProcessedUpdateId = updateId;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _dbContext.ChangeTracker.Clear();
        }
    }

    private async Task ProcessUpdateContentAsync(JsonElement update, long updateId, CancellationToken cancellationToken)
    {
        if (!update.TryGetProperty("message", out var message))
        {
            return;
        }

        if (!message.TryGetProperty("chat", out var chat) || !chat.TryGetProperty("type", out var chatType) || chatType.GetString() != "private")
        {
            return;
        }

        var text = message.TryGetProperty("text", out var textNode) ? textNode.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var chatId = chat.GetProperty("id").GetInt64();
        var telegramUserId = message.TryGetProperty("from", out var fromNode) && fromNode.TryGetProperty("id", out var fromId)
            ? fromId.GetInt64()
            : 0;
        var messageId = message.GetProperty("message_id").GetInt64();

        if (await TryConsumeLinkCodeAsync(text.Trim(), chatId, telegramUserId, chat, fromNode: message.TryGetProperty("from", out var sender) ? sender : null, cancellationToken))
        {
            return;
        }

        var link = await _dbContext.TelegramChatLinks
            .Where(item => item.TelegramChatId == chatId && item.UnlinkedAt == null)
            .OrderByDescending(item => item.LinkedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (link == null)
        {
            return;
        }

        var alreadyIngested = await _dbContext.TelegramIngestedMessages.AnyAsync(
            item => item.TelegramUpdateId == updateId
                || item.TelegramChatId == chatId && item.TelegramMessageId == messageId,
            cancellationToken);
        if (alreadyIngested)
        {
            return;
        }

        var url = UrlRegex.Match(text).Value;
        var metadata = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["source"] = "telegram",
            ["importSource"] = "telegram_bot",
            ["telegramChatId"] = chatId,
            ["telegramUserId"] = telegramUserId,
            ["telegramMessageId"] = messageId,
            ["telegramUpdateId"] = updateId,
            ["receivedAt"] = DateTimeOffset.UtcNow,
            ["chatDisplayName"] = link.ChatDisplayName,
            ["senderDisplayName"] = link.SenderDisplayName
        });

        var request = new CaptureRequestDto
        {
            ContentType = ContentType.Note,
            RawContent = text.Length > _options.MaxRawContentLength ? text[.._options.MaxRawContentLength] : text,
            SourceUrl = string.IsNullOrWhiteSpace(url) ? string.Empty : url,
            Metadata = metadata,
            Tags = ["telegram"],
            Labels = [new LabelAssignmentDto { Category = "Source", Value = "Telegram" }]
        };

        var capture = await _captureService.CreateCaptureAsync(link.OwnerUserId, request);
        _dbContext.TelegramIngestedMessages.Add(new TelegramIngestedMessage
        {
            TelegramUpdateId = updateId,
            TelegramChatId = chatId,
            TelegramMessageId = messageId,
            OwnerUserId = link.OwnerUserId,
            CaptureId = capture.Id,
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private async Task EnsureIngestionStateAsync(CancellationToken cancellationToken)
    {
        await _dbContext.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO "TelegramIngestionStates" ("Id", "LastProcessedUpdateId", "UpdatedAt")
            VALUES ({{TelegramIngestionState.SingletonId}}, 0, CURRENT_TIMESTAMP)
            ON CONFLICT ("Id") DO NOTHING
            """, cancellationToken);
    }

    private async Task EnqueuePendingCapturesAsync(CancellationToken cancellationToken)
    {
        if (await _captureProcessingAdminService.IsPausedAsync())
        {
            return;
        }

        var pendingMessages = await _dbContext.TelegramIngestedMessages
            .Where(item => item.ProcessingEnqueuedAt == null)
            .OrderBy(item => item.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        foreach (var pendingMessage in pendingMessages)
        {
            var jobId = _backgroundJobClient.Enqueue<ICaptureService>(
                service => service.ProcessCaptureAsync(pendingMessage.CaptureId));
            pendingMessage.ProcessingJobId = jobId;
            pendingMessage.ProcessingEnqueuedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<bool> TryConsumeLinkCodeAsync(
        string incomingText,
        long chatId,
        long telegramUserId,
        JsonElement chat,
        JsonElement? fromNode,
        CancellationToken cancellationToken)
    {
        var code = incomingText.Trim().ToUpperInvariant();
        var candidate = await _dbContext.TelegramLinkCodes
            .AsNoTracking()
            .Where(item => item.Code == code && item.ConsumedAt == null && item.ExpiresAt > DateTimeOffset.UtcNow)
            .Select(item => new { item.OwnerUserId })
            .SingleOrDefaultAsync(cancellationToken);
        if (candidate == null)
        {
            return false;
        }

        await LockOwnerAsync(candidate.OwnerUserId, cancellationToken);

        var linkCode = await _dbContext.TelegramLinkCodes
            .Where(item => item.Code == code && item.ConsumedAt == null && item.ExpiresAt > DateTimeOffset.UtcNow)
            .SingleOrDefaultAsync(cancellationToken);
        if (linkCode == null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var existingLinks = await _dbContext.TelegramChatLinks
            .Where(item => item.UnlinkedAt == null
                && (item.OwnerUserId == linkCode.OwnerUserId || item.TelegramChatId == chatId))
            .ToListAsync(cancellationToken);
        foreach (var existingLink in existingLinks)
        {
            existingLink.UnlinkedAt = now;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        var chatTitle = chat.TryGetProperty("username", out var username)
            ? username.GetString()
            : chat.TryGetProperty("first_name", out var firstName) ? firstName.GetString() : null;
        var sender = fromNode?.TryGetProperty("username", out var senderUsername) == true
            ? senderUsername.GetString()
            : fromNode?.TryGetProperty("first_name", out var senderFirstName) == true ? senderFirstName.GetString() : null;

        _dbContext.TelegramChatLinks.Add(new TelegramChatLink
        {
            Id = Guid.NewGuid(),
            OwnerUserId = linkCode.OwnerUserId,
            TelegramChatId = chatId,
            TelegramUserId = telegramUserId,
            ChatDisplayName = chatTitle,
            SenderDisplayName = sender,
            LinkedAt = now
        });

        linkCode.ConsumedAt = now;
        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Linked telegram chat {ChatId} to user {OwnerUserId}", chatId, linkCode.OwnerUserId);

        return true;
    }

    private async Task LockOwnerAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await _dbContext.Users
            .FromSqlInterpolated($$"""
                SELECT *
                FROM "AspNetUsers"
                WHERE "Id" = {{ownerUserId}}
                FOR UPDATE
                """)
            .AsNoTracking()
            .SingleAsync(cancellationToken);
    }
}
