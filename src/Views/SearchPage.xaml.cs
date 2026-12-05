using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Syno.SynapseCommander.Views;

public sealed partial class SearchPage : UserControl
{
    public SearchPage() => InitializeComponent();

    internal bool FocusQuery() => Query.Focus(FocusState.Programmatic);
}
