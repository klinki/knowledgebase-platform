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
        issuedCode!.Code.Should().MatchRegex("^SNT-[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$");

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
        var updateId = _fixture.ReserveTelegramUpdateIds(2);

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

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{updateId}},
              "message": {
                "message_id": 41,
                "text": "{{issuedCode!.Code}}",
                "chat": { "id": 700100, "type": "private" },
                "from": { "id": 800100 }
              }
            },
            {
              "update_id": {{updateId + 1}},
              "message": {
                "message_id": 42,
                "text": "must not be captured after unlink",
                "chat": { "id": 700100, "type": "private" },
                "from": { "id": 800100 }
              }
            }
          ]
        }
        """);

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
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(0);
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

    [Fact]
    public async Task Polling_ExpiredAndInvalidLinkCodes_DoNotBindChats()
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

        await _fixture.ExecuteDbContextAsync(async dbContext =>
        {
            var linkCode = await dbContext.TelegramLinkCodes.SingleAsync(
                item => item.OwnerUserId == memberUserId && item.ConsumedAt == null);
            linkCode.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        });

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 51,
                "text": "{{issuedCode!.Code}}",
                "chat": { "id": 710100, "type": "private" },
                "from": { "id": 810100 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 52,
                "text": "SNT-INVALID",
                "chat": { "id": 710101, "type": "private" },
                "from": { "id": 810101 }
              }
            }
          ]
        }
        """);

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.TelegramChatLinks.CountAsync(
            item => item.OwnerUserId == memberUserId && item.UnlinkedAt == null)).Should().Be(0);
    }

    [Fact]
    public async Task Polling_SameLinkCodeSentFromTwoChats_BindsOnlyFirstChat()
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
                "message_id": 61,
                "text": "{{issuedCode!.Code}}",
                "chat": { "id": 720100, "type": "private" },
                "from": { "id": 820100 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 62,
                "text": "{{issuedCode.Code}}",
                "chat": { "id": 720101, "type": "private" },
                "from": { "id": 820101 }
              }
            }
          ]
        }
        """);

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var activeLink = await dbContext.TelegramChatLinks.SingleAsync(
            item => item.OwnerUserId == memberUserId && item.UnlinkedAt == null);
        activeLink.TelegramChatId.Should().Be(720100);
        (await dbContext.TelegramLinkCodes.CountAsync(
            item => item.OwnerUserId == memberUserId && item.ConsumedAt == null)).Should().Be(0);
    }

    [Fact]
    public async Task Polling_UnsupportedUpdates_IgnoresEverythingExceptPrivateText()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var firstUpdateId = _fixture.ReserveTelegramUpdateIds(4);
        await AddActiveLinkAsync(memberUserId, 730100, 830100);

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 71,
                "text": "group text must be ignored",
                "chat": { "id": 730100, "type": "group" },
                "from": { "id": 830100 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 72,
                "photo": [{ "file_id": "photo" }],
                "chat": { "id": 730100, "type": "private" },
                "from": { "id": 830100 }
              }
            },
            {
              "update_id": {{firstUpdateId + 2}},
              "inline_query": { "id": "inline", "query": "unsupported" }
            },
            {
              "update_id": {{firstUpdateId + 3}},
              "message": {
                "message_id": 73,
                "text": "accepted private telegram text",
                "chat": { "id": 730100, "type": "private" },
                "from": { "id": 830100 }
              }
            }
          ]
        }
        """);

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var captures = await dbContext.RawCaptures
            .Where(item => item.OwnerUserId == memberUserId)
            .ToListAsync();
        captures.Should().ContainSingle();
        captures[0].RawContent.Should().Be("accepted private telegram text");
    }

    [Fact]
    public async Task Polling_UnlinkedPrivateChat_DoesNotCreateCapture()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();
        var updateId = _fixture.ReserveTelegramUpdateIds(1);

        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            updateId,
            messageId: 81,
            chatId: 740100,
            userId: 840100,
            text: "unlinked telegram text must be ignored"));

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.AnyAsync(
            item => item.RawContent == "unlinked telegram text must be ignored")).Should().BeFalse();
    }

    [Fact]
    public async Task Polling_SeparateLinkedChats_PreservesMultiUserIsolation()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var firstMember = await _fixture.CreateMemberClientAsync();
        using var firstClient = firstMember.Client;
        var firstUserId = await _fixture.GetUserIdByEmailAsync(firstMember.Email);
        var secondMember = await _fixture.CreateMemberClientAsync();
        using var secondClient = secondMember.Client;
        var secondUserId = await _fixture.GetUserIdByEmailAsync(secondMember.Email);
        var firstUpdateId = _fixture.ReserveTelegramUpdateIds(2);

        await AddActiveLinkAsync(firstUserId, 750100, 850100);
        await AddActiveLinkAsync(secondUserId, 750200, 850200);

        fakeTelegramApi.EnqueueGetUpdatesResponse($$"""
        {
          "ok": true,
          "result": [
            {
              "update_id": {{firstUpdateId}},
              "message": {
                "message_id": 91,
                "text": "first isolated telegram capture",
                "chat": { "id": 750100, "type": "private" },
                "from": { "id": 850100 }
              }
            },
            {
              "update_id": {{firstUpdateId + 1}},
              "message": {
                "message_id": 92,
                "text": "second isolated telegram capture",
                "chat": { "id": 750200, "type": "private" },
                "from": { "id": 850200 }
              }
            }
          ]
        }
        """);

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var firstCapture = await dbContext.RawCaptures.SingleAsync(item => item.OwnerUserId == firstUserId);
        var secondCapture = await dbContext.RawCaptures.SingleAsync(item => item.OwnerUserId == secondUserId);
        firstCapture.RawContent.Should().Be("first isolated telegram capture");
        secondCapture.RawContent.Should().Be("second isolated telegram capture");
    }

    [Fact]
    public async Task Polling_AfterCommittedUpdate_RequestsNextCursorOffset()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(1);
        await AddActiveLinkAsync(memberUserId, 760100, 860100);

        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(
            updateId,
            messageId: 101,
            chatId: 760100,
            userId: 860100,
            text: "cursor checkpoint telegram capture"));
        fakeTelegramApi.EnqueueGetUpdatesResponse("{\"ok\":true,\"result\":[]}");

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await service.PollAndIngestAsync(CancellationToken.None);
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        var requestedUris = fakeTelegramApi.GetRequestedUris();
        requestedUris.Should().HaveCount(2);
        requestedUris[1].Query.Should().Contain($"offset={updateId + 1}");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData(8, true)]
    public async Task Polling_LowerUpdateId_RebasesOnlyAfterTelegramIdleWindow(int idleDays, bool isStale)
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();
        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var ownerUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(2);
        var chatId = updateId + 100000;
        await AddActiveLinkAsync(ownerUserId, chatId, chatId);
        await _fixture.ExecuteDbContextAsync(async dbContext =>
        {
            var state = await dbContext.TelegramIngestionStates.FindAsync(TelegramIngestionState.SingletonId);
            if (state == null)
            {
                state = new TelegramIngestionState { Id = TelegramIngestionState.SingletonId };
                dbContext.TelegramIngestionStates.Add(state);
            }

            state.LastProcessedUpdateId = updateId + 1;
            state.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-idleDays);
        });
        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(updateId, 121, chatId, chatId, "new sequence"));

        using (var scope = _fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>()
                .PollAndIngestAsync(CancellationToken.None);
        }

        var initialQuery = fakeTelegramApi.GetRequestedUris().Single().Query;
        if (isStale)
        {
            initialQuery.Should().NotContain("offset=");
        }
        else
        {
            initialQuery.Should().Contain($"offset={updateId + 2}");
        }

        // Replay in a fresh service scope, then ensure subsequent polling uses the recovered checkpoint.
        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(updateId, 121, chatId, chatId, "new sequence"));
        using (var scope = _fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>()
                .PollAndIngestAsync(CancellationToken.None);
        }

        var resumedQuery = fakeTelegramApi.GetRequestedUris()[1].Query;
        resumedQuery.Should().Contain($"offset={(isStale ? updateId + 1 : updateId + 2)}");

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == ownerUserId)).Should().Be(isStale ? 1 : 0);
        var currentState = await dbContext.TelegramIngestionStates.SingleAsync();
        currentState.LastProcessedUpdateId.Should().Be(isStale ? updateId : updateId + 1);
    }

    [Fact]
    public async Task Polling_ReusedUpdateIdAfterSequenceRestart_IngestsNewMessage()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();
        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var ownerUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(1);
        var chatId = updateId + 100000;
        await AddActiveLinkAsync(ownerUserId, chatId, chatId);
        await SetIngestionStateAsync(updateId - 1, DateTimeOffset.UtcNow);
        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(updateId, 301, chatId, chatId, "before restart"));
        await PollOnceAsync();

        // After a week of inactivity Telegram picks a new sequence, which can repeat an already stored update id.
        await SetIngestionStateAsync(updateId, DateTimeOffset.UtcNow.AddDays(-8));
        fakeTelegramApi.EnqueueGetUpdatesResponse(CreateMessageUpdate(updateId, 302, chatId, chatId, "after restart"));
        await PollOnceAsync();

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == ownerUserId)).Should().Be(2);
        (await dbContext.TelegramIngestedMessages.CountAsync(item => item.TelegramChatId == chatId && item.TelegramUpdateId == updateId))
            .Should().Be(2);
    }

    private async Task SetIngestionStateAsync(long lastProcessedUpdateId, DateTimeOffset updatedAt)
    {
        await _fixture.ExecuteDbContextAsync(async dbContext =>
        {
            var state = await dbContext.TelegramIngestionStates.FindAsync(TelegramIngestionState.SingletonId);
            if (state == null)
            {
                state = new TelegramIngestionState { Id = TelegramIngestionState.SingletonId };
                dbContext.TelegramIngestionStates.Add(state);
            }

            state.LastProcessedUpdateId = lastProcessedUpdateId;
            state.UpdatedAt = updatedAt;
        });
    }

    private async Task PollOnceAsync()
    {
        using var scope = _fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>()
            .PollAndIngestAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Polling_TransientTelegramApiFailure_RetriesWithoutDuplicateCapture()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        var member = await _fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var memberUserId = await _fixture.GetUserIdByEmailAsync(member.Email);
        var updateId = _fixture.ReserveTelegramUpdateIds(1);
        await AddActiveLinkAsync(memberUserId, 770100, 870100);
        var successfulPayload = CreateMessageUpdate(
            updateId,
            messageId: 111,
            chatId: 770100,
            userId: 870100,
            text: "telegram capture after transient failure");

        fakeTelegramApi.EnqueueGetUpdatesResponse(
            "{\"ok\":false}",
            HttpStatusCode.BadGateway);
        fakeTelegramApi.EnqueueGetUpdatesResponse(successfulPayload);
        fakeTelegramApi.EnqueueGetUpdatesResponse(successfulPayload);

        using (var pollScope = _fixture.CreateScope())
        {
            var service = pollScope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>();
            await Assert.ThrowsAsync<HttpRequestException>(() => service.PollAndIngestAsync(CancellationToken.None));
            await service.PollAndIngestAsync(CancellationToken.None);
            await service.PollAndIngestAsync(CancellationToken.None);
        }

        using var assertScope = _fixture.CreateScope();
        var dbContext = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await dbContext.RawCaptures.CountAsync(item => item.OwnerUserId == memberUserId)).Should().Be(1);
        (await dbContext.TelegramIngestedMessages.CountAsync(
            item => item.OwnerUserId == memberUserId)).Should().Be(1);
    }

    [Fact]
    public async Task Polling_Request_ExplicitlySubscribesToMessageUpdates()
    {
        var fakeTelegramApi = _fixture.GetFakeTelegramApi();
        fakeTelegramApi.Reset();

        using (var scope = _fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITelegramIntegrationService>()
                .PollAndIngestAsync(CancellationToken.None);
        }

        var query = Uri.UnescapeDataString(fakeTelegramApi.GetRequestedUris().Single().Query);
        query.Should().Contain("allowed_updates=[\"message\"]");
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
