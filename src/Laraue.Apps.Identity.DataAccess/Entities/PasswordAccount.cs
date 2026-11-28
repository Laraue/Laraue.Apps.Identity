using System.ComponentModel.DataAnnotations;

namespace Laraue.Apps.Identity.DataAccess.Entities;

/// <summary>
/// Links an email/password sign-in to a global <see cref="User"/> - the password counterpart of
/// <see cref="TelegramAccount"/>/<see cref="GoogleAccount"/> (BRD-383). Keyed by <see cref="Email"/>,
/// stored lower-cased. Only the password's hash is kept. This service doesn't know who sets the
/// password or why: the calling service does (Boards sets its app review accounts' passwords from
/// its own config).
/// </summary>
public class PasswordAccount
{
    public const int EmailMaxLength = 320;

    [MaxLength(EmailMaxLength)]
    public required string Email { get; set; }

    public Guid UserId { get; set; }

    public User? User { get; set; }

    /// <summary>
    /// ASP.NET Core Identity's <c>PasswordHasher</c> output (PBKDF2 with a salt, format version in the
    /// first byte).
    /// </summary>
    [MaxLength(512)]
    public required string PasswordHash { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime PasswordChangedAt { get; set; }
}
