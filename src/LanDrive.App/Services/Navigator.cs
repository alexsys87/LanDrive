namespace LanDrive.App.Services;

/// <summary>Lets view models open pages without knowing the window.</summary>
public sealed class Navigator
{
    public event EventHandler<Type>? NavigateRequested;

    public void Navigate(Type page) => NavigateRequested?.Invoke(this, page);
}
