namespace RJLP.MailServer.Storage;

/// <summary>What the message list does to a whole folder, and which messages carry files.</summary>
public sealed partial class MailStore
{
    // Whether a message has attachments is worked out when first asked, so old mail needs no conversion.
    private void CreateListSchema()
    {
        Column("messages", "has_files", "INTEGER");
        Column("messages", "receipt_done", "INTEGER NOT NULL DEFAULT 0");
    }

    /// <summary>Whether the reader has already answered a request for a read receipt.</summary>
    public bool ReceiptAnswered(long userId, long id) =>
        _db.Query("SELECT receipt_done FROM messages WHERE user_id=? AND id=?", r => r.Int(0), userId, id).FirstOrDefault() != 0;

    /// <summary>Remembers that answer. False if it had been given already.</summary>
    public bool AnswerReceipt(long userId, long id) =>
        _db.Execute("UPDATE messages SET receipt_done=1 WHERE user_id=? AND id=? AND receipt_done=0", userId, id) > 0;

    /// <summary>Marks everything in a folder read. Returns how many were unread.</summary>
    public int MarkFolderRead(long userId, long folderId)
    {
        var changed = _db.Execute("UPDATE messages SET is_read=1 WHERE user_id=? AND folder_id=? AND is_read=0", userId, folderId);
        if (changed > 0) Notify(userId);
        return changed;
    }

    /// <summary>The messages of a folder that have attachments; "look" decides for those not yet known.</summary>
    public HashSet<long> MessagesWithFiles(long userId, long folderId, Func<byte[], bool> look)
    {
        foreach (var id in _db.Query("SELECT id FROM messages WHERE user_id=? AND folder_id=? AND has_files IS NULL",
                     r => r.Long(0), userId, folderId))
            if (GetRaw(userId, id) is { } raw)
                _db.Execute("UPDATE messages SET has_files=? WHERE id=?", look(raw) ? 1 : 0, id);
        return _db.Query("SELECT id FROM messages WHERE user_id=? AND folder_id=? AND has_files=1", r => r.Long(0), userId, folderId)
            .ToHashSet();
    }
}
