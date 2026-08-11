using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using SentinelKnowledgebase.Application.DTOs.Integrations;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Data;

using Xunit;

namespace SentinelKnowledgebase.IntegrationTests;

[Collection("IntegrationTests")]
public class TelegramIntegrationsControllerTests
{
    private readonly IntegrationTestFixture _fixture;

    public TelegramIntegrationsControllerTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task StatusAndLinkCodeEndpoints_ShouldReturnPendingCode()
    {
        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;

        var initialStatusResponse = await client.GetAsync("/api/v1/integrations/telegram/status");
        initialStatusResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var initialStatus = await initialStatusResponse.Content.ReadFromJsonAsync<TelegramLinkStatusDto>();
        initialStatus.Should().NotBeNull();
        initialStatus!.IsLinked.Should().BeFalse();
        initialStatus.PendingCode.Should().BeNull();

        var codeResponse = await client.PostAsync("/api/v1/integrations/telegram/link-code", null);
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var issuedCode = await codeResponse.Content.ReadFromJsonAsync<TelegramLinkCodeResponseDto>();
        issuedCode.Should().NotBeNull();
        issuedCode!.Code.Should().StartWith("SNT-");

        var statusAfterIssueResponse = await client.GetAsync("/api/v1/integrations/telegram/status");
        statusAfterIssueResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var statusAfterIssue = await statusAfterIssueResponse.Content.ReadFromJsonAsync<TelegramLinkStatusDto>();
        statusAfterIssue.Should().NotBeNull();
        statusAfterIssue!.PendingCode.Should().NotBeNull();
        statusAfterIssue.PendingCode!.Code.Should().Be(issuedCode.Code);
    }

    [Fact]
    public async Task LinkCodeEndpoint_ConcurrentRequests_ReturnsSingleActiveCode()
    {
        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);

        var responses = await Task.WhenAll(
            client.PostAsync("/api/v1/integrations/telegram/link-code", null),
            client.PostAsync("/api/v1/integrations/telegram/link-code", null));

        responses.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.OK);
        var issuedCodes = await Task.WhenAll(
            responses.Select(response => response.Content.ReadFromJsonAsync<TelegramLinkCodeResponseDto>()));
        issuedCodes.Should().OnlyContain(code => code != null);
        issuedCodes.Select(code => code!.Code).Distinct().Should().ContainSingle();

        using var scope = _fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.TelegramLinkCodes.CountAsync(
            item => item.OwnerUserId == memberUserId && item.ConsumedAt == null)).Should().Be(1);
    }

    [Fact]
    public async Task Polling_ShouldConsumeLinkCode_AndCreateCaptureForLinkedChat()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var firstUpdateId = _fixture.ReserveTelegramUpdateIds(2);

        var codeResponse = await client.PostAsync("/api/v1/integrations/telegram/link-code", null);
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var issuedCode = await codeResponse.Content.ReadFromJsonAsync<TelegramLinkCodeResponseDto>();
        issuedCode.Should().NotBeNull();

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 11,
                "text": "{{issuedCode!.Code}}",
                "chat": { "id": 555001, "type": "private", "username": "member_chat" },
                "from": { "id": 987001, "username": "member_sender" }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 12,
                "text": "hello from telegram https://example.com/telegram-link",
                "chat": { "id": 555001, "type": "private", "username": "member_chat" },
                "from": { "id": 987001, "username": "member_sender" }
              }
            }
          ]
        }
        """);

        using (var scope = _fixture.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var link = await dbContext.TelegramChatLinks
            .Where(item => item.OwnerUserId == memberUserId && item.UnlinkedAt == null)
            .SingleOrDefaultAsync();
        link.Should().NotBeNull();
        link!.TelegramChatId.Should().Be(555001);

        var capture = await dbContext.RawCaptures
            .Where(item => item.OwnerUserId == memberUserId)
            .SingleOrDefaultAsync();
        capture.Should().NotBeNull();
        capture!.SourceUrl.Should().Be("https://example.com/telegram-link");
        capture.RawContent.Should().Contain("hello from telegram");

        capture.Metadata.Should().NotBeNullOrWhiteSpace();
        using var metadata = JsonDocument.Parse(capture.Metadata!);
        metadata.RootElement.GetProperty("source").GetString().Should().Be("telegram");
        metadata.RootElement.GetProperty("importSource").GetString().Should().Be("telegram_bot");
        metadata.RootElement.GetProperty("telegramChatId").GetInt64().Should().Be(555001);
        metadata.RootElement.GetProperty("telegramUpdateId").GetInt64().Should().Be(firstUpdateId + 1);
    }

    [Fact]
    public async Task Polling_ReplayedMessageWithNewUpdateId_DoesNotCreateDuplicateCapture()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var firstUpdateId = _fixture.ReserveTelegramUpdateIds(2);

        await AddActiveLinkAsync(memberUserId, 555101, 987101);

        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            firstUpdateId,
            messageId: 21,
            chatId: 555101,
            userId: 987101,
            text: "idempotent telegram message"));
        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            firstUpdateId + 1,
            messageId: 21,
            chatId: 555101,
            userId: 987101,
            text: "idempotent telegram message"));

        using (var scope = _fixture.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(1);
        (await dbContext.TelegramIngestedMessages.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(1);

        var state = await dbContext.TelegramIngestionStates.SingleAsync();
        state.LastProcessedUpdateId.Should().Be(firstUpdateId + 1);
    }

    [Fact]
    public async Task Polling_LaterUpdateFails_CommitsEarlierUpdateWithoutDuplicateOnRetry()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var firstUpdateId = _fixture.ReserveTelegramUpdateIds(2);

        await AddActiveLinkAsync(memberUserId, 555201, 987201);

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 31,
                "text": "first committed telegram message",
                "chat": { "id": 555201, "type": "private" },
                "from": { "id": 987201 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "text": "temporarily malformed telegram message",
                "chat": { "id": 555201, "type": "private" },
                "from": { "id": 987201 }
              }
            }
          ]
        }
        """);
        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 31,
                "text": "first committed telegram message",
                "chat": { "id": 555201, "type": "private" },
                "from": { "id": 987201 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 32,
                "text": "recovered telegram message",
                "chat": { "id": 555201, "type": "private" },
                "from": { "id": 987201 }
              }
            }
          ]
        }
        """);

        using (var scope = _fixture.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await Assert.ThrowsAsync<KeyNotFoundException>(() => service.PollAndIngestAsync(CancellationToken.None));
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(2);
        (await dbContext.TelegramIngestedMessages.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(2);

        var state = await dbContext.TelegramIngestionStates.SingleAsync();
        state.LastProcessedUpdateId.Should().Be(firstUpdateId + 1);
    }

    [Fact]
    public async Task UnlinkEndpoint_ShouldDeactivateActiveLink()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(1);

        var codeResponse = await client.PostAsync("/api/v1/integrations/telegram/link-code", null);
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var issuedCode = await codeResponse.Content.ReadFromJsonAsync<TelegramLinkCodeResponseDto>();
        issuedCode.Should().NotBeNull();

        await _fixture.ExecuteDbContextAsync(dbContext =>
        {
            dbContext.TelegramChatLinks.Add(new TelegramChatLink
            {
                Id = Guid.NewGuid(),
                OwnerUserId = memberUserId,
                TelegramChatId = 700100,
                TelegramUserId = 800100,
                ChatDisplayName = "to-unlink",
                SenderDisplayName = "sender",
                LinkedAt = DateTimeOffset.UtcNow
            });

            return Task.CompletedTask;
        });

        var unlinkResponse = await client.DeleteAsync("/api/v1/integrations/telegram/link");
        unlinkResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            updateId,
            messageId: 41,
            chatId: 700100,
            userId: 800100,
            text: issuedCode!.Code));

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var scope = _fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var activeLink = await dbContext.TelegramChatLinks
            .Where(item => item.OwnerUserId == memberUserId && item.UnlinkedAt == null)
            .SingleOrDefaultAsync();
        activeLink.Should().BeNull();
        (await dbContext.TelegramLinkCodes.CountAsync(
            item => item.OwnerUserId == memberUserId && item.ConsumedAt == null)).Should().Be(0);
    }

    [Fact]
    public async Task Polling_LinkCodeForAnotherOwner_TransfersActiveChatOwnership()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var firstMember = await _fixture.CreateMemberClientAsync();
        using var firstClient = firstMember.Client;
        var firstUserId = await _fixture.GetUserIdByEmailAsync(firstMember.Email);
        var secondMember = await _fixture.CreateMemberClientAsync();
        using var secondClient = secondMember.Client;
        var secondUserId = await _fixture.GetUserIdByEmailAsync(secondMember.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(1);

        await AddActiveLinkAsync(firstUserId, 700200, 800200);

        var codeResponse = await secondClient.PostAsync("/api/v1/integrations/telegram/link-code", null);
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var issuedCode = await codeResponse.Content.ReadFromJsonAsync<TelegramLinkCodeResponseDto>();
        issuedCode.Should().NotBeNull();

        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            updateId,
            messageId: 42,
            chatId: 700200,
            userId: 800200,
            text: issuedCode!.Code));

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.TelegramChatLinks.CountAsync(
            item => item.OwnerUserId == firstUserId && item.UnlinkedAt == null)).Should().Be(0);

        var transferredLink = await dbContext.TelegramChatLinks.SingleAsync(
            item => item.OwnerUserId == secondUserId && item.UnlinkedAt == null);
        transferredLink.TelegramChatId.Should().Be(700200);
    }

    private async Task AddActiveLinkAsync(Guid ownerUserId, long chatId, long userId)
    {
        await _fixture.ExecuteDbContextAsync(dbContext =>
        {
            dbContext.TelegramChatLinks.Add(new TelegramChatLink
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerUserId,
                TelegramChatId = chatId,
                TelegramUserId = userId,
                LinkedAt = DateTimeOffset.UtcNow
            });

            return Task.CompletedTask;
        });
    }

    private static string CreateMessageUpdate(long updateId, long messageId, long chatId, long userId, string text)
    {
        return $$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{updateId}},
              "message": {
                "message_id": {{messageId}},
                "text": "{{text}}",
                "chat": { "id": {{chatId}}, "type": "private" },
                "from": { "id": {{userId}} }
              }
            }
          ]
        }
        """;
    }
}
