# Notice keys and where each ends

Every warning, error or note card has a key that names its condition (see `Notice` in `src/PrivateFlow.Core/Notices.cs`). A **condition** card is raised while its condition holds and ends when it ends. An **outcome** card reports how an action ended. It ends at the next run of that action, or when the user dismisses it. The context end is listed too where a new context starts without the old one's outcomes: a new dictation, a new meeting or final pass, another run for the same meeting. Dismissing never changes the condition. A **standing** card shows where it is raised but is never pointed to from the status line and puts no dot on the sidebar or the settings button: it is kept for states the user chose knowing what the card says, such as a saved shortcut that takes over an AltGr character, and for cards repeated where a choice is made next to one that is pointed to. This table must name every key in the code; a check in `tests/PrivateFlow.Tests/NoticeChecks.cs` fails when a key is missing here or a row names a key the code no longer has.

| Key | Page | Sort | Ends |
| --- | --- | --- | --- |
| `dictate-audio-devices` | Dictate | condition | the next device refresh that succeeds |
| `dictate-copy-failed` | Dictate | outcome | the next successful Copy text |
| `dictate-export-failed` | Dictate | outcome | the next successful Export text |
| `dictate-keep-clip-failed` | Dictate | outcome | the next dictation or Keep as test clip that saves |
| `dictate-memo-failed` | Dictate | outcome | the next Copy, Delete or Delete all of memos that succeeds |
| `dictate-no-microphone` | Dictate | condition | a device refresh that finds a microphone |
| `dictate-nothing-recovered` | Dictate | outcome | the next Recover that finds a result |
| `dictation-escape` | Dictate | condition | the end of the recording it is about |
| `dictation-failed` | Dictate | outcome | the next dictation or file transcription |
| `dictation-gpu-memory` | Dictate | condition, then outcome | the model has loaded; after a result, the next result without low memory or the next dictation |
| `dictation-model-fallback` | Dictate | outcome | the next dictation or file transcription |
| `dictation-no-microphone-selected` | Dictate | condition | a microphone is selected |
| `dictation-not-pasted` | Dictate | outcome | the next dictation |
| `dictation-outcome` | Dictate | outcome (no text, released too soon) | the next dictation |
| `dictation-queued` | Dictate | condition | the wait for the meeting notes ends |
| `dictation-refused` | Dictate | condition | the meeting, setup, check, model removal or update it waited for ends |
| `dictation-silent` | Dictate | outcome | the next dictation |
| `dictation-used-clean` | Dictate | outcome | the next dictation or file transcription |
| `action-item-not-saved` | History | outcome | the next done mark that is saved |
| `action-items-not-read` | History | outcome | the next read of the action items without a failure |
| `history-copy-failed` | History, meeting | outcome | the next successful Copy transcript or Copy notes of the meeting |
| `history-damaged` | History, meeting | condition | the meeting is read from a file whose times can all be used, or a final pass saves it (then only rows without a time keep it) |
| `history-delete-failed` | History, meeting | outcome | the next successful delete of the meeting |
| `history-edits-kept` | History, meeting | condition | the unsaved edits are saved or discarded |
| `history-expired-not-deleted` | History | outcome | the next successful Delete expired meetings |
| `history-export-failed` | History, meeting | outcome | the next successful export of the meeting |
| `history-no-action-items` | History, meeting | outcome | the next export of the meeting's action items that finds some |
| `history-no-audio` | History, meeting | outcome | the next Re-transcribe |
| `history-read-failed` | History | outcome | the next successful refresh |
| `history-unreadable` | History | condition | every meeting record can be opened on refresh |
| `meeting-restore-failed` | Meetings | outcome | a backup restores successfully |
| `notes-preview` | History, notes | condition | saved notes are shown again |
| `history-not-read` | History | outcome | the next successful read of a saved meeting |
| `history-not-renamed` | History, meeting | outcome | the next successful rename of the meeting |
| `history-not-saved` | History, meeting | outcome (Save edits, or Save in the question of Quit or Update, which then shows History with the card; while Action items are shown, the status line points to it and History has a dot on the sidebar) | the next successful Save edits |
| `history-unfinished` | History, meeting | condition | the meeting is finished |
| `history-unsaved-edits` | History, meeting | condition; standing (no pointer, no dot), as after Stop and finish the status line says it after the outcome | the edits are saved or discarded |
| `history-vocabulary-not-added` | History, meeting | outcome | the next add of the offered names and terms that stores them |
| `history-vocabulary-offer` | History, meeting | outcome | its names and terms are added, it is dismissed, or the meeting is transcribed again or finished; each Save edits brings it up to date with the meeting's edits and closes it when none are left |
| `libraries-problem` | Vocabulary | outcome | the next successful save, import or export of corrections and snippets, or the next term pack added |
| `missing-api-endpoint` | Dictate | condition | a nonempty API endpoint is saved under Text style |
| `update-source-changed` | About and updates, also announced in the tray | outcome | dismissed; a later start with server URLs configured raises no notice |
| `local-polish-not-set-up` | Dictate; Text style and Profiles per app (standing) | condition | Local polish is no longer chosen there (on Dictate and under Text style the style shown, under Profiles per app any profile shown), or the model chosen for it under Models is installed (by Set up Local polish, Install under Models, or paths entered by hand and saved) |
| `meeting-audio-not-deleted` | Meetings | outcome | the next successful Delete their audio |
| `meeting-capture-stopped` | Meetings | outcome | the next meeting or final pass |
| `meeting-close-refused` | Meetings | condition | the capture stops |
| `meeting-could-not-start` | Meetings | outcome | the next meeting or final pass |
| `meeting-ended` | Meetings | outcome (finishing or an import failed or was cancelled) | the next meeting, final pass or import |
| `meeting-import-busy` | Meetings | condition (Import recording refused while a meeting records or is finished, a dictation, setup, check or model removal runs, or an update runs) | the meeting and its final pass end, or the next import starts |
| `meeting-import-not-deleted` | Meetings | outcome (an import that was not kept could not be deleted with its audio; it is deleted at the next start) | the next import that is not kept, or a start, deletes every such import |
| `meeting-import-refused` | Meetings | outcome (a file that cannot be read, holds no audio, is silent or has no speech) | the next meeting, final pass or import |
| `meeting-leftover-audio` | Meetings | outcome | dismiss only: the deletion runs once at start, and nothing in the session runs it again |
| `meeting-mark-failed` | Meetings, also announced in the tray while the window is hidden | outcome | the next mark that saves, or the next meeting or final pass |
| `meeting-model-fallback{meeting}` | Meetings | outcome | the next meeting or final pass |
| `meeting-playback-fallback` | Meetings | condition | the meeting stops recording |
| `meeting-preview-stopped` | Meetings | outcome | the next meeting or final pass |
| `meeting-silent-{channel}-{meeting}` | Meetings | outcome | the next meeting or final pass |
| `meeting-silent-microphone` | Meetings | condition | sound returns or the recording stops |
| `model-install-failed` | Models | outcome | the next install of a model from Models |
| `model-remove-failed` | Models | outcome | the next Remove |
| `model-remove-refused` | Models | outcome | the next Remove that passes its checks |
| `notes-being-written` | Meetings, History | condition | the notes it waited for are done |
| `notes-cancelled` | History, meeting | outcome | the next notes run for the meeting |
| `notes-destination-changed` | History, meeting | outcome | the next notes run for the meeting |
| `notes-failed` | History, meeting | outcome | the next notes run for the meeting |
| `notes-folder-failed` | History, meeting | outcome | the next write of the meeting's notes to the notes folder that succeeds |
| `notes-install-failed` | History, meeting; Models | condition | the model is installed or an install runs; on the Notes tab also when another notes style is chosen |
| `notes-install-refused` | Models | condition | no meeting records or is finished |
| `notes-model-for-notes` | Models | outcome (an install of the meeting notes model while notes are rule-based or written through the API) | the meeting notes model is chosen for meeting notes there, shown or saved, or removed |
| `notes-model-for-polish` | Models | outcome (an install of the meeting notes model on a PC with an NVIDIA GPU while Local polish uses its own model) | the meeting notes model is chosen for Local polish there, shown or saved, or removed |
| `notes-not-discarded` | History, meeting | outcome | the next successful Back to rule-based notes |
| `notes-not-saved` | History, meeting | outcome | the next notes run for the meeting |
| `notes-nothing-found` | History, meeting | outcome | the next notes run for the meeting |
| `notes-other-template` | History, meeting | condition | the notes are written again with the meeting's template, the template is changed back, or the rule-based notes are shown |
| `notes-row-gone` | History, meeting | outcome | the next citation that finds its row |
| `notes-rule-based` | History, meeting | condition | a model writes the notes |
| `notes-screenshot-not-opened` | History, meeting | outcome | the next screenshot of the meeting that opens |
| `notes-stale` | History, meeting | condition | the notes are written again or the rule-based notes are shown |
| `notes-template-not-deleted` | Meetings or History, the page whose template chip chose Delete | outcome | the next notes template that is deleted |
| `notes-template-not-saved` | History, meeting | outcome | the next notes template of the meeting that is saved |
| `notes-templates-not-read` | Meetings, History | condition | every stored notes template can be used again, checked at the start and after each template is saved or deleted |
| `polish-setup-failed` | Speech recognition | outcome | the next Set up Local polish there |
| `preferences-not-saved` | the page or section saving, or the section whose value cannot be stored | outcome | the next successful Save preferences or Discard, on every page |
| `profile-shortcut` | Profiles per app | outcome | the next combination the field takes |
| `profile-shortcut-altgr` | Profiles per app | condition | the selected profile's shortcut is one AltGr types nothing with, or none; raised only while a profile is selected on that page, so it never points from elsewhere |
| `profile-shortcuts-taken` | Profiles per app | condition | every profile shortcut registers |
| `recommended-install-failed` | Models | outcome | the next Install recommended or Install transcription models |
| `settings-unreadable` | Dictate | outcome (start), without an x | the next successful Save preferences; the settings.json whose content was not settings was set aside at start and is never read or removed again |
| `shortcut-dictation-altgr` | Shortcuts | condition; standing (no pointer, no dot) while the combination shown is the saved one | the dictation shortcut shown is one AltGr types nothing with |
| `shortcut-dictation-hint` | Shortcuts | outcome (note) | the field's next state: a combination saved or discarded, the field back at its help, or the next hint |
| `shortcut-dictation-rejected` | Shortcuts | outcome | the next combination the field takes, Discard, or a successful save |
| `shortcut-mark-altgr` | Shortcuts | condition; standing (no pointer, no dot) while the combination shown is the saved one | the mark shortcut shown is one AltGr types nothing with, or none |
| `shortcut-mark-hint` | Shortcuts | outcome (note) | the field's next state: a combination saved or discarded, the field back at its help, or the next hint |
| `shortcut-mark-rejected` | Shortcuts | outcome | the next combination the field takes, Backspace, Discard, or a successful save |
| `shortcut-meeting-altgr` | Shortcuts | condition; standing (no pointer, no dot) while the combination shown is the saved one | the meeting shortcut shown is one AltGr types nothing with, or none |
| `shortcut-meeting-hint` | Shortcuts | outcome (note) | the field's next state: a combination saved or discarded, the field back at its help, or the next hint |
| `shortcut-meeting-rejected` | Shortcuts | outcome | the next combination the field takes, Backspace, Discard, or a successful save |
| `shortcut-memo-altgr` | Shortcuts | condition; standing (no pointer, no dot) while the combination shown is the saved one | the memo shortcut shown is one AltGr types nothing with, or none |
| `shortcut-switch-output-altgr` | Shortcuts | condition; standing (no pointer, no dot) while the combination shown is the saved one | the output switch shortcut shown is one AltGr types nothing with, or none |
| `shortcut-memo-hint` | Shortcuts | outcome (note) | the field's next state: a combination saved or discarded, the field back at its help, or the next hint |
| `shortcut-switch-output-hint` | Shortcuts | outcome (note) | the field's next state: a combination saved or discarded, the field back at its help, or the next hint |
| `shortcut-memo-rejected` | Shortcuts | outcome | the next combination the field takes, Backspace, Discard, or a successful save |
| `shortcut-switch-output-rejected` | Shortcuts | outcome | the next combination the field takes, Backspace, Discard, or a successful save |
| `shortcut-taken-dictation` | Dictate | condition | the dictation shortcut registers |
| `shortcut-taken-mark` | Meetings | condition | the mark shortcut registers |
| `shortcut-taken-meeting` | Meetings | condition | the meeting shortcut registers |
| `shortcut-taken-memo` | Dictate | condition | the memo shortcut registers |
| `shortcut-taken-switch-output` | Dictate | condition | the output switch shortcut registers |
| `shortcuts-locked` | Shortcuts | condition | the dictation or file transcription ends |
| `shortcuts-removed-at-start` | Shortcuts | outcome | dismiss only: the shortcuts are cleared once at start and stored cleared, so no later start raises it again |
| `speech-check-failed` | Speech recognition | outcome | the next Run check |
| `speech-choice-not-applied` | Speech recognition | condition (note) | the processor and model chosen are those in use again, or Apply set them up |
| `speech-export-failed` | Speech recognition | outcome | the next successful diagnostics export |
| `speech-not-set-up` | Speech recognition | condition | the engine and model files are there |
| `speech-recommendation-failed` | Dictate | outcome | the next start's recommendation that succeeds, or Apply that sets up speech |
| `speech-setup-failed` | Speech recognition | outcome | the next Apply |
| `update-not-installed` | About and updates | condition | dismiss only: it is a property of this copy, which nothing in the session changes |
| `update-ended-without-restart` | About and updates | outcome | the next Update |
| `update-not-started` | About and updates | outcome | the next Update |
