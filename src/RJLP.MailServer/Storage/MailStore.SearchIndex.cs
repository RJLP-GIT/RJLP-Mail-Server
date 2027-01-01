namespace RJLP.MailServer.Storage;

/// <summary>
/// The index that makes searching mail quick. It holds the text of subjects, addresses, bodies and attachments
/// broken into runs of three characters, so that it finds any part of a word just as reading every message would.
/// <para>
/// Mail that arrived before the index existed is added a batch at a time in the background. Until that is done,
/// searches read every message as before.
/// </para>
/// </summary>
public sealed partial class MailStore
{
    private const string Indexed = "subject, sender, recipients, body_text, attach_text";

    private bool _searchable;
    private volatile bool _searchComplete;

    // A row is in the index if it has been caught up with, or arrived after the index was made.
    private static string Holds(string row) =>
        $"(SELECT {row}.id<=done OR {row}.id>ceiling FROM search_state WHERE id=1)";

    private void CreateSearchIndex()
    {
        try
        {
            _db.Transaction(() =>
            {
                if (_db.Query("SELECT COUNT(*) FROM sqlite_master WHERE name='message_words'", r => r.Long(0))[0] > 0) return;
                var held = $"INSERT INTO message_words(message_words, rowid, {Indexed}) " +
                           "VALUES('delete', old.id, old.subject, old.sender, old.recipients, old.body_text, old.attach_text);";
                var add = $"INSERT INTO message_words(rowid, {Indexed}) " +
                          "VALUES(new.id, new.subject, new.sender, new.recipients, new.body_text, new.attach_text);";
                _db.Script($"""
                    CREATE VIRTUAL TABLE message_words USING fts5({Indexed}, content='messages', content_rowid='id', tokenize='trigram');
                    CREATE TABLE IF NOT EXISTS search_state(id INTEGER PRIMARY KEY, done INTEGER NOT NULL, ceiling INTEGER NOT NULL);
                    INSERT OR REPLACE INTO search_state SELECT 1, 0, COALESCE(MAX(id),0) FROM messages;
                    CREATE TRIGGER message_words_added AFTER INSERT ON messages WHEN {Holds("new")} BEGIN {add} END;
                    CREATE TRIGGER message_words_removed AFTER DELETE ON messages WHEN {Holds("old")} BEGIN {held} END;
                    CREATE TRIGGER message_words_changed AFTER UPDATE OF {Indexed} ON messages WHEN {Holds("old")}
                      BEGIN {held} {add} END;
                    """);
            });
            _searchable = true;
            _searchComplete = _db.Query("SELECT done>=ceiling FROM search_state WHERE id=1", r => r.Long(0))[0] != 0;
        }
        catch (SqliteException)
        {
            // A system SQLite without full text search: searching still works, by reading every message.
            _searchable = false;
        }
    }

    /// <summary>True once every message is in the index.</summary>
    public bool SearchIndexReady => _searchable && _searchComplete;

    /// <summary>Adds up to this many older messages to the index. Returns how many; 0 when none are left.</summary>
    public int IndexForSearch(int most)
    {
        if (!_searchable || _searchComplete) return 0;
        return _db.Transaction(() =>
        {
            var (done, ceiling) = _db.Query("SELECT done, ceiling FROM search_state WHERE id=1", r => (r.Long(0), r.Long(1)))[0];
            var ids = _db.Query("SELECT id FROM messages WHERE id>? AND id<=? ORDER BY id LIMIT ?", r => r.Long(0), done, ceiling, most);
            var reached = ids.Count < most ? ceiling : ids[^1];
            _db.Execute($"INSERT INTO message_words(rowid, {Indexed}) SELECT id, {Indexed} FROM messages WHERE id>? AND id<=?", done, reached);
            _db.Execute("UPDATE search_state SET done=? WHERE id=1", reached);
            if (reached >= ceiling) _searchComplete = true;
            return ids.Count;
        });
    }

    /// <summary>Takes the index out of a copy of a database, which makes its own again when next opened.</summary>
    internal static void RemoveSearchIndex(SqliteDb db) => db.Script("""
        DROP TRIGGER IF EXISTS message_words_added;
        DROP TRIGGER IF EXISTS message_words_removed;
        DROP TRIGGER IF EXISTS message_words_changed;
        DROP TABLE IF EXISTS message_words;
        DROP TABLE IF EXISTS search_state;
        """);
}
