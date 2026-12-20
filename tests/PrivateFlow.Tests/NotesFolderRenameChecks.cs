using PrivateFlow.Core;
using static Harness;

static class NotesFolderRenameChecks
{
    const string PreviousTitle = "Weekly sync";
    const string NewTitle = "Planning";
    const string UserNote = "My own note";

    static MeetingDocument Meeting(string title = PreviousTitle) => new()
    {
        Title = title,
        Started = new DateTimeOffset(new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local)),
        Status = "Complete",
        Segments = [new() { Start = 5, End = 8, Speaker = "Ben", Text = "I'll send the report tomorrow." }]
    };

    static string Candidate(string folder, MeetingDocument document, int number = 1) =>
        Path.Combine(folder, NotesFolder.FileStem(document) + (number == 1 ? ".md" : $" ({number}).md"));

    static void WithFolders(Action<string, string> check)
    {
        var temporary = Directory.CreateTempSubdirectory("PrivateFlow-rename-");
        try
        {
            var notes = temporary.CreateSubdirectory("notes").FullName;
            var data = temporary.CreateSubdirectory("data").FullName;
            check(notes, data);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    static (string Path, string Content)[] Snapshot(string folder) =>
        Directory.GetFiles(folder).Order(StringComparer.Ordinal)
            .Select(path => (path, Convert.ToHexString(File.ReadAllBytes(path)))).ToArray();

    static string? InvalidOperationMessage(Action action)
    {
        try { action(); }
        catch (InvalidOperationException exception) { return exception.Message; }
        return null;
    }

    static bool HasNotes(string path, MeetingDocument document) =>
        File.Exists(path) && File.ReadAllText(path) == NotesFolder.Content(document);

    public static void Verify()
    {
        WithFolders((folder, data) =>
        {
            var refusedFolder = Directory.CreateDirectory(Path.Combine(data, "notes")).FullName;
            var document = Meeting();
            var oldPath = Candidate(refusedFolder, document);
            File.WriteAllText(oldPath, NotesFolder.Content(document));
            var before = Snapshot(refusedFolder);
            document.Title = NewTitle;

            var refusal = NotesFolder.Refusal(refusedFolder, data);
            var message = InvalidOperationMessage(() => NotesFolder.Rename(document, PreviousTitle, refusedFolder, data));
            Check(refusal is not null && message == refusal && Snapshot(refusedFolder).SequenceEqual(before),
                "rename refuses a notes folder inside the data root before touching the old notes");
        });

        WithFolders((folder, data) =>
        {
            var missing = Path.Combine(folder, "missing");
            var refusal = NotesFolder.Refusal(missing, data);
            var message = InvalidOperationMessage(() => NotesFolder.Rename(Meeting(NewTitle), PreviousTitle, missing, data));
            Check(refusal is not null && message == refusal && !Directory.EnumerateFileSystemEntries(folder).Any(),
                "rename refuses a missing folder even without an old file and creates nothing");
        });

        WithFolders((folder, data) =>
        {
            var result = NotesFolder.Rename(Meeting(NewTitle), PreviousTitle, folder, data);
            Check(result is null && !Directory.EnumerateFileSystemEntries(folder).Any(),
                "rename returns null and creates nothing when there are no old notes");
        });

        WithFolders((folder, data) =>
        {
            var document = Meeting();
            File.WriteAllText(Candidate(folder, document), UserNote);
            NotesFolder.Write(Meeting(), folder, data);
            document.Title = NewTitle;
            NotesFolder.Write(document, folder, data);
            document.Segments[0].Text = "I'll send the report on Friday.";
            var before = Snapshot(folder);

            var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
            Check(result is null && Snapshot(folder).SequenceEqual(before),
                "old files of the user and another meeting cannot trigger rename, even when the new title already has notes");
        });

        // The Windows pure suite also runs without permission to create file symbolic links.
        if (!OperatingSystem.IsWindows())
        {
            WithFolders((folder, data) =>
            {
                var document = Meeting();
                var target = Path.Combine(data, "target.md");
                var content = NotesFolder.Content(document);
                File.WriteAllText(target, content);
                var oldPath = Candidate(folder, document);
                File.CreateSymbolicLink(oldPath, target);
                document.Title = NewTitle;

                var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
                Check(result is null && new FileInfo(oldPath).LinkTarget == target && File.ReadAllText(target) == content
                    && Directory.GetFileSystemEntries(folder).SequenceEqual([oldPath]),
                    "a linked file with this meeting's header cannot trigger rename");
            });
        }

        foreach (var title in new[] { PreviousTitle, "Weekly: sync?" })
        {
            WithFolders((folder, data) =>
            {
                var document = Meeting();
                var oldPath = NotesFolder.Write(document, folder, data).File;
                document.Title = title;
                document.Segments[0].Text = "I'll send the report on Friday.";

                var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
                Check(result == (oldPath, true) && HasNotes(oldPath, document)
                    && Directory.GetFileSystemEntries(folder).SequenceEqual([oldPath]),
                    $"rename updates unchanged notes in place when the title becomes “{title}” with the same stem");
            });

            WithFolders((folder, data) =>
            {
                var document = Meeting();
                var oldPath = NotesFolder.Write(document, folder, data).File;
                File.AppendAllText(oldPath, "\nMy addition.\n");
                var before = Snapshot(folder);
                document.Title = title;

                var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
                Check(result == (oldPath, false) && Snapshot(folder).SequenceEqual(before),
                    $"rename preserves edited notes and reports Written false when the title becomes “{title}” with the same stem");
            });
        }

        WithFolders((folder, data) =>
        {
            var document = Meeting();
            var oldPath = Candidate(folder, document, 100);
            var otherOldPath = Candidate(folder, document, 2);
            var otherOldContent = NotesFolder.Content(Meeting());
            File.WriteAllText(oldPath, NotesFolder.Content(document));
            File.WriteAllText(otherOldPath, otherOldContent);
            document.Title = NewTitle;
            var userNewPath = Candidate(folder, document);
            var otherNewPath = Candidate(folder, document, 2);
            var otherNewContent = NotesFolder.Content(Meeting(NewTitle));
            File.WriteAllText(userNewPath, UserNote);
            File.WriteAllText(otherNewPath, otherNewContent);
            var newPath = Candidate(folder, document, 3);

            var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
            Check(result == (newPath, true) && HasNotes(newPath, document) && !File.Exists(oldPath)
                && File.Exists(otherOldPath) && File.Exists(userNewPath) && File.Exists(otherNewPath)
                && File.ReadAllText(otherOldPath) == otherOldContent && File.ReadAllText(userNewPath) == UserNote
                && File.ReadAllText(otherNewPath) == otherNewContent && Directory.GetFileSystemEntries(folder).Length == 4,
                "rename finds the old notes at candidate 100 despite earlier gaps and writes to the next free new name");
        });

        WithFolders((folder, data) =>
        {
            var document = Meeting();
            var first = NotesFolder.Write(document, folder, data).File;
            var second = Candidate(folder, document, 2);
            File.Copy(first, second);
            var secondBytes = File.ReadAllBytes(second);
            document.Title = NewTitle;
            var newPath = Candidate(folder, document);

            var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
            Check(result == (newPath, true) && HasNotes(newPath, document) && !File.Exists(first)
                && File.Exists(second) && File.ReadAllBytes(second).SequenceEqual(secondBytes)
                && Directory.GetFileSystemEntries(folder).Length == 2,
                "rename selects the first owned candidate when more than one has the meeting's header");
        });

        foreach (var editHeader in new[] { false, true })
        {
            WithFolders((folder, data) =>
            {
                var document = Meeting();
                var oldPath = NotesFolder.Write(document, folder, data).File;
                var edited = editHeader
                    ? File.ReadAllText(oldPath).Replace("\n---\n\n", "\ntags: meeting\n---\n\n", StringComparison.Ordinal)
                    : File.ReadAllText(oldPath) + "\nMy addition.\n";
                File.WriteAllText(oldPath, edited);
                var oldBytes = File.ReadAllBytes(oldPath);
                document.Title = NewTitle;
                var newPath = Candidate(folder, document);

                var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
                Check(result == (newPath, false) && !File.Exists(oldPath) && File.ReadAllBytes(newPath).SequenceEqual(oldBytes)
                    && Directory.GetFileSystemEntries(folder).SequenceEqual([newPath]),
                    $"rename moves the old file to the new title and leaves its content as it is when its {(editHeader ? "header" : "notes")} has been edited");
            });
        }

        foreach (var editDestination in new[] { false, true })
        {
            WithFolders((folder, data) =>
            {
                var document = Meeting();
                var oldPath = NotesFolder.Write(document, folder, data).File;
                document.Title = NewTitle;
                var newPath = Candidate(folder, document, 2);
                File.WriteAllText(newPath, NotesFolder.Content(document));
                if (editDestination) File.AppendAllText(newPath, "\nMy addition.\n");
                var before = Snapshot(folder);
                document.Segments[0].Text = "I'll send the report on Friday.";

                var result = NotesFolder.Rename(document, PreviousTitle, folder, data);
                Check(editDestination
                        ? result == (newPath, false) && Snapshot(folder).SequenceEqual(before)
                        : result == (newPath, true) && HasNotes(newPath, document) && Convert.ToHexString(File.ReadAllBytes(oldPath)) == before.Single(file => file.Path == oldPath).Content
                            && Directory.GetFileSystemEntries(folder).Length == 2,
                    editDestination
                        ? "rename preserves both files when the new title already has edited notes for this meeting"
                        : "rename updates the meeting's existing notes under the new title and leaves the old file where it is");
            });
        }

        WithFolders((folder, data) =>
        {
            var document = Meeting();
            NotesFolder.Write(document, folder, data);
            document.Title = NewTitle;
            for (var number = 1; number <= 100; number++)
                File.WriteAllText(Candidate(folder, document, number), UserNote);
            var before = Snapshot(folder);
            var writeMessage = InvalidOperationMessage(() => NotesFolder.Write(document, folder, data));

            var renameMessage = InvalidOperationMessage(() => NotesFolder.Rename(document, PreviousTitle, folder, data));
            Check(writeMessage is not null && renameMessage == writeMessage && Snapshot(folder).SequenceEqual(before),
                "rename propagates the exhausted names error and preserves the old notes and every occupied name");
        });
    }
}
