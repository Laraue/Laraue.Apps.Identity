using Grpc.Core;
using Laraue.Apps.Identity.Internal.Contracts;
using Laraue.Apps.Identity.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Identity.IntegrationTests;

[Collection("IntegrationTest")]
public class PasswordAccountTests(InternalApiTestHost host) : IClassFixture<InternalApiTestHost>
{
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task SetPasswordAccount_ShouldCreateUserNamedAfterEmail_WhenEmailIsUnknown()
    {
        using var testScope = host.CreateTestScope();
        var client = host.CreateUserIdentityClient(ServiceId.LaraueBoards);

        var response = await client.SetPasswordAccountAsync(new SetPasswordAccountRequest
        {
            Email = "Review_Test@Laraue.com",
            Password = Password,
        });

        var userId = Guid.Parse(response.UserId);
        var account = await testScope.Database.PasswordAccounts.SingleAsync();
        Assert.Equal("review_test@laraue.com", account.Email);
        Assert.Equal(userId, account.UserId);
        Assert.DoesNotContain(Password, account.PasswordHash);

        var profile = await client.GetUserProfileAsync(new GetUserProfileRequest { UserId = response.UserId });
        Assert.Equal("review_test", profile.GivenName);
        Assert.Equal("review_test", profile.DisplayName);
        Assert.True(await testScope.Database.UserServices.AnyAsync(x => x.UserId == userId));
    }

    [Fact]
    public async Task SetPasswordAccount_ShouldKeepUserAndReplacePassword_WhenEmailIsKnown()
    {
        using var testScope = host.CreateTestScope();
        var client = host.CreateUserIdentityClient(ServiceId.LaraueBoards);

        var first = await client.SetPasswordAccountAsync(new SetPasswordAccountRequest
        {
            Email = "review@laraue.com",
            Password = Password,
        });
        var second = await client.SetPasswordAccountAsync(new SetPasswordAccountRequest
        {
            Email = "REVIEW@laraue.com",
            Password = "a-brand-new-password",
        });

        Assert.Equal(first.UserId, second.UserId);
        Assert.Equal(1, await testScope.Database.Users.CountAsync());

        var exception = await Assert.ThrowsAsync<RpcException>(async () => await client.AuthenticateByPasswordAsync(
            new AuthenticateByPasswordRequest { Email = "review@laraue.com", Password = Password }));
        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);

        var authenticated = await client.AuthenticateByPasswordAsync(
            new AuthenticateByPasswordRequest { Email = "review@laraue.com", Password = "a-brand-new-password" });
        Assert.Equal(first.UserId, authenticated.UserId);
    }

    [Fact]
    public async Task SetPasswordAccount_ShouldKeepPasswordChangedAt_WhenPasswordIsTheSame()
    {
        using var testScope = host.CreateTestScope();
        var client = host.CreateUserIdentityClient(ServiceId.LaraueBoards);
        var request = new SetPasswordAccountRequest { Email = "review@laraue.com", Password = Password };

        await client.SetPasswordAccountAsync(request);
        var before = await testScope.Database.PasswordAccounts.SingleAsync();
        await client.SetPasswordAccountAsync(request);
        var after = await testScope.Database.PasswordAccounts.SingleAsync();

        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.PasswordChangedAt, after.PasswordChangedAt);
    }

    [Theory]
    [InlineData("", Password)]
    [InlineData("no-at-sign", Password)]
    [InlineData("@laraue.com", Password)]
    [InlineData("review@", Password)]
    [InlineData("review@laraue.com", "")]
    [InlineData("review@laraue.com", "short")]
    public async Task SetPasswordAccount_ShouldFailWithInvalidArgument_WhenEmailOrPasswordIsInvalid(
        string email,
        string password)
    {
        using var testScope = host.CreateTestScope();
        var client = host.CreateUserIdentityClient(ServiceId.LaraueBoards);

        var exception = await Assert.ThrowsAsync<RpcException>(async () => await client.SetPasswordAccountAsync(
            new SetPasswordAccountRequest { Email = email, Password = password }));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.False(await testScope.Database.Users.AnyAsync());
    }

    [Fact]
    public async Task AuthenticateByPassword_ShouldReturnUser_WhenPasswordIsCorrect()
    {
        using var testScope = host.CreateTestScope();
        var boardsClient = host.CreateUserIdentityClient(ServiceId.LaraueBoards);
        var learnLanguageClient = host.CreateUserIdentityClient(ServiceId.LearnLanguage);
        var created = await boardsClient.SetPasswordAccountAsync(
            new SetPasswordAccountRequest { Email = "review@laraue.com", Password = Password });

        var response = await learnLanguageClient.AuthenticateByPasswordAsync(
            new AuthenticateByPasswordRequest { Email = " Review@Laraue.com ", Password = Password });

        Assert.Equal(created.UserId, response.UserId);
        Assert.Equal(2, await testScope.Database.UserServices.CountAsync());
    }

    [Fact]
    public async Task AuthenticateByPassword_ShouldFailTheSameWay_WhenEmailIsUnknownOrPasswordIsWrong()
    {
        using var testScope = host.CreateTestScope();
        var client = host.CreateUserIdentityClient(ServiceId.LaraueBoards);
        await client.SetPasswordAccountAsync(
            new SetPasswordAccountRequest { Email = "review@laraue.com", Password = Password });

        var wrongPassword = await Assert.ThrowsAsync<RpcException>(async () => await client.AuthenticateByPasswordAsync(
            new AuthenticateByPasswordRequest { Email = "review@laraue.com", Password = "wrong-password-1" }));
        var unknownEmail = await Assert.ThrowsAsync<RpcException>(async () => await client.AuthenticateByPasswordAsync(
            new AuthenticateByPasswordRequest { Email = "nobody@laraue.com", Password = Password }));

        Assert.Equal(StatusCode.Unauthenticated, wrongPassword.StatusCode);
        Assert.Equal(wrongPassword.StatusCode, unknownEmail.StatusCode);
        Assert.Equal(wrongPassword.Status.Detail, unknownEmail.Status.Detail);
    }
}
