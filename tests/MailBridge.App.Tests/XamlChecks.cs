using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MailBridge.App.ViewModels;

namespace MailBridge.App.Tests;

/// <summary>
/// Static checks of the XAML. The window cannot be rendered on the build machine, so these catch the
/// mistakes the XAML compiler does not: a resource key that does not exist, a binding to a name no view
/// model or contract type has, and a two-way binding to something read-only (which throws at run time).
/// They are textual checks, not a substitute for running the application on Windows.
/// </summary>
public class XamlChecks
{
    private static readonly string AppDir = FindAppDir();
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string FindAppDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MailBridge.slnx"))) return Path.Combine(dir.FullName, "src", "MailBridge.App");
        throw new InvalidOperationException("Repository root not found.");
    }

    private static IEnumerable<string> XamlFiles() => Directory.EnumerateFiles(AppDir, "*.xaml", SearchOption.AllDirectories)
        .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    private static string Rel(string file) => Path.GetRelativePath(AppDir, file);

    private static HashSet<string> Keys(string file) =>
        XDocument.Load(file).Descendants().Select(e => e.Attribute(X + "Key")?.Value).Where(k => k != null && !k.StartsWith('{')).Select(k => k!).ToHashSet();

    private static IEnumerable<(string Key, int Index)> Refs(string text, string kind) =>
        Regex.Matches(text, @"\{" + kind + @"\s+([A-Za-z_][A-Za-z0-9_.]*)\s*\}").Select(m => (m.Groups[1].Value, m.Index));

    [Fact]
    public void Every_xaml_file_is_well_formed_and_there_are_views_for_all_pages()
    {
        var files = XamlFiles().ToList();
        Assert.True(files.Count >= 20, $"Only {files.Count} XAML files found under {AppDir}.");
        foreach (var f in files) XDocument.Load(f);

        var main = File.ReadAllText(Path.Combine(AppDir, "MainWindow.xaml"));
        var pages = typeof(PageViewModel).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(PageViewModel)) && !t.IsAbstract)
            .Where(t => t != typeof(CutoverWizardViewModel) && t != typeof(SetEditorViewModel));   // hosted inside their parent page
        foreach (var page in pages) Assert.Contains($"DataType=\"{{x:Type vm:{page.Name}}}\"", main);
    }

    [Fact]
    public void Both_brand_themes_define_the_same_brushes()
    {
        var light = Keys(Path.Combine(AppDir, "Themes", "Brand.Light.xaml"));
        var dark = Keys(Path.Combine(AppDir, "Themes", "Brand.Dark.xaml"));
        Assert.Empty(light.Except(dark));
        Assert.Empty(dark.Except(light));
        var lightText = File.ReadAllText(Path.Combine(AppDir, "Themes", "Brand.Light.xaml"));
        Assert.Contains("#0B1F3A", lightText, StringComparison.OrdinalIgnoreCase);   // navy sidebar
        Assert.Contains("#1E6BFF", lightText, StringComparison.OrdinalIgnoreCase);   // electric blue accent
    }

    [Fact]
    public void Every_resource_reference_resolves()
    {
        var brand = Keys(Path.Combine(AppDir, "Themes", "Brand.Light.xaml"));
        var stylesFile = Path.Combine(AppDir, "Themes", "Styles.xaml");
        var styles = Keys(stylesFile);
        var problems = new List<string>();
        foreach (var file in XamlFiles())
        {
            var text = File.ReadAllText(file);
            var local = Keys(file);
            foreach (var (key, _) in Refs(text, "StaticResource"))
                if (!styles.Contains(key) && !local.Contains(key) && !brand.Contains(key)) problems.Add($"{Rel(file)}: StaticResource {key} is not defined");
            // Theme brushes are swapped at run time, so they must be DynamicResource and exist in the brand dictionaries.
            foreach (var (key, _) in Refs(text, "DynamicResource"))
                if (!brand.Contains(key)) problems.Add($"{Rel(file)}: DynamicResource {key} is not a brand brush");
            foreach (var (key, _) in Refs(text, "StaticResource"))
                if (brand.Contains(key) && key.EndsWith("Brush", StringComparison.Ordinal)) problems.Add($"{Rel(file)}: brand brush {key} must be a DynamicResource so the theme can change");
        }
        // Inside a dictionary a StaticResource must be defined before it is used.
        var stylesText = File.ReadAllText(stylesFile);
        foreach (var (key, index) in Refs(stylesText, "StaticResource"))
        {
            if (!styles.Contains(key)) continue;
            var defined = stylesText.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal);
            if (defined < 0 || defined > index) problems.Add($"Styles.xaml: {key} is used before it is defined");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ---- bindings ----

    private sealed record BindingUse(string File, string Element, string Attribute, string Path, bool TwoWay, bool OneWayExplicit);

    private static IEnumerable<string> Markup(string value, string name)
    {
        // Balanced-brace scan for {name ...} including nested ones.
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '{' || string.CompareOrdinal(value, i + 1, name, 0, name.Length) != 0) continue;
            var after = i + 1 + name.Length;
            if (after < value.Length && char.IsLetterOrDigit(value[after])) continue;
            var depth = 0;
            for (var j = i; j < value.Length; j++)
            {
                if (value[j] == '{') depth++;
                else if (value[j] == '}' && --depth == 0) { yield return value[(i + 1 + name.Length)..j]; break; }
            }
        }
    }

    private static List<string> TopLevelParts(string body)
    {
        var parts = new List<string>();
        var depth = 0; var start = 0; var quoted = false;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\'') quoted = !quoted;
            else if (quoted) continue;
            else if (c == '{') depth++;
            else if (c == '}') depth--;
            else if (c == ',' && depth == 0) { parts.Add(body[start..i].Trim()); start = i + 1; }
        }
        parts.Add(body[start..].Trim());
        return parts.Where(p => p.Length > 0).ToList();
    }

    private static IEnumerable<BindingUse> Bindings()
    {
        foreach (var file in XamlFiles())
            foreach (var element in XDocument.Load(file).Descendants())
                foreach (var attribute in element.Attributes())
                    foreach (var body in Markup(attribute.Value, "Binding"))
                    {
                        var parts = TopLevelParts(body);
                        var path = parts.FirstOrDefault(p => !p.Contains('=')) ?? parts.FirstOrDefault(p => p.StartsWith("Path=", StringComparison.Ordinal))?[5..] ?? "";
                        var mode = parts.FirstOrDefault(p => p.StartsWith("Mode=", StringComparison.Ordinal))?[5..];
                        yield return new(Rel(file), element.Name.LocalName, attribute.Name.LocalName, path.Trim(), mode == "TwoWay", mode is "OneWay" or "OneTime");
                    }
    }

    private static readonly Assembly[] Assemblies =
    [
        typeof(PageViewModel).Assembly, typeof(MailBridge.Ipc.Api).Assembly, typeof(MailBridge.Core.Mapping).Assembly,
        typeof(MailBridge.Engine.EngineStatus).Assembly, typeof(MailBridge.Storage.IssueRow).Assembly,
    ];

    private static (HashSet<string> All, HashSet<string> Writable) Properties()
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        var writable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in Assemblies.SelectMany(a => a.GetTypes()).SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)))
        {
            all.Add(p.Name);
            // An init-only setter cannot be written by a binding.
            if (p.SetMethod is { IsPublic: true } set && !set.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit")) writable.Add(p.Name);
        }
        return (all, writable);
    }

    /// <summary>Names that belong to WPF itself, reached through RelativeSource or collections.</summary>
    private static readonly HashSet<string> Framework = ["DataContext", "Count", "Length", "ActualWidth", "IsMouseOver", "IsKeyboardFocusWithin", "Tag", "Content", "IsSelected", "IsChecked"];

    [Fact]
    public void Every_binding_names_something_a_view_model_or_contract_type_has()
    {
        var (all, _) = Properties();
        var problems = new List<string>();
        var count = 0;
        foreach (var b in Bindings())
        {
            count++;
            foreach (var segment in b.Path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = Regex.Replace(segment, @"\[.*\]$", "");
                if (name.Length == 0 || Framework.Contains(name)) continue;
                if (!all.Contains(name)) problems.Add($"{b.File}: <{b.Element} {b.Attribute}> binds to '{b.Path}', but no view model or contract type has '{name}'");
            }
        }
        Assert.True(count > 300, $"Only {count} bindings were found; the scan is not seeing the views.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Two_way_bindings_target_writable_properties_and_read_only_ones_are_one_way()
    {
        var (all, writable) = Properties();
        // Dependency properties that bind two-way by default.
        var twoWayByDefault = new HashSet<string> { "TextBox.Text", "ComboBox.Text", "ComboBox.SelectedItem", "ComboBox.SelectedValue", "ListBox.SelectedItem", "DataGrid.SelectedItem", "CheckBox.IsChecked",
            "RadioButton.IsChecked", "ToggleButton.IsChecked", "DatePicker.SelectedDate", "Slider.Value", "Expander.IsExpanded", "TreeViewItem.IsExpanded", "TreeViewItem.IsSelected", "DataGridCheckBoxColumn.Binding", "DataGridTextColumn.Binding" };
        var problems = new List<string>();
        foreach (var b in Bindings())
        {
            var last = Regex.Replace(b.Path.Split('.').Last().Trim(), @"\[.*\]$", "");
            if (last.Length == 0 || !all.Contains(last)) continue;
            var effectiveTwoWay = b.TwoWay || (!b.OneWayExplicit && twoWayByDefault.Contains($"{b.Element}.{b.Attribute}"));
            if (effectiveTwoWay && !writable.Contains(last))
                problems.Add($"{b.File}: <{b.Element} {b.Attribute}> binds two-way to read-only '{b.Path}' (throws at run time); add Mode=OneWay");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Commands_named_in_the_views_exist()
    {
        var (all, _) = Properties();
        var missing = Bindings().Where(b => b.Attribute == "Command").Select(b => (b.File, Name: b.Path.Split('.').Last()))
            .Where(c => !all.Contains(c.Name)).Select(c => $"{c.File}: command {c.Name} does not exist").Distinct().ToList();
        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }

    [Fact]
    public void Interactive_controls_without_visible_text_have_an_accessible_name()
    {
        var needName = new HashSet<string> { "TextBox", "PasswordBox", "ComboBox", "DataGrid", "TreeView", "ListBox", "DatePicker", "ProgressBar" };
        var problems = new List<string>();
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants().Where(e => needName.Contains(e.Name.LocalName)))
            {
                // Controls inside a template for a templated control (for example a button's own template) are named by their owner.
                if (e.Ancestors().Any(a => a.Name.LocalName == "ControlTemplate")) continue;
                if (e.Attributes().All(a => a.Name.LocalName != "AutomationProperties.Name" && a.Name.LocalName != "AutomationProperties.LabeledBy"))
                    problems.Add($"{Rel(file)}: <{e.Name.LocalName}> at line {((System.Xml.IXmlLineInfo)e).LineNumber} has no AutomationProperties.Name");
            }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void The_views_offer_nothing_that_deletes_mail_or_local_state()
    {
        // Product rule: the source is read-only and nothing is deleted automatically. No button may suggest otherwise.
        var forbidden = new Regex(@"\b(delete (mail|message|messages|source|account data)|purge|wipe|remove (local )?state|clear state|reset state|empty (the )?mailbox|uninstall now|change dns)\b", RegexOptions.IgnoreCase);
        var problems = new List<string>();
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName is "Button" or "MenuItem"))
                if (e.Attribute("Content")?.Value is { } content && forbidden.IsMatch(content)) problems.Add($"{Rel(file)}: button '{content}'");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
