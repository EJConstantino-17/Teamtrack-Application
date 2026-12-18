using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class ContributionValidationTests
{
    [Test]
    public void Validate_WhenNeitherFileNorLinkIsProvided_ReturnsValidationError()
    {
        // Arrange
        var input = new SubmitDeliverableInput();

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Any(error => error.ErrorMessage == "Provide either a file or a link."), Is.True);
    }

    [Test]
    public void Validate_WhenBothFileAndLinkAreProvided_ReturnsValidationError()
    {
        // Arrange
        var input = new SubmitDeliverableInput
        {
            File = CreateFile(length: 1),
            LinkUrl = "https://example.com/deliverable"
        };

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Any(error => error.ErrorMessage == "Provide either a file or a link."), Is.True);
    }

    [TestCase("http://example.com/output", true)]
    [TestCase("https://example.com/output", true)]
    [TestCase("ftp://example.com/output", false)]
    [TestCase("/relative/output", false)]
    [TestCase("https://user:password@example.com/output", false)]
    public void Validate_LinkSchemeAndStructure_ReturnExpectedResult(string link, bool expectedValid)
    {
        // Arrange
        var input = new SubmitDeliverableInput { LinkUrl = link };

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(SubmitDeliverableInput.MaxFileBytes, true)]
    [TestCase(SubmitDeliverableInput.MaxFileBytes + 1, false)]
    public void Validate_FileSizeBoundaries_ReturnExpectedResult(int length, bool expectedValid)
    {
        // Arrange
        var input = new SubmitDeliverableInput { File = CreateFile(length) };

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Count == 0, Is.EqualTo(expectedValid));
    }

    [Test]
    public void Validate_WhenNotesExceedMaximumLength_ReturnsValidationError()
    {
        // Arrange
        var input = new SubmitDeliverableInput
        {
            LinkUrl = "https://example.com/output",
            Notes = new string('n', 1001)
        };

        // Act
        var errors = Validate(input);

        // Assert
        Assert.That(errors.Any(error =>
            error.MemberNames.Contains(nameof(SubmitDeliverableInput.Notes))), Is.True);
    }

    private static List<ValidationResult> Validate(SubmitDeliverableInput input)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(input, new ValidationContext(input), results, validateAllProperties: true);
        return results;
    }

    private static IFormFile CreateFile(long length) =>
        new FormFile(Stream.Null, 0, length, "File", "deliverable.txt");
}
