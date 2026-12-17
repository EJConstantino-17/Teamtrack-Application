using System.ComponentModel.DataAnnotations;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class PeerEvaluationValidationTests
{
    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(5, true)]
    [TestCase(6, false)]
    public void Validate_AllRatingBoundaries_ReturnExpectedResult(int score, bool expectedValid)
    {
        // Arrange
        var input = CreateRating(score, score, score, score);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [TestCase("QualityOfWork")]
    [TestCase("Reliability")]
    [TestCase("Teamwork")]
    [TestCase("Participation")]
    public void Validate_WhenOneCriterionIsOutsideRange_ReturnsThatField(string propertyName)
    {
        // Arrange
        var input = CreateRating(3, 3, 3, 3);
        typeof(PeerRatingInput).GetProperty(propertyName)!.SetValue(input, 6);

        // Act
        var errors = Validate(input);
        var invalidMembers = errors.SelectMany(error => error.MemberNames).ToArray();

        // Assert
        Assert.That(invalidMembers, Does.Contain(propertyName));
    }

    [TestCase(1000, true)]
    [TestCase(1001, false)]
    public void Validate_CommentLengthBoundary_ReturnsExpectedResult(int length, bool expectedValid)
    {
        // Arrange
        var input = CreateRating(3, 3, 3, 3);
        input.Comment = new string('c', length);

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    private static PeerRatingInput CreateRating(
        int quality,
        int reliability,
        int teamwork,
        int participation) => new()
    {
        MemberId = 2,
        QualityOfWork = quality,
        Reliability = reliability,
        Teamwork = teamwork,
        Participation = participation
    };

    private static List<ValidationResult> Validate(PeerRatingInput input)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true);
        return results;
    }
}
