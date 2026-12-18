using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class InvitationCodeParserTests
{
    private const string CodePrefix = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcd";
    private const string ValidCode = CodePrefix + "e";

    [TestCase(null, false)]
    [TestCase(ValidCode, true)]
    [TestCase(CodePrefix, false)]
    [TestCase(ValidCode + "x", false)]
    [TestCase(CodePrefix + "+", false)]
    [TestCase(CodePrefix + "/", false)]
    [TestCase(CodePrefix + "é", false)]
    [TestCase(CodePrefix + " ", false)]
    public void IsCode_WithDifferentLengthsAndCharacters_ReturnsExpectedResult(
        string? value,
        bool expected)
    {
        // Arrange: the test case supplies the candidate and expected result.

        // Act
        var result = InvitationCodeParser.IsCode(value);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(ValidCode)]
    [TestCase(" \t" + ValidCode + "\r\n")]
    [TestCase("https://teams.example/Projects/Join?code=" + ValidCode)]
    [TestCase("http://teams.example/app/pRoJeCtS/jOiN/?source=mail&code=" + ValidCode)]
    [TestCase("/Projects/Join?code=" + ValidCode)]
    [TestCase("/portal/Projects/Join/?code=" + ValidCode + "&source=inbox")]
    public void TryParse_SupportedInput_ReturnsCodeWithOriginalCase(string input)
    {
        // Arrange: the test case supplies a raw code or supported invitation link.

        // Act
        var result = InvitationCodeParser.TryParse(input, out var code);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(code, Is.EqualTo(ValidCode));
        });
    }

    [TestCase(null)]
    [TestCase("\t \r\n")]
    [TestCase("https://teams.example/Projects/Join?code=" + ValidCode + "&code=" + ValidCode)]
    [TestCase("https://teams.example/Projects/Join?source=email")]
    [TestCase(ValidCode + "=")]
    [TestCase("/Projects/Join/extra?code=" + ValidCode)]
    [TestCase("https://reader:password@teams.example/Projects/Join?code=" + ValidCode)]
    [TestCase("ftp://teams.example/Projects/Join?code=" + ValidCode)]
    [TestCase("//teams.example/Projects/Join?code=" + ValidCode)]
    [TestCase("Projects/Join?code=" + ValidCode)]
    [TestCase(CodePrefix)]
    [TestCase(ValidCode + "x")]
    [TestCase("/Projects/Join?code=" + CodePrefix + "%2F")]
    public void TryParse_UnsupportedInput_ReturnsFalseAndNullCode(string? input)
    {
        // Arrange: the test case supplies malformed input or an unsupported link.

        // Act
        var result = InvitationCodeParser.TryParse(input, out var code);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(code, Is.Null);
        });
    }

    [TestCase(2048, true)]
    [TestCase(2049, false)]
    public void TryParse_RawInputLengthLimitIsAppliedBeforeTrimming(
        int rawLength,
        bool expected)
    {
        // Arrange
        var input = new string(' ', rawLength - ValidCode.Length) + ValidCode;

        // Act
        var result = InvitationCodeParser.TryParse(input, out var code);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(expected));
            Assert.That(code, Is.EqualTo(expected ? ValidCode : null));
        });
    }
}
