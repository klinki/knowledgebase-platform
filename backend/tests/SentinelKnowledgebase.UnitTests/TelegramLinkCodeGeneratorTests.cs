using AwesomeAssertions;
using SentinelKnowledgebase.Application.Services.Telegram;
using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class TelegramLinkCodeGeneratorTests
{
    [Fact]
    public void Generate_ReturnsPrefixedGroupsFromUnambiguousAlphabet()
    {
        var code = TelegramLinkCodeGenerator.Generate();

        code.Should().MatchRegex("^SNT-[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$");
        code.Length.Should().BeLessThanOrEqualTo(32, "the link-code column is limited to 32 characters");
    }

    [Fact]
    public void Generate_ProducesDistinctCodes()
    {
        var codes = Enumerable.Range(0, 10_000).Select(_ => TelegramLinkCodeGenerator.Generate()).ToList();

        codes.Should().OnlyHaveUniqueItems();
    }
}
