using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Syno.SyCo.Views;

/// <summary>The part of a reason's line that opens and closes its files. A screen reader hears it as expanded or collapsed.</summary>
public sealed partial class ReasonToggle : Button
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(nameof(IsExpanded), typeof(bool),
        typeof(ReasonToggle), new PropertyMetadata(false, static (toggle, change) => ((ReasonToggle)toggle).Announce((bool)change.NewValue)));

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private void Announce(bool isExpanded) => FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
        ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, StateOf(!isExpanded), StateOf(isExpanded));

    private static ExpandCollapseState StateOf(bool isExpanded) =>
        isExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    private sealed partial class Peer(ReasonToggle owner) : ButtonAutomationPeer(owner), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => StateOf(owner.IsExpanded);

        public void Expand()
        {
            if (!owner.IsExpanded)
                Invoke();
        }

        public void Collapse()
        {
            if (owner.IsExpanded)
                Invoke();
        }

        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(patternInterface);
    }
}
