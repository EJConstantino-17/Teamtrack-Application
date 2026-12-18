using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class ProjectInvitationGuardTests
{
    private const string RecipientEmail = "reader@example.com";
    private const string RecipientUserId = "Recipient-42";
    private const string ValidCode = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcde";
    private const string InvalidCode = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcd+";

    [TestCase(null, RecipientUserId)]
    [TestCase("", RecipientUserId)]
    [TestCase(" \t\r\n", RecipientUserId)]
    [TestCase(RecipientEmail, null)]
    [TestCase(RecipientEmail, "")]
    [TestCase(RecipientEmail, " \t\r\n")]
    public async Task InviteAsync_WithoutARecipientIdentity_RejectsBeforeDatabaseAccess(
        string? email,
        string? recipientUserId)
    {
        // Arrange
        await using var db = CreateContextWithoutProvider();
        var service = new ProjectWorkspaceService(db);

        // Act
        var result = await service.InviteAsync(
            4, "project-leader", email, recipientUserId, CancellationToken.None);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.EqualTo(WorkspaceResult.RecipientNotRegistered));
            Assert.That(result.Code, Is.Null);
        });
    }

    [TestCase(null, RecipientEmail)]
    [TestCase("not-a-code", RecipientEmail)]
    [TestCase(InvalidCode, RecipientEmail)]
    [TestCase(ValidCode, null)]
    [TestCase(ValidCode, " \t\r\n")]
    public async Task PreviewAsync_WithoutValidCodeAndEmail_ReturnsNullBeforeDatabaseAccess(
        string? code,
        string? email)
    {
        // Arrange
        await using var db = CreateContextWithoutProvider();
        var service = new ProjectWorkspaceService(db);

        // Act
        var preview = await service.PreviewAsync(code, RecipientUserId, email, CancellationToken.None);

        // Assert
        Assert.That(preview, Is.Null);
    }

    [TestCase(null, RecipientEmail)]
    [TestCase("not-a-code", RecipientEmail)]
    [TestCase(InvalidCode, RecipientEmail)]
    [TestCase(ValidCode, null)]
    [TestCase(ValidCode, " \t\r\n")]
    public async Task AcceptAsync_WithoutValidCodeAndEmail_RejectsBeforeDatabaseAccess(
        string? code,
        string? email)
    {
        // Arrange
        await using var db = CreateContextWithoutProvider();
        var service = new ProjectWorkspaceService(db);

        // Act
        var result = await service.AcceptAsync(code, RecipientUserId, email, CancellationToken.None);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.Result, Is.EqualTo(WorkspaceResult.NotFound));
            Assert.That(result.ProjectId, Is.Zero);
        });
    }

    [TestCase(null, RecipientEmail)]
    [TestCase("not-a-code", RecipientEmail)]
    [TestCase(InvalidCode, RecipientEmail)]
    [TestCase(ValidCode, null)]
    [TestCase(ValidCode, " \t\r\n")]
    public async Task RejectAsync_WithoutValidCodeAndEmail_RejectsBeforeDatabaseAccess(
        string? code,
        string? email)
    {
        // Arrange
        await using var db = CreateContextWithoutProvider();
        var service = new ProjectWorkspaceService(db);

        // Act
        var result = await service.RejectAsync(code, RecipientUserId, email, CancellationToken.None);

        // Assert
        Assert.That(result, Is.EqualTo(WorkspaceResult.NotFound));
    }

    // No provider is intentional: any database query before these guards must fail the test.
    private static ApplicationDbContext CreateContextWithoutProvider() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().Options);
}
