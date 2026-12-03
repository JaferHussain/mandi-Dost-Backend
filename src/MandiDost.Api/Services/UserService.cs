using MandiDost.Api.Auth;
using MandiDost.Api.Common;
using MandiDost.Api.Data;
using MandiDost.Api.DTOs;
using MandiDost.Api.Services.Sms;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MandiDost.Api.Services;

public interface IUserService
{
    Task<UserDto> GetMeAsync(int userId, CancellationToken ct = default);
    Task<UserDto> UpdateMeAsync(int userId, UpdateProfileRequest request, CancellationToken ct = default);
    Task ChangePasswordAsync(int userId, ChangePasswordRequest request, CancellationToken ct = default);
    Task<OtpSentResponse> SendPhoneCodeAsync(int userId, CancellationToken ct = default);
    Task<UserDto> VerifyPhoneAsync(int userId, VerifyPhoneRequest request, CancellationToken ct = default);
    Task DeleteAccountAsync(int userId, DeleteAccountRequest request, CancellationToken ct = default);
}

public class UserService(AppDbContext db, IPasswordService passwords, IOtpService otp, TimeProvider clock, ILogger<UserService> log) : IUserService
{
    /// <summary>Shown wherever a deleted account appears (old chats, reviews).</summary>
    public const string DeletedUserName = "حذف شدہ صارف";

    /// <summary>Sends a code to the account's own number, to prove it belongs to this person.</summary>
    public async Task<OtpSentResponse> SendPhoneCodeAsync(int userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        if (user.PhoneVerified) throw new ConflictException(ErrorCodes.AlreadyVerified, "This number is already verified.");
        var sent = await otp.SendAsync(user.PhoneNumber, OtpPurpose.VerifyPhone, ct);
        return new OtpSentResponse(sent.ExpiresInSeconds, sent.ResendInSeconds, sent.DevCode);
    }

    public async Task<UserDto> VerifyPhoneAsync(int userId, VerifyPhoneRequest request, CancellationToken ct = default)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        if (!user.PhoneVerified)
        {
            otp.Verify(user.PhoneNumber, OtpPurpose.VerifyPhone, request.Code);
            user.PhoneVerified = true;
            user.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }
        return await GetMeAsync(userId, ct);
    }

    /// <summary>
    /// Deletes the account at the person's request (Google Play requires this inside the app).
    /// Personal data is wiped: name, number, CNIC, profile, business details, favourites, alerts and sessions.
    /// Their ads are taken down, open requirements closed and pending offers withdrawn. The number can sign up again.
    /// Chats and reviews stay for the other person, shown under "حذف شدہ صارف", so their history makes sense.
    /// </summary>
    public async Task DeleteAccountAsync(int userId, DeleteAccountRequest request, CancellationToken ct = default)
    {
        var user = await db.Users.Include(u => u.Profile).FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        if (passwords.Verify(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
            throw new BadRequestException(ErrorCodes.WrongPassword, "Password is incorrect.");

        var now = clock.GetUtcNow().UtcDateTime;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // The account: nothing left that identifies the person; can never log in again
            user.FullName = DeletedUserName;
            user.PhoneNumber = $"x{user.Id}"; // frees the real number for a new sign-up
            user.Cnic = null;
            user.PhoneVerified = false;
            user.IsActive = false;
            user.Role = Entities.UserRole.User;
            user.PasswordHash = passwords.Hash(user, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            user.UpdatedAtUtc = now;
            if (user.Profile is { } p)
            {
                p.Bio = null; p.AvatarUrl = null; p.WhatsAppNumber = null; p.ShowPhoneNumber = false; p.LocationId = null;
            }
            await db.SaveChangesAsync(ct);

            await db.BusinessProfiles.Where(b => b.UserId == userId).ExecuteDeleteAsync(ct);
            await db.Favorites.Where(f => f.UserId == userId).ExecuteDeleteAsync(ct);
            await db.UserBlocks.Where(b => b.BlockerId == userId).ExecuteDeleteAsync(ct);
            await db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);
            await db.NotificationSettings.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
            await db.RefreshTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);

            // Their ads come down; requirements close; offers they made are withdrawn
            await db.Listings.Where(l => l.SellerId == userId && l.Status != Entities.ListingStatus.Removed && l.Status != Entities.ListingStatus.Sold)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, Entities.ListingStatus.Removed), ct);
            await db.PurchaseRequests.Where(r => r.BuyerId == userId && r.Status == Entities.RequestStatus.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, Entities.RequestStatus.Closed), ct);
            await db.RequestOffers.Where(o => o.SellerId == userId && o.Status == Entities.OfferStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, Entities.OfferStatus.Withdrawn), ct);

            await tx.CommitAsync(ct);
        });
        log.LogInformation("User {UserId} deleted their account", userId);
    }

    public async Task<UserDto> GetMeAsync(int userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking()
            .Include(u => u.Profile).ThenInclude(p => p!.Location)
            .FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        return user.ToDto();
    }

    public async Task<UserDto> UpdateMeAsync(int userId, UpdateProfileRequest request, CancellationToken ct = default)
    {
        var user = await db.Users.Include(u => u.Profile)
            .FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        var profile = user.Profile ??= new Entities.UserProfile { UserId = userId };

        if (request.LocationId is { } locId && !await db.Locations.AnyAsync(l => l.Id == locId && l.IsActive, ct))
            throw new BadRequestException(ErrorCodes.LocationNotFound, "Unknown location.");

        // Only fields that were sent are changed.
        if (request.FullName is not null) user.FullName = request.FullName.Trim();
        if (request.Bio is not null) profile.Bio = string.IsNullOrWhiteSpace(request.Bio) ? null : request.Bio.Trim();
        if (request.LocationId is not null) profile.LocationId = request.LocationId;
        if (request.WhatsAppNumber is not null) profile.WhatsAppNumber = PhoneNumber.Normalize(request.WhatsAppNumber);
        if (request.ShowPhoneNumber is not null) profile.ShowPhoneNumber = request.ShowPhoneNumber.Value;
        if (request.PreferredLanguage is not null) profile.PreferredLanguage = request.PreferredLanguage;
        user.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(ct);
        return await GetMeAsync(userId, ct);
    }

    public async Task ChangePasswordAsync(int userId, ChangePasswordRequest request, CancellationToken ct = default)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct)
            ?? throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");

        if (passwords.Verify(user, user.PasswordHash, request.CurrentPassword) == PasswordVerificationResult.Failed)
            throw new BadRequestException(ErrorCodes.WrongPassword, "Current password is incorrect.");
        if (passwords.IsTooWeak(request.NewPassword))
            throw new BadRequestException("weak_password", "This password is too easy to guess. Choose a different one.");

        var now = clock.GetUtcNow().UtcDateTime;
        user.PasswordHash = passwords.Hash(user, request.NewPassword);
        user.UpdatedAtUtc = now;
        await db.SaveChangesAsync(ct);

        // Sign out every device so a stolen session can't continue.
        await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAtUtc, now), ct);
    }
}
