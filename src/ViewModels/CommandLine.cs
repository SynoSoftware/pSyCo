using System.ComponentModel;
using Syno.SynapseCommander.Services.Desktop;

namespace Syno.SynapseCommander.ViewModels;

internal sealed class CommandLine(Commander commander, Func<PromptRequest, Task<PromptLaunch>> launch)
    : INotifyPropertyChanged
{
    private const int HistoryLimit = 50;
    private readonly List<string> _history = [];
    private int? _historyIndex;
    private string? _savedDraft;
    private long _revision;
    private long? _submitting;
    private bool _closed;

    internal string Draft { get; private set; } = string.Empty;
    internal string? Message { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Edit(string text)
    {
        if (Draft != text)
        {
            EndRecall();
            ChangeDraft(text);
        }
    }

    internal void Clear()
    {
        EndRecall();
        ChangeDraft(string.Empty);
    }

    internal void Recall(bool older)
    {
        if (older && _history.Count > 0)
        {
            var index = _historyIndex ?? _history.Count;
            if (_historyIndex is null)
                _savedDraft = Draft;
            _historyIndex = Math.Max(0, index - 1);
            ChangeDraft(_history[_historyIndex.Value]);
        }
        else if (!older && _historyIndex is int index)
        {
            var next = index + 1;
            if (next < _history.Count)
            {
                _historyIndex = next;
                ChangeDraft(_history[next]);
            }
            else
            {
                var draft = _savedDraft ?? string.Empty;
                EndRecall();
                ChangeDraft(draft);
            }
        }
    }

    internal async Task SubmitAsync()
    {
        var revision = _revision;
        var command = Draft;
        var tab = commander.ActiveTab;
        if (_closed || _submitting == revision || string.IsNullOrWhiteSpace(command))
            return;
        if (!tab.HasFolder)
        {
            SetMessage("Open a folder first.");
            return;
        }

        var folder = tab.Path;
        _submitting = revision;
        try
        {
            SetMessage(null);
            var applied = DirectoryArgument(command) is { } path
                ? await tab.NavigateAsync(path, folder) : await LaunchAsync(new PromptRequest(folder, command), revision);
            if (_closed || !applied)
                return;

            Record(command);
            if (_revision == revision)
                Clear();
        }
        finally
        {
            if (_submitting == revision)
                _submitting = null;
        }
    }

    internal async Task OpenTerminalAsync()
    {
        var tab = commander.ActiveTab;
        if (_closed || !tab.HasFolder)
            return;

        var folder = tab.Path;
        var revision = _revision;
        SetMessage(null);
        await LaunchAsync(new PromptRequest(folder, null), revision);
    }

    internal void Close() => _closed = true;

    private async Task<bool> LaunchAsync(PromptRequest request, long revision)
    {
        var outcome = await launch(request);
        if (outcome is PromptLaunch.Started)
            return true;

        if (!_closed && _revision == revision)
            SetMessage(outcome switch
            {
                PromptLaunch.UnsupportedFolder => "Command Prompt needs a drive-letter folder.",
                PromptLaunch.InvalidCommand => "Enter one line within Command Prompt’s length limit.",
                PromptLaunch.Failed failure => $"Couldn’t open Command Prompt (Windows error {failure.WindowsError}).",
                _ => throw new ArgumentOutOfRangeException(nameof(outcome))
            });
        return false;
    }

    private void Record(string command)
    {
        if (_history.Count > 0 && _history[^1] == command)
            return;

        _history.Add(command);
        if (_history.Count <= HistoryLimit)
            return;
        _history.RemoveAt(0);
        if (_historyIndex is int index)
            _historyIndex = Math.Max(0, index - 1);
    }

    private void EndRecall()
    {
        _historyIndex = null;
        _savedDraft = null;
    }

    private void ChangeDraft(string text)
    {
        if (Draft != text)
        {
            Draft = text;
            _revision++;
            PropertyChanged?.Invoke(this, new(nameof(Draft)));
        }
        SetMessage(null);
    }

    private void SetMessage(string? message)
    {
        if (Message == message)
            return;
        Message = message;
        PropertyChanged?.Invoke(this, new(nameof(Message)));
    }

    private static string? DirectoryArgument(string command)
    {
        var text = command.AsSpan().Trim(" \t");
        if (text.Equals("cd..", StringComparison.OrdinalIgnoreCase))
            return "..";
        var separator = text.IndexOfAny(' ', '\t');
        if (separator < 0 || !IsChangeDirectory(text[..separator]))
            return null;

        var path = text[separator..].TrimStart(" \t");
        if (path.Length > 2 && path.StartsWith("/d", StringComparison.OrdinalIgnoreCase) && path[2] is ' ' or '\t')
            path = path[2..].TrimStart(" \t");
        if (path.IsEmpty || path.IndexOfAny("%\0\r\n") >= 0)
            return null;

        if (path[0] == '"')
        {
            if (path.Length < 3 || path[^1] != '"')
                return null;
            path = path[1..^1];
            if (path.Contains('"'))
                return null;
        }
        else if (path[0] == '/' || path.IndexOfAny("\"&|<>()^") >= 0)
            return null;

        if (path.Length >= 2 && path[1] == ':' && (path.Length == 2 || path[2] is not ('\\' or '/')))
            return null;
        return path.ToString();
    }

    private static bool IsChangeDirectory(ReadOnlySpan<char> verb) =>
        verb.Equals("cd", StringComparison.OrdinalIgnoreCase) || verb.Equals("chdir", StringComparison.OrdinalIgnoreCase);
}
