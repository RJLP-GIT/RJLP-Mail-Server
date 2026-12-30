using RJLP.MailServer.Mail;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Admin;

/// <summary>A mailbox here and the sign-in for it on the other server.</summary>
public sealed record MigrationRow(string? Mailbox, string? Login, string? Password);
/// <summary>Mailboxes to copy from one server.</summary>
public sealed record MigrationRequest(string? Host, int Port, string? Security, bool AcceptAnyCertificate, MigrationRow[]? Rows);

/// <summary>Copying mail in from another server. Full administrators only.</summary>
public static partial class AdminApi
{
    private static void MapMigration(RouteGroupBuilder api)
    {
        api.MapGet("/migrations", (Migration migration) => Results.Json(migration.Jobs()));

        api.MapPost("/migrations", (MigrationRequest request, HttpContext http, Migration migration, MailStore store) =>
        {
            var host = request.Host?.Trim() ?? "";
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return Fail("Enter the name of the other server.");
            if (request.Port is < 1 or > 65535 || request.Security is not ("ssl" or "starttls")) return Fail("Choose the port and encryption.");
            var rows = request.Rows ?? [];
            if (rows.Length is 0 or > 200) return Fail("Give one line for each mailbox, up to 200.");
            // All lines are checked before any is started.
            var found = new List<(User User, MigrationRow Row)>();
            foreach (var row in rows)
            {
                if (store.FindUser(row.Mailbox?.Trim() ?? "") is not { } user) return Fail($"No such mailbox here: {row.Mailbox}");
                if (string.IsNullOrWhiteSpace(row.Login) || string.IsNullOrEmpty(row.Password)) return Fail($"Give the sign-in and password for {user.Email}.");
                found.Add((user, row));
            }
            var source = new MigrationSource(host, request.Port, request.Security, request.AcceptAnyCertificate);
            foreach (var (user, row) in found) migration.Start(user, source, row.Login!.Trim(), row.Password!);
            Audit(http, $"started copying mail from {host} for {found.Count} mailbox(es)");
            return Results.Json(Done);
        });

        api.MapDelete("/migrations/{id:long}", (long id, Migration migration) =>
            migration.Stop(id) ? Results.Json(Done) : Fail("That has finished already.", 404));
    }
}
