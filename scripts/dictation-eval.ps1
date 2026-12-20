# Measures dictation through the app's own path: the recording is transcribed in the live 20 s windows, the language is
# resolved as after a recording, and every output style runs on the same transcript. Concise talks to a loopback echo stub.
[CmdletBinding()]
param(
    [string]$App = '',
    # <auto|fixed>[-no-detection]: auto detects each recording's language, fixed selects the language it is spoken in.
    [string[]]$Configuration = @('auto', 'auto-no-detection', 'fixed'),
    # Real FLEURS utterances per language; 0 leaves real speech out.
    [int]$RealSpeech = 30,
    # Writes the recordings as an audio library for the test build (--library-audio) into this folder outside the repository, then stops.
    [string]$LibraryOutput = '',
    # en, de or es measures only the recordings in that language; empty measures all.
    [ValidateSet('', 'en', 'de', 'es')][string]$Language = '',
    # Downloads the assets and synthesizes the clips, then stops (scripts/verify.ps1 does this once before its jobs).
    [switch]$PrepareOnly,
    # Matched clips for each shipped pack and controls, scored separately from the standard corpus.
    [switch]$TermPacksOnly,
    [switch]$ShortBenchmark,
    [string]$EnginePath = '', [string]$ModelPath = '', [string]$VadModelPath = '', [string]$EngineLabel = '', [string]$MeetingModelPath = '',
    # Local polish with an installed llama-server and model: -LocalPolishModel PolishModel runs them as the app runs the Local polish
    # model (on the processor), MeetingNotesModel as it runs the meeting notes model (on the GPU, automatic layers). Without both
    # files Local polish is skipped and falls back to Clean, as when it is not set up.
    [string]$LocalPolishEnginePath = '', [string]$LocalPolishModelPath = '', [ValidateSet('PolishModel', 'MeetingNotesModel')][string]$LocalPolishModel = 'PolishModel',
    # How often each recording is transcribed and each case polished, for their times: the report gives each one's median and every time.
    [ValidateRange(1, 20)][int]$Repeat = 1
)
. (Join-Path $PSScriptRoot 'eval-common.ps1')
$App = Get-VerificationHost $App
# powershell.exe -File passes a list as one comma-separated string.
$Configuration = @($Configuration | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
foreach ($taskEntry in $Configuration) { if ($taskEntry -notmatch '^(auto|fixed)(-no-detection)?$') { throw "Unknown configuration $taskEntry." } }
$taskEngine = Resolve-Engine $EnginePath $ModelPath $VadModelPath $EngineLabel $MeetingModelPath
$taskRoot = Join-Path $EvalOutput 'dictation-eval'
$taskData = Join-Path $taskRoot 'data'; $taskReports = Join-Path $taskRoot 'reports'
foreach ($taskFolder in $taskData, $taskReports) { New-Item -ItemType Directory -Force -Path $taskFolder | Out-Null }
$taskVoices = Get-VoiceTable

$taskCases = New-Object System.Collections.Generic.List[object]
$taskTurn = 0
# Spoken is what the voice says; Reference marks the words as spoken, Edited what Clean should paste when it differs.
function Add-Case([string]$name, [string]$language, [string]$spoken, [hashtable]$options = @{}) {
    $speaker = $(if ($options.Speaker) { $options.Speaker } else { @('Alice', 'Ben', 'Carl')[$script:taskTurn++ % 3] })
    if ($ShortBenchmark -and ($language -ne 'en' -or $name -notin 'numbers', 'names-vocabulary', 'technical')) { return }
    $voice = $taskVoices["$speaker|$language"]
    if (-not $voice) { return }
    $clip = $(if ($options.Clip) { $options.Clip } else { Get-Clip $voice $spoken })
    $case = [ordered]@{ Name = "$language-$name"; Language = $language; Clip = $clip; Source = 'synthetic'; Reference = $spoken; Edited = $null
        SpokenFormatting = $false; LiteralMode = $false; TechnicalMode = $false; Vocabulary = ''; Corrections = @(); Snippets = @(); Checks = @(); Tags = @($speaker) }
    foreach ($key in $options.Keys) { if ($key -ne 'Speaker') { $case[$key] = $options[$key] } }
    $taskCases.Add($case)
}
function Check([string]$description, [string]$style, [hashtable]$test) { $check = [ordered]@{ Description = $description; Style = $style; Includes = $null; Excludes = $null; Text = $false }; foreach ($key in $test.Keys) { $check[$key] = $test[$key] }; $check }
function Rule([string]$original, [string]$replacement, [string]$language = 'auto') { [ordered]@{ Original = $original; Replacement = $replacement; Language = $language } }

# English
Add-Case 'numbers' 'en' 'The battery test on unit [forty-two] finished at [twelve thirty-four] and it did [not] fail.'
Add-Case 'names' 'en' 'Please send the report to [Okafor] and [Lindqvist] before [Friday].' @{ Tags = @('vocabulary-off') }
Add-Case 'names-vocabulary' 'en' 'Please send the report to [Okafor] and [Lindqvist] before [Friday].' @{ Vocabulary = 'Okafor, Lindqvist'; Tags = @('vocabulary-on'); Speaker = 'Ben' }
Add-Case 'technical' 'en' 'Set the timeout to [five hundred] milliseconds and do [not] change the [UART] baud rate.'
Add-Case 'correction-name' 'en' 'Send it to [Peter], sorry, I meant [Maria].' @{ Edited = 'Send it to [Maria].'; Checks = @(
    (Check 'Clean applies a spoken name correction' 'Clean' @{ Includes = 'Maria'; Excludes = 'Peter' }), (Check 'Exact keeps the spoken correction' 'Exact' @{ Includes = 'Peter' })) }
Add-Case 'correction-number' 'en' 'We need [twelve] boards, sorry, I meant [fourteen] boards.' @{ Edited = 'We need [fourteen] boards.'; Checks = @(
    (Check 'Clean applies a spoken number correction' 'Clean' @{ Includes = '14'; Excludes = '12' })) }
Add-Case 'scratch-that' 'en' 'Keep this sentence. The draft is ready. Scratch that.' @{ Edited = 'Keep this sentence.'; Checks = @(
    (Check 'Clean withdraws a sentence after scratch that' 'Clean' @{ Excludes = 'draft' })) }
Add-Case 'fillers' 'en' 'So, um, I think we should, uh, ship it on Friday.' @{ Reference = 'So I think we should ship it on [Friday].' }
Add-Case 'paragraph' 'en' 'First point new paragraph second point comma okay.' @{ SpokenFormatting = $true; Edited = 'First point second point okay.'; Checks = @(
    (Check 'Spoken formatting turns new paragraph into a paragraph break' 'Clean' @{ Includes = "`n`n"; Text = $true })) }
Add-Case 'numbered' 'en' 'Steps numbered item flash the board numbered item reset it.' @{ SpokenFormatting = $true; Edited = 'Steps 1 flash the board 2 reset it.'; Checks = @(
    (Check 'Spoken formatting numbers dictated items' 'Clean' @{ Includes = "`n2. "; Text = $true })) }
Add-Case 'email' 'en' 'Hi Anna, thanks for the update. I will send it by [Friday]. Best regards, Alex.' @{ SpokenFormatting = $true; Checks = @(
    (Check 'Spoken formatting lays out an English email greeting' 'Clean' @{ Includes = "Hi Anna,`n`n"; Text = $true }), (Check 'Spoken formatting lays out an English email closing' 'Concise' @{ Includes = ",`nAlex"; Text = $true })) }
Add-Case 'snippet' 'en' 'Please add my signature at the end.' @{ Snippets = @(Rule 'my signature' "Alex Meyer`nTest Engineer"); Edited = 'Please add Alex Meyer Test Engineer at the end.'; Checks = @(
    (Check 'Clean expands a snippet' 'Clean' @{ Includes = "Alex Meyer`nTest Engineer"; Text = $true }), (Check 'Concise keeps the snippet body' 'Concise' @{ Includes = "Alex Meyer`nTest Engineer"; Text = $true }),
    (Check 'Exact leaves the snippet phrase' 'Exact' @{ Includes = 'my signature' })) }
Add-Case 'alias' 'en' 'I dictated this with private flow today.' @{ Corrections = @(Rule 'private flow' 'PrivateFlow'); Edited = 'I dictated this with PrivateFlow today.'; Checks = @(
    (Check 'Clean applies an alias' 'Clean' @{ Includes = 'PrivateFlow'; Text = $true })) }
Add-Case 'alias-other-language' 'en' 'I dictated this with private flow today.' @{ Corrections = @(Rule 'private flow' 'PrivateFlow' 'de'); Speaker = 'Ben'; Checks = @(
    (Check 'A German alias stays out of English dictation' 'Clean' @{ Excludes = 'PrivateFlow'; Text = $true })) }
Add-Case 'code-commands' 'en' 'Set camel case motor speed end case to [five hundred] and call snake case reset driver open paren close paren.' @{ TechnicalMode = $true
    Edited = 'Set motorSpeed to [five hundred] and call reset_driver().'; Checks = @(
    (Check 'Technical mode writes a camel case identifier' 'Clean' @{ Includes = 'motorSpeed'; Text = $true }), (Check 'Technical mode writes a snake case call' 'Clean' @{ Includes = 'reset_driver()'; Text = $true }),
    (Check 'Concise keeps the dictated identifier' 'Concise' @{ Includes = 'motorSpeed'; Text = $true }), (Check 'Exact keeps the spoken commands' 'Exact' @{ Excludes = 'reset_driver()'; Text = $true })) }
Add-Case 'literal' 'en' 'Send it to [Peter], sorry, I meant [Maria].' @{ LiteralMode = $true; Speaker = 'Carl'; Checks = @(
    (Check 'Literal mode keeps the spoken correction' 'Clean' @{ Includes = 'Peter' })) }
Add-Case 'quote' 'en' 'He said quote never trust the build end quote and left.' @{ Edited = 'He said never trust the build and left.'; Checks = @(
    (Check 'Clean turns spoken quote markers into quotation marks' 'Clean' @{ Includes = '"'; Text = $true }), (Check 'Clean drops the spoken end quote' 'Clean' @{ Excludes = 'end quote' }),
    (Check 'Exact keeps the spoken quote markers' 'Exact' @{ Includes = 'end quote' })) }
Add-Case 'accented' 'en' 'We are at [minute forty-two] and the meeting with [Joaquín] is at [nine fifteen].' @{ Speaker = 'Bruno'; Tags = @('accented') }
Add-Case 'long' 'en' ('The release plan changed again this week. The hardware freeze moves to [Tuesday] the [fourteenth], and the firmware branch is cut one day later. ' +
    'We measured [forty-eight] milliamps on the supply rail, which is [not] within the budget of [forty] milliamps. [Priya] will repeat the test on [three] boards tomorrow morning. ' +
    'If the numbers stay that high, we do [not] ship on [Friday], and I will tell the customer by [five] o''clock.') @{ Tags = @('multi-window') }
Add-Case 'room-noise' 'en' '' @{ Clip = 'noise:-60'; Reference = ''; Tags = @('noise') }

# German
Add-Case 'numbers' 'de' 'Der Batterietest an Gerät [zweiundvierzig] war um [zwölf Uhr vierunddreißig] fertig und ist [nicht] fehlgeschlagen.'
Add-Case 'names' 'de' 'Bitte schick den Bericht vor [Freitag] an [Okafor] und [Lindqvist].' @{ Tags = @('vocabulary-off') }
Add-Case 'names-vocabulary' 'de' 'Bitte schick den Bericht vor [Freitag] an [Okafor] und [Lindqvist].' @{ Vocabulary = 'Okafor, Lindqvist'; Tags = @('vocabulary-on'); Speaker = 'Ben' }
Add-Case 'technical' 'de' 'Setz das Timeout auf [fünfhundert] Millisekunden und ändere die [UART] Baudrate [nicht].'
Add-Case 'correction' 'de' 'Wir treffen uns am [Montag], nein, ich meine [Dienstag].' @{ Edited = 'Wir treffen uns am [Dienstag].'; Checks = @(
    (Check 'Clean applies a German spoken correction' 'Clean' @{ Includes = 'Dienstag'; Excludes = 'Montag' })) }
Add-Case 'scratch-that' 'de' 'Dieser Satz bleibt. Der Entwurf ist fertig. Streich das.' @{ Edited = 'Dieser Satz bleibt.'; Checks = @(
    (Check 'Clean withdraws a German sentence after streich das' 'Clean' @{ Excludes = 'Entwurf' })) }
Add-Case 'paragraph' 'de' 'Erste Zeile neuer Absatz zweite Zeile Komma fertig.' @{ SpokenFormatting = $true; Edited = 'Erste Zeile zweite Zeile fertig.'; Checks = @(
    (Check 'German spoken formatting turns neuer Absatz into a paragraph break' 'Clean' @{ Includes = "`n`n"; Text = $true })) }
Add-Case 'email' 'de' 'Hallo Anna, danke für das Update. Ich schicke es bis [Freitag]. Viele Grüße, Alex.' @{ SpokenFormatting = $true; Checks = @(
    (Check 'German email greeting gets its own line' 'Clean' @{ Includes = "Hallo Anna,`n`n"; Text = $true }), (Check 'German email closing gets its own lines' 'Clean' @{ Includes = "Viele Grüße,`nAlex"; Text = $true })) }
Add-Case 'code-commands' 'de' 'Setz camel case Motor Drehzahl Case Ende auf [fünfhundert].' @{ TechnicalMode = $true; Edited = 'Setz motorDrehzahl auf [fünfhundert].'; Checks = @(
    (Check 'German dictation writes a camel case identifier' 'Clean' @{ Includes = 'motorDrehzahl'; Text = $true })) }
Add-Case 'snippet' 'de' 'Füge bitte meine Signatur ein.' @{ Snippets = @(Rule 'meine Signatur' "Viele Grüße`nAlex" 'de'); Edited = 'Füge bitte Viele Grüße Alex ein.'; Checks = @(
    (Check 'A German snippet applies to German dictation' 'Clean' @{ Includes = "Viele Grüße`nAlex"; Text = $true })) }
Add-Case 'long' 'de' ('Der Releaseplan hat sich diese Woche wieder geändert. Der Hardware-Freeze verschiebt sich auf [Dienstag], den [vierzehnten], und der Firmware-Zweig wird einen Tag später abgezweigt. ' +
    'Wir haben [achtundvierzig] Milliampere auf der Versorgung gemessen, das liegt [nicht] im Budget von [vierzig] Milliampere. [Priya] wiederholt den Test morgen früh an [drei] Platinen. ' +
    'Wenn die Werte so hoch bleiben, liefern wir am [Freitag] [nicht] aus, und ich sage es dem Kunden bis [fünf] Uhr.') @{ Tags = @('multi-window') }

# Spanish
Add-Case 'numbers' 'es' 'La prueba de la batería de la unidad [cuarenta y dos] terminó a las [doce y media] y [no] falló.'
Add-Case 'names' 'es' 'Por favor, envía el informe a [Okafor] y a [Lindqvist] antes del [viernes].' @{ Tags = @('vocabulary-off') }
Add-Case 'names-vocabulary' 'es' 'Por favor, envía el informe a [Okafor] y a [Lindqvist] antes del [viernes].' @{ Vocabulary = 'Okafor, Lindqvist'; Tags = @('vocabulary-on'); Speaker = 'Ben' }
Add-Case 'times' 'es' 'Nos vemos el [jueves] a las [nueve y cuarto] en la oficina de [Joaquín].'
Add-Case 'negation' 'es' 'El servidor [no] está listo y faltan [veinte mil] euros.'
Add-Case 'technical' 'es' 'Configura el tiempo de espera en [quinientos] milisegundos y [no] cambies la velocidad del [UART].'
Add-Case 'snippet' 'es' 'Añade mi firma al final.' @{ Snippets = @(Rule 'mi firma' "Saludos,`nAlex" 'es'); Edited = 'Añade Saludos Alex al final.'; Checks = @(
    (Check 'A Spanish snippet applies to Spanish dictation' 'Clean' @{ Includes = "Saludos,`nAlex"; Text = $true })) }
Add-Case 'long' 'es' ('El plan de lanzamiento cambió otra vez esta semana. La congelación del hardware pasa al [martes] [catorce], y la rama del firmware se crea un día después. ' +
    'Medimos [cuarenta y ocho] miliamperios en la alimentación, lo que [no] cabe en el presupuesto de [cuarenta] miliamperios. [Priya] repetirá la prueba mañana con [tres] placas. ' +
    'Si los valores siguen tan altos, [no] entregamos el [viernes], y se lo diré al cliente antes de las [cinco].') @{ Tags = @('multi-window') }

if ($ShortBenchmark) {
    if ($TermPacksOnly -or $RealSpeech -ne 0 -or $Language -ne 'en' -or $taskCases.Count -ne 3) { throw 'The short benchmark requires the three English synthetic cases only.' }
}
elseif ($TermPacksOnly) {
    $taskCases.Clear()
    $taskControls = if ($RealSpeech -gt 0) { @(Get-RealSpeech $RealSpeech) }
    foreach ($packFile in Get-ChildItem (Join-Path $EvalRepository 'src\PrivateFlow.Core\TermPacks') -Filter '*.json' -File | Sort-Object Name) {
        $pack = Get-Content -LiteralPath $packFile.FullName -Encoding UTF8 -Raw | ConvertFrom-Json
        $code = if ($packFile.BaseName -match '-(de|es)$') { $Matches[1] } else { 'en' }
        $vocabulary = $pack.Terms -join ', '
        $padding = (1..200 | ForEach-Object { "ControlTerm$_" }) -join ', '
        $prefix = @{ en = 'Please do [not] change'; de = 'Bitte ändere [nicht]'; es = 'Por favor [no] cambies' }[$code]
        foreach ($mode in 'disabled', 'enabled', 'oversized') {
            $prompt = switch ($mode) { 'disabled' { '' } 'enabled' { $vocabulary } 'oversized' { "$padding, $vocabulary" } }
            $name = "pack-$($packFile.BaseName)-$mode"
            for ($offset = 0; $offset -lt $pack.Terms.Count; $offset += 4) {
                $marked = @($pack.Terms | Select-Object -Skip $offset -First 4 | ForEach-Object { "[$_]" }) -join ', '
                Add-Case "$name-$offset" $code "$prefix $marked." @{ Vocabulary = $prompt; Speaker = 'Alice'; Tags = @($name) }
            }
            # Library speech checks ordinary words and negations with the same vocabulary and recording across modes.
            foreach ($control in @($taskControls | Where-Object Language -eq $code | Select-Object -First 3)) {
                Add-Case "$name-$($control.Name)" $code $control.Text @{ Vocabulary = $prompt; Speaker = 'Alice'; Clip = $control.Clip; Source = 'real'; Tags = @($name) }
            }
        }
    }
    if ($taskCases.Count -eq 0) { throw 'No technical vocabulary cases found.' }
}
elseif ($RealSpeech -gt 0) {
    foreach ($taskItem in Get-RealSpeech $RealSpeech) {
        $taskCases.Add([ordered]@{ Name = $taskItem.Name; Language = $taskItem.Language; Clip = $taskItem.Clip; Source = 'real'; Reference = $taskItem.Text; Edited = $null
            SpokenFormatting = $false; LiteralMode = $false; TechnicalMode = $false; Vocabulary = ''; Corrections = @(); Snippets = @(); Checks = @(); Tags = @($taskItem.Gender) })
    }
}
if ($Language) { $taskKept = New-Object System.Collections.Generic.List[object]; $taskCases | Where-Object { $_.Language -eq $Language } | ForEach-Object { $taskKept.Add($_) }; $taskCases = $taskKept }
Invoke-Synthesis
if ($LibraryOutput) {
    $taskSuite = Join-Path $taskRoot 'suite-library.json'
    ConvertTo-Json -InputObject ([ordered]@{ LanguageMode = 'auto'; Cases = $taskCases.ToArray() }) -Depth 8 | Set-Content -LiteralPath $taskSuite -Encoding UTF8
    $taskLibrary = [IO.Path]::GetFullPath($LibraryOutput)
    $null = Invoke-EvalMode $App '--build-audio-library' $taskSuite (Join-Path $taskLibrary 'library.json') $taskData
    Write-Host "Audio library: $taskLibrary ($((Get-Content -LiteralPath (Join-Path $taskLibrary 'library.json') -Raw | ConvertFrom-Json).Clips) clips)"
    return
}
if ($PrepareOnly) { return }

$taskSummary = New-Object System.Collections.Generic.List[string]
function Out-Summary([string]$text) { Write-Host $text; $taskSummary.Add($text) }
$taskPolish = @{}
$taskPolishMissing = @(@($LocalPolishEnginePath, $LocalPolishModelPath) | Where-Object { $_ -and -not (Test-Path -LiteralPath $_ -PathType Leaf) })
if (-not $LocalPolishEnginePath -or -not $LocalPolishModelPath) { Out-Summary 'Local polish: skipped, -LocalPolishEnginePath and -LocalPolishModelPath name no installed llama-server and model; it falls back to Clean.' }
elseif ($taskPolishMissing.Count) { Out-Summary "Local polish: skipped, not found: $($taskPolishMissing -join ', '); it falls back to Clean." }
elseif ($LocalPolishModel -eq 'MeetingNotesModel') { $taskPolish = @{ LocalPolishModel = 'MeetingNotesModel'; MeetingNotesEnginePath = $LocalPolishEnginePath; MeetingNotesModelPath = $LocalPolishModelPath } }
else { $taskPolish = @{ LocalPolishModel = 'PolishModel'; LocalRewriteEnginePath = $LocalPolishEnginePath; LocalRewriteModelPath = $LocalPolishModelPath } }
foreach ($taskEntry in $Configuration) {
    $null = $taskEntry -match '^(auto|fixed)(-no-detection)?$'
    $taskMode = $Matches[1]; $taskDetection = -not $Matches[2]
    Write-EvalSettings $taskData $taskEngine 'auto' $taskDetection -Extra $taskPolish
    $taskSuite = Join-Path $taskRoot "suite-$taskEntry.json"
    ConvertTo-Json -InputObject ([ordered]@{ LanguageMode = $taskMode; Repeat = $Repeat; Cases = $taskCases.ToArray() }) -Depth 8 | Set-Content -LiteralPath $taskSuite -Encoding UTF8
    $taskReport = Join-Path $taskReports "$($taskEngine.Label)-piper-$taskEntry.json"
    Write-Host "Evaluating dictation: $($taskEngine.Label), configuration $taskEntry ($($taskCases.Count) recordings)..."
    $taskResult = Invoke-EvalMode $App '--evaluate-dictation' $taskSuite $taskReport $taskData

    Out-Summary ''
    Out-Summary "Dictation $taskEntry : model $($taskResult.Model) on $($taskResult.Backend), language $taskMode, speech detection $($taskResult.SpeechDetection), model load $($taskResult.ModelLoadSeconds) s, local polish installed $($taskResult.LocalPolishInstalled)"
    Out-Summary ('{0,-10} {1,-12} {2,-4} {3,6} {4,7} {5,7} {6,9} {7,10} {8,6} {9,9}' -f 'Source', 'Style', 'Lang', 'Cases', 'WER', 'Recall', 'NoFormat', 'Critical', 'Format', 'WrongLang')
    foreach ($taskGroup in $taskResult.Groups | Where-Object { $_.Language }) {
        Out-Summary ('{0,-10} {1,-12} {2,-4} {3,6} {4,7:P1} {5,7:P1} {6,9:P1} {7,10} {8,6} {9,9}' -f $taskGroup.Source, $taskGroup.Style, $taskGroup.Language, $taskGroup.Cases, $taskGroup.Words.WordErrorRate, $taskGroup.Words.WordRecall,
            $taskGroup.Words.RecallIgnoringFormatting, "$($taskGroup.CriticalRecalled)/$($taskGroup.CriticalItems)", $taskGroup.CriticalFormattingOnly, $taskGroup.WrongLanguage)
    }
    if ($TermPacksOnly) {
        foreach ($group in $taskResult.Cases | Group-Object { "$($_.Tags[0])/$($_.Source)" }) {
            $exact = @($group.Group | ForEach-Object { $_.Styles | Where-Object Style -eq 'Exact' })
            Out-Summary "$($group.Name): critical words $(($exact | Measure-Object CriticalRecalled -Sum).Sum)/$(($exact | Measure-Object CriticalItems -Sum).Sum)"
        }
    }
    $taskNoise = @($taskResult.Cases | Where-Object { $_.Tags -contains 'noise' })
    foreach ($taskCase in $taskNoise) { Out-Summary "Room noise at -60 dBFS produced: '$($taskCase.Raw)'" }
    $taskFailed = @($taskResult.Cases | ForEach-Object { $name = $_.Name; $final = $_.Styles; $_.Checks | Where-Object { -not $_.Passed } | ForEach-Object { $check = $_; "  FAIL $name : $($check.Description) [$($check.Style): '$(($final | Where-Object Style -eq $check.Style).Final.Replace("`n", '\n'))']" } }) +
        @($taskResult.Functional | Where-Object { -not $_.Passed } | ForEach-Object { "  FAIL $($_.Description)" })
    $taskPassed = @($taskResult.Cases | ForEach-Object { $_.Checks } | Where-Object Passed).Count + @($taskResult.Functional | Where-Object Passed).Count
    Out-Summary "Feature checks: $taskPassed passed, $($taskFailed.Count) failed."
    $taskFailed | ForEach-Object { Out-Summary $_ }
    $taskMisses = @($taskResult.Cases | Where-Object Source -eq 'synthetic' | ForEach-Object { $name = $_.Name; ($_.Styles | Where-Object Style -eq 'Exact').Missed | ForEach-Object { "  $name $_" } })
    Out-Summary "Missed critical items in synthetic speech (Exact): $($taskMisses.Count)"
    $taskMisses | Select-Object -First 20 | ForEach-Object { Out-Summary $_ }
    if ($taskResult.LocalPolish) {
        $taskLocal = $taskResult.LocalPolish
        Out-Summary "Local polish with $($taskLocal.Model) as the $($taskLocal.Kind): the first call, which starts the model, took $($taskLocal.FirstSeconds) s$(if ($Repeat -gt 1) { "; each case polished $Repeat times, its median counted" })"
        foreach ($taskSource in @($taskLocal.Sources)) {
            $taskFellBack = @($taskResult.Cases | Where-Object { $_.Source -eq $taskSource.Source -and $_.Polish.Outcome -eq 'fell back' } | ForEach-Object { "$($_.Name) ($($_.Polish.Reason))" })
            Out-Summary ('  {0}: polished {1} of {2}, fell back to Clean {3}{4}; critical items kept {5}/{6} (Clean {7}/{6}); warm median {8:0.00} s ({9:0.00}-{10:0.00} s)' -f $taskSource.Source, $taskSource.Polished, $taskSource.Cases,
                $taskSource.FellBack, $(if ($taskFellBack.Count) { ': ' + ($taskFellBack -join ', ') }), $taskSource.CriticalKept, $taskSource.CriticalItems, $taskSource.CleanCriticalKept,
                $taskSource.WarmMedianSeconds, $taskSource.WarmMinimumSeconds, $taskSource.WarmMaximumSeconds)
        }
    }
    Get-GpuMemoryLines $taskResult | ForEach-Object { Out-Summary $_ }
}
$taskSummary | Set-Content -LiteralPath (Join-Path $taskRoot "summary-$($taskEngine.Label).txt") -Encoding UTF8
Write-Host "Reports: $taskReports"
