using System.IO;
using System.Windows.Automation;
using PrivateFlow.Core;
using PrivateFlow.Windows;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace PrivateFlow.Verification;

internal static partial class WorkspaceVerification
{
    internal static async Task VerifyHistoryAsync(System.Windows.Application host)
    {
        try
        {
            if (!App.DiagnosticMode || !Settings.IsolatedRoot || Directory.Exists(Settings.Root) && Directory.EnumerateFileSystemEntries(Settings.Root).Any())
                throw new InvalidOperationException("The History fixture needs a new, empty diagnostic folder.");
            var settings = new Settings { RewriteEndpoint = "https://notes.invalid/v1", RewriteModel = "test-model" };
            settings.SaveAs(settings);
            var archive = new MeetingArchive(Path.Combine(Settings.Root, "meetings"));
            var main = new MainWindow
            {
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -16000, Top = -16000, ShowActivated = false, ShowInTaskbar = false
            };
            main.Show();
            main.ShowPage("History");
            var panel = Descendants(main).OfType<MeetingsPanel>().Single();
            await panel.ArchiveReady;
            var list = Descendants(main).OfType<ListBox>().Single(item => AutomationProperties.GetName(item) == "Past meetings");
            var search = Descendants(main).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Search meetings");
            var generated = 0;
            var start = DateTimeOffset.UtcNow;
            foreach (var size in new[] { 100, 1000 })
            {
                await Task.Run(() =>
                {
                    while (generated < size)
                    {
                        var index = ++generated;
                        archive.Save(new MeetingDocument
                        {
                            Title = $"Generated meeting {index}", Status = "Complete", Started = start.AddSeconds(index), Ended = start.AddSeconds(index + 1),
                            Segments = [new() { Text = $"Agenda item {index} for review.", End = 1 }]
                        });
                    }
                });
                await Task.Delay(200);
                using var watch = new DispatcherWatchdog();
                await panel.RefreshAsync();
                await Task.Delay(200);
                if (list.Items.Count != size || list.Items[0] is not MeetingDocument first
                    || first.Title != $"Generated meeting {size}") throw new InvalidOperationException("The latest meeting was not first.");
                Console.WriteLine($"Refresh {size}: longest gap {watch.LongestGapUntilNow * 1000:0} ms, {VisualDescendants(list).OfType<System.Windows.Controls.ListBoxItem>().Count()} containers.");
                search.Text = "discard this query";
                search.Text = "agenda";
                await WaitForSearchAsync(panel);
                await Task.Delay(200);
                var gap = watch.LongestGapUntilNow;
                Console.WriteLine($"History {size} meetings, {list.Items.Count} results, longest dispatcher gap {gap * 1000:0} ms.");
                if (list.Items.Count != size || gap >= ResponsiveBound) throw new InvalidOperationException("History search or responsiveness failed.");
                search.Clear();
                await WaitForSearchAsync(panel);
            }
            list.SelectedIndex = 0;
            var meeting = panel.SelectedMeeting ?? throw new InvalidOperationException("No meeting selected.");
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            panel.CompleteNotes = async (_, _, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                await finish.Task;
                token.ThrowIfCancellationRequested();
                return "{}";
            };
            panel.BeginWriting(MeetingNotesStyle.Api, main.SharedSettings.Snapshot());
            var stopping = panel.StopOperationsAsync();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (stopping.IsCompleted) throw new InvalidOperationException("Quit returned while the writer was active.");
            finish.SetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            if (panel.NotesState.Running || panel.ActiveNotesHost is not null || archive.Load(meeting.Id).WrittenNotes is not null)
                throw new InvalidOperationException("Quit left a pending writer or saved cancelled notes.");
            Console.WriteLine("PASS Quit waits for the stand-in notes writer to stop and preserves the meeting.");
            host.Shutdown(0);
        }
        catch (Exception error) { Console.Error.WriteLine(error); host.Shutdown(1); }
    }
}
