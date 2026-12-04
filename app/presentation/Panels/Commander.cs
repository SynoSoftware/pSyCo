using System.ComponentModel;

namespace Syno.SynapseCommander.Panels;

public enum Side
{
    Left,
    Right
}

public sealed class Commander(Side activeSide) : INotifyPropertyChanged
{
    public Side ActiveSide { get; private set; } = activeSide;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Activate(Side side)
    {
        if (ActiveSide == side)
            return;

        ActiveSide = side;
        PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    public void SwitchSide() => Activate(ActiveSide == Side.Left ? Side.Right : Side.Left);
}
