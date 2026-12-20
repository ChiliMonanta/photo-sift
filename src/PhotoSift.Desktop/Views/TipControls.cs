using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.Views;

/// <summary>
/// A help tip: a light box with a text and a ✕ that closes it (remembered). The ⓘ next to the section
/// (<see cref="TipToggle"/>) shows it again. <see cref="Details"/> adds content under the text (e.g. a legend),
/// closed and shown with it.
/// </summary>
public sealed class Tip : Border
{
    public static readonly StyledProperty<string> KeyProperty = AvaloniaProperty.Register<Tip, string>(nameof(Key), string.Empty);

    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<Tip, string>(nameof(Text), string.Empty);

    public static readonly StyledProperty<Control?> DetailsProperty = AvaloniaProperty.Register<Tip, Control?>(nameof(Details));

    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 };

    private readonly Decorator _details = new() { IsVisible = false };

    public Tip()
    {
        Classes.Add("tip");
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(8, 4, 4, 4);
        Background = new SolidColorBrush(Color.FromArgb(0x1A, 0x00, 0x78, 0xD4));
        var close = new Button
        {
            Content = "✕",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 0),
            MinWidth = 0,
            MinHeight = 0,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 0, 0, 0),
        };
        ToolTip.SetTip(close, "Hide this tip (click ⓘ to show it again)");
        close.Click += (_, _) => Tips.Current.Hide(Key);
        DockPanel.SetDock(close, Dock.Right);
        // The details use the whole width, under the ✕ too.
        Child = new StackPanel { Children = { new DockPanel { Children = { close, _text } }, _details } };
        IsVisible = false;
    }

    /// <summary>Remembers whether the tip is closed.</summary>
    public string Key
    {
        get => GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Content under the text (it keeps its own data context and visibility).</summary>
    public Control? Details
    {
        get => GetValue(DetailsProperty);
        set => SetValue(DetailsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _text.Text = Text;
        }
        else if (change.Property == DetailsProperty)
        {
            _details.Child = Details;
            _details.IsVisible = Details is not null;
        }
        else if (change.Property == KeyProperty)
        {
            Update();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Tips.Current.Changed += Update;
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Tips.Current.Changed -= Update;
        base.OnDetachedFromVisualTree(e);
    }

    private void Update() => IsVisible = Key.Length > 0 && Tips.Current.IsShown(Key);
}

/// <summary>
/// Content shown or hidden like a tip (closed tips are remembered), e.g. the details of a notice whose first line is
/// always shown. A <see cref="TipToggle"/> with the same key shows or hides it.
/// </summary>
public sealed class TipDetails : Decorator
{
    public static readonly StyledProperty<string> KeyProperty = AvaloniaProperty.Register<TipDetails, string>(nameof(Key), string.Empty);

    public string Key
    {
        get => GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KeyProperty)
        {
            Update();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Tips.Current.Changed += Update;
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Tips.Current.Changed -= Update;
        base.OnDetachedFromVisualTree(e);
    }

    private void Update() => IsVisible = Key.Length > 0 && Tips.Current.IsShown(Key);
}

/// <summary>The small ⓘ in a section's corner: shows its tip again, or hides it.</summary>
public sealed class TipToggle : Button
{
    public static readonly StyledProperty<string> KeyProperty = AvaloniaProperty.Register<TipToggle, string>(nameof(Key), string.Empty);

    public TipToggle()
    {
        Content = "ⓘ";
        Classes.Add("treeTool");
        Focusable = false;
        ToolTip.SetTip(this, "Show or hide the tip");
        Click += (_, _) => Tips.Current.Toggle(Key);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public string Key
    {
        get => GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }


}

/// <summary>
/// On macOS and Linux, when videos have no preview: what FFmpeg would be used for (previews only), who builds it and
/// how to install it (only when it is not installed), and the switch to turn it on (off at first). Shown while
/// <see cref="IsShown"/> is true, until closed with ✕ (for the session). Never on Windows.
/// </summary>
public sealed class VideoPreviewHelpBox : Border
{
    public static readonly StyledProperty<bool> IsShownProperty = AvaloniaProperty.Register<VideoPreviewHelpBox, bool>(nameof(IsShown));

    private bool _closed;

    public VideoPreviewHelpBox()
    {
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(8, 6, 4, 6);
        Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xA5, 0x00));
        var close = new Button
        {
            Content = "✕",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 0),
            MinWidth = 0,
            MinHeight = 0,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 0, 0, 0),
        };
        ToolTip.SetTip(close, "Hide this note until PhotoSift is started again");
        close.Click += (_, _) =>
        {
            _closed = true;
            Update();
        };
        DockPanel.SetDock(close, Dock.Right);
        var link = new HyperlinkButton
        {
            Content = VideoPreviewHelp.DownloadPage.ToString(),
            NavigateUri = VideoPreviewHelp.DownloadPage,
            Padding = new Thickness(0),
        };
        ToolTip.SetTip(link, "FFmpeg's own download page, which says who builds it for each system (opens in your web browser)");
        _useFfmpeg.Content = VideoPreviewHelp.Switch;
        _useFfmpeg.IsCheckedChanged += (_, _) => VideoPreviewSettings.UseFfmpeg = _useFfmpeg.IsChecked == true;
        _install.Children.Add(new TextBlock { Text = VideoPreviewHelp.HowToInstall, TextWrapping = TextWrapping.Wrap });
        _install.Children.Add(link);
        Child = new DockPanel
        {
            Children =
            {
                close,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = VideoPreviewHelp.Heading, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = VideoPreviewHelp.Explanation, TextWrapping = TextWrapping.Wrap },
                        _installed,
                        _install,
                        _useFfmpeg,
                        new TextBlock { Text = VideoPreviewHelp.AfterTurningOn, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                    },
                },
            },
        };
        IsVisible = false;
    }

    // Whether FFmpeg is installed decides what is said: how to install it, or that it only needs turning on.
    private readonly TextBlock _installed = new() { Text = VideoPreviewHelp.Installed, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _install = new() { Spacing = 4 };
    private readonly CheckBox _useFfmpeg = new();

    public bool IsShown
    {
        get => GetValue(IsShownProperty);
        set => SetValue(IsShownProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsShownProperty)
        {
            Update();
        }
    }

    private void Update()
    {
        // Never on Windows: it reads such videos with its own video system, so FFmpeg is never recommended there.
        IsVisible = IsShown && !_closed && !OperatingSystem.IsWindows();
        if (IsVisible)
        {
            var installed = Platform.FfmpegLocator.Find() is not null;
            _installed.IsVisible = installed;
            _install.IsVisible = !installed;
            _useFfmpeg.IsChecked = VideoPreviewSettings.UseFfmpeg;
        }
    }
}
