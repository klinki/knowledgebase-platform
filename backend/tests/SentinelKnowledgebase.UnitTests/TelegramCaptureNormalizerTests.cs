using System.Text.Json;

using AwesomeAssertions;

using SentinelKnowledgebase.Application.Services.Telegram;
using SentinelKnowledgebase.Application.Validators;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Domain.Enums;

using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class TelegramCaptureNormalizerTests
{
    [Theory]
    [InlineData("url", "https://example.com/resource!")]
    [InlineData("text_link", "https://example.com/search?q=what?")]
    [InlineData("text_link", "https://example.com/resource)")]
    public void Normalize_AuthoritativeUrlEntity_PreservesExactTarget(string entityType, string url)
    {
        var text = entityType == "url" ? url : "read here";
        var message = CreateMessage(text, entities:
        [
            new Dictionary<string, object?>
            {
                ["type"] = entityType,
                ["offset"] = 0,
                ["length"] = text.Length,
                ["url"] = url
            }
        ]);

        var request = TelegramCaptureNormalizer.Normalize(message, 110, 210, 310, 410, CreateLink(), 8000);

        request.SourceUrl.Should().Be(url);
    }

    [Theory]
    [InlineData("example.com/path", "https://example.com/path")]
    [InlineData("www.example.com/path?q=what?", "https://www.example.com/path?q=what?")]
    [InlineData("example.com:8080/path", "https://example.com:8080/path")]
    [InlineData("ftp://example.com/file", "")]
    [InlineData("javascript:alert(1)", "")]
    public void Normalize_EntityUrl_UsesAnAbsoluteHttpTargetOrEmpty(string url, string expected)
    {
        var message = CreateMessage(url, entities:
        [
            new Dictionary<string, object?> { ["type"] = "url", ["offset"] = 0, ["length"] = url.Length }
        ]);

        var request = TelegramCaptureNormalizer.Normalize(message, 111, 211, 311, 411, CreateLink(), 8000);

        request.SourceUrl.Should().Be(expected);
        new CaptureRequestValidator().Validate(request).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Normalize_InvalidTextLinkRange_IgnoresItsTarget()
    {
        var message = CreateMessage("text", entities:
        [
            new Dictionary<string, object?>
            {
                ["type"] = "text_link", ["offset"] = 5, ["length"] = 4, ["url"] = "https://example.com/invalid"
            }
        ]);

        var request = TelegramCaptureNormalizer.Normalize(message, 112, 212, 312, 412, CreateLink(), 8000);

        request.SourceUrl.Should().BeEmpty();
    }

    [Fact]
    public void Normalize_UrlEntityAndTelegramTimestamp_MapsCaptureContract()
    {
        const string url = "https://example.com/telegram-path";
        var text = $"😀 Read {url}.";
        var message = CreateMessage(
            text,
            entities:
            [
                new Dictionary<string, object?>
                {
                    ["type"] = "url",
                    ["offset"] = text.IndexOf(url, StringComparison.Ordinal),
                    ["length"] = url.Length
                }
            ],
            date: 1710000000,
            chatFirstName: "Ada",
            chatLastName: "Lovelace",
            chatUsername: "ada",
            senderFirstName: "Grace",
            senderLastName: "Hopper",
            senderUsername: "grace");
        var link = CreateLink();

        var request = TelegramCaptureNormalizer.Normalize(
            message,
            updateId: 101,
            chatId: 201,
            telegramUserId: 301,
            messageId: 401,
            link,
            maxRawContentLength: 8000);

        request.ContentType.Should().Be(ContentType.Note);
        request.RawContent.Should().Be(text);
        request.SourceUrl.Should().Be(url);
        request.Tags.Should().ContainSingle().Which.Should().Be("telegram");
        request.Labels.Should().ContainSingle();
        request.Labels![0].Category.Should().Be("Source");
        request.Labels[0].Value.Should().Be("Telegram");

        using var metadata = JsonDocument.Parse(request.Metadata!);
        metadata.RootElement.GetProperty("telegramUpdateId").GetInt64().Should().Be(101);
        metadata.RootElement.GetProperty("telegramChatId").GetInt64().Should().Be(201);
        metadata.RootElement.GetProperty("receivedAt").GetDateTimeOffset()
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1710000000));
        metadata.RootElement.GetProperty("chatDisplayName").GetString().Should().Be("Ada Lovelace (@ada)");
        metadata.RootElement.GetProperty("senderDisplayName").GetString().Should().Be("Grace Hopper (@grace)");
    }

    [Fact]
    public void Normalize_TextLinkEntity_UsesEntityTarget()
    {
        const string targetUrl = "https://example.com/hidden-target";
        const string text = "Read this article";
        var message = CreateMessage(
            text,
            entities:
            [
                new Dictionary<string, object?>
                {
                    ["type"] = "text_link",
                    ["offset"] = 5,
                    ["length"] = 4,
                    ["url"] = targetUrl
                }
            ]);

        var request = TelegramCaptureNormalizer.Normalize(
            message,
            updateId: 102,
            chatId: 202,
            telegramUserId: 302,
            messageId: 402,
            CreateLink(),
            maxRawContentLength: 8000);

        request.SourceUrl.Should().Be(targetUrl);
    }

    [Fact]
    public void Normalize_PlainUrlBeforeTextLinkEntity_UsesFirstUrlByTextPosition()
    {
        const string firstUrl = "https://example.com/first";
        const string linkedUrl = "https://example.com/later-target";
        var text = $"{firstUrl} then linked text";
        var message = CreateMessage(
            text,
            entities:
            [
                new Dictionary<string, object?>
                {
                    ["type"] = "text_link",
                    ["offset"] = text.IndexOf("linked", StringComparison.Ordinal),
                    ["length"] = "linked".Length,
                    ["url"] = linkedUrl
                }
            ]);

        var request = TelegramCaptureNormalizer.Normalize(
            message,
            updateId: 105,
            chatId: 205,
            telegramUserId: 305,
            messageId: 405,
            CreateLink(),
            maxRawContentLength: 8000);

        request.SourceUrl.Should().Be(firstUrl);
    }

    [Fact]
    public void Normalize_PlainUrlWithTrailingPunctuation_RemovesOnlyUnmatchedDelimiters()
    {
        const string expectedUrl = "https://example.com/a_(b)";
        var message = CreateMessage($"Keep balanced URL {expectedUrl}).");

        var request = TelegramCaptureNormalizer.Normalize(
            message,
            updateId: 103,
            chatId: 203,
            telegramUserId: 303,
            messageId: 403,
            CreateLink(),
            maxRawContentLength: 8000);

        request.SourceUrl.Should().Be(expectedUrl);
    }

    [Fact]
    public void Normalize_OversizedEntityUrlAndContent_ProducesValidBoundedCapture()
    {
        var oversizedUrl = $"https://example.com/{new string('x', TelegramCaptureNormalizer.MaxSourceUrlLength)}";
        var message = CreateMessage(
            new string('a', 40),
            entities:
            [
                new Dictionary<string, object?>
                {
                    ["type"] = "text_link",
                    ["offset"] = 0,
                    ["length"] = 5,
                    ["url"] = oversizedUrl
                }
            ]);

        var request = TelegramCaptureNormalizer.Normalize(
            message,
            updateId: 104,
            chatId: 204,
            telegramUserId: 304,
            messageId: 404,
            CreateLink(),
            maxRawContentLength: 12);

        request.RawContent.Should().HaveLength(12);
        request.SourceUrl.Should().BeEmpty();
        new CaptureRequestValidator().Validate(request).IsValid.Should().BeTrue();
    }

    [Fact]
    public void GetDisplayName_LongAvailableData_TruncatesToPersistenceLimit()
    {
        var node = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["first_name"] = new string('a', 200),
            ["last_name"] = new string('b', 200),
            ["username"] = new string('c', 100)
        });

        var displayName = TelegramCaptureNormalizer.GetDisplayName(node);

        displayName.Should().HaveLength(TelegramCaptureNormalizer.MaxDisplayNameLength);
    }

    private static TelegramChatLink CreateLink()
    {
        return new TelegramChatLink
        {
            Id = Guid.NewGuid(),
            OwnerUserId = Guid.NewGuid(),
            TelegramChatId = 1,
            TelegramUserId = 2,
            ChatDisplayName = "fallback chat",
            SenderDisplayName = "fallback sender",
            LinkedAt = DateTimeOffset.UtcNow
        };
    }

    private static JsonElement CreateMessage(
        string text,
        IReadOnlyList<Dictionary<string, object?>>? entities = null,
        long date = 1710000001,
        string? chatFirstName = null,
        string? chatLastName = null,
        string? chatUsername = null,
        string? senderFirstName = null,
        string? senderLastName = null,
        string? senderUsername = null)
    {
        return JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["message_id"] = 401,
            ["text"] = text,
            ["date"] = date,
            ["entities"] = entities,
            ["chat"] = new Dictionary<string, object?>
            {
                ["id"] = 201,
                ["type"] = "private",
                ["first_name"] = chatFirstName,
                ["last_name"] = chatLastName,
                ["username"] = chatUsername
            },
            ["from"] = new Dictionary<string, object?>
            {
                ["id"] = 301,
                ["first_name"] = senderFirstName,
                ["last_name"] = senderLastName,
                ["username"] = senderUsername
            }
        });
    }
}
