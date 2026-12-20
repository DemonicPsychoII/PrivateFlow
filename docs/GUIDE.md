# Private Flow user guide

A personal tool published as is, without a support or maintenance promise.

A private Windows voice workspace. Press **Ctrl + Alt + Space** once, speak,
then press again to transcribe and paste into the window selected at start.
Under Settings → Shortcuts, select the shortcut field and press the new
combination. Escape cancels. Backspace removes an optional shortcut.
A conflict appears below the field. You can also use Ctrl + Alt with a letter such as
Ctrl + Alt + M. On a keyboard with AltGr, such as German, Windows takes AltGr as
Ctrl + Alt, so a warning card under Shortcuts says when AltGr types a character with that key
(AltGr + M types µ); while Private Flow runs, that character cannot be typed with
AltGr: pressing AltGr + M fires the shortcut instead. The warning follows the
keyboard layout active in Private Flow at the time; in an app that uses another
layout, the shortcut can take over an AltGr character there without a warning
having been shown. To hold the shortcut while you speak instead, choose **Hold to
talk** under Settings → Shortcuts: releasing it transcribes and pastes,
and a press that captured less than about 0.3 s of audio is discarded. Audio and speech
recognition stay on this PC. Text, never audio, goes to the API you configure
only as the dictated or transcribed text and your vocabulary with the Concise style, or as one meeting's title,
languages, vocabulary and transcript text, with the instructions and point headings of your own template,
when you press its notes button with the API notes style. Windows 10/11 x64; Mac and mobile are outside scope.

## Dictation

The first installation opens a welcome message with your dictation shortcut,
privacy settings and speech setup. **Run check** uses generated speech.
Automatic startup stays in the tray. Open Private Flow from the Start menu or
double-click its tray icon. One
window holds everything: the sidebar lists Dictate, Meetings, History and
Vocabulary. **Settings** below the speech engine status opens over the dimmed window. Its sections are Microphone and speakers, Shortcuts,
Language and pasting, Text style, Profiles per app, Meeting defaults, Models,
Speech recognition and About and updates, with their own search;
Escape or the close button closes it. Press `/` to search; the sidebar search
also finds settings and opens Settings at the matching section. The header
shows where you are and the page's actions. At its right end, and at the top of
Settings, a badge says where your audio and text go: a shield with **On this PC**
when no API or automatic notes folder is selected. **Notes folder** or
**Network notes** identifies automatic Markdown exports. A sync service can copy
even local files. The API symbol shows **API in use** in red
while the Concise text style is chosen, a profile uses it, or meeting notes are
written through the API. A choice counts as soon as it is made. Concise with Literal mode sends nothing and keeps the shield. Hover over
the badge to read what is sent and where; press it to open the setting. In
Settings the same two symbols stand beside each text style and each way to write
meeting notes, and the text style chip under the Dictate composer carries the
one that applies to the next dictation. The badge is about your audio and text:
the check for updates and the download of models are separate. Every setting in Settings, and the
chips under the Dictate and Meetings composers, works the same way: a change is
stored as you make it, and a text field when you leave it. The header of
Settings then says **Saved** and offers **Undo**, which takes the last change
back; the chips apply at once without it. A value that cannot be stored, such
as a number of days outside 1 to 3650 or a second profile with the same name,
is not stored: an error card in its section says why, the stored value stays in
use, and **Use the stored value** on the card shows it again; your other
changes are stored meanwhile. For an invalid API setting, the message appears
below the field. Press Escape in that field to restore its saved value. A dot on the settings button stands for such a
value. Settings stays open at that section until the value is corrected or the
stored one is taken back, also when you open a page from outside, Quit or
confirm an Update. A dictation and a meeting run with the stored values, never
with one that is shown and not stored. While a dictation or a file
transcription runs, the settings are locked: what you change then is stored
when it ends, or at once when you quit. **Undo** is no longer offered once
something else, such as a setup, has replaced the value it would bring back.
Install, Apply, Set up, Run check, Update and Delete act at once.
Quit and a confirmed
Update ask about unsaved transcript edits on the History page:
**Save** saves them, **Don't save** discards them and Escape keeps Private Flow
running with them. While a meeting records or its transcript is finished, edits
cannot be saved, so Save keeps Private Flow running. When Save cannot save them,
History comes into view with a card that says why; with Action items shown, the
status line points to it and History gets a dot in the sidebar. While Quit waits for running
work to stop, a notice covers the window so nothing more can be changed. Closing the
window keeps it running in the tray; while a meeting records, it opens the
Meetings page instead. **Quit** under Settings → About and updates exits. A waveform pill and
red tray mark indicate recording. Stop explicitly or press Escape to cancel.
There is no recording-duration cutoff and no Enter key is sent.

Warnings, errors and notes about an outcome show as cards above the content they
concern, on every page and settings section: a yellow edge for a warning, red for
an error and blue for a neutral note, each with a short title, one or two lines,
sometimes a link such as **Choose how notes are written**, and an **x**. Several
cards pile up with the newest in front and the edges of up to two more behind it;
**N more · show all** or a click on the front card spreads them out, **Pile up**
piles them again. The x hides a card until its condition changes or its context is
opened again (the meeting is selected again, the operation runs again, a new
dictation starts); it never changes the condition itself. A card that asks for
something only you can settle, such as setting up speech recognition before the
first dictation, has no x; neither has "No sound from the microphone" while a
meeting records, which ends by itself when sound returns. A long reason is cut
after its first sentence; the card's tooltip has all of it. Cards about one
meeting belong to it on the History page: they stay while another meeting is
selected and show again when it is. The recording page shows the time and sound level, and the
sidebar marks the page while it records. Progress and confirmations stay
separate from the link in the sidebar to the latest unseen warning or error.
A dot marks the affected page or Settings until you open it or the notice ends.
With the window hidden, the tray notice says it as before.

Under Settings → Microphone and speakers, choose **Follow Windows default
microphone** or a specific microphone; dictation and meetings use the same one.
The endpoint ID is stored with the preferences; connecting or removing a device
refreshes the list within a second, and a renamed device shows within about five
seconds. A disconnected pinned microphone produces an error, rather than
silently switching to another device. The same page holds the **Output device**
whose sound meetings record (see Meetings).

Local Whisper transcription uses a pinned whisper.cpp runtime, a multilingual
model and Silero speech detection. A private child process holds the model for
subsequent requests and unloads after five idle minutes. The model loads when
recording starts. When other GPU work leaves too little free GPU memory, it still
loads; a card on the Dictate page says "GPU memory is low (…), so the speech model
loads slowly" while it loads, and after the result that recognition may have been
slower. Only a model larger than the whole GPU is refused, with the reason in an
error card on the Dictate page (a tray notice while the window is hidden). Audio is processed in
windows of at most 20 seconds, each cut at the quietest moment of its last
6 seconds, through a bounded RAM queue. An overloaded
queue ends the session without inserting a partial result. **Automatic** language
detection chooses among English, German and Spanish only. Only the final
dictation is pasted after Stop. Language and processing preferences are frozen
when recording starts. The names and terms on the **Vocabulary** page provide
preferred spellings as soft hints, for dictation and meetings.

Four text styles are available under Settings → Text style:

- **Exact:** recognized words, with whitespace cleanup only.
- **Clean:** local filler/stutter removal; preserves technical tokens, numbers,
  units and negation. Spoken quotation markers become quotation marks.
- **Concise:** explicitly selected API text rewriting. Transcript text leaves
  this PC with your vocabulary, the names and terms it should spell as you do;
  audio never does. The API key is read from an environment variable,
  never saved in settings. The default endpoint is the configured configured API.
- **Local polish:** optional llama.cpp/Qwen rewriting entirely on this PC. It
  runs the Local polish model (Qwen3-4B) on the processor, or, chosen under
  Settings → **Models**, under How they run, the meeting notes model (Qwen3.5-4B) on the
  GPU, so one download can serve both features. Install either under Models.
  Chosen without its model, a card under Text style says so and leads there.
  The model loads while you dictate, so the first polish after a start or after
  the model was unloaded waits less for it: in toggle as soon as recording
  starts, in hold to talk once the press is longer than a tap, and on the GPU
  only after the speech model has loaded. It does not load in Literal mode or
  while meeting notes are written. A cancelled dictation leaves it loaded.
  **Keep Local polish warm** under Settings → Speech recognition sets how long
  it stays loaded after its last use: for 5 minutes (the default), for 30
  minutes or until Quit. While loaded it holds about 3.7 GB of memory
  (estimated, for the Local polish model on the processor) or about 3.1 GB of
  GPU memory (measured, for the meeting notes model); meeting notes unload it,
  and so does a meeting's final pass when it is on the GPU.

**Backtrack (spoken corrections).** Clean, Concise and Local polish apply
corrections you speak. On this PC, without a model, Clean replaces a value when an
explicit cue (`no wait`, `wait, no`, `sorry, I meant`, `actually`, `correction`,
`make that`, `nein, ich meine`, `Korrektur`, …) sits between two values of one
kind: a number with the same unit, a weekday, a month or a repeated label.
"Use Vendor B, no wait, Vendor C" becomes "Use Vendor C"; "um 15 Uhr, nein, um
16 Uhr" becomes "um 16 Uhr". A multi-word cue may also start a new sentence
("Tuesday. Sorry, I meant Wednesday.") when the repair ends that sentence.
"Scratch that" / "Streich das" withdraws what came before it: the previous
sentence when it stands alone or starts a sentence, the clause before it when
commas set it off inside a sentence. Names, phrases and restarts ("send it to
Alice, sorry, I meant Bob") need a rewrite style. "Wait, not X" stays as spoken:
it can exclude X. Quotations, Exact and Literal mode are never corrected.

Both rewriters require complete responses and preserve protected facts, quotes
and snippets. Technical mode also checks protected technical spans. Failure,
timeout or an ambiguous rewrite visibly falls back to Clean. These checks are
conservative safeguards, not proof that a rewrite preserves every meaning.
Transcripts over 12,000 characters use Clean rather than risking truncation.

**Auto-paste is on by default.** Password fields and Private Flow itself are
excluded. Paste uses clipboard/Ctrl+V, excludes the text from Windows clipboard
history/cloud sync, and restores the previous clipboard. Held modifiers block
insertion. The text goes only to the window you started in while it is still in
front: switch to another window before the paste and Private Flow leaves that
window in front instead of bringing the first one back. If insertion is
unavailable, the text stays on the clipboard, a card on Dictate names why (for
example "the selected window is no longer in front" or "Ctrl, Alt, Shift or
Windows was still held") and a tray notification offers manual paste. That text
is kept out of the clipboard history too, so a later copy replaces it; Copy text
on Dictate brings it back. Uncheck Auto-paste
to review instead. Session IDs reject cancelled or stale results. Outlook, Word,
Excel, PowerPoint, OneNote and Teams keep the dictated text on the clipboard for
3 s, remote-desktop clients (mstsc, Windows App, Citrix, VMware, AnyDesk,
TeamViewer) for 5 s, other apps for 0.4 s, because they read it late.

If the microphone delivers silence for the first 3 seconds (muted, wrong input
channel or device), Private Flow warns once in the tray while recording continues.

The Dictate card shows the paste target while you record and where the result
went when you finish. Expand the change count to compare the original words
with the result. Both stay in memory. In the menu next to **Export**, choose
**Recover the last result** to restore it or **Clear** to forget it. The tray
also offers recovery. Exiting forgets the result.
Ordinary text dictations have no persistent history. **Transcribe file** processes local
audio with the meeting final pass (cuts at pauses, a language per stretch of
speech) and opens a review result without pasting; a card says when the speech
model stood in for large-v3 or too little GPU memory left 5 beams instead of 8.
Export text/Markdown or the original timestamped speech as SRT.

### Record a WAV instead of text

On **Dictate**, choose **Output · Text** to switch to **Output · WAV**, or turn
on **Save dictation as WAV** under **Settings → Shortcuts**. This choice stays
in effect until you change it. Start and stop with the usual dictation shortcut
or use hold to talk. The pill shows **WAV**. Each recording saves one uniquely
named 16 kHz mono PCM file in **Recordings** under
`%LOCALAPPDATA%\PrivateFlow`. Open **Recordings** on Dictate to find or delete
files. They stay there until you delete them or uninstall. WAV output never
transcribes, sends anything to an API, creates a test clip or changes your
previous text. Memos and meetings work as before.

With **Auto-paste** off, the complete file path goes on the clipboard. Press
**Ctrl + V** where you want the path. With it on, the same safeguards as for
text apply, including restoring the clipboard after a successful paste. If the
target changes, Private Flow copies the path for manual paste. If the clipboard
cannot be read safely for insertion, find the file in **Recordings**. A path
refers to a file on this PC. Pasting it does not attach or upload the file.

Set **Switch Text / WAV** under **Settings → Shortcuts** to change the default
while idle or switch only the current dictation while recording. The shortcut
is unset by default. When set, Private Flow buffers microphone audio in memory
and waits until Stop to begin text recognition. Longer dictations can take
longer to finish. The final choice applies to the whole recording, including
silence and everything before the switch. **Esc** during recording discards it.
WAV and switchable dictations stop at one hour to limit memory use. At that
limit, or after a WAV save retry, Private Flow skips automatic paste. If a
save fails, fix the folder permissions or free disk space and choose **Retry**.
**Cancel** discards the recording.
Choose Text and clear the switch shortcut with Backspace for recognition while
you speak.

### Voice memos

A voice memo is a dictation that is never pasted and reaches the clipboard only
through its **Copy**: for a thought you want to keep without opening an app first. Start
one with **New memo** under Voice memos on the Dictate page, or with the memo
shortcut, which is not set by default; set it under Settings → Shortcuts, different
from the dictation, meeting and mark shortcuts. It
follows the shortcut behavior of dictation (toggle or hold to talk), and Stop,
Escape and Cancel work as for a dictation. A memo uses the language, text style
and vocabulary of your dictations and an active profile, but no profile chosen
by the app in front; with Concise its text goes to your API, as for a dictation.

Private Flow keeps the text of the last 5 memos you saved with their date and
time, never their audio, in `memos.json` in its data folder
(`%LOCALAPPDATA%\PrivateFlow`); the sixth memo removes the one saved first, even
if the clock was changed meanwhile. The Dictate page lists them newest first
with **Copy** and **Delete**, and **Delete all**
removes every memo. Memos are never part of diagnostics or exports. To remove
them without the app, quit Private Flow and delete `memos.json`; the uninstaller
deletes them with the data folder.

## Vocabulary and profiles

Open **Vocabulary** in the sidebar: names and terms, corrections and snippets.
Names and terms form a list. Type one and press **Add** or Enter; a pasted list
separated by commas, semicolons or line breaks adds each term. A term already in
the list, in any case, is not added twice and is named below the field. Select
terms with a click, Ctrl+click, Shift+click, their boxes or Ctrl+A, and remove
them with **Delete selected** or the Delete key. Like the other preferences, the
list is stored as it changes, and **Undo** in the header brings the terms of the
last deletion back. Text still typed in the field is a term only once it is
added.
A term cannot contain a comma or a semicolon; to change one, delete it and add it
again.
**Add a term pack** adds ready-made terms for a field of work in one step:
Embedded systems (UART, SPI, I2C, DMA, GPIO, RTOS, Zephyr, FreeRTOS, CMSIS,
JTAG, SWD and firmware terms), Medical devices in English, German or Spanish
(IEC 62304, IEC 60601, ISO 13485, ISO 14971, MDR, FDA, SOUP and risk-management
terms) and Software development (pull request, merge request, CI, repository,
commit). Terms already in the list are skipped and named, so adding a pack twice
changes nothing, and the terms are stored like added ones.
A pack adds terms only, which the recognizer favors; it adds no corrections, so
nothing you dictate is rewritten. The recognizer reads only the end of a long
list, about 220 tokens: some 60 short English terms, fewer German or Spanish
ones. A pack therefore goes to the top of the list, so your own names keep their
place at its end. Select important names and choose **Prioritize selected** to
move them to the end. The list shows an approximate cutoff for long vocabularies.
Token counts depend on spelling and the meeting context.

Numbered terms can make the recognizer join separate spoken numbers.
A long list can also cause it to miss words. If no term matches and the
recognizer hears a possible merged number, it checks that stretch of audio
once more on this PC without hints. With more than 60 terms it can also
recheck speech with no matching term, number or negation. This can take
extra time. Check important numbers and negations before using the text.
Corrections replace whole spoken phrases;
snippets insert plain text once, with longest-match precedence and protected
bodies that bypass polishing. Quotes and technical tokens remain literal.
Each entry has a language: English, German, Spanish, or Automatic, which applies
to all three. Collisions between aliases and snippets must be resolved before
saving. **Import** and **Export** read and write the corrections and snippets as
JSON. **Load from Dictate** and **Learn correction** teach a correction from the
text on the Dictate page; edits in other applications are never monitored.

Enable **Spoken formatting** for `new paragraph` / `neuer Absatz`, `new line` /
`neue Zeile`, punctuation such as `comma` / `Komma`, and `bullet point` /
`Aufzählungspunkt`, `numbered item` / `nummerierter Punkt` (1., 2., …). A
dictated email gets its own layout: a greeting with a name at the start ("Hi
Anna," / "Hallo Anna," / "Sehr geehrter Herr Müller,") and a closing with a name
at the end ("Best regards, Alex" / "Viele Grüße, Alex") move to their own lines.
Use a profile to enable Spoken formatting only in your mail app. Use `spell A B C 1 end spelling` or
`buchstabiere A B C 1 buchstabieren Ende` for identifiers. These compose text,
including newlines, without sending Enter. Literal mode skips corrections,
snippets and spoken commands, and Concise and Local polish give the Clean text
in it; Exact skips the full processing pipeline.

**Code commands** work while **Protect technical text** (Technical mode) is on,
under Settings → Language and pasting or in a profile, so ordinary prose keeps
its words. Say a casing name and then the words of an identifier:

| Say | Pasted |
| --- | --- |
| `camel case motor speed` | `motorSpeed` |
| `Pascal case motor speed` | `MotorSpeed` |
| `snake case motor speed` | `motor_speed` |
| `kebab case motor speed` | `motor-speed` |
| `all caps motor speed` or `screaming snake case motor speed` | `MOTOR_SPEED` |

The casing names are English in German dictation too. Digits Whisper writes
stay digits (`snake case uart 2 baud` gives `uart_2_baud`). The identifier ends
at `end case` / `Case Ende`, at a comma or full stop after one of its words, at
a spoken symbol, at the next casing name, at a Spoken formatting command while
that is on, or at the end of the dictation. Say `end case` when the sentence goes
on: "Set camel case motor speed end case to 500." gives "Set motorSpeed to 500."

A casing name in a sentence about code style keeps its words: after words such
as use, in, with or the ("Use camel case everywhere."), and when the words after
it include for, to, is, and, the or German für, und, ist ("Use camel case for
public methods."). So does a casing name followed by a common verb such as
reads, looks, works, breaks or German sieht, liest, wirkt ("Snake case reads
well."), and a casing name followed by a single word ("We discussed camel case
yesterday."), unless the word has a digit or a symbol stands beside it. `end case` or a symbol such as `open paren` makes them an
identifier anyway: "camel case to string end case" gives `toString`, and "Set
camel case speed end case to 5." gives "Set speed to 5."

Symbols, English / German: `double colon` / `doppelter Doppelpunkt` (`::`),
`open paren` / `Klammer auf` and `close paren` / `Klammer zu` (`(` `)`),
`open bracket` / `eckige Klammer auf` and `close bracket` / `eckige Klammer zu`
(`[` `]`), `open brace` / `geschweifte Klammer auf` and `close brace` /
`geschweifte Klammer zu` (`{` `}`), `equals` / `Gleichheitszeichen` (`=`),
`underscore` / `Unterstrich` (`_`), `arrow` / `Pfeil` (`->`) and `dot` (`.`;
German "Punkt" stays the full stop). Arrow, Pfeil, equals, underscore and dot are
ordinary words too, so they become symbols only next to code: an identifier you
dictated, another symbol, or a word with a digit, an underscore or a code
character (`uart2`, `MAX_SPEED`, `config.json`). Units and names are no code:
"Click the arrow", "5 ms equals the delay" and "JavaScript arrow functions" stay
as spoken. Parentheses,
brackets, `::`, `->`, `_` and `.` join their neighbours (`std::vector`,
`call(x)`, `buffer[0]`, `node->next`); braces and `=` keep their spaces
(`struct Motor {`, `maxSpeed = 500`).

Quotations, snippet triggers, paths with spaces, Literal mode and Exact leave
the words as spoken. Clean keeps the code exactly as written, also at the start
of a sentence or right after an email greeting. Concise and Local polish receive
the code, not the commands, and must keep it letter for letter and whole; a
rewrite that changes it, or makes `motor-speed` into `motor-speed-limit`, is not
used, and Clean is pasted with "Used Clean: Rewrite changed dictated code."

Profiles capture language, style, vocabulary, insertion and formatting options.
A profile chosen in the tray or by its shortcut applies to the following
dictations until you end it with its chip on Dictate ("Profile Code active ×")
or quit; your own preferences stay as they are, and a profile's values are
never stored in them.
Choose one in the tray, or select its row under Settings → **Profiles per app** and set its shortcut and
options under Selected profile (the table names languages and styles in words,
the shortcut shows as "Ctrl + Alt + P" or "Not set"). The
profile shortcut starts recording and, like the main shortcut, ends it with a
second press or, with Hold to talk, on release. Optional executable matching
uses exact names separated by commas, e.g. `Code.exe, notepad.exe`. Automatic
matching never activates API Concise; explicit profile selection can.

## Meetings

The Meetings page looks like the Dictate page: the meeting shortcut as key caps
(or, while none is set, a link to set one under Settings → Shortcuts), one card
with the transcript and **Start meeting**, and chips under it for the microphone, the system audio, the languages,
whether the audio is kept and the notes template (see Notes templates below).
**Start meeting** explicitly starts microphone
and/or Windows system-audio capture. It runs separately from dictation, shows a
recording indicator, and never pastes into another app. Each channel saves durable local
WAV chunks about every 20 seconds. The recording card shows the two levels, sources and elapsed time.
The live transcript is a preview. **Stop and
finish** then runs a final pass over the saved audio of each channel: Silero
finds the pauses, each stretch of speech is written in the most likely of the
meeting's **Languages** (English, German and Spanish by default; one language
fixes it), neighbouring stretches in one language are decoded together, and the
result replaces the preview. A meeting starts without a name: when its final
transcript is saved while you watch the Meetings page, it opens on History with
its title, "Meeting", selected, so typing names it and Enter saves; Escape keeps
the title. A meeting finished behind another page, a hidden window, Settings or
a question, one with a problem card on the Meetings page and one stopped with
**Stop, finish later** stay where they are and wait on History, where the
pencil names them. Each transcript row ends at the end of a sentence. Show audio the
microphone picks up from the loudspeakers is dropped only when the system channel
says the same words at the same moment and the microphone row is at least 10 dB
quieter than the speech on the microphone; a reply that repeats what was just
said ("At 12:30?") stays, and with headphones nothing is dropped. When the
evidence is unclear, the row stays. Two people on the system channel are not
separated: they share the Remote speaker label. The names and terms on the
**Vocabulary** page and the replacements of short corrections
give Whisper the spellings to prefer, the same vocabulary dictation uses, so
names need to be typed only once; a **Re-transcribe** of a meeting you named
takes its title as well. A meeting recorded with its own vocabulary
keeps it for Re-transcribe, and a separate meeting vocabulary in an older
settings file is merged into the shared one once. The transcript itself is not rewritten:
corrections, names and numbers stay as Whisper wrote them, and a time written
without its colon ("at 1149") is still found by search and listed in the notes.
With an NVIDIA GPU, Automatic setup adds large-v3 for this pass; typing engine
or model paths by hand under Settings → Speech recognition makes meetings use the typed
model too. When other GPU work (a game, a local language model, meeting notes
being written) leaves too little GPU memory for large-v3, the final pass shows
"Waiting for GPU memory" with the free and needed memory and tries again every
3 s for up to 30 s; while Private Flow's own meeting notes hold the GPU, it waits
for them to finish, tries every 10 s and updates the step when they end. After
the wait it tries one last load. A step of large-v3 that takes far longer than
it needs, such as when other GPU work slows the GPU down, also fails: on the GPU
after half a minute to about a minute (for 30 s of audio), on the processor after
5 minutes. The speech model's steps keep 5 minutes, as in a dictation, because no
other model could take over. A load that still fails, or any other failure, gets
one more try with a fresh worker; then the speech model finishes the meeting, and
the final message, the tray notification and the top of the notes say so and why.
When no model fits, the pass ends with the reason and keeps the audio. Before each
stretch of speech the pass reads the free GPU memory: when the usual 8 beams do
not fit, that stretch decodes with 5 instead of waiting or switching models, and
the top of the notes says so; 5 beams are slightly less accurate. The needed
memory the waiting step shows is the least the model loads with.

The final pass, also for Re-transcribe, Finish transcripts, Import recording
and Transcribe file, and notes written by the local model run at below-normal
priority, so other programs stay responsive while they keep the processor busy;
while other programs are busy, they take longer. On a busy processor a step of
large-v3 can then run out of time, and the speech model finishes the meeting;
the final message, the tray notification and the top of the notes say so, as
above. Dictation keeps normal priority: a dictation that waits for one of them
raises it to normal until the dictation's turn.

To isolate one application on Windows build 20348 or later, open **PC audio**
and choose its name and process number. This records the application and its child
processes across output devices, including other tabs that share those processes.
It cannot separate sounds already mixed inside the app. If that application
closes or capture fails, the meeting stops. Choose a new source explicitly before
restarting. Application selection lasts for this session.

By default, system audio comes from the **Output device** under Settings → Microphone and
speakers: **Follow Windows default output** (the default, also for older settings
files) records whatever device Windows plays through when the meeting
starts; a chosen device is recorded while it is connected. When the chosen
device is gone at meeting start, the meeting records the Windows default
instead and says so in a card on the Meetings page and, with the
window hidden, in the tray. The microphone and output chips on the Meetings page
change the same selections as the settings page.

While recording, the indicator names the microphone and the playback device in
use, and the meeting record keeps both names. A microphone that delivers no
sound (digital or near silence) for 10 seconds is shown on the Meetings page for
as long as it lasts and announced once per meeting in the tray, so muting it on
purpose is not announced again. When a channel stayed silent for the whole
meeting, the final message and the notes say so.

While any meeting captures, however it was started, a pill as minimal as the
dictation pill sits at the bottom of the screen: black, white outline, no text,
click-through and never focused. It shows both channels as one mirrored wave:
the microphone grows upwards in white, the system audio downwards in a second
colour; a channel that is not recorded or delivers nothing stays flat. The same
wave sits in the card on the Meetings page, flat while no meeting records, and
the tray shows the recording mark. The pill closes when the capture stops.
**System audio colour** under Settings → Microphone and speakers offers eight swatches (the accent blue by default);
a chosen colour applies at once, also while recording.

**Settings → Shortcuts → Start or finish a meeting** starts and stops a meeting from anywhere. It is
not set by default; click the field and press a combination (Backspace removes
it). It must differ from the dictation, mark and memo
shortcuts and is
refused when another app uses it, as the dictation shortcut is. Pressed while
idle, it starts a meeting with the current choices on the Meetings page (chips,
title) without showing the window; pressed again, it does what
**Stop and finish** does, and the progress window shows the finishing while the
main window is hidden. It does nothing in a diagnostic instance, while dictation
records or transcribes, or while a transcript is being finished; a tray notice
says why.

**Mark a moment.** While a meeting records, **Mark moment** on the Meetings page
and the mark shortcut (**Settings → Shortcuts → Mark a moment**, not set by
default, with the same rules as the meeting shortcut and different from it and
from the dictation and memo shortcuts) flag the current moment. The meeting pill lights
up briefly in the accent colour; the status line, or a tray notice while the
window is hidden, says the time of the mark. Neither takes the focus. The
indicator counts the marks. Pressed while no meeting records, the shortcut does
nothing and a tray notice says why. With **Take a screenshot of the window in
front with each mark** under Settings → Meeting defaults (off by default), each
mark also saves a picture of the window in front at the moment of the mark, only
that window and not the whole screen, as a PNG in the meeting's folder. No picture
is taken, and the mark is kept without one, when Private Flow itself (so never
with the Mark moment button), the lock or sign-in screen, a secure desktop such
as a security prompt, a window that keeps itself out of screenshots (as password
managers and protected video do) or one whose app cannot be identified is in
front, when the window cannot be read, or changed or left the front before it
was read, or while the window of an earlier mark is still being read, as one
window is read at a time; the notice says why. The picture holds whatever that window shows, also a
notification or a password manager's panel drawn inside it. The pictures stay
on this PC: they are never sent to the API, also not with notes written through
the API, never included in diagnostics, kept by retention and deleted with the
meeting. Shared screens of other people need their consent, as recordings do.

After **Stop and finish** the page shows each step (stopping the capture,
loading the model, detecting speech and languages and transcribing per channel,
saving) with a percentage that ends at 100 % and the seconds the step has run.
The work runs in the background: **Continue in background** hides the window
(closing or minimizing it does the same), and a small window with a taskbar
progress button takes over; a tray notification reports the result.
**Cancel finishing** stops the pass and keeps the live preview and the audio.
**Stop, finish later** ends the capture without the pass. A capture that stops on
its own (device removed, disk full) is still finished with what was saved.

**Import recording**, next to the wave in the card on the Meetings page, makes a
meeting of a recording you already have, such as a call recorded by Teams or Zoom
or a voice memo: WAV, MP3, M4A, the sound of an MP4 video, WMA, FLAC or AAC,
whatever Windows' Media Foundation reads. Private Flow decodes the file on this PC
into the same audio chunks a recorded meeting saves and runs the same final pass,
with the languages and the audio choice of the chips; nothing leaves this PC, and
the file itself is only read, never changed, moved or copied. With the audio chip
set to keep the audio, the decoded chunks stay for Re-transcribe, as for a recorded
meeting. The meeting takes the file's name as its title. It ends when the file was
last saved and starts its length before, so an old recording is listed on its own
day; Delete expired meetings counts its age from the import, so an old recording
is kept as long as a meeting recorded that day. Its rows start labelled
Speaker, since one file holds everyone; rename them per row when needed. The page
shows the steps as after Stop and finish, from reading the file on, and
**Continue in background** works the same; **Cancel import** stops it, and then
nothing is imported, as when the pass fails. When an import that is not kept cannot
be deleted at once, for example while a virus scanner holds its audio, a card says
so; it is no longer shown and is deleted with its audio at the next start. A file
that cannot be read, holds no audio, is silent, has no speech or is longer than 8
hours is refused with a card, and so is an import while a meeting records or its
transcript is being finished, while a dictation runs, or while a setup, check or
model removal runs under Settings. Once imported, the meeting
is in History like any other: searchable, with notes, Export, Re-transcribe and
Delete meeting.

A meeting that was not finished (cancelled, failed, Quit or a crash) is listed
under **Unfinished meetings** with the size of the audio kept for it, and
announced in the tray at start. Use **Finish transcript** beside a meeting to
finish it and name it in History. Its menu also lets you delete its audio,
keeping the live preview as the transcript. With several unfinished meetings,
the menu also offers **Finish all transcripts** and **Delete all unfinished audio**. A
failed pass is not retried automatically: it would load the large model on the
GPU without being asked and fail again for the same cause.

Meetings are stored in `%LOCALAPPDATA%\PrivateFlow\meetings`, on this PC. Audio is
kept until the final transcript is saved and then deleted by default; audio of a
complete meeting that an earlier run left behind is deleted at start. **Retain
processed audio** preserves it, so **Re-transcribe** on the **History** page can
run again with the languages chosen on the Meetings page and the current
vocabulary. It replaces the transcript, including edits, and asks before it
replaces a finished transcript or edits not yet saved; when it is cancelled or
fails, unsaved edits stay shown and unsaved, and a card on the History page says so. When the final transcript
cannot be saved, after Stop and finish, Finish transcripts or Re-transcribe, the meeting stays as it is saved,
with its live preview or its earlier transcript, and the Finishing failed card says why. Settings → Meeting defaults
holds the languages and the audio retention new meetings start with and how
many days completed meetings are kept; a meeting started on the Meetings page
saves its own choices as the new defaults.
A crash may lose the chunk being written. Transcript speaker/text edits are saved explicitly.
A meeting file damaged so that a time in it cannot be read, such as one edited by hand, still opens, with a
card above the meeting that says what was left out: a transcript row keeps its text, listed last without a
time and left out of the notes and of subtitle exports; marks with such a time are left out, and so is such
audio until the next Finish transcripts or Re-transcribe, which lists its file again with a time estimated from
its place in the recording.
Microphone speech starts labelled You; system audio starts as Remote speaker; an
imported recording starts as Speaker.
Automatic separation of multiple remote speakers is not included; edit labels
per segment when needed.

The **History** page lists past meetings on the left with their date, length
and, for an unfinished one, why it ended unfinished; the meeting being recorded
is listed but cannot be opened. The selected meeting shows on the right under
its title with two tabs, **Transcript** (speaker labels and text editable in
place, **Save edits**) and **Notes**, next to **Copy**, **Export** and a menu
with **Re-transcribe** and **Delete meeting**. The box above the meeting list
searches every meeting.
The list then shows only the meetings with hits and how many, the transcript
highlights the hit rows and opens at the first with the rows around it, and
**Only this meeting** limits the search to the selected one. A search that
leaves out the shown meeting opens the first meeting with hits, unless the shown
one has unsaved edits: then it stays shown and a card above it says why. After
**Stop and finish** such a meeting stays shown too, and the status line says so
after how the meeting ended.
Clearing the box lists everything again and clears Only this meeting. Unsaved
edits are compared with the meeting as saved, the speaker and the text of each
row separately. The first edit reveals a bar with the number of unsaved edits,
**Discard** and **Save edits**. Choosing another meeting then asks
whether to discard them (Cancel keeps the meeting open with its edits).
When saved edits write a name or a technical term that is not in the
vocabulary yet, such as "Lindqvist" in place of "Lindquist" or "STM32" in
place of "s t m thirty two", a note card above the transcript lists them. It
covers every edit of the meeting since its first save after Private Flow
started: a row saved back to what the recognizer wrote leaves the card, which
closes once nothing is left, and Re-transcribe or Finish transcripts closes
it. Its link adds the names and terms at once to the saved ones on the
Vocabulary page, as Learn correction saves its correction. It adds them as vocabulary only, which the recognizer
favors and Local polish and Concise prefer as spellings when they rewrite a
dictation (Concise sends the whole vocabulary to your API with each dictation), and no correction rule; for a correction, use **Learn correction**
or the corrections on the Vocabulary page.
Only names and terms of at most four words and 40 characters are offered, as a
meeting's prompt takes no longer ones. A technical term is offered wherever it
was written. A name is offered
only where it replaced a near spelling of it and its capital marks a name: not
at the start of a sentence (also after "Dr." or "Mr."), not after an article
("die Daten" changed to "die Taten"), and not when the meeting writes either
spelling as an ordinary word elsewhere. Rewording, punctuation and
capitalization are not offered. A German
noun with no article and no ordinary use elsewhere in the meeting can still be
offered as a name. Nothing is added before you press the link, and only edits
made in Private Flow are read. Edits saved with Save in the question of Quit or
Update are not offered, as Private Flow closes right after.

The pencil next to the title renames the meeting, for example one started with
the meeting shortcut while the window was hidden. Enter or **Rename** saves the
new title at once and on its own: rows edited and not saved stay unsaved. Escape
or **Cancel** keeps the old title, and so does choosing another meeting. The
list, the search, exports, the notes (also those a model wrote, whose citations
name the meeting) and the next **Re-transcribe** use the new title. Renaming
waits while a meeting records or a transcript is finished, and while notes are
being written for that meeting. **Copy** puts the transcript on the
clipboard as the TXT export writes it, or on the Notes tab the notes as the
Markdown export writes them, with the rows as shown, also edits not saved yet;
Copy saves nothing. Like Copy text on Dictate it puts plain text on the
clipboard as a normal copy, which Windows keeps in the clipboard history when
that is on.

**Action items**, above the meeting list, shows the action items of every kept
meeting in place of a meeting. They come from the notes each meeting shows, the
ones the Markdown export writes: those a model wrote for it, otherwise the
rule-based notes. Each item shows its owner and due date where the notes name
them, its meeting with the meeting's date, and the cited row as a link that
opens the meeting on the Transcript tab at that row (on the Notes tab, with a
card, when the row is no longer in the transcript). Items with a due date come
first, the soonest first, then the others, each group by the meeting's date; a
due date such as "Friday", "tomorrow" or "next week" counts from the day of the
meeting, and one that names no day, such as "soon", counts as none. **Open**,
the default, lists the items not marked done; **All** lists every item with its
mark. The box before an item marks it done or open again. The mark is saved in
that meeting's own file, on this PC only and never in diagnostics, and is
deleted with the meeting, so retention applies to it as to the meeting; like
the other actions that change a meeting, it waits while a meeting records or a
transcript is finished. A mark names its item by the transcript rows the item
cites and by its text, ignoring case and spacing, so it holds when the notes are
built or written again with the same item, also with another owner or due date,
and holds again after switching back to rules. An item worded differently, or
citing other rows, as after Re-transcribe or an edit of the quoted row, shows as
open again. The list is built from the meetings the History page has loaded, off
the interface thread, and reads the notes again only of meetings that changed.

The Notes tab shows notes built by rules on this PC at once, with a warning
card above them that carries their caveat and a link to the notes setting; a
line saying that a channel recorded no sound stays above the notes. They are made without a model, in the sections a
model writes: a summary of quoted rows (the agenda row, then the most salient
row of each stretch of the meeting), decision candidates (an explicit decision,
or a proposal with the rows that plainly agree to it), action items (a
commitment belongs to its speaker, an accepted request to whoever accepts it,
also with a short reply such as "Sure, by Friday.", "Ja, bis Freitag.", "Gerne."
or "On it.", whose date becomes the due date; a reply that says something else
is no acceptance, and a declined request is left out; the due date only from the
task's own words or the owner's answer), open
question candidates (deferred, said to stay open, or left when the meeting
closes) and the times mentioned (clock times, weekdays, dates and minute marks
such as "minute 42"). Rules for English, German and Spanish phrases decide
this, and where they are unsure they leave a point out; every point quotes and
cites its transcript rows. On the Notes tab a citation reads as its time and
speaker, such as [04:30 · You], and leads to its row on the Transcript tab; after
a re-transcription, which draws the rows anew, it leads to that speaker's row
said at that time, even one merged into a longer row, or else starting up to 2 s
from it. Measured on invented meetings, listed action items
and times are usually right but some are missing, while most decisions and open
questions are missed; the notice says so (see docs/VALIDATION.md).

Notes can also be written by a model, chosen under Settings → Models →
Meeting notes: **Rules on this PC** (the default), **Local model** (the meeting
notes model on this PC; nothing leaves it) or **API** (the Concise API
connection, which receives the title, languages, vocabulary and transcript text
of that one meeting, never audio); in the settings file this is `MeetingNotesStyle`
(`Extractive`, `LocalModel`, `Api`). On the Notes tab, **Write again** lists
the writers for this meeting. Opening the menu sends nothing. The API entry
names the model and destination, including a non-default port, and explains
what it sends. Choose that entry to request notes for this meeting.
For a long meeting the menu shows the number of parts. Before sending more
than one API request, Private Flow asks you to confirm the count and destination.
Each request can incur a charge. Local processing also works in parts. A
single row larger than the context needs to be shortened first. Simultaneous rows
have separate citation identifiers, so a deadline must appear in the cited row.
The line above the notes identifies the writer of the current draft. While the model writes, the tab shows the
progress and a Cancel, and the rest of the app stays usable; with the local
model the progress line adds that a Local polish dictation waits until the notes
are done and locks the page meanwhile, as every dictation locks the Meetings and
History pages until it is done, and that Cancel on the Dictate page keeps the
dictation's Clean text and unlocks the page. Notes a model wrote are stored with the meeting with the model and the
time, shown on later visits and exported as the Markdown notes; **Write again → Rules on this PC** asks before discarding them, and an edited or new transcript is marked as
newer than the notes. The model answers in JSON; every point must cite transcript rows that
exist, times must be clock times, weekdays or dated days, and anything else is
left out and counted. An action item keeps its due date only where the rows it
cites name it too: the same clock time, or a date, a weekday or a relative day
("tomorrow", "morgen", "pasado mañana", "Ende der Woche") in any of the three
languages that falls on the same day, counted from the day of the meeting. A
time said with a.m. or p.m. and a year must match as said, and a day and a time
said together stay together: "Monday at 10:00 and Tuesday at 16:00" does not
support "Monday 16:00". A weekday or a date from another action's row, a
different day or a due date such as "ASAP" is left out and counted; the action
item stays. A wrong due date
thus becomes a missing one. At most 20 times are listed; when the list reaches that
cap, the notes say "Times mentioned stop at 20; the transcript may name more."
The notes language is the one most of the spoken text is in; speaker labels
such as "You" do not count. If a request fails, you see the reason. Existing written notes
remain available until every part succeeds. Choose **Preview rules without replacing notes**
to read the rule-based notes alongside them. Copy and Export keep using the saved
notes. Without earlier written notes the rules supply the fallback.

**Notes templates.** A meeting's notes have the sections of its template:
**General** (the summary, decisions, action items, open questions and times
above, the default), **Stand-up** (done, next and blockers, each with the person
who said it), **One-to-one** (topics, decisions and follow-ups), **Design review**
(decisions, open questions, risks and action items) or **Safety review** (hazards,
mitigations, and open items with their owners). The notes template chip on the
Meetings page chooses the template of the meetings started or imported there and
keeps the choice until it is changed or Private Flow restarts, which starts with
General again; on the Notes tab, the chip above the notes changes the
template of the meeting shown and saves it with the meeting at once, as Rename
does. History names a template other than General after the meeting's time and
length. The rule-based notes follow the template at once, also in the notes
folder. The sections a template
adds list a speaker's statements with words such as "finished", "blocked",
"risk", "overdose" or "alarm" (in English, German and Spanish), quoted with who
said them; a statement with words of two sections, such as an alarm said with the
pressure that sets it off, is listed in both. The rules err toward listing: a
point listed in excess shows in the notes, a missed one does not. In the safety
review every sentence with a hazard word is a hazard candidate, also "This is not
a hazard on its own, but with a single fault it is fatal" and a hazard raised as
a question; a sentence with a safeguard word is a mitigation candidate only when
it has no negation and no word for a missing or not-working state anywhere in it
(such as "not", "nothing", "missing", "broken", "disabled", "bypassed",
"switched off", "is off", "removed", "inactive", "failed", "still open",
"fehlt", "deaktiviert", "umgangen", "abgeschaltet", "ist aus", "entfernt",
"falta", "rota", "desactivada", "apagada" or "inhabilitada", and "muted",
"ignored", "optional", "too late" or "zu spät"). With one, it is
listed as a hazard candidate instead, even without a hazard word ("We don't have
an alarm", "The alarm has been switched off"), and so is a real safeguard said
with such a word ("The watchdog switched off the heater"). This test reads the
whole transcript row: a safeguard denied in the next sentence ("We have an alarm
on the pump. But it has been disabled since the update.") or asked about ("Is
there an interlock on the door?") is a hazard candidate and no mitigation. A
safeguard denied in another row, such as an answer, is not read with it. A row
that opens with thanks or an apology is listed like any other. A negation never
keeps a blocker or a risk out, so plain denials are listed too ("Nothing is
blocked", "I don't see any risk"); only "No blockers" itself is no blocker. A done
item is left out only where its done word is negated ("The bug is not fixed",
"wasn't fixed", "nicht behoben", "fast fertig", "no arreglé"); "The bug is fixed but not deployed
yet" is listed. The notes a model writes are told the same for the safety
review. The next steps, follow-ups and open items are the action items, with
the same owner and due-date rules. The caveat card says what each template's
rule-based notes miss; those of the safety review list only candidates. Every
safety review's notes, also those a model writes, say that they are no hazard
analysis, on the Notes tab, when copied or exported and in the notes folder.
A model writes the template's sections when the button is pressed,
with the same checks: every point must cite rows that exist, and a due date stays
only where its cited rows name it. The request carries the same title, languages,
vocabulary and transcript text as for the General notes; only the instructions
for the sections differ. Notes a model wrote keep their sections when the template
changes, and a card says so: write them again for the new sections, or go back to
the rule-based notes, which have them. The action items of every template's notes
appear in the list across meetings.

**Your own templates.** New template… on either template chip opens an editor
over the window: a name, an optional description and up to 8 sections. Each
section has a heading, a kind (points, points with the person who said them,
action items with owner and due date, or a summary in sentences), what the model
should list there, and, for points, optional words the rule-based notes look for,
separated by commas ("went well, frustrat*"; a * at the end lets the word go on).
A section of points with words lists the statements that say one of them, as the
stand-up's blockers do; one without words is filled only by a model, and the
rule-based notes say so under its heading. The action items follow the same
rules as in every template and appear in the list across meetings. Save checks
the template as the shipped ones are checked and says what to change: a name
another template has, two sections with one heading, two lists of action items
or two summaries, a heading another template uses for its action items, or
instructions too long for the meeting notes model on this PC are refused. A saved
template is offered after the shipped ones, chosen where the editor was opened,
and kept in `notes-templates.json` in the data folder until deleted. While one
of your templates is chosen, the same menu offers Edit and Delete for it. A change
applies at once to the rule-based notes of every meeting that uses it, also to
their files in the notes folder when Write notes to a folder is on; notes a model
wrote stay as written, in the app and in the folder. Deleting a template gives its
meetings the General notes. The meeting notes model on this PC writes your
template's sections and sends nothing anywhere; through the API, the request
carries your instructions for the sections and the headings of the sections of
points with the same title, languages, vocabulary and transcript text as before,
never audio, and only when Write notes is pressed; the template's name,
description and words to look for stay on this PC. A template needs at least
one section of points or action items besides a summary, and a heading may not
end with the words that mark action items in the notes ("check owner and due
date …", "owner is the speaker …"): every heading of your action items ends so,
which keeps their items in the list across meetings also after the template is
changed or deleted. A damaged `notes-templates.json` is never written over:
a card on the Meetings and History pages names it, the template menus offer only
the shipped templates, and no template is saved or deleted until the file is
repaired or deleted.

The notes of every style end with **Marked moments**: each mark's time with the
transcript rows of the 30 s before it and the 10 s after it (at most six), quoted
and cited like the other points. They are built on this PC from the marks; the
request to a model carries no marks. With a screenshot, the History page shows a
thumbnail under the mark that opens the picture over the window.

The meeting notes model is Qwen3.5-4B Q4_K_M (Apache-2.0) with llama.cpp. While
the Local model style is chosen and the model is missing, the Notes tab and the
notes style under Settings → Models offer **Install
the meeting notes model (N GB)** with the download size: the 2.7 GB model plus
the CUDA build of llama.cpp, about 3.4 GB together, or the processor build
without an NVIDIA GPU. Nothing is downloaded before the press. It runs the
pinned, hash-verified `setup-rewrite.ps1 -Part notes` with its progress in both
places, **Cancel installing** stops it and removes the partial download (a new
try downloads it again), a failure is shown with the script's first error
without the user's folders, it waits while a meeting records, and once installed the Notes tab offers **Write again → Meeting notes model on this PC**. Installed while notes are still built by rules or written through
the API, for example by **Install recommended**, a card under Models offers
**Use it for meeting notes**; on a PC with an NVIDIA GPU another offers **Use it
for Local polish**, with its cost: the first polish took 4.8 to 5.0 s on the GPU
instead of about 10 s with the Local polish model, then 0.42 s, and it holds
about 3.1 GB of GPU memory while loaded. Each offer chooses the model in the
How they run section, where it is stored like any other choice. The script can also be run by hand. Notes with a missing model
fail at once with the reason; they neither wait for a running Local polish
dictation nor stop its warm server. The model
is loaded only while notes are written and unloaded right after, with all
layers on the GPU that fit beside the speech models (about 3.9 GB at its 32,768
token context, enough for meetings of about 80 minutes; settings
`MeetingNotesGpuLayers` and `MeetingNotesContextTokens`). On invented meetings
of 15 to 60 minutes it wrote notes in 19 to 29 s, each in the meeting's main
language, and found every decision and 95 % of action items
(docs/VALIDATION.md). The Qwen3-4B model that Local polish installs, about the
same size, is refused for notes, also under another file name: in its one test,
on the processor with an earlier prompt, it cited unrelated rows and missed
decisions. It has not been measured on the GPU or with today's prompt. In the Local
processing models card under Models, the meeting notes model can run on the processor only: a
synthetic 50-minute meeting took 166 s there against 28 s on the GPU. A Local polish dictation that arrives
while notes are written waits for them, up to the time set under Settings →
Text style → **Wait for meeting notes** (two minutes by default) and says so in a card on the Dictate page and the tray;
past the limit it pastes Clean. During the wait Escape is released to the other
programs, so only **Cancel** on the Dictate page cancels it: it keeps the Clean
text there, pastes nothing and leaves the clipboard untouched. Once the wait is
over, Escape cancels again until the paste; while the polish runs after the wait,
Escape and Cancel likewise keep the Clean text without pasting it. After a wait the
text is pasted only if its window is still in front by itself, never brought
back to the front; otherwise it stays on the Dictate page with a notice and the
clipboard is left alone. Without the Local polish model the dictation does not
wait and uses Clean at once.

Search is lexical, not a semantic answer generator; numbers compare like the accuracy suite compares
them, so "12:34", "1234", "12.34", "twelve thirty-four", "doce y treinta y
cuatro" and "zwölf Uhr vierunddreißig" find each other, and "minute 40" finds
"minuto cuarenta". Names with digits are searched whole ("I2C" does not find
"two"), a compact query finds its spaced form ("9am" finds "9 a.m.", "10km"
finds "10 km"), and the German article "ein" is the number one only in a number
or time ("um ein Uhr dreißig" is found as 1:30, "ein Problem" not as one).
**Export** is a menu: the Transcript (TXT), Timestamped subtitles (SRT), Notes
with cited rows (Markdown, with the marked moments and their times), Action
items as calendar tasks (iCalendar, `.ics`) or a Meeting backup with notes, kept
audio and screenshots (private ZIP of the meeting's record, its kept audio and
the pictures its marks name, with notes.md naming each one), always as saved. With unsaved
transcript edits it asks **Save your changes?** first: **Save** saves them and
exports them, **Don't save** exports the saved transcript and keeps the edits
unsaved on the page, and Escape exports nothing. The calendar file holds one
task per action item of the notes the meeting shows (those a model wrote, else
the rule-based ones), with the owner, the due date as said and the times of the
cited rows in its description. A weekday is the next such day after the
meeting, a date without a year the next such date, and a clock time alone is on
the meeting's day; a due date such as "end of the week" gives no due date. A
part of the day sets the hours, so "3:00 de la tarde", "3 Uhr nachmittags" and
"3:00 in the afternoon" are 15:00; when the clock time does not fit its part of
the day, the task gets the day without a time. An item marked done on the
History page is a completed task. Exported again, also after notes are written
again, an item keeps its task identifier while its text and the rows it cites
stay the same, whatever the other items are; rewording an item, or changing the
rows it cites, gives it a new identifier. Whether an app updates tasks it
imported before by that identifier, instead of adding them again, depends on
the app and has not been tried yet. Task apps that read iCalendar tasks, such
as Thunderbird, can import the file; Outlook and Google Calendar import only
events from such files. The file stays on this PC until you import it.
**Write notes to a folder** under Settings → Meeting defaults, off by default,
also writes each meeting's notes, as the Notes export writes them, to
`date title.md` in a folder you choose, such as an Obsidian vault, whenever a
final transcript or edits are saved, notes are written, or Back to rule-based
notes is pressed. A short header names the meeting and holds a hash of the
notes below it, so Private Flow replaces only that meeting's own file, and only
while it is as Private Flow wrote it: once you or another app changed it, also
its header, it is left as it is and a card on the meeting says so; delete or
rename it to have the notes written again. A file of yours or of another
meeting with the same name stays, and the meeting gets `date title (2).md`
instead. When you rename a meeting that has a file there, the file is renamed
with it, to the first free name of the new title, and then takes the notes with
the new title. A file changed since Private Flow wrote it is renamed too and
keeps its content. Nothing in the folder is deleted, and while another program
holds the file open a card says that it could not be renamed. The folder must exist, lie outside Private Flow's data folder and be
reached without a link or junction on its path; otherwise saving the setting is
refused, and a write that fails later shows a card with the reason. Deleting a
meeting, and uninstalling, keep these files. A network folder gets the notes
directly, and so does a cloud folder whose sync app does not mark it as a link.
A folder inside OneDrive is refused, also one kept on this device: OneDrive
marks its folders the way Windows marks a link. Choose a folder outside
OneDrive. Choose **Retry** after restoring access to a folder or file.
To restore a backup, choose **Import recording** on Meetings and select the
Private Flow backup ZIP. Confirm to create a separate local meeting. Existing
meetings stay unchanged. A backup can contain screenshots and retained or
unfinished audio, so store it privately. If Windows blocks audio cleanup after a
completed meeting with retention off, the backup excludes that audio. Choose
**Retry cleanup** after closing other programs using the recording. History
reports unreadable meetings and leaves their folders intact.

Set retention under Settings → Meeting defaults. If any completed meetings
are older than that period, **Review** below the History list shows the
confirmation before deleting them. Unfinished meetings are kept. **Delete meeting** removes its local
folder with its audio and screenshots.

## Install and setup

Download `PrivateFlow-win-x64.zip` from the [public releases](https://github.com/DemonicPsychoII/PrivateFlow/releases), extract it, and run the included installer from the extracted folder:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Autostart
```

The installer downloads and verifies the local speech engine and models on first
install and says how much it downloads first: about 4.6 GB with an NVIDIA GPU
(the CUDA engine, `large-v3-turbo` for dictation and `large-v3` for meetings),
about 160 MB without. You can also choose **Install recommended** under Settings → Models.
Windows x64 and PowerShell 5.1 or newer are required. The app runs locally after
setup; model downloads need a network connection.

From a checkout, with .NET 10 SDK:

```powershell
.\scripts\build.ps1 -Portable
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Autostart
```

It installs to `%LOCALAPPDATA%\Programs\PrivateFlow` and adds a Start-menu shortcut;
a shortcut that opens another existing installation is kept. It preserves
settings and models and removes the browser download mark. Autostart is opt-in. No code-signing certificate is included.

### Uninstall

The package ships `scripts\uninstall.ps1`. For an installed copy:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\PrivateFlow\scripts\uninstall.ps1"
```

It removes a default installation and nothing else: the program folder
`%LOCALAPPDATA%\Programs\PrivateFlow` and copies the installer left next to it
(`PrivateFlow.new-*`, `PrivateFlow.old-*`), the data folder
`%LOCALAPPDATA%\PrivateFlow` with everything in it (settings, the cloud reader
token, models and runtimes, downloads, **saved meetings with their transcripts,
notes and audio**, **your WAV dictations** in `Recordings`, **your voice memos** in `memos.json`, and any file you put there yourself), the dictations kept as
test clips in `%USERPROFILE%\PrivateFlowEvaluation\dictation-clips` (their audio
and corrected text; the folder above it stays), the Start-menu shortcut
and the autostart entry when they start this installation, and the installer's
and updater's leftovers in `%TEMP%`. First it lists each location with its size,
the number of saved meetings, voice memos and kept test clips and each model, then asks you to type `UNINSTALL`;
anything else cancels. `-WhatIf` only lists. `-Force` skips the question and ends
a running Private Flow, for unattended use. Deleted meetings cannot be recovered;
export what you want to keep first.

If Private Flow is running, quit it from the tray icon (Quit) first, or let the
script end it and its helpers after the confirmation; only programs running from
the two folders and the PowerShell and curl processes they started are ended. A
file still in use is named in the report and the exit code is 1; run the script
again once it is free. Links inside the folders are removed as links, never
followed; the one case the script cannot rule out is another program on the same
account replacing a subfolder with a link in the instant between the script's
check and the deletion.

A relocated or custom installation is refused before anything is listed: a
program or data folder that is a junction or symbolic link or has one on its
path, a program folder without `PrivateFlow.exe`, or an unusual `LOCALAPPDATA`.
Remove such an installation by hand: quit Private Flow, then delete its program
folder, its data folder (also the one `PRIVATE_FLOW_DATA_DIR` names, and the
target of a link), the Start-menu shortcut "Private Flow" and the value
`PrivateFlow` under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. Engine
or model files you keep outside the data folder and an API key environment
variable stay; delete them by hand if you no longer need them.

### Updates

**Update** and the tray notification use the latest stable
[public release](https://github.com/DemonicPsychoII/PrivateFlow/releases) by
default. The check queries GitHub anonymously, ignores drafts and pre-releases,
and offers only a higher `vX.Y.Z` version. With no release yet, no network, or a
GitHub error or rate limit, the background check stays silent. **Update** says
"Private Flow is up to date" when the newest release is not newer, and "The
update did not start" when the check failed. To install the
latest release by hand with an existing installer:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -FromRelease
```

Each release needs `PrivateFlow-win-x64.zip`, `manifest.json`, `SHA256SUMS`
and `SHA256SUMS.sig`. The installer verifies `SHA256SUMS.sig` with the public
release key it holds (`$taskReleaseKey`, ECDSA P-256), requires the ZIP and the
manifest to match the signed `SHA256SUMS`, and checks the ZIP size and SHA-256
against the manifest and GitHub's asset digest when present. A release without
a valid signature is refused. Downloads and engine setup finish before the
installed app is replaced. Private Flow's own files are not Authenticode-signed
yet (see Smart App Control below).
The installer refuses an equal or older release unless `-Force` is supplied;
this also applies when `-FromCloud` falls back to releases. A missing public
repository or stable release is explained explicitly (HTTP 404).

An optional compatible update server can supply internal integration builds.
Store its URLs and reader token once per Windows user (the token prompt hides
input; press Enter to keep an already stored token):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -SetCloudToken -CloudUrl https://updates.example.org -CloudWakeUrl https://updates.example.org/healthz
```

The token is DPAPI-encrypted in `%LOCALAPPDATA%\PrivateFlow\cloud-reader.token`;
the URLs are stored beside it in `update-server.json`. Omit `-CloudWakeUrl` if
the server needs no wake request. With both usable configuration and a token,
the app and `install.ps1 -FromCloud` use that server's `integration` channel,
including its existing build comparison and optional GitHub CLI change list.
A server outage stays silent and does not change the selected source.
Without both, the app uses public releases; `-FromCloud` also falls back to
releases and prints a configuration notice. Older installs with only a token
show a proactive app notice and tray notification with the command above to
restore integration updates, keeping the stored token. Installed copies check
two minutes after start and once a day; the tray offers updates between
dictations. Update-server builds are checked by size and SHA-256 against the
server's listing, not by the release key's signature, so use only a server you
control.

Public releases are built by the public repository's release workflow on
GitHub's runners from the tagged sources: it builds and checks the snapshot,
packages it, signs `SHA256SUMS` with the release key, which only the
repository's release environment holds, and leaves a draft release that the
owner publishes.

To prepare a public source snapshot, run `scripts/export-public.ps1 -Target
<empty folder> [-Commit <commit>]`. It exports the committed tree (HEAD by
default) without history or the internal paths the commit lists, with the
public release workflow as its only workflow,
with the public counterparts of internal documents and without internal
release notes, and rejects private-detail patterns, the internal runner label
and the name of the development repository before reporting success.

The API-based text features have no default endpoint. Set the API base URL,
model and key environment-variable name under Settings → Text style to use
them. Explicit saved endpoints survive updates. An older settings file with no
endpoint key shows a notice to configure it; until then Concise uses Clean and
API meeting notes use extractive notes, with a visible fallback reason.

**Speech recognition** in Settings chooses where speech recognition runs (Automatic, GPU or CPU)
and which model it uses (Automatic, large-v3-turbo, medium or base); **Apply**
downloads what is missing and switches. It also holds **Set up Local polish** (the same
install as under Models), the speech detection switch, the keep-warm choices for the speech model and Local polish and the engine and model paths
(stored when you leave the field), shows the status of the
engine and models and what may leave this PC, runs the synthetic speech check
with cold/warm timings, and exports metadata-only diagnostics. Diagnostics
exclude audio, transcripts, prompts, credentials, endpoints and private paths.
While a setup or check runs there, dictation and Transcribe file do not start;
a card on the Dictate page asks to finish the setup or check under Speech recognition
first. Downloads happen on Apply, at the first setup and once
after each update; subsequent local inference is offline.

Automatic follows the recommended setup for this PC. After each update, the
restarted app reapplies it once in the background and shows a notification when
the model changed; a failed download keeps the current model and retries at the
next start. A specific choice is kept, and paths typed in by hand are never
replaced by an update. Existing installs whose paths setup wrote count as
Automatic.

`setup-engine.ps1` pins whisper.cpp v1.9.2, Whisper weights and Silero v6.2.0.
It chooses CUDA with `large-v3-turbo-q8_0` when NVIDIA tooling is present,
CPU/base otherwise; override with `-Backend cpu|cuda12 -Model
base|medium|large-v3-turbo-q8_0`. The turbo model uses about 874 MB of weights,
medium about 1.5 GB and base about 148 MB. Automatic on CUDA also installs
`large-v3` (3.1 GB) for the final pass of meetings and files, which can wait
for it; dictation keeps the faster turbo model. It downloads and unpacks the runtime
only when the archive changed or a file of it is missing, writing only the files
that are missing or differ, so a running speech worker keeps its files, and
deletes the archive once it is unpacked and checked. Upgrades install a
missing Silero detector without resetting a deliberate engine/model choice.

### Models

Settings → **Models**, before Speech recognition, starts with **Recommended for
this PC**: what it read on this PC (graphics card and its memory, total and free
now, whether it is an NVIDIA GPU the CUDA builds use, processor, memory, free
disk space; read locally, nothing is sent) and three buttons. What they install
is the transcription setup Automatic installs here (asked from
`setup-engine.ps1 -Recommend`, so it is exactly what Apply with Automatic
installs) and the meeting notes model for meeting notes and Local polish; a
line says so where this PC needs otherwise: the notes model on the processor
without an NVIDIA GPU, none with less than 8 GB of memory, or too little disk
space. **Install recommended** installs what is missing of both, and
**Install transcription models** and **Install local processing models** each
group, every button with its size and disabled once nothing is missing. The
transcription group is Apply with Automatic, so it switches dictation to those
models; where speech recognition was chosen by hand (another processor or
model, or paths entered by hand) the card says so and the press asks first,
naming what changes. One install, removal, Apply or check runs at a time on the
Models page and under Speech recognition, with Cancel on its bar; every other
Install, Remove and Apply is disabled until it has finished. The table lists every model Private Flow can download, including Whisper large-v3-turbo, medium and base for
dictation, large-v3 for the final pass of meetings and files, the Silero voice
detector, the Local polish model and the meeting notes model. Each row names
what it is for, its download size and the size of its file on disk, whether it
is installed and what uses it, and where it runs, read from the configuration in
use: the speech engine build, the GPU layers the polish and notes servers are
started with. Choose **Install** beside a model. An installed model has **Remove** in its menu.
Install runs the same pinned setup script as everywhere else, shows the shared
progress bar and turns into **Cancel installing** while it runs; a speech model
is only downloaded and verified, and **Apply** under Speech recognition switches
to it. Remove asks in the window first, deletes only a model file Private Flow
installed in its own models folder, and for the Local polish or the meeting notes
model also the llama.cpp runtime its setup unpacked, unless the other one runs from
it (the question names both sizes); it refuses with the reason a model
something uses (the dictation model, the final-pass model, the speech detection
model, the model chosen for Local polish or for meeting notes) and any model
while a dictation, a meeting, a setup or notes run. Install and Remove act at
once; nothing is downloaded before a press.

The transcription card also shows which speech models dictation and the final
pass use (chosen under Speech recognition, with a link); the local processing
card holds the choices that are preferences: which model Local polish runs, whether the meeting notes model
runs on the GPU or the processor only (on a PC with an NVIDIA GPU), and how
meeting notes are written (rules, the meeting notes model or the API; this moved
here from Meeting defaults, which links to it). A choice whose model is missing
says so and offers Install next to it; once the meeting notes model is
installed, cards above the list offer it for these choices. All names, sources, sizes and hashes come
from `scripts/models.json`, which the setup scripts and the installer read and
the app has built in.

### Smart App Control

Smart App Control runs only code signed with a certificate Microsoft trusts or
rated safe by Microsoft's cloud reputation service. Private Flow and the pinned
whisper.cpp runtime are unsigned, so every file depends on a reputation verdict
that is per file and can change from day to day. The speech worker therefore
loads only the GPU backend and the one CPU backend this processor uses, instead
of every CPU variant; if that variant is blocked, it falls back to the next
one. A blocked core runtime file or a freshly built `PrivateFlow.exe` still
stops speech or launch until Windows rates it; the error card names the file
being loaded, which may be the one that needs the blocked file. Blocks are listed in Event Viewer under Applications and Services Logs,
Microsoft, Windows, CodeIntegrity, Operational (event 3077). Signing with a
Microsoft-trusted certificate, such as Azure Artifact Signing, removes the
dependency on reputation; switching Smart App Control off in Windows Security
also does, at the cost of that protection.

Optional `setup-rewrite.ps1`, run by **Set up Local polish** or Install under
Models, pins llama.cpp b11577 and Qwen3-4B Q4_K_M (about 2.5 GB), as listed in
`scripts/models.json`. It verifies every download by SHA-256, unpacks llama.cpp
only when it is not in place yet and deletes the archive afterwards, runs rewriting on
the processor, and does not change the selected text style.
`setup-engine.ps1 -Download <model>` downloads and verifies one speech model or
the Silero detector into the models folder without changing a setting.
`-Part notes`, run by **Install the meeting notes model**, installs the meeting
notes model the same way. Run by Private Flow, the setup scripts never write
`settings.json`: they hand back what they installed and the app stores it like
any other change, so preferences changed during a setup stay. Run by hand from a
terminal, they write `settings.json` themselves only while no Private Flow runs
on that data folder, holding its `settings.lock`; while one runs, they stop
before downloading anything: close Private Flow, or install from Settings →
Models inside it. `install.ps1`, and with it the in-app update, downloads first
and stores the new paths only after it has stopped the running app, before it
starts the new one. A running Private Flow holds `instance.lock` in its data
folder; both lock files stay there and are released when their program ends. The server binds only to loopback,
requires a random bearer key, discards logs, and stops on a failure, on a cancellation
while a polish starts it, or once it has been idle for the time set under **Keep
Local polish warm** (five minutes by default; never with Until Quit). A start
while you dictate is not cancelled with the dictation. It stops in the background, so the
window stays responsive while it ends. Models, recordings, settings and packages stay
outside Git. There is no telemetry or silent cloud fallback.

A `settings.json` whose content is not valid settings, for example after a
mistyped value in a hand edit, is never overwritten: Private Flow renames it to
`settings.json.unreadable-<date and time>` beside it, starts with the default
preferences and says so on Dictate, with the reason, until a preference is
changed and stored. Correct the kept file and rename it back while Private Flow is closed to
use it again. A `settings.json` that another program holds open or that cannot
be accessed is not touched: Private Flow says so at start and offers to try
again or quit, instead of starting with the defaults.

## Verification and limits

```powershell
.\scripts\build.ps1 -Portable
.\scripts\smoke-test.ps1
.\scripts\ui-smoke-test.ps1
```

The build treats warnings as errors and runs the pure safety checks; the smoke
tests use generated audio and isolated data folders and can run beside your own
Private Flow. The diagnostic and evaluation modes are in a separate verification
host, `PrivateFlow.Verification.exe`, which the build puts beside the package
and not into it; they run only with a `PRIVATE_FLOW_DATA_DIR` outside
`%LOCALAPPDATA%\PrivateFlow`. What each check
covers is in [test coverage](TEST_COVERAGE.md); what is verified, what has
been tried for real, what is not verified and the measured figures are in
[validation](VALIDATION.md). CI cross-builds and packages Windows
in an isolated Linux guest; Windows UI and audio checks stay local.

Limits to keep in mind: accessibility metadata cannot identify every custom
password control, and the foreground check and the paste have a narrow race in
Windows. Elevated apps can reject insertion. Clipboard managers may ignore
Windows exclusion formats. Review sensitive outputs and use a disposable
document for your first insertion tests. Deleting a meeting is not forensic
erasure; private exports and retained recordings need storage you control.

See [implementation scope](IMPLEMENTATION.md) and
[release notes](RELEASE_NOTES.md) for the changes by date.
