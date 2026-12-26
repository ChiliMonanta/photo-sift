using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core.Deletion;
using PhotoSift.Core;
using PhotoSift.Core.Import;
using PhotoSift.Desktop.Services;

namespace PhotoSift.Desktop.ViewModels;

/// <summary>A phone or folder in the "Import from" list.</summary>
public sealed record ImportSourceOption(string Label, PhoneInfo? Phone, string? Folder)
{
    public override string ToString() => Label;
}

/// <summary>Copies photos and videos from a phone or folder to the computer (the "Import from phone" tab).</summary>
public sealed partial class ImportViewModel : ObservableObject, IDisposable
{
    private const string DestinationSetting = "import.destination";
    private const string RemoveAfterCopySetting = "import.removeAfterCopy";

    private readonly PhotoImporter _importer;
    private readonly SettingsDatabase _settings;
    private readonly IPhoneProvider _phones;
    private readonly IFolderPicker _folderPicker;
    private ImportPlan? _plan;
    private readonly CopiedFilesRemover _remover;
    private readonly ITrashService? _trash;
    private bool _copyConfirmed;

    // The last copy run on the listed source: its verified copies need not be read from the source again.
    private ImportReport? _lastReport;

    // Files removed from the source since it was read: their rows leave the list, the summary counts them.
    private int _removedFromSource;

    // Progress callbacks are posted to the UI thread and can arrive after a step finished; they are
    // ignored then, so they cannot overwrite the final status.
    private int _step;

    // Every file found by Check (Files shows the ones the filter lets through).
    private readonly List<ImportFileViewModel> _allFiles = [];

    // Set while many files are selected at once, so the counts are updated once at the end.
    private bool _bulkSelecting;

    /// <param name="trash">Where files removed from folder sources go; without it, only phones can have copied files removed.</param>
    public ImportViewModel(
        PhotoImporter importer, SettingsDatabase settings, IPhoneProvider phones, IFolderPicker folderPicker,
        CopiedFilesRemover? remover = null, ITrashService? trash = null)
    {
        _remover = remover ?? new CopiedFilesRemover();
        _trash = trash;
        _importer = importer;
        _settings = settings;
        _phones = phones;
        _folderPicker = folderPicker;
        SampleKind = SampleKinds[0];
        MediaFilter = MediaFilters[0];
        FailedFilter = FailedFilters[0];
        UpdateFailedFilters();
        RemoveAfterCopy = settings.GetSetting(RemoveAfterCopySetting) == "true";
        Problems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasProblems));
            OnPropertyChanged(nameof(ProblemsHeader));
        };
        DestinationFolder = settings.GetSetting(DestinationSetting)
                            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.Create);
    }

    /// <summary>PhotoSift's settings, shared with the other tabs.</summary>
    public SettingsDatabase Settings => _settings;

    public ObservableCollection<ImportSourceOption> Sources { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    /// <summary>
    /// The files on the source found by Check that the filter shows, newest first, with their state; only the selected
    /// ones are copied.
    /// </summary>
    public ObservableCollection<ImportFileViewModel> Files { get; } = [];

    public bool HasFiles => Files.Count > 0;

    public int SelectedCount => Files.Count(f => f.IsSelected);

    public string SelectionText => $"{SelectedCount:N0} of {Files.Count:N0} files selected " +
                                   $"({Formatting.FileSize(Files.Where(f => f.IsSelected).Sum(f => f.Item.Size))})";

    public IReadOnlyList<int> SamplePercents { get; } = [5, 10, 25, 50];

    [ObservableProperty]
    public partial int SamplePercent { get; set; } = 10;

    public IReadOnlyList<ImportSampleOption> SampleKinds { get; } =
    [
        new("newest", ImportSampleKind.Newest),
        new("spread over time", ImportSampleKind.SpreadOverTime),
    ];

    [ObservableProperty]
    public partial ImportSampleOption SampleKind { get; set; }

    public IReadOnlyList<ImportMediaFilterOption> MediaFilters { get; } =
    [
        new("Photos and videos", ImportMediaFilter.PhotosAndVideos),
        new("Photos only", ImportMediaFilter.PhotosOnly),
        new("Videos only", ImportMediaFilter.VideosOnly),
    ];

    /// <summary>
    /// Which files the list shows; only those can be selected and copied. Changing it unticks every file, so what is
    /// ticked is always what the user ticked in this view. Every Check starts with all files shown.
    /// </summary>
    [ObservableProperty]
    public partial ImportMediaFilterOption MediaFilter { get; set; }

    partial void OnMediaFilterChanged(ImportMediaFilterOption value)
    {
        UntickAll();
        ApplyFilter();
    }

    private void UntickAll()
    {
        _bulkSelecting = true;
        try
        {
            foreach (var file in _allFiles)
            {
                file.IsSelected = false;
            }
        }
        finally
        {
            _bulkSelecting = false;
        }
    }

    public IReadOnlyList<ImportFailedFilterOption> FailedFilters { get; } =
    [
        new(ImportFailedFilter.AllFiles),
        new(ImportFailedFilter.WithoutFailed),
        new(ImportFailedFilter.FailedOnly),
    ];

    /// <summary>
    /// Whether the list shows the files whose copy failed: all files, the others (to go on with the rest), or only
    /// those (to try them again). Like <see cref="MediaFilter"/>, only shown files are selected and copied, and
    /// choosing it unticks every file. Shown only while some files have failed; every Check starts with all files.
    /// </summary>
    [ObservableProperty]
    public partial ImportFailedFilterOption FailedFilter { get; set; }

    partial void OnFailedFilterChanged(ImportFailedFilterOption value)
    {
        if (!_keepSelection)
        {
            UntickAll();
        }

        ApplyFilter();
    }

    /// <summary>Set while the app itself changes <see cref="FailedFilter"/>, which keeps what the user ticked.</summary>
    private bool _keepSelection;

    /// <summary>Some files in the list failed to copy: the failed files' filter is shown.</summary>
    public bool HasFailedFiles => _allFiles.Any(f => f.IsFailed);

    private ImportFailedFilter CurrentFailedFilter => FailedFilter?.Filter ?? ImportFailedFilter.AllFiles;

    /// <summary>Shown after Check when an iPhone seems to convert while copying (<see cref="ImportHints.ConvertingIPhone"/>); null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceNotice), nameof(SourceNoticeTitle), nameof(SourceNoticeDetails))]
    public partial string? SourceNotice { get; private set; }

    public bool HasSourceNotice => SourceNotice is not null;

    /// <summary>The notice's first line, always shown.</summary>
    public string? SourceNoticeTitle => SourceNotice == ImportHints.ConvertingIPhone ? ImportHints.ConvertingIPhoneTitle : SourceNotice;

    /// <summary>The rest of the notice, which can be folded away (remembered, like the tips); null when there is none.</summary>
    public string? SourceNoticeDetails => SourceNotice == ImportHints.ConvertingIPhone ? ImportHints.ConvertingIPhoneDetails : null;

    /// <summary>The button in the iPhone notice: shows only the photos, as the notice recommends.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void ShowPhotosOnly() => MediaFilter = MediaFilters.Single(f => f.Filter == ImportMediaFilter.PhotosOnly);

    public string? PhonesUnavailableReason => _phones.UnavailableReason;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(StartCommand))]
    public partial ImportSourceOption? SelectedSource { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(StartCommand))]
    public partial string DestinationFolder { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(StartCommand), nameof(RefreshPhonesCommand),
        nameof(AddFolderSourceCommand), nameof(ChangeDestinationCommand), nameof(SelectAllCommand), nameof(SelectNoneCommand),
        nameof(SelectSampleCommand), nameof(SelectNotCopiedCommand), nameof(SelectInDestinationCommand), nameof(RemoveSelectedCommand), nameof(ShowPhotosOnlyCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Copying or removing runs: shown in a dialog over the window, which locks the rest of it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(IsRunDialogVisible))]
    public partial bool IsCopying { get; private set; }

    /// <summary>The dialog shows the result of the run that just ended, until Close.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    public partial bool IsShowingResult { get; private set; }

    /// <summary>
    /// The dialog over the window: the question before a copy that removes files or before removing the selected files,
    /// then copying or removing, then the result. It stays open from the question to the result.
    /// </summary>
    public bool IsRunDialogVisible => IsConfirmingCopy || IsConfirmingRemoveSelected || IsCopying || IsShowingResult;

    /// <summary>"Copying from Pixel 8", "Removing from Pixel 8": the running dialog's heading.</summary>
    [ObservableProperty]
    public partial string RunTitle { get; private set; } = string.Empty;

    /// <summary>"Import result", "Remove result": the result's heading.</summary>
    [ObservableProperty]
    public partial string ResultTitle { get; private set; } = string.Empty;

    /// <summary>The problems of the run that just ended (all problems stay under Problems on the tab).</summary>
    public ObservableCollection<string> RunProblems { get; } = [];

    public bool HasRunProblems => RunProblems.Count > 0;

    private int _problemsBefore;

    /// <summary>Opens the dialog for a run: copying or removing.</summary>
    private void BeginRun(string title)
    {
        RunTitle = title;
        IsShowingResult = false;
        RunProblems.Clear();
        OnPropertyChanged(nameof(HasRunProblems));
        _problemsBefore = Problems.Count;
        IsCopying = true;
    }

    /// <summary>Shows the run's result in the dialog (when a run was started); Close closes it.</summary>
    private void EndRun(string resultTitle)
    {
        if (!IsCopying)
        {
            return;
        }

        foreach (var problem in Problems.Skip(Math.Min(_problemsBefore, Problems.Count)))
        {
            RunProblems.Add(problem);
        }

        OnPropertyChanged(nameof(HasRunProblems));
        ResultTitle = resultTitle;
        IsShowingResult = true; // before the progress ends, so the dialog does not close in between
        IsCopying = false;
    }

    [RelayCommand]
    private void CloseResult() => IsShowingResult = false;

    /// <summary>Cancel in the dialog: stops the copy (after the current file) or the removing.</summary>
    [RelayCommand]
    private void CancelRun()
    {
        if (StartCommand.IsRunning)
        {
            StartCancelCommand.Execute(null);
        }

        if (ConfirmRemoveSelectedCommand.IsRunning)
        {
            ConfirmRemoveSelectedCancelCommand.Execute(null);
        }
    }

    public bool IsIdle => !IsBusy;

    [ObservableProperty]
    public partial string StatusText { get; private set; } =
        "Connect your phone with a USB cable, then choose it below. Copying never changes anything on the phone.";

    [ObservableProperty]
    public partial string SummaryText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial double ProgressMaximum { get; private set; } = 1;

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial string FilesLeftText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string CurrentFileText { get; private set; } = string.Empty;

    public bool HasProblems => Problems.Count > 0;

    /// <summary>"⚠ Problems (2)": the collapsed line, shown only when there are problems.</summary>
    public string ProblemsHeader => $"⚠ Problems ({Problems.Count:N0})";

    /// <summary>Clear on the Problems line: empties the list (nothing else changes).</summary>
    [RelayCommand]
    private void ClearProblems() => Problems.Clear();

    // ---- Sources and destination -------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task RefreshPhonesAsync()
    {
        if (_phones.UnavailableReason is { } reason)
        {
            StatusText = reason;
            return;
        }

        IsBusy = true;
        StatusText = "Looking for phones…";
        try
        {
            var previous = SelectedSource;
            var phones = await _phones.GetPhonesAsync(CancellationToken.None);
            foreach (var old in Sources.Where(s => s.Phone is not null).ToList())
            {
                Sources.Remove(old);
            }

            foreach (var (phone, index) in phones.Select((p, i) => (p, i)))
            {
                var label = string.IsNullOrEmpty(phone.Description) ? phone.Name : $"{phone.Name} ({phone.Description})";
                Sources.Insert(index, new ImportSourceOption(label, phone, null));
            }

            SelectedSource = Sources.FirstOrDefault(s => s.Phone?.DeviceId == previous?.Phone?.DeviceId && previous?.Phone is not null)
                             ?? Sources.FirstOrDefault(s => s.Folder is not null && s.Folder == previous?.Folder)
                             ?? Sources.FirstOrDefault();
            StatusText = phones.Count == 0
                ? "No phone found. Android: unlock it and choose \"File transfer\" in the USB notification. " +
                  "iPhone: unlock it and tap \"Trust\". Then click Refresh."
                : $"Found {phones.Count} device(s). Choose one and click Check.";
        }
        catch (Exception ex)
        {
            StatusText = $"Phones could not be listed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task AddFolderSourceAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Import from folder", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is not { } folder)
        {
            return;
        }

        var option = Sources.FirstOrDefault(s => s.Folder == folder) ?? new ImportSourceOption($"Folder: {folder}", null, folder);
        if (!Sources.Contains(option))
        {
            Sources.Add(option);
        }

        SelectedSource = option;
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChangeDestinationAsync()
    {
        var result = await _folderPicker.PickFoldersAsync("Copy photos to", allowMultiple: false);
        if (result.LocalPaths.FirstOrDefault() is { } folder)
        {
            DestinationFolder = folder;
            _settings.SetSetting(DestinationSetting, folder);
        }
    }

    partial void OnSelectedSourceChanged(ImportSourceOption? value)
    {
        ResetPlan();
    }

    partial void OnDestinationFolderChanged(string value) => ResetPlan();

    // ---- Check and copy -------------------------------------------------------------------

    /// <summary>Reads the phone and shows how many files are new, without copying anything.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanCheck))]
    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        try
        {
            await PlanAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Copies the new files. After a cancel or an interruption, running it again continues where it stopped.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanStart))]
    private async Task StartAsync(CancellationToken cancellationToken)
    {
        // Removing from the source is asked for on every Start copy. Only the selected files are removed, each one
        // right after its own copy is verified.
        if (RemoveAfterCopy && !_copyConfirmed)
        {
            var selectedFiles = Files.Where(f => f.IsSelected && f.CanSelect).ToList();
            var files = selectedFiles.Count > 0
                ? $"the {selectedFiles.Count:N0} selected file(s) ({Formatting.FileSize(selectedFiles.Sum(f => f.Item.Size))})"
                : "the selected files";
            CopyConfirmationText = SelectedSource!.Phone is { } phone
                ? $"Copy {files} and delete each one from {phone.Name} as soon as its copy is verified? " +
                  "Files that are not selected stay on the phone. Files deleted from a phone cannot be restored."
                : $"Copy {files} and move each one in {SelectedSource.Folder} to the trash as soon as its copy is verified? " +
                  "Files that are not selected are left as they are.";
            IsConfirmingCopy = true;
            StatusText = "Nothing is copied or removed until you click Copy and remove.";
            return;
        }

        _copyConfirmed = false;
        IsBusy = true;
        try
        {
            var checkedPlan = _plan ?? await PlanAsync(cancellationToken);
            if (checkedPlan is null)
            {
                return;
            }

            if (checkedPlan.Files.Count == 0)
            {
                StatusText = checkedPlan.Problem ?? "There are no photos or videos on this source.";
                return;
            }

            var selected = Files.Where(f => f.IsSelected && f.CanSelect).Select(f => f.Item).ToList();
            if (selected.Count == 0)
            {
                StatusText = "Select the files to copy.";
                return;
            }

            // Fewer files may fit where all did not, so the destination is checked again.
            var plan = _importer.Narrow(checkedPlan, selected);
            if (plan.Problem is { } problem)
            {
                StatusText = problem;
                return;
            }

            // Removing needs a source that can remove files; otherwise the files are only copied, and the user is told why.
            var removable = plan.Source as IRemovableImportSource;
            var notRemovedBecause = !RemoveAfterCopy ? null
                : removable is null ? "files cannot be removed from this source."
                : removable.RemoveUnavailableReason;
            var removeFromSource = RemoveAfterCopy && notRemovedBecause is null;

            var name = SelectedSource?.Phone?.Name ?? plan.Source.DisplayName;
            BeginRun(removeFromSource
                ? $"Copying from {name}, removing each file once its copy is verified"
                : $"Copying from {name}");
            IsConfirmingCopy = false; // the dialog that asked goes on with the copy
            IsProgressIndeterminate = false;
            ProgressMaximum = Math.Max(1, plan.BytesToCopy);
            ProgressValue = 0;
            StatusText = $"Copying to {Path.Combine(plan.DestinationRoot, PhotoImporter.SafeName(plan.Source.DisplayName))}…";
            var step = ++_step;
            var progress = new Progress<ImportProgress>(p =>
            {
                if (step == _step)
                {
                    ShowProgress(p);
                }
            });

            var fileDone = new Progress<ImportOutcome>(outcome =>
            {
                if (step == _step)
                {
                    ShowOutcome(outcome); // each row as soon as its file is done (copied and, if asked for, removed)
                    UpdateSummary();
                }
            });

            ImportReport report;
            try
            {
                report = await _importer.RunAsync(plan, progress, cancellationToken, removeFromSource, fileDone);
            }
            finally
            {
                _step++;
            }

            _lastReport = report;
            ShowReport(report, removeFromSource ? plan.Source : null, plan.Source.IsApple ? ImportHints.IPhoneFailed : null);
            if (notRemovedBecause is not null)
            {
                StatusText += $" No files were removed: {notRemovedBecause}";
            }
        }
        catch (Exception ex)
        {
            // Files may have failed before the error (shown as they were done): show every file, as after a run.
            if (CurrentFailedFilter != ImportFailedFilter.AllFiles)
            {
                SetFailedFilterKeepingSelection(ImportFailedFilter.AllFiles);
            }

            StatusText = $"The import failed: {ex.Message}";
        }
        finally
        {
            // The list stays, with each file's new state; Check reads the source again.
            IsConfirmingCopy = false;
            EndRun("Import result");
            IsBusy = false;
        }
    }

    /// <summary>Start copy copies the files ticked in the list, so it can only be clicked when some are ticked.</summary>
    private bool CanStart() => SelectedSource is not null && !string.IsNullOrEmpty(DestinationFolder) && !IsBusy && SelectedCount > 0;

    /// <summary>Check reads the source; it does not need files to be ticked.</summary>
    private bool CanCheck() => SelectedSource is not null && !string.IsNullOrEmpty(DestinationFolder) && !IsBusy;

    // ---- Choosing files ------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectAll() => Select(f => f.CanSelect);

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectNone() => Select(_ => false);

    /// <summary>
    /// Selects the shown files the destination folder does not have (Not copied or Failed), and those it probably has
    /// (same name and size elsewhere), so their contents are compared: everything new.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectNotCopied() => Select(f => !f.IsDone && f.CanSelect);

    /// <summary>
    /// Selects the files the destination folder has (In destination or Copied) or probably has, e.g. to remove them from
    /// the phone (each is compared with its copy first).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectInDestination() => Select(f => (f.IsDone || f.IsProbable) && f.CanSelect);

    // ---- Removing selected files from the source ------------------------------------------

    /// <summary>"Remove selected from iPhone…", or "Move selected to the trash…" for a folder.</summary>
    public string RemoveSelectedText => _plan?.Source is IRemovableImportSource { RemovesPermanently: false }
        ? "Move selected to the trash…"
        : $"Remove selected from {SelectedSource?.Phone?.Name ?? "the phone"}…";

    /// <summary>Asking in the dialog before removing the selected files; see <see cref="RemoveSelectedConfirmationText"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    public partial bool IsConfirmingRemoveSelected { get; private set; }

    [ObservableProperty]
    public partial string RemoveSelectedConfirmationText { get; private set; } = string.Empty;

    /// <summary>"Delete from iPhone?", or "Move to the trash?" for a folder: the question's heading.</summary>
    [ObservableProperty]
    public partial string RemoveSelectedTitle { get; private set; } = string.Empty;

    /// <summary>"Delete", or "Move to trash" for a folder.</summary>
    [ObservableProperty]
    public partial string RemoveSelectedButtonText { get; private set; } = string.Empty;

    /// <summary>Asks before removing the selected files from the source. Nothing is removed until it is confirmed.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveSelected))]
    private void RemoveSelected()
    {
        if (_plan?.Source is not IRemovableImportSource source)
        {
            return;
        }

        var selected = Files.Where(f => f.IsSelected && f.CanSelect).ToList();
        var files = $"{selected.Count:N0} selected file(s) ({Formatting.FileSize(selected.Sum(f => f.Item.Size))})";
        var notCopied = selected.Count(f => !f.IsDone && !f.IsProbable);
        RemoveSelectedConfirmationText =
            (source.RemovesPermanently
                ? $"Permanently delete {files} from {source.DisplayName}? "
                : $"Move {files} from {source.DisplayName} to the trash? ") +
            "Each is first compared with its copy in the destination folder; a file without a matching copy is kept." +
            (notCopied > 0 ? $" {notCopied:N0} of them are not in the destination folder, so they will be kept unless a file there has the same contents." : string.Empty) +
            (source.RemovesPermanently ? " Files deleted from a phone cannot be restored." : string.Empty);
        RemoveSelectedTitle = source.RemovesPermanently ? $"Delete from {source.DisplayName}?" : "Move to the trash?";
        RemoveSelectedButtonText = source.RemovesPermanently ? "Delete" : "Move to trash";
        IsConfirmingRemoveSelected = true;
        StatusText = $"Nothing is removed until you click {RemoveSelectedButtonText}.";
    }

    private bool CanRemoveSelected() =>
        !IsBusy && SelectedCount > 0 && _plan?.Source is IRemovableImportSource { RemoveUnavailableReason: null };

    [RelayCommand]
    private void CancelRemoveSelected()
    {
        IsConfirmingRemoveSelected = false;
        StatusText = "Nothing was removed.";
    }

    /// <summary>Removes the selected files whose copies in the destination folder are verified now.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ConfirmRemoveSelectedAsync(CancellationToken cancellationToken)
    {
        if (_plan?.Source is not IRemovableImportSource source)
        {
            IsConfirmingRemoveSelected = false;
            return;
        }

        var only = Files.Where(f => f.IsSelected && f.CanSelect).Select(f => f.Item.RelativePath).ToHashSet(StringComparer.Ordinal);
        IsBusy = true;
        BeginRun(source.RemovesPermanently ? $"Removing from {source.DisplayName}" : "Moving to the trash"); // the same dialog goes on
        IsConfirmingRemoveSelected = false;
        try
        {
            IsProgressIndeterminate = true;
            var step = ++_step;
            var status = new Progress<string>(text =>
            {
                if (step == _step)
                {
                    StatusText = text;
                }
            });
            RemovalPlan plan;
            try
            {
                plan = await _remover.PlanAsync(source, DestinationFolder, _lastReport, status, cancellationToken, only);
            }
            finally
            {
                _step++;
                IsProgressIndeterminate = false;
            }

            foreach (var reason in plan.Kept.Concat(plan.DestinationProblems))
            {
                AddProblem(reason);
            }

            var removed = plan.ToRemove.Count == 0
                ? "No selected file has a matching copy in the destination folder, so nothing was removed."
                : await RunRemovalAsync(plan, cancellationToken);
            StatusText = removed +
                         (plan.NotCopied > 0 ? $" {plan.NotCopied:N0} selected file(s) are not in the destination folder and were kept." : string.Empty) +
                         (plan.Kept.Count > 0 ? $" {plan.Kept.Count:N0} were kept because their copy did not match (see Problems)." : string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = "Removing was canceled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Removing the selected files failed: {ex.Message}";
        }
        finally
        {
            EndRun(source.RemovesPermanently ? "Remove result" : "Move to trash result");
            IsBusy = false;
        }
    }

    /// <summary>
    /// Selects <see cref="SamplePercent"/> % of the files not in the destination yet (newest, or spread over time),
    /// and nothing else.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectSample()
    {
        var notCopied = Files.Where(f => f.State is ImportFileState.NotCopied or ImportFileState.Failed).Select(f => f.Item).ToList();
        var sample = ImportSelection.Sample(notCopied, SamplePercent, SampleKind.Kind)
            .Select(i => i.RelativePath)
            .ToHashSet(StringComparer.Ordinal);
        Select(f => sample.Contains(f.Item.RelativePath));
    }

    private bool CanSelect() => !IsBusy && Files.Count > 0;

    private void Select(Func<ImportFileViewModel, bool> selected)
    {
        _bulkSelecting = true;
        try
        {
            foreach (var file in Files)
            {
                file.IsSelected = selected(file);
            }
        }
        finally
        {
            _bulkSelecting = false;
        }

        OnSelectionChanged(null);
    }

    private void OnSelectionChanged(ImportFileViewModel? file)
    {
        if (_bulkSelecting)
        {
            return;
        }

        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionText));
        StartCommand.NotifyCanExecuteChanged();
        RemoveSelectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Lists every file on the source, newest first; the ones not in the destination are selected.</summary>
    private void ShowFiles(ImportPlan plan)
    {
        _allFiles.Clear();
        _removedFromSource = 0;
        foreach (var item in plan.Files.OrderByDescending(i => i.ModifiedUtc ?? DateTime.MinValue).ThenBy(i => i.RelativePath, StringComparer.Ordinal))
        {
            var state = plan.InDestination.Contains(item.RelativePath) ? ImportFileState.InDestination
                : plan.ProbablyInDestination.ContainsKey(item.RelativePath) ? ImportFileState.ProbablyInDestination
                : ImportFileState.NotCopied;
            _allFiles.Add(new ImportFileViewModel(item, state, OnSelectionChanged, plan.ProbablyInDestination.GetValueOrDefault(item.RelativePath)));
        }

        ApplyFilter();
    }

    /// <summary>
    /// Shows the files the filter lets through. Hidden files keep their state; only shown files are copied or removed.
    /// </summary>
    private void ApplyFilter()
    {
        var filter = MediaFilter?.Filter ?? ImportMediaFilter.PhotosAndVideos;
        var failedFilter = CurrentFailedFilter;
        Files.Clear();
        foreach (var file in _allFiles.Where(f => filter.Matches(f.Item) && failedFilter.Matches(f)))
        {
            Files.Add(file);
        }

        OnFilesChanged();
        if (_plan is not null)
        {
            UpdateSummary(); // not before the source was read
        }
    }

    /// <summary>
    /// "120 files on Pixel 8 (2.1 GB) · 100 in the destination folder · 3 probably in the destination folder · 15 not
    /// copied · 2 failed", from the rows' states, whatever the list shows: a failed file is counted even when it is
    /// hidden or far down the list.
    /// </summary>
    private void UpdateSummary()
    {
        var onSource = _allFiles;
        var done = onSource.Count(f => f.IsDone);
        var probable = onSource.Where(f => f.IsProbable).ToList();
        var notCopied = onSource.Where(f => f.State == ImportFileState.NotCopied).ToList();
        var failed = onSource.Where(f => f.IsFailed).ToList();
        var removed = _removedFromSource;
        var media = MediaFilter?.Filter ?? ImportMediaFilter.PhotosAndVideos;
        var hiddenByKind = onSource.Count(f => !media.Matches(f.Item));
        var hiddenKind = media == ImportMediaFilter.VideosOnly ? "photos" : "videos";
        var hiddenByFailed = onSource.Count - hiddenByKind - Files.Count;
        var hiddenFailedKind = CurrentFailedFilter == ImportFailedFilter.FailedOnly ? "other files" : "failed";
        SummaryText = $"{onSource.Count:N0} files on the source ({Formatting.FileSize(onSource.Sum(f => f.Item.Size))}) · " +
                      $"{done:N0} in the destination folder · " +
                      (probable.Count > 0
                          ? $"{probable.Count:N0} probably in the destination folder ({Formatting.FileSize(probable.Sum(f => f.Item.Size))}) · "
                          : string.Empty) +
                      $"{notCopied.Count:N0} not copied ({Formatting.FileSize(notCopied.Sum(f => f.Item.Size))})" +
                      (failed.Count > 0 ? $" · {failed.Count:N0} failed ({Formatting.FileSize(failed.Sum(f => f.Item.Size))})" : string.Empty) +
                      (removed > 0 ? $" · {removed:N0} removed from the source" : string.Empty) +
                      (hiddenByKind > 0 ? $" · {hiddenByKind:N0} {hiddenKind} not shown (filter: {MediaFilter!.Label})" : string.Empty) +
                      (hiddenByFailed > 0 ? $" · {hiddenByFailed:N0} {hiddenFailedKind} not shown (filter: {FailedFilter!.Name})" : string.Empty);
        UpdateFailedFilters();
    }

    /// <summary>
    /// The failed files' filter: its counts, of the files of the kind shown (Photos only: the photos), so each option
    /// says how many it shows; and whether it is shown. With no failed file left (e.g. removed), it is hidden, so it
    /// goes back to All files: a list left on "Failed only" with no way to change it would hide everything.
    /// </summary>
    private void UpdateFailedFilters()
    {
        var media = MediaFilter?.Filter ?? ImportMediaFilter.PhotosAndVideos;
        var ofKind = _allFiles.Where(f => media.Matches(f.Item)).ToList();
        var failed = ofKind.Count(f => f.IsFailed);
        foreach (var option in FailedFilters)
        {
            option.Count(ofKind.Count, failed);
        }

        OnPropertyChanged(nameof(HasFailedFiles));
        if (!HasFailedFiles && CurrentFailedFilter != ImportFailedFilter.AllFiles)
        {
            SetFailedFilterKeepingSelection(ImportFailedFilter.AllFiles);
        }
    }

    /// <summary>Changes the failed files' filter without unticking anything (after a run, the failed files stay ticked).</summary>
    private void SetFailedFilterKeepingSelection(ImportFailedFilter filter)
    {
        _keepSelection = true;
        try
        {
            FailedFilter = FailedFilters.Single(f => f.Filter == filter);
        }
        finally
        {
            _keepSelection = false;
        }
    }

    private void OnFilesChanged()
    {
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(RemoveSelectedText));
        SelectInDestinationCommand.NotifyCanExecuteChanged();
        SelectNotCopiedCommand.NotifyCanExecuteChanged();
        SelectAllCommand.NotifyCanExecuteChanged();
        SelectNoneCommand.NotifyCanExecuteChanged();
        SelectSampleCommand.NotifyCanExecuteChanged();
        OnSelectionChanged(null);
    }

    private async Task<ImportPlan?> PlanAsync(CancellationToken cancellationToken)
    {
        ResetPlan();
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        SummaryText = string.Empty;
        FilesLeftText = string.Empty;
        CurrentFileText = string.Empty;
        IsProgressIndeterminate = true;
        StatusText = "Reading the list of photos and videos…";

        IImportSource? source = null;
        try
        {
            source = await OpenSourceAsync(cancellationToken);
            var step = ++_step;
            var found = new Progress<int>(n =>
            {
                if (step == _step)
                {
                    StatusText = $"Reading the list of photos and videos… {n:N0} found";
                }
            });
            ImportPlan plan;
            try
            {
                plan = await _importer.PlanAsync(source, DestinationFolder, found, cancellationToken);
            }
            finally
            {
                _step++;
            }

            _plan = plan;
            source = null; // owned by the plan now
            ShowFiles(plan);
            SourceNotice = ImportHints.SeemsToConvert(plan.Source, plan.Files) ? ImportHints.ConvertingIPhone : null;
            foreach (var interrupted in plan.Interrupted)
            {
                AddProblem($"The copy of {interrupted} was interrupted last time. The incomplete copy was removed; it is copied again.");
            }

            foreach (var unread in plan.DestinationProblems)
            {
                AddProblem(unread);
            }

            StatusText = plan.Problem is { } problem
                ? plan.ToCopy.Count > 0 && problem.StartsWith("Not enough free space", StringComparison.Ordinal)
                    ? $"{problem} Select fewer files, or choose another destination."
                    : problem
                : plan.Files.Count == 0
                    ? "There are no photos or videos on this source."
                    : plan.ToCopy.Count == 0
                        ? "Everything on this source is already in the destination folder."
                        : plan.ToCopy.All(i => plan.ProbablyInDestination.ContainsKey(i.RelativePath))
                            ? "Everything on this source is in the destination folder or probably is (same name and size in another folder). " +
                              "To compare their contents, select them and click Start copy; identical files are not saved twice."
                            : "Select the files to copy below, then click Start copy.";
            return plan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = "Canceled.";
            return null;
        }
        catch (Exception ex)
        {
            // Includes timeouts and cancellations the user did not ask for.
            StatusText = $"The source could not be read: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
        finally
        {
            source?.Dispose();
            IsProgressIndeterminate = false;
        }
    }

    private void ShowProgress(ImportProgress p)
    {
        ProgressValue = p.CopiedBytes;
        FilesLeftText = $"{p.FilesLeft:N0} of {p.TotalFiles:N0} files left · " +
                        $"{Formatting.FileSize(p.CopiedBytes)} of {Formatting.FileSize(p.TotalBytes)}" +
                        (p.BytesPerSecond > 0
                            ? $" · {Formatting.FileSize((long)p.BytesPerSecond)}/s · {Formatting.TimeLeft((p.TotalBytes - p.CopiedBytes) / p.BytesPerSecond)}"
                            : string.Empty) +
                        (p.FailedFiles > 0 ? $" · {p.FailedFiles:N0} failed" : string.Empty) +
                        (p.RemovedFiles > 0 ? $" · {p.RemovedFiles:N0} removed from the source" : string.Empty);
        CurrentFileText = p.CurrentFile ?? string.Empty;
    }

    /// <summary>A file's row after it was copied (or failed), and removed from the source when it was.</summary>
    private void ShowOutcome(ImportOutcome outcome)
    {
        if (_allFiles.FirstOrDefault(f => string.Equals(f.Item.RelativePath, outcome.Item.RelativePath, StringComparison.Ordinal)) is not { } row)
        {
            return;
        }

        if (outcome.RemovedFromSource)
        {
            RemoveRow(row); // gone from the phone: it leaves the list (the summary counts it)
            return;
        }

        row.State = outcome switch
        {
            { Status: ImportStatus.Copied } => ImportFileState.Copied,
            { Status: ImportStatus.AlreadyThere } => ImportFileState.InDestination,
            _ => ImportFileState.Failed,
        };
        row.FailReason = outcome.Reason;
        row.FoundAt = outcome.Status == ImportStatus.AlreadyThere ? outcome.DestinationPath : null;
        row.IsSelected = outcome.Status == ImportStatus.Failed; // failed files stay selected, to try again
    }

    /// <summary>A file removed from the source leaves the list; the summary counts it as removed.</summary>
    private void RemoveRow(ImportFileViewModel row)
    {
        row.IsSelected = false;
        if (_allFiles.Remove(row))
        {
            Files.Remove(row);
            _removedFromSource++;
            OnFilesChanged();
        }
    }

    /// <param name="removedFrom">The source files were removed from as they were copied; null when none were to be.</param>
    /// <param name="failureHint">What to do about files of this source that failed (e.g. an iPhone's photos kept only in iCloud).</param>
    private void ShowReport(ImportReport report, IImportSource? removedFrom = null, string? failureHint = null)
    {
        foreach (var outcome in report.Outcomes)
        {
            ShowOutcome(outcome);
        }

        // Files that failed now are shown, still ticked; when none are left failed, nothing is hidden for having
        // failed. Otherwise the list follows the filter, e.g. "Failed only" no longer shows the files copied now.
        // With All files the same files are shown, so the list is not rebuilt (it keeps its place and focus).
        if (CurrentFailedFilter != ImportFailedFilter.AllFiles && (report.FailedCount > 0 || !HasFailedFiles))
        {
            SetFailedFilterKeepingSelection(ImportFailedFilter.AllFiles);
        }
        else if (CurrentFailedFilter != ImportFailedFilter.AllFiles)
        {
            ApplyFilter();
        }

        UpdateSummary();
        OnSelectionChanged(null);

        foreach (var failed in report.Outcomes.Where(o => o.Status == ImportStatus.Failed))
        {
            AddProblem($"{failed.Item.RelativePath}: {failed.Reason}");
        }

        foreach (var kept in report.Outcomes.Where(o => o.RemoveProblem is not null))
        {
            AddProblem($"{kept.Item.RelativePath}: {kept.RemoveProblem}");
        }

        foreach (var problem in report.DestinationProblems)
        {
            AddProblem(problem);
        }

        var removed = removedFrom is null ? string.Empty
            : $", {report.RemovedCount:N0} " + (removedFrom is IRemovableImportSource { RemovesPermanently: false }
                ? "moved to the trash"
                : $"deleted from {removedFrom.DisplayName}");
        var notRemoved = report.Outcomes.Count(o => o.RemoveProblem is not null);
        var done = $"{report.CopiedCount:N0} copied" +
                   (report.AlreadyThereCount > 0 ? $", {report.AlreadyThereCount:N0} were already on the computer" : string.Empty) +
                   removed +
                   (notRemoved > 0 ? $", {notRemoved:N0} kept on the source (see Problems)" : string.Empty) +
                   (report.FailedCount > 0 ? $", {report.FailedCount:N0} failed" : string.Empty) + ".";
        var left = report.NotStarted + report.FailedCount;
        StatusText = report switch
        {
            { WasCanceled: true } => $"Import canceled: {done} {left:N0} file(s) left. Click Start copy to continue.",
            { StopReason: { } reason } => $"Import stopped: {done} {reason}",
            _ when report.FailedCount > 0 => $"Import finished: {done} Click Start copy to try the failed files again.",
            _ => $"Import finished: {done}",
        };

        // Only when the source still responded: after a stop, the phone was locked or disconnected instead.
        if (report.FailedCount > 0 && report.StopReason is null && failureHint is not null)
        {
            StatusText += " " + failureHint;
            AddProblem(failureHint);
        }

        // Failed files left out by "Without failed" are not forgotten: those Failed only would show (of the kind shown).
        var media = MediaFilter?.Filter ?? ImportMediaFilter.PhotosAndVideos;
        var leftOut = CurrentFailedFilter == ImportFailedFilter.WithoutFailed
            ? _allFiles.Count(f => f.IsFailed && media.Matches(f.Item))
            : 0;
        if (leftOut > 0)
        {
            StatusText += $" {leftOut:N0} failed file(s) were left out; choose Failed only to try them again.";
        }

        // Other files the destination has stay on the source; say how to free them, so nothing is removed unseen.
        var others = Files.Count(f => f.IsDone);
        var probable = Files.Count(f => f.IsProbable);
        if (removedFrom is not null && others + probable > 0)
        {
            StatusText += (others > 0 ? $" {others:N0} other file(s) on the source are already in the destination folder" : string.Empty) +
                          (others > 0 && probable > 0 ? " and" : string.Empty) +
                          (probable > 0 ? $" {probable:N0} other file(s) probably are (same name and size)" : string.Empty) +
                          "; to remove them too, click Select in destination, then Remove selected.";
        }

        CurrentFileText = string.Empty;
    }

    private void AddProblem(string problem)
    {
        Problems.Add(problem);
        OnPropertyChanged(nameof(HasProblems));
    }

    private void ResetPlan()
    {
        _plan?.Source.Dispose();
        _plan = null;
        _lastReport = null;
        IsConfirmingRemoveSelected = false;
        IsConfirmingCopy = false;
        SourceNotice = null;
        _allFiles.Clear();
        if (MediaFilter != MediaFilters[0])
        {
            MediaFilter = MediaFilters[0]; // every Check starts with all files shown
        }

        if (FailedFilter != FailedFilters[0])
        {
            FailedFilter = FailedFilters[0];
        }

        UpdateFailedFilters(); // no file has failed in a new list

        if (Files.Count > 0)
        {
            Files.Clear();
            OnFilesChanged();
        }
    }

    private async Task<IImportSource> OpenSourceAsync(CancellationToken cancellationToken) =>
        SelectedSource!.Phone is { } phone
            ? await _phones.OpenAsync(phone, cancellationToken)
            : new FolderImportSource(SelectedSource.Folder!, _trash);

    // ---- Removing copied files from the source -------------------------------------------

    /// <summary>Removes the files of <paramref name="plan"/>, with progress; returns what happened.</summary>
    private async Task<string> RunRemovalAsync(RemovalPlan plan, CancellationToken cancellationToken)
    {
        IsProgressIndeterminate = false;
        ProgressMaximum = Math.Max(1, plan.ToRemove.Count);
        ProgressValue = 0;
        StatusText = plan.Source.RemovesPermanently
            ? $"Deleting the copied files from {plan.Source.DisplayName}…"
            : "Moving the copied files to the trash…";
        var step = ++_step;
        var progress = new Progress<int>(n =>
        {
            if (step == _step)
            {
                ProgressValue = n;
                FilesLeftText = $"{n:N0} of {plan.ToRemove.Count:N0} removed";
            }
        });
        RemovalReport report;
        try
        {
            report = await _remover.RunAsync(plan, progress, cancellationToken);
        }
        finally
        {
            _step++;
            FilesLeftText = string.Empty;
        }

        foreach (var problem in report.Problems)
        {
            AddProblem(problem);
        }

        var removedPaths = report.RemovedPaths.ToHashSet(StringComparer.Ordinal);
        foreach (var row in _allFiles.Where(f => removedPaths.Contains(f.Item.RelativePath)).ToList())
        {
            RemoveRow(row);
        }

        UpdateSummary();
        OnSelectionChanged(null);
        var where = plan.Source.RemovesPermanently ? $"deleted from {plan.Source.DisplayName}" : "moved to the trash";
        var done = $"{report.Removed:N0} file(s) {where}" +
                   (report.Problems.Count > 0 ? $"; {report.Problems.Count:N0} kept (see Problems)" : string.Empty) + ".";
        return report switch
        {
            { WasCanceled: true } => $"Canceled: {done}",
            { StopReason: { } reason } => $"Stopped: {done} {reason}",
            _ => done,
        };
    }

    /// <summary>Start copy removes each selected file from the source as soon as its copy is verified; remembered.</summary>
    [ObservableProperty]
    public partial bool RemoveAfterCopy { get; set; }

    partial void OnRemoveAfterCopyChanged(bool value)
    {
        _settings.SetSetting(RemoveAfterCopySetting, value ? "true" : "false");
    }

    /// <summary>Asking in the dialog before a copy that removes files from the source afterwards.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunDialogVisible))]
    public partial bool IsConfirmingCopy { get; private set; }

    [ObservableProperty]
    public partial string CopyConfirmationText { get; private set; } = string.Empty;

    [RelayCommand]
    private async Task ConfirmCopyAsync()
    {
        _copyConfirmed = true;
        try
        {
            await StartCommand.ExecuteAsync(null);
        }
        finally
        {
            _copyConfirmed = false;
        }
    }

    [RelayCommand]
    private void CancelCopy()
    {
        IsConfirmingCopy = false;
        StatusText = "Nothing was copied or removed.";
    }

    public void Dispose() => ResetPlan();
}
