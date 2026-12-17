using System.Text.Json;
using System.Text.RegularExpressions;

using SentinelKnowledgebase.Application.DTOs.Capture;
using SentinelKnowledgebase.Application.DTOs.Labels;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Domain.Enums;

namespace SentinelKnowledgebase.Application.Services.Telegram;

public static partial class TelegramCaptureNormalizer
{
    public const int MaxSourceUrlLength = 2048;
    public const int MaxDisplayNameLength = 256;
    private const int CaptureContractMaxRawContentLength = 10000;

    public static CaptureRequestDto Normalize(
        JsonElement message,
        long updateId,
        long chatId,
        long telegramUserId,
        long messageId,
        TelegramChatLink link,
        int maxRawContentLength)
    {
        var text = message.GetProperty("text").GetString() ?? string.Empty;
        var contentLimit = Math.Clamp(maxRawContentLength, 1, CaptureContractMaxRawContentLength);
        var receivedAt = GetReceivedAt(message);
        var chatDisplayName = GetDisplayName(message.GetProperty("chat")) ?? link.ChatDisplayName;
        var senderDisplayName = message.TryGetProperty("from", out var sender)
            ? GetDisplayName(sender) ?? link.SenderDisplayName
            : link.SenderDisplayName;

        var metadata = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["source"] = "telegram",
            ["importSource"] = "telegram_bot",
            ["telegramChatId"] = chatId,
            ["telegramUserId"] = telegramUserId,
            ["telegramMessageId"] = messageId,
            ["telegramUpdateId"] = updateId,
            ["receivedAt"] = receivedAt,
            ["chatDisplayName"] = chatDisplayName,
            ["senderDisplayName"] = senderDisplayName
        });

        return new CaptureRequestDto
        {
            ContentType = ContentType.Note,
            RawContent = Truncate(text, contentLimit),
            SourceUrl = FindFirstValidUrl(message, text),
            Metadata = metadata,
            Tags = ["telegram"],
            Labels = [new LabelAssignmentDto { Category = "Source", Value = "Telegram" }]
        };
    }

    public static string? GetDisplayName(JsonElement node)
    {
        var firstName = GetNonEmptyString(node, "first_name");
        var lastName = GetNonEmptyString(node, "last_name");
        var username = GetNonEmptyString(node, "username");
        var fullName = string.Join(' ', new[] { firstName, lastName }.Where(value => value != null));

        var displayName = (fullName, username) switch
        {
            ({ Length: > 0 }, not null) => $"{fullName} (@{username})",
            ({ Length: > 0 }, null) => fullName,
            (_, not null) => $"@{username}",
            _ => null
        };

        return displayName == null ? null : Truncate(displayName, MaxDisplayNameLength);
    }

    private static DateTimeOffset GetReceivedAt(JsonElement message)
    {
        if (message.TryGetProperty("date", out var dateNode) && dateNode.TryGetInt64(out var unixSeconds))
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Invalid Telegram timestamps must not poison the polling cursor.
            }
        }

        return DateTimeOffset.UtcNow;
    }

    private static string FindFirstValidUrl(JsonElement message, string text)
    {
        var candidates = GetEntityUrlCandidates(message, text)
            .Concat(GetTextUrlCandidates(text))
            .OrderBy(candidate => candidate.Offset)
            .ThenBy(candidate => candidate.IsEntity ? 0 : 1);

        foreach (var candidate in candidates)
        {
            var normalized = NormalizeUrl(candidate);
            if (normalized != null)
            {
                return normalized;
            }
        }

        return string.Empty;
    }

    private static IEnumerable<UrlCandidate> GetEntityUrlCandidates(JsonElement message, string text)
    {
        if (!message.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var entity in entities.EnumerateArray().OrderBy(GetEntityOffset))
        {
            var type = GetNonEmptyString(entity, "type");
            var offset = GetEntityOffset(entity);
            if (!entity.TryGetProperty("length", out var lengthNode)
                || !lengthNode.TryGetInt32(out var length)
                || offset < 0
                || length <= 0
                || offset > text.Length - length)
            {
                continue;
            }

            if (type == "text_link")
            {
                var linkedUrl = GetNonEmptyString(entity, "url");
                if (linkedUrl != null)
                {
                    yield return new UrlCandidate(offset, linkedUrl, IsEntity: true);
                }

                continue;
            }

            if (type != "url")
            {
                continue;
            }

            yield return new UrlCandidate(offset, text.Substring(offset, length), IsEntity: true);
        }
    }

    private static IEnumerable<UrlCandidate> GetTextUrlCandidates(string text)
    {
        foreach (Match match in PlainUrlRegex().Matches(text))
        {
            yield return new UrlCandidate(match.Index, match.Value, IsEntity: false);
        }
    }

    private static string? NormalizeUrl(UrlCandidate candidate)
    {
        var trimmed = candidate.Value.Trim();
        if (!candidate.IsEntity)
        {
            trimmed = TrimTrailingPunctuation(trimmed);
        }

        if (trimmed.Length == 0 || trimmed.Length > MaxSourceUrlLength)
        {
            return null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return trimmed;
        }

        // Telegram also marks bare domains as URL entities; the capture contract needs an absolute URL.
        var absoluteUrl = $"https://{trimmed}";
        return candidate.IsEntity
            && !trimmed.Contains("://", StringComparison.Ordinal)
            && absoluteUrl.Length <= MaxSourceUrlLength
            && Uri.TryCreate(absoluteUrl, UriKind.Absolute, out uri)
            && uri.HostNameType == UriHostNameType.Dns
            && uri.Host.Contains('.')
            && string.IsNullOrEmpty(uri.UserInfo)
                ? absoluteUrl
                : null;
    }

    private static string TrimTrailingPunctuation(string value)
    {
        value = value.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '"');
        return TrimUnmatchedClosingDelimiter(
            TrimUnmatchedClosingDelimiter(
                TrimUnmatchedClosingDelimiter(value, '(', ')'),
                '[', ']'),
            '{', '}');
    }

    private static string TrimUnmatchedClosingDelimiter(string value, char opening, char closing)
    {
        while (value.EndsWith(closing)
            && value.Count(character => character == closing) > value.Count(character => character == opening))
        {
            value = value[..^1];
        }

        return value;
    }

    private static int GetEntityOffset(JsonElement entity)
    {
        return entity.TryGetProperty("offset", out var offsetNode) && offsetNode.TryGetInt32(out var offset)
            ? offset
            : int.MaxValue;
    }

    private static string? GetNonEmptyString(JsonElement node, string propertyName)
    {
        if (!node.TryGetProperty(propertyName, out var valueNode) || valueNode.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = valueNode.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        var length = maxLength;
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        return value[..length];
    }

    [GeneratedRegex("https?://[^\\s<>\"']+", RegexOptions.IgnoreCase)]
    private static partial Regex PlainUrlRegex();

    private readonly record struct UrlCandidate(int Offset, string Value, bool IsEntity);
}
