using MapDoc.Core.Models;
using MapDoc.Data.Auth;
using Microsoft.EntityFrameworkCore;

namespace MapDoc.Data.Services;

public enum UserAccessOutcome
{
    Allowed = 0,
    NeedsInitialAdminSetup = 1,
    NotAllowed = 2,
    Disabled = 3,
    PendingApproval = 4,
    Denied = 5
}

public sealed record UserAccessResolution(UserAccessOutcome Outcome, AppUser? User);

/// <summary>
/// Manages application users, allowlist verification, first-admin setup, and identity binding.
/// </summary>
public sealed class UserService(IDbContextFactory<MapDocDbContext> dbFactory)
{
    private static readonly TimeSpan LoginStampThreshold = TimeSpan.FromMinutes(5);

    public async Task SeedInitialAdminsAsync(string? initialAdminEmails, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(initialAdminEmails))
        {
            return;
        }

        var emails = initialAdminEmails
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (emails.Count == 0)
        {
            return;
        }

        await ExecuteInTransactionAsync(async (db, token) =>
        {
            var now = DateTime.UtcNow;
            var normalizedList = emails.Select(AppUser.NormalizeEmail).ToList();
            var existing = await db.Users
                .Where(u => normalizedList.Contains(u.NormalizedEmail))
                .ToDictionaryAsync(u => u.NormalizedEmail, token);

            foreach (var email in emails)
            {
                var trimmed = email.Trim();
                var normalized = AppUser.NormalizeEmail(trimmed);
                if (existing.TryGetValue(normalized, out var existingUser))
                {
                    var wasInactive = existingUser.AccessStatus != UserAccessStatus.Active;
                    if (existingUser.Role != UserRole.Admin || !existingUser.IsEnabled || wasInactive)
                    {
                        existingUser.AccessStatus = UserAccessStatus.Active;
                        existingUser.Role = UserRole.Admin;
                        existingUser.IsEnabled = true;
                        if (wasInactive)
                        {
                            existingUser.AccessReviewedAtUtc = now;
                            existingUser.AccessReviewedBy = "Configured";
                        }
                        existingUser.UpdatedAtUtc = now;
                    }
                }
                else
                {
                    db.Users.Add(new AppUser
                    {
                        Id = Guid.NewGuid(),
                        Email = trimmed,
                        NormalizedEmail = normalized,
                        DisplayName = trimmed,
                        IdentityProvider = "Configured",
                        Role = UserRole.Admin,
                        IsEnabled = true,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    });
                }
            }

            await db.SaveChangesAsync(token);
        }, ct);
    }

    public async Task<bool> HasAnyUsersAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AnyAsync(u => u.AccessStatus == UserAccessStatus.Active, ct);
    }

    public async Task<UserAccessResolution> ResolveAccessAsync(
        ExternalIdentityInfo identity,
        bool allowAnyAuthenticatedUser,
        CancellationToken ct = default)
    {
        await using var probeDb = await dbFactory.CreateDbContextAsync(ct);
        var strategy = probeDb.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var now = DateTime.UtcNow;

            var matched = await FindMatchedUserAsync(db, identity, ct);

            if (matched is not null)
            {
                if (matched.AccessStatus == UserAccessStatus.Denied)
                {
                    return new UserAccessResolution(UserAccessOutcome.Denied, matched);
                }

                bool dirty = false;

                if (matched.AccessStatus == UserAccessStatus.PendingApproval)
                {
                    if (!allowAnyAuthenticatedUser)
                    {
                        return new UserAccessResolution(UserAccessOutcome.PendingApproval, matched);
                    }

                    matched.AccessStatus = UserAccessStatus.Active;
                    matched.IsEnabled = true;
                    matched.AccessReviewedAtUtc = now;
                    matched.AccessReviewedBy = "AutoApproved";
                    dirty = true;
                }

                if (string.IsNullOrWhiteSpace(matched.ExternalSubjectId) && !string.IsNullOrWhiteSpace(identity.SubjectId))
                {
                    bool subjectTaken = await db.Users.AnyAsync(
                        u => u.Id != matched.Id && u.ExternalSubjectId == identity.SubjectId,
                        ct);
                    if (!subjectTaken)
                    {
                        matched.ExternalSubjectId = identity.SubjectId;
                        dirty = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(identity.DisplayName) &&
                    (string.IsNullOrWhiteSpace(matched.DisplayName) ||
                     string.Equals(matched.DisplayName, matched.Email, StringComparison.OrdinalIgnoreCase)) &&
                    !string.Equals(matched.DisplayName, identity.DisplayName, StringComparison.Ordinal))
                {
                    matched.DisplayName = identity.DisplayName;
                    dirty = true;
                }

                if (!string.IsNullOrWhiteSpace(identity.IdentityProvider) &&
                    !string.Equals(matched.IdentityProvider, identity.IdentityProvider, StringComparison.Ordinal))
                {
                    matched.IdentityProvider = identity.IdentityProvider;
                    dirty = true;
                }

                if (matched.LastLoginAtUtc is null || now - matched.LastLoginAtUtc.Value > LoginStampThreshold)
                {
                    matched.LastLoginAtUtc = now;
                    dirty = true;
                }

                if (dirty)
                {
                    matched.UpdatedAtUtc = now;
                    await db.SaveChangesAsync(ct);
                }

                return matched.IsEnabled
                    ? new UserAccessResolution(UserAccessOutcome.Allowed, matched)
                    : new UserAccessResolution(UserAccessOutcome.Disabled, matched);
            }

            if (!await db.Users.AnyAsync(u => u.AccessStatus == UserAccessStatus.Active, ct))
            {
                return new UserAccessResolution(UserAccessOutcome.NeedsInitialAdminSetup, null);
            }

            if (allowAnyAuthenticatedUser)
            {
                var created = BuildUserFromIdentity(identity, UserRole.User, now);
                db.Users.Add(created);
                await db.SaveChangesAsync(ct);
                return new UserAccessResolution(UserAccessOutcome.Allowed, created);
            }

            return new UserAccessResolution(UserAccessOutcome.NotAllowed, null);
        });
    }

    public async Task<(bool Claimed, AppUser? User, string? Error)> ClaimInitialAdminAsync(
        ExternalIdentityInfo identity,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            if (await db.Users.AnyAsync(u => u.AccessStatus == UserAccessStatus.Active, token))
            {
                return (false, (AppUser?)null, "An initial admin user has already been configured.");
            }

            var now = DateTime.UtcNow;
            var admin = BuildUserFromIdentity(identity, UserRole.Admin, now);
            db.Users.Add(admin);
            await db.SaveChangesAsync(token);
            return (true, admin, (string?)null);
        }, ct);
    }

    public async Task<List<AppUser>> GetUsersAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users
            .AsNoTracking()
            .Where(u => u.AccessStatus == UserAccessStatus.Active)
            .OrderByDescending(u => u.Role)
            .ThenBy(u => u.Email)
            .ToListAsync(ct);
    }

    public async Task<List<AppUser>> GetAccessRequestsAsync(UserAccessStatus status, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.Users
            .AsNoTracking()
            .Where(u => u.AccessStatus == status);

        return status == UserAccessStatus.PendingApproval
            ? await query.OrderByDescending(u => u.AccessRequestedAtUtc ?? u.CreatedAtUtc).ThenBy(u => u.Email).ToListAsync(ct)
            : await query.OrderByDescending(u => u.AccessReviewedAtUtc ?? u.UpdatedAtUtc).ThenBy(u => u.Email).ToListAsync(ct);
    }

    public async Task<(int PendingCount, int DeniedCount)> GetAccessRequestCountsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var pending = await db.Users.CountAsync(u => u.AccessStatus == UserAccessStatus.PendingApproval, ct);
        var denied = await db.Users.CountAsync(u => u.AccessStatus == UserAccessStatus.Denied, ct);
        return (pending, denied);
    }

    public async Task<(bool Success, AppUser? User, string? Error)> SubmitAccessRequestAsync(
        ExternalIdentityInfo identity,
        string? note,
        bool allowRequests,
        bool allowAnyAuthenticatedUser,
        CancellationToken ct = default)
    {
        if (!allowRequests || allowAnyAuthenticatedUser)
        {
            return (false, null, "Access requests are currently disabled.");
        }

        var cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (cleanNote is { Length: > 500 })
        {
            cleanNote = cleanNote[..500];
        }

        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var existing = await FindMatchedUserAsync(db, identity, token);
            if (existing is not null)
            {
                return existing.AccessStatus switch
                {
                    UserAccessStatus.Denied => (false, existing,
                        "Your access request was previously denied. You cannot apply again unless an administrator removes your denied record."),
                    UserAccessStatus.PendingApproval => (true, existing, (string?)null),
                    _ => (false, existing, existing.IsEnabled
                        ? "Your account already has access."
                        : "Your account has been disabled by an administrator.")
                };
            }

            if (!await db.Users.AnyAsync(u => u.AccessStatus == UserAccessStatus.Active, token))
            {
                return (false, (AppUser?)null, "Initial administrator setup is required before requesting access.");
            }

            var now = DateTime.UtcNow;
            var pending = BuildUserFromIdentity(identity, UserRole.User, now);
            pending.AccessStatus = UserAccessStatus.PendingApproval;
            pending.IsEnabled = true;
            pending.LastLoginAtUtc = null;
            pending.AccessRequestNote = cleanNote;
            pending.AccessRequestedAtUtc = now;

            db.Users.Add(pending);
            await db.SaveChangesAsync(token);
            return (true, pending, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, string? Error)> ApproveAccessRequestAsync(
        Guid userId,
        UserRole role,
        string? reviewedBy = null,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, token);
            if (user is null)
            {
                return (false, "User request not found.");
            }

            var now = DateTime.UtcNow;
            user.AccessStatus = UserAccessStatus.Active;
            user.Role = role;
            user.IsEnabled = true;
            user.AccessReviewedAtUtc = now;
            user.AccessReviewedBy = NormalizeReviewer(reviewedBy);
            user.UpdatedAtUtc = now;
            await db.SaveChangesAsync(token);
            return (true, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, string? Error)> DenyAccessRequestAsync(
        Guid userId,
        string? reviewedBy = null,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, token);
            if (user is null)
            {
                return (false, "User request not found.");
            }

            if (user.AccessStatus == UserAccessStatus.Active)
            {
                return (false, "Cannot deny an active user. Disable or remove them instead.");
            }

            if (user.AccessStatus == UserAccessStatus.Denied)
            {
                return (true, (string?)null);
            }

            var now = DateTime.UtcNow;
            user.AccessStatus = UserAccessStatus.Denied;
            user.IsEnabled = false;
            user.AccessReviewedAtUtc = now;
            user.AccessReviewedBy = NormalizeReviewer(reviewedBy);
            user.UpdatedAtUtc = now;
            await db.SaveChangesAsync(token);
            return (true, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, AppUser? User, string? Error)> AddAllowedUserAsync(
        string email,
        string displayName,
        UserRole role,
        string? reviewedBy = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return (false, null, "Email is required.");
        }

        var trimmedEmail = email.Trim();
        var normalized = AppUser.NormalizeEmail(trimmedEmail);
        var trimmedName = string.IsNullOrWhiteSpace(displayName) ? trimmedEmail : displayName.Trim();

        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var now = DateTime.UtcNow;
            var existing = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, token);
            if (existing is not null)
            {
                if (existing.AccessStatus == UserAccessStatus.Active)
                {
                    return (false, (AppUser?)null, $"A user with email '{trimmedEmail}' already exists.");
                }

                // Silently convert previously Denied or PendingApproval records into Active users
                existing.AccessStatus = UserAccessStatus.Active;
                existing.Role = role;
                existing.IsEnabled = true;
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    existing.DisplayName = displayName.Trim();
                }
                existing.AccessReviewedAtUtc = now;
                existing.AccessReviewedBy = NormalizeReviewer(reviewedBy);
                existing.UpdatedAtUtc = now;
                await db.SaveChangesAsync(token);
                return (true, existing, (string?)null);
            }

            var user = new AppUser
            {
                Id = Guid.NewGuid(),
                Email = trimmedEmail,
                NormalizedEmail = normalized,
                DisplayName = trimmedName,
                IdentityProvider = "Invited",
                Role = role,
                IsEnabled = true,
                AccessStatus = UserAccessStatus.Active,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            db.Users.Add(user);
            await db.SaveChangesAsync(token);
            return (true, user, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, string? Error)> UpdateUserRoleAsync(
        Guid userId,
        UserRole newRole,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, token);
            if (user is null)
            {
                return (false, "User not found.");
            }

            if (user.Role == newRole)
            {
                return (true, (string?)null);
            }

            if (user.Role == UserRole.Admin && user.IsEnabled && user.AccessStatus == UserAccessStatus.Active && newRole != UserRole.Admin)
            {
                var otherAdmins = await db.Users.CountAsync(
                    u => u.Id != userId && u.Role == UserRole.Admin && u.IsEnabled && u.AccessStatus == UserAccessStatus.Active,
                    token);
                if (otherAdmins == 0)
                {
                    return (false, "Cannot demote the last enabled Admin.");
                }
            }

            user.Role = newRole;
            user.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
            return (true, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, string? Error)> SetUserEnabledAsync(
        Guid userId,
        bool isEnabled,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, token);
            if (user is null)
            {
                return (false, "User not found.");
            }

            if (user.IsEnabled == isEnabled)
            {
                return (true, (string?)null);
            }

            if (!isEnabled && user.Role == UserRole.Admin && user.AccessStatus == UserAccessStatus.Active)
            {
                var otherAdmins = await db.Users.CountAsync(
                    u => u.Id != userId && u.Role == UserRole.Admin && u.IsEnabled && u.AccessStatus == UserAccessStatus.Active,
                    token);
                if (otherAdmins == 0)
                {
                    return (false, "Cannot disable the last enabled Admin.");
                }
            }

            user.IsEnabled = isEnabled;
            user.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
            return (true, (string?)null);
        }, ct);
    }

    public async Task<(bool Success, string? Error)> DeleteUserAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        return await ExecuteInTransactionAsync(async (db, token) =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, token);
            if (user is null)
            {
                return (true, (string?)null);
            }

            if (user.Role == UserRole.Admin && user.IsEnabled && user.AccessStatus == UserAccessStatus.Active)
            {
                var otherAdmins = await db.Users.CountAsync(
                    u => u.Id != userId && u.Role == UserRole.Admin && u.IsEnabled && u.AccessStatus == UserAccessStatus.Active,
                    token);
                if (otherAdmins == 0)
                {
                    return (false, "Cannot delete the last enabled Admin.");
                }
            }

            db.Users.Remove(user);
            await db.SaveChangesAsync(token);
            return (true, (string?)null);
        }, ct);
    }

    private static async Task<AppUser?> FindMatchedUserAsync(
        MapDocDbContext db,
        ExternalIdentityInfo identity,
        CancellationToken ct)
    {
        AppUser? matched = null;
        if (!string.IsNullOrWhiteSpace(identity.SubjectId))
        {
            matched = await db.Users.FirstOrDefaultAsync(u => u.ExternalSubjectId == identity.SubjectId, ct);
        }

        if (matched is null && !string.IsNullOrWhiteSpace(identity.Email))
        {
            var normalizedEmail = AppUser.NormalizeEmail(identity.Email);
            matched = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);
        }

        return matched;
    }

    private static string? NormalizeReviewer(string? reviewedBy)
    {
        if (string.IsNullOrWhiteSpace(reviewedBy))
        {
            return null;
        }

        var trimmed = reviewedBy.Trim();
        return trimmed.Length > 320 ? trimmed[..320] : trimmed;
    }

    private static AppUser BuildUserFromIdentity(ExternalIdentityInfo identity, UserRole role, DateTime now)
    {
        var email = !string.IsNullOrWhiteSpace(identity.Email)
            ? identity.Email.Trim()
            : (!string.IsNullOrWhiteSpace(identity.SubjectId)
                ? $"{identity.SubjectId.Trim()}@external.local"
                : $"{Guid.NewGuid():N}@external.local");

        return new AppUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = AppUser.NormalizeEmail(email),
            ExternalSubjectId = string.IsNullOrWhiteSpace(identity.SubjectId) ? null : identity.SubjectId.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(identity.DisplayName) ? email : identity.DisplayName.Trim(),
            IdentityProvider = identity.IdentityProvider,
            Role = role,
            IsEnabled = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            LastLoginAtUtc = now
        };
    }

    private async Task ExecuteInTransactionAsync(Func<MapDocDbContext, CancellationToken, Task> action, CancellationToken ct)
    {
        await using var probeDb = await dbFactory.CreateDbContextAsync(ct);
        var strategy = probeDb.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await action(db, ct);
            await tx.CommitAsync(ct);
        });
    }

    private async Task<T> ExecuteInTransactionAsync<T>(Func<MapDocDbContext, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await using var probeDb = await dbFactory.CreateDbContextAsync(ct);
        var strategy = probeDb.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var result = await action(db, ct);
            await tx.CommitAsync(ct);
            return result;
        });
    }
}
