using MesajlasmaApp.Data;
using MesajlasmaApp.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace MesajlasmaApp.Services;

/// <summary>Sunucudan istemcilere gerçek zamanlı olay gönderen yardımcı.</summary>
public sealed class ChatNotifier(IHubContext<ChatHub> hubContext)
{
    public Task SendToUsersAsync(IEnumerable<Guid> userIds, string method, object payload)
    {
        var ids = userIds.Distinct().Select(id => id.ToString()).ToList();
        return ids.Count == 0 ? Task.CompletedTask : hubContext.Clients.Users(ids).SendAsync(method, payload);
    }
}

public static class ChatQueries
{
    /// <summary>Kullanıcıyla en az bir sohbeti olan diğer kullanıcılar ve arkadaşları (çevrimiçi/profil bildirimleri için).</summary>
    public static async Task<List<Guid>> GetContactIdsAsync(AppDbContext db, Guid userId)
    {
        var chatContacts = await db.ConversationParticipants
            .Where(participant => participant.UserId != userId &&
                                  participant.Conversation.Participants.Any(other => other.UserId == userId))
            .Select(participant => participant.UserId)
            .Distinct()
            .ToListAsync();
        var friends = await GetFriendIdsAsync(db, userId);
        return chatContacts.Union(friends).ToList();
    }

    /// <summary>Kullanıcının kabul edilmiş arkadaşlarının ID'leri.</summary>
    public static Task<List<Guid>> GetFriendIdsAsync(AppDbContext db, Guid userId) =>
        db.Friendships
            .Where(friendship => friendship.Status == FriendshipStatus.Accepted &&
                                 (friendship.RequesterId == userId || friendship.AddresseeId == userId))
            .Select(friendship => friendship.RequesterId == userId ? friendship.AddresseeId : friendship.RequesterId)
            .ToListAsync();

    public static Task<bool> AreFriendsAsync(AppDbContext db, Guid userId, Guid otherId) =>
        db.Friendships.AnyAsync(friendship =>
            friendship.Status == FriendshipStatus.Accepted &&
            ((friendship.RequesterId == userId && friendship.AddresseeId == otherId) ||
             (friendship.RequesterId == otherId && friendship.AddresseeId == userId)));

    /// <summary>Kullanıcı sohbetin katılımcısıysa tüm katılımcıların ID'lerini, değilse null döndürür.</summary>
    public static async Task<List<Guid>?> GetParticipantIdsAsync(AppDbContext db, Guid conversationId, Guid userId)
    {
        var ids = await db.ConversationParticipants
            .Where(participant => participant.ConversationId == conversationId)
            .Select(participant => participant.UserId)
            .ToListAsync();
        return ids.Contains(userId) ? ids : null;
    }
}

