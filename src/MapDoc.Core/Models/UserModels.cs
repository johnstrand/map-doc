namespace MapDoc.Core.Models;

/// <summary>
/// Authorization role assigned to an application user.
/// </summary>
public enum UserRole
{
    User = 0,
    Admin = 1
}

/// <summary>
/// Approval lifecycle state for a user record in the <c>Users</c> table.
/// </summary>
public enum UserAccessStatus
{
    Active = 0,
    PendingApproval = 1,
    Denied = 2
}

/// <summary>
/// Registered application user used for allowlist, role enforcement, access requests, and identity binding.
/// </summary>
public sealed class AppUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string? ExternalSubjectId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string IdentityProvider { get; set; } = string.Empty;
    public UserRole Role { get; set; } = UserRole.User;
    public bool IsEnabled { get; set; } = true;
    public UserAccessStatus AccessStatus { get; set; } = UserAccessStatus.Active;
    public string? AccessRequestNote { get; set; }
    public DateTime? AccessRequestedAtUtc { get; set; }
    public DateTime? AccessReviewedAtUtc { get; set; }
    public string? AccessReviewedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAtUtc { get; set; }

    public static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();
}
