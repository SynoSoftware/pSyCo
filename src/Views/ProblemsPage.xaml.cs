using System.Numerics;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;

namespace Syno.SyCo.Views;

/// <summary>
/// The Problems page: what copies, moves and unpacks could not do, by reason and by folder. The page renders
/// <see cref="ProblemReview"/> and owns only focus, layout, the row menus and how it slides in and out.
/// </summary>
public sealed partial class ProblemsPage : UserControl
{
    // Below this height the counts give their second line, and the space around everything, to the list.
    private const double RoomyHeight = 440;
    // Below this width the lines leave out their badges, and the files start further to the left.
    private const double RoomyWidth = 720;
    // The least that the open reason's files keep: the headings and about five rows.
    private const double LeastFilesHeight = 240;
    // What a line keeps for its text before its buttons lose their words.
    private const double LeastTitleWidth = 180;
    private const double FolderRowHeight = 36;

    private static readonly UISettings Settings = new();
    // Long enough to read that nothing is left.
    private static readonly TimeSpan LeaveDelay = TimeSpan.FromSeconds(1.6);

    private readonly Action<Problem> _compare;
    private readonly Action<Problem> _show;
    private readonly Action _leave;
    private readonly ReasonLineView[] _lines;
    private readonly (Column Column, ProblemReason Reason)[] _reasonColumns;
    private readonly DispatcherTimer _leaving = new() { Interval = LeaveDelay };
    private ReasonLineView? _open;
    private Control? _focusedAnswer;
    private double _answerWidth;
    // The lines' states at the last measure of their buttons, so news of a copy measures nothing.
    private (bool, bool)[] _measured = [];
    private bool _wantsFocus;

    /// <param name="confirmReplace">Asks before several files are overwritten: how many, and their folder when it is one.</param>
    /// <param name="compare">Compares both files of one name.</param>
    /// <param name="show">Shows the file in Commander.</param>
    /// <param name="leave">Goes back to the page before this one.</param>
    internal ProblemsPage(Problems problems, Operations operations, MainViewModel shell, Func<int, string?, Task<bool>> confirmReplace,
        Action<Problem> compare, Action<Problem> show, Action leave)
    {
        _compare = compare;
        _show = show;
        _leave = leave;
        Model = new ProblemReview(problems, operations, shell, confirmReplace);
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        // Over the page it leaves, while it slides out.
        Canvas.SetZIndex(this, 1);

        _lines = [.. Model.Lines.Select(static line => new ReasonLineView(line))];
        for (var index = 0; index < _lines.Length; index++)
        {
            Lines.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Lines.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_lines[index], RowOf(index));
            Lines.Children.Add(_lines[index]);
            _lines[index].Toggled += line => Model.Toggle(line.Line);
            _lines[index].Entered += () => Files.FocusRows(FocusState.Keyboard);
        }

        _reasonColumns =
        [
            (InUseColumn, ProblemReason.InUse),
            (AccessDeniedColumn, ProblemReason.AccessDenied),
            (ExistsColumn, ProblemReason.Exists),
            (UnreadableColumn, ProblemReason.Unreadable),
            (TooLargeColumn, ProblemReason.TooLarge),
            (NotFoundColumn, ProblemReason.NotFound),
            (OtherColumn, ProblemReason.Other)
        ];
        Files.Schema<Problem>().Key(static problem => problem.Key)
            .SortKey(NameColumn, static problem => problem.Name, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(PlaceColumn, static problem => problem.Place, StringComparer.CurrentCultureIgnoreCase);
        Model.InShownOrder = InShownOrder;
        Files.SelectionChanged += (_, selection) => Model.Select(selection.Items);
        Files.ItemContextRequested += (_, request) =>
        {
            Model.Select(request.SelectedItems);
            if (Model.Open is { } line)
                ShowMenu(request, line.Retry, line.KeepBoth, line.Replace, line.Skip);
        };
        Files.PreviewKeyDown += OnFilesKey;
        Folders.Schema<ProblemFolder>().Key(static folder => folder.Key).Hierarchy(FolderColumn, static folder => folder.Children,
            static folder => folder.IsExpanded, (folder, isExpanded) => Model.SetExpanded(folder, isExpanded));
        Folders.Placeholder = Placeholder.Loading;
        Folders.SelectionChanged += (_, selection) => SelectFolders(selection.Items);
        Folders.ItemContextRequested += (_, request) =>
        {
            SelectFolders(request.SelectedItems);
            ShowMenu(request, Model.Retry, Model.KeepBoth, Model.Replace, Model.Skip);
        };
        Folders.AddHandler(TappedEvent, new TappedEventHandler(OnFolderTapped), handledEventsToo: true);

        foreach (var answer in new[] { UndoButton, RetryButton, KeepBothButton, ReplaceButton, SkipButton })
        {
            answer.GotFocus += (_, _) => _focusedAnswer = answer;
            answer.LostFocus += (_, _) => _focusedAnswer = null;
            // A pressed answer is disabled while its files are copied, and a disabled button can't keep the focus.
            answer.IsEnabledChanged += (_, _) =>
            {
                if (!answer.IsEnabled && ReferenceEquals(_focusedAnswer, answer))
                    FocusList(FocusState.Programmatic);
            };
        }
        Tabs.SelectionChanged += (_, _) => ShowTab();
        FindBox.TextChanged += (_, _) => Model.Find = FindBox.Text;
        PreviewKeyDown += OnPageKey;
        SizeChanged += (_, _) => FitSize();
        Reasons.SizeChanged += (_, _) => FitLines();

        Model.PropertyChanged += (_, change) =>
        {
            switch (change.PropertyName)
            {
                case nameof(ProblemReview.Facts):
                    ShowFacts();
                    break;
                case nameof(ProblemReview.Find) when FindBox.Text.Trim() != Model.Find:
                    FindBox.Text = Model.Find;
                    break;
                // The model announces it with every new state of the problems.
                case nameof(ProblemReview.HasLines):
                    ShowState();
                    break;
            }
        };
        Model.FilesChanged += ShowFiles;
        Model.FoldersChanged += ShowFolders;
        Model.LineSettled += OnLineSettled;
        Model.Finished += _leaving.Start;
        _leaving.Tick += (_, _) =>
        {
            _leaving.Stop();
            if (Visibility == Visibility.Visible && Model.IsDone)
                _leave();
        };

        Loaded += (_, _) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (_, _) => Strings.Changed -= ApplyText;
        ApplyText();
        ShowState();
        ShowFacts();
    }

    public ProblemReview Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    public static string StatusGlyph(bool isDone) => isDone ? Segoe.CircleCheck : Segoe.TriangleAlert;

    public static Tone StatusTone(bool isDone) => isDone ? Tone.Success : Tone.Caution;

    /// <summary>Slides the page in from the right or out to it, or shows it at once when Windows' animation effects are off.</summary>
    internal void SetShown(bool isShown)
    {
        _leaving.Stop();
        if (isShown == (Visibility == Visibility.Visible))
            return;
        PrepareSlide((Parent as FrameworkElement)?.ActualWidth ?? 0);
        Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Gives the focus to the first reason that has problems, or to the folders. The problems are read after the page
    /// opens, so the focus can come with them. Without a problem the page itself takes it, so Esc still leaves.</summary>
    internal bool FocusContent()
    {
        _wantsFocus = !FocusList(FocusState.Keyboard);
        return !_wantsFocus || Model.HasProblems || Focus(FocusState.Programmatic);
    }

    private bool FocusList(FocusState state)
    {
        if (Model.ShowsFolders)
            return !Model.Folders.IsEmpty && Folders.FocusRows(state);
        return (_open ?? _lines.FirstOrDefault(static line => !line.Line.IsSettled))?.FocusLine(state) == true;
    }

    private void PrepareSlide(double width)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(this, true);
        var visual = ElementCompositionPreview.GetElementVisual(this);
        // A page that slid out stays where the slide ended.
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        if (!Settings.AnimationsEnabled || width <= 0)
        {
            ElementCompositionPreview.SetImplicitShowAnimation(this, null);
            ElementCompositionPreview.SetImplicitHideAnimation(this, null);
            return;
        }
        var compositor = visual.Compositor;
        var enter = compositor.CreateScalarKeyFrameAnimation();
        enter.Target = "Translation.X";
        enter.InsertKeyFrame(0, (float)width);
        enter.InsertKeyFrame(1, 0, compositor.CreateCubicBezierEasingFunction(Vector2.Zero, new Vector2(0, 1)));
        enter.Duration = TimeSpan.FromMilliseconds(250);
        ElementCompositionPreview.SetImplicitShowAnimation(this, enter);
        var exit = compositor.CreateScalarKeyFrameAnimation();
        exit.Target = "Translation.X";
        exit.InsertKeyFrame(0, 0);
        exit.InsertKeyFrame(1, (float)width, compositor.CreateCubicBezierEasingFunction(new Vector2(1, 0), Vector2.One));
        exit.Duration = TimeSpan.FromMilliseconds(200);
        ElementCompositionPreview.SetImplicitHideAnimation(this, exit);
    }

    private static int RowOf(int line) => line * 2;

    /// <summary>Sets the text that code builds: the tables' words and column names, and what the model words.</summary>
    private void ApplyText()
    {
        Files.Strings = Strings.Table;
        Folders.Strings = Strings.Table;
        NameColumn.DisplayName = Strings.Get("operations", "name");
        PlaceColumn.DisplayName = Strings.Get("problems", "folder");
        FolderColumn.DisplayName = Strings.Get("problems", "folder");
        CountColumn.DisplayName = Strings.Get("problems", "count");
        InUseColumn.DisplayName = Strings.Get("problems", "column_in_use");
        AccessDeniedColumn.DisplayName = Strings.Get("problems", "column_denied");
        ExistsColumn.DisplayName = Strings.Get("problems", "column_exists");
        UnreadableColumn.DisplayName = Strings.Get("problems", "column_unreadable");
        TooLargeColumn.DisplayName = Strings.Get("problems", "column_too_large");
        NotFoundColumn.DisplayName = Strings.Get("problems", "column_not_found");
        OtherColumn.DisplayName = Strings.Get("problems", "column_rest");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Folders, Strings.Get("problems", "folders"));
        ShowFactColumn();
        Model.RefreshText();
        _answerWidth = 0;
        MeasureAnswers();
    }

    private void ShowFactColumn()
    {
        FactColumn.DisplayName = Model.Open?.Reason switch
        {
            ProblemReason.Exists => Strings.Get("problems", "source"),
            ProblemReason.TooLarge => Strings.Get("search", "size"),
            ProblemReason.Other => Strings.Get("operations", "reason"),
            _ => Strings.Get("problems", "last_try")
        };
        if (Model.Open is { } line)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Files, line.Title);
    }

    private void ShowState()
    {
        var hasLines = Model.HasLines;
        IsTabStop = !Model.HasProblems;
        ListArea.Visibility = Shown(hasLines);
        // Without a problem, the card still says which operation could not finish.
        Empty.Visibility = Shown(!hasLines && Model.IsDone);
        FitSize();
        var isFirst = true;
        foreach (var line in _lines.Where(static line => line.Line.IsShown))
        {
            line.HasDivider = !isFirst;
            isFirst = false;
        }
        ReasonsCard.Visibility = Shown(!isFirst);
        var answered = _lines.Select(static line => (line.Line.IsShown, line.Line.IsSettled)).ToArray();
        if (!answered.SequenceEqual(_measured))
        {
            _measured = answered;
            MeasureAnswers();
        }
        FitLines();
        if (Model.HasProblems)
            _leaving.Stop();
        // The lines take the focus once they are laid out.
        if (_wantsFocus && Model.HasProblems)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => _wantsFocus = _wantsFocus && !HasFocus(Body) && !FocusList(FocusState.Keyboard));
    }

    private void ShowTab()
    {
        var showsFolders = ReferenceEquals(Tabs.SelectedItem, FoldersTab);
        Reasons.Visibility = Shown(!showsFolders);
        FoldersCard.Visibility = Shown(showsFolders);
        Chosen.Visibility = Shown(showsFolders);
        foreach (var answer in new[] { RetryButton, KeepBothButton, ReplaceButton, SkipButton })
            answer.Visibility = Shown(showsFolders);
        Model.ShowsFolders = showsFolders;
    }

    private IEnumerable<Problem> InShownOrder(IEnumerable<Problem> files)
    {
        if (Files.Sort is not { } sort)
            return files;
        Func<Problem, string> key = ReferenceEquals(sort.Column, NameColumn) ? static problem => problem.Name : static problem => problem.Place;
        return sort.Direction == SortDirection.Descending ? files.OrderByDescending(key, StringComparer.CurrentCultureIgnoreCase)
            : files.OrderBy(key, StringComparer.CurrentCultureIgnoreCase);
    }

    private void ShowFiles(IReadOnlyList<Problem> selection)
    {
        var hadFocus = HasFocus(Files);
        var before = _open;
        _open = Model.Open is { } open ? _lines[(int)open.Reason] : null;
        if (_open is null)
        {
            Files.Visibility = Visibility.Collapsed;
            Files.ItemsSource = Array.Empty<Problem>();
            FitLines();
            return;
        }

        var files = _open.Line.Files;
        Grid.SetRow(Files, RowOf((int)_open.Line.Reason) + 1);
        Files.ItemsSource = files.ToArray();
        if (!ReferenceEquals(_open, before) || selection.Count != 0)
        {
            var current = Files.Selection.Current as Problem;
            Files.Selection = new Selection(selection, selection.FirstOrDefault(file => file.Key == current?.Key));
            // The focused row left the list.
            if (hadFocus && files.All(file => file.Key != current?.Key))
                Files.FocusRows(FocusState.Programmatic);
        }
        Files.Visibility = Visibility.Visible;
        ShowFactColumn();
        FitLines();
    }

    private void ShowFolders(bool isChoiceNew)
    {
        var present = _reasonColumns.Select(static column => column.Reason)
            .Where(reason => Model.Folders.Any(folder => folder.CountOf(reason) != 0)).ToHashSet();
        var layout = Folders.Layout;
        if (_reasonColumns.Any(column => layout.VisibilityOverrides.GetValueOrDefault(column.Column.Id!, true) != present.Contains(column.Reason)))
        {
            Folders.Layout = layout with
            {
                VisibilityOverrides = _reasonColumns.ToDictionary(static column => column.Column.Id!, column => present.Contains(column.Reason))
            };
        }
        Folders.ItemsSource = Model.Folders.ToArray();
        Folders.Placeholder = Placeholder.Empty;
        if (isChoiceNew)
            Folders.Selection = new Selection(Model.Folders.Where(Model.IsChosen));
    }

    private void SelectFolders(IReadOnlyList<object> items) => Model.Select([.. items.OfType<ProblemFolder>()]);

    // A press on a count chooses that reason of the pressed row, and a press beside the counts the whole row.
    private void OnFolderTapped(object sender, TappedRoutedEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        if (VisualTree.Ancestor<ListViewItem>(source, Folders) is null || VisualTree.Ancestor<ButtonBase>(source, Folders) is not null)
            return;
        // The table can tell of the new selection after this event, and a new selection forgets the reason.
        SelectFolders(Folders.Selection.Items);
        Model.ChooseReason(VisualTree.Ancestor<ProblemCount>(source, Folders) is { IsBlank: false } count ? count.Reason : null);
    }

    // The focus leaves a settled line before it closes and goes to the next problems.
    private void OnLineSettled(ReasonLine line, ReasonLine? next)
    {
        var view = _lines[(int)line.Reason];
        if (!view.HasFocus && !(ReferenceEquals(view, _open) && HasFocus(Files)))
            return;
        if (next is null || !_lines[(int)next.Reason].FocusLine(FocusState.Programmatic))
            FindBox.Focus(FocusState.Programmatic);
    }

    private void FitSize()
    {
        var isRoomy = ActualHeight >= RoomyHeight;
        Body.Padding = new Thickness(isRoomy ? 24 : 16);
        Body.RowSpacing = isRoomy ? 24 : 8;
        SettledText.Visibility = Shown(isRoomy);
        SkippedText.Visibility = Shown(isRoomy);
        var givesRoom = !isRoomy && (_open is not null || Model.Find.Length != 0);
        Card.Visibility = Shown((Model.HasLines || !Model.IsDone) && !givesRoom);
        // The tabs and the column headings take the rest.
        Model.FolderRoom = Math.Max(4, (int)(ListArea.ActualHeight / FolderRowHeight) - 3);
        FitAnswers();
    }

    private void MeasureAnswers()
    {
        // Kept at its widest, so the buttons hold still when the widest of them goes.
        _answerWidth = Math.Max(_answerWidth, _lines.Max(static line => line.MeasureButtons()));
        FitAnswers();
    }

    /// <summary>Gives the buttons of every line one width, or their icons alone when a line has no room for their words.</summary>
    private void FitAnswers()
    {
        var showsWords = ActualWidth == 0 || ActualWidth - Body.Padding.Left - Body.Padding.Right >= 3 * _answerWidth + LeastTitleWidth;
        var isWide = ActualWidth == 0 || ActualWidth >= RoomyWidth;
        foreach (var line in _lines)
            line.SetButtons(_answerWidth, showsWords, showsBadge: isWide);
        Files.Margin = new Thickness(isWide ? 68 : 40, 0, 16, 12);
    }

    /// <summary>Gives the open line's files the height that the closed lines leave.</summary>
    private void FitLines()
    {
        var files = _open is { } open ? RowOf((int)open.Line.Reason) + 1 : -1;
        for (var row = 0; row < Lines.RowDefinitions.Count; row++)
            Lines.RowDefinitions[row].Height = row == files ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        ReasonsCard.Height = _open is null ? double.NaN
            : Math.Max(Reasons.ActualHeight, _lines.Count(static line => line.Line.IsShown) * ReasonLineView.LineHeight + LeastFilesHeight);
    }

    /// <summary>Shows the facts about the chosen files. The parts keep their elements while only their files change, so the
    /// focus stays on them.</summary>
    private void ShowFacts()
    {
        var facts = Model.Facts;
        Total.Text = facts.Total;
        Total.Visibility = Shown(facts.Single is null);
        SingleActions.Visibility = Shown(facts.Single is not null);
        CompareButton.Visibility = Shown(facts.Single?.CanCompare == true);

        List<(string Label, string Text, ProblemPart? Part)> items = [];
        for (var index = 0; index < facts.Parts.Length; index++)
            items.Add((index == 0 ? facts.Label : string.Empty, facts.Parts[index].Text, facts.Parts.Length > 1 ? facts.Parts[index] : null));
        foreach (var (label, text) in facts.Pairs)
            items.Add((label, text, null));

        var shown = FactsLine.Children.OfType<FactView>().ToArray();
        if (shown.Length != items.Count || shown.Where((view, index) => !view.Take(items[index].Label, items[index].Text, items[index].Part)).Any())
        {
            var hadFocus = HasFocus(FactsLine);
            FactsLine.Children.Clear();
            foreach (var (label, text, part) in items)
                FactsLine.Children.Add(new FactView(label, text, part, Model.Narrow));
            if (hadFocus)
                FocusList(FocusState.Programmatic);
        }
    }

    private void OnCompare(object sender, RoutedEventArgs args)
    {
        if (Model.Facts.Single is { } problem)
            _compare(problem);
    }

    private void OnShow(object sender, RoutedEventArgs args)
    {
        if (Model.Facts.Single is { } problem)
            _show(problem);
    }

    private void ShowMenu(ItemContextRequestedEventArgs request, ProblemCommand retry, ProblemCommand keepBoth, ProblemCommand replace,
        ProblemCommand skip)
    {
        var menu = new MenuFlyout();
        Add(Strings.Get("buttons", "retry"), Segoe.RotateCw, retry);
        Add(Strings.Get("operations", "keep_both"), Segoe.FilePlus, keepBoth);
        Add(Strings.Get("operations", "replace"), Segoe.ArrowLeftRight, replace);
        Add(Strings.Get("operations", "skip"), Segoe.Ban, skip);
        if (Model.Facts.Single is { } problem)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            if (problem.CanCompare)
                AddAction(Strings.Get("problems", "compare"), Segoe.Columns2, () => _compare(problem));
            AddAction(Strings.Get("problems", "show"), Segoe.LocateFixed, () => _show(problem));
        }
        if (request.Position is { } point)
            menu.ShowAt(request.Target, point);
        else
            menu.ShowAt(request.Target);

        void Add(string text, string glyph, ProblemCommand command) =>
            menu.Items.Add(new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, Command = command.Command });

        void AddAction(string text, string glyph, Action run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
    }

    private void OnFilesKey(object sender, KeyRoutedEventArgs args)
    {
        // The column headings have a Left of their own.
        if (args.Key != VirtualKey.Left || HasModifier() || _open is null ||
            VisualTree.Ancestor<ListViewItem>(args.OriginalSource as DependencyObject, Files) is null)
            return;
        args.Handled = _open.FocusLine(FocusState.Keyboard);
    }

    private void OnPageKey(object sender, KeyRoutedEventArgs args)
    {
        var isFinding = HasFocus(FindBox);
        switch (args.Key)
        {
            case VirtualKey.F when IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.Menu) && Model.HasLines:
                FindBox.Focus(FocusState.Keyboard);
                FindBox.SelectAll();
                break;
            case VirtualKey.Escape when !HasModifier() && FindBox.Text.Length != 0:
                FindBox.Text = string.Empty;
                break;
            case VirtualKey.Escape when !HasModifier():
                _leave();
                break;
            case VirtualKey.Enter or VirtualKey.Down when isFinding && !HasModifier():
                FocusList(FocusState.Keyboard);
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private bool HasFocus(UIElement area) => XamlRoot is { } root &&
        VisualTree.IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, area);

    private static Visibility Shown(bool isShown) => isShown ? Visibility.Visible : Visibility.Collapsed;

    private static bool HasModifier() => IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu);

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    /// <summary>One fact at the bottom: a label with its value, or a count that a press chooses alone.</summary>
    private sealed partial class FactView : StackPanel
    {
        private readonly string _label;
        private readonly string _text;
        private ProblemPart? _part;

        internal FactView(string label, string text, ProblemPart? part, Action<ProblemPart> choose)
        {
            _label = label;
            _text = text;
            _part = part;
            Orientation = Orientation.Horizontal;
            Spacing = 8;
            if (label.Length != 0)
                Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["SecondaryTextStyle"] });
            if (part is null)
            {
                Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["BodyTextStyle"] });
                return;
            }
            var link = new HyperlinkButton { Content = text, VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(link, Strings.Get("problems", "choose_tip"));
            link.Click += (_, _) => choose(_part!);
            Children.Add(link);
        }

        /// <summary>Takes the new files of the same fact.</summary>
        /// <returns>False when the fact reads differently, so it needs a new view.</returns>
        internal bool Take(string label, string text, ProblemPart? part)
        {
            if (label != _label || text != _text || (part is null) != (_part is null))
                return false;
            _part = part;
            return true;
        }
    }
}
