using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Kit.Controls;

/// <summary>
/// The area that opens under a list row. Its height animates while a clip
/// hides the content beyond that height, so the rows below move with it and
/// the content is revealed, not squeezed. With Windows' animation effects off,
/// it opens and closes at once. Bind <see cref="IsOpen"/> to the row's state.
/// A drawer given a ContentTemplate builds its content from the row (its
/// DataContext) on the first open, so a closed row costs nothing.
/// </summary>
public sealed partial class Drawer : ContentControl
{
    private const double OpenMilliseconds = 260;
    private const double CloseMilliseconds = 220;

    // Whether Windows' "Animation effects" setting is on; shared by every drawer.
    private static readonly UISettings Settings = new();

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(Drawer),
        new PropertyMetadata(false, (drawer, _) => ((Drawer)drawer).OnIsOpenChanged())
    );

    private Storyboard? _slide;

    // True from a data context change until the bindings it starts have run.
    // A list that recycles containers hands this drawer another row's state;
    // that state appears at once instead of animating from the last row's.
    private bool _recycled;

    // One delegate for every data context change, not one per change.
    private readonly DispatcherQueueHandler _settle;

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public Drawer()
    {
        Visibility = Visibility.Collapsed;
        _settle = () => _recycled = false;
        Loaded += (_, _) =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(this);
            visual.Clip ??= visual.Compositor.CreateInsetClip();
        };
        DataContextChanged += (_, _) =>
        {
            _recycled = true;
            Fill();
            Snap();
            // The bindings update in this same dispatcher turn, so a queued
            // item runs after them.
            DispatcherQueue.TryEnqueue(_settle);
        };
    }

    // With a ContentTemplate, the content is the row itself and the template
    // binds to it. A built drawer follows its container to the next row, and
    // an unbuilt one waits for its first open.
    private void Fill()
    {
        if (ContentTemplate is not null && DataContext is { } row && (IsOpen || Content is not null))
            Content = row;
    }

    private void OnIsOpenChanged()
    {
        Fill();
        if (_recycled || !IsLoaded || !Settings.AnimationsEnabled)
        {
            Snap();
            return;
        }
        Slide(IsOpen);
    }

    private void Snap()
    {
        Stop();
        Height = double.NaN;
        Visibility = IsOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Stop()
    {
        _slide?.Stop();
        _slide = null;
    }

    private void Slide(bool open)
    {
        var from = Visibility == Visibility.Visible ? ActualHeight : 0;
        Stop();
        Visibility = Visibility.Visible;
        var to = 0.0;
        if (open)
        {
            var width = (Parent as FrameworkElement)?.ActualWidth ?? 0;
            if (width <= 0)
            {
                Snap();
                return;
            }
            Height = double.NaN;
            Measure(new Size(width, double.PositiveInfinity));
            to = DesiredSize.Height;
        }
        Height = from;
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(open ? OpenMilliseconds : CloseMilliseconds),
            EasingFunction = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseInOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, this);
        Storyboard.SetTargetProperty(animation, "Height");
        var slide = new Storyboard { Children = { animation } };
        slide.Completed += (_, _) =>
        {
            if (!ReferenceEquals(slide, _slide))
                return;
            // Stop releases the animated height, so an open drawer follows its
            // content again.
            Snap();
        };
        _slide = slide;
        slide.Begin();
    }
}
