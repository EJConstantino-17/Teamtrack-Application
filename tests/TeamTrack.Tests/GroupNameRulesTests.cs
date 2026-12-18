using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class GroupNameRulesTests
{
    [TestCase(null, "")]
    [TestCase("", "")]
    [TestCase(" \t\r\n\u00a0\u2003", "")]
    [TestCase("  Research   Team  ", "Research Team")]
    [TestCase("\tResearch\r\nTeam\t", "Research Team")]
    [TestCase("\u00a0Research\u2003\u202fTeam\u3000", "Research Team")]
    [TestCase("MiXeD Case", "MiXeD Case")]
    [TestCase("Équipe Café", "Équipe Café")]
    [TestCase("研究 カタカナ Ａ", "研究 カタカナ Ａ")]
    [TestCase("R&D / Team-2.0", "R&D / Team-2.0")]
    public void Normalize_CollapsesWhitespaceWithoutChangingTheName(string? input, string expected)
    {
        // Arrange: each input represents a name as typed or pasted into the form.

        // Act
        var actual = GroupNameRules.Normalize(input);

        // Assert
        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t\r\n\u00a0\u2003")]
    public void Validate_WithoutAVisibleName_ReturnsAnError(string? name)
    {
        // Arrange: blank inputs cannot identify a new group.

        // Act
        var error = GroupNameRules.Validate(name);

        // Assert
        Assert.That(string.IsNullOrWhiteSpace(error), Is.False);
    }

    [TestCase(149, true)]
    [TestCase(150, true)]
    [TestCase(151, false)]
    public void Validate_UsesNormalizedLengthAtTheMaximumBoundary(int length, bool accepted)
    {
        // Arrange
        var name = "\t\u00a0" + new string('a', length) + " \r\n";

        // Act
        var error = GroupNameRules.Validate(name);

        // Assert
        Assert.That(error is null, Is.EqualTo(accepted));
    }

    [Test]
    public void Validate_CollapsedInteriorWhitespaceDoesNotConsumeExtraNameLength()
    {
        // Arrange: the two words and their one normalized separator total 150 characters.
        var name = new string('a', 74) + " \t\r\n\u2003 " + new string('b', 75);

        // Act
        var error = GroupNameRules.Validate(name);

        // Assert
        Assert.That(error, Is.Null);
    }
}
