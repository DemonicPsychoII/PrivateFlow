using System.Text.RegularExpressions;
using static Harness;

// Every resource the app's windows look up exists in Theme.xaml, the dictionary the app and the verification host both load, or in the
// resources of the file that uses it. A resource left behind in App.xaml by a merge would otherwise fail only when the window opens,
// which nothing in the Linux CI does. Keys built at run time are covered where they follow the Icon… naming of the geometries.
static class ThemeChecks
{
    public static void VerifyThemeResources()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !Directory.Exists(Path.Combine(repository.FullName, "src", "PrivateFlow.Windows"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout with src was not found above " + AppContext.BaseDirectory);
        var app = Path.Combine(repository.FullName, "src", "PrivateFlow.Windows");
        static HashSet<string> Defined(string text) => Regex.Matches(text, @"x:Key=""([^""]+)""").Select(match => match.Groups[1].Value).ToHashSet();
        var theme = File.ReadAllText(Path.Combine(app, "Theme.xaml"));
        var themeKeys = Defined(theme);
        // Implicit styles: keyed by their type, without x:Key.
        var themeTypes = Regex.Matches(theme, @"<Style\s+TargetType=""(?:\{x:Type\s+)?(\w+)\}?""(?![^>]*x:Key)").Select(match => match.Groups[1].Value).ToHashSet();
        Check(themeKeys.Count > 50, $"Theme.xaml defines the app's resources ({themeKeys.Count} keys, {themeTypes.Count} implicit styles)");
        var appXaml = File.ReadAllText(Path.Combine(app, "App.xaml"));
        Check(Defined(appXaml).Count == 0 && appXaml.Contains(@"<ResourceDictionary Source=""Theme.xaml""/>"), "App.xaml defines no resource of its own and loads Theme.xaml");
        var missing = new List<string>();
        var used = 0;
        foreach (var file in Directory.EnumerateFiles(app, "*.xaml"))
        {
            var text = File.ReadAllText(file);
            var local = Defined(text);
            foreach (Match match in Regex.Matches(text, @"\{(?:StaticResource|DynamicResource)\s+(\{x:Type\s+(\w+)\}|[^}\s]+)"))
            {
                used++;
                var known = match.Groups[2].Success ? themeTypes.Contains(match.Groups[2].Value) : themeKeys.Contains(match.Groups[1].Value) || local.Contains(match.Groups[1].Value);
                if (!known) missing.Add($"{Path.GetFileName(file)}: {match.Groups[1].Value}");
            }
        }
        foreach (var file in Directory.EnumerateFiles(app, "*.cs"))
        {
            var text = File.ReadAllText(file);
            var keys = Regex.Matches(text, @"(?:\bTheme(?:<[\w.]+>)?|\bFindResource|\bTryFindResource|\bIcon)\(""([^""]+)""").Select(match => match.Groups[1].Value)
                .Concat(Regex.Matches(text, @"""(Icon[A-Z]\w*)""").Select(match => match.Groups[1].Value));
            foreach (var key in keys) { used++; if (!themeKeys.Contains(key)) missing.Add($"{Path.GetFileName(file)}: {key}"); }
        }
        Check(used > 200 && missing.Count == 0, $"every resource the app's XAML and code look up by name is in Theme.xaml or its own file ({used} uses; missing: {string.Join(", ", missing.Distinct().DefaultIfEmpty("none"))})");
        VerifyContrast(theme);
    }

    // The edge of a control that takes input is all that shows where it is, and a label has to be read on its fill: WCAG 2.2 asks for
    // 3:1 there (1.4.11) and 4.5:1 for text (1.4.3). The colours are read from Theme.xaml, so a later change of one is held to them.
    static void VerifyContrast(string theme)
    {
        var brushes = Regex.Matches(theme, @"<local:ContrastBrushExtension x:Key=""(\w+)"" Color=""#([0-9A-Fa-f]{6})""").ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
        var accent = Regex.Match(theme, @"<Color x:Key=""AccentColor"">#([0-9A-Fa-f]{6})</Color>").Groups[1].Value;
        static double Luminance(string colour) =>
            new[] { 0.2126, 0.7152, 0.0722 }.Select((weight, index) =>
            {
                var channel = Convert.ToInt32(colour.Substring(2 * index, 2), 16) / 255.0;
                return weight * (channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4));
            }).Sum();
        static double Ratio(string one, string other) => (Math.Max(Luminance(one), Luminance(other)) + 0.05) / (Math.Min(Luminance(one), Luminance(other)) + 0.05);
        // What a control stands on: the window, the sidebar, the settings popup, a card, a composer and a field.
        string[] surfaces = ["000000", "080808", "0A0A0A", brushes["Surface"], "101010", brushes["Field"]];
        var edge = surfaces.Min(surface => Ratio(brushes["ControlEdge"], surface));
        Check(edge >= 3 && Ratio(brushes["ControlEdgeHover"], brushes["Field"]) > Ratio(brushes["ControlEdge"], brushes["Field"]),
            $"the edge of a control has at least 3:1 against every surface it stands on, and more under the pointer ({edge:0.00}:1 at the least)");
        string Block(string opening) { var start = theme.IndexOf(opening, StringComparison.Ordinal); return start < 0 ? "" : theme[start..theme.IndexOf("</Style>", start, StringComparison.Ordinal)]; }
        const string takesEdge = @"""{StaticResource ControlEdge}""";
        var styled = new[] { @"<Style TargetType=""Button"">", @"<Style TargetType=""TextBox"">", @"<Style TargetType=""ComboBox"">", @"<Style TargetType=""CheckBox"">", @"<Style x:Key=""Chip""", @"<Style x:Key=""Option""", @"<Style x:Key=""SelectionBox""" }
            .Where(opening => !Block(opening).Contains(takesEdge)).ToArray();
        Check(styled.Length == 0, $"buttons, text fields, drop-downs, switches, chips, option marks and selection boxes take that edge (without it: {string.Join(", ", styled.DefaultIfEmpty("none"))})");
        var placeholders = Regex.Matches(theme, @"x:Name=""Placeholder""[^>]*Foreground=""\{StaticResource (\w+)\}""").Select(match => match.Groups[1].Value).Distinct().ToArray();
        var placeholder = placeholders.Length == 0 ? 0 : placeholders.Min(key => Math.Min(Ratio(brushes[key], brushes["Field"]), Ratio(brushes[key], "101010")));
        Check(placeholder >= 4.5, $"placeholder text has at least 4.5:1 in a field and in a composer ({placeholder:0.00}:1 at the least, {string.Join(", ", placeholders)})");
        var label = new[] { accent, brushes["AccentFillHover"], brushes["AccentFillPressed"], brushes["StopFill"] }.Min(fill => Ratio("FFFFFF", fill));
        Check(label >= 4.5, $"a white label has at least 4.5:1 on the filled blue button, also under the pointer and pressed, and on the red stop button ({label:0.00}:1 at the least)");
        // A filled button's fill is its edge, except pressed, when the fill is darker than 3:1 allows: then the edge drawn around it keeps
        // the shape, so the pressed setter must leave the edge alone and every template of a filled button must draw it.
        var filled = Block(@"<Style x:Key=""Primary""");
        var pressed = Regex.Match(filled, @"<Trigger Property=""IsPressed"" Value=""True"">(.*?)</Trigger>", RegexOptions.Singleline).Groups[1].Value;
        var record = Block(@"<Style x:Key=""Record""");
        var shape = new[] { accent, brushes["AccentFillHover"], brushes["StopFill"] }.Min(colour => surfaces.Min(surface => Ratio(colour, surface)));
        var edgeDrawn = filled.Contains(@"<Setter Property=""BorderBrush"" Value=""{StaticResource Accent}""/>") && filled.Contains(@"<Setter Property=""BorderBrush"" Value=""{StaticResource AccentFillHover}""/>")
            && pressed.Length > 0 && !pressed.Contains("BorderBrush")
            && record.Contains(@"BorderBrush=""{TemplateBinding BorderBrush}"" BorderThickness=""{TemplateBinding BorderThickness}""")
            && Regex.Matches(record, @"Property=""Background"" Value=""\{StaticResource StopFill\}""/><Setter TargetName=""Chrome"" Property=""BorderBrush"" Value=""\{StaticResource StopFill\}""/>").Count
                == Regex.Matches(record, @"Property=""Background"" Value=""\{StaticResource StopFill\}""").Count;
        Check(shape >= 3 && edgeDrawn, $"a filled button keeps its shape at 3:1 against every surface: its fill at rest and under the pointer, and pressed, when the fill is darker, the edge its template draws, the record control's included ({shape:0.00}:1 at the least; edge drawn {edgeDrawn})");
    }
}
