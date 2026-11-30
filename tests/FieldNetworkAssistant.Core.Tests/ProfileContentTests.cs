using System.IO.Compression;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.Core.Tests;

public sealed class FileLibraryTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private FileLibrary Library() => new(_dir.File("Files"));

    private string Source(string name, string content = "data")
    {
        var path = _dir.File("source/" + name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Folders_and_several_files_with_comments_are_ordinary_files()
    {
        var library = Library();
        var (switches, error) = library.CreateFolder(string.Empty, "Switches");
        Assert.Null(error);
        var (cfg, _) = library.CreateFolder(switches!, "CFG");

        var (added, problem) = library.Add(cfg!, [Source("core.cfg"), Source("access.cfg")], "before the change");

        Assert.Equal((2, null), (added, problem));
        var rows = library.List(cfg!);
        Assert.Equal(["access.cfg", "core.cfg"], rows.Select(r => r.Name));
        Assert.All(rows, r => Assert.Equal("before the change", r.Comment));
        var path = Path.Combine(_dir.Path, "Files", "Switches", "CFG", "core.cfg");
        Assert.Equal(path, rows[1].FullPath);
        Assert.Equal("data", File.ReadAllText(path));
        Assert.Equal("before the change", File.ReadAllText(path + ".txt").Trim());
    }

    [Fact]
    public void A_comment_is_a_text_file_beside_the_file_and_is_not_listed_on_its_own()
    {
        var library = Library();
        library.Add(string.Empty, [Source("fw.bin"), Source("readme.txt")]);

        // Written by hand in Explorer.
        File.WriteAllText(_dir.File("Files/fw.bin.txt"), "Прошивка 2.1");
        Assert.Equal(["fw.bin", "readme.txt"], library.List().Select(r => r.Name));
        Assert.Equal("Прошивка 2.1", library.List()[0].Comment);

        Assert.Null(library.SetComment("fw.bin", "  "));
        Assert.False(File.Exists(_dir.File("Files/fw.bin.txt")));
        Assert.Equal(string.Empty, library.List()[0].Comment);
    }

    [Fact]
    public void Renaming_and_deleting_take_the_comment_along()
    {
        var library = Library();
        library.Add(string.Empty, [Source("a.cfg")], "note");

        Assert.Null(library.Rename("a.cfg", "b.cfg"));
        Assert.Equal(("b.cfg", "note"), (library.List()[0].Name, library.List()[0].Comment));
        Assert.Null(library.Rename("b.cfg", "B.cfg"));
        Assert.Equal("B.cfg", library.List()[0].Name);

        Assert.Null(library.Delete("B.cfg"));
        Assert.Empty(Directory.GetFileSystemEntries(_dir.File("Files")));
    }

    [Fact]
    public void Nothing_is_overwritten_and_a_folder_keeps_its_tree()
    {
        var library = Library();
        var first = Source("a.cfg", "one");
        library.Add(string.Empty, [first]);
        File.WriteAllText(first, "two");
        library.Add(string.Empty, [first]);
        Assert.Equal(["a (2).cfg", "a.cfg"], library.List().Select(r => r.Name).Order());
        Assert.Equal("one", File.ReadAllText(_dir.File("Files/a.cfg")));

        Source("tree/sub/deep.txt");
        Assert.Equal(1, library.Add(string.Empty, [_dir.File("source/tree")]).Added);
        Assert.True(File.Exists(_dir.File("Files/tree/sub/deep.txt")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    public void Paths_outside_the_library_are_refused(string path)
    {
        var library = Library();
        File.WriteAllText(_dir.File("outside"), "keep");

        Assert.Null(library.Resolve(path));
        Assert.NotNull(library.Delete(path));
        Assert.NotNull(library.SetComment(path, "x"));
        Assert.Empty(library.List(path));
        Assert.True(File.Exists(_dir.File("outside")));
    }

    [Fact]
    public void Names_that_windows_refuses_are_changed_and_a_folder_does_not_swallow_itself()
    {
        var library = Library();
        Assert.Equal("FW_ 2", library.CreateFolder(string.Empty, "FW: 2").RelativePath);
        Assert.NotNull(library.CreateFolder(string.Empty, "FW_ 2").Error);
        Assert.NotNull(library.CreateFolder(string.Empty, " ").Error);
        var (added, error) = library.Add("FW_ 2", [_dir.File("Files")]);
        Assert.Equal(0, added);
        Assert.NotNull(error);
    }
}

public sealed class ProfileChatTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Notes_are_text_files_with_their_attachments_beside_them()
    {
        var chat = new ProfileChat(_dir.File("Chat"));
        var backup = _dir.File("router.rsc");
        File.WriteAllText(backup, "config");
        var other = _dir.File("ap.cfg");
        File.WriteAllText(other, "config");
        var yesterday = DateTimeOffset.Now.AddDays(-1);

        var (first, _) = chat.Post("Заменил коммутатор\nв шкафу 2", [], yesterday);
        var (second, error) = chat.Post("Бекапы", [backup, other]);

        Assert.Null(error);
        var messages = chat.Messages();
        Assert.Equal([first, second], messages.Select(m => m.Id));
        Assert.Contains("в шкафу 2", messages[0].Text);
        Assert.False(messages[0].IsEdited && messages[1].IsEdited);
        Assert.Equal(["ap.cfg", "router.rsc"], messages[1].Attachments.Select(a => a.Name));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "Chat", second + " files", "router.rsc")));
        Assert.Contains("Бекапы", File.ReadAllText(Path.Combine(_dir.Path, "Chat", second + ".txt")));

        Assert.Null(chat.Edit(first!, "Заменил два коммутатора"));
        Assert.Contains("два", chat.Messages()[0].Text);
        Assert.NotNull(chat.Edit(first!, " "));
        Assert.Null(chat.Delete(second!));
        Assert.Single(chat.Messages());
        Assert.True(File.Exists(backup));
    }

    [Fact]
    public void Empty_notes_and_foreign_identifiers_are_refused()
    {
        var chat = new ProfileChat(_dir.File("Chat"));
        Assert.NotNull(chat.Post("  ").Error);
        Assert.NotNull(chat.Post("x", [_dir.File("missing.bin")]).Error);
        Assert.NotNull(chat.Delete("../x"));
        Assert.NotNull(chat.Edit("nothing", "x"));

        // A note that is only files.
        File.WriteAllText(_dir.File("a.bin"), "x");
        var (id, error) = chat.Post(string.Empty, [_dir.File("a.bin")]);
        Assert.Null(error);
        Assert.Single(chat.Messages().Single(m => m.Id == id).Attachments);
    }

    [Fact]
    public void Two_notes_in_the_same_second_stay_apart()
    {
        var chat = new ProfileChat(_dir.File("Chat"));
        var now = DateTimeOffset.Now;
        Assert.NotEqual(chat.Post("one", [], now).Id, chat.Post("two", [], now).Id);
        Assert.Equal(2, chat.Messages().Count);
    }
}

public sealed class ProgramBackupTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void Everything_comes_back_on_another_computer_in_the_same_hierarchy()
    {
        var old = _dir.File("old");
        Write(old, "settings.json", """{ "Language": "Russian" }""");
        Write(old, "Profiles/Plant/Settings/profile.json", "{}");
        Write(old, "Profiles/Plant/Files/Switches/FW/image.bin", "firmware");
        Write(old, "Profiles/Plant/Files/Switches/FW/image.bin.txt", "comment");
        Write(old, "Profiles/Plant/Chat/2026-11-30 10-00-00.txt", "note");
        Directory.CreateDirectory(Path.Combine(old, "Profiles/Plant/Files/Empty"));
        Write(old, "snmp-mibs.json", "{}");
        Write(old, "Session/session.json", "working copy");
        Write(old, "logs/app.log", "log");
        var zip = _dir.File("backup.zip");

        Assert.Null(ProgramBackup.Create(old, zip, "test", cancellationToken: Ct));

        var (manifest, error) = ProgramBackup.Inspect(zip);
        Assert.Null(error);
        Assert.Equal(1, manifest!.Profiles);

        var fresh = _dir.File("new");
        Write(fresh, "settings.json", "own");
        Write(fresh, "Profiles/Other/Settings/profile.json", "{}");
        var (previous, problem) = ProgramBackup.Restore(fresh, zip, cancellationToken: Ct);

        Assert.Null(problem);
        Assert.Equal("firmware", File.ReadAllText(Path.Combine(fresh, "Profiles/Plant/Files/Switches/FW/image.bin")));
        Assert.Equal("comment", File.ReadAllText(Path.Combine(fresh, "Profiles/Plant/Files/Switches/FW/image.bin.txt")));
        Assert.Equal("note", File.ReadAllText(Path.Combine(fresh, "Profiles/Plant/Chat/2026-11-30 10-00-00.txt")));
        Assert.True(Directory.Exists(Path.Combine(fresh, "Profiles/Plant/Files/Empty")));
        Assert.Contains("Russian", File.ReadAllText(Path.Combine(fresh, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(fresh, "Profiles/Other")));
        Assert.False(Directory.Exists(Path.Combine(fresh, "Session")));
        Assert.False(Directory.Exists(Path.Combine(fresh, "logs")));

        // What was there before is kept.
        Assert.Equal("own", File.ReadAllText(Path.Combine(previous!, "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(previous!, "Profiles/Other")));
        Assert.False(Directory.Exists(Path.Combine(fresh, "Restore.tmp")));
    }

    [Theory]
    [InlineData("Profiles/../../escape.txt")]
    [InlineData("../escape.txt")]
    [InlineData("C:/escape.txt")]
    [InlineData("other/file.txt")]
    [InlineData("Profiles\\..\\..\\escape.txt")]
    public void A_backup_with_foreign_entries_changes_nothing(string entry)
    {
        var zip = _dir.File("bad.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry(ProgramBackup.ManifestName).Open()))
            {
                writer.Write("""{ "Format": "vmvfna-backup" }""");
            }

            using var other = new StreamWriter(archive.CreateEntry(entry).Open());
            other.Write("x");
        }

        var data = _dir.File("data");
        Write(data, "Profiles/Mine/Settings/profile.json", "{}");

        var (previous, error) = ProgramBackup.Restore(data, zip, cancellationToken: Ct);

        Assert.Null(previous);
        Assert.NotNull(error);
        Assert.True(Directory.Exists(Path.Combine(data, "Profiles/Mine")));
        Assert.Empty(Directory.GetFiles(_dir.Path, "escape.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public void Other_files_are_refused()
    {
        File.WriteAllText(_dir.File("junk.zip"), "junk");
        Assert.NotNull(ProgramBackup.Inspect(_dir.File("junk.zip")).Error);
        using (var archive = ZipFile.Open(_dir.File("plain.zip"), ZipArchiveMode.Create))
        {
            archive.CreateEntry("settings.json");
        }

        Assert.NotNull(ProgramBackup.Restore(_dir.File("data"), _dir.File("plain.zip"), cancellationToken: Ct).Error);
        Directory.CreateDirectory(_dir.File("data/Profiles"));
        Assert.NotNull(ProgramBackup.Create(_dir.File("data"), _dir.File("data/Profiles/inside.zip"), "test", cancellationToken: Ct));
    }
}
