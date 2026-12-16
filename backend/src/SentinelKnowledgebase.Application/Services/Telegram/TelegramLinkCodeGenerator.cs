using System.Security.Cryptography;

namespace SentinelKnowledgebase.Application.Services.Telegram;

public static class TelegramLinkCodeGenerator
{
    public const string Prefix = "SNT-";

    // Crockford base32 without I, L, O and U, so codes are easy to read and type.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int GroupCount = 4;
    private const int GroupLength = 4;

    // 16 characters of 5 bits each: 80 bits of entropy.
    public static string Generate()
    {
        var groups = new string[GroupCount];
        for (var index = 0; index < GroupCount; index++)
        {
            groups[index] = RandomNumberGenerator.GetString(Alphabet, GroupLength);
        }

        return Prefix + string.Join('-', groups);
    }
}
