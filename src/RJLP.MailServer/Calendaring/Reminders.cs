using RJLP.MailServer.Admin;
using RJLP.MailServer.Eas;
using RJLP.MailServer.Storage;

namespace RJLP.MailServer.Calendaring;

/// <summary>Something to be reminded of now.</summary>
public sealed record Reminder(string Key, string Title, string Detail, DateTime? Start);

/// <summary>Appointments whose reminder time has come, and tasks due today.</summary>
public static class Reminders
{
    /// <summary>What is due for a mailbox; "today" is the reader's date as yyyy-MM-dd.</summary>
    public static List<Reminder> Due(MailStore store, long userId, string? today)
    {
        var now = DateTime.UtcNow;
        var due = new List<Reminder>();
        foreach (var folder in store.Folders(userId))
        {
            var kind = FolderType.KindOf(folder.Type);
            if (kind is not (FolderKind.Calendar or FolderKind.Tasks)) continue;
            foreach (var item in store.Items(userId, folder.Id))
            {
                var fields = PimData.Parse(item.Data);
                if (kind == FolderKind.Tasks)
                {
                    var task = PimForms.ReadTask(fields);
                    if (!task.Complete && task.DueDate is not null && task.DueDate == today)
                        due.Add(new Reminder($"task-{item.Id}-{today}", task.Subject ?? "", "Due today", null));
                    continue;
                }
                var form = PimForms.ReadEvent(fields);
                if (form.ReminderMinutes is not { } minutes) continue;
                var ahead = TimeSpan.FromMinutes(Math.Clamp(minutes, 0, 40320));
                foreach (var (start, _, _) in Recurrence.Occurrences(fields, now.AddMinutes(-5), now + ahead + TimeSpan.FromMinutes(1)))
                    if (start - ahead <= now.AddMinutes(1) && start >= now.AddMinutes(-5))
                        due.Add(new Reminder($"event-{item.Id}-{start.Ticks}", form.Subject ?? "", form.Location ?? "",
                            DateTime.SpecifyKind(start, DateTimeKind.Utc)));
            }
        }
        return due;
    }
}
