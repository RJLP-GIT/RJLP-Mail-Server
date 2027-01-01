using RJLP.MailServer.Storage;

namespace MailServerTests;

public sealed class SearchIndexTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("search-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string File_ => Path.Combine(_folder, "mail.db");

    private static (User User, long Inbox) Setup(MailStore store)
    {
        var user = store.CreateUser("a@example.test", "A", "x");
        return (user, store.FolderOfType(user.Id, FolderType.Inbox).Id);
    }

    [Theory]
    [InlineData("roofing", 1)]
    [InlineData("OOFIN", 1)]      // any part of a word, whatever the case
    [InlineData("ro", 1)]         // too short for the index: every message is read
    [InlineData("ÜBER", 1)]
    [InlineData("say \"hi\"", 1)]
    [InlineData("a OR b*", 0)]    // what looks like a query is only text
    [InlineData("chimney", 0)]
    public void FindsAnyPartOfTheText(string wanted, int found)
    {
        using var store = new MailStore(File_);
        var (user, inbox) = Setup(store);
        store.AddMessage(user.Id, inbox, TestServer.Message("Roofing quote", "We say \"hi\" über alles"));
        Assert.True(store.SearchIndexReady);
        Assert.Equal(found, store.Search(user.Id, wanted, null, 10).Count);
    }

    [Fact]
    public void FollowsDeletionAndCatchesUpWithOlderMail()
    {
        User user;
        long inbox, older, gone;
        using (var store = new MailStore(File_))
        {
            (user, inbox) = Setup(store);
            older = store.AddMessage(user.Id, inbox, TestServer.Message("ancient history"));
            for (var i = 0; i < 5; i++) store.AddMessage(user.Id, inbox, TestServer.Message($"filler {i}"));
            gone = store.AddMessage(user.Id, inbox, TestServer.Message("ancient ruin"));
        }
        // As a database from before the index.
        using (var db = new SqliteDb(File_)) MailStore.RemoveSearchIndex(db);

        using var again = new MailStore(File_);
        Assert.False(again.SearchIndexReady);
        Assert.Equal(2, again.Search(user.Id, "ancient", null, 10).Count);
        Assert.Equal(3, again.IndexForSearch(3));
        // Changes while catching up, to mail on both sides of where it has got to.
        again.DeleteMessage(user.Id, gone);
        again.AddMessage(user.Id, inbox, TestServer.Message("ancient newcomer"));
        while (again.IndexForSearch(3) > 0) { }
        Assert.True(again.SearchIndexReady);
        Assert.Equal(2, again.Search(user.Id, "ancient", null, 10).Count);
        again.DeleteMessage(user.Id, older);
        Assert.Single(again.Search(user.Id, "ancient", null, 10));
        again.DeleteUser(user.Id);
        using var check = new SqliteDb(File_);
        check.Script("INSERT INTO message_words(message_words, rank) VALUES('integrity-check', 1)");
    }
}
