using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MailBridge.App.Services;
using MailBridge.App.Tests;
using MailBridge.App.ViewModels;
using MailBridge.App.Views;
using MailBridge.Testing;
using Xunit.Abstractions;

namespace MailBridge.App.UiTests;

/// <summary>
/// Opens the real main window against the real agent host (synthetic mail accounts behind it), walks the
/// first-launch guide and every page in the light and dark themes, and fails on any exception, any data
/// binding error or a page whose view did not load. It then walks the screens added later (the safety stop,
/// the queue tabs, the folder filter, Microsoft sign-in for a source, the write test, what an edit changes,
/// the cutover wizard step by step, local state removal, and the guide again in the smallest window with a
/// page chosen meanwhile) along <see cref="NewScreens.WalkAsync"/>, the path the view-model tests also walk.
/// A PNG of every state is written to artifacts/ui-screenshots for a person to look at; passing does not
/// prove that the layout is good.
/// </summary>
public class RenderTests(ITestOutputHelper output)
{
    private sealed class Collect(List<string> sink) : TraceListener
    {
        private string _partial = "";
        public override void Write(string? message) => _partial += message;
        public override void WriteLine(string? message) { lock (sink) sink.Add(_partial + message); _partial = ""; }
    }

    private static void RunSta(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var task = body();
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(10))) throw new TimeoutException("The UI thread did not finish within ten minutes.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string ShotDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable("MAILBRIDGE_UI_SHOTS");
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MailBridge.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? Path.GetTempPath(), "artifacts", "ui-screenshots");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    /// <summary>
    /// Visible elements that extend beyond the window content area and are not inside something that scrolls
    /// or clips (a scroll viewer hides what lies outside it on purpose). Hidden and collapsed parts are ignored.
    /// </summary>
    private static List<string> CutOffElements(FrameworkElement content)
    {
        var found = new List<string>();
        var limit = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
        void Walk(DependencyObject node, Rect clip)
        {
            if (found.Count >= 5) return;
            if (node is UIElement { Visibility: not Visibility.Visible }) return;
            if (node is FrameworkElement fe && !ReferenceEquals(fe, content) && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                Rect rect;
                try { rect = fe.TransformToAncestor(content).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight)); }
                catch (InvalidOperationException) { return; }
                var visible = Rect.Intersect(rect, clip);
                if (!visible.IsEmpty && (visible.Right > limit.Right + 1.5 || visible.Bottom > limit.Bottom + 1.5 || visible.Left < -1.5 || visible.Top < -1.5))
                {
                    var label = fe.GetType().Name + (string.IsNullOrEmpty(fe.Name) ? "" : "#" + fe.Name);
                    if (fe is TextBlock { Text.Length: > 0 } text) label += $" '{(text.Text.Length > 30 ? text.Text[..30] : text.Text)}'";
                    found.Add($"{label} spans {rect.Left:F0},{rect.Top:F0} to {rect.Right:F0},{rect.Bottom:F0}");
                    return;   // its children are cut off with it
                }
                if (fe is ScrollViewer or ScrollContentPresenter || fe.ClipToBounds) clip = Rect.Intersect(clip, rect);
                if (clip.IsEmpty) return;
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i), clip);
        }
        Walk(content, new Rect(-1e6, -1e6, 2e6, 2e6));
        return found;
    }

    private static async Task SettleAsync()
    {
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(60);
        }
    }

    [Fact]
    public void Main_window_guide_and_every_page_render_in_light_and_dark_without_binding_errors()
    {
        var shots = ShotDirectory();
        Directory.CreateDirectory(shots);
        var trace = new List<string>();
        var problems = new List<string>();
        var taken = new List<string>();

        RunSta(async () =>
        {
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.DataBindingSource.Listeners.Add(new Collect(trace));
            PresentationTraceSources.ResourceDictionarySource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.ResourceDictionarySource.Listeners.Add(new Collect(trace));

            var app = new global::MailBridge.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var theme = global::MailBridge.App.App.LoadResources(app, "Light");

            await using var f = new HostFixture();
            // The synthetic mailboxes also offer the consented write test, as a real destination does.
            var probed = new List<string>();
            f.WrapDestination = inner => new ProbingDestination(inner, probed, moveWorks: true);
            foreach (var p in new[] { "Inbox", "Sent Items", "Customers", "Customers/ABC Ltd", "Customers/Old leads", "Deleted Items", "Projects" }) f.Source.Folder(p);
            f.Accounts.Folder("Inbox");
            for (var i = 0; i < 12; i++) f.Source.Deliver("Inbox", Mime.Build($"History {i}"));
            var services = new AppServices(f.Gateway, f.Kit.Dialogs, f.Kit.Files, f.Kit.SignIn, new SystemClock(), f.Kit.Shell, f.Kit.Notifier, theme, f.Kit.UiState);
            var shell = new ShellViewModel(services);
            var window = new MainWindow(shell, () => { })
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1366, Height = 768, ShowActivated = false,
            };
            window.Show();
            if (window.ActualWidth < 1360) problems.Add($"the test window is {window.ActualWidth:F0}x{window.ActualHeight:F0}; the screen is too small for 1366x768 (set the display resolution first)");

            async Task Snap(string name, bool expectView = true)
            {
                await SettleAsync();
                window.UpdateLayout();
                var width = (int)Math.Ceiling(window.ActualWidth);
                var height = (int)Math.Ceiling(window.ActualHeight);
                var content = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(content.ActualWidth)), Math.Max(1, (int)Math.Ceiling(content.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var dc = background.RenderOpen())
                    dc.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
                bitmap.Render(background);
                bitmap.Render(content);   // at its real size: anything drawn outside the window is cut off, as on screen

                // Something visible that is laid out beyond the window edge is cut off on screen: the engineer cannot reach it.
                var cutOff = CutOffElements(content);
                if (cutOff.Count > 0)
                    problems.Add($"{name}: content does not fit the window ({content.ActualWidth:F0}x{content.ActualHeight:F0}): {string.Join("; ", cutOff)}");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var file = Path.Combine(shots, $"{taken.Count + 1:00}-{name}.png");
                await using (var stream = File.Create(file)) encoder.Save(stream);
                taken.Add($"{Path.GetFileName(file)} window={width}x{height}");

                // A blank picture means nothing was drawn.
                var pixels = new int[bitmap.PixelWidth * bitmap.PixelHeight];
                bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
                if (pixels.Distinct().Take(20).Count() < 12) problems.Add($"{name}: the rendered picture is almost a single colour");
                // A page whose DataTemplate did not resolve shows only the view model's type name.
                var views = Descendants(window).OfType<UserControl>().Where(u => u.GetType().Namespace == typeof(DashboardView).Namespace && u is not Banners).Select(u => u.GetType().Name).Distinct().ToList();
                if (expectView && views.Count == 0) problems.Add($"{name}: no view from MailBridge.App.Views is in the window");
                if (shell.CurrentPage.Error is { Length: > 0 } error && !shell.GuideOpen) problems.Add($"{name}: page shows the error '{error}'");
                taken[^1] += " views=" + string.Join(",", views);
            }

            await shell.InitialiseAsync();
            Assert.True(shell.IsConnected, shell.ConnectionError);
            Assert.True(shell.GuideOpen);
            var guide = shell.Guide!;

            // ---- first-launch guide, step by step ----
            await Snap("guide-1-customer");
            guide.Customer = "Example Ltd"; guide.Engineer = "R. Jones"; guide.Reference = "MIG-1042";
            await guide.NextCommand.ExecuteAsync(null);
            await f.AddSourceAsync();
            await f.AddSourceAsync("accounts", "accounts@old.example", "accounts@old.example");
            await guide.Sources.RefreshAsync();
            guide.Sources.Selected = guide.Sources.Items[0];
            await guide.Sources.TestCommand.ExecuteAsync(null);
            await Snap("guide-2-sources");
            await guide.NextCommand.ExecuteAsync(null);
            foreach (var (name, address) in new[] { ("Sales", "sales@new.example"), ("Finance", "finance@new.example") })
            {
                guide.Mailboxes.AddCommand.Execute(null);
                guide.Mailboxes.Editor!.Name = name;
                guide.Mailboxes.Editor.MailboxAddress = address;
                if (name == "Finance") await Snap("guide-3-mailbox-editor");
                await guide.Mailboxes.SaveCommand.ExecuteAsync(null);
                Assert.Null(guide.Mailboxes.Error);
            }
            guide.Mailboxes.Selected = guide.Mailboxes.Items[0];
            await guide.Mailboxes.TestCommand.ExecuteAsync(null);
            await Snap("guide-3-mailboxes");
            await guide.NextCommand.ExecuteAsync(null);

            var editor = guide.Editor!;
            await editor.Pending;
            FolderNode Node(string path) => editor.SourceTree.SelectMany(r => r.Descendants().Prepend(r)).First(n => n.Path == path);
            editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "src");
            editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "sales@new.example");
            await editor.Pending;
            Node("Inbox").IsChecked = true;
            Node("Sent Items").IsChecked = true;
            Node("Customers").IsChecked = true;
            Node("Customers/Old leads").IsChecked = false;
            editor.MapSelectedCommand.Execute(null);
            editor.SelectedSource = editor.SourceAccounts.Single(s => s.Id == "accounts");
            editor.SelectedMailbox = editor.Mailboxes.Single(m => m.Address == "finance@new.example");
            await editor.Pending;
            editor.DropOnDestination(Node("Inbox"), editor.DestTree.Single(n => n.Path == "INBOX"));
            await editor.Pending;
            await Snap("guide-4-map-folders");
            await guide.NextCommand.ExecuteAsync(null);
            await Snap("guide-5-behaviour");
            await guide.NextCommand.ExecuteAsync(null);
            await guide.RunPreflightCommand.ExecuteAsync(null);
            await Snap("guide-6-preflight");
            Assert.True(guide.CanNext, guide.NextBlocker);
            await guide.NextCommand.ExecuteAsync(null);
            await Snap("guide-7-review");
            await guide.StartCommand.ExecuteAsync(null);
            Assert.False(shell.GuideOpen);

            // ---- the opening scenario, so the pages have real content ----
            var item = f.Source.Deliver("Inbox", Mime.Build("Order 77"), notify: true);
            f.Accounts.Deliver("Inbox", Mime.Build("Invoice 12", to: "accounts@old.example"), notify: true);
            await HostFixture.WaitAsync(() => f.Mailbox.Count("INBOX") == 13 && f.Finance.Count("INBOX") == 1, "the first copies");
            f.Source.Move("Inbox", item, "Customers/ABC Ltd");
            await shell.DeltaNowCommand.ExecuteAsync(null);
            await HostFixture.WaitAsync(() => f.Mailbox.Count("Customers/ABC Ltd") == 1, "the move");
            await HostFixture.WaitAsync(async () => { await shell.PollStatusAsync(); return shell.Status!.UpToDate; }, "up to date");

            async Task Pages(string suffix)
            {
                foreach (var page in shell.Pages)
                {
                    await shell.NavigateAsync(page.Key);
                    await HostFixture.WaitAsync(() => !shell.CurrentPage.IsBusy, page.Key + " to load");
                    await Snap($"{page.Key}-{suffix}");
                }
            }
            await Pages("light");

            // ---- editors and the cutover wizard ----
            await shell.NavigateAsync("sources");
            shell.Sources.Selected = shell.Sources.Items[0];
            shell.Sources.EditCommand.Execute(null);
            await Snap("sources-editor");
            shell.Sources.CancelEditCommand.Execute(null);
            await shell.NavigateAsync("mailboxes");
            shell.Mailboxes.Selected = shell.Mailboxes.Items[0];
            shell.Mailboxes.EditCommand.Execute(null);
            await Snap("mailboxes-editor");
            shell.Mailboxes.CancelEditCommand.Execute(null);
            await shell.NavigateAsync("mappings");
            shell.Mappings.Selected = shell.Mappings.Sets[0];
            await shell.Mappings.EditSetCommand.ExecuteAsync(null);
            await shell.Mappings.Editor!.Pending;
            await Snap("mappings-editor");
            shell.Mappings.CancelEditCommand.Execute(null);
            await shell.NavigateAsync("verification");
            await shell.Verification.RunVerificationAsync();
            await Snap("verification-result");
            await shell.Verification.StartWizardCommand.ExecuteAsync(null);
            await Snap("cutover-wizard");
            shell.Verification.CloseWizardCommand.Execute(null);

            // ---- dark theme, and the smallest supported window ----
            theme.Apply("Dark");
            await Pages("dark");
            theme.Apply("Light");
            window.Width = window.MinWidth; window.Height = window.MinHeight;
            await Pages("minimum-size");
            await shell.NavigateAsync("mappings");
            shell.Mappings.Selected = shell.Mappings.Sets[0];
            await shell.Mappings.EditSetCommand.ExecuteAsync(null);
            await shell.Mappings.Editor!.Pending;
            await Snap("mappings-editor-minimum-size");
            shell.Mappings.CancelEditCommand.Execute(null);
            window.Width = 1366; window.Height = 768;

            // ---- the screens and states added since: every stop at both sizes, or only in the smallest window ----
            await foreach (var state in NewScreens.WalkAsync(f, shell))
            {
                if (state.BothSizes)
                {
                    window.Width = 1366; window.Height = 768;
                    await Snap(state.Name);
                }
                window.Width = window.MinWidth; window.Height = window.MinHeight;
                await Snap(state.Name + "-minimum-size");
            }
            window.Width = 1366; window.Height = 768;
            Assert.Null(shell.Guide);
            Assert.Equal([MailBridge.Ipc.ProbeArgs.DefaultTestFolder], probed);

            // ---- prompt window and the notification-area icon ----
            var prompt = new PromptWindow("Approve 600 moves", "600 moves were detected at once. Type the reason for approving them.", "Record and continue", askReason: true) { ShowActivated = false };
            prompt.Show();
            await SettleAsync();
            prompt.Close();
            using (var tray = new TrayIcon(shell, () => { }, _ => { }, () => Task.CompletedTask))
            {
                tray.Notify(ShellViewModel.ProductName, "Rendering test", NotificationKind.Info);
                await SettleAsync();
            }

            window.Close();   // the real window hides instead of closing; nothing may throw
            await SettleAsync();
        });

        File.WriteAllLines(Path.Combine(shots, "trace.txt"), trace);
        File.WriteAllLines(Path.Combine(shots, "screenshots.txt"), taken);
        foreach (var t in taken) output.WriteLine(t);
        foreach (var t in trace) output.WriteLine(t);

        var bindingErrors = trace.Where(t => t.Contains("System.Windows.Data Error", StringComparison.Ordinal)).Distinct().ToList();
        Assert.True(bindingErrors.Count == 0, "Data binding errors:\n" + string.Join("\n", bindingErrors));
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(taken.Count >= 70, $"Only {taken.Count} states were rendered.");
    }
}
