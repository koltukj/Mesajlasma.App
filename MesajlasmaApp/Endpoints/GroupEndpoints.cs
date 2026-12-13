using MesajlasmaApp.Data;
using MesajlasmaApp.Infrastructure;
using MesajlasmaApp.Models;
using MesajlasmaApp.Services;
using Microsoft.EntityFrameworkCore;

namespace MesajlasmaApp.Endpoints;

/// <summary>
/// Grup sohbeti yönetimi. Gruplar normal sohbetlerle aynı tabloları kullanır (Conversation.IsGroup = true),
/// bu yüzden mesaj gönderme, dosya ekleme, okundu bilgisi ve arama için mevcut /api/conversations uçları kullanılır.
/// </summary>
public static class GroupEndpoints
{
    public static void MapGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/api/groups").RequireAuthorization();
        groups.MapPost("/", CreateGroupAsync);
        groups.MapPut("/{conversationId:guid}", RenameGroupAsync);
        groups.MapPost("/{conversationId:guid}/members", AddMembersAsync);
        groups.MapDelete("/{conversationId:guid}/members/{memberId:guid}", RemoveMemberAsync);
    }

    private static async Task<IResult> CreateGroupAsync(
        CreateGroupRequest request, HttpContext httpContext, AppDbContext db, PresenceTracker presence, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();

        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > Limits.GroupName)
            return Results.BadRequest(new ApiError($"Grup adı 1-{Limits.GroupName} karakter olmalı"));

        var memberIds = (request.MemberIds ?? new List<Guid>()).Where(id => id != userId).Distinct().ToList();
        if (memberIds.Count == 0)
            return Results.BadRequest(new ApiError("Gruba en az bir kişi ekleyin"));
        if (memberIds.Count + 1 > Limits.GroupMaxMembers)
            return Results.BadRequest(new ApiError($"Bir grupta en fazla {Limits.GroupMaxMembers} kişi olabilir"));

        var friendIds = (await ChatQueries.GetFriendIdsAsync(db, userId)).ToHashSet();
        if (!memberIds.All(friendIds.Contains))
            return Results.BadRequest(new ApiError("Gruba sadece arkadaşlarınızı ekleyebilirsiniz"));

        var now = DateTime.UtcNow;
        var conversation = new Conversation
        {
            IsGroup = true,
            Name = name,
            CreatedById = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        conversation.Participants.Add(new ConversationParticipant { UserId = userId, IsAdmin = true, LastDeliveredAt = now, LastReadAt = now });
        foreach (var memberId in memberIds)
        {
            conversation.Participants.Add(new ConversationParticipant { UserId = memberId });
        }

        db.Conversations.Add(conversation);
        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync(memberIds.Append(userId), "GroupUpdated", new { conversationId = conversation.Id });

        var dto = (await ChatEndpoints.BuildConversationDtosAsync(db, userId, [conversation.Id], presence)).First();
        return Results.Ok(dto);
    }

    private static async Task<IResult> RenameGroupAsync(
        Guid conversationId, RenameGroupRequest request, HttpContext httpContext, AppDbContext db, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var (group, me, error) = await LoadGroupAsync(db, conversationId, userId);
        if (group is null) return error!;
        if (!me!.IsAdmin)
            return Results.Json(new ApiError("Bu işlemi sadece grup yöneticileri yapabilir"), statusCode: StatusCodes.Status403Forbidden);

        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > Limits.GroupName)
            return Results.BadRequest(new ApiError($"Grup adı 1-{Limits.GroupName} karakter olmalı"));

        group.Name = name;
        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync(group.Participants.Select(item => item.UserId), "GroupUpdated", new { conversationId });
        return Results.NoContent();
    }

    private static async Task<IResult> AddMembersAsync(
        Guid conversationId, AddGroupMembersRequest request, HttpContext httpContext, AppDbContext db, ChatNotifier notifier)
    {
        var userId = httpContext.User.GetUserId();
        var (group, me, error) = await LoadGroupAsync(db, conversationId, userId);
        if (group is null) return error!;
        if (!me!.IsAdmin)
            return Results.Json(new ApiError("Bu işlemi sadece grup yöneticileri yapabilir"), statusCode: StatusCodes.Status403Forbidden);

        var currentIds = group.Participants.Select(item => item.UserId).ToHashSet();
        var newIds = (request.UserIds ?? new List<Guid>()).Distinct().Where(id => !currentIds.Contains(id)).ToList();
        if (newIds.Count == 0)
            return Results.BadRequest(new ApiError("Eklenecek yeni kişi seçilmedi"));
        if (currentIds.Count + newIds.Count > Limits.GroupMaxMembers)
            return Results.BadRequest(new ApiError($"Bir grupta en fazla {Limits.GroupMaxMembers} kişi olabilir"));

        var friendIds = (await ChatQueries.GetFriendIdsAsync(db, userId)).ToHashSet();
        if (!newIds.All(friendIds.Contains))
            return Results.BadRequest(new ApiError("Gruba sadece arkadaşlarınızı ekleyebilirsiniz"));

        // Yeni üyeler eski mesajları görebilir ama hepsi "okunmamış" olarak sayılmaz.
        var now = DateTime.UtcNow;
        foreach (var newId in newIds)
        {
            group.Participants.Add(new ConversationParticipant
            {
                ConversationId = conversationId,
                UserId = newId,
                LastDeliveredAt = now,
                LastReadAt = now,
            });
        }

        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync(group.Participants.Select(item => item.UserId), "GroupUpdated", new { conversationId });
        return Results.NoContent();
    }

    /// <summary>Yönetici bir üyeyi çıkarır veya kullanıcı kendi ID'siyle çağırarak gruptan ayrılır.</summary>
    private static async Task<IResult> RemoveMemberAsync(
        Guid conversationId, Guid memberId, HttpContext httpContext, AppDbContext db, ChatNotifier notifier, FileStorage storage)
    {
        var userId = httpContext.User.GetUserId();
        var (group, me, error) = await LoadGroupAsync(db, conversationId, userId);
        if (group is null) return error!;

        var isLeaving = memberId == userId;
        if (!isLeaving && !me!.IsAdmin)
            return Results.Json(new ApiError("Bu işlemi sadece grup yöneticileri yapabilir"), statusCode: StatusCodes.Status403Forbidden);

        var target = group.Participants.FirstOrDefault(item => item.UserId == memberId);
        if (target is null)
            return Results.NotFound(new ApiError("Bu kişi grupta değil"));

        group.Participants.Remove(target);
        db.ConversationParticipants.Remove(target);

        // Grupta kimse kalmadıysa grubu ve eklerini tamamen sil.
        if (group.Participants.Count == 0)
        {
            var files = await db.Messages
                .Where(message => message.ConversationId == conversationId && message.AttachmentFileName != null)
                .Select(message => message.AttachmentFileName)
                .ToListAsync();
            db.Conversations.Remove(group);
            await db.SaveChangesAsync();
            foreach (var file in files)
            {
                storage.Delete(FileKind.Attachment, file);
            }

            await notifier.SendToUsersAsync([memberId], "GroupRemoved", new { conversationId, left = true });
            return Results.NoContent();
        }

        // Son yönetici ayrıldıysa grup yöneticisiz kalmasın: kalan ilk üyeyi yönetici yap.
        if (!group.Participants.Any(item => item.IsAdmin))
        {
            group.Participants.First().IsAdmin = true;
        }

        await db.SaveChangesAsync();

        await notifier.SendToUsersAsync([memberId], "GroupRemoved", new { conversationId, left = isLeaving });
        await notifier.SendToUsersAsync(group.Participants.Select(item => item.UserId), "GroupUpdated", new { conversationId });
        return Results.NoContent();
    }

    private static async Task<(Conversation? Group, ConversationParticipant? Me, IResult? Error)> LoadGroupAsync(
        AppDbContext db, Guid conversationId, Guid userId)
    {
        var group = await db.Conversations
            .Include(conversation => conversation.Participants)
            .FirstOrDefaultAsync(conversation => conversation.Id == conversationId && conversation.IsGroup);

        var me = group?.Participants.FirstOrDefault(item => item.UserId == userId);
        if (group is null || me is null)
            return (null, null, Results.NotFound(new ApiError("Grup bulunamadı")));

        return (group, me, null);
    }
}
