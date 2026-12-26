using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>The offer to free the items that an ended Delete or Move left and to finish it. The status bar, the Deletes tab and
/// the Not done tabs each show one.</summary>
public sealed class UnlockOffer : INotifyPropertyChanged
{
    private OperationActivity? _activity;
    private string _word = string.Empty;
    private string _toolTip = string.Empty;
    private bool _isOffered;

    internal UnlockOffer(Operations operations)
    {
        Accept = new(() => _ = Work.ObserveAsync(operations.UnlockAsync(_activity!)), () => IsOffered);
        Show(null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Frees the items and finishes the operation, or first asks what happens to the programs.</summary>
    public OperationCommand Accept { get; }

    /// <summary>Unlock, with an ellipsis when a dialog asks first. The tooltip says what the operation then does to the
    /// items, because the offers of a Delete and of a Move have one word and one icon; without an offer it says why.</summary>
    public string Word { get => _word; private set => Set(ref _word, value); }
    public string ToolTip { get => _toolTip; private set => Set(ref _toolTip, value); }

    public bool IsOffered
    {
        get => _isOffered;
        private set
        {
            if (Set(ref _isOffered, value))
                Accept.Refresh();
        }
    }

    /// <summary>Whether the operation left items in use and the search for their programs has answered.</summary>
    internal static bool IsFor(OperationActivity? activity) => activity is { InUse.Holders: not null };

    /// <summary>Offers to finish the operation; for any other operation, and for null, it offers nothing.</summary>
    internal void Show(OperationActivity? activity)
    {
        _activity = activity;
        var word = Strings.Get("commands", "unlock");
        if (activity?.InUse is { Holders: { } report } items)
        {
            Word = items.IsDirect ? word : word + "…";
            ToolTip = WordToolTip(activity.Kind == FileOperationKind.Move, items, report);
        }
        else
        {
            Word = word;
            ToolTip = Strings.Get("unlock", "off_tip");
        }
        IsOffered = IsFor(activity);
    }

    /// <summary>Words the offer again after the language changed.</summary>
    internal void RefreshText() => Show(_activity);

    private static string WordToolTip(bool moves, ItemsInUse items, HolderReport report)
    {
        var count = items.Entries.Length;
        if (!items.IsDirect)
            return moves ? Strings.FormatCount("unlock", "choose_move", count) : Strings.FormatCount("unlock", "choose_delete", count);
        var running = report.Holders switch
        {
            [] => null,
            [var holder] => Strings.Format("unlock", "one_keeps_running", holder.Name),
            [_, _] => Strings.Get("unlock", "both_keep_running"),
            _ => Strings.Get("unlock", "all_keep_running")
        };
        return running is null ? UnlockPlan.RetryTip(moves, count)
            : moves ? Strings.FormatCount("unlock", "direct_move", count, running)
            : Strings.FormatCount("unlock", "direct_delete", count, running);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new(property));
        return true;
    }
}
