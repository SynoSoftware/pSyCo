using System.ComponentModel;

namespace Syno.SyCo;

/// <summary>
/// The catalogue as XAML reads it: <c>{x:Bind Catalogue.Text.Get('menu', 'file'), Mode=OneWay}</c>, where a view
/// exposes <see cref="Shared"/> as its member <c>Catalogue</c>. A change of language announces <see cref="Text"/>, so
/// x:Bind reads again only the bindings whose path holds it; no other binding of the view runs. It forwards to
/// <see cref="Strings"/>, which holds the one language and its messages.
/// </summary>
public sealed class Catalogue : INotifyPropertyChanged
{
    public static Catalogue Shared { get; } = new();

    private Catalogue() => Strings.Changed += () => PropertyChanged?.Invoke(this, new(nameof(Text)));

    /// <summary>The step of a binding's path that a change of language announces.</summary>
    public Catalogue Text => this;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The message, or its dotted key when the language lacks it.</summary>
    public string Get(string group, string key) => Strings.Get(group, key);
}
