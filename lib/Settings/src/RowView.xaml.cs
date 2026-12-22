using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using SystemTask = System.Threading.Tasks.Task;

namespace Syno.Settings;

internal sealed partial class RowView : UserControl
{
    private readonly Row _row;
    private readonly Strings _strings;
    private Control _editor = null!;
    private Action? _read;
    private Func<bool>? _commit;
    // Another reason than the row's own to keep the editor disabled, such as a limit that is off.
    private Func<bool>? _isIdle;
    private bool _updating;
    private bool _composing;
    private bool _dirty;
    private bool _executing;
    private string? _invalid;
    internal string Key => _row.Key;

    public RowView(Row row, Strings strings, string? icon = null)
    {
        InitializeComponent();
        _row = row;
        _strings = strings;
        Label.Text = row.Label;
        ToolTipService.SetToolTip(Label, row.Label);
        Description.Text = row.Description ?? "";
        Description.Visibility = string.IsNullOrEmpty(row.Description) ? Visibility.Collapsed : Visibility.Visible;
        Layout.MinHeight = Description.Visibility == Visibility.Visible ? 64 : 52;
        if (icon is not null)
        {
            Identity.FontFamily = Segoe.Font;
            Identity.Glyph = icon;
            Identity.Visibility = Visibility.Visible;
            Identity.Margin = new Thickness(0, 0, 8, 0);
        }
        CreateEditor();
        AutomationProperties.SetAutomationId(_editor, row.Key);
        AutomationProperties.SetName(_editor, row.Label);
        AutomationProperties.SetHelpText(_editor, row.Description ?? row.Tooltip ?? "");
        Editors.Children.Insert(_row is Toggle ? 1 : 0, _editor);
        Refresh();
    }

    private void CreateEditor()
    {
        switch (_row)
        {
            case Toggle toggle:
                var state = StateText();
                Editors.Children.Add(state);
                var control = Switch();
                _editor = control;
                _read = () =>
                {
                    control.IsOn = toggle.Value.Current;
                    state.Text = control.IsOn ? _strings.On : _strings.Off;
                };
                control.Toggled += async (_, _) =>
                {
                    if (!_updating)
                        await toggle.Value.Submit(control.IsOn);
                };
                break;
            case IChoice choice:
                var choices = new ComboBox { ItemsSource = choice.Labels, Width = 260 };
                _editor = choices;
                _read = () => choices.SelectedIndex = choice.Selected;
                choices.SelectionChanged += async (_, _) =>
                {
                    if (!_updating && choices.SelectedIndex >= 0)
                        await choice.Select(choices.SelectedIndex);
                };
                break;
            case Number number:
                Input(() => number.Value.Current.ToString(CultureInfo.CurrentCulture), text =>
                {
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value))
                        return _strings.WholeNumber;
                    _ = number.Value.Submit(value);
                    return number.Value.Error;
                }, 120);
                if (number.Unit.Length > 0)
                    Editors.Children.Add(new TextBlock { Text = number.Unit, VerticalAlignment = VerticalAlignment.Center });
                break;
            case Limit limit:
                Limited(limit);
                break;
            case Text text:
                Input(() => text.Value.Current, input => { _ = text.Value.Submit(input); return text.Value.Error; }, 240);
                break;
            case Folder folder:
                PathInput(folder.Value, folder.Browse, _strings.ChooseFolder);
                break;
            case FilePath file:
                PathInput(file.Value, file.Browse, _strings.ChooseFile);
                break;
            case Command command:
                var button = Button(command.Caption, command.Icon, command.Tooltip!);
                _editor = button;
                button.Click += async (_, _) =>
                {
                    _executing = true;
                    Refresh();
                    try { await command.Run(); }
                    catch (Exception error) { ShowError(error.Message); }
                    finally { _executing = false; Refresh(); }
                };
                break;
            default:
                throw new ArgumentException($"Unsupported settings row '{_row.GetType().Name}'.");
        }
    }

    private static TextBlock StateText()
    {
        var state = new TextBlock { Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(state, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return state;
    }

    // WinUI keeps 12 pixels after the switch for its own On and Off words; without them, the switch stands on the row's edge.
    private static ToggleSwitch Switch() => new()
    {
        MinWidth = 0, OnContent = "", OffContent = "", Margin = new Thickness(0, 0, -12, 0),
    };

    /// <summary>A number with its unit and the switch that turns it on. Every such row has the same columns.</summary>
    private void Limited(Limit limit)
    {
        Input(() => limit.Value.Current.Number.ToString("N0", CultureInfo.CurrentCulture), text =>
        {
            if (!int.TryParse(text, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var number))
                return _strings.WholeNumber;
            _ = limit.Value.Submit(limit.Value.Current with { Number = number });
            return limit.Value.Error;
        }, 96);
        _isIdle = () => !limit.Value.Current.IsOn;
        var unit = new TextBlock
        {
            Text = limit.Unit, Width = 160, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var state = StateText();
        // On and Off differ in width, and the number beside them must not move.
        foreach (var word in new[] { _strings.On, _strings.Off })
        {
            state.Text = word;
            state.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            state.MinWidth = Math.Max(state.MinWidth, Math.Ceiling(state.DesiredSize.Width - state.Margin.Right));
        }
        state.TextAlignment = TextAlignment.Right;
        var toggle = Switch();
        AutomationProperties.SetAutomationId(toggle, limit.Key + ".on");
        AutomationProperties.SetName(toggle, limit.Label);
        Editors.Children.Add(unit);
        Editors.Children.Add(state);
        Editors.Children.Add(toggle);
        var readNumber = _read;
        _read = () =>
        {
            readNumber?.Invoke();
            toggle.IsOn = limit.Value.Current.IsOn;
            state.Text = toggle.IsOn ? _strings.On : _strings.Off;
        };
        toggle.Toggled += async (_, _) =>
        {
            if (_updating)
                return;
            // A number that was refused goes back to the one that applies.
            _dirty = false;
            _invalid = null;
            await limit.Value.Submit(limit.Value.Current with { IsOn = toggle.IsOn });
        };
    }

    private void Input(Func<string> read, Func<string, string?> write, double width)
    {
        var box = new TextBox { Width = width, Text = read() };
        _editor = box;
        _read = () =>
        {
            if (!_dirty && box.FocusState == FocusState.Unfocused && _invalid is null)
                box.Text = read();
        };
        _commit = () =>
        {
            if (_composing)
                return false;
            if (!_dirty)
                return _row.Source?.Error is null;
            _invalid = write(box.Text);
            _dirty = _invalid is not null;
            Refresh();
            return _invalid is null;
        };
        box.TextCompositionStarted += (_, _) => _composing = true;
        box.TextCompositionEnded += (_, _) => _composing = false;
        box.TextChanged += (_, _) =>
        {
            if (!_updating)
            {
                _dirty = true;
                _invalid = null;
                ShowError(null);
            }
        };
        box.KeyDown += (_, args) =>
        {
            if (_composing)
                return;
            if (args.Key == VirtualKey.Enter)
            {
                Commit();
                args.Handled = true;
            }
            else if (args.Key == VirtualKey.Escape)
            {
                _invalid = null;
                box.Text = read();
                _dirty = false;
                Refresh();
                args.Handled = true;
            }
        };
        box.LostFocus += (_, _) => Commit();
    }

    /// <summary>A path the person types or chooses with Browse; a chosen path replaces any unfinished input.</summary>
    private void PathInput(Value<string> value, Func<System.Threading.Tasks.Task<string?>> browse, string tooltip)
    {
        Input(() => value.Current, input => { _ = value.Submit(input); return value.Error; }, 240);
        var button = Button(_strings.Browse, Segoe.FolderOpen, tooltip);
        button.Click += async (_, _) =>
        {
            try
            {
                if (await browse() is not { } path)
                    return;
                _dirty = false;
                _invalid = null;
                await value.Submit(path);
                Refresh();
            }
            catch (Exception error) { ShowError(error.Message); }
        };
        Editors.Children.Add(button);
    }

    internal bool Commit() => !_editor.IsEnabled || (_commit?.Invoke() ?? true);

    /// <summary>Focuses the editor, or the switch that turns it on while it is disabled.</summary>
    internal void FocusEditor() =>
        (_editor.IsEnabled ? _editor : Editors.Children.OfType<Control>().LastOrDefault(static control => control.IsEnabled))
            ?.Focus(FocusState.Programmatic);

    internal void Refresh()
    {
        _updating = true;
        try
        {
            _read?.Invoke();
            var reason = _row.Source?.Reason;
            foreach (var control in Editors.Children.OfType<Control>())
                control.IsEnabled = reason is null && !_executing && (control != _editor || _isIdle?.Invoke() != true);
            ToolTipService.SetToolTip(Editors, reason ?? _row.Tooltip);
            ShowError(_invalid ?? _row.Source?.Error);
        }
        finally { _updating = false; }
    }

    private void ShowError(string? message)
    {
        Issue.Text = message ?? "";
        Issue.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(Issue, message);
    }

    internal static Button Button(string caption, string glyph, string tooltip)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { FontFamily = Segoe.Font, Glyph = glyph, FontSize = 16 });
        content.Children.Add(new TextBlock { Text = caption });
        var button = new Button { Content = content };
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }
}
