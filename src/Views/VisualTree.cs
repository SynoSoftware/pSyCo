using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Syno.SyCo.Views;

internal static class VisualTree
{
    /// <summary>The first element of a type inside a control's template, depth first; null before the template is applied.</summary>
    internal static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if ((child as T ?? Descendant<T>(child)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>Whether <paramref name="element"/> is <paramref name="area"/> or lies inside it.</summary>
    internal static bool IsWithin(DependencyObject? element, UIElement area)
    {
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, area))
                return true;
        }
        return false;
    }

    /// <summary>The nearest element of a type at or above <paramref name="element"/>, below <paramref name="stop"/>.</summary>
    internal static T? Ancestor<T>(DependencyObject? element, DependencyObject stop) where T : DependencyObject
    {
        for (var node = element; node is not null && !ReferenceEquals(node, stop); node = VisualTreeHelper.GetParent(node))
        {
            if (node is T found)
                return found;
        }
        return null;
    }
}
