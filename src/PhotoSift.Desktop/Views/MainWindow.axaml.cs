using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>Photos dragged within PhotoSift; never offered to other apps.</summary>
    private static readonly DataFormat<DraggedPhotos> PhotosFormat = DataFormat.CreateInProcessFormat<DraggedPhotos>("PhotoSift.Photos");

    /// <summary>Folders dragged in Organize: one from the tree, or one or more folder tiles from the photo grid.</summary>
    private static readonly DataFormat<DraggedSortFolders> SortFolderFormat =
        DataFormat.CreateInProcessFormat<DraggedSortFolders>("PhotoSift.SortFolders");

    /// <summary>How long a dragged item must stay over a closed folder before it opens.</summary>
    private static readonly TimeSpan HoverToOpen = TimeSpan.FromMilliseconds(700);

    /// <summary>How far the pointer must move before a press becomes a drag.</summary>
    private const double DragThreshold = 6;

    // The photo grid's tiles: width and spacing (see UniformGridLayout in MainWindow.axaml).
    private const double TileWidth = 156;
    private const double TileSpacing = 8;

    private PointerPressedEventArgs? _pressed;
    private Point _pressedAt;
    private SortPhotoViewModel? _pressedPhoto;
    private bool _pressedOnCheck;

    // Ctrl and Shift as they were when the button went down: they are often let go a moment before the button,
    // and read at the release, a Ctrl+click would become a plain click that clears the other selected photos.
    private KeyModifiers _pressedModifiers;
    private PointerPressedEventArgs? _folderPressed;
    private Point _folderPressedAt;

    // A press on a folder tile in the photo grid: a click, a double-click (opens it) or the start of a drag.
    private PointerPressedEventArgs? _tilePressed;
    private Point _tilePressedAt;
    private SortFolderViewModel? _pressedTile;
    private KeyModifiers _tilePressedModifiers;
    private SortFolderViewModel? _pressedSortFolder;
    private SortFolderViewModel? _hoverFolder;
    private DateTime _hoverSince;

    public MainWindow()
    {
        InitializeComponent();

        // Show tips: brings back the tips that were closed; shown only when some are.
        ShowTipsButton.Click += (_, _) => Tips.Current.ShowAll();
        void UpdateShowTips() => ShowTipsButton.IsVisible = Tips.Current.AnyHidden;
        Tips.Current.Changed += UpdateShowTips;
        UpdateShowTips();

        // Tunnel, so the photo tiles (toggle buttons) still see their clicks.
        // Tunnel, so the menu is always built for the row's current file before any other menu opens.
        DuplicateGroupList.AddHandler(ContextRequestedEvent, OnDuplicateContextRequested, RoutingStrategies.Tunnel);
        SortPhotoGrid.AddHandler(PointerPressedEvent, OnPhotoPointerPressed, RoutingStrategies.Tunnel);
        SortPhotoGrid.AddHandler(PointerMovedEvent, OnPhotoPointerMoved, RoutingStrategies.Tunnel);
        SortPhotoGrid.AddHandler(PointerReleasedEvent, OnPhotoPointerReleased, RoutingStrategies.Tunnel);
        SortPhotoArea.AddHandler(KeyDownEvent, OnPhotoKeyDown);

        SortFavoriteList.AddHandler(DragDrop.DragOverEvent, OnFolderDragOver);
        SortFavoriteList.AddHandler(DragDrop.DragLeaveEvent, OnFolderDragLeave);
        SortFavoriteList.AddHandler(DragDrop.DropEvent, OnFolderDrop);
        SortFavoriteList.AddHandler(TappedEvent, OnFavoriteTapped);
        SortFavoriteList.AddHandler(ContextRequestedEvent, OnFavoriteContextRequested, RoutingStrategies.Tunnel);
        SortFolderTree.AddHandler(Button.ClickEvent, OnFolderStarClick);
        SortFolderTree.AddHandler(DragDrop.DragOverEvent, OnFolderDragOver);
        SortFolderTree.AddHandler(DragDrop.DragLeaveEvent, OnFolderDragLeave);
        SortFolderTree.AddHandler(DragDrop.DropEvent, OnFolderDrop);

        // The folder tiles in the photo grid: click, double-click to open, drag, and drop photos or folders on them.
        SortFolderTiles.AddHandler(PointerPressedEvent, OnFolderTilePointerPressed, RoutingStrategies.Tunnel);
        SortFolderTiles.AddHandler(PointerMovedEvent, OnFolderTilePointerMoved, RoutingStrategies.Tunnel);
        SortFolderTiles.AddHandler(PointerReleasedEvent, OnFolderTilePointerReleased, RoutingStrategies.Tunnel);
        SortFolderTiles.AddHandler(DragDrop.DragOverEvent, OnFolderDragOver);
        SortFolderTiles.AddHandler(DragDrop.DragLeaveEvent, OnFolderDragLeave);
        SortFolderTiles.AddHandler(DragDrop.DropEvent, OnFolderDrop);

        // Typing folder names in the tree, and its keys and right-click menu.
        SortFolderTree.AddHandler(KeyDownEvent, OnFolderNameKeyDown, RoutingStrategies.Tunnel);
        SortFolderTree.AddHandler(KeyDownEvent, OnFolderTreeKeyDown);
        SortFolderTree.AddHandler(LostFocusEvent, OnFolderNameLostFocus);
        SortFolderTree.AddHandler(PointerPressedEvent, OnFolderTreePointerPressed, RoutingStrategies.Tunnel);
        SortFolderTree.AddHandler(PointerMovedEvent, OnFolderTreePointerMoved, RoutingStrategies.Tunnel);
        SortFolderTree.AddHandler(PointerReleasedEvent, (_, _) => _folderPressed = null, RoutingStrategies.Tunnel);
        DeleteFolderQuestion.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && Sort is { IsConfirmingDelete: true } sort)
            {
                sort.CancelDeleteCommand.Execute(null);
                e.Handled = true;
            }
        });
        if (OperatingSystem.IsMacOS())
        {
            RenameFolderMenuItem.InputGesture = new KeyGesture(Key.Enter); // as in Finder
        }

        SetUpTreeSplitter();
        DataContextChanged += (_, _) =>
        {
            if ((DataContext as MainWindowViewModel)?.Import is { } import)
            {
                // The import dialog takes the keyboard focus from the file list behind it.
                import.PropertyChanged += (_, e) =>
                {
                    var button = e.PropertyName switch
                    {
                        nameof(ImportViewModel.IsConfirmingCopy) when import.IsConfirmingCopy => CancelCopyButton,
                        nameof(ImportViewModel.IsConfirmingRemoveSelected) when import.IsConfirmingRemoveSelected => CancelRemoveSelectedButton,
                        nameof(ImportViewModel.IsCopying) when import.IsCopying => CancelImportButton,
                        nameof(ImportViewModel.IsShowingResult) when import.IsShowingResult => CloseImportResultButton,
                        _ => null,
                    };
                    if (button is not null)
                    {
                        Dispatcher.UIThread.Post(() => button.Focus(), DispatcherPriority.Loaded);
                    }
                };
            }

            if (Sort is { } sort)
            {
                ApplyTreeWidth(sort);
                sort.FocusTreeRequested += () => FocusSelectedFolder();
                sort.CloseConfirmed += () =>
                {
                    _closeConfirmed = true;
                    Close();
                };
                sort.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SortViewModel.EditingFolder) && sort.EditingFolder is { } folder)
                    {
                        Dispatcher.UIThread.Post(() => FocusFolderName(folder), DispatcherPriority.Loaded);
                    }
                    else if (e.PropertyName == nameof(SortViewModel.SelectedFolder))
                    {
                        // Opened from a folder tile, Up or a favorite: the tree shows it too (opened above, scrolled to).
                        ShowSelectedFolderInTree();
                    }
                    else if (e.PropertyName == nameof(SortViewModel.IsConfirmingEmptyOutbox) && sort.IsConfirmingEmptyOutbox)
                    {
                        // Cancel has the focus: Enter never forgets the sorting by accident.
                        Dispatcher.UIThread.Post(() => CancelEmptyOutboxButton.Focus(), DispatcherPriority.Loaded);
                    }
                    else if (e.PropertyName == nameof(SortViewModel.IsHistoryOpen))
                    {
                        // Close has the focus (Esc closes too); afterwards the focus goes back to History on the status line.
                        Control button = sort.IsHistoryOpen ? CloseHistoryButton : OrganizeHistoryButton;
                        Dispatcher.UIThread.Post(() => button.Focus(), DispatcherPriority.Loaded);
                    }
                    else if (e.PropertyName == nameof(SortViewModel.IsAskingToClose) && sort.IsAskingToClose)
                    {
                        Dispatcher.UIThread.Post(() => RunQueueBeforeClosingButton.Focus(), DispatcherPriority.Loaded);
                    }
                    else if (e.PropertyName == nameof(SortViewModel.IsConfirmingDelete) && sort.IsConfirmingDelete)
                    {
                        // The question's Delete folder button gets the focus, so Enter confirms.
                        Dispatcher.UIThread.Post(() => ConfirmDeleteFolderButton.Focus(), DispatcherPriority.Loaded);
                    }
                    else if (RunDialogFocus(sort, e.PropertyName) is { } button)
                    {
                        // The queue dialog takes the keyboard focus from the photos and folders behind it.
                        // The review focuses Cancel, so Enter never runs the queue by accident.
                        Dispatcher.UIThread.Post(() => button.Focus(), DispatcherPriority.Loaded);
                    }
                };
            }
        };
    }

    private SortViewModel? Sort => (DataContext as MainWindowViewModel)?.Sort;

    /// <summary>The divider between Organize's folders and photos: its width is remembered, and a double-click resets it.</summary>
    private void SetUpTreeSplitter()
    {
        var tree = SortColumns.ColumnDefinitions[0];
        tree.MinWidth = SortViewModel.MinTreeWidth;
        tree.MaxWidth = SortViewModel.MaxTreeWidth;
        SortColumns.ColumnDefinitions[2].MinWidth = 320; // the photos always keep room for a couple of tiles
        SortTreeSplitter.DragCompleted += (_, _) =>
        {
            if (Sort is { } sort)
            {
                sort.TreeWidth = tree.ActualWidth;
                ApplyTreeWidth(sort);
            }
        };
        SortTreeSplitter.DoubleTapped += (_, e) =>
        {
            if (Sort is { } sort)
            {
                sort.TreeWidth = SortViewModel.DefaultTreeWidth;
                ApplyTreeWidth(sort);
                e.Handled = true;
            }
        };
    }

    private void ApplyTreeWidth(SortViewModel sort) => SortColumns.ColumnDefinitions[0].Width = new GridLength(sort.TreeWidth);

    // Set when the user chose Close PhotoSift in the question about the queue, so closing does not ask again.
    private bool _closeConfirmed;

    /// <summary>
    /// With photos in the Organize queue, closing asks first (on the Organize tab): run the queue, close anyway, or stay.
    /// Not when Windows shuts down or the app is ended in another way than closing the window.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeConfirmed && !e.Cancel && e.CloseReason is WindowCloseReason.WindowClosing && !e.IsProgrammatic &&
            DataContext is MainWindowViewModel { Sort: { } sort } main && sort.AskBeforeClosing())
        {
            e.Cancel = true;
            main.SelectedTabIndex = 2; // the Organize tab, with the queue
        }

        base.OnClosing(e);
    }

    /// <summary>Copy log in a result window: the whole log, file by file with full paths, to the clipboard.</summary>
    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var log = Equals(button.Tag, "runLog") ? Sort?.RunReportLog : (DataContext as MainWindowViewModel)?.DeletionReportLog;
        try
        {
            if (string.IsNullOrEmpty(log) || Clipboard is not { } clipboard)
            {
                button.Content = "Nothing to copy";
            }
            else
            {
                await clipboard.SetTextAsync(log);
                button.Content = "Copied ✓";
            }
        }
        catch (Exception ex)
        {
            button.Content = "Could not copy";
            ToolTip.SetTip(button, ex.Message);
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
        button.Content = "Copy log";
    }

    /// <summary>The button to focus when a part of the queue dialog opens, or null.</summary>
    private Button? RunDialogFocus(SortViewModel sort, string? property) => property switch
    {
        nameof(SortViewModel.IsReviewingUpload) when sort.IsReviewingUpload => StartUploadButton, // Enter runs it
        nameof(SortViewModel.IsRunningQueue) when sort.IsRunningQueue => StopRunButton,
        nameof(SortViewModel.IsShowingRunReport) when sort.IsShowingRunReport => CloseRunReportButton,
        _ => null,
    };

    /// <summary>Puts the cursor in the name box of the folder being edited, with the name selected.</summary>
    private void FocusFolderName(SortFolderViewModel folder)
    {
        if (SortFolderTree.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.Classes.Contains("folderName") && ReferenceEquals(t.DataContext, folder)) is { } box)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    /// <summary>Scrolls the tree to the selected folder's row, without taking the keyboard focus (once its row exists).</summary>
    private void ShowSelectedFolderInTree(int attempts = 10)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Sort?.SelectedFolder is not { } folder)
            {
                return;
            }

            if (SortFolderTree.TreeContainerFromItem(folder) is Control row)
            {
                // Its own line, not the folders open below it.
                (row.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == "PART_HeaderPresenter") ?? row).BringIntoView();
            }
            else if (attempts > 1)
            {
                ShowSelectedFolderInTree(attempts - 1);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Gives the keyboard focus back to the selected folder's row, so F2, Delete and the arrow keys
    /// keep working. After a rename the tree is read again and its rows are new, so this waits until
    /// they exist (a few layout passes at most).
    /// </summary>
    private void FocusSelectedFolder(int attempts = 10)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Sort?.SelectedFolder is { } folder && SortFolderTree.TreeContainerFromItem(folder) is Control row)
            {
                row.Focus();
                row.BringIntoView();
            }
            else if (attempts > 1)
            {
                FocusSelectedFolder(attempts - 1);
            }
        }, DispatcherPriority.Loaded);
    }

    private static bool IsFolderNameBox(object? source) =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<TextBox>().Any(t => t.Classes.Contains("folderName")) == true;

    /// <summary>In the name box: Enter saves, Esc cancels.</summary>
    private async void OnFolderNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (Sort is not { } sort || !IsFolderNameBox(e.Source))
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!await sort.CommitEditAsync() && sort.EditingFolder is { } folder)
            {
                FocusFolderName(folder); // the problem is shown under the name; keep typing
            }
            else
            {
                FocusSelectedFolder();
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            sort.CancelEdit();
            FocusSelectedFolder();
        }
    }

    /// <summary>Clicking elsewhere saves the name, as in File Explorer.</summary>
    private async void OnFolderNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (Sort is { EditingFolder: { IsEditing: true } folder } sort && IsFolderNameBox(e.Source) &&
            (e.Source as Control)?.DataContext == folder)
        {
            await sort.CommitOrCancelEditAsync();
        }
    }

    /// <summary>On a folder: F2 (Enter on macOS) renames, Delete asks to delete it, Ctrl+Shift+N makes a new folder.</summary>
    private void OnFolderTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (Sort is not { IsBusy: false, IsRunDialogVisible: false } sort || IsFolderNameBox(e.Source))
        {
            return;
        }

        var rename = OperatingSystem.IsMacOS() ? e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None : e.Key == Key.F2;
        if (rename && sort.RenameFolderCommand.CanExecute(null))
        {
            sort.RenameFolderCommand.Execute(null);
        }
        else if (e.Key == Key.Delete && sort.DeleteFolderCommand.CanExecute(null))
        {
            sort.DeleteFolderCommand.Execute(null);
        }
        else if (e.Key == Key.Escape && sort.IsConfirmingDelete)
        {
            sort.CancelDeleteCommand.Execute(null);
        }
        else if (IsNewFolderGesture(e) && sort.NewFolderCommand.CanExecute(null))
        {
            sort.NewFolderCommand.Execute(null);
        }
        else if (FavoriteNumber(e) is { } number)
        {
            _ = sort.MoveToFavoriteAsync(number);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    /// <summary>Ctrl+1 … Ctrl+9 (Cmd on macOS): the number of the favorite to move the selected photos to.</summary>
    private static int? FavoriteNumber(KeyEventArgs e)
    {
        if (!IsCtrl(e.KeyModifiers) || e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return null;
        }

        return e.Key switch
        {
            >= Key.D1 and <= Key.D9 => e.Key - Key.D1 + 1,
            >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1 + 1,
            _ => null,
        };
    }

    /// <summary>A click on a favorite shows its folder and photos.</summary>
    private void OnFavoriteTapped(object? sender, TappedEventArgs e)
    {
        if (Sort is { } sort && (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>()
                .Select(c => c.DataContext).OfType<SortFavoriteViewModel>().FirstOrDefault() is { } favorite)
        {
            sort.OpenFavorite(favorite);
        }
    }

    /// <summary>Right-click a favorite: Remove from favorites (only the shortcut; the folder is not touched).</summary>
    private void OnFavoriteContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Sort is not { } sort || (e.Source as Control)?.GetSelfAndVisualAncestors().OfType<Control>()
                .FirstOrDefault(c => c.DataContext is SortFavoriteViewModel) is not { DataContext: SortFavoriteViewModel favorite } target)
        {
            return;
        }

        e.Handled = true;
        var remove = new MenuItem { Header = "Remove from favorites" };
        ToolTip.SetTip(remove, "Removes the shortcut only; the folder and its photos are not changed.");
        remove.Click += (_, _) => sort.RemoveFavorite(favorite);
        var menu = new ContextMenu { Items = { remove } };
        menu.Closed += (_, _) => target.ContextMenu = null;
        target.ContextMenu = menu;
        menu.Open(target);
    }

    /// <summary>The star next to a folder: adds it to or removes it from favorites, without selecting it.</summary>
    private void OnFolderStarClick(object? sender, RoutedEventArgs e)
    {
        if (Sort is { } sort && e.Source is Button { DataContext: SortFolderViewModel folder } button && button.Classes.Contains("folderMore"))
        {
            // ⋯ on the Inbox, a photo folder or the Drive folder: a menu of its own, for that row. (The tree's menu can't be
            // opened here: Avalonia only opens a context menu on the control it is attached to, and throws otherwise.)
            e.Handled = true;
            OpenSourceMenu(sort, folder, button);
        }
        else if (Sort is { } favorites && e.Source is Button { DataContext: SortFolderViewModel starred } star && star.Classes.Contains("folderStar"))
        {
            e.Handled = true;
            favorites.ToggleFavorite(starred);
        }
    }

    /// <summary>The ⋯ menu on the Inbox, a photo folder or the Drive folder: Change folder… and Remove from Organize (and on a photo folder, Keep photos in this folder).</summary>
    private static void OpenSourceMenu(SortViewModel sort, SortFolderViewModel folder, Control target)
    {
        var change = new MenuItem { Header = "Change folder…", Command = sort.ChangeSourceCommand, CommandParameter = folder };
        var remove = new MenuItem { Header = "Remove from Organize", Command = sort.RemoveSourceCommand, CommandParameter = folder };
        ToolTip.SetTip(remove, "Takes it out of Organize. No file or folder is changed, on this computer or in Google Drive; add it again with + Add.");
        var menu = new ContextMenu { Items = { change, remove }, Placement = PlacementMode.BottomEdgeAlignedRight };
        if (folder is { Parent: null, IsSpecial: false, IsDrive: false })
        {
            // A photo folder: whether moves out of it and uploads copy its photos (they stay in it).
            var keep = new MenuItem
            {
                Header = "Keep photos in this folder",
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = folder.KeepsPhotos,
                Command = sort.ToggleKeepPhotosCommand,
                CommandParameter = folder,
            };
            ToolTip.SetTip(keep, SortViewModel.KeepPhotosTip);
            menu.Items.Add(new Separator());
            menu.Items.Add(keep);
        }

        menu.Closed += (_, _) => target.ContextMenu = null;
        target.ContextMenu = menu;
        menu.Open(target);
    }

    private static bool IsFolderStar(object? source) =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<Button>().Any(b => b.Classes.Contains("folderStar")) == true;

    private static bool IsNewFolderGesture(KeyEventArgs e) =>
        e.Key == Key.N && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && IsCtrl(e.KeyModifiers);

    /// <summary>A right-click selects the folder under the pointer, so the menu acts on it; a left press may start a drag.</summary>
    private void OnFolderTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _folderPressed = null;
        var point = e.GetCurrentPoint(SortFolderTree).Properties;
        if (Sort is not { } sort || IsFolderNameBox(e.Source) || IsFolderStar(e.Source) ||
            ItemAt<SortFolderViewModel>(e.Source) is not { IsNew: false } folder)
        {
            return;
        }

        if (point.IsRightButtonPressed)
        {
            sort.SelectedFolder = folder;
        }
        else if (point.IsLeftButtonPressed && folder.Parent is not null)
        {
            _folderPressed = e;
            _folderPressedAt = e.GetPosition(SortFolderTree);
            _pressedSortFolder = folder;
        }
    }

    /// <summary>Dragging a folder moves it into the folder it is dropped on.</summary>
    private async void OnFolderTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_folderPressed is not { } pressed || _pressedSortFolder is not { } folder || Sort is not { } sort)
        {
            return;
        }

        var delta = e.GetPosition(SortFolderTree) - _folderPressedAt;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }

        _folderPressed = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(SortFolderFormat, new DraggedSortFolders([folder])));
        try
        {
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Move);
        }
        finally
        {
            sort.ShowFolderDropTarget(null, null);
            _hoverFolder = null;
        }
    }

    /// <summary>Opens a closed folder when a dragged item stays over it for a moment, as in File Explorer.</summary>
    private void OpenOnHover(SortFolderViewModel? target)
    {
        if (!ReferenceEquals(target, _hoverFolder))
        {
            _hoverFolder = target;
            _hoverSince = DateTime.UtcNow;
        }
        else if (target is { IsExpanded: false, Children.Count: > 0 } && DateTime.UtcNow - _hoverSince >= HoverToOpen)
        {
            target.IsExpanded = true;
        }
    }

    private void OnDriveFolderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is DriveBrowserViewModel browser && browser.OpenCommand.CanExecute(null))
        {
            browser.OpenCommand.Execute(null);
        }
    }

    /// <summary>
    /// Right-click (or the menu key) on a file in the duplicate results: keep this copy and mark the others,
    /// or keep everything in its folder or a folder above it (as a master folder).
    /// </summary>
    private void OnDuplicateContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // The menu belongs to the file's row (its checkbox), wherever in the row the user clicked.
        if (DataContext is not MainWindowViewModel vm || (e.Source as Control)?.GetSelfAndVisualAncestors().OfType<CheckBox>()
                .FirstOrDefault(c => c.DataContext is FileEntryViewModel) is not { DataContext: FileEntryViewModel entry } target)
        {
            return;
        }

        e.Handled = true;
        var idle = !vm.IsScanning && !vm.IsDeleting;
        var keepOne = new MenuItem
        {
            Header = "Keep this copy, mark the others",
            IsEnabled = idle && !entry.IsTrashed,
        };
        ToolTip.SetTip(keepOne, "Marks the other copies of this photo for deletion. Nothing is deleted until you review and confirm.");
        keepOne.Click += (_, _) => vm.KeepOnly(entry);

        var keepFolder = new MenuItem { Header = "Keep everything in folder (adds a master folder)" };
        foreach (var folder in vm.KeepFolderChoices(entry))
        {
            var item = new MenuItem { Header = folder.DisplayPath, IsEnabled = idle };
            item.Click += (_, _) => vm.KeepFolder(folder);
            keepFolder.Items.Add(item);
        }

        keepFolder.IsEnabled = idle && keepFolder.Items.Count > 0;
        ToolTip.SetTip(keepFolder, "In every group with a copy in the folder (or its subfolders), the copies elsewhere are marked for deletion.");

        // The list reuses row controls for other files (when scrolling or after a new scan), so the menu must
        // not stay on the row: a menu left behind would offer the folders of the file it was built for.
        var menu = new ContextMenu { Items = { keepOne, keepFolder } };
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(target.ContextMenu, menu))
            {
                target.ContextMenu = null;
            }
        };
        target.ContextMenu = menu;
        menu.Open(target);
    }

    private void OnPhotoPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        if (e.GetCurrentPoint(SortPhotoGrid).Properties.IsLeftButtonPressed &&
            (e.Source as Control)?.DataContext is SortPhotoViewModel photo)
        {
            _pressed = e;
            _pressedAt = e.GetPosition(SortPhotoGrid);
            _pressedPhoto = photo;
            _pressedModifiers = e.KeyModifiers;
            _pressedOnCheck = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().Any(c => Equals(c.Tag, "check")) == true;

            // A video's play button plays it, without selecting (a click elsewhere on the tile selects).
            if (photo.CanPlay && (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().Any(c => Equals(c.Tag, "play")) == true &&
                Sort is { } player)
            {
                _pressed = null;
                e.Handled = true;
                if (e.ClickCount == 1) // a double-click on it plays it once
                {
                    _ = player.OpenPhotoAsync(photo);
                }

                return;
            }
            SortPhotoArea.Focus();
            e.Handled = true;

            // A double-click opens it in the system's app (the first click already selected it). Not with Ctrl or
            // Shift: two quick Ctrl+clicks on a photo add and remove it, they do not open it.
            if (e.ClickCount == 2 && !_pressedOnCheck && !IsCtrl(e.KeyModifiers) &&
                !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Sort is { } sort)
            {
                _pressed = null;
                _ = sort.OpenPhotoAsync(photo);
            }
        }
    }

    /// <summary>A press and release without a drag is a click: select as in file managers.</summary>
    private void OnPhotoPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressed is null || _pressedPhoto is not { } photo || Sort is not { } sort)
        {
            return;
        }

        _pressed = null;
        if (_pressedOnCheck)
        {
            sort.TogglePhoto(photo);
        }
        else
        {
            sort.ClickPhoto(photo, IsCtrl(_pressedModifiers), _pressedModifiers.HasFlag(KeyModifiers.Shift));
        }

        e.Handled = true;
    }

    /// <summary>Arrow keys, Home and End move the focus; Space toggles; Enter opens; Ctrl+A, Esc and Delete as in file managers.</summary>
    private void OnPhotoKeyDown(object? sender, KeyEventArgs e)
    {
        if (Sort is not { IsBusy: false, IsRunDialogVisible: false } sort)
        {
            return;
        }

        var ctrl = IsCtrl(e.KeyModifiers);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var columns = Math.Max(1, (int)((SortPhotoGrid.Bounds.Width + TileSpacing) / (TileWidth + TileSpacing)));
        int? delta = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => -columns,
            Key.Down => columns,
            Key.PageUp => -columns * 3,
            Key.PageDown => columns * 3,
            Key.Home => int.MinValue / 2,
            Key.End => int.MaxValue / 2,
            _ => null,
        };

        if (delta is { } d)
        {
            var index = sort.MoveFocus(d, ctrl, shift);
            if (index >= 0)
            {
                SortPhotoGrid.GetOrCreateElement(index).BringIntoView();
            }
        }
        else if (e.Key == Key.Space)
        {
            sort.ToggleFocusedPhoto();
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            _ = sort.OpenPhotoAsync(sort.FocusedPhoto);
        }
        else if (e.Key == Key.A && ctrl)
        {
            sort.SelectAllCommand.Execute(null);
        }
        else if (IsNewFolderGesture(e) && sort.NewFolderCommand.CanExecute(null))
        {
            sort.NewFolderCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            sort.SelectNoneCommand.Execute(null);
        }
        else if (e.Key == Key.Back && e.KeyModifiers == KeyModifiers.None && sort.GoUpCommand.CanExecute(null))
        {
            sort.GoUpCommand.Execute(null);
        }
        else if (e.Key == Key.Delete && sort.DeletePhotosCommand.CanExecute(null))
        {
            // Like File Explorer: to the trash at once, without asking.
            sort.DeletePhotosCommand.Execute(null);
        }
        else if (FavoriteNumber(e) is { } number)
        {
            _ = sort.MoveToFavoriteAsync(number);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    /// <summary>Ctrl, or Cmd on macOS.</summary>
    private static bool IsCtrl(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Control) || (OperatingSystem.IsMacOS() && modifiers.HasFlag(KeyModifiers.Meta));

    private async void OnPhotoPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed || _pressedPhoto is not { } photo || Sort is not { } sort)
        {
            return;
        }

        var delta = e.GetPosition(SortPhotoGrid) - _pressedAt;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }

        _pressed = null;
        var photos = sort.StartDrag(photo, IsCtrl(_pressedModifiers));
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(PhotosFormat, new DraggedPhotos(photos)));
        if (sort.DraggableSelectedTiles is { Count: > 0 } tiles)
        {
            data.Add(DataTransferItem.Create(SortFolderFormat, new DraggedSortFolders(tiles, FromGrid: true))); // folders selected too
        }
        try
        {
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Move);
        }
        finally
        {
            sort.ShowDropTarget(null);
        }
    }

    /// <summary>The folder tile under the pointer in the photo grid.</summary>
    private static SortFolderViewModel? FolderTileAt(object? source) =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("folderTile"))?.DataContext as SortFolderViewModel;

    /// <summary>A press on a folder tile: a double-click opens the folder; otherwise a click or a drag may follow.</summary>
    private void OnFolderTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _tilePressed = null;
        if (Sort is not { } sort || !e.GetCurrentPoint(SortFolderTiles).Properties.IsLeftButtonPressed ||
            FolderTileAt(e.Source) is not { } folder)
        {
            return;
        }

        SortPhotoArea.Focus();
        e.Handled = true;
        if (e.ClickCount == 2 && !IsCtrl(e.KeyModifiers) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            sort.OpenFolderTile(folder);
            return;
        }

        _tilePressed = e;
        _tilePressedAt = e.GetPosition(SortFolderTiles);
        _pressedTile = folder;
        _tilePressedModifiers = e.KeyModifiers;
    }

    /// <summary>A press and release on a folder tile without a drag: select it, as a photo.</summary>
    private void OnFolderTilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_tilePressed is null || _pressedTile is not { } folder || Sort is not { } sort)
        {
            return;
        }

        _tilePressed = null;
        sort.ClickFolderTile(folder, IsCtrl(_tilePressedModifiers), _tilePressedModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    /// <summary>Dragging folder tiles (the selected ones): onto a folder in the tree, a favorite or another tile.</summary>
    private async void OnFolderTilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tilePressed is not { } pressed || _pressedTile is not { } folder || Sort is not { } sort)
        {
            return;
        }

        var delta = e.GetPosition(SortFolderTiles) - _tilePressedAt;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return;
        }

        _tilePressed = null;
        var folders = sort.StartFolderTileDrag(folder, IsCtrl(_tilePressedModifiers));
        if (folders.Count == 0)
        {
            return; // Drive folders are not moved
        }

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(SortFolderFormat, new DraggedSortFolders(folders, FromGrid: true)));
        if (sort.SelectedPhotos is { Count: > 0 } selectedPhotos)
        {
            data.Add(DataTransferItem.Create(PhotosFormat, new DraggedPhotos(selectedPhotos))); // photos selected too
        }
        try
        {
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Move);
        }
        finally
        {
            sort.ShowFolderDropTarget(null, null);
            _hoverFolder = null;
        }
    }

    private void OnFolderDragOver(object? sender, DragEventArgs e)
    {
        var target = FolderAt(e);
        if (ReferenceEquals(sender, SortFolderTree))
        {
            OpenOnHover(target);
        }

        var (folders, photos, _) = Dragged(e);
        var canDrop = Sort?.CanDropSelectionOn(folders, photos, target) == true;
        Sort?.ShowSelectionDropTarget(folders, photos, target);

        e.DragEffects = canDrop ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFolderDragLeave(object? sender, DragEventArgs e)
    {
        _hoverFolder = null;
        Sort?.ShowDropTarget(null);
        Sort?.ShowFolderDropTarget(null, null);
    }

    private async void OnFolderDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        _hoverFolder = null;
        var (folders, photos, fromGrid) = Dragged(e);
        if (Sort is { } sort && FolderAt(e) is { } target && sort.CanDropSelectionOn(folders, photos, target))
        {
            e.DragEffects = DragDropEffects.Move;
            await sort.DropSelectionAsync(folders, photos, target, fromGrid);
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            Sort?.ShowDropTarget(null);
        }
    }

    /// <summary>The folders and photos being dragged (either may be none), and whether from the photo grid.</summary>
    private static (IReadOnlyList<SortFolderViewModel> Folders, IReadOnlyList<SortPhotoViewModel> Photos, bool FromGrid) Dragged(DragEventArgs e)
    {
        var folders = e.DataTransfer.TryGetValue(SortFolderFormat);
        var photos = e.DataTransfer.TryGetValue(PhotosFormat);
        return (folders?.Folders ?? [], photos?.Photos ?? [], folders?.FromGrid ?? false);
    }

    /// <summary>The folder of the tree item, the folder tile or the favorite under the pointer.</summary>
    private static SortFolderViewModel? FolderAt(DragEventArgs e) =>
        (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().Select(c => c switch
        {
            TreeViewItem { DataContext: SortFolderViewModel folder } => folder,
            Border { DataContext: SortFolderViewModel tile } border when border.Classes.Contains("folderTile") => tile,
            { DataContext: SortFavoriteViewModel favorite } => favorite.Folder,
            _ => null,
        }).FirstOrDefault(f => f is not null);

    /// <summary>The item of the tree item under the pointer.</summary>
    private static T? ItemAt<T>(object? source) where T : class =>
        (source as Visual)?.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault()?.DataContext as T;

    private sealed record DraggedSortFolders(IReadOnlyList<SortFolderViewModel> Folders, bool FromGrid = false);

    private sealed record DraggedPhotos(IReadOnlyList<SortPhotoViewModel> Photos);
}
