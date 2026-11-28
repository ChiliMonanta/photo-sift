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
        var upload = new UploadViewModel(new DriveUploader(_journal), _journal, drive, _picker);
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

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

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
    public async Task Check_counts_the_new_files_without_uploading()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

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
        upload.Drop(pixel, Drive(upload, "My Drive/Photos"));

        upload.Drop(pixel, Drive(upload, "My Drive/Backup"));

        Assert.True(upload.IsConfirmingAdd);
        Assert.Contains("is already in the queue (goes to My Drive/Photos/Pixel 8)", upload.AddWarningText);
        Assert.Contains("My Drive/Backup", upload.AddWarningText);
        Assert.Single(upload.Queue);

        upload.CancelAddCommand.Execute(null);
        Assert.False(upload.IsConfirmingAdd);
        Assert.Single(upload.Queue);

        upload.Drop(pixel, Drive(upload, "My Drive/Backup"));
        upload.ConfirmAddCommand.Execute(null);
        Assert.False(upload.IsConfirmingAdd);
        Assert.Equal(["My Drive/Photos/Pixel 8", "My Drive/Backup/Pixel 8"], upload.Queue.Select(i => i.Destination));
    }

    [Fact]
    public async Task A_folder_inside_or_around_a_queued_folder_asks_first()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

        upload.Drop(Local(upload, "DCIM"), Drive(upload, "My Drive/Backup"));
        Assert.Contains("is inside", upload.AddWarningText);

        upload.Drop(Local(upload, "Library"), Drive(upload, "My Drive/Photos/2024"));
        Assert.Contains("contains", upload.AddWarningText);
        Assert.Single(upload.Queue);

        // A folder that does not overlap is added without asking.
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos"));
        Assert.False(upload.IsConfirmingAdd);
        Assert.Equal(2, upload.Queue.Count);
    }

    [Fact]
    public async Task An_uploaded_folder_dropped_somewhere_else_asks_first()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));
        await upload.StartCommand.ExecuteAsync(null);

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Backup"));

        Assert.True(upload.IsConfirmingAdd);
        Assert.Contains("was uploaded to My Drive/Photos/Pixel 8", upload.AddWarningText);
    }

    [Fact]
    public async Task The_same_folder_and_place_is_not_queued_twice()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

        Assert.False(upload.IsConfirmingAdd);
        Assert.Single(upload.Queue);
        Assert.Contains("is already in the queue to go to My Drive/Photos", upload.StatusText);
    }

    [Fact]
    public async Task Several_folders_are_uploaded_one_after_the_other()
    {
        var (_, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Photos/2024"));

        await upload.StartCommand.ExecuteAsync(null);

        Assert.Equal("Upload finished: 3 uploaded.", upload.StatusText);
        Assert.Equal("My Drive/Photos/2024/Camera/IMG_3.jpg", _api.PathOf(_api.Find("IMG_3.jpg")!.Id));
        Assert.All(upload.Queue, i => Assert.True(i.IsFinished));

        upload.ClearFinishedCommand.Execute(null);
        Assert.Empty(upload.Queue);
    }

    [Fact]
    public async Task The_queue_is_remembered_until_it_is_uploaded()
    {
        var (drive, upload) = await CreateAsync();
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));
        upload.Drop(Local(upload, "Camera"), Drive(upload, "My Drive/Backup"));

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
        upload.Drop(Local(upload, "Pixel 8"), Drive(upload, "My Drive/Photos"));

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

    private sealed class FakePicker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) =>
            Task.FromResult(new FolderPickResult(Next, 0));
    }
}
