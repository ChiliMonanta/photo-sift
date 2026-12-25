using Avalonia;
using Avalonia.Controls;

namespace PhotoSift.Desktop.Views;

/// <summary>
/// A card (a <see cref="Border"/>, styled as one) around a panel of notices that is shown only while at least one of
/// them is: an empty card would still take a row on the screen.
/// </summary>
public sealed class AutoHideCard : Border
{
    private readonly List<IDisposable> _watches = [];

    protected override Type StyleKeyOverride => typeof(Border);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unwatch();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChildProperty && VisualRoot is not null)
        {
            Watch();
        }
    }

    private void Watch()
    {
        Unwatch();
        if (Child is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                _watches.Add(child.GetObservable(IsVisibleProperty).Subscribe(new Observer(Update)));
            }
        }

        Update();
    }

    private void Unwatch()
    {
        foreach (var watch in _watches)
        {
            watch.Dispose();
        }

        _watches.Clear();
    }

    private void Update() => IsVisible = Child is not Panel panel ? Child is { IsVisible: true } : panel.Children.Any(c => c.IsVisible);

    private sealed class Observer(Action changed) : IObserver<bool>
    {
        public void OnNext(bool value) => changed();

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
