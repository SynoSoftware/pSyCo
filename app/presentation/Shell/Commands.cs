using System.Windows.Input;

namespace Syno.SynapseCommander.Shell;

public enum CommandId
{
    Back,
    ShowCommander,
    ShowSearch,
    Exit
}

public readonly record struct Shortcut(ConsoleKey Key, ConsoleModifiers Modifiers);

public sealed class Command : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    internal Command(CommandId id, Action execute, Func<bool>? canExecute = null)
    {
        Id = id;
        CaptionKey = $"Command.{id}";
        _execute = execute;
        _canExecute = canExecute;
    }

    public CommandId Id { get; }
    public string CaptionKey { get; }
    public Shortcut? Shortcut { get; init; }
    public bool RunsInEditor { get; init; }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            _execute();
    }

    internal void Refresh()
    {
        if (_canExecute is not null)
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class Commands
{
    internal Commands(MainViewModel window, Action exit)
    {
        All = Array.AsReadOnly<Command>([
            new(CommandId.Back, window.Back, () => window.CanGoBack)
            {
                Shortcut = new(ConsoleKey.LeftArrow, ConsoleModifiers.Alt),
                RunsInEditor = true,
            },
            new(CommandId.ShowCommander, () => window.Show(PageId.Commander), () => window.Page != PageId.Commander),
            new(CommandId.ShowSearch, () => window.Show(PageId.Search), () => window.Page != PageId.Search)
            {
                Shortcut = new(ConsoleKey.F7, ConsoleModifiers.Alt),
                RunsInEditor = true,
            },
            new(CommandId.Exit, exit),
        ]);

        window.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.Page))
            {
                foreach (var command in All)
                    command.Refresh();
            }
        };
    }

    public IReadOnlyList<Command> All { get; }

    public Command? Resolve(Shortcut shortcut, bool editingText)
    {
        foreach (var command in All)
        {
            if (command.Shortcut == shortcut && (!editingText || command.RunsInEditor) && command.CanExecute(null))
                return command;
        }

        return null;
    }
}
