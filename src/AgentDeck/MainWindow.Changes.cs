using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private ListBox? changeList;
    private TextBox? changeFilter;
    private ListBox? changeLines;
    private TextBlock? changeTitle, changeSummary;
    private ComboBox? changeCompare;
    private Button? changeExpand;
    private ChangeSnapshot? changeSnapshot;
    private int changeGeneration, diffGeneration;
    private int focusLine;
    private (string Chat, string Copy)? changeCopyPicked;
    private bool choosingCompare;

    private FrameworkElement ChangesView()
    {
        var view = new DockPanel { Margin = new Thickness(6) };
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        changeCompare = new ComboBox { ItemsSource = new[] { "Working changes", "Branch + working changes", "What the agent changed" }, SelectedIndex = 0, Style = (Style)FindResource("DeckComboBox"), Width = 190, Margin = new Thickness(0, 0, 8, 0) };
        System.Windows.Automation.AutomationProperties.SetName(changeCompare, "Diff comparison");
        changeCompare.SelectionChanged += async (_, _) => { if (!choosingCompare) await LoadChanges(); };
        var refresh = new Button { Content = "Refresh", Style = (Style)FindResource("QuietButton") };
        refresh.Click += async (_, _) => await LoadChanges();
        changeExpand = new Button { Content = "Expand", Style = (Style)FindResource("QuietButton") };
        changeExpand.Click += (_, _) => ToggleChangesExpanded();
        toolbar.Children.Add(changeCompare); toolbar.Children.Add(refresh); toolbar.Children.Add(changeExpand);
        DockPanel.SetDock(toolbar, Dock.Top); view.Children.Add(toolbar);
        changeSummary = new TextBlock { Text = "Reading repository…", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(changeSummary, Dock.Top); view.Children.Add(changeSummary);
        var bar = CommentBar(); DockPanel.SetDock(bar, Dock.Bottom); view.Children.Add(bar);
        var panes = new Grid();
        panes.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        panes.RowDefinitions.Add(new() { Height = new GridLength(0) });
        panes.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        panes.ColumnDefinitions.Add(new() { Width = new GridLength(280) });
        var files = new DockPanel { Margin = new Thickness(12, 0, 0, 0) };
        changeFilter = new TextBox { Style = (Style)FindResource("PillBox"), Margin = new Thickness(0, 0, 0, 8), ToolTip = "Filter changed files" };
        System.Windows.Automation.AutomationProperties.SetName(changeFilter, "Filter changed files");
        var filterBox = new Grid();
        var hint = new TextBlock { Text = "Filter files…", Foreground = (Brush)FindResource("Muted"), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 8), Opacity = 0.8 };
        changeFilter.TextChanged += (_, _) => { hint.Visibility = changeFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; FilterChanges(); };
        filterBox.Children.Add(changeFilter); filterBox.Children.Add(hint);
        DockPanel.SetDock(filterBox, Dock.Top); files.Children.Add(filterBox);
        changeList = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        ScrollViewer.SetHorizontalScrollBarVisibility(changeList, ScrollBarVisibility.Disabled);
        changeList.SelectionChanged += async (_, _) => await ShowSelectedDiff();
        files.Children.Add(changeList);
        var diff = new DockPanel();
        changeTitle = Caption("Select a changed file."); DockPanel.SetDock(changeTitle, Dock.Top); diff.Children.Add(changeTitle);
        changeLines = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = (Brush)FindResource("Text"), Padding = new Thickness(0, 0, 0, 8),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Stretch, SelectionMode = SelectionMode.Extended };
        ScrollViewer.SetHorizontalScrollBarVisibility(changeLines, ScrollBarVisibility.Auto);
        System.Windows.Automation.AutomationProperties.SetName(changeLines, "File lines. Select lines to comment on them. Shift and the arrow keys select several, Enter opens the box.");
        // Click or drag over lines, or Enter on them, to comment or edit. Arrowing through lines only moves the selection.
        changeLines.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && e.OriginalSource is ListBoxItem { Tag: DiffLine } row) { OpenLineActions(row); e.Handled = true; } };
        diff.Children.Add(changeLines);
        var card = Card(diff, new Thickness(4));
        panes.Children.Add(card); panes.Children.Add(files); view.Children.Add(panes);
        panes.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 800;
            panes.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 280);
            panes.RowDefinitions[0].Height = narrow ? new GridLength(160) : new GridLength(1, GridUnitType.Star);
            panes.RowDefinitions[1].Height = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            // The card is the grid's child, not the panel inside it: moving only the panel left the card on top of the file list.
            Grid.SetColumn(files, narrow ? 0 : 1); Grid.SetRow(card, narrow ? 1 : 0);
            files.Margin = narrow ? new Thickness(0, 0, 0, 12) : new Thickness(12, 0, 0, 0);
        };
        _ = LoadChanges();
        return view;
    }

    private void ToggleChangesExpanded()
    {
        if (!tools.TryGetValue("Changes", out var view)) return;
        var expand = ChangesOverlay.Visibility != Visibility.Visible;
        if (expand) { ToolHost.Children.Remove(view); ChangesOverlay.Child = view; }
        else { ChangesOverlay.Child = null; ToolHost.Children.Add(view); }
        ChangesOverlay.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        if (changeExpand is not null) changeExpand.Content = expand ? "Return to chat" : "Expand";
    }

    internal async Task LoadChanges()
    {
        if (changeList is null || changeSummary is null) return;
        var generation = ++changeGeneration;
        var owner = project;
        var root = owner?.Root;
        try
        {
            if (root is null) throw new InvalidOperationException("Choose a project folder to review its changes.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var copy = await AgentCopyAsync(owner!, timeout.Token);
            var choice = changeCompare?.SelectedIndex ?? 0;
            if (choice == 2 && copy is null && owner!.Id != changeChat) choice = 0;
            // The agent's own changes are shown first, once for each new copy that has any.
            if (copy is { } fresh && changeCopyPicked != (owner!.Id, fresh.Worktree) && (await GitChanges.ReadAsync(fresh.Worktree, false, timeout.Token, fresh.Head)).Files.Length > 0)
            {
                if (generation != changeGeneration) return;
                changeCopyPicked = (owner.Id, fresh.Worktree); choice = 2;
            }
            if (generation != changeGeneration) return;
            if (changeCompare is not null && changeCompare.SelectedIndex != choice) { choosingCompare = true; changeCompare.SelectedIndex = choice; choosingCompare = false; }
            if (changeChat != owner!.Id) commentNote = "";
            changeChat = owner.Id; changeInCopy = choice == 2;
            if (choice == 2 && copy is null) throw new InvalidOperationException("The agent has no copy of this project in this chat yet. Choose Working changes.");
            var snapshot = choice == 2 ? await GitChanges.ReadAsync(copy!.Value.Worktree, false, timeout.Token, copy.Value.Head) : await GitChanges.ReadAsync(root, choice == 1, timeout.Token);
            if (generation != changeGeneration) return;
            changeSnapshot = snapshot;
            changeSummary.Inlines.Clear();
            changeSummary.Inlines.Add(new Run(changeInCopy ? "The agent's copy of the project" : $"{Path.GetFileName(snapshot.Root)} · {snapshot.Branch}") { FontWeight = FontWeights.SemiBold });
            if (snapshot.Upstream is { } upstream) changeSummary.Inlines.Add(new Run($" → {upstream}"));
            changeSummary.Inlines.Add(new LineBreak());
            changeSummary.Inlines.Add(new Run($"{snapshot.Files.Length} changed files   "));
            changeSummary.Inlines.Add(new Run($"+{snapshot.Files.Sum(f => f.Added):N0}") { Foreground = (Brush)FindResource("Mint") });
            changeSummary.Inlines.Add(new Run($" −{snapshot.Files.Sum(f => f.Removed):N0}") { Foreground = Brushes.IndianRed });
            FilterChanges(); ShowCommentBar();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            if (generation != changeGeneration) return;
            changeSnapshot = null; changeList.Items.Clear(); changeSummary.Text = ShortError(ex);
            changeLines?.Items.Clear();
            if (changeTitle is not null) changeTitle.Text = "Changes unavailable";
            changeChat = owner?.Id; PinComments(); ShowCommentBar();
        }
    }

    private void FilterChanges()
    {
        if (changeList is null || changeSnapshot is null) return;
        var selected = (changeList.SelectedItem as ListBoxItem)?.Tag as ChangedFile;
        changeList.Items.Clear();
        foreach (var file in changeSnapshot.Files.Where(f => f.Path.Contains(changeFilter?.Text ?? "", StringComparison.OrdinalIgnoreCase)))
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var counts = new TextBlock { FontSize = 11, Margin = new Thickness(8, 0, 0, 0), Foreground = (Brush)FindResource("Muted") };
            if (file.Binary) counts.Text = file.Counts;
            else { counts.Inlines.Add(new Run($"+{file.Added}") { Foreground = (Brush)FindResource("Mint") }); counts.Inlines.Add(new Run($" −{file.Removed}") { Foreground = Brushes.IndianRed }); }
            DockPanel.SetDock(counts, Dock.Right); row.Children.Add(counts);
            row.Children.Add(new TextBlock { Text = file.Status.Trim() + "  " + file.Path, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 });
            var item = new ListBoxItem { Tag = file, Content = row, ToolTip = file.Path, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(item, file.Path + ", " + file.Counts);
            changeList.Items.Add(item);
            if (selected?.Path == file.Path) changeList.SelectedItem = item;
        }
        if (changeList.SelectedItem is null && changeList.Items.Count > 0) changeList.SelectedIndex = 0;
        if (changeList.Items.Count == 0)
        {
            if (changeTitle is not null) changeTitle.Text = changeSnapshot.Files.Length == 0 ? "Working tree is clean." : "No files match the filter.";
            changeLines?.Items.Clear();
            PinComments();
        }
    }

    private async Task ShowSelectedDiff()
    {
        var generation = ++diffGeneration;
        if ((changeList?.SelectedItem as ListBoxItem)?.Tag is not ChangedFile file || changeSnapshot is not { } snapshot || changeLines is null || changeTitle is null) return;
        try
        {
            changeTitle.Text = file.Path + "  ·  " + file.Counts;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var lines = await ShownLinesAsync(snapshot, file, timeout.Token);
            if (generation != diffGeneration || snapshot != changeSnapshot) return;
            changeLines.Items.Clear();
            foreach (var line in lines) changeLines.Items.Add(LineRow(line));
            if (lines.Count >= MaxLines) changeLines.Items.Add(new ListBoxItem { Content = "Preview limited to 3,000 lines. Open the file for the rest.", Focusable = false, IsHitTestVisible = false, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(12, 8, 0, 0) });
            var target = changeLines.Items.OfType<ListBoxItem>().FirstOrDefault(i => focusLine > 0 && i.Tag is DiffLine { New: var n } && n == focusLine);
            focusLine = 0;
            PinComments();
            if (target is not null) { changeLines.ScrollIntoView(target); target.Focus(); }
            else if (changeLines.Items.Count > 0) changeLines.ScrollIntoView(changeLines.Items[0]);
            ReopenComment(file.Path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { if (generation == diffGeneration) changeTitle.Text = ShortError(ex); }
    }

    internal const int MaxLines = 3000;

    /// <summary>The lines shown for a file: all of it, or only what is near the changes when all of it is too long.</summary>
    private static async Task<List<DiffLine>> ShownLinesAsync(ChangeSnapshot snapshot, ChangedFile file, CancellationToken ct)
    {
        var lines = ParseDiff(await GitChanges.DiffAsync(snapshot, file, ct));
        return lines.Count < MaxLines ? lines : ParseDiff(await GitChanges.DiffAsync(snapshot, file, ct, context: 20));
    }

    /// <summary>One shown line: its old and new line numbers (null on the side it does not exist), its text, and '+', '-' or ' '.</summary>
    internal sealed record DiffLine(int? Old, int? New, string Text, char Kind);

    /// <summary>Unified diff to code lines. Git headers are dropped; with full context this is the whole file with its changes marked.</summary>
    internal static List<DiffLine> ParseDiff(string text)
    {
        var result = new List<DiffLine>();
        int oldLine = 0, newLine = 0; var inHunk = false;
        foreach (var line in text.Replace("\r", "").Split('\n'))
        {
            var hunk = System.Text.RegularExpressions.Regex.Match(line, @"^@@ -(\d+)(?:,\d+)? \+(\d+)");
            if (hunk.Success) { oldLine = int.Parse(hunk.Groups[1].Value); newLine = int.Parse(hunk.Groups[2].Value); inHunk = true; continue; }
            if (!inHunk || line.Length == 0 || line[0] == '\\') continue;
            if (line[0] == '+') result.Add(new(null, newLine++, line[1..], '+'));
            else if (line[0] == '-') result.Add(new(oldLine++, null, line[1..], '-'));
            else if (line[0] == ' ') result.Add(new(oldLine++, newLine++, line[1..], ' '));
            else { inHunk = false; continue; } // next file's header
            if (result.Count >= MaxLines) break;
        }
        return result;
    }

    private ListBoxItem LineRow(DiffLine line)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(0, 1, 12, 1) };
        text.Inlines.Add(new Run($"{line.Old,5} {line.New,5}  ") { Foreground = (Brush)FindResource("Muted") });
        text.Inlines.Add(new Run((line.Kind == ' ' ? "  " : line.Kind + " ") + line.Text));
        var item = new ListBoxItem { Tag = line, Content = text, Padding = new Thickness(6, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = System.Windows.Input.Cursors.IBeam };
        // WPF keeps only the row under the pointer at the end of a drag, so the range is taken from where it was pressed.
        item.PreviewMouseLeftButtonDown += (_, _) => pressedRow = item;
        item.MouseLeftButtonUp += (_, _) => { SelectDragged(item); OpenLineActions(item); };
        if (line.Kind != ' ')
        {
            var color = line.Kind == '+' ? ((SolidColorBrush)FindResource("Mint")).Color : Colors.IndianRed;
            item.Background = new SolidColorBrush(Color.FromArgb(34, color.R, color.G, color.B));
            text.Foreground = line.Kind == '+' ? (Brush)FindResource("Mint") : Brushes.IndianRed;
        }
        System.Windows.Automation.AutomationProperties.SetName(item, (line.Kind switch { '+' => "Added", '-' => "Removed", _ => "Line" }) + $" {line.New ?? line.Old}: {line.Text}");
        return item;
    }

    private ListBoxItem? pressedRow;

    private void SelectDragged(ListBoxItem released)
    {
        var pressed = pressedRow; pressedRow = null;
        if (changeLines is null || pressed is null || pressed == released) return;
        var rows = changeLines.Items.OfType<ListBoxItem>().Where(i => i.Tag is DiffLine).ToList();
        int a = rows.IndexOf(pressed), b = rows.IndexOf(released);
        if (a < 0 || b < 0) return;
        changeLines.SelectedItems.Clear();
        foreach (var row in rows.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1)) changeLines.SelectedItems.Add(row);
    }

    /// <summary>Under the selected lines: a box to comment on them (sent back to the agent) or, for one line of the project, to edit it in place.</summary>
    private void OpenLineActions(ListBoxItem row)
    {
        if (changeLines is null) return;
        foreach (var old in changeLines.Items.OfType<FrameworkElement>().Where(i => i.Tag as string == "line-actions").ToList()) changeLines.Items.Remove(old);
        if (row.Tag is not DiffLine line || (changeList?.SelectedItem as ListBoxItem)?.Tag is not ChangedFile file || changeSnapshot is not { } snapshot) return;
        if (project?.Id is not { } chat || chat != changeChat) { _ = LoadChanges(); return; }
        var rows = changeLines.Items.OfType<ListBoxItem>().Where(i => i.Tag is DiffLine).ToList();
        var picked = changeLines.SelectedItems.OfType<ListBoxItem>().Select(i => rows.IndexOf(i)).Where(i => i >= 0).ToList();
        var at = rows.IndexOf(row);
        var (from, to) = picked.Count > 1 && picked.Contains(at) ? (picked.Min(), picked.Max()) : (at, at);
        var code = rows.Skip(from).Take(to - from + 1).Select(r => (DiffLine)r.Tag).ToArray();
        var span = ChangeComments.Span(code);
        var key = (chat, changeInCopy, file.Path);
        var carried = halfTyped.GetValueOrDefault(key)?.Text ?? ""; // words already typed move along
        void Keep(string words)
        {
            if (words.Length == 0) halfTyped.Remove(key);
            else halfTyped[key] = ChangeComments.At(file.Path, rows.Select(r => (DiffLine)r.Tag).ToList(), from, to, words, changeInCopy);
        }
        Keep(carried);
        var number = line.New ?? line.Old ?? 0;
        var canEdit = !changeInCopy && from == to && line.New is not null && !file.Binary && File.Exists(Path.Combine(snapshot.Root, file.Path));
        var box = CommentBox($"Comment on {span}");
        var hint = new TextBlock { Text = $"Comment on {span}…", Foreground = (Brush)FindResource("Muted"), IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 8), FontFamily = box.FontFamily, Opacity = 0.8 };
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        box.Text = carried; hint.Visibility = carried.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid(); field.Children.Add(box); field.Children.Add(hint);
        var primary = new Button { Content = "Comment", Background = (Brush)FindResource("Mint"), Foreground = (Brush)FindResource("Canvas"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) };
        var edit = new Button { Content = "Edit line", Style = (Style)FindResource("QuietButton"), Margin = new Thickness(0, 0, 8, 0), Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("QuietButton") };
        var editing = false;
        box.TextChanged += (_, _) => { if (!editing) Keep(box.Text); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { primary, edit, cancel } };
        var panel = new StackPanel { Children = { field, buttons } };
        var actions = new Border { Child = panel, Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10), Margin = new Thickness(8, 4, 8, 6), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        TextElement.SetFontFamily(actions, new FontFamily("Segoe UI"));
        // Not selectable, so clicking around the box doesn't move the selection off the line it belongs to.
        var holder = new ListBoxItem { Tag = "line-actions", Content = actions, Focusable = false, Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Left };
        holder.PreviewMouseLeftButtonDown += (_, e) => { if (e.OriginalSource == holder || e.OriginalSource == actions || e.OriginalSource == panel) e.Handled = true; };
        void Close() { halfTyped.Remove(key); changeLines.Items.Remove(holder); row.Focus(); }
        edit.Click += (_, _) =>
        {
            editing = true; edit.Visibility = Visibility.Collapsed; primary.Content = "Save line";
            hint.Text = ""; box.Tag = null; box.MaxLength = 0; box.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            System.Windows.Automation.AutomationProperties.SetName(box, $"Edit line {number}");
            box.Text = line.Text; box.Focus(); box.CaretIndex = box.Text.Length;
        };
        primary.Click += async (_, _) =>
        {
            if (editing)
            {
                try { ReplaceLine(Path.Combine(snapshot.Root, file.Path), number, line.Text, box.Text); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { hint.Visibility = Visibility.Collapsed; changeTitle!.Text = ShortError(ex); return; }
                focusLine = number; await LoadChanges();
                if (changeTitle is not null) changeTitle.Text = $"{file.Path}  ·  line {number} saved";
                return;
            }
            if (box.Text.Trim().Length == 0) { box.Focus(); return; }
            var comment = ChangeComments.At(file.Path, rows.Select(r => (DiffLine)r.Tag).ToList(), from, to, box.Text.Trim(), changeInCopy);
            Close();
            SaveComments(chat, [.. Comments(chat), comment]);
        };
        cancel.Click += (_, _) => Close();
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == System.Windows.Input.Key.Enter) { primary.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); e.Handled = true; }
        };
        if (from == to) changeLines.SelectedItem = row;
        changeLines.Items.Insert(changeLines.Items.IndexOf(rows[to]) + 1, holder);
        changeLines.ScrollIntoView(holder);
        if (!restoringComment) Dispatcher.BeginInvoke(() => box.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Replaces one line of a UTF-8 file, keeping its BOM and line endings. Refuses if the line no longer reads as shown.</summary>
    internal static void ReplaceLine(string path, int number, string expected, string text)
    {
        // ponytail: UTF-8 only; a UTF-16 or legacy code page file would need its encoding detected first.
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var utf8 = new System.Text.UTF8Encoding(false, true);
        string content;
        try { content = utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)); }
        catch (System.Text.DecoderFallbackException) { throw new InvalidOperationException("This file is not UTF-8 text, so it can't be edited here."); }
        var lines = content.Split('\n');
        var count = content.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        if (number < 1 || number > count || lines[number - 1].TrimEnd('\r') != expected)
            throw new InvalidOperationException("The file changed since it was shown. Refresh and try again.");
        lines[number - 1] = text.Replace("\r", "").Replace("\n", "") + (lines[number - 1].EndsWith('\r') ? "\r" : "");
        File.WriteAllBytes(path, [.. (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : []), .. utf8.GetBytes(string.Join('\n', lines))]);
    }
}
