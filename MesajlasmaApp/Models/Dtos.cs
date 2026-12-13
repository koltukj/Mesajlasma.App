using MesajlasmaApp.Data;
using MesajlasmaApp.Services;

namespace MesajlasmaApp.Models;

// ---- İstekler ----
public sealed record RegisterRequest(string? DisplayName, string? Email, string? Password);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record UpdateProfileRequest(string? DisplayName, string? StatusMessage, bool IsInvisible);
public sealed record CreateConversationRequest(Guid UserId);
public sealed record SendMessageRequest(string? Content);
public sealed record EditMessageRequest(string? Content);
public sealed record CreateGroupRequest(string? Name, List<Guid>? MemberIds);
public sealed record RenameGroupRequest(string? Name);
public sealed record AddGroupMembersRequest(List<Guid>? UserIds);
public sealed record SendFriendRequestRequest(Guid UserId);

// ---- Yanıtlar ----
public sealed record MeDto(Guid Id, string DisplayName, string Email, string? AvatarUrl, string StatusMessage, bool IsInvisible);

/// <summary>Diğer kullanıcılar için görünen bilgiler. E-posta adresi gizlilik nedeniyle paylaşılmaz.</summary>
public sealed record UserDto(Guid Id, string DisplayName, string? AvatarUrl, string StatusMessage, bool IsOnline, DateTime? LastSeenAt);

public sealed record AttachmentDto(string Name, string Url, string ContentType, long Size, bool IsImage);

/// <param name="Status">Sadece kendi mesajlarınız için anlamlıdır: sent | delivered | read</param>
public sealed record MessageDto(
    Guid Id,
    Guid ConversationId,
    Guid SenderId,
    string Content,
    AttachmentDto? Attachment,
    DateTime SentAt,
    DateTime? EditedAt,
    bool IsDeleted,
    string Status);

/// <summary>Grup üyesi. Okundu/teslim zamanları gruptaki mesajların tik durumunu istemcide hesaplamak içindir.</summary>
public sealed record GroupMemberDto(UserDto User, bool IsAdmin, DateTime? LastDeliveredAt, DateTime? LastReadAt);

/// <param name="OtherUser">Sadece birebir sohbetlerde dolu.</param>
/// <param name="Name">Sadece grup sohbetlerinde dolu.</param>
/// <param name="Members">Sadece grup sohbetlerinde dolu (siz dahil tüm üyeler).</param>
/// <param name="CanSend">Mesaj gönderilebilir mi? Birebir sohbette sadece arkadaşsanız true; gruplarda her zaman true.</param>
public sealed record ConversationDto(
    Guid Id,
    bool IsGroup,
    string? Name,
    UserDto? OtherUser,
    List<GroupMemberDto>? Members,
    MessageDto? LastMessage,
    int UnreadCount,
    DateTime UpdatedAt,
    bool CanSend);

/// <summary>Kişi arama sonucu: kullanıcı bilgileri + sizinle arkadaşlık durumu.</summary>
/// <param name="FriendStatus">none | friends | outgoing (siz istek gönderdiniz) | incoming (size istek geldi)</param>
/// <param name="RequestId">Bekleyen bir istek varsa ID'si (kabul/iptal için).</param>
public sealed record SearchUserDto(
    Guid Id,
    string DisplayName,
    string? AvatarUrl,
    string StatusMessage,
    bool IsOnline,
    DateTime? LastSeenAt,
    string FriendStatus,
    Guid? RequestId);

public sealed record FriendRequestDto(Guid Id, UserDto User, DateTime CreatedAt);
public sealed record FriendRequestsDto(List<FriendRequestDto> Incoming, List<FriendRequestDto> Outgoing);

public sealed record ApiError(string Error);

public static class DtoMapper
{
    public static MeDto ToMe(User user) =>
        new(user.Id, user.DisplayName, user.Email, AvatarUrl(user), user.StatusMessage, user.IsInvisible);

    public static UserDto ToUser(User user, PresenceTracker presence)
    {
        // Görünmez moddaki kullanıcının çevrimiçi durumu ve son görülmesi gizlenir.
        var visible = !user.IsInvisible;
        return new UserDto(
            user.Id,
            user.DisplayName,
            AvatarUrl(user),
            user.StatusMessage,
            visible && presence.IsOnline(user.Id),
            visible ? user.LastSeenAt : null);
    }

    /// <param name="otherDeliveredAt">Karşı tarafın teslim aldığı son mesaj zamanı</param>
    /// <param name="otherReadAt">Karşı tarafın okuduğu son mesaj zamanı</param>
    public static MessageDto ToMessage(Message message, DateTime? otherDeliveredAt, DateTime? otherReadAt)
    {
        var status = otherReadAt >= message.SentAt ? "read"
            : otherDeliveredAt >= message.SentAt ? "delivered"
            : "sent";

        AttachmentDto? attachment = null;
        if (!message.IsDeleted && message.AttachmentFileName is not null)
        {
            attachment = new AttachmentDto(
                message.AttachmentName ?? "dosya",
                $"/api/files/{message.Id}",
                message.AttachmentContentType ?? "application/octet-stream",
                message.AttachmentSize ?? 0,
                FileStorage.IsImageContentType(message.AttachmentContentType));
        }

        return new MessageDto(
            message.Id,
            message.ConversationId,
            message.SenderId,
            message.IsDeleted ? string.Empty : message.Content,
            attachment,
            message.SentAt,
            message.EditedAt,
            message.IsDeleted,
            status);
    }

    /// <summary>
    /// Mesajı gönderen dışındaki tüm katılımcıların en eski teslim/okuma zamanını döndürür.
    /// Birebir sohbette bu karşı tarafın zamanıdır; grupta mesaj ancak herkes okuyunca "okundu" olur.
    /// </summary>
    public static MessageDto ToMessage(Message message, IReadOnlyCollection<ConversationParticipant> participants)
    {
        var recipients = participants.Where(participant => participant.UserId != message.SenderId).ToList();
        if (recipients.Count == 0) return ToMessage(message, null, null);

        DateTime? delivered = recipients.Any(item => item.LastDeliveredAt is null) ? null : recipients.Min(item => item.LastDeliveredAt);
        DateTime? read = recipients.Any(item => item.LastReadAt is null) ? null : recipients.Min(item => item.LastReadAt);
        return ToMessage(message, delivered, read);
    }

    public static GroupMemberDto ToGroupMember(ConversationParticipant participant, PresenceTracker presence) =>
        new(ToUser(participant.User, presence), participant.IsAdmin, participant.LastDeliveredAt, participant.LastReadAt);

    /// <param name="participants">Sohbetin tüm katılımcıları (User yüklü olmalı).</param>
    public static ConversationDto ToConversation(
        Conversation conversation, Guid currentUserId, IReadOnlyCollection<ConversationParticipant> participants,
        Message? lastMessage, int unreadCount, PresenceTracker presence, ISet<Guid> friendIds)
    {
        var last = lastMessage is null ? null : ToMessage(lastMessage, participants);

        if (conversation.IsGroup)
        {
            var members = participants
                .OrderByDescending(item => item.IsAdmin)
                .ThenBy(item => item.User.DisplayName)
                .Select(item => ToGroupMember(item, presence))
                .ToList();
            return new ConversationDto(conversation.Id, true, conversation.Name, null, members, last, unreadCount, conversation.UpdatedAt, true);
        }

        var other = participants.FirstOrDefault(item => item.UserId != currentUserId);
        return new ConversationDto(conversation.Id, false, null,
            other is null ? null : ToUser(other.User, presence), null, last, unreadCount, conversation.UpdatedAt,
            other is not null && friendIds.Contains(other.UserId));
    }

    public static SearchUserDto ToSearchUser(User user, PresenceTracker presence, string friendStatus, Guid? requestId)
    {
        var dto = ToUser(user, presence);
        return new SearchUserDto(dto.Id, dto.DisplayName, dto.AvatarUrl, dto.StatusMessage, dto.IsOnline, dto.LastSeenAt,
            friendStatus, requestId);
    }

    private static string? AvatarUrl(User user) =>
        user.AvatarFileName is null ? null : $"/api/avatars/{user.AvatarFileName}";
}

