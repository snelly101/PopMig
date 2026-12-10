using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MailBridge.App.ViewModels;

namespace MailBridge.App.Views;

// Code-behind of the views. Only what cannot be a binding lives here: password boxes (a password is
// never a bindable property), drag and drop, and column visibility. All decisions stay in the view models.

public partial class Banners : UserControl { public Banners() => InitializeComponent(); }
public partial class DashboardView : UserControl { public DashboardView() => InitializeComponent(); }
public partial class MailboxesView : UserControl { public MailboxesView() => InitializeComponent(); }
public partial class MappingsView : UserControl { public MappingsView() => InitializeComponent(); }
public partial class SetBehaviourView : UserControl { public SetBehaviourView() => InitializeComponent(); }
public partial class SetReviewView : UserControl { public SetReviewView() => InitializeComponent(); }
public partial class IssuesView : UserControl { public IssuesView() => InitializeComponent(); }
public partial class VerificationView : UserControl { public VerificationView() => InitializeComponent(); }
public partial class CutoverWizardView : UserControl { public CutoverWizardView() => InitializeComponent(); }
public partial class SettingsView : UserControl { public SettingsView() => InitializeComponent(); }
public partial class GuideView : UserControl { public GuideView() => InitializeComponent(); }

public partial class SourcesView : UserControl
{
    private SourcesViewModel? _attached;
    /// <summary>The form the text in the form's password box was typed into.</summary>
    private SourceEditorViewModel? _editorPasswordFor;
    /// <summary>The account that was selected while the text in the "new password" box was typed.</summary>
    private string? _replacePasswordFor;

    public SourcesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => { Detach(); ClearPasswords(); };
    }

    private void Attach()
    {
        if (ReferenceEquals(_attached, DataContext)) return;
        Detach();
        _attached = DataContext as SourcesViewModel;
        if (_attached != null) _attached.PropertyChanged += OnViewModelChanged;
        ClearPasswords();
    }

    private void Detach()
    {
        if (_attached != null) _attached.PropertyChanged -= OnViewModelChanged;
        _attached = null;
    }

    /// <summary>The view model says when typed passwords must be thrown away: a form opened or closed, another account selected, a save.</summary>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SourcesViewModel.PasswordEpoch)) ClearPasswords();
    }

    private void ClearPasswords()
    {
        EditorPassword.Clear();
        ReplacePassword.Clear();
        _editorPasswordFor = null;
        _replacePasswordFor = null;
    }

    private void OnEditorPasswordChanged(object sender, RoutedEventArgs e) =>
        _editorPasswordFor = EditorPassword.Password.Length > 0 ? (DataContext as SourcesViewModel)?.Editor : null;

    private void OnReplacePasswordChanged(object sender, RoutedEventArgs e) =>
        _replacePasswordFor = ReplacePassword.Password.Length > 0 ? (DataContext as SourcesViewModel)?.Selected?.Id : null;

    /// <summary>The password goes from the box straight to the agent call and is cleared; it is never held in a property.</summary>
    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SourcesViewModel vm) return;
        var password = EditorPassword.Password;
        var typedFor = _editorPasswordFor;
        if (await vm.SaveAsync(password.Length > 0 ? password : null, typedFor)) ClearPasswords();
    }

    private async void OnReplacePassword(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SourcesViewModel vm) return;
        var password = ReplacePassword.Password;
        if (password.Length == 0) { vm.Error = "Type the new password first."; return; }
        var typedFor = _replacePasswordFor;
        await vm.SetPasswordAsync(password, typedFor);
        ClearPasswords();
    }
}

/// <summary>Shows the Subject column only while subject logging is on.</summary>
internal static class SubjectVisibility
{
    public static void Follow(FrameworkElement view, DataGridColumn column, Func<object?, bool?> showSubjects)
    {
        INotifyPropertyChanged? current = null;
        void Apply() => column.Visibility = showSubjects(view.DataContext) == true ? Visibility.Visible : Visibility.Collapsed;
        void Changed(object? s, PropertyChangedEventArgs e) { if (e.PropertyName == "ShowSubjects") Apply(); }
        void Attach()
        {
            if (current != null) current.PropertyChanged -= Changed;
            current = view.DataContext as INotifyPropertyChanged;
            if (current != null) current.PropertyChanged += Changed;
            Apply();
        }
        view.DataContextChanged += (_, _) => Attach();
        view.Unloaded += (_, _) => { if (current != null) current.PropertyChanged -= Changed; current = null; };
        view.Loaded += (_, _) => Attach();
        Attach();
    }
}

public partial class QueueView : UserControl
{
    public QueueView()
    {
        InitializeComponent();
        SubjectVisibility.Follow(this, SubjectColumn, dc => (dc as QueueViewModel)?.ShowSubjects);
    }
}

public partial class ActivityView : UserControl
{
    public ActivityView()
    {
        InitializeComponent();
        SubjectVisibility.Follow(this, SubjectColumn, dc => (dc as ActivityViewModel)?.ShowSubjects);
    }
}

public partial class FolderMapperView : UserControl
{
    private Point? _dragStart;
    private FolderNode? _dragNode;

    public FolderMapperView() => InitializeComponent();

    private SetEditorViewModel? Editor => DataContext as SetEditorViewModel;

    private static FolderNode? NodeAt(object? source)
    {
        for (var d = source as DependencyObject; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TreeViewItem { DataContext: FolderNode node }) return node;
        return null;
    }

    private static bool IsInside<T>(object? source) where T : DependencyObject
    {
        for (var d = source as DependencyObject; d != null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T) return true;
        return false;
    }

    /// <summary>
    /// Space ticks or unticks the focused source folder, so mapping works without a mouse; Shift+Space ticks the
    /// range from the folder ticked last. The decisions are the view model's.
    /// </summary>
    private void OnSourceTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Editor is not { } editor || SourceTreeView.SelectedItem is not FolderNode node || !node.Exists) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) editor.TickRange(node); else editor.ToggleTick(node);
        e.Handled = true;
    }

    private void OnSourceTreeMouseDown(object sender, MouseButtonEventArgs e)
    {
        // A press on the tick box or the expander is not the start of a drag.
        if (IsInside<CheckBox>(e.OriginalSource) || IsInside<ToggleButton>(e.OriginalSource)) { _dragStart = null; _dragNode = null; return; }
        var node = NodeAt(e.OriginalSource);
        // Multi-select the way lists do it: Ctrl+click ticks or unticks, Shift+click ticks the range from the last tick.
        if (node is { Exists: true } && Editor is { } editor && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) editor.TickRange(node); else editor.ToggleTick(node);
            _dragStart = null; _dragNode = null;
            e.Handled = true;
            return;
        }
        _dragNode = node;
        _dragStart = _dragNode == null ? null : e.GetPosition(SourceTreeView);
    }

    private void OnSourceTreeMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || _dragNode is not { Exists: true } node || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(SourceTreeView);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStart = null;
        DragDrop.DoDragDrop(SourceTreeView, new DataObject(typeof(FolderNode), node), DragDropEffects.Link);
        _dragNode = null;
    }

    private void OnDestDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(FolderNode)) && NodeAt(e.OriginalSource) is { Selectable: true } ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDestDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (Editor is not { } editor || e.Data.GetData(typeof(FolderNode)) is not FolderNode dragged || NodeAt(e.OriginalSource) is not { Selectable: true } destination) return;
        editor.DropOnDestination(dragged, destination);
    }
}
