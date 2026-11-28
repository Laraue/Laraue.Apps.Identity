using Laraue.Apps.Identity.DataAccess;
using Laraue.Apps.Identity.DataAccess.Entities;
using Laraue.Apps.Identity.Services.Metrics;
using Laraue.Apps.Identity.Services.Resources;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
// UserIdentityService.cs (this business-logic class) shares its name with the DataAccess entity
// UserService (user-uses-service link) - alias the entity to keep both unambiguous.
using UserServiceEntity = Laraue.Apps.Identity.DataAccess.Entities.UserService;

namespace Laraue.Apps.Identity.Services;

/// <summary>
/// Telegram profile fields as currently known by the calling service - see
/// <see cref="TelegramAccount"/> for why these mirror <c>ITelegramUser</c>'s shape. All optional:
/// not every Telegram user has a username, and a caller may not always have the full profile on
/// hand.
/// </summary>
public sealed record TelegramProfile(
    string? UserName,
    string? FirstName,
    string? LastName,
    string? LanguageCode);

/// <summary>
/// Google profile claims as currently known by the calling service - see <see cref="GoogleAccount"/>.
/// All optional: which claims a Google ID token carries depends on the scopes the caller requested.
/// </summary>
public sealed record GoogleProfile(
    string? Email,
    string? Name,
    string? GivenName,
    string? FamilyName);

public enum LinkAccountOutcome
{
    /// <summary>Linked to the user - newly, or it already was.</summary>
    Linked,

    /// <summary>Moved to the user from its previous owner, <see cref="LinkAccountResult.PreviousUserId"/>.</summary>
    Moved,

    /// <summary>
    /// Not moved: its current owner, <see cref="LinkAccountResult.PreviousUserId"/>, is also used by
    /// another service, which would lose that user's account.
    /// </summary>
    OwnerUsedByAnotherService,

    /// <summary>The user already has a different account of this kind.</summary>
    UserHasOtherAccount,
}

/// <param name="PreviousUserId">
/// The account's previous owner, for <see cref="LinkAccountOutcome.Moved"/> and
/// <see cref="LinkAccountOutcome.OwnerUsedByAnotherService"/>.
/// </param>
public sealed record LinkAccountResult(LinkAccountOutcome Outcome, Guid? PreviousUserId = null);

/// <summary>
/// A global user's own profile - see <see cref="User.UserName"/>. <paramref name="GoogleEmail"/> isn't part
/// of it: it's the linked Google account's email, returned alongside so a caller can tell apart a user
/// with no user name.
/// </summary>
public sealed record UserProfile(
    string? UserName,
    string? GivenName,
    string? FamilyName,
    string DisplayName,
    string Initials,
    string? GoogleEmail);

/// <summary>
/// The parts of a global user's own profile the user can change - see
/// <see cref="IUserIdentityService.UpdateUserProfileAsync"/>.
/// </summary>
public sealed record UserProfileUpdate(
    string? GivenName,
    string? FamilyName,
    string DisplayName);

public interface IUserIdentityService
{
    /// <summary>
    /// Resolves the global user id for the given Telegram account, creating a new global user and
    /// linking the Telegram account to it if none exists yet. Either way, records that
    /// <paramref name="serviceId"/> is used by the resolved user, and refreshes the stored Telegram
    /// profile fields from <paramref name="profile"/> (Telegram profiles can change between calls).
    /// <paramref name="signUp"/> - what the caller saw about where the user came from - is resolved into a source
    /// (<see cref="SignUpSource.Resolve"/>) and kept only when this call records the service for the user the first time.
    /// </summary>
    Task<ServiceUser> CreateUserIfNotExistsAsync(
        ServiceId serviceId,
        long telegramId,
        TelegramProfile profile,
        SignUpAttribution signUp,
        CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="CreateUserIfNotExistsAsync"/>: resolves the global user id
    /// for the given Google account (its ID token's <c>sub</c> claim), creating a new global user
    /// and linking the Google account to it if none exists yet. Records <paramref name="serviceId"/>
    /// as used and refreshes the stored profile the same way. The caller must have verified the ID
    /// token already - this method trusts <paramref name="googleSubject"/> as given.
    /// </summary>
    Task<ServiceUser> CreateUserIfNotExistsByGoogleAsync(
        ServiceId serviceId,
        string googleSubject,
        GoogleProfile profile,
        SignUpAttribution signUp,
        CancellationToken cancellationToken);

    /// <summary>
    /// Links a Telegram account to the existing global user <paramref name="userId"/> - at most one
    /// per user. If the account belongs to another global user (its current owner), it's moved to
    /// <paramref name="userId"/> unless a service other than <paramref name="serviceId"/> uses that
    /// owner. The caller must check its own copy of the owner has no data before calling. Records <paramref name="serviceId"/> as used by the user and
    /// refreshes the stored profile on success. Throws <see cref="NotFoundException"/> for an unknown
    /// user. The caller must have verified the Telegram login data already.
    /// </summary>
    Task<LinkAccountResult> LinkTelegramAccountAsync(
        ServiceId serviceId,
        Guid userId,
        long telegramId,
        TelegramProfile profile,
        CancellationToken cancellationToken);

    /// <summary>
    /// Google counterpart of <see cref="LinkTelegramAccountAsync"/>, keyed by the verified ID token's
    /// <c>sub</c> claim.
    /// </summary>
    Task<LinkAccountResult> LinkGoogleAccountAsync(
        ServiceId serviceId,
        Guid userId,
        string googleSubject,
        GoogleProfile profile,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns <paramref name="userId"/>'s own profile (see <see cref="User.UserName"/>). Throws
    /// <see cref="NotFoundException"/> for an unknown user.
    /// </summary>
    Task<UserProfile> GetUserProfileAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces <paramref name="userId"/>'s given/family name and display name with
    /// <paramref name="update"/>'s, stored as given (trimmed, blank names cleared) - the display name
    /// isn't derived from the names again; the initials are derived from it
    /// (<see cref="UserDisplayName.InitialsOf"/>). Returns the updated
    /// profile. Throws <see cref="BadRequestException"/> for an invalid value and
    /// <see cref="NotFoundException"/> for an unknown user.
    /// </summary>
    Task<UserProfile> UpdateUserProfileAsync(
        Guid userId,
        UserProfileUpdate update,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets the password of the email/password account <paramref name="email"/> (BRD-383): creates a new
    /// global user with the account if the email is unknown, otherwise replaces the account's password.
    /// Either way, records <paramref name="serviceId"/> as used by the user. The email is stored
    /// lower-cased. Throws <see cref="BadRequestException"/> for an invalid email or password.
    /// </summary>
    Task<ServiceUser> SetPasswordAccountAsync(
        ServiceId serviceId,
        string email,
        string password,
        SignUpAttribution signUp,
        CancellationToken cancellationToken);

    /// <summary>
    /// The global user the email/password pair belongs to, or null for an unknown email or a wrong
    /// password - deliberately the same answer, which takes about as long either way. Records
    /// <paramref name="serviceId"/> as used by the user on success.
    /// </summary>
    Task<Guid?> AuthenticateByPasswordAsync(
        ServiceId serviceId,
        string email,
        string password,
        CancellationToken cancellationToken);
}

public class UserIdentityService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    IdentityMetrics metrics,
    IOptions<SignUpSourceOptions> signUpSourceOptions,
    ILogger<UserIdentityService> logger) : IUserIdentityService
{
    public const int PasswordMinLength = 12;
    public const int PasswordMaxLength = 128;

    private static readonly PasswordHasher<PasswordAccount> PasswordHasher = new();

    // Verified against when the email is unknown, so an unknown email takes as long as a wrong password.
    private static readonly Lazy<string> UnknownAccountHash = new(
        () => PasswordHasher.HashPassword(null!, Guid.NewGuid().ToString()));

    public async Task<ServiceUser> CreateUserIfNotExistsAsync(
        ServiceId serviceId,
        long telegramId,
        TelegramProfile profile,
        SignUpAttribution signUp,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);

        var userId = await GetOrCreateUserIdAsync(serviceId, telegramId, profile, cancellationToken);

        var storedSource = await EnsureUserServiceRecordedAsync(userId, serviceId, signUp, cancellationToken);

        return new ServiceUser(userId, storedSource);
    }

    public async Task<ServiceUser> CreateUserIfNotExistsByGoogleAsync(
        ServiceId serviceId,
        string googleSubject,
        GoogleProfile profile,
        SignUpAttribution signUp,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);

        if (string.IsNullOrWhiteSpace(googleSubject))
        {
            throw new BadRequestException(nameof(googleSubject), Errors.GoogleSubjectRequired);
        }

        var userId = await GetOrCreateUserIdByGoogleAsync(serviceId, googleSubject, profile, cancellationToken);

        var storedSource = await EnsureUserServiceRecordedAsync(userId, serviceId, signUp, cancellationToken);

        return new ServiceUser(userId, storedSource);
    }

    public async Task<LinkAccountResult> LinkTelegramAccountAsync(
        ServiceId serviceId,
        Guid userId,
        long telegramId,
        TelegramProfile profile,
        CancellationToken cancellationToken)
    {
        var result = await LinkTelegramAccountCoreAsync(serviceId, userId, telegramId, profile, cancellationToken);
        metrics.RecordAccountLinked(IdentityMetrics.MethodTelegram, result.Outcome);

        return result;
    }

    private async Task<LinkAccountResult> LinkTelegramAccountCoreAsync(
        ServiceId serviceId,
        Guid userId,
        long telegramId,
        TelegramProfile profile,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);
        await EnsureUserExistsAsync(userId, cancellationToken);

        var account = await context.TelegramAccounts
            .SingleOrDefaultAsync(x => x.TelegramId == telegramId, cancellationToken);

        if (account?.UserId != userId
            && await context.TelegramAccounts.AnyAsync(x => x.UserId == userId, cancellationToken))
        {
            return new LinkAccountResult(LinkAccountOutcome.UserHasOtherAccount);
        }

        var previousUserId = account is not null && account.UserId != userId ? account.UserId : (Guid?)null;
        if (previousUserId is not null
            && !await IsUsedOnlyByAsync(previousUserId.Value, serviceId, cancellationToken))
        {
            return new LinkAccountResult(LinkAccountOutcome.OwnerUsedByAnotherService, previousUserId);
        }

        if (account is null)
        {
            account = new TelegramAccount
            {
                TelegramId = telegramId,
                CreatedAt = dateTimeProvider.UtcNow,
            };
            context.TelegramAccounts.Add(account);
        }

        account.UserId = userId;
        ApplyProfile(account, profile);
        if (previousUserId is not null)
        {
            await MarkMergedIfNoAccountsLeftAsync(previousUserId.Value, userId, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);

        await EnsureUserServiceRecordedAsync(userId, serviceId, SignUpAttribution.None, cancellationToken);

        return previousUserId is null
            ? new LinkAccountResult(LinkAccountOutcome.Linked)
            : new LinkAccountResult(LinkAccountOutcome.Moved, previousUserId);
    }

    public async Task<UserProfile> GetUserProfileAsync(Guid userId, CancellationToken cancellationToken)
    {
        return await context.Users
            .Where(x => x.Id == userId)
            .Select(x => new UserProfile(
                x.UserName,
                x.GivenName,
                x.FamilyName,
                x.DisplayName,
                x.Initials,
                x.GoogleAccount!.Email))
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(string.Format(Errors.UserNotFound, userId));
    }

    public async Task<UserProfile> UpdateUserProfileAsync(
        Guid userId,
        UserProfileUpdate update,
        CancellationToken cancellationToken)
    {
        var givenName = NormalizeOptional(update.GivenName, nameof(update.GivenName), User.NameMaxLength);
        var familyName = NormalizeOptional(update.FamilyName, nameof(update.FamilyName), User.NameMaxLength);
        var displayName = NormalizeRequired(update.DisplayName, nameof(update.DisplayName), User.DisplayNameMaxLength);

        var user = await context.Users
            .Include(x => x.GoogleAccount)
            .Where(x => x.Id == userId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(string.Format(Errors.UserNotFound, userId));

        user.GivenName = givenName;
        user.FamilyName = familyName;
        user.DisplayName = displayName;
        user.Initials = UserDisplayName.InitialsOf(displayName);
        await context.SaveChangesAsync(cancellationToken);

        return new UserProfile(
            user.UserName,
            user.GivenName,
            user.FamilyName,
            user.DisplayName,
            user.Initials,
            user.GoogleAccount?.Email);
    }

    public async Task<ServiceUser> SetPasswordAccountAsync(
        ServiceId serviceId,
        string email,
        string password,
        SignUpAttribution signUp,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);
        email = NormalizeEmail(email);
        if (password is not { Length: >= PasswordMinLength and <= PasswordMaxLength })
        {
            throw new BadRequestException(
                nameof(password),
                string.Format(Errors.InvalidPasswordLength, PasswordMinLength, PasswordMaxLength));
        }

        var userId = await SetPasswordAccountCoreAsync(serviceId, email, password, cancellationToken);

        var storedSource = await EnsureUserServiceRecordedAsync(userId, serviceId, signUp, cancellationToken);

        return new ServiceUser(userId, storedSource);
    }

    private async Task<Guid> SetPasswordAccountCoreAsync(
        ServiceId serviceId,
        string email,
        string password,
        CancellationToken cancellationToken)
    {
        var existingAccount = await context.PasswordAccounts
            .SingleOrDefaultAsync(x => x.Email == email, cancellationToken);

        if (existingAccount is not null)
        {
            // Callers set the same password again on every start (Boards, from config): rehash only
            // when it has changed, so the account's PasswordChangedAt means what it says.
            if (PasswordHasher.VerifyHashedPassword(existingAccount, existingAccount.PasswordHash, password)
                != PasswordVerificationResult.Success)
            {
                existingAccount.PasswordHash = PasswordHasher.HashPassword(existingAccount, password);
                existingAccount.PasswordChangedAt = dateTimeProvider.UtcNow;
                await context.SaveChangesAsync(cancellationToken);
            }

            return existingAccount.UserId;
        }

        var newUser = CreateUser(userName: null, givenName: email.Split('@')[0], familyName: null);
        var newAccount = new PasswordAccount
        {
            Email = email,
            UserId = newUser.Id,
            PasswordHash = string.Empty,
            CreatedAt = newUser.CreatedAt,
            PasswordChangedAt = newUser.CreatedAt,
        };
        newAccount.PasswordHash = PasswordHasher.HashPassword(newAccount, password);

        context.Users.Add(newUser);
        context.PasswordAccounts.Add(newAccount);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            metrics.RecordUserRegistered(IdentityMetrics.MethodPassword, serviceId);
            return newUser.Id;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e))
        {
            // Lost a race with a concurrent call for the same email - set the password on the row that won.
            context.Entry(newUser).State = EntityState.Detached;
            context.Entry(newAccount).State = EntityState.Detached;

            return await SetPasswordAccountCoreAsync(serviceId, email, password, cancellationToken);
        }
    }

    public async Task<Guid?> AuthenticateByPasswordAsync(
        ServiceId serviceId,
        string email,
        string password,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);
        email = (email ?? string.Empty).Trim().ToLowerInvariant();
        password ??= string.Empty;

        var account = await context.PasswordAccounts
            .SingleOrDefaultAsync(x => x.Email == email, cancellationToken);

        var result = PasswordHasher.VerifyHashedPassword(
            account!,
            account?.PasswordHash ?? UnknownAccountHash.Value,
            password);

        if (account is null || result == PasswordVerificationResult.Failed)
        {
            logger.LogWarning(
                "Password authentication from {ServiceId} failed for {Email}: {Reason}",
                serviceId,
                email,
                account is null ? "unknown email" : "wrong password");

            return null;
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            account.PasswordHash = PasswordHasher.HashPassword(account, password);
            await context.SaveChangesAsync(cancellationToken);
        }

        await EnsureUserServiceRecordedAsync(account.UserId, serviceId, SignUpAttribution.None, cancellationToken);

        return account.UserId;
    }

    private static string NormalizeEmail(string? email)
    {
        email = email?.Trim().ToLowerInvariant();
        var at = email?.IndexOf('@') ?? -1;

        return email is { Length: <= PasswordAccount.EmailMaxLength } && at > 0 && at < email.Length - 1
            ? email
            : throw new BadRequestException(
                nameof(email),
                string.Format(Errors.InvalidEmail, PasswordAccount.EmailMaxLength));
    }

    private static string? NormalizeOptional(string? value, string fieldName, int maxLength)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.Length <= maxLength
            ? value
            : throw new BadRequestException(fieldName, string.Format(Errors.ValueTooLong, fieldName, maxLength));
    }

    private static string NormalizeRequired(string? value, string fieldName, int maxLength)
    {
        return NormalizeOptional(value, fieldName, maxLength)
            ?? throw new BadRequestException(fieldName, string.Format(Errors.ValueRequired, fieldName));
    }

    public async Task<LinkAccountResult> LinkGoogleAccountAsync(
        ServiceId serviceId,
        Guid userId,
        string googleSubject,
        GoogleProfile profile,
        CancellationToken cancellationToken)
    {
        var result = await LinkGoogleAccountCoreAsync(serviceId, userId, googleSubject, profile, cancellationToken);
        metrics.RecordAccountLinked(IdentityMetrics.MethodGoogle, result.Outcome);

        return result;
    }

    private async Task<LinkAccountResult> LinkGoogleAccountCoreAsync(
        ServiceId serviceId,
        Guid userId,
        string googleSubject,
        GoogleProfile profile,
        CancellationToken cancellationToken)
    {
        EnsureServiceIsKnown(serviceId);

        if (string.IsNullOrWhiteSpace(googleSubject))
        {
            throw new BadRequestException(nameof(googleSubject), Errors.GoogleSubjectRequired);
        }

        await EnsureUserExistsAsync(userId, cancellationToken);

        var account = await context.GoogleAccounts
            .SingleOrDefaultAsync(x => x.GoogleSubject == googleSubject, cancellationToken);

        if (account?.UserId != userId
            && await context.GoogleAccounts.AnyAsync(x => x.UserId == userId, cancellationToken))
        {
            return new LinkAccountResult(LinkAccountOutcome.UserHasOtherAccount);
        }

        var previousUserId = account is not null && account.UserId != userId ? account.UserId : (Guid?)null;
        if (previousUserId is not null
            && !await IsUsedOnlyByAsync(previousUserId.Value, serviceId, cancellationToken))
        {
            return new LinkAccountResult(LinkAccountOutcome.OwnerUsedByAnotherService, previousUserId);
        }

        if (account is null)
        {
            account = new GoogleAccount
            {
                GoogleSubject = googleSubject,
                CreatedAt = dateTimeProvider.UtcNow,
            };
            context.GoogleAccounts.Add(account);
        }

        account.UserId = userId;
        ApplyProfile(account, profile);
        if (previousUserId is not null)
        {
            await MarkMergedIfNoAccountsLeftAsync(previousUserId.Value, userId, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);

        await EnsureUserServiceRecordedAsync(userId, serviceId, SignUpAttribution.None, cancellationToken);

        return previousUserId is null
            ? new LinkAccountResult(LinkAccountOutcome.Linked)
            : new LinkAccountResult(LinkAccountOutcome.Moved, previousUserId);
    }

    /// <summary>
    /// Called when an account is being moved away from <paramref name="previousUserId"/> (not saved
    /// yet): if that was the user's last sign-in account, marks them as merged into
    /// <paramref name="userId"/>. A user who still has their other account stays a regular user.
    /// </summary>
    private async Task MarkMergedIfNoAccountsLeftAsync(Guid previousUserId, Guid userId, CancellationToken cancellationToken)
    {
        var accountsLeft = await context.TelegramAccounts.CountAsync(x => x.UserId == previousUserId, cancellationToken)
            + await context.GoogleAccounts.CountAsync(x => x.UserId == previousUserId, cancellationToken)
            + await context.PasswordAccounts.CountAsync(x => x.UserId == previousUserId, cancellationToken);

        if (accountsLeft > 1)
        {
            return;
        }

        var previousUser = await context.Users.SingleAsync(x => x.Id == previousUserId, cancellationToken);
        previousUser.MergedIntoUserId = userId;
        previousUser.MergedAt = dateTimeProvider.UtcNow;
    }

    private async Task EnsureUserExistsAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await context.Users.AnyAsync(x => x.Id == userId, cancellationToken))
        {
            throw new NotFoundException(string.Format(Errors.UserNotFound, userId));
        }
    }

    /// <summary>
    /// Whether <paramref name="userId"/> is used by no service other than <paramref name="serviceId"/> -
    /// the condition for moving one of that user's accounts to another user on the service's request.
    /// </summary>
    private Task<bool> IsUsedOnlyByAsync(Guid userId, ServiceId serviceId, CancellationToken cancellationToken)
    {
        return context.UserServices
            .AllAsync(x => x.UserId != userId || x.ServiceId == serviceId, cancellationToken);
    }

    private static void EnsureServiceIsKnown(ServiceId serviceId)
    {
        if (!Enum.IsDefined(serviceId))
        {
            throw new BadRequestException(nameof(serviceId), string.Format(Errors.UnknownService, serviceId));
        }
    }

    /// <summary>
    /// Looks up the user already linked to <paramref name="telegramId"/>, or creates a new global
    /// user and links it if this is the first time this Telegram account has been seen. Either way,
    /// writes <paramref name="profile"/> onto the <see cref="TelegramAccount"/> row.
    /// </summary>
    private async Task<Guid> GetOrCreateUserIdAsync(
        ServiceId serviceId,
        long telegramId,
        TelegramProfile profile,
        CancellationToken cancellationToken)
    {
        var existingAccount = await context.TelegramAccounts
            .SingleOrDefaultAsync(x => x.TelegramId == telegramId, cancellationToken);

        if (existingAccount is not null)
        {
            ApplyProfile(existingAccount, profile);
            await context.SaveChangesAsync(cancellationToken);

            return existingAccount.UserId;
        }

        var newUser = CreateUser(profile.UserName, profile.FirstName, profile.LastName);
        var newAccount = new TelegramAccount
        {
            TelegramId = telegramId,
            UserId = newUser.Id,
            CreatedAt = newUser.CreatedAt,
        };
        ApplyProfile(newAccount, profile);

        context.Users.Add(newUser);
        context.TelegramAccounts.Add(newAccount);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            metrics.RecordUserRegistered(IdentityMetrics.MethodTelegram, serviceId);
            return newUser.Id;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e))
        {
            // Lost a race with a concurrent call for the same Telegram account - the unique
            // TelegramId key rejected our insert. Drop our attempt and use whichever row won.
            context.Entry(newUser).State = EntityState.Detached;
            context.Entry(newAccount).State = EntityState.Detached;

            return await context.TelegramAccounts
                .Where(x => x.TelegramId == telegramId)
                .Select(x => x.UserId)
                .SingleAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A new user with their own profile filled from the account they're created with - see
    /// <see cref="User.UserName"/>. Names longer than <see cref="User.NameMaxLength"/> are cut to it.
    /// </summary>
    private User CreateUser(string? userName, string? givenName, string? familyName)
    {
        givenName = TruncateName(givenName);
        familyName = TruncateName(familyName);
        var displayName = UserDisplayName.From(userName, givenName, familyName);

        return new User
        {
            Id = Guid.NewGuid(),
            CreatedAt = dateTimeProvider.UtcNow,
            UserName = userName,
            GivenName = givenName,
            FamilyName = familyName,
            DisplayName = displayName.DisplayName,
            Initials = displayName.Initials,
        };
    }

    private static string? TruncateName(string? name)
    {
        if (name is null || name.Length <= User.NameMaxLength)
        {
            return name;
        }

        // Don't cut an emoji (a surrogate pair) in half - a lone surrogate can't be stored (MIN-57).
        var length = char.IsHighSurrogate(name[User.NameMaxLength - 1])
            ? User.NameMaxLength - 1
            : User.NameMaxLength;

        return name[..length];
    }

    private static void ApplyProfile(TelegramAccount account, TelegramProfile profile)
    {
        account.TelegramUserName = profile.UserName;
        account.TelegramFirstName = profile.FirstName;
        account.TelegramLastName = profile.LastName;
        account.TelegramLanguageCode = profile.LanguageCode;
    }

    /// <summary>
    /// Google counterpart of <see cref="GetOrCreateUserIdAsync"/>, including its lost-race
    /// handling for two concurrent first logins with the same Google account.
    /// </summary>
    private async Task<Guid> GetOrCreateUserIdByGoogleAsync(
        ServiceId serviceId,
        string googleSubject,
        GoogleProfile profile,
        CancellationToken cancellationToken)
    {
        var existingAccount = await context.GoogleAccounts
            .SingleOrDefaultAsync(x => x.GoogleSubject == googleSubject, cancellationToken);

        if (existingAccount is not null)
        {
            ApplyProfile(existingAccount, profile);
            await context.SaveChangesAsync(cancellationToken);

            return existingAccount.UserId;
        }

        var hasSplitName = profile.GivenName is not null || profile.FamilyName is not null;
        var newUser = CreateUser(
            userName: null,
            givenName: hasSplitName ? profile.GivenName : profile.Name ?? profile.Email?.Split('@')[0],
            familyName: hasSplitName ? profile.FamilyName : null);
        var newAccount = new GoogleAccount
        {
            GoogleSubject = googleSubject,
            UserId = newUser.Id,
            CreatedAt = newUser.CreatedAt,
        };
        ApplyProfile(newAccount, profile);

        context.Users.Add(newUser);
        context.GoogleAccounts.Add(newAccount);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            metrics.RecordUserRegistered(IdentityMetrics.MethodGoogle, serviceId);
            return newUser.Id;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e))
        {
            // Lost a race with a concurrent call for the same Google account - the GoogleSubject
            // primary key rejected our insert. Drop our attempt and use whichever row won.
            context.Entry(newUser).State = EntityState.Detached;
            context.Entry(newAccount).State = EntityState.Detached;

            return await context.GoogleAccounts
                .Where(x => x.GoogleSubject == googleSubject)
                .Select(x => x.UserId)
                .SingleAsync(cancellationToken);
        }
    }

    private static void ApplyProfile(GoogleAccount account, GoogleProfile profile)
    {
        account.Email = profile.Email;
        account.Name = profile.Name;
        account.GivenName = profile.GivenName;
        account.FamilyName = profile.FamilyName;
    }

    /// <returns>The source stored on the user's row for the service - this call's, or the one that created the row.</returns>
    private async Task<string?> EnsureUserServiceRecordedAsync(
        Guid userId,
        ServiceId serviceId,
        SignUpAttribution signUp,
        CancellationToken cancellationToken)
    {
        var existing = await context.UserServices
            .Where(x => x.UserId == userId && x.ServiceId == serviceId)
            .Select(x => new { x.Source })
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            return existing.Source;
        }

        var resolved = SignUpSource.Resolve(signUp, signUpSourceOptions.Value);
        var row = new UserServiceEntity
        {
            UserId = userId,
            ServiceId = serviceId,
            FirstSeenAt = dateTimeProvider.UtcNow,
            // Only the first call from a service records where the user came from; later calls find the row above.
            Source = resolved.Source,
            ReferrerHost = resolved.ReferrerHost is { Length: > UserServiceEntity.ReferrerHostMaxLength } host
                ? host[..UserServiceEntity.ReferrerHostMaxLength]
                : resolved.ReferrerHost,
        };
        context.UserServices.Add(row);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            metrics.RecordServiceUserAdded(serviceId);

            return row.Source;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e))
        {
            // Lost a race with a concurrent call recording the same (UserId, ServiceId) pair - it's already
            // recorded, which is all this method promises; the winner's row has the source to return.
            context.Entry(row).State = EntityState.Detached;

            return await context.UserServices
                .Where(x => x.UserId == userId && x.ServiceId == serviceId)
                .Select(x => x.Source)
                .FirstAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Whether a failed save was a lost insert race - a unique key rejecting the row. Only those are
    /// retried; anything else (a value too long for its column, BRD-332) is a real error and must
    /// reach the caller, not be read as "someone else's row won" and fail later on a missing row.
    /// </summary>
    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    }
}

/// <summary>
/// The global user a create call resolved, and where they came to the calling service from as stored
/// (<see cref="UserServiceEntity.Source"/>) - the callers' copy of it should be this value.
/// </summary>
public sealed record ServiceUser(Guid UserId, string? Source);
