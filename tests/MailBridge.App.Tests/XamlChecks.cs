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
    private static readonly HashSet<string> Framework = ["DataContext", "Count", "Length", "ActualWidth", "IsMouseOver", "IsKeyboardFocusWithin", "Tag", "Content", "IsSelected", "IsChecked", "Text"];

    private static readonly string AppCode = string.Join("\n", Directory.EnumerateFiles(AppDir, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
        .Select(File.ReadAllText));

    /// <summary>True when the application registers the attached property <c>Type.Name</c> (a path such as <c>(local:StateColour.Brush)</c>).</summary>
    private static bool AttachedPropertyExists(string type, string name) =>
        Regex.IsMatch(AppCode, @"class\s+" + Regex.Escape(type) + @"\b") && Regex.IsMatch(AppCode, @"RegisterAttached\(\s*""" + Regex.Escape(name) + @"""\s*,[^;]*typeof\(" + Regex.Escape(type) + @"\)");

    [Fact]
    public void Every_binding_names_something_a_view_model_or_contract_type_has()
    {
        var (all, _) = Properties();
        var problems = new List<string>();
        var count = 0;
        foreach (var b in Bindings())
        {
            count++;
            // A path to one of the application's own attached properties, for example (local:StateColour.Brush).
            if (Regex.Match(b.Path, @"^\((\w+):(\w+)\.(\w+)\)$") is { Success: true } attached)
            {
                if (!AttachedPropertyExists(attached.Groups[2].Value, attached.Groups[3].Value))
                    problems.Add($"{b.File}: <{b.Element} {b.Attribute}> binds to '{b.Path}', but the application registers no such attached property");
                continue;
            }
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
            "RadioButton.IsChecked", "ToggleButton.IsChecked", "DatePicker.SelectedDate", "Slider.Value", "Expander.IsExpanded", "TreeViewItem.IsExpanded", "TreeViewItem.IsSelected", "DataGridCheckBoxColumn.Binding", "DataGridTextColumn.Binding",
            "Run.Text" };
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

    /// <summary>The access key of a caption: the character after the first single underscore, upper case; null when it has none.</summary>
    private static char? AccessKey(string caption)
    {
        for (var i = 0; i + 1 < caption.Length; i++)
        {
            if (caption[i] != '_') continue;
            if (caption[i + 1] == '_') { i++; continue; }
            return char.ToUpperInvariant(caption[i + 1]);
        }
        return null;
    }

    private static List<(string Caption, char Key)> LiteralAccessKeys(string file) =>
        XDocument.Load(file).Descendants().Select(e => e.Attribute("Content")?.Value)
            .Where(c => c != null && !c.StartsWith('{')).Select(c => (c!, AccessKey(c!))).Where(c => c.Item2 != null).Select(c => (c.Item1, c.Item2!.Value)).ToList();

    [Fact]
    public void An_access_key_never_means_two_things_that_can_be_pressed_at_the_same_time()
    {
        // Two enabled, visible controls with the same access key only pass the focus to each other: neither is carried out.
        var shell = new ShellViewModel(new Kit().Services(new FakeGateway()));
        var navigation = shell.Pages.Append(shell.GuideNav).Select(n => (n.AccessText, Key: AccessKey(n.AccessText))).ToList();
        Assert.All(navigation, n => Assert.True(n.Key != null, $"'{n.AccessText}' has no access key"));
        var main = LiteralAccessKeys(Path.Combine(AppDir, "MainWindow.xaml"));
        // "Try again" is only offered while the agent cannot be reached, and the guide's entry only while it can (ShellViewModel.ResumeGuideCommand).
        var alwaysThere = navigation.Select(n => (Caption: n.AccessText, Key: n.Key!.Value)).Concat(main.Where(m => m.Caption != "Try a_gain")).ToList();
        var problems = alwaysThere.GroupBy(k => k.Key).Where(g => g.Count() > 1).Select(g => $"window: {string.Join(" and ", g.Select(k => $"'{k.Caption}'"))} share Alt+{g.Key}").ToList();
        var retry = Assert.Single(main, m => m.Caption == "Try a_gain");
        Assert.Equal(AccessKey(shell.GuideNav.AccessText), retry.Key);
        Assert.False(shell.ResumeGuideCommand.CanExecute(null));               // not connected and no guide: Alt+G is "Try again" alone
        problems.AddRange(alwaysThere.Where(k => k.Key == retry.Key && k.Caption != shell.GuideNav.AccessText).Select(k => $"window: '{k.Caption}' and '{retry.Caption}' share Alt+{k.Key}"));

        var global = alwaysThere.ToDictionary(k => k.Key, k => k.Caption);
        foreach (var file in XamlFiles().Where(f => f.Contains(Path.DirectorySeparatorChar + "Views" + Path.DirectorySeparatorChar)))
        {
            var keys = LiteralAccessKeys(file);
            foreach (var group in keys.GroupBy(k => k.Key).Where(g => g.Count() > 1))
                problems.Add($"{Rel(file)}: {string.Join(" and ", group.Select(k => $"'{k.Caption}'"))} share Alt+{group.Key}");
            foreach (var (caption, key) in keys)
                if (global.TryGetValue(key, out var other)) problems.Add($"{Rel(file)}: '{caption}' takes Alt+{key} away from '{other}'");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void A_missing_client_id_is_explained_with_the_products_own_message_not_with_an_installer_property()
    {
        // The engineer in front of the window cannot reinstall with a property; the message says where the id is entered.
        Assert.DoesNotContain("ENTRA_CLIENT_ID", AppCode);
        Assert.Contains("EntraOptions.NoClientIdMessage", AppCode);
        Assert.DoesNotContain("ENTRA_CLIENT_ID", MailBridge.Auth.EntraOptions.NoClientIdMessage);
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
    public void The_views_offer_nothing_that_deletes_mail_and_local_state_removal_only_behind_the_typed_confirmation()
    {
        // Product rule: the source is read-only and nothing is deleted automatically. No button may suggest otherwise.
        var forbidden = new Regex(@"\b(delete (mail|message|messages|source|account data)|purge|wipe|clear state|reset state|empty (the )?mailbox|uninstall now|change dns)\b", RegexOptions.IgnoreCase);
        var removesState = new Regex(@"\bremove\b.*\bstate\b", RegexOptions.IgnoreCase);
        var problems = new List<string>();
        var stateButtons = new List<(string File, XElement Button)>();
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName is "Button" or "MenuItem"))
            {
                if (e.Attribute("Content")?.Value is not { } content) continue;
                if (forbidden.IsMatch(content)) problems.Add($"{Rel(file)}: button '{content}'");
                if (removesState.IsMatch(content)) stateButtons.Add((Rel(file), e));
            }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));

        // Confirmed removal of the local migration state exists in exactly one place, Settings, as two buttons: one that
        // only opens the preview with the warning, and one that stays disabled until the confirmation text was typed.
        Assert.All(stateButtons, b => Assert.Equal(Path.Combine("Views", "SettingsView.xaml"), b.File));
        Assert.Equal(2, stateButtons.Count);
        var open = Assert.Single(stateButtons, b => b.Button.Attribute("Command")!.Value.Contains("PreviewRemovalCommand"));
        Assert.EndsWith("…", open.Button.Attribute("Content")!.Value);
        var confirm = Assert.Single(stateButtons, b => b.Button.Attribute("Command")!.Value.Contains("ConfirmRemovalCommand"));
        Assert.Contains("CanConfirmRemoval", confirm.Button.Attribute("IsEnabled")?.Value ?? "");
        var settings = File.ReadAllText(Path.Combine(AppDir, "Views", "SettingsView.xaml"));
        Assert.Contains("{Binding RemovalWarning", settings);                // the agent's warning is on the page, not behind a link
        Assert.Contains("{Binding RemovalConfirmation", settings);
    }

    // ---- tables ----

    private static readonly HashSet<string> ColumnKinds = ["DataGridTextColumn", "DataGridTemplateColumn", "DataGridCheckBoxColumn"];

    [Fact]
    public void Every_table_column_has_a_width_that_cannot_collapse_and_text_that_cannot_be_cut_off_silently()
    {
        var problems = new List<string>();
        var columns = 0;
        foreach (var file in XamlFiles())
            foreach (var c in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants().Where(e => ColumnKinds.Contains(e.Name.LocalName)))
            {
                columns++;
                var where = $"{Rel(file)} line {((System.Xml.IXmlLineInfo)c).LineNumber}: column '{c.Attribute("Header")?.Value}'";
                var width = c.Attribute("Width")?.Value;
                if (string.IsNullOrEmpty(width)) { problems.Add($"{where} has no Width"); continue; }
                if (width.EndsWith('*'))
                {
                    // A star column shrinks with the window: without a minimum its header and content are cut off.
                    if (!double.TryParse(c.Attribute("MinWidth")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var min) || min < 100)
                        problems.Add($"{where} has a star width but no MinWidth of at least 100");
                }
                else if (!double.TryParse(width, System.Globalization.CultureInfo.InvariantCulture, out var fixedWidth) || fixedWidth < 50)
                    problems.Add($"{where} has width '{width}'");
                else
                {
                    // Seen on Windows: when the window is narrow a table takes width away from fixed columns too, down to
                    // their minimum (20 by default), and headers vanish. A fixed column therefore states its minimum.
                    if (!double.TryParse(c.Attribute("MinWidth")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var floor) || floor < fixedWidth)
                        problems.Add($"{where} has a fixed width of {fixedWidth} but no MinWidth as large, so the table may squeeze it");
                    // The header must fit: about 7.5 pixels a character in the semi-bold header, plus the room the theme keeps for the sort arrow.
                    var header = c.Attribute("Header")?.Value ?? "";
                    if (header.Length * 7.5 + 22 > fixedWidth) problems.Add($"{where} is {fixedWidth} wide, too narrow for its header");
                }
                // Text columns name the shared cell style, so every cell is centred on the row and long text wraps or ends in an ellipsis with a tooltip.
                if (c.Name.LocalName == "DataGridTextColumn" && c.Attribute("ElementStyle")?.Value is not ("{StaticResource Cell}" or "{StaticResource WrapCell}" or "{StaticResource NumCell}"))
                    problems.Add($"{where} has no ElementStyle (Cell, WrapCell or NumCell)");
                if (c.Name.LocalName == "DataGridCheckBoxColumn" && c.Attribute("ElementStyle")?.Value != "{StaticResource CellCheck}")
                    problems.Add($"{where} has no ElementStyle CellCheck");
            }
        Assert.True(columns > 100, $"Only {columns} table columns were found; the scan is not seeing the views.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void State_colours_follow_the_theme_and_stay_readable_in_a_selected_row()
    {
        var problems = new List<string>();
        XNamespace local = "clr-namespace:MailBridge.App";
        var uses = 0;
        foreach (var file in XamlFiles())
        {
            var text = File.ReadAllText(file);
            // A converter hands over a brush once; it does not change when the theme does. Colours by state go through StateColour.
            if (text.Contains("StateToBrush")) problems.Add($"{Rel(file)}: uses the StateToBrush converter");
            foreach (var e in XDocument.Load(file).Descendants())
            {
                var state = e.Attributes().Where(a => a.Name.Namespace == local && a.Name.LocalName.StartsWith("StateColour.", StringComparison.Ordinal)).ToList();
                uses += state.Count;
                foreach (var a in state)
                    if (!AttachedPropertyExists("StateColour", a.Name.LocalName["StateColour.".Length..])) problems.Add($"{Rel(file)}: {a.Name.LocalName} is not an attached property of StateColour");
                var inCell = e.Ancestors().Any(a => a.Name.LocalName == "DataGridTemplateColumn.CellTemplate");
                var isStateCell = e.Attribute("Style")?.Value == "{StaticResource StateCell}";
                // In a table the state colour must give way to the selection colours: that is what the StateCell style does.
                if (inCell && state.Any(a => a.Name.LocalName is "StateColour.Foreground" or "StateColour.Fill")) problems.Add($"{Rel(file)}: a state colour in a table cell must use Style StateCell with StateColour.Key");
                if (isStateCell && state.All(a => a.Name.LocalName != "StateColour.Key")) problems.Add($"{Rel(file)}: a StateCell without StateColour.Key");
                if (isStateCell && !inCell) problems.Add($"{Rel(file)}: StateCell is for table cells only");
            }
        }
        Assert.True(uses >= 15, $"Only {uses} state colours were found.");
        Assert.DoesNotContain("TryFindResource", AppCode);     // looking a brush up once is what made colours stale after a theme switch
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ---- drop-downs ----

    [Fact]
    public void A_drop_down_never_writes_a_null_the_view_model_cannot_take()
    {
        // WPF writes null into the property behind SelectedValue or SelectedItem while the list is refilled, and when
        // nothing matches. A property that is not nullable must therefore have a change hook that puts the default
        // back (and the view-model tests set it to null); a value-type property is only safe behind a fixed list.
        var types = typeof(PageViewModel).Assembly.GetTypes();
        var nullability = new NullabilityInfoContext();
        var problems = new List<string>();
        var checkedSelectors = 0;
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName is "ComboBox" or "ListBox"))
                foreach (var attribute in e.Attributes().Where(a => a.Name.LocalName is "SelectedValue" or "SelectedItem"))
                {
                    var body = Markup(attribute.Value, "Binding").FirstOrDefault();
                    if (body == null) continue;
                    checkedSelectors++;
                    var name = TopLevelParts(body).First(p => !p.Contains('=')).Split('.').Last();
                    var itemsSource = Markup(e.Attribute("ItemsSource")?.Value ?? "", "Binding").Select(b => TopLevelParts(b).First(p => !p.Contains('=')).Split('.').Last()).FirstOrDefault();
                    var refillable = itemsSource != null && types.SelectMany(t => t.GetProperties()).Any(p => p.Name == itemsSource && p.PropertyType.IsGenericType
                        && p.PropertyType.GetGenericTypeDefinition() == typeof(System.Collections.ObjectModel.ObservableCollection<>));
                    // Only what a binding can write to: a settable property of an observable object (records with init-only members are rows, not targets).
                    var targets = types.Where(t => typeof(CommunityToolkit.Mvvm.ComponentModel.ObservableObject).IsAssignableFrom(t))
                        .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        .Where(p => p.Name == name && p.SetMethod is { IsPublic: true } set && !set.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit"));
                    foreach (var property in targets)
                    {
                        var owner = property.DeclaringType!;
                        if (property.PropertyType.IsValueType)
                        {
                            if (Nullable.GetUnderlyingType(property.PropertyType) == null && refillable)
                                problems.Add($"{Rel(file)}: {owner.Name}.{name} is a value and its drop-down's list ({itemsSource}) can be refilled; a null cannot be written into it");
                            continue;
                        }
                        if (nullability.Create(property).WriteState == NullabilityState.Nullable) continue;
                        var hook = owner.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Any(m => m.Name == $"On{name}Changed");
                        if (!hook) problems.Add($"{Rel(file)}: {owner.Name}.{name} is bound to {attribute.Name.LocalName} but has no On{name}Changed hook that replaces a null by the default");
                    }
                }
        Assert.True(checkedSelectors >= 15, $"Only {checkedSelectors} drop-downs were found.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ---- captions ----

    [Fact]
    public void Every_input_has_a_visible_caption_next_to_it()
    {
        // An accessible name is not enough for a sighted engineer: a search box or filter without a caption is a mystery.
        // The caption is a TextBlock before the input in the same panel, or before the panel that holds it (two levels up at most).
        var inputs = new HashSet<string> { "TextBox", "ComboBox", "PasswordBox", "DatePicker" };
        var problems = new List<string>();
        var count = 0;
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants().Where(e => inputs.Contains(e.Name.LocalName)))
            {
                if (e.Ancestors().Any(a => a.Name.LocalName is "ControlTemplate" or "Style")) continue;
                count++;
                var labelled = false;
                var node = e;
                for (var level = 0; level < 3 && node != null && !labelled; level++, node = node.Parent)
                    labelled = node.ElementsBeforeSelf().Any(s => s.Name.LocalName == "TextBlock" || s.Descendants().Any(d => d.Name.LocalName == "TextBlock"));
                if (!labelled) problems.Add($"{Rel(file)} line {((System.Xml.IXmlLineInfo)e).LineNumber}: <{e.Name.LocalName}> has no caption before it");
            }
        Assert.True(count > 60, $"Only {count} inputs were found.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Page_bodies_that_fill_or_scroll_sit_directly_in_a_vertical_scroll_viewer()
    {
        // local:FillGrid only works as the content of a ScrollViewer; anywhere else it is an ordinary grid and nothing would scroll.
        var problems = new List<string>();
        var count = 0;
        foreach (var file in XamlFiles())
            foreach (var e in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "FillGrid"))
            {
                count++;
                if (e.Parent?.Name.LocalName != "ScrollViewer" || e.Parent.Attribute("Style")?.Value != "{StaticResource PageScroll}")
                    problems.Add($"{Rel(file)}: FillGrid must be the content of a ScrollViewer with Style PageScroll");
                if (e.Elements().All(c => c.Name.LocalName != "FillGrid.RowDefinitions")) problems.Add($"{Rel(file)}: FillGrid without row definitions");
                else if (!e.Elements().First(c => c.Name.LocalName == "FillGrid.RowDefinitions").Elements().Any(r => (r.Attribute("Height")?.Value ?? "").EndsWith('*') && r.Attribute("MinHeight") != null))
                    problems.Add($"{Rel(file)}: FillGrid needs a star row with a MinHeight (the table that takes the remaining space)");
            }
        Assert.True(count >= 5, $"Only {count} page bodies use FillGrid.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
