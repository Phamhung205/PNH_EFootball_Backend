using Appwebbongda.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System;
using System.Runtime.Remoting.Contexts;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Appwebbongda.Hubs
{
    /// <summary>Ten group - dung chung cho hub va controller.</summary>
    public static class RealtimeGroups
    {
        public static string Tournament(int id) => $"t-{id}"; // ti so, lich, bang xep hang, knockout
        public static string Chat(int id) => $"c-{id}";       // chat cua giai
    }

    /// <summary>
    /// Hub realtime. Client ket noi toi /hubs/realtime.
    /// - JoinTournament: CONG KHAI (ai cung xem duoc ti so truc tiep).
    /// - JoinChat: phai dang nhap + co quyen vao chat (giong ChatController.CanAccessChat).
    /// Server -> client:
    ///   "TournamentUpdated" { tournamentId, kind }   (kind = "matches" | "knockout")
    ///   "ReceiveMessage"    { id, userId, userName, avatarUrl, content, createdAt }
    ///   "MessageDeleted"    { id }
    /// </summary>
    public class RealtimeHub : Hub
    {
        private readonly AppDbContext _db;

        public RealtimeHub(AppDbContext db) { _db = db; }

        public Task JoinTournament(int tournamentId) =>
            Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.Tournament(tournamentId));

        public Task LeaveTournament(int tournamentId) =>
            Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Tournament(tournamentId));

        [Authorize]
        public async Task<bool> JoinChat(int tournamentId)
        {
            var sub = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? Context.User?.FindFirstValue("sub");
            if (!int.TryParse(sub, out var userId)) return false;

            if (!await CanAccessChat(tournamentId, userId)) return false;

            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.Chat(tournamentId));
            return true;
        }

        public Task LeaveChat(int tournamentId) =>
            Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Chat(tournamentId));

        // Cung logic voi ChatController.CanAccessChat
        private async Task<bool> CanAccessChat(int tournamentId, int userId)
        {
            var role = Context.User?.FindFirstValue(ClaimTypes.Role) ?? "User";
            if (string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase)) return true;

            var t = await _db.Tournaments.AsNoTracking()
                .Where(x => x.TournamentId == tournamentId)
                .Select(x => new { x.CreatedByUserId })
                .FirstOrDefaultAsync();
            if (t != null && t.CreatedByUserId == userId) return true;

            return await _db.Registrations.AsNoTracking()
                .AnyAsync(r => r.TournamentId == tournamentId && r.UserId == userId);
        }
    }
}
// dòng này viết thêm để deploy 
// viết thêm để build northflank
