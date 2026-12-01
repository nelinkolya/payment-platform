using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Notifications;
using Payment.Application.Persistence;

namespace Payment.Api.Live;

/// <summary>
/// Live updates for the dashboard (phase 7b, ADR 0018): each connection joins its partner's group and receives
/// <c>changed</c> hints ({ kinds: ["payments", "obligations"] }) when that partner's data changed. Hints, not
/// data: the client refetches what it shows. The partner comes in the query string (a browser cannot send custom
/// headers on a WebSocket); like the X-Partner-Id header, a simulated identity (spec §5).
/// </summary>
public sealed class NotificationsHub(PaymentsDbContext db) : Hub
{
    public const string Path = "/hubs/notifications";
    public const string ChangedMethod = "changed";

    public static string GroupOf(int partnerId) => $"partner:{partnerId}";

    public override async Task OnConnectedAsync()
    {
        var code = Context.GetHttpContext()?.Request.Query["partner"].ToString().Trim() ?? "";
        var partnerId = await db
            .Partners.AsNoTracking()
            .Where(p => p.Code == code)
            .Select(p => (int?)p.Id)
            .SingleOrDefaultAsync(Context.ConnectionAborted);
        if (partnerId is null)
        {
            Context.Abort(); // unknown partner: no group, no hints
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupOf(partnerId.Value), Context.ConnectionAborted);
        await base.OnConnectedAsync();
    }

    /// <summary>The payload of <see cref="ChangedMethod"/>: the kinds as lower-case names.</summary>
    public static object Payload(ChangeKinds kinds) =>
        new
        {
            kinds = Enum.GetValues<ChangeKinds>()
                .Where(k => k != ChangeKinds.None && kinds.HasFlag(k))
                .Select(k => k.ToString().ToLowerInvariant())
                .ToArray(),
        };
}
