using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoSift.Core.Deletion;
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
    private readonly ImportJournal _journal;
    private readonly IPhoneProvider _phones;
    private readonly IFolderPicker _folderPicker;
    private ImportPlan? _plan;
    private readonly CopiedFilesRemover _remover;
    private readonly ITrashService? _trash;
    private RemovalPlan? _removal;
    private bool _copyConfirmed;

    // Progress callbacks are posted to the UI thread and can arrive after a step finished; they are
    // ignored then, so they cannot overwrite the final status.
    private int _step;

    // Set while many files are selected at once, so the counts are updated once at the end.
    private bool _bulkSelecting;

    /// <param name="trash">Where files removed from folder sources go; without it, only phones can have copied files removed.</param>
    public ImportViewModel(
        PhotoImporter importer, ImportJournal journal, IPhoneProvider phones, IFolderPicker folderPicker,
        CopiedFilesRemover? remover = null, ITrashService? trash = null)
    {
        _remover = remover ?? new CopiedFilesRemover(journal);
        _trash = trash;
        _importer = importer;
        _journal = journal;
        _phones = phones;
        _folderPicker = folderPicker;
        SampleKind = SampleKinds[0];
        RemoveAfterCopy = journal.GetSetting(RemoveAfterCopySetting) == "true";
        DestinationFolder = journal.GetSetting(DestinationSetting)
                            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.Create);
    }

    public ImportJournal Journal => _journal;

    public ObservableCollection<ImportSourceOption> Sources { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    /// <summary>The new files found by Check, newest first; only the selected ones are copied.</summary>
    public ObservableCollection<ImportFileViewModel> Files { get; } = [];

    public bool HasFiles => Files.Count > 0;

    public int SelectedCount => Files.Count(f => f.IsSelected);

    public string SelectionText => $"{SelectedCount:N0} of {Files.Count:N0} new files selected " +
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
        nameof(SelectSampleCommand), nameof(FindCopiedCommand), nameof(RemoveCopiedCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsCopying { get; private set; }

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
            _journal.SetSetting(DestinationSetting, folder);
        }
    }

    partial void OnSelectedSourceChanged(ImportSourceOption? value)
    {
        ResetPlan();
        ResetRemoval();
    }

    partial void OnDestinationFolderChanged(string value) => ResetPlan();

    // ---- Check and copy -------------------------------------------------------------------

    /// <summary>Reads the phone and shows how many files are new, without copying anything.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanStart))]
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
        // Removing from the source afterwards is asked for on every Start copy.
        if (RemoveAfterCopy && !_copyConfirmed)
        {
            var name = SelectedSource!.Phone?.Name ?? SelectedSource.Label;
            CopyConfirmationText = SelectedSource.Phone is not null
                ? $"After copying, the files on {name} whose copies on this computer are verified are deleted from the phone, " +
                  "including files copied earlier. Files deleted from a phone cannot be restored. Continue?"
                : $"After copying, the files in {SelectedSource.Folder} whose copies on this computer are verified are moved to the trash, " +
                  "including files copied earlier. Continue?";
            IsConfirmingCopy = true;
            StatusText = "Nothing is copied or removed until you click Copy and remove.";
            return;
        }

        _copyConfirmed = false;
        IsConfirmingCopy = false;
        IsBusy = true;
        var started = false;
        try
        {
            var checkedPlan = _plan ?? await PlanAsync(cancellationToken);
            if (checkedPlan is null)
            {
                return;
            }

            if (checkedPlan.ToCopy.Count == 0)
            {
                StatusText = checkedPlan.Problem ?? "Everything on this source is already imported.";
                if (checkedPlan.Problem is null && RemoveAfterCopy)
                {
                    started = true;
                    await RemoveCopiedAfterCopyAsync(checkedPlan.Source, StatusText, cancellationToken);
                }

                return;
            }

            var selected = Files.Where(f => f.IsSelected).Select(f => f.Item).ToList();
            if (selected.Count == 0)
            {
                StatusText = "Select the files to copy.";
                return;
            }

            // Fewer files may fit where all did not, so the destination is checked again.
            var plan = selected.Count == checkedPlan.ToCopy.Count ? checkedPlan : _importer.Narrow(checkedPlan, selected);
            if (plan.Problem is { } problem)
            {
                StatusText = problem;
                return;
            }

            started = true;
            IsCopying = true;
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

            ImportReport report;
            try
            {
                report = await _importer.RunAsync(plan, progress, cancellationToken);
            }
            finally
            {
                _step++;
            }

            ShowReport(report);
            if (RemoveAfterCopy && !report.WasCanceled && report.StopReason is null)
            {
                // Also after failed files: only files with verified copies are removed.
                await RemoveCopiedAfterCopyAsync(plan.Source, StatusText, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"The import failed: {ex.Message}";
        }
        finally
        {
            // After a copy, the next Start plans again, so it continues with whatever is left. Before
            // one (e.g. not enough space for the selection), the list and selection stay to be changed.
            if (started || _plan?.ToCopy.Count == 0)
            {
                ResetPlan();
            }

            IsCopying = false;
            IsBusy = false;
        }
    }

    private bool CanStart() => SelectedSource is not null && !string.IsNullOrEmpty(DestinationFolder) && !IsBusy &&
                               (Files.Count == 0 || SelectedCount > 0);

    // ---- Choosing files ------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectAll() => Select(_ => true);

    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectNone() => Select(_ => false);

    /// <summary>Selects <see cref="SamplePercent"/> % of the files (newest, or spread over time), and nothing else.</summary>
    [RelayCommand(CanExecute = nameof(CanSelect))]
    private void SelectSample()
    {
        var sample = ImportSelection.Sample(Files.Select(f => f.Item).ToList(), SamplePercent, SampleKind.Kind)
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
    }

    private void ShowFiles(IReadOnlyList<ImportItem> items)
    {
        Files.Clear();
        foreach (var item in items.OrderByDescending(i => i.ModifiedUtc ?? DateTime.MinValue).ThenBy(i => i.RelativePath, StringComparer.Ordinal))
        {
            Files.Add(new ImportFileViewModel(item, OnSelectionChanged));
        }

        OnFilesChanged();
    }

    private void OnFilesChanged()
    {
        OnPropertyChanged(nameof(HasFiles));
        SelectAllCommand.NotifyCanExecuteChanged();
        SelectNoneCommand.NotifyCanExecuteChanged();
        SelectSampleCommand.NotifyCanExecuteChanged();
        OnSelectionChanged(null);
    }

    private async Task<ImportPlan?> PlanAsync(CancellationToken cancellationToken)
    {
        ResetPlan();
        ResetRemoval();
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
            ShowFiles(plan.ToCopy);

            SummaryText = $"{plan.ToCopy.Count:N0} new files ({Formatting.FileSize(plan.BytesToCopy)}) · " +
                          $"{plan.AlreadyImported:N0} already imported";
            foreach (var interrupted in plan.Interrupted)
            {
                AddProblem($"The copy of {interrupted} was interrupted last time. The incomplete copy was removed; it is copied again.");
            }

            StatusText = plan.Problem is { } problem
                ? plan.ToCopy.Count > 0 && problem.StartsWith("Not enough free space", StringComparison.Ordinal)
                    ? $"{problem} Select fewer files, or choose another destination."
                    : problem
                : plan.ToCopy.Count == 0
                    ? "Everything on this source is already imported."
                    : "Choose the files to copy below, then click Start copy. All new files are selected at first.";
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
                        (p.FailedFiles > 0 ? $" · {p.FailedFiles:N0} failed" : string.Empty);
        CurrentFileText = p.CurrentFile ?? string.Empty;
    }

    private void ShowReport(ImportReport report)
    {
        foreach (var failed in report.Outcomes.Where(o => o.Status == ImportStatus.Failed))
        {
            AddProblem($"{failed.Item.RelativePath}: {failed.Reason}");
        }

        var done = $"{report.CopiedCount:N0} copied" +
                   (report.AlreadyThereCount > 0 ? $", {report.AlreadyThereCount:N0} were already on the computer" : string.Empty) +
                   (report.FailedCount > 0 ? $", {report.FailedCount:N0} failed" : string.Empty) + ".";
        var left = report.NotStarted + report.FailedCount;
        StatusText = report switch
        {
            { WasCanceled: true } => $"Import canceled: {done} {left:N0} file(s) left. Click Start copy to continue.",
            { StopReason: { } reason } => $"Import stopped: {done} {reason}",
            _ when report.FailedCount > 0 => $"Import finished: {done} Click Start copy to try the failed files again.",
            _ => $"Import finished: {done}",
        };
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

    /// <summary>Asking whether to remove the copied files; see <see cref="RemovalConfirmationText"/>.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingRemoval { get; private set; }

    [ObservableProperty]
    public partial string RemovalConfirmationText { get; private set; } = string.Empty;

    /// <summary>Finds the files on the source whose copies on this computer are verified, without removing anything.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanFindCopied))]
    private async Task FindCopiedAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        try
        {
            await PlanRemovalAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Finds the copied files (unless just found) and asks before removing them.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanFindCopied))]
    private async Task RemoveCopiedAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        try
        {
            var plan = _removal ?? await PlanRemovalAsync(cancellationToken);
            if (plan is null || plan.ToRemove.Count == 0)
            {
                return;
            }

            var files = $"{plan.ToRemove.Count:N0} file(s) ({Formatting.FileSize(plan.BytesToRemove)})";
            RemovalConfirmationText = plan.Source.RemovesPermanently
                ? $"Permanently delete {files} from {plan.Source.DisplayName}? Their copies on this computer were checked. " +
                  "Files deleted from a phone cannot be restored."
                : $"Move {files} from {plan.Source.DisplayName} to the trash? Their copies on this computer were checked.";
            IsConfirmingRemoval = true;
            StatusText = "Nothing is removed until you click Remove.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanFindCopied() => SelectedSource is not null && !IsBusy;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ConfirmRemovalAsync(CancellationToken cancellationToken)
    {
        if (_removal is not { } plan)
        {
            IsConfirmingRemoval = false;
            return;
        }

        IsConfirmingRemoval = false;
        IsBusy = true;
        IsCopying = true;
        try
        {
            StatusText = await RunRemovalAsync(plan, cancellationToken);
        }
        catch (Exception ex)
        {
            StatusText = $"Removing the copied files failed: {ex.Message}";
        }
        finally
        {
            ResetRemoval();
            IsCopying = false;
            IsBusy = false;
        }
    }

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

    /// <summary>After a copy with "Remove from source after copying": removes every file whose copy is verified.</summary>
    private async Task RemoveCopiedAfterCopyAsync(IImportSource source, string copyResult, CancellationToken cancellationToken)
    {
        if (source is not IRemovableImportSource removable || removable.RemoveUnavailableReason is { } unavailable)
        {
            StatusText = $"{copyResult} The files were not removed: " +
                         ((source as IRemovableImportSource)?.RemoveUnavailableReason ?? "files cannot be removed from this source.");
            return;
        }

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
                plan = await _remover.PlanAsync(removable, status, cancellationToken);
            }
            finally
            {
                _step++;
                IsProgressIndeterminate = false;
            }

            foreach (var reason in plan.Kept)
            {
                AddProblem(reason);
            }

            var removed = plan.ToRemove.Count == 0
                ? "No copied files to remove."
                : await RunRemovalAsync(plan, cancellationToken);
            StatusText = $"{copyResult} {removed}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = $"{copyResult} Removing the copied files was canceled.";
        }
        catch (Exception ex)
        {
            StatusText = $"{copyResult} Removing the copied files failed: {ex.Message}";
        }
    }

    /// <summary>After copying, remove the files whose copies are verified from the source; remembered.</summary>
    [ObservableProperty]
    public partial bool RemoveAfterCopy { get; set; }

    partial void OnRemoveAfterCopyChanged(bool value) => _journal.SetSetting(RemoveAfterCopySetting, value ? "true" : "false");

    /// <summary>Asking before a copy that removes files from the source afterwards.</summary>
    [ObservableProperty]
    public partial bool IsConfirmingCopy { get; private set; }

    [ObservableProperty]
    public partial string CopyConfirmationText { get; private set; } = string.Empty;

    [RelayCommand]
    private async Task ConfirmCopyAsync()
    {
        IsConfirmingCopy = false;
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

    [RelayCommand]
    private void CancelRemoval()
    {
        IsConfirmingRemoval = false;
        StatusText = "Nothing was removed.";
    }

    private async Task<RemovalPlan?> PlanRemovalAsync(CancellationToken cancellationToken)
    {
        ResetPlan();
        ResetRemoval();
        Problems.Clear();
        OnPropertyChanged(nameof(HasProblems));
        SummaryText = string.Empty;
        FilesLeftText = string.Empty;
        CurrentFileText = string.Empty;
        IsProgressIndeterminate = true;
        StatusText = "Reading the list of photos and videos…";
        IImportSource? source = null;
        var step = ++_step;
        try
        {
            source = await OpenSourceAsync(cancellationToken);
            if (source is not IRemovableImportSource removable || removable.RemoveUnavailableReason is not null)
            {
                StatusText = (source as IRemovableImportSource)?.RemoveUnavailableReason ?? "Files cannot be removed from this source.";
                return null;
            }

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
                plan = await _remover.PlanAsync(removable, status, cancellationToken);
            }
            finally
            {
                _step++;
            }

            _removal = plan;
            source = null; // owned by the plan now
            foreach (var reason in plan.Kept)
            {
                AddProblem(reason);
            }

            SummaryText = $"{plan.ToRemove.Count:N0} copied files can be removed ({Formatting.FileSize(plan.BytesToRemove)}) · " +
                          $"{plan.NotImported:N0} not imported yet" +
                          (plan.Kept.Count > 0 ? $" · {plan.Kept.Count:N0} kept (see Problems)" : string.Empty);
            StatusText = plan.ToRemove.Count == 0
                ? "No copied files to remove."
                : plan.Source.RemovesPermanently
                    ? "Click \"Remove copied files…\" to delete these files from the phone. You are asked first."
                    : "Click \"Remove copied files…\" to move these files to the trash. You are asked first.";
            return plan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = "Canceled.";
            return null;
        }
        catch (Exception ex)
        {
            StatusText = $"The source could not be read: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
        finally
        {
            source?.Dispose();
            IsProgressIndeterminate = false;
        }
    }

    private void ResetRemoval()
    {
        IsConfirmingRemoval = false;
        _removal?.Source.Dispose();
        _removal = null;
    }

    public void Dispose()
    {
        ResetPlan();
        ResetRemoval();
    }
}
