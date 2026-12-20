# Full feature implementation

Implementation of fourteen feature opportunities was requested on 2026-10-13.

## Scope and architecture

1. WASAPI endpoint selection persists an opaque endpoint ID; an empty ID follows
   the Windows default. Endpoint notifications refresh the picker. Losing a
   pinned endpoint ends capture and never silently switches microphones.
2. Rewrite responses require complete output. Technical mode validates protected
   content conservatively; ambiguity falls back to Clean. Fallback is visible.
3. An isolated whisper.cpp v1.9.2 child holds the native context. Requests use a
   current-user-only named pipe, bounded PCM chunks and immutable session settings.
   Cancellation kills the child when needed; a new child cannot deliver stale text.
   The child loads the CUDA backend and the single best CPU backend in ggml's own
   score order rather than mapping every variant, because Smart App Control rates
   each unsigned file separately. Load failures fail quietly and name App Control blocks.
4. Pinned Silero VAD gates speech processing. Recording always stops explicitly.
5. Local dictionary hints and whole-phrase aliases are separate. Corrections are
   learned only through an explicit action in Private Flow's editor.
6. Snippets expand once, with longest-match precedence, quote protection and a
   literal mode. Snippet bodies bypass rewriting and contain only text.
7. Explicit formatting/spelling mode composes newlines, bullets and identifiers;
   it does not emit an Enter key. Exact remains verbatim. Technical mode adds code
   commands (casings and spoken symbols); their code is kept through Clean and
   must survive a rewrite unchanged.
8. Task profiles snapshot language, style, vocabulary and formatting at start.
   Tray selection and profile shortcuts are explicit; executable matching cannot
   implicitly activate API rewriting.
9. The latest original/final result and diff remain in RAM, with tray recovery.
10. Audio file import uses the local pipeline and always opens a preview.
11. Setup/health checks and exported metadata-only diagnostics never contain
    audio, transcripts, screenshots, prompts, credentials or private paths.
12. Optional local polish uses a pinned llama.cpp runtime and Qwen3-4B Q4 model.
    Setup downloads are explicit. CPU rewriting avoids competing with GPU ASR.
    Output integrity checks and deterministic Clean fallback still apply.
13. Dictation capture feeds a bounded processing queue in RAM. Backpressure ends
    an overloaded recording with a clear error rather than growing without bound.
    Only the finalized session is inserted, after explicit stop.
14. Meeting capture is a separate user-started microphone/system-audio workflow.
    Separate local channel chunks survive interruptions. Timestamped transcripts,
    editable speakers, local summaries, evidence-linked actions, archive search
    and grounded questions use local data. The first archive lives on the PC;
    explicit export supports owner-managed backups without a required server.
    A mark flags a moment of the recording; when the owner turns it on, it also
    stores a PNG of the window in front in the meeting's folder, which stays on
    the PC, is never sent to the API and is deleted with the meeting.
    Import recording decodes an audio file the user already has into the same
    channel chunks on this PC and runs the same final pass; the file is only read.
    A meeting starts with the default title; finished while its page is watched,
    it opens on History with the title editor, and a rename moves its file in
    the notes folder (`NotesFolder.Rename`).
15. The window says at its top where audio and text go (`ContentPrivacy`): "On
    this PC" while no preference can send text, "API in use" while the Concise
    text style without Literal mode, a profile with it, or meeting notes
    through the API are chosen. It is built from the stored preferences and the
    shown ones together, so a choice counts while it is not stored yet and a
    stored one until it is replaced; the indicator may say "API in use" too
    early or too long, never "On this PC" while text can be sent. It only
    displays: what is sent is decided where it always was (`DictationPipeline`,
    the notes button).
16. Preferences are stored as they change (`MainWindow.StoreChanges`), each
    control's settings on their own (`PreferenceSections.Storable`), so a value
    that cannot be stored waits on a card in its section and does not hold back
    the others; a text field of Settings is stored when it loses the keyboard.
    The shared settings object still holds exactly what `settings.json` stores,
    and a dictation or a meeting takes its preferences from it alone, after a
    store that was still queued has run. Changed shortcuts are registered with
    Windows before it is decided what is stored, so nothing is stored that
    depended on a combination Windows refused. Undo shows the values from before
    the last change and stores them; another writer's store of one of them
    ends it.

Persistent dictation history remains off. Voice memos are the one exception (the
owner, 2026-11-23): the text of the newest 5 memos, never audio, stays in
`memos.json` in the data folder until deleted; memos are never pasted. Meeting retention is configurable and
deletion acts only on entries in the app-owned meeting archive. Local models,
recordings and settings stay outside Git. Default API Concise stays opt-in.

## Validation

Use scripts/build.ps1 -Portable. Add behavior-level regressions for rewrite
integrity, phrase expansion, profile snapshots, chunk boundaries, archive path
containment, citations and retention. Use generated audio for native ASR/VAD,
warm/cold measurements, chunked transcription and meeting archive fixtures.
Diagnostic UI instances use an isolated data root and do not activate microphone
capture, global shortcuts or insertion. Real microphone and app-insertion trials
remain owner-initiated; report any unverified behavior plainly.

## Progress

- All fourteen opportunities have an implemented workflow. Version 0.4.0 adds
  the workspace UI, native worker, pinned VAD/local polish setup and local archive.
- Version 0.5.0 (2026-11-17) is the first beta; builds after it are 0.5.n, one
  number for each change to the shipped app (RELEASE_NOTES.md).
- 200 behavior/preference checks pass. Real synthetic speech verifies CPU and
  CUDA transcription, silence rejection, warm reuse, cancellation, long files,
  meeting recovery, speaker persistence and local polish. See VALIDATION.md.
- Meeting notes/questions use extractive evidence, lexical retrieval and editable
  channel labels. Automatic remote-speaker diarization, semantic generated answers
  and automatic server backups remain future extensions; they are not required
  for these evidence-based workflows.
- Live microphone/device events, loopback timing and actual shortcut/insertion
  trials remain manual. No real microphone or existing app received test
  input.
