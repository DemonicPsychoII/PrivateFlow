using PrivateFlow.Core;
using static Harness;

// Voice memos (the owner, 2026-11-23): the last five saved, the one saved last first, written atomically, a damaged file read as no memos, an
// unreadable one never written over, never pasted.
static class VoiceMemoChecks
{
    public static void VerifyVoiceMemos()
    {
        var folder = Path.Combine(Path.GetTempPath(), "private-flow-memos-" + Guid.NewGuid().ToString("N"));
        try
        {
            var memos = new VoiceMemos(folder);
            string CrashLeftover() => Path.Combine(folder, VoiceMemos.FileName + "." + Guid.NewGuid().ToString("N") + ".partial");
            Check(memos.List().Count == 0 && !File.Exists(memos.FilePath), "without memos.json there are no memos and nothing is written");
            var start = new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.FromHours(1));
            var added = Enumerable.Range(1, 6).Select(index => memos.Add($"memo {index}", start.AddMinutes(index))).ToList();
            var listed = memos.List();
            Check(listed.Select(memo => memo.Text).SequenceEqual(["memo 6", "memo 5", "memo 4", "memo 3", "memo 2"]),
                "a sixth memo removes the oldest; the newest five are listed newest first");
            Check(new VoiceMemos(folder).List().Select(memo => (memo.Id, memo.Created, memo.Text)).SequenceEqual(listed.Select(memo => (memo.Id, memo.Created, memo.Text))),
                "the memos, their times and their ids survive a restart");
            Check(Directory.GetFiles(folder).Select(Path.GetFileName).SequenceEqual([VoiceMemos.FileName]),
                "every write leaves only memos.json in the folder, no partial file");

            // The Windows clock set back before this memo: its time is older than all kept ones.
            memos.Add("saved after the clock went back", start);
            Check(memos.List().Select(memo => memo.Text).SequenceEqual(["saved after the clock went back", "memo 6", "memo 5", "memo 4", "memo 3"]),
                "the memo saved last is kept and listed first whatever its time, and the one saved first goes");

            memos.Delete(added[3].Id);
            Check(memos.List().Select(memo => memo.Text).SequenceEqual(["saved after the clock went back", "memo 6", "memo 5", "memo 3"]), "Delete removes only that memo");
            memos.Delete("no-such-memo");
            Check(memos.List().Count == 4, "deleting a memo that is gone changes nothing");

            // Reading denied while the rename over it is allowed, as with a read error that clears before the write.
            if (OperatingSystem.IsWindows())
            {
                var before = File.ReadAllText(memos.FilePath);
                var file = new FileInfo(memos.FilePath);
                var denyRead = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                    System.Security.AccessControl.FileSystemRights.ReadData, System.Security.AccessControl.AccessControlType.Deny);
                var access = file.GetAccessControl(); access.AddAccessRule(denyRead); file.SetAccessControl(access);
                var refused = 0;
                try
                {
                    foreach (var change in new Action[] { () => memos.Add("while unreadable", start.AddHours(1)), () => memos.Delete(added[5].Id) })
                        try { change(); } catch (UnauthorizedAccessException) { refused++; }
                }
                finally { access.RemoveAccessRule(denyRead); new FileInfo(memos.FilePath).SetAccessControl(access); }
                Check(refused == 2 && File.ReadAllText(memos.FilePath) == before, $"Add and Delete fail on a memos.json that cannot be read and never write over it ({refused} of 2 refused)");
            }

            // A partial file left by a crash before its rename is never read.
            var crashLeftover = CrashLeftover();
            File.WriteAllText(crashLeftover, "[{\"Id\":\"x\",\"Text\":\"cut");
            Check(memos.List().Count == 4, "a partial file left by a crash is not read");
            string[] namedLikeLeftovers = [VoiceMemos.FileName + ".backup.partial", VoiceMemos.FileName + ".2026-11-23.partial"];
            foreach (var name in namedLikeLeftovers) File.WriteAllText(Path.Combine(folder, name), "not written by the app");
            memos.RemoveLeftoverWrites();
            Check(!File.Exists(crashLeftover) && namedLikeLeftovers.All(name => File.Exists(Path.Combine(folder, name))),
                "the start removes a partial file left by a crash and leaves files merely named like one");

            foreach (var damaged in new[] { "", "{", "{\"Memos\":[]}", "[1,2]", "null", "[null,{\"Id\":\"a\",\"Created\":\"2026-11-23T09:00:00+01:00\"}]" })
            {
                File.WriteAllText(memos.FilePath, damaged);
                Check(memos.List().Count == 0, $"a damaged memos.json ({(damaged.Length == 0 ? "empty" : damaged)}) counts as no memos without failing");
            }
            // Memos already in memos.json, also in a file edited by hand, keep their stored order whatever their times say.
            var stored = Enumerable.Range(1, VoiceMemos.Capacity).Select(index => new VoiceMemo($"stored-{index}", start.AddHours(index % 2 == 0 ? -index : index), $"stored {index}")).ToList();
            File.WriteAllText(memos.FilePath, System.Text.Json.JsonSerializer.Serialize(stored));
            Check(memos.List().Select(memo => memo.Text).SequenceEqual(stored.Select(memo => memo.Text)), "memos already in memos.json are listed in their stored order, not by their times");
            memos.Add("added to a full file", start);
            Check(memos.List().Select(memo => memo.Text).SequenceEqual(["added to a full file", "stored 1", "stored 2", "stored 3", "stored 4"]),
                "a memo added to a full file is listed first and removes the one stored last");

            File.WriteAllText(memos.FilePath, "{");
            memos.Add("after damage", start);
            Check(memos.List().Select(memo => memo.Text).SequenceEqual(["after damage"]), "the next memo replaces a damaged file");

            // An open file blocks its deletion only on Windows.
            if (OperatingSystem.IsWindows())
            {
                var held = CrashLeftover();
                File.WriteAllText(held, "[{\"Id\":\"y\",\"Text\":\"cut");
                var heldRefused = false;
                using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
                    try { memos.DeleteAll(); } catch (IOException) { heldRefused = true; }
                Check(heldRefused && File.Exists(held) && memos.List().Count == 1, "Delete all fails while a partial file left by a crash cannot be deleted and keeps the memos for another try");
            }

            File.WriteAllText(CrashLeftover(), "[{\"Id\":\"z\",\"Text\":\"cut");
            memos.DeleteAll();
            Check(memos.List().Count == 0 && File.ReadAllText(memos.FilePath).Trim() == "[]"
                && Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(namedLikeLeftovers.Append(VoiceMemos.FileName).Order(StringComparer.Ordinal)),
                "Delete all leaves no memo text in the file, removes a partial file left by a crash and leaves files merely named like one");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        // A memo is never pasted or copied, whatever the insertion settings and the instance allow.
        foreach (var (autoInsert, waited, pasteAllowed, polishSkipped) in from autoInsert in new[] { true, false } from waited in new[] { true, false }
                 from pasteAllowed in new[] { true, false } from polishSkipped in new[] { true, false } select (autoInsert, waited, pasteAllowed, polishSkipped))
        {
            var saved = DictationTable.Insertion(polishSkipped, "text", autoInsert, waited, pasteAllowed, memo: true);
            Check(saved == DictationInsertion.SaveMemo && !DictationTable.CopiesWhenNotPasted(saved),
                $"a memo is saved, not pasted or copied (auto-insert {autoInsert}, waited {waited}, paste allowed {pasteAllowed}, polish skipped {polishSkipped})");
        }
        Check(DictationTable.Insertion(false, " ", true, false, memo: true) == DictationInsertion.NothingRecognized, "a memo with no text recognized saves nothing");
    }
}
