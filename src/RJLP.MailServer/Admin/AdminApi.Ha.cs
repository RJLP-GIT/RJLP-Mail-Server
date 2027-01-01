using RJLP.MailServer.Replication;

namespace RJLP.MailServer.Admin;

/// <summary>The standby server to connect to, and the code it showed.</summary>
public sealed record StandbyConnect(string? Address, string? Code);

/// <summary>Making this server a standby.</summary>
public sealed record StandbySetup(string? TakeoverPassword, int Port, string? Password);

/// <summary>High availability. Full administrators of the server only.</summary>
public static partial class AdminApi
{
    private static void MapHighAvailability(RouteGroupBuilder api)
    {
        IResult? Refused(ServerOptions options) => options.IsSite
            ? Fail("That concerns the whole server, which the super administrator looks after.", 403) : null;

        api.MapGet("/ha", (ServerOptions options, Replicator replica) =>
        {
            if (Refused(options) is { } no) return no;
            var state = replica.State;
            return Results.Json(new
            {
                link = replica.Link.ToString(), replica.Problem, replica.LastSync, replica.NotCopied,
                state.Address, state.Port, state.Alone, state.EverInSync, state.TookOver, accepting = replica.CanAccept
            });
        });

        api.MapPost("/ha/connect", (StandbyConnect request, HttpContext http, ServerOptions options, Replicator replica) =>
        {
            if (Refused(options) is { } no) return no;
            replica.Connect(request.Address ?? "", request.Code ?? "");
            Audit(http, $"paired the standby server {request.Address}");
            return Results.Json(Done);
        });

        api.MapPost("/ha/alone", (HttpContext http, ServerOptions options, Replicator replica) =>
        {
            if (Refused(options) is { } no) return no;
            replica.CarryOnAlone();
            Audit(http, "chose to carry on without the standby server");
            return Results.Json(Done);
        });

        api.MapDelete("/ha", (HttpContext http, ServerOptions options, Replicator replica) =>
        {
            if (Refused(options) is { } no) return no;
            replica.Remove();
            Audit(http, "removed the standby server");
            return Results.Json(Done);
        });

        api.MapPost("/ha/standby", (StandbySetup request, HttpContext http, ServerOptions options, AdminSessions sessions, Authenticator auth,
            AdminControl control) =>
        {
            if (Refused(options) is { } no) return no;
            // It stops serving mail and what it holds is put aside: not something to do on an unattended screen.
            if (Confirm(http, sessions, auth, request.Password) is { } refused) return refused;
            var code = ReplicationListener.MakeStandby(options, request.TakeoverPassword ?? "", request.Port);
            Audit(http, "made this server a standby");
            control.Restart();
            return Results.Json(new { code });
        });
    }
}
