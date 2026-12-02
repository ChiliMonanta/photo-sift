using System.Net;
using PhotoSift.Core.GoogleDrive.Auth;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;

namespace PhotoSift.Tests;

public sealed class UploadViewModelTests : IDisposable
{
    private const string TokenResponse =
        """{"access_token":"access-1","expires_in":3600,"refresh_token":"refresh-2","scope":"https://www.googleapis.com/auth/drive"}""";

    private readonly TempFolder _temp = new();
    private readonly FakeDriveApi _api = new();
    private readonly FakeTokenStore _store = new();
    private readonly UploadJournal _journal;
    private readonly FakePicker _picker = new();
    private readonly FakeTrashService _trash = new();

    public UploadViewModelTests()
    {
        _journal = new UploadJournal(_temp.PathOf("upload.db"));
        var photos = _api.AddFolder("Photos");
        _api.AddFolder("2024", photos);
        _api.AddFolder("Backup");
        _temp.WriteImage("Library/Pixel 8/DCIM/IMG_1.jpg", seed: 1);
        _temp.WriteImage("Library/Pixel 8/DCIM/IMG_2.jpg", seed: 2);
        _temp.WriteImage("Library/Camera/IMG_3.jpg", seed: 3);
    }

    public void Dispose()
    {
        _journal.Dispose();
        _temp.Dispose();
    }

    private async Task<(GoogleDriveViewModel Drive, UploadViewModel Upload)> CreateAsync(string scope = GoogleOAuthClient.Scope)
    {
        _store.Saved = new StoredDriveAccount("refresh-1", _api.Account.PermissionId, _api.Account.Email, scope);
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, TokenResponse));
        var connection = new DriveConnection(
            new GoogleOAuthClient(new HttpClient(handler), new OAuthClientCredentials("id", "secret")), _store, _ => _api);
        var drive = new GoogleDriveViewModel(connection, new FakeBrowser().OpenAsync);
        drive.Initialize();
        var upload = await OpenAsync(drive);
        if (upload.LocalFolder is null)
        {
            _picker.Next = [_temp.PathOf("Library")];
            await upload.ChangeLocalFolderCommand.ExecuteAsync(null);
        }

        return (drive, upload);
    }

    private async Task<UploadViewModel> OpenAsync(GoogleDriveViewModel drive)
    {
        var upload = new UploadViewModel(new DriveUploader(_journal), _journal, drive, _picker, new UploadedFilesRemover(_trash));
        await upload.InitializeAsync();
        return upload;
    }

    private static LocalUploadFolderViewModel Local(UploadViewModel upload, string name) =>
        Flatten(upload.LocalFolders, f => f.Children).Single(f => f.Name == name);

    /// <summary>Finds a Drive folder by its path, expanding the folders on the way (which reads them from Drive).</summary>
    private static DriveUploadFolderViewModel Drive(UploadViewModel upload, string path)
    {
        var folder = upload.DriveFolders.Single();
        foreach (var name in path.Split('/').Skip(1))
        {
            folder.IsExpanded = true;
            folder = folder.Children.Single(c => c.Name == name);
        }

        return folder;
    }

    private static IEnumerable<T> Flatten<T>(IEnumerable<T> items, Func<T, IEnumerable<T>> children) =>
        items.SelectMany(i => new[] { i }.Concat(Flatten(children(i), children)));

    [Fact]
    public async Task A_dropped_folder_is_queued_and_only_uploaded_when_Upload_is_clicked()
    {
        var (drive, upload) = await CreateAsync();
        Assert.Equal(["Library", "Camera", "Pixel 8", "DCIM"], Flatten(upload.LocalFolders, f => f.Children).Select(f => f.Name));

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        var item = Assert.Single(upload.Queue);
        Assert.Equal("My Drive/Photos/Pixel 8", item.Destination);
        Assert.Empty(_api.StartedUploads);
        Assert.True(upload.StartCommand.CanExecute(null));

        await upload.StartCommand.ExecuteAsync(null);

        Assert.Equal("Upload finished: 2 uploaded.", upload.StatusText);
        Assert.Equal("My Drive/Photos/Pixel 8/DCIM/IMG_1.jpg", _api.PathOf(_api.Find("IMG_1.jpg")!.Id));
        Assert.Null(_api.Find("IMG_3.jpg"));
        Assert.True(item.IsFinished);
        Assert.False(upload.StartCommand.CanExecute(null));
        Assert.True(drive.DisconnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Put_the_photos_in_the_folder_uploads_into_the_Drive_folder_itself()
    {
        var (_, upload) = await CreateAsync();

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: true);

        var item = Assert.Single(upload.Queue);
        Assert.True(item.IntoFolder);
        Assert.Equal("My Drive/Photos", item.Destination);
        Assert.EndsWith("→  into My Drive/Photos", item.Title);

        await upload.StartCommand.ExecuteAsync(null);

        Assert.Equal("My Drive/Photos/DCIM/IMG_1.jpg", _api.PathOf(_api.Find("IMG_1.jpg")!.Id));
        Assert.DoesNotContain(_api.Items, i => i.Name == "Pixel 8");
    }

    [Fact]
    public async Task Add_to_queue_offers_both_choices_for_the_selected_folders()
    {
        var (_, upload) = await CreateAsync();
        upload.SelectedLocalFolder = Local(upload, "Pixel 8");
        upload.SelectedDriveFolder = Drive(upload, "My Drive/Photos");

        Assert.Equal("Put the photos in \"Photos\"", upload.AddIntoText);
        Assert.Equal("Create the folder \"Pixel 8\" in \"Photos\"", upload.AddAsFolderText);
        Assert.True(upload.AddIntoQueueCommand.CanExecute(null));
        Assert.True(upload.CanAdd);

        upload.AddIntoQueueCommand.Execute(null);
        upload.SelectedLocalFolder = Local(upload, "Camera");
        upload.AddToQueueCommand.Execute(null);

        Assert.Equal(["My Drive/Photos", "My Drive/Photos/Camera"], upload.Queue.Select(i => i.Destination));
    }

    [Fact]
    public async Task The_choice_is_remembered_with_the_queue()
    {
        var (drive, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: true);
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"), intoFolder: false);

        var again = await OpenAsync(drive);

        Assert.Equal([true, false], again.Queue.Select(i => i.IntoFolder));
        Assert.Equal(["My Drive/Photos", "My Drive/Backup/Camera"], again.Queue.Select(i => i.Destination));
    }

    [Fact]
    public async Task The_local_tree_can_be_expanded_and_collapsed_and_refresh_keeps_it()
    {
        var (_, upload) = await CreateAsync();
        var library = upload.LocalFolders.Single();
        Assert.True(library.IsExpanded);
        Assert.False(Local(upload, "Pixel 8").IsExpanded);

        upload.ExpandAllLocalCommand.Execute(null);
        Assert.True(Local(upload, "Pixel 8").IsExpanded);
        Assert.False(Local(upload, "DCIM").IsExpanded); // no subfolders: nothing to open

        upload.SelectedLocalFolder = Local(upload, "DCIM");
        await upload.RefreshLocalCommand.ExecuteAsync(null);
        Assert.True(Local(upload, "Pixel 8").IsExpanded);
        Assert.Same(Local(upload, "DCIM"), upload.SelectedLocalFolder);

        upload.CollapseAllLocalCommand.Execute(null);
        Assert.True(upload.LocalFolders.Single().IsExpanded); // the top folder stays open
        Assert.False(Local(upload, "Pixel 8").IsExpanded);
    }

    [Fact]
    public async Task The_Drive_tree_can_be_collapsed()
    {
        var (_, upload) = await CreateAsync();
        Drive(upload, "My Drive/Photos/2024"); // opens My Drive and Photos on the way
        var myDrive = upload.DriveFolders.Single();
        Assert.True(myDrive.Children.Single(c => c.Name == "Photos").IsExpanded);

        upload.CollapseAllDriveCommand.Execute(null);

        Assert.True(myDrive.IsExpanded);
        Assert.False(myDrive.Children.Single(c => c.Name == "Photos").IsExpanded);
    }

    [Fact]
    public async Task Clear_empties_the_queue_without_uploading_anything()
    {
        var (drive, upload) = await CreateAsync();
        Assert.False(upload.ClearQueueCommand.CanExecute(null));
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"), intoFolder: false);
        Assert.True(upload.ClearQueueCommand.CanExecute(null));

        upload.ClearQueueCommand.Execute(null);

        Assert.Empty(upload.Queue);
        Assert.False(upload.StartCommand.CanExecute(null));
        Assert.Empty(_api.StartedUploads);
        Assert.Equal("The queue was cleared; 2 folder(s) were not uploaded. Nothing was changed on this computer or in Google Drive.", upload.StatusText);
        Assert.True(File.Exists(_temp.PathOf("Library/Pixel 8/DCIM/IMG_1.jpg")));
        Assert.Empty((await OpenAsync(drive)).Queue); // also after a restart
    }

    [Fact]
    public async Task After_uploading_the_new_folders_show_in_the_Drive_tree()
    {
        var (_, upload) = await CreateAsync();
        var year = Drive(upload, "My Drive/Photos/2024"); // opens My Drive and Photos
        year.IsExpanded = true;
        upload.SelectedDriveFolder = year;
        var photos = upload.DriveFolders.Single().Children.Single(c => c.Name == "Photos");
        Assert.Equal(["2024"], photos.Children.Select(c => c.Name));
        upload.Drop(Local(upload, "Pixel 8"), photos, intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);

        photos = upload.DriveFolders.Single().Children.Single(c => c.Name == "Photos");
        Assert.True(photos.IsExpanded);
        Assert.Equal(["2024", "Pixel 8"], photos.Children.Select(c => c.Name).Order());
        Assert.True(photos.Children.Single(c => c.Name == "2024").IsExpanded); // open folders stay open
        Assert.Equal("My Drive/Photos/2024", upload.SelectedDriveFolder?.Path); // and the selection stays
        Assert.Same(photos.Children.Single(c => c.Name == "2024"), upload.SelectedDriveFolder);
    }

    [Fact]
    public async Task The_local_tree_shows_how_many_photos_each_folder_holds()
    {
        _temp.WriteBytes("Library/Camera/notes.txt", [1]); // not a photo: not counted
        var (_, upload) = await CreateAsync();

        Assert.Equal(
            ["Library", "Camera (1)", "Pixel 8", "DCIM (2)"],
            Flatten(upload.LocalFolders, f => f.Children).Select(f => f.Label));
    }

    [Fact]
    public async Task The_counts_follow_files_moved_to_the_trash_after_upload()
    {
        _temp.WriteBytes("Library/Pixel 8/DCIM/notes.txt", [1]); // keeps DCIM, so its count can be seen
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        Assert.Equal("DCIM (2)", Local(upload, "DCIM").Label);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.Equal("DCIM", Local(upload, "DCIM").Label);
    }

    [Fact]
    public async Task The_upload_speed_is_recorded_every_second_for_the_graph()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        _api.ChunkLatency = TimeSpan.FromMilliseconds(1300); // each file takes over a second

        await upload.StartCommand.ExecuteAsync(null);

        Assert.True(upload.HasSpeedHistory);
        Assert.NotEmpty(upload.Speed.Points);
        Assert.Equal("Upload finished: 2 uploaded.", upload.StatusText);
    }

    [Fact]
    public async Task Cancel_upload_stops_it_and_Upload_continues_without_duplicates()
    {
        _temp.WriteImage("Library/Pixel 8/DCIM/IMG_5.jpg", seed: 5);
        _temp.WriteImage("Library/Pixel 8/DCIM/IMG_6.jpg", seed: 6);
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        _api.ChunkLatency = TimeSpan.FromSeconds(2);

        var running = upload.StartCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && _api.StartedUploads.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.True(upload.StartCommand.IsRunning);
        upload.StartCancelCommand.Execute(null);
        await running;

        Assert.Equal("Upload canceled. Click Upload to continue.", upload.StatusText);
        Assert.Equal(UploadQueueState.Waiting, upload.Queue[0].State);
        Assert.StartsWith("Canceled:", upload.Queue[0].StatusText);

        _api.ChunkLatency = TimeSpan.Zero;
        await upload.StartCommand.ExecuteAsync(null);

        Assert.True(upload.Queue[0].IsFinished);
        Assert.Equal(4, _api.Items.Count(i => i.Name.StartsWith("IMG_", StringComparison.Ordinal)));
        Assert.DoesNotContain(_api.Items, i => i.Name.Contains("(2)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_counts_the_new_files_without_uploading()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.CheckCommand.ExecuteAsync(null);

        Assert.StartsWith("2 new files (", upload.SummaryText);
        Assert.StartsWith("2 new files (", upload.Queue[0].StatusText);
        Assert.Empty(_api.StartedUploads);
    }

    [Fact]
    public async Task The_same_folder_dropped_in_a_second_place_asks_first()
    {
        var (_, upload) = await CreateAsync();
        var pixel = Local(upload, "Pixel 8");
        upload.Drop(pixel, Drive(upload, "My Drive/Photos"), intoFolder: false);

        upload.Drop(pixel, Drive(upload, "My Drive/Backup"), intoFolder: false);

        Assert.True(upload.IsConfirmingAdd);
        Assert.Contains("is already in the queue (goes to My Drive/Photos/Pixel 8)", upload.AddWarningText);
        Assert.Contains("My Drive/Backup", upload.AddWarningText);
        Assert.Single(upload.Queue);

        upload.CancelAddCommand.Execute(null);
        Assert.False(upload.IsConfirmingAdd);
        Assert.Single(upload.Queue);

        upload.Drop(pixel, Drive(upload, "My Drive/Backup"), intoFolder: false);
        upload.ConfirmAddCommand.Execute(null);
        Assert.False(upload.IsConfirmingAdd);
        Assert.Equal(["My Drive/Photos/Pixel 8", "My Drive/Backup/Pixel 8"], upload.Queue.Select(i => i.Destination));
    }

    [Fact]
    public async Task A_folder_inside_or_around_a_queued_folder_asks_first()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        upload.Drop(Local(upload, "DCIM"), Drive(upload, "My Drive/Backup"), intoFolder: false);
        Assert.Contains("is inside", upload.AddWarningText);

        upload.Drop(Local(upload, "Library"), Drive(upload, "My Drive/Photos/2024"), intoFolder: false);
        Assert.Contains("contains", upload.AddWarningText);
        Assert.Single(upload.Queue);

        // A folder that does not overlap is added without asking.
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        Assert.False(upload.IsConfirmingAdd);
        Assert.Equal(2, upload.Queue.Count);
    }

    [Fact]
    public async Task An_uploaded_folder_dropped_somewhere_else_asks_first()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        await upload.StartCommand.ExecuteAsync(null);

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Backup"), intoFolder: false);

        Assert.True(upload.IsConfirmingAdd);
        Assert.Contains("was uploaded to My Drive/Photos/Pixel 8", upload.AddWarningText);
    }

    [Fact]
    public async Task The_same_folder_and_place_is_not_queued_twice()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        Assert.False(upload.IsConfirmingAdd);
        Assert.Single(upload.Queue);
        Assert.Contains("is already in the queue to go to My Drive/Photos", upload.StatusText);
    }

    [Fact]
    public async Task Several_folders_are_uploaded_one_after_the_other()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos/2024"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);

        Assert.Equal("Upload finished: 3 uploaded.", upload.StatusText);
        Assert.Equal("My Drive/Photos/2024/Camera/IMG_3.jpg", _api.PathOf(_api.Find("IMG_3.jpg")!.Id));
        Assert.All(upload.Queue, i => Assert.True(i.IsFinished));

        upload.ClearQueueCommand.Execute(null);
        Assert.Empty(upload.Queue);
    }

    [Fact]
    public async Task The_queue_is_remembered_until_it_is_uploaded()
    {
        var (drive, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"), intoFolder: false);

        var again = await OpenAsync(drive);
        Assert.Equal(_temp.PathOf("Library"), again.LocalFolder);
        Assert.Equal(["My Drive/Photos/Pixel 8", "My Drive/Backup/Camera"], again.Queue.Select(i => i.Destination));
        Assert.True(again.StartCommand.CanExecute(null));

        again.SelectedQueueItem = again.Queue[1];
        again.RemoveFromQueueCommand.Execute(null);
        await again.StartCommand.ExecuteAsync(null);

        var third = await OpenAsync(drive);
        Assert.Empty(third.Queue);
        Assert.Null(_api.Find("IMG_3.jpg"));
    }

    [Fact]
    public async Task The_Drive_tree_reads_subfolders_when_a_folder_is_expanded()
    {
        var (_, upload) = await CreateAsync();
        var root = Assert.Single(upload.DriveFolders);
        Assert.True(root.IsExpanded);
        var photos = root.Children.Single(c => c.Name == "Photos");

        var placeholder = Assert.Single(photos.Children);
        Assert.True(placeholder.IsPlaceholder);
        Assert.False(upload.CanDropOn(placeholder));

        photos.IsExpanded = true;

        Assert.Equal("My Drive/Photos/2024", Assert.Single(photos.Children).Path);
    }

    [Fact]
    public async Task A_read_only_sign_in_must_allow_uploads_before_uploading()
    {
        var (drive, upload) = await CreateAsync(GoogleOAuthClient.ReadOnlyScope);
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        Assert.True(drive.NeedsUploadPermission);
        Assert.Contains("Allow uploads", upload.ConnectionText);
        Assert.Single(upload.Queue);
        Assert.False(upload.StartCommand.CanExecute(null));

        await drive.ConnectCommand.ExecuteAsync(null);

        Assert.True(drive.CanUpload);
        Assert.False(upload.HasConnectionText);
        Assert.True(upload.StartCommand.CanExecute(null));
        Assert.Equal("refresh-2", _store.Saved?.RefreshToken);
    }

    [Fact]
    public async Task Without_a_connection_the_tab_says_to_connect()
    {
        var (drive, upload) = await CreateAsync();
        _store.Saved = null;
        drive.Initialize();

        Assert.False(drive.IsConnected);
        Assert.Equal("Connect Google Drive above to upload.", upload.ConnectionText);
        Assert.Empty(upload.DriveFolders);
        Assert.Equal("Connect Google Drive to see its folders.", upload.DriveTreeText);
    }

    // ---- Moving uploaded files to the trash ---------------------------------------------------

    [Fact]
    public async Task Uploaded_files_are_moved_to_the_trash_after_asking_when_the_folder_asks_for_it()
    {
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        _temp.WriteBytes("Library/Pixel 8/notes.txt", [1, 2, 3]);
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.RemoveAfterUploadDefault = false;
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"), intoFolder: false);
        Assert.Equal([true, false], upload.Queue.Select(i => i.RemoveAfterUpload));

        await upload.StartCommand.ExecuteAsync(null);
        Assert.True(upload.IsConfirmingUpload);
        Assert.Contains("\"Library/Pixel 8\"", upload.UploadConfirmationText);
        Assert.DoesNotContain("Camera", upload.UploadConfirmationText);
        Assert.Empty(_api.StartedUploads);

        upload.CancelUploadCommand.Execute(null);
        Assert.False(upload.IsConfirmingUpload);
        Assert.Empty(_api.StartedUploads);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.Equal("Upload finished: 3 uploaded.", upload.StatusText);
        Assert.Equal(
            [_temp.PathOf("Library/Pixel 8/DCIM"), _temp.PathOf("Library/Pixel 8/DCIM/IMG_1.jpg"), _temp.PathOf("Library/Pixel 8/DCIM/IMG_2.jpg")],
            _trash.Trashed.Order());
        Assert.EndsWith("2 file(s) (8 KB) and 1 emptied folder(s) moved to this computer's trash. 1 folder(s) kept (see Problems).", upload.Queue[0].StatusText);
        Assert.Contains("Pixel 8 (folder): kept, because it still contains notes.txt.", upload.Problems);
        Assert.Contains("Folders that are left empty are moved to the trash too.", upload.UploadConfirmationText);
        Assert.True(File.Exists(_temp.PathOf("Library/Pixel 8/notes.txt"))); // so "Pixel 8" is not empty and stays
        Assert.DoesNotContain(Flatten(upload.LocalFolders, f => f.Children), f => f.Name == "DCIM"); // the tree was read again
        Assert.True(File.Exists(_temp.PathOf("Library/Camera/IMG_3.jpg")));
    }

    [Fact]
    public async Task A_file_that_failed_to_upload_is_kept()
    {
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        _api.CorruptUploads = true; // Drive reports another MD5: the upload fails verification

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.Empty(_trash.Trashed);
        Assert.True(File.Exists(_temp.PathOf("Library/Camera/IMG_3.jpg")));
        Assert.Contains(upload.Problems, p => p.Contains("IMG_3.jpg: it is not in Google Drive"));
    }

    [Fact]
    public async Task Files_already_in_Drive_are_moved_too()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        await upload.StartCommand.ExecuteAsync(null);
        Assert.Empty(_trash.Trashed);

        upload.ClearQueueCommand.Execute(null);
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.CancelAddCommand.Execute(null); // not asked: the earlier item was cleared
        Assert.Single(upload.Queue);
        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Library/Camera/IMG_3.jpg"), _temp.PathOf("Library/Camera")], _trash.Trashed);
        Assert.Single(_api.StartedUploads);
    }

    [Fact]
    public async Task Only_folders_the_move_emptied_go_to_the_trash_and_never_the_tabs_folder()
    {
        _temp.WriteImage("Library/Pixel 8/DCIM/Camera/2025/IMG_4.jpg", seed: 4);
        _temp.WriteBytes("Library/Pixel 8/DCIM/Thumbs.db", [1]); // Windows' own file: does not keep the folder
        Directory.CreateDirectory(_temp.PathOf("Library/Pixel 8/To sort")); // empty already: kept
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Library"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.False(Directory.Exists(_temp.PathOf("Library/Pixel 8/DCIM")));
        Assert.False(Directory.Exists(_temp.PathOf("Library/Camera")));
        Assert.True(Directory.Exists(_temp.PathOf("Library/Pixel 8/To sort")));
        Assert.True(Directory.Exists(_temp.PathOf("Library/Pixel 8"))); // it still holds "To sort"
        Assert.True(Directory.Exists(_temp.PathOf("Library")));
        // The deepest folders go first, so their parents are found empty after them.
        var trashed = _trash.Trashed.ToList();
        Assert.True(trashed.IndexOf(_temp.PathOf("Library/Pixel 8/DCIM/Camera/2025")) < trashed.IndexOf(_temp.PathOf("Library/Pixel 8/DCIM/Camera")));
        Assert.Contains(_temp.PathOf("Library/Pixel 8/DCIM"), trashed);
    }

    [Fact]
    public async Task A_queued_folder_left_empty_goes_too_unless_it_is_the_tabs_folder()
    {
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.False(Directory.Exists(_temp.PathOf("Library/Pixel 8")));
        Assert.EndsWith("2 file(s) (8 KB) and 2 emptied folder(s) moved to this computer's trash.", upload.Queue[0].StatusText);
    }

    [Fact]
    public async Task An_empty_folder_that_cannot_be_moved_is_reported()
    {
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        _trash.FailFor.Add(_temp.PathOf("Library/Camera"));
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.Contains(upload.Problems, p => p.Contains("Camera (folder): it is empty but could not be moved to the trash"));
        Assert.EndsWith("1 file(s) (4 KB) moved to this computer's trash. 1 folder(s) kept (see Problems).", upload.Queue[0].StatusText);
    }

    [Fact]
    public async Task A_hidden_file_that_keeps_a_folder_is_named()
    {
        var hidden = _temp.WriteBytes("Library/Camera/.nomedia", [0]);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.True(Directory.Exists(_temp.PathOf("Library/Camera")));
        Assert.Contains("Camera (folder): kept, because it still contains .nomedia (hidden).", upload.Problems);
    }

    [Fact]
    public async Task A_queued_folder_that_is_already_empty_goes_when_asked()
    {
        Directory.CreateDirectory(_temp.PathOf("Library/Leftover/Empty"));
        var (_, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Empty"), Drive(upload, "My Drive/Photos"), intoFolder: false);

        await upload.StartCommand.ExecuteAsync(null);
        await upload.ConfirmUploadCommand.ExecuteAsync(null);

        Assert.False(Directory.Exists(_temp.PathOf("Library/Leftover/Empty")));
        Assert.True(Directory.Exists(_temp.PathOf("Library/Leftover"))); // only the queued folder, not its parent
        Assert.EndsWith("0 file(s) (0 B) and 1 emptied folder(s) moved to this computer's trash.", upload.Queue[0].StatusText);
    }

    [Fact]
    public async Task The_option_is_remembered_with_the_queue()
    {
        var (drive, upload) = await CreateAsync();
        upload.RemoveAfterUploadDefault = true;
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"), intoFolder: false);
        upload.Queue[1].RemoveAfterUpload = false;

        var again = await OpenAsync(drive);

        Assert.True(again.RemoveAfterUploadDefault);
        Assert.Equal([true, false], again.Queue.Select(i => i.RemoveAfterUpload));
    }

    [Fact]
    public async Task A_file_changed_after_the_upload_is_kept()
    {
        var plan = await new DriveUploader(_journal).PlanAsync(
            _api, _temp.PathOf("Library/Camera"), new("12345", _api.Find("Photos")!.Id, "My Drive/Photos"));
        await new DriveUploader(_journal).RunAsync(plan);
        _temp.WriteImage("Library/Camera/IMG_3.jpg", seed: 33);

        var report = await new UploadedFilesRemover(_trash).RemoveAsync(plan);

        Assert.Equal(0, report.Moved);
        Assert.Empty(_trash.Trashed);
        Assert.Single(report.Kept);
    }

    [Fact]
    public async Task Uploaded_files_can_be_moved_to_the_trash_later_for_a_queued_folder()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        await upload.StartCommand.ExecuteAsync(null);
        Assert.Empty(_trash.Trashed);

        upload.SelectedQueueItem = upload.Queue[0];
        await upload.CleanUpCommand.ExecuteAsync(null);
        Assert.True(upload.IsConfirmingCleanUp);
        Assert.StartsWith("Move 2 file(s) (8 KB) in \"Library/Pixel 8\" to this computer's trash?", upload.CleanUpConfirmationText);
        Assert.Empty(_trash.Trashed);

        upload.CancelCleanUpCommand.Execute(null);
        Assert.Equal("Nothing was moved.", upload.StatusText);
        Assert.Empty(_trash.Trashed);

        await upload.CleanUpCommand.ExecuteAsync(null);
        await upload.ConfirmCleanUpCommand.ExecuteAsync(null);

        Assert.Equal("2 file(s) (8 KB) and 2 emptied folder(s) moved to this computer's trash.", upload.StatusText);
        Assert.Equal(4, _trash.Trashed.Count); // the photos, then DCIM and Pixel 8, left empty
        Assert.Contains("Folders that are left empty are moved to the trash too.", upload.CleanUpConfirmationText);
        Assert.DoesNotContain(Flatten(upload.LocalFolders, f => f.Children), f => f.Name == "Pixel 8");
    }

    [Fact]
    public async Task Without_a_queued_folder_the_folders_selected_in_the_trees_are_used()
    {
        var (drive, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        await upload.StartCommand.ExecuteAsync(null);

        var again = await OpenAsync(drive); // after a restart the finished folder is no longer queued
        Assert.Empty(again.Queue);
        Assert.False(again.CleanUpCommand.CanExecute(null));
        again.SelectedLocalFolder = Local(again, "Camera");
        again.SelectedDriveFolder = Drive(again, "My Drive/Photos");
        await again.CleanUpCommand.ExecuteAsync(null);
        await again.ConfirmCleanUpCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Library/Camera/IMG_3.jpg"), _temp.PathOf("Library/Camera")], _trash.Trashed);
    }

    [Fact]
    public async Task Nothing_is_moved_for_a_folder_that_is_not_in_Drive()
    {
        var (_, upload) = await CreateAsync();
        upload.SelectedLocalFolder = Local(upload, "Camera");
        upload.SelectedDriveFolder = Drive(upload, "My Drive/Backup");

        await upload.CleanUpCommand.ExecuteAsync(null);

        Assert.False(upload.IsConfirmingCleanUp);
        Assert.Equal("No photos or videos in \"Library/Camera\" are in My Drive/Backup, so nothing is moved.", upload.StatusText);
        Assert.Contains(upload.Problems, p => p.Contains("IMG_3.jpg: it is not in Google Drive"));
    }

    [Fact]
    public async Task A_file_changed_after_the_question_is_kept()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"), intoFolder: false);
        await upload.StartCommand.ExecuteAsync(null);
        upload.SelectedQueueItem = upload.Queue[0];
        await upload.CleanUpCommand.ExecuteAsync(null);
        _temp.WriteImage("Library/Pixel 8/DCIM/IMG_1.jpg", seed: 11);

        await upload.ConfirmCleanUpCommand.ExecuteAsync(null);

        Assert.Equal([_temp.PathOf("Library/Pixel 8/DCIM/IMG_2.jpg")], _trash.Trashed);
        Assert.StartsWith("1 file(s) (4 KB) moved to this computer's trash, 1 kept", upload.StatusText);
    }

    private sealed class FakePicker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }
}
