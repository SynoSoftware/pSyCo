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
}
