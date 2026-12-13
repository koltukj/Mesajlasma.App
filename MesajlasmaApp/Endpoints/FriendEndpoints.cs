using MesajlasmaApp.Data;
using MesajlasmaApp.Infrastructure;
using MesajlasmaApp.Models;
using MesajlasmaApp.Services;
using Microsoft.EntityFrameworkCore;

namespace MesajlasmaApp.Endpoints;

/// <summary>
/// Arkadaşlık istekleri. Birebir mesajlaşma için iki kullanıcının arkadaş olması gerekir.
/// Her değişiklikte ilgili iki kullanıcıya "FriendsChanged" olayı gönderilir; istemci listeleri yeniler.
/// </summary>
public static class FriendEndpoints
{
    public static void MapFriendEndpoints(this IEndpointRouteBuilder app)
    {
        var friends = app.MapGroup("/api/friends").RequireAuthorization();
        friends.MapGet("/", GetFriendsAsync);
        friends.MapDelete("/{friendId:guid}", RemoveFriendAsync);
        friends.MapGet("/requests", GetRequestsAsync);
        friends.MapPost("/requests", SendRequestAsync).RequireRateLimiting(RateLimits.FriendRequests);
        friends.MapPost("/requests/{requestId:guid}/accept", AcceptRequestAsync);
        friends.MapPost("/requests/{requestId:guid}/reject", RejectRequestAsync);
        friends.MapDelete("/requests/{requestId:guid}", CancelRequestAsync);
    }

    private static async Task<IResult> GetFriendsAsync(HttpContext httpContext, AppDbContext db, PresenceTracker presence)
    {
        var userId = httpContext.User.GetUserId();
        var friendIds = await ChatQueries.GetFriendIdsAsync(db, userId);
        var users = await db.Users.AsNoTracking()
            .Where(user => friendIds.Contains(user.Id))
            .OrderBy(user => user.DisplayName)
            .ToListAsync();
        return Results.Ok(users.Select(user => DtoMapper.ToUser(user, presence)));
    }

    private static async Task<IResult> GetRequestsAsync(HttpContext httpContext, AppDbContext db, PresenceTracker presence)
    {
        var userId = httpContext.User.GetUserId();
        var pending = await db.Friendships.AsNoTracking()
            .Include(friendship => friendship.Requester)
            .Include(friendship => friendship.Addressee)
            .Where(friendship => friendship.Status == FriendshipStatus.Pending &&
                                 (friendship.RequesterId == userId || friendship.AddresseeId == userId))
            .OrderByDescending(friendship => friendship.CreatedAt)
            .ToListAsync();

        var incoming = pending
            .Where(friendship => friendship.AddresseeId == userId)
            .Select(friendship => new FriendRequestDto(friendship.Id, DtoMapper.ToUser(friendship.Requester, presence), friendship.CreatedAt))
            .ToList();
        var outgoing = pending
            .Where(friendship => friendship.RequesterId == userId)
            .Select(friendship => new FriendRequestDto(friendship.Id, DtoMapper.ToUser(friendship.Addressee, presence), friendship.CreatedAt))
            .ToList();

        return Results.Ok(new FriendRequestsDto(incoming, outgoing));
    }

    private static async Task<IResult> SendRequestAsync(
        SendFriendRequestRequest request, HttpContext httpContext, AppDbContext db, PresenceTracker presence, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        if (request.UserId == userId)
            return Results.BadRequest(new ApiError("Kendinize arkadaşlık isteği gönderemezsiniz"));

        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == request.UserId);
        if (target is null)
            return Results.NotFound(new ApiError("Kullanıcı bulunamadı"));

        var existing = await FindBetweenAsync(db, userId, request.UserId);
        if (existing is not null)
        {
            if (existing.Status == FriendshipStatus.Accepted)
                return Results.BadRequest(new ApiError("Zaten arkadaşsınız"));
            if (existing.RequesterId == userId)
                return Results.BadRequest(new ApiError("Bu kişiye zaten istek gönderdiniz"));

            // Karşı taraf size zaten istek göndermişse, sizin isteğiniz onu kabul etmek anlamına gelir.
            return await AcceptAsync(db, presence, notifier, existing);
        }

        var friendship = new Friendship
        {
            RequesterId = userId,
            AddresseeId = request.UserId,
            Status = FriendshipStatus.Pending,
        };
        db.Friendships.Add(friendship);

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // İki taraf aynı anda istek gönderirse benzersiz indeks çakışabilir.
            return Results.Conflict(new ApiError("Bu kişiyle zaten bekleyen bir istek var"));
        }

        var me = await db.Users.AsNoTracking().FirstAsync(user => user.Id == userId);
        await notifier.SendToUsersAsync([request.UserId], "FriendsChanged",
            new { type = "request", user = DtoMapper.ToUser(me, presence) });
        await notifier.SendToUsersAsync([userId], "FriendsChanged",
            new { type = "sent", user = DtoMapper.ToUser(target, presence) });

        return Results.Ok(new { status = "outgoing", requestId = friendship.Id });
    }

    private static async Task<IResult> AcceptRequestAsync(
        Guid requestId, HttpContext httpContext, AppDbContext db, PresenceTracker presence, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var friendship = await db.Friendships.FirstOrDefaultAsync(item =>
            item.Id == requestId && item.AddresseeId == userId && item.Status == FriendshipStatus.Pending);
        if (friendship is null)
            return Results.NotFound(new ApiError("İstek bulunamadı"));

        return await AcceptAsync(db, presence, notifier, friendship);
    }

    private static async Task<IResult> RejectRequestAsync(
        Guid requestId, HttpContext httpContext, AppDbContext db, PresenceTracker presence, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var friendship = await db.Friendships.FirstOrDefaultAsync(item =>
            item.Id == requestId && item.AddresseeId == userId && item.Status == FriendshipStatus.Pending);
        if (friendship is null)
            return Results.NotFound(new ApiError("İstek bulunamadı"));

        db.Friendships.Remove(friendship);
        await db.SaveChangesAsync();

        // Reddedilen kişiye ayrıca bildirim/uyarı gösterilmez; sadece listesi güncellenir.
        await notifier.SendToUsersAsync([friendship.RequesterId, userId], "FriendsChanged", new { type = "rejected" });
        return Results.NoContent();
    }

    private static async Task<IResult> CancelRequestAsync(
        Guid requestId, HttpContext httpContext, AppDbContext db, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var friendship = await db.Friendships.FirstOrDefaultAsync(item =>
            item.Id == requestId && item.RequesterId == userId && item.Status == FriendshipStatus.Pending);
        if (friendship is null)
            return Results.NotFound(new ApiError("İstek bulunamadı"));

        db.Friendships.Remove(friendship);
        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync([friendship.AddresseeId, userId], "FriendsChanged", new { type = "cancelled" });
        return Results.NoContent();
    }

    /// <summary>Arkadaşlıktan çıkarır. Eski sohbet silinmez ama tekrar arkadaş olana kadar mesaj gönderilemez.</summary>
    private static async Task<IResult> RemoveFriendAsync(
        Guid friendId, HttpContext httpContext, AppDbContext db, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var friendship = await FindBetweenAsync(db, userId, friendId);
        if (friendship is null || friendship.Status != FriendshipStatus.Accepted)
            return Results.NotFound(new ApiError("Bu kişi arkadaş listenizde değil"));

        db.Friendships.Remove(friendship);
        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync([friendId, userId], "FriendsChanged", new { type = "removed" });
        return Results.NoContent();
    }

    private static async Task<IResult> AcceptAsync(
        AppDbContext db, PresenceTracker presence, ChatNotifier notifier, Friendship friendship)
    {
        friendship.Status = FriendshipStatus.Accepted;
        friendship.RespondedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var users = await db.Users.AsNoTracking()
            .Where(user => user.Id == friendship.RequesterId || user.Id == friendship.AddresseeId)
            .ToListAsync();
        var requester = users.First(user => user.Id == friendship.RequesterId);
        var addressee = users.First(user => user.Id == friendship.AddresseeId);

        // İsteği gönderen "X isteğinizi kabul etti" bildirimini görür.
        await notifier.SendToUsersAsync([requester.Id], "FriendsChanged",
            new { type = "accepted", user = DtoMapper.ToUser(addressee, presence) });
        await notifier.SendToUsersAsync([addressee.Id], "FriendsChanged",
            new { type = "you-accepted", user = DtoMapper.ToUser(requester, presence) });

        return Results.Ok(new { status = "friends" });
    }

    private static Task<Friendship?> FindBetweenAsync(AppDbContext db, Guid userId, Guid otherId) =>
        db.Friendships.FirstOrDefaultAsync(friendship =>
            (friendship.RequesterId == userId && friendship.AddresseeId == otherId) ||
            (friendship.RequesterId == otherId && friendship.AddresseeId == userId));
}
