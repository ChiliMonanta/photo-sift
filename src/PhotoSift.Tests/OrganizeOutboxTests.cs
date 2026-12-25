using System.Collections.Concurrent;
using System.Security.Cryptography;
using PhotoSift.Core;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Organize;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

/// <summary>
/// Organize with a Google Drive folder in the tree and an Outbox: photos dropped on a Drive folder are placed there
/// (not uploaded), leave the Inbox, show as placeholders, and are uploaded after a review. Drive is a fake; the
/// photos are generated in a temp folder, and the trash is a fake.
/// </summary>
public sealed class OrganizeOutboxTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeDriveSession _session;
    private readonly Settings _settings = new();
    private readonly FakeTrashService _trash = new();
    private readonly Picker _picker = new();
    private readonly UploadJournal _journal;
    private readonly string _photosId;
    private readonly string _summerId;

    public OrganizeOutboxTests()
    {
        _session = new FakeDriveSession(_api);
        _journal = new UploadJournal(_temp.PathOf("upload.db"));

        // On this computer: Photos/{root.jpg, 2024/Summer/{beach.jpg, new.jpg}}, and an Inbox.
        _temp.WriteImage("Photos/root.jpg", seed: 1);
        _temp.WriteImage("Photos/2024/Summer/beach.jpg", seed: 2);
        _temp.WriteImage("Photos/2024/Summer/new.jpg", seed: 3);
        _temp.WriteBytes("Inbox/Camera/same-as-beach.jpg", File.ReadAllBytes(_temp.PathOf("Photos/2024/Summer/beach.jpg")));
        _temp.WriteImage("Inbox/Camera/fresh.jpg", seed: 4);

        // In Drive: My Drive/Photos/{root.jpg, 2024/Summer/beach.jpg}.
        _photosId = _api.AddFolder("Photos");
        _api.AddFile("root.jpg", _photosId, Md5Of("Photos/root.jpg"));
        var y2024 = _api.AddFolder("2024", _photosId);
        _summerId = _api.AddFolder("Summer", y2024);
        _api.AddFile("beach.jpg", _summerId, Md5Of("Photos/2024/Summer/beach.jpg"));
    }

    public void Dispose()
    {
        _journal.Dispose();
        _temp.Dispose();
    }

    private string Md5Of(string relative) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(_temp.PathOf(relative))));

    private string Fresh => _temp.PathOf("Inbox/Camera/fresh.jpg");

    // Links opened in the web browser.
    private readonly List<Uri> _openedLinks = [];

    /// <summary>The upload's request size; small, so a test photo takes a few requests and can be paused halfway.</summary>
    private const int Chunk = 256 * 1024;

    private async Task<SortViewModel> OpenAsync(bool choose = true)
    {
        _settings.Values["sort.library"] = _temp.PathOf("Photos");
        var choice = new DriveFolderChoice(_api.Account.PermissionId, _photosId, "My Drive/Photos");
        var vm = new SortViewModel(new PhotoSorter(_trash), _picker, new ThumbnailLoader(), _settings,
            openLink: link =>
            {
                _openedLinks.Add(link);
                return Task.FromResult(true);
            },
            inboxFolder: () => _temp.PathOf("Inbox"),
            drive: new OrganizeDrive(_session, new Md5FileHasher(), _ => Task.FromResult<DriveFolderChoice?>(choice),
                new GoogleDriveStorageTarget(_session, new DriveUploader(_journal, chunkSize: Chunk), () => _temp.PathOf("Photos"), TimeSpan.Zero)));
        await vm.InitializeAsync();
        await vm.PhotosTask;
        await vm.DriveTask;
        if (choose)
        {
            await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
            await vm.DriveTask;
            await vm.PhotosTask;
        }

        return vm;
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel DriveFolder(SortViewModel vm, string name) =>
        vm.Folders.SelectMany(Walk).Single(f => f.IsDrive && f.Name == name);

    private static SortFolderViewModel DriveRoot(SortViewModel vm) => vm.Folders.Single(f => f.IsDrive);

    private static SortFolderViewModel DriveFolderAt(SortViewModel vm, string relative) =>
        vm.Folders.SelectMany(Walk).Single(f => f.IsDrive && f.DriveRelative == relative);

    private static SortFolderViewModel LocalFolder(SortViewModel vm, string name) =>
        vm.Folders.SelectMany(Walk).Single(f => !f.IsDrive && !f.IsSpecial && f.Name == name);

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        await vm.PhotosTask;
    }

    /// <summary>Opens the Inbox and drops fresh.jpg on a Drive folder.</summary>
    private async Task PlaceFreshAsync(SortViewModel vm, string driveFolder)
    {
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(DriveFolder(vm, driveFolder), [vm.Photos.Single(p => p.Path == Fresh)]);
    }

    // ---- The Drive folder in the tree ------------------------------------------------------

    [UiFact]
    public async Task The_Drive_folder_is_shown_in_the_tree_with_its_folders_and_photos()
    {
        var vm = await OpenAsync();

        Assert.Equal(["Inbox", "Outbox", "Photos", "Photos (Google Drive)"], vm.Folders.Select(f => f.Name));
        var summer = DriveFolderAt(vm, "2024/Summer");
        Assert.Equal("2024", summer.Parent!.Name);
        Assert.False(summer.IsPlanned);

        await SelectAsync(vm, summer);
        Assert.Equal(1, summer.PhotoCount);

        var beach = Assert.Single(vm.Photos);
        Assert.True(beach.IsDriveOnly);
        beach.IsSelected = true;
        Assert.False(beach.IsSelected); // read-only here
    }

    [UiFact]
    public async Task While_the_Drive_folder_is_read_it_is_shown_with_the_folders_found_so_far()
    {
        var vm = await OpenAsync(choose: false);
        var hold = new TaskCompletionSource();
        _api.DuringListing = id => id == _summerId ? hold.Task : Task.CompletedTask;

        var choosing = vm.ChangeDriveFolderCommand.ExecuteAsync(null);
        for (var i = 0; i < 500 && !vm.Folders.SelectMany(Walk).Any(f => f.IsDrive && f.DriveRelative == "2024"); i++)
        {
            await Task.Delay(10);
        }

        // Summer's folders are still being read: the Drive folder is there, reading, with 2024 already in it.
        var root = DriveRoot(vm);
        Assert.True(root.IsReading);
        Assert.True(vm.IsReadingDrive);
        Assert.Equal("2024", DriveFolderAt(vm, "2024").Name);
        Assert.Contains("folder(s) so far", vm.DriveStatusText);

        // Something else updates the tree meanwhile: the reading goes on (it is not started again).
        var update = vm.UpdateDriveStatusAsync();
        Assert.False(update.IsCompleted);
        Assert.True(DriveRoot(vm).IsReading);

        hold.SetResult();
        await choosing;
        await vm.DriveTask;

        Assert.False(DriveRoot(vm).IsReading);
        Assert.False(vm.IsReadingDrive);
        Assert.Equal("2024", DriveFolderAt(vm, "2024/Summer").Parent!.Name);
        Assert.Empty(vm.DriveStatusText); // read: the line goes, so it takes no room
    }

    [UiFact]
    public async Task A_Drive_folder_that_cannot_be_read_to_the_end_is_not_shown_half()
    {
        var vm = await OpenAsync(choose: false);
        _api.FailListingFor.Add(_summerId);

        await vm.ChangeDriveFolderCommand.ExecuteAsync(null);
        await vm.DriveTask;

        Assert.DoesNotContain(vm.Folders, f => f.IsDrive);
        Assert.StartsWith("The Google Drive folder could not be read", vm.DriveStatusText);
    }

    [UiFact]
    public async Task A_photo_or_video_only_in_Drive_opens_on_its_Drive_page_in_the_web_browser()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, DriveFolderAt(vm, "2024/Summer"));
        var beach = Assert.Single(vm.Photos);

        await vm.OpenPhotoAsync(beach); // double-click

        Assert.True(DriveLocations.TryParse(beach.Path, out _, out _, out var id));
        var link = Assert.Single(_openedLinks);
        Assert.Equal($"https://drive.google.com/file/d/{id}/view?authuser=user%40example.com", link.AbsoluteUri);
        Assert.StartsWith("Opened \"beach.jpg\" in Google Drive", vm.StatusText);
    }

    [UiFact]
    public async Task Without_a_Drive_folder_there_is_no_Drive_part_but_the_Outbox_queues_moves()
    {
        var vm = await OpenAsync(choose: false);

        Assert.DoesNotContain(vm.Folders, f => f.IsDrive);
        Assert.Contains(vm.Folders, f => f.IsOutbox);
        Assert.True(vm.HasOutbox);
    }

    [UiFact]
    public async Task Inbox_photos_are_not_compared_with_Drive_and_a_Drive_folders_photos_are_read_when_it_is_opened()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);

        // same-as-beach.jpg is in Drive too, but Organize does not look: Find duplicates is for that.
        Assert.All(vm.Photos, p => Assert.False(p.HasStatus));
        Assert.Equal(0, _api.FileListings); // only folders were read
        var summer = DriveFolderAt(vm, "2024/Summer");
        Assert.Equal(0, summer.PhotoCount); // not known before it is opened

        await SelectAsync(vm, summer);

        Assert.Equal("beach.jpg", Assert.Single(vm.Photos).FileName);
        Assert.Equal(1, summer.PhotoCount);
        Assert.Equal(1, _api.FileListings);

        await SelectAsync(vm, vm.Inbox!);
        await SelectAsync(vm, summer);
        Assert.Equal(2, _api.FileListings); // read from Drive again each time it is opened
    }

    // ---- Placing photos ----------------------------------------------------------------------

    [UiFact]
    public async Task A_photo_dropped_on_a_Drive_folder_leaves_the_Inbox_and_waits_there_as_a_placeholder()
    {
        var vm = await OpenAsync();

        await PlaceFreshAsync(vm, "Summer");

        Assert.DoesNotContain(vm.Photos, p => p.Path == Fresh); // sorted: no longer in the Inbox
        Assert.Equal(1, vm.Inbox!.PhotoCount);
        Assert.Equal(1, vm.OutboxFolder!.PhotoCount);
        var summer = DriveFolder(vm, "Summer");
        Assert.Equal("↑ 1", summer.DriveBadge);
        Assert.Equal(1, summer.PhotoCount); // the one waiting; Drive's are counted once the folder is opened
        Assert.True(File.Exists(Fresh)); // nothing moves on this computer
        Assert.Empty(_api.StartedUploads); // nothing is uploaded
        Assert.StartsWith("Run queue: upload 1 (", vm.UploadButtonText);

        await SelectAsync(vm, summer);

        Assert.Equal(2, summer.PhotoCount);
        var placeholder = vm.Photos.Single(p => p.Path == Fresh);
        Assert.True(placeholder.IsPlaceholder);
        Assert.Equal("↑ Not uploaded", placeholder.StatusMark);
        Assert.False(vm.DeletePhotosCommand.CanExecute(null)); // a placeholder is taken out with Back to Inbox
    }

    [UiFact]
    public async Task Placed_photos_are_remembered()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");

        var again = await OpenAsync();

        Assert.Equal(1, again.Inbox!.PhotoCount);
        Assert.Equal(1, again.OutboxFolder!.PhotoCount);
        Assert.Equal(1, DriveFolder(again, "Summer").WaitingCount);
    }

    [UiFact]
    public async Task Back_to_Inbox_takes_a_placed_photo_out()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await SelectAsync(vm, DriveFolder(vm, "Summer"));
        vm.Photos.Single(p => p.Path == Fresh).IsSelected = true;

        await vm.BackToInboxCommand.ExecuteAsync(null);

        Assert.Equal(0, vm.OutboxFolder!.PhotoCount);
        Assert.Equal(2, vm.Inbox!.PhotoCount);
        Assert.DoesNotContain(vm.Photos, p => p.Path == Fresh);
    }

    [UiFact]
    public async Task A_queued_photo_can_be_queued_for_another_folder_in_Drive_or_on_this_computer()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await SelectAsync(vm, DriveFolder(vm, "Summer"));

        await vm.DropAsync(DriveFolder(vm, "2024"), [vm.Photos.Single(p => p.Path == Fresh)]);

        Assert.Equal(0, DriveFolder(vm, "Summer").WaitingCount);
        Assert.Equal(1, DriveFolder(vm, "2024").WaitingCount);

        await SelectAsync(vm, DriveFolder(vm, "2024"));
        Assert.True(vm.CanDropOn(LocalFolder(vm, "2024")));
        await vm.DropAsync(LocalFolder(vm, "2024"), [vm.Photos.Single(p => p.Path == Fresh)]);

        Assert.Equal(0, DriveFolder(vm, "2024").WaitingCount); // sorted once: now it goes to the folder on this computer
        Assert.Equal("→ 1", LocalFolder(vm, "2024").DriveBadge);
        Assert.True(File.Exists(Fresh)); // nothing moved yet
    }

    [UiFact]
    public async Task Closed_folders_show_the_photos_queued_further_down_the_tree()
    {
        var vm = await OpenAsync();
        var photos = vm.Folders.Single(f => !f.IsDrive && !f.IsSpecial);
        await SelectAsync(vm, vm.Inbox!);

        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);

        // Photos/2024/Summer gets "→ 1"; every folder above it counts it as inside.
        Assert.Equal("→ 1", LocalFolder(vm, "Summer").DriveBadge);
        Assert.False(LocalFolder(vm, "Summer").HasInsideBadge);
        var y2024 = LocalFolder(vm, "2024");
        Assert.Null(y2024.DriveBadge);
        Assert.Equal(1, y2024.InsideWaitingCount);
        Assert.Equal(1, photos.InsideWaitingCount);
        photos.IsExpanded = false;
        y2024.IsExpanded = false;
        Assert.True(photos.HasInsideBadge);
        Assert.Equal("→ 1 inside", y2024.InsideBadge);
        Assert.Contains("inside 2024", y2024.InsideToolTip);

        // Opened, a folder leaves it to the folders inside it.
        y2024.IsExpanded = true;
        Assert.False(y2024.HasInsideBadge);
        Assert.True(photos.HasInsideBadge);

        // Queued for Drive instead: the local folders have nothing inside any more, the Drive folders above Summer do.
        await SelectAsync(vm, LocalFolder(vm, "Summer"));
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        Assert.Equal(0, photos.InsideWaitingCount);
        Assert.False(photos.HasInsideBadge);
        var drive = DriveRoot(vm);
        drive.IsExpanded = false;
        Assert.Equal("↑ 1 inside", drive.InsideBadge);
        Assert.True(drive.HasInsideBadge);
        Assert.Equal(1, DriveFolder(vm, "2024").InsideWaitingCount);
        Assert.Equal(0, DriveFolder(vm, "Summer").InsideWaitingCount);

        // Started again with photos in the Outbox (a move and an upload): the closed folders show them at once.
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == _temp.PathOf("Inbox/Camera/same-as-beach.jpg"))]);
        var again = await OpenAsync();
        Assert.Equal("→ 1", LocalFolder(again, "Summer").DriveBadge);
        Assert.Equal(1, again.Folders.Single(f => !f.IsDrive && !f.IsSpecial).InsideWaitingCount);
        Assert.Equal(1, LocalFolder(again, "2024").InsideWaitingCount);
        Assert.Equal(1, DriveRoot(again).InsideWaitingCount);
        Assert.Equal(1, DriveFolder(again, "2024").InsideWaitingCount);

        // Taken out of the Outbox: nothing waits in Drive any more; the move to Photos/2024/Summer still does.
        await SelectAsync(vm, DriveFolder(vm, "Summer"));
        vm.Photos.Single(p => p.Path == Fresh).IsSelected = true;
        await vm.BackToInboxCommand.ExecuteAsync(null);
        Assert.Equal(0, DriveRoot(vm).InsideWaitingCount);
        Assert.False(DriveRoot(vm).HasInsideBadge);
        Assert.Equal(1, photos.InsideWaitingCount);
    }

    [UiFact]
    public async Task One_run_moves_the_queued_photos_and_uploads_the_others()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        Assert.Equal(0, vm.Inbox!.PhotoCount);
        Assert.StartsWith("Run queue: move 1, upload 1 (", vm.UploadButtonText);

        await SelectAsync(vm, LocalFolder(vm, "Summer"));
        var placeholder = vm.Photos.Single(p => p.FileName == "same-as-beach.jpg");
        Assert.Equal("→ Waiting to move", placeholder.StatusMark);
        Assert.False(vm.DeletePhotosCommand.CanExecute(null) && placeholder.IsSelected);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("Move to Photos/2024/Summer (this computer) · 1 photo(s)"));
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("Upload to 2024 / Summer (Google Drive) · 1 photo(s)"));
        Assert.Matches(@"^Move 1 photo\(s\) on this computer, and upload 1 \(\d+ KB\) to My Drive/Photos\?$", vm.ReviewTitle);
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("1 photo(s) are moved into their folders on this computer."));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("Up to 1 uploaded photo(s) then go to the trash on this computer"));
        Assert.True(File.Exists(_temp.PathOf("Inbox/Camera/same-as-beach.jpg"))); // nothing before Run

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/same-as-beach.jpg")));
        Assert.False(File.Exists(_temp.PathOf("Inbox/Camera/same-as-beach.jpg")));
        Assert.Equal(_summerId, _api.Find("fresh.jpg")!.Parents.Single());
        Assert.False(File.Exists(Fresh)); // uploaded: moved to the trash on this computer
        Assert.Contains(Fresh, _trash.Trashed);
        Assert.StartsWith("Moved 1 photo(s) into their folders. Uploaded 1 photo(s)", vm.StatusText);
        Assert.Equal("The queue is empty", vm.UploadButtonText);
    }

    [UiFact]
    public async Task Queued_photos_show_a_notice_until_the_queue_runs()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        Assert.False(vm.HasQueued);

        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        Assert.True(vm.HasQueued);
        Assert.Equal("1 photo is sorted but not moved yet. Nothing happens until you run the queue.", vm.QueueNotice);

        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        Assert.Equal("2 photos are sorted but not moved or uploaded yet. Nothing happens until you run the queue.", vm.QueueNotice);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.False(vm.HasQueued);
    }

    [UiFact]
    public async Task Closing_with_photos_in_the_queue_asks_to_run_it_first()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        Assert.False(vm.AskBeforeClosing()); // an empty queue closes without asking

        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        var closed = 0;
        vm.CloseConfirmed += () => closed++;

        Assert.True(vm.AskBeforeClosing());
        Assert.True(vm.IsAskingToClose);
        Assert.StartsWith("1 photo is sorted but not moved yet.", vm.CloseQuestionText);
        Assert.EndsWith("they stay in the Outbox until you run the queue next time.", vm.CloseQuestionText);

        vm.CancelCloseCommand.Execute(null);
        Assert.False(vm.IsAskingToClose);
        Assert.Equal(0, closed);

        vm.AskBeforeClosing();
        vm.RunQueueBeforeClosingCommand.Execute(null); // opens the review; PhotoSift stays open
        Assert.False(vm.IsAskingToClose);
        Assert.True(vm.IsRunDialogVisible);
        Assert.False(vm.AskBeforeClosing()); // not while the queue's dialog is open
        vm.CancelUploadCommand.Execute(null);

        vm.AskBeforeClosing();
        vm.CloseAnywayCommand.Execute(null);
        Assert.Equal(1, closed);
        Assert.True(File.Exists(_temp.PathOf("Inbox/Camera/same-as-beach.jpg"))); // nothing was moved
        Assert.True(vm.HasQueued); // the queue is kept
    }

    [UiFact]
    public async Task Running_the_queue_is_a_dialog_from_the_review_to_the_result_with_its_log()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        Assert.False(vm.IsRunDialogVisible);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunDialogVisible);
        Assert.True(vm.IsReviewingUpload);

        var run = vm.StartUploadCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunningQueue); // the dialog stays open with the progress
        Assert.True(vm.IsRunDialogVisible);
        await run;

        Assert.False(vm.IsRunningQueue);
        Assert.False(vm.IsShowingRunReport); // all went well: the result closes by itself
        Assert.False(vm.IsRunDialogVisible);
        Assert.Equal("The queue ran", vm.RunReportTitle);
        Assert.Equal("Moved 1 · Uploaded 1 · Moved to the trash 1", vm.RunReportSummary); // the key results, no file names
        Assert.Equal([RunStepKind.Check, RunStepKind.Move, RunStepKind.Upload, RunStepKind.Trash, RunStepKind.Read], vm.RunSteps.Select(s => s.Kind));
        Assert.All(vm.RunSteps, s => Assert.Equal(RunStepState.Done, s.State));
        Assert.Equal(["2 checked", "1 moved", "1 uploaded", "1 moved to the trash", ""], vm.RunSteps.Select(s => s.Detail.Split(" · ")[0]));
        Assert.Contains("Ran the queue: Moved 1 · Uploaded 1 · Moved to the trash 1.", vm.History[0].Text);
        Assert.Empty(vm.RunReportProblems);
        Assert.False(vm.CanShowOutboxFromReport); // nothing left in the Outbox to show
        // Copy log: file by file, with full paths
        Assert.Contains($"Moved: {_temp.PathOf("Inbox/Camera/same-as-beach.jpg")} → {_temp.PathOf("Photos/2024/Summer/same-as-beach.jpg")}", vm.RunReportLog);
        Assert.Contains($"Uploaded: {Fresh} → ", vm.RunReportLog);
        Assert.Contains($"Moved to the trash on this computer: {Fresh}", vm.RunReportLog);

    }

    [UiFact]
    public async Task Run_queue_asks_once_at_once_and_Cancel_runs_nothing()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");

        var listings = _api.FileListings;

        await vm.ReviewUploadCommand.ExecuteAsync(null);

        Assert.True(vm.IsReviewingUpload);
        Assert.Empty(_api.StartedUploads);
        Assert.Equal(listings, _api.FileListings); // nothing read from Drive yet: the counts are the Outbox's
        Assert.StartsWith("Upload 1 (", vm.ReviewTitle);
        Assert.Equal("Show the folders (1)", vm.ReviewFoldersHeader);
        Assert.False(vm.ReviewUploadCommand.CanExecute(null)); // asked once

        vm.CancelUploadCommand.Execute(null);

        Assert.False(vm.IsRunDialogVisible);
        Assert.Equal("Canceled. Nothing was moved or sent.", vm.StatusText);
        Assert.True(File.Exists(Fresh));
        Assert.True(vm.HasQueued);
        Assert.True(vm.ReviewUploadCommand.CanExecute(null));
    }

    [UiFact]
    public async Task Stop_while_checking_moves_and_sends_nothing()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        var hold = new TaskCompletionSource();
        _api.DuringListing = _ => hold.Task; // the check waits on Drive until Stop

        var run = vm.StartUploadCommand.ExecuteAsync(null);
        Assert.Equal(RunStepState.Active, vm.RunSteps[0].State); // the checks run first, in the dialog
        Assert.Equal("Step 1 of 4 · 3 left after this", vm.RunStepCounter);
        Assert.Equal("Stop", vm.RunStopText);
        vm.CancelUploadCommand.Execute(null);
        hold.SetResult();
        await run;

        Assert.Empty(_api.StartedUploads);
        Assert.True(File.Exists(Fresh));
        Assert.Contains(vm.RunReportNotes, n => n.StartsWith("Stopped while checking: nothing was moved or sent"));
        Assert.Equal([RunStepState.Warning, RunStepState.NotStarted, RunStepState.NotStarted, RunStepState.NotStarted], vm.RunSteps.Select(s => s.State));
        Assert.True(vm.IsShowingRunReport);
        Assert.True(vm.HasQueued); // Run queue again continues it
    }

    [UiFact]
    public async Task Stop_while_moving_uploads_nothing_and_keeps_the_photos_queued()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        var stopped = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (!stopped && e.PropertyName == nameof(vm.RunStepText) && vm.RunStepText.StartsWith("Moving 1 photo(s)"))
            {
                stopped = true;
                Assert.Equal("Stop", vm.RunStopText);
                Assert.True(vm.CancelUploadCommand.CanExecute(null));
                vm.CancelUploadCommand.Execute(null); // Stop as the move starts
            }
        };
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Null(_api.Find("fresh.jpg"));
        Assert.True(File.Exists(Fresh)); // not uploaded, so not moved to the trash either
        Assert.DoesNotContain(Fresh, _trash.Trashed);
        Assert.Contains(vm.RunReportNotes, n => n.StartsWith("Stopped: 1 photo(s) were not uploaded; they are still waiting in the Outbox."));
        Assert.True(vm.IsShowingRunReport); // stopped: the result stays open
        Assert.Equal("The queue stopped before the end", vm.RunReportTitle);
        Assert.Equal([RunStepState.Done, RunStepState.Warning, RunStepState.NotStarted, RunStepState.NotStarted, RunStepState.Done],
            vm.RunSteps.Select(s => s.State));
        Assert.True(vm.CanShowOutboxFromReport);
        vm.ShowOutboxFromReportCommand.Execute(null);
        Assert.False(vm.IsRunDialogVisible);
        Assert.Same(vm.OutboxFolder, vm.SelectedFolder);
        Assert.Contains("Nothing was uploaded.", vm.StatusText);
        Assert.Contains("upload 1", vm.UploadButtonText);
    }

    [UiFact]
    public async Task Without_Drive_the_queue_moves_photos_on_this_computer()
    {
        var vm = await OpenAsync(choose: false);
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);

        Assert.True(vm.ReviewUploadCommand.CanExecute(null));
        await vm.RunQueueAsync();

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/fresh.jpg")));
        Assert.Equal("The queue is empty", vm.UploadButtonText);
        Assert.False(File.Exists(Fresh));
    }

    [UiFact]
    public async Task A_new_Drive_folder_is_planned_until_upload()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, DriveRoot(vm));
        vm.NewFolderCommand.Execute(null);
        vm.EditingFolder!.EditName = "2025";

        Assert.True(await vm.CommitEditAsync());

        var planned = DriveFolder(vm, "2025");
        Assert.True(planned.IsPlanned);
        Assert.Null(_api.Find("2025")); // nothing in Drive yet
        vm.SelectedFolder = planned;
        Assert.True(vm.DeleteFolderCommand.CanExecute(null)); // an empty planned folder can be deleted again
        Assert.False(vm.RenameFolderCommand.CanExecute(null));

        await PlaceFreshAsync(vm, "2025");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.RunReportInfos, n => n.Contains("created in Google Drive: 2025"));

        Assert.Equal("My Drive/Photos/2025/fresh.jpg", _api.PathOf(_api.Find("fresh.jpg")!.Id));
        Assert.False(DriveFolder(vm, "2025").IsPlanned);
    }

    [UiFact]
    public async Task A_folder_on_this_computer_dropped_on_a_Drive_folder_places_its_photos_in_a_folder_with_its_name()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, LocalFolder(vm, "2024"));

        await vm.DropFolderAsync(LocalFolder(vm, "Summer"), DriveRoot(vm));

        var planned = DriveFolderAt(vm, "Summer"); // a new folder in the Drive folder itself, not 2024/Summer
        Assert.True(planned.IsPlanned);
        Assert.Equal(2, planned.WaitingCount);
        Assert.Equal(0, DriveFolderAt(vm, "2024/Summer").WaitingCount);
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/beach.jpg"))); // nothing moves on this computer

        await SelectAsync(vm, LocalFolder(vm, "Summer"));
        Assert.All(vm.Photos, p => Assert.Equal("Summer", p.Destination));
    }

    [UiFact]
    public async Task A_photo_queued_on_its_own_keeps_its_place_when_its_folder_is_dropped_on_Drive_after()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, LocalFolder(vm, "Summer"));
        await vm.DropAsync(DriveRoot(vm), [vm.Photos.Single(p => p.Path.EndsWith("new.jpg"))]); // to the Drive folder itself

        await vm.DropFolderAsync(LocalFolder(vm, "Summer"), DriveRoot(vm));

        Assert.Equal(1, DriveFolderAt(vm, "Summer").WaitingCount); // beach.jpg only
        Assert.Equal(1, DriveRoot(vm).WaitingCount); // new.jpg stays where it was dropped
        Assert.Contains("1 photo(s) in it already queued elsewhere keep their place", vm.StatusText);
        var entry = vm.History[0];
        Assert.Contains(entry.Details, d => d.StartsWith("Keeps its place: " + _temp.PathOf("Photos/2024/Summer/new.jpg")));
    }

    [UiFact]
    public async Task A_folder_dropped_on_Drive_again_takes_the_photos_it_queued_before_along()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, LocalFolder(vm, "Photos"));
        await vm.DropFolderAsync(LocalFolder(vm, "Summer"), DriveRoot(vm));
        Assert.Equal(2, DriveFolderAt(vm, "Summer").WaitingCount);

        await vm.DropFolderAsync(LocalFolder(vm, "Summer"), DriveFolderAt(vm, "2024")); // changed my mind

        Assert.Equal(2, DriveFolderAt(vm, "2024/Summer").WaitingCount);
        Assert.DoesNotContain("keep their place", vm.StatusText);
    }

    [UiFact]
    public async Task Folder_tiles_selected_in_the_grid_and_dropped_on_Drive_queue_each_folders_photos_and_the_grid_stays()
    {
        _temp.WriteImage("Photos/2024/Autumn/leaves.jpg", seed: 22);
        var vm = await OpenAsync();
        var y2024 = LocalFolder(vm, "2024");
        await SelectAsync(vm, y2024);
        Assert.True(vm.ShowsFolderTiles);
        Assert.Equal(["Autumn", "Summer"], y2024.Children.Select(f => f.Name));

        vm.ClickFolderTile(LocalFolder(vm, "Autumn"), ctrl: false, shift: false);
        vm.ClickFolderTile(LocalFolder(vm, "Summer"), ctrl: true, shift: false);
        var dragged = vm.StartFolderTileDrag(LocalFolder(vm, "Summer"));
        Assert.True(vm.CanDropFoldersOn(dragged, DriveRoot(vm)));
        await vm.DropFoldersAsync(dragged, DriveRoot(vm), fromGrid: true);

        Assert.Equal(1, DriveFolderAt(vm, "Autumn").WaitingCount);
        Assert.Equal(2, DriveFolderAt(vm, "Summer").WaitingCount);
        Assert.Same(y2024, vm.SelectedFolder); // still in 2024
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Autumn/leaves.jpg"))); // nothing moves on this computer
    }

    [UiFact]
    public async Task A_Drive_folder_shows_its_folders_as_tiles_which_cannot_be_dragged()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, DriveRoot(vm));

        Assert.True(vm.ShowsFolderTiles);
        var y2024 = Assert.Single(DriveRoot(vm).Children);
        Assert.Empty(vm.StartFolderTileDrag(y2024));

        vm.OpenFolderTile(y2024);
        await vm.PhotosTask;
        Assert.Same(y2024, vm.SelectedFolder);
        Assert.Equal("↑ Photos (Google Drive)", vm.UpText);
    }

    [UiFact]
    public async Task A_folder_dropped_on_Drive_merges_into_the_Drive_folders_with_the_same_names()
    {
        // This computer: Photos/2024/Summer/{beach.jpg, new.jpg}; Drive: Photos/2024/Summer/beach.jpg (the same photo).
        _temp.WriteImage("Photos/2024/Autumn/leaves.jpg", seed: 22);
        var vm = await OpenAsync();
        await SelectAsync(vm, LocalFolder(vm, "Photos"));

        await vm.DropFolderAsync(LocalFolder(vm, "2024"), DriveRoot(vm));

        Assert.False(DriveFolderAt(vm, "2024").IsPlanned); // the one in Drive, not a new one
        Assert.False(DriveFolderAt(vm, "2024/Summer").IsPlanned);
        Assert.True(DriveFolderAt(vm, "2024/Autumn").IsPlanned); // only what Drive does not have yet
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Equal("My Drive/Photos/2024/Summer/new.jpg", _api.PathOf(_api.Find("new.jpg")!.Id));
        Assert.Equal("My Drive/Photos/2024/Autumn/leaves.jpg", _api.PathOf(_api.Find("leaves.jpg")!.Id));
        Assert.Single(_api.Items, i => i.Name == "beach.jpg" && !i.Trashed); // not uploaded twice
        Assert.Single(_api.Items, i => i.IsFolder && !i.Trashed && i.Name == "2024");
        Assert.Single(_api.Items, i => i.IsFolder && !i.Trashed && i.Name == "Summer");
    }

    [UiFact]
    public async Task Drive_folders_can_be_favorites_and_photos_go_there_with_the_shortcut()
    {
        var vm = await OpenAsync();
        vm.ToggleFavorite(DriveFolder(vm, "Summer"));
        Assert.Equal("☁ Summer", Assert.Single(vm.Favorites).Label);

        await SelectAsync(vm, vm.Inbox!);
        vm.Photos.Single(p => p.Path == Fresh).IsSelected = true;
        await vm.MoveToFavoriteAsync(1);

        Assert.Equal(1, DriveFolder(vm, "Summer").WaitingCount);

        var again = await OpenAsync();
        Assert.Same(DriveFolder(again, "Summer"), Assert.Single(again.Favorites).Folder);
    }

    [UiFact]
    public async Task Emptying_the_Outbox_asks_first_then_starts_over_without_touching_any_file()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await SelectAsync(vm, DriveRoot(vm));
        vm.NewFolderCommand.Execute(null);
        vm.EditingFolder!.EditName = "2025";
        await vm.CommitEditAsync();
        await SelectAsync(vm, vm.OutboxFolder!);
        Assert.True(vm.CanEmptyOutboxShown);

        vm.EmptyOutboxCommand.Execute(null);
        Assert.True(vm.IsConfirmingEmptyOutbox);
        Assert.Contains("1 photo(s) waiting", vm.EmptyOutboxQuestion);
        Assert.Contains("1 planned Google Drive folder(s)", vm.EmptyOutboxQuestion);
        vm.CancelEmptyOutboxCommand.Execute(null);
        Assert.Equal(1, vm.OutboxFolder!.PhotoCount);

        vm.EmptyOutboxCommand.Execute(null);
        await vm.ConfirmEmptyOutboxCommand.ExecuteAsync(null);

        Assert.Equal(0, vm.OutboxFolder!.PhotoCount);
        Assert.Empty(vm.Photos);
        Assert.Equal(2, vm.Inbox!.PhotoCount); // back in the Inbox
        Assert.DoesNotContain(vm.Folders.SelectMany(Walk), f => f.IsDrive && f.Name == "2025");
        Assert.True(File.Exists(Fresh));
        Assert.Empty(_api.StartedUploads);
        Assert.False(vm.EmptyOutboxCommand.CanExecute(null));

        var again = await OpenAsync();
        Assert.Equal(0, again.OutboxFolder!.PhotoCount); // remembered
    }

    // ---- Uploading -------------------------------------------------------------------------

    [UiFact]
    public async Task Upload_shows_a_review_first_then_sends_each_photo_to_its_Drive_folder()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");

        await vm.ReviewUploadCommand.ExecuteAsync(null);

        Assert.True(vm.IsReviewingUpload);
        Assert.Empty(_api.StartedUploads);
        Assert.Contains(vm.ReviewFolders, f => f.StartsWith("Upload to 2024 / Summer (Google Drive) · 1 photo(s)"));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("Up to 1 uploaded photo(s) then go to the trash on this computer: each only when Google Drive confirms it"));
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("Nothing in Google Drive is changed or deleted."));

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Equal(_summerId, _api.Find("fresh.jpg")!.Parents.Single());
        Assert.Equal("The queue is empty", vm.UploadButtonText);
        Assert.Equal(0, DriveFolder(vm, "Summer").WaitingCount);
        Assert.False(File.Exists(Fresh)); // in the trash on this computer

        await SelectAsync(vm, vm.OutboxFolder!);
        Assert.Empty(vm.Photos);
        Assert.False(vm.HasUploaded);

        await SelectAsync(vm, DriveFolder(vm, "Summer"));
        Assert.Equal(2, vm.Photos.Count(p => p.IsDriveOnly)); // beach and fresh, in Drive now
    }

    [UiFact]
    public async Task A_paused_upload_is_resumed_after_a_restart_without_a_new_review_or_sending_anything_twice()
    {
        _temp.WriteImage("Inbox/Camera/big.jpg", seed: 30, length: 3 * Chunk);
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(DriveFolder(vm, "Summer"), vm.Photos.Where(p => p.FileName is "big.jpg" or "fresh.jpg").ToList());
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        // Pause during the first request: big.jpg is then partly sent.
        _api.FailChunk = n =>
        {
            if (n == 1)
            {
                vm.CancelUploadCommand.Execute(null);
            }

            return null;
        };
        await vm.StartUploadCommand.ExecuteAsync(null);
        _api.FailChunk = null;

        Assert.Contains("Paused", vm.StatusText);
        Assert.True(vm.HasPausedUpload);
        Assert.Null(_api.Find("big.jpg"));
        var started = _api.StartedUploads.Count;

        var again = await OpenAsync(); // PhotoSift started again (e.g. after the computer was turned off)
        Assert.True(again.HasPausedUpload);
        Assert.StartsWith("Resume upload (", again.ResumeUploadText);

        await again.ResumeUploadCommand.ExecuteAsync(null);

        Assert.False(again.IsReviewingUpload);
        Assert.Equal(_summerId, _api.Find("big.jpg")!.Parents.Single());
        Assert.NotNull(_api.Find("fresh.jpg"));
        Assert.Single(_api.Items, i => i.Name == "big.jpg" && !i.Trashed); // not sent twice
        Assert.True(_api.StartedUploads.Count - started <= 1); // big.jpg continued its session; at most fresh.jpg started anew
        Assert.False(again.HasPausedUpload);
        Assert.Equal("The queue is empty", again.UploadButtonText);
    }

    [UiFact]
    public async Task Uploaded_photos_leave_this_computer_to_the_trash_after_they_are_checked()
    {
        _temp.WriteImage("Inbox/Trip/IMG_9.jpg", seed: 9);
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        var trip = vm.Photos.Single(p => p.FileName == "IMG_9.jpg");
        await vm.DropAsync(DriveFolder(vm, "Summer"), [trip]);
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("Up to 2 uploaded photo(s) then go to the trash")); // said before Run
        Assert.True(File.Exists(Fresh));

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.False(File.Exists(Fresh));
        Assert.Contains(Fresh, _trash.Trashed);
        Assert.Contains(_temp.PathOf("Inbox/Trip"), _trash.Trashed); // the Inbox folder it left empty
        Assert.NotNull(_api.Find("fresh.jpg"));
        Assert.Contains("Moved 2 uploaded photo(s) on this computer to the trash", vm.StatusText);
        await SelectAsync(vm, vm.OutboxFolder!);
        Assert.Empty(vm.Photos);
        Assert.False(vm.HasUploaded);
    }

    [UiFact]
    public async Task A_photo_folder_moved_to_Drive_leaves_its_emptied_folders_in_the_trash_but_never_the_photo_folder()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, LocalFolder(vm, "Photos"));
        await vm.DropFolderAsync(LocalFolder(vm, "2024"), DriveRoot(vm));
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Contains(_temp.PathOf("Photos/2024/Summer/new.jpg"), _trash.Trashed);
        Assert.Contains(_temp.PathOf("Photos/2024"), _trash.Trashed); // emptied, with Summer inside it
        Assert.False(Directory.Exists(_temp.PathOf("Photos/2024")));
        Assert.True(Directory.Exists(_temp.PathOf("Photos"))); // the photo folder itself stays
        Assert.DoesNotContain(_temp.PathOf("Photos"), _trash.Trashed);
        Assert.Empty(vm.Problems);
    }

    [UiFact]
    public async Task Emptied_folders_that_are_favorites_or_wait_for_moves_stay()
    {
        _temp.WriteImage("Photos/2025/Trips/ski.jpg", seed: 21);
        var vm = await OpenAsync();
        vm.ToggleFavorite(LocalFolder(vm, "Summer"));
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Trips"), [vm.Photos.Single(p => p.Path == Fresh)]); // queued to move later
        await SelectAsync(vm, LocalFolder(vm, "Photos"));
        await vm.DropFolderAsync(LocalFolder(vm, "2024"), DriveRoot(vm));
        await vm.DropFolderAsync(LocalFolder(vm, "2025"), DriveRoot(vm));
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(Directory.Exists(_temp.PathOf("Photos/2024/Summer"))); // a favorite (and 2024, which holds it)
        Assert.Empty(Directory.GetFiles(_temp.PathOf("Photos/2024/Summer")));
        Assert.Contains(_temp.PathOf("Photos/2025/Trips/ski.jpg"), _trash.Trashed); // uploaded and gone
        Assert.True(Directory.Exists(_temp.PathOf("Photos/2025/Trips"))); // fresh.jpg is still queued to move into it
        Assert.Empty(vm.Problems);
    }

    [UiFact]
    public async Task A_photo_moved_to_a_folder_that_has_it_already_goes_to_the_trash_instead_of_becoming_a_copy()
    {
        _temp.WriteBytes("Inbox/Camera/beach.jpg", File.ReadAllBytes(_temp.PathOf("Photos/2024/Summer/beach.jpg")));
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "beach.jpg")]);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.ReviewNotes, n => n.Contains("One whose folder already has a file with the same name and contents goes to the trash instead"));
        await vm.StartUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.RunReportInfos, n => n.StartsWith("1 photo(s) were not moved: their folder on this computer has a file with the same name and the same contents."));

        Assert.Contains(_temp.PathOf("Inbox/Camera/beach.jpg"), _trash.Trashed);
        Assert.False(File.Exists(_temp.PathOf("Photos/2024/Summer/beach (2).jpg"))); // no copy made
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/beach.jpg")));
        Assert.Contains("1 were already in their folder (same name and contents) and went to the trash.", vm.StatusText);
        await SelectAsync(vm, vm.OutboxFolder!);
        Assert.Empty(vm.Photos); // out of the Outbox
    }

    [UiFact]
    public async Task An_uploaded_photo_changed_since_is_kept_on_this_computer()
    {
        _temp.WriteImage("Inbox/Camera/next.jpg", seed: 7);
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _trash.FailFor.Add(Fresh); // kept the first time
        await vm.StartUploadCommand.ExecuteAsync(null);
        _trash.FailFor.Clear();
        _temp.WriteImage("Inbox/Camera/fresh.jpg", seed: 99); // edited after the upload

        // The next run checks the uploaded photos still on this computer again.
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "next.jpg")]);
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Fresh));
        Assert.DoesNotContain(Fresh, _trash.Trashed);
        Assert.Contains(vm.Problems, p => p.Contains("fresh.jpg") && p.Contains("changed since the upload"));
        Assert.False(File.Exists(_temp.PathOf("Inbox/Camera/next.jpg"))); // the new one left
    }

    [UiFact]
    public async Task An_uploaded_photo_Drive_no_longer_has_is_kept_on_this_computer()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _api.Uploaded = _ => _api.BeforeListing = () =>
        {
            if (_api.Find("fresh.jpg") is { } uploaded)
            {
                _api.Remove(uploaded.Id); // removed in Drive right after the upload
            }
        };

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Fresh));
        Assert.Contains(vm.Problems, p => p.Contains("fresh.jpg") && p.Contains("no longer has this photo"));
        // In the result by its kind, with why and where the photo is now; the file itself only in Copy log.
        var kept = Assert.Single(vm.RunReportProblems);
        Assert.Equal("1 uploaded photo(s) were kept on this computer", kept.Title);
        Assert.Contains("no longer has this photo", kept.Why);
        Assert.DoesNotContain("fresh.jpg", kept.Why);
        Assert.StartsWith("They are in the Outbox as ✓ Uploaded.", kept.WhereNow);
        Assert.Contains($"{Fresh}: ", vm.RunReportLog);
        Assert.EndsWith("Problems 1", vm.RunReportSummary);
    }

    [UiFact]
    public async Task A_photo_Drive_has_already_in_its_folder_counts_as_uploaded_and_leaves_this_computer()
    {
        var vm = await OpenAsync();
        var same = _temp.PathOf("Inbox/Camera/same-as-beach.jpg");
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == same)]); // beach.jpg is there
        await vm.ReviewUploadCommand.ExecuteAsync(null);

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Contains(vm.RunReportInfos, n => n.StartsWith("1 photo(s) were skipped: Google Drive already has the same photo in the folder they were placed in."));
        Assert.Equal("nothing to upload: Google Drive has them", vm.RunSteps.Single(s => s.Kind == RunStepKind.Upload).Detail.Split(" · ")[0]);

        Assert.Empty(_api.StartedUploads); // nothing sent
        Assert.False(File.Exists(same), vm.StatusText + " | " + string.Join(" | ", vm.Problems));
        Assert.Contains(same, _trash.Trashed);
        Assert.Equal("The queue is empty", vm.UploadButtonText);
    }

    [UiFact]
    public async Task Clearing_uploaded_photos_kept_on_this_computer_puts_them_in_the_Inbox_again()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _trash.FailFor.Add(Fresh); // the trash refuses it

        await vm.StartUploadCommand.ExecuteAsync(null);
        Assert.Contains(vm.Problems, p => p.Contains("not moved to the trash"));

        await vm.ClearUploadedCommand.ExecuteAsync(null);
        await vm.UpdateDriveStatusAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DriveTask;

        Assert.True(File.Exists(Fresh));
        Assert.False(vm.Photos.Single(p => p.Path == Fresh).HasStatus);
    }

    [UiFact]
    public async Task Failed_uploads_stay_in_the_Outbox()
    {
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        _api.FailStartUpload = new DriveApiException(403, "Not allowed.");

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Contains(vm.Problems, p => p.Contains("fresh.jpg") && p.Contains("not uploaded"));
        Assert.Equal(1, vm.OutboxFolder!.PhotoCount);
        Assert.Equal(1, DriveFolder(vm, "Summer").WaitingCount);
    }

    [UiFact]
    public async Task A_target_that_cannot_be_used_is_named_in_the_review_and_the_others_still_run()
    {
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        await vm.DropAsync(LocalFolder(vm, "Summer"), [vm.Photos.Single(p => p.FileName == "same-as-beach.jpg")]);
        await vm.DropAsync(DriveFolder(vm, "Summer"), [vm.Photos.Single(p => p.Path == Fresh)]);
        _session.AllowsChanges = false; // signed in read-only since

        await vm.ReviewUploadCommand.ExecuteAsync(null);

        Assert.Contains(vm.ReviewNotes, n => n.StartsWith("1 photo(s) for Google Drive are not uploaded now:") && n.Contains("read-only"));
        Assert.Single(vm.ReviewFolders, f => f.StartsWith("Move to Photos/2024/Summer (this computer)"));

        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/Summer/same-as-beach.jpg")));
        Assert.Empty(_api.StartedUploads);
        Assert.Equal(1, vm.OutboxFolder!.PhotoCount); // the upload waits
    }

    [UiFact]
    public async Task The_Drive_folder_is_added_with_Add_and_can_be_removed_without_changing_Drive()
    {
        var vm = await OpenAsync(choose: false);
        Assert.True(vm.CanAddDriveFolderShown);
        Assert.DoesNotContain(vm.Folders, f => f.IsDrive);

        await vm.ChangeDriveFolderCommand.ExecuteAsync(null); // + Add → Google Drive folder…
        await vm.DriveTask;
        Assert.False(vm.CanAddDriveFolderShown);
        Assert.True(DriveRoot(vm).IsSource);
        await PlaceFreshAsync(vm, "Summer");
        var items = _api.Items.Count();

        await vm.RemoveSourceCommand.ExecuteAsync(DriveRoot(vm));
        await vm.DriveTask;

        Assert.Null(vm.DriveFolder);
        Assert.DoesNotContain(vm.Folders, f => f.IsDrive);
        Assert.True(vm.CanAddDriveFolderShown);
        Assert.Equal(items, _api.Items.Count()); // nothing in Drive changed
        Assert.Contains("1 photo(s) queued to upload there stay in the Outbox", vm.StatusText);

        await vm.ChangeDriveFolderCommand.ExecuteAsync(null); // added again: the queued photo is there again
        await vm.DriveTask;
        Assert.Equal("↑ 1", DriveFolder(vm, "Summer").DriveBadge);
    }

    [UiFact]
    public async Task Upload_needs_permission_to_upload()
    {
        _session.AllowsChanges = false;
        var vm = await OpenAsync();
        await PlaceFreshAsync(vm, "Summer");

        Assert.False(vm.ReviewUploadCommand.CanExecute(null));
        Assert.Contains("permission to upload", vm.UploadNote);
    }

    // ---- Sort by date into… -------------------------------------------------------------------

    /// <summary>Photos in the Inbox whose capture dates are in their names (taken 2024-06, 2024-06, 2025-01).</summary>
    private void AddDatedInboxPhotos()
    {
        _temp.WriteImage("Inbox/Camera/PXL_20240610_101500000.jpg", seed: 31);
        _temp.WriteImage("Inbox/Camera/PXL_20240615_090000000.jpg", seed: 32);
        _temp.WriteImage("Inbox/WhatsApp/IMG-20250102-WA0001.jpg", seed: 33);
    }

    private static SortByDateTarget ByDateTarget(SortViewModel vm, string label) => vm.SortByDateTargets.Single(t => t.Label == label);

    [UiFact]
    public async Task Sort_by_date_queues_Inbox_photos_for_a_folder_per_month_and_leaves_undated_ones()
    {
        AddDatedInboxPhotos();
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        Assert.True(vm.CanSortByDateShown);
        Assert.Equal(["Photos (this computer)", "Photos (Google Drive)"], vm.SortByDateTargets.Select(t => t.Label));

        await ByDateTarget(vm, "Photos (this computer)").Command.ExecuteAsync(null);

        Assert.StartsWith("Queued 3 photo(s) into 2 month folder(s) in \"Photos\". Nothing is moved until you run the queue. " +
                          "2 photo(s) have no capture date and stay in the Inbox", vm.StatusText);
        Assert.Equal(["fresh.jpg", "same-as-beach.jpg"], vm.Photos.Select(p => p.FileName).Order()); // no date: still here
        Assert.All(vm.Photos, p => Assert.True(p.IsSelected)); // and selected, so it is plain which ones
        Assert.Contains(vm.Problems, p => p.StartsWith("fresh.jpg: no capture date in the file or in its name"));
        Assert.True(Directory.Exists(_temp.PathOf("Photos/2024/202406"))); // folders on this computer are made at once
        Assert.True(File.Exists(_temp.PathOf("Inbox/Camera/PXL_20240610_101500000.jpg"))); // the photos only when run

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.PathOf("Photos/2024/202406/PXL_20240610_101500000.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/2024/202406/PXL_20240615_090000000.jpg")));
        Assert.True(File.Exists(_temp.PathOf("Photos/2025/202501/IMG-20250102-WA0001.jpg")));
    }

    [UiFact]
    public async Task Sort_by_date_uses_the_month_folders_that_are_there_and_never_makes_a_second_one()
    {
        AddDatedInboxPhotos();
        Directory.CreateDirectory(_temp.PathOf("Photos/2024/202406"));
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);

        await ByDateTarget(vm, "Photos (this computer)").Command.ExecuteAsync(null);
        _temp.WriteImage("Inbox/Camera/PXL_20240620_120000000.jpg", seed: 34);
        await vm.RefreshInboxAsync(); // imported meanwhile
        await vm.PhotosTask;
        await ByDateTarget(vm, "Photos (this computer)").Command.ExecuteAsync(null); // again, later

        Assert.Single(Directory.GetDirectories(_temp.PathOf("Photos/2024")), d => Path.GetFileName(d) == "202406");
        Assert.Single(Directory.GetDirectories(_temp.PathOf("Photos")), d => Path.GetFileName(d) == "2024");
        await SelectAsync(vm, LocalFolder(vm, "202406"));
        Assert.Equal(3, vm.Photos.Count); // all three June photos wait to move there
    }

    [UiFact]
    public async Task Sort_by_date_into_Drive_plans_only_the_missing_folders_and_uploads_into_the_existing_year()
    {
        AddDatedInboxPhotos(); // Drive has Photos/2024 already (with Summer in it)
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);

        await ByDateTarget(vm, "Photos (Google Drive)").Command.ExecuteAsync(null);

        Assert.False(DriveFolderAt(vm, "2024").IsPlanned);
        Assert.True(DriveFolderAt(vm, "2024/202406").IsPlanned);
        Assert.True(DriveFolderAt(vm, "2025/202501").IsPlanned);
        Assert.Equal(2, DriveFolderAt(vm, "2024/202406").WaitingCount);

        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);

        Assert.Equal("My Drive/Photos/2024/202406/PXL_20240610_101500000.jpg", _api.PathOf(_api.Find("PXL_20240610_101500000.jpg")!.Id));
        Assert.Equal("My Drive/Photos/2025/202501/IMG-20250102-WA0001.jpg", _api.PathOf(_api.Find("IMG-20250102-WA0001.jpg")!.Id));
        Assert.Single(_api.Items, i => i.IsFolder && !i.Trashed && i.Name == "2024");
        Assert.Single(_api.Items, i => i.IsFolder && !i.Trashed && i.Name == "202406");
    }

    [UiFact]
    public async Task Sort_by_date_takes_only_the_selected_photos()
    {
        AddDatedInboxPhotos();
        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        vm.Photos.Single(p => p.FileName == "IMG-20250102-WA0001.jpg").IsSelected = true;

        await ByDateTarget(vm, "Photos (Google Drive)").Command.ExecuteAsync(null);

        Assert.Equal(1, DriveFolderAt(vm, "2025/202501").WaitingCount);
        Assert.DoesNotContain(vm.Photos, p => p.FileName == "IMG-20250102-WA0001.jpg");
        Assert.Contains(vm.Photos, p => p.FileName == "PXL_20240610_101500000.jpg");
        Assert.Equal([$"{_temp.PathOf("Inbox/WhatsApp/IMG-20250102-WA0001.jpg")} → 2025 / 202501 (Google Drive)"], vm.History[0].Details);
    }

    [UiFact]
    public async Task Sort_by_date_with_Select_all_queues_every_dated_photo_also_the_last()
    {
        File.Delete(Fresh);
        File.Delete(_temp.PathOf("Inbox/Camera/same-as-beach.jpg"));
        for (var day = 1; day <= 6; day++)
        {
            _temp.WriteImage($"Inbox/Camera/PXL_202406{day:00}_120000000.jpg", seed: 40 + day);
        }

        var vm = await OpenAsync();
        await SelectAsync(vm, vm.Inbox!);
        vm.SelectAllCommand.Execute(null);
        Assert.Equal(6, vm.SelectedCount);

        await ByDateTarget(vm, "Photos (this computer)").Command.ExecuteAsync(null);

        Assert.StartsWith("Queued 6 photo(s)", vm.StatusText);
        Assert.Empty(vm.Photos);
        await vm.ReviewUploadCommand.ExecuteAsync(null);
        await vm.StartUploadCommand.ExecuteAsync(null);
        Assert.Equal(6, Directory.GetFiles(_temp.PathOf("Photos/2024/202406")).Length);
        Assert.Empty(Directory.GetFiles(_temp.PathOf("Inbox"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void The_month_folder_is_the_year_then_year_and_month()
    {
        Assert.Equal("2024/202406", SortViewModel.DateFolder(new DateTime(2024, 6, 30, 23, 59, 59)));
        Assert.Equal("2025/202501", SortViewModel.DateFolder(new DateTime(2025, 1, 1)));
    }

    // ---- The Inbox folder --------------------------------------------------------------------

    [UiFact]
    public async Task The_Inbox_folder_can_be_chosen_apart_from_the_import_destination()
    {
        _temp.WriteImage("Elsewhere/a.jpg", seed: 20);
        var vm = await OpenAsync();
        _picker.Next = [_temp.PathOf("Elsewhere")];

        await vm.ChangeInboxCommand.ExecuteAsync(null);
        await vm.PhotosTask;

        Assert.Equal(PathUtil.Normalize(_temp.PathOf("Elsewhere")), vm.Inbox!.Path);
        Assert.Equal(1, vm.Inbox.PhotoCount);
        Assert.Equal(_temp.PathOf("Elsewhere"), vm.InboxFolderText);
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult(Next, 0));
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public string? GetSetting(string key) => Values.GetValueOrDefault(key);

        public void SetSetting(string key, string value) => Values[key] = value;
    }
}
