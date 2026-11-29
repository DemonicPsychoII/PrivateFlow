using System.Runtime.CompilerServices;

namespace PrivateFlow.Windows;

// The entry point. The speech worker, this program started again for dictation and meetings, runs without WPF: it needs neither the
// interface nor its theme, which cost it start time and memory.
internal static class EntryPoint
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        UseEnglishFormats();
        if (arguments is ["--speech-worker", var pipe, var engine, var model, var memory])
        {
            SpeechWorker.RunChildAsync(pipe, engine, model, memory).GetAwaiter().GetResult();
            return 0;
        }
        return RunApp();
    }

    // The interface is English, so its numbers and dates do not follow the region format of Windows: "3.4 GB" and "42%", not
    // "3,4 GB" and "42 %". English rather than the invariant culture, which also writes "42 %".
    private static void UseEnglishFormats() =>
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

    // A method of its own, never inlined: compiling a method loads the assemblies its code names, so Main would load WPF for the worker too.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
