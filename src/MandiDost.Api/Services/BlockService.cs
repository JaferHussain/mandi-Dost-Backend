using MandiDost.Api.Common;
using MandiDost.Api.Data;
using MandiDost.Api.DTOs;
using MandiDost.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace MandiDost.Api.Services;

public interface IBlockService
{
    Task BlockAsync(int userId, int otherId, CancellationToken ct = default);
    Task UnblockAsync(int userId, int otherId, CancellationToken ct = default);
    Task<IReadOnlyList<BlockedUserDto>> ListAsync(int userId, CancellationToken ct = default);
    Task<bool> BlockedEitherWayAsync(int a, int b, CancellationToken ct = default);
    /// <summary>Throws 403 <c>blocked</c> when either person blocked the other.</summary>
    Task EnsureNotBlockedAsync(int a, int b, CancellationToken ct = default);
}

/// <summary>
/// "Block this person" (required by Google Play for apps where people post and chat).
/// Blocking works both ways and the other person is not told; to them it simply looks like no answer.
/// </summary>
public class BlockService(AppDbContext db, TimeProvider clock) : IBlockService
{
    public const int MaxBlocks = 500;

    public async Task BlockAsync(int userId, int otherId, CancellationToken ct = default)
    {
        if (otherId == userId) throw new BadRequestException(ErrorCodes.BlockSelf, "You can't block yourself.");
        if (!await db.Users.AnyAsync(u => u.Id == otherId, ct))
            throw new NotFoundException(ErrorCodes.UserNotFound, "User not found.");
        if (await db.UserBlocks.AnyAsync(b => b.BlockerId == userId && b.BlockedId == otherId, ct)) return;
        if (await db.UserBlocks.CountAsync(b => b.BlockerId == userId, ct) >= MaxBlocks)
            throw new BadRequestException(ErrorCodes.Validation, "Too many blocked people.");

        db.UserBlocks.Add(new UserBlock { BlockerId = userId, BlockedId = otherId, CreatedAtUtc = clock.GetUtcNow().UtcDateTime });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Pressed twice at the same moment: already blocked, which is what was wanted.
            db.ChangeTracker.Clear();
            if (!await db.UserBlocks.AnyAsync(b => b.BlockerId == userId && b.BlockedId == otherId, ct)) throw;
        }
    }

    public async Task UnblockAsync(int userId, int otherId, CancellationToken ct = default) =>
        await db.UserBlocks.Where(b => b.BlockerId == userId && b.BlockedId == otherId).ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<BlockedUserDto>> ListAsync(int userId, CancellationToken ct = default) =>
        await db.UserBlocks.AsNoTracking().Where(b => b.BlockerId == userId)
            .OrderByDescending(b => b.CreatedAtUtc)
            .Select(b => new BlockedUserDto(b.BlockedId, b.Blocked.FullName, b.CreatedAtUtc))
            .ToListAsync(ct);

    public Task<bool> BlockedEitherWayAsync(int a, int b, CancellationToken ct = default) =>
        db.UserBlocks.AnyAsync(x => (x.BlockerId == a && x.BlockedId == b) || (x.BlockerId == b && x.BlockedId == a), ct);

    public async Task EnsureNotBlockedAsync(int a, int b, CancellationToken ct = default)
    {
        if (await BlockedEitherWayAsync(a, b, ct))
            throw new ForbiddenException(ErrorCodes.Blocked, "You can't contact this person.");
    }
}
