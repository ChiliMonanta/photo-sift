using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using PhotoSift.Core;
using PhotoSift.Core.Caching;
using PhotoSift.Core.Deletion;
using PhotoSift.Core.GoogleDrive;
using PhotoSift.Core.GoogleDrive.Auth;
using PhotoSift.Core.Hashing;
using PhotoSift.Core.Import;
using PhotoSift.Core.Scanning;
using PhotoSift.Core.Sorting;
using PhotoSift.Core.Sources;
using PhotoSift.Core.Storage;
using PhotoSift.Core.Upload;
using PhotoSift.Desktop.Platform;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;
using PhotoSift.Desktop.Views;

namespace PhotoSift.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var (cache, cacheWarning) = OpenHashCache();
            var window = new MainWindow { Title = AppInfo.WindowTitle };

            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var credentials = GoogleClientConfig.Resolve();
            var drive = new DriveConnection(
                credentials is null ? null : new GoogleOAuthClient(http, credentials),
                TokenStoreFactory.Create(),
                tokens => new DriveRestClient(http, tokens));
            var driveViewModel = new GoogleDriveViewModel(drive, (uri, _) => OpenBrowserAsync(window, uri));
            driveViewModel.Initialize();

            var sources = new FileSources(
                new LocalFileSource(new Md5FileHasher(), TrashServiceFactory.Create()), // reads every file on every scan
                new GoogleDriveFileSource(drive));

            var folderPicker = new FolderPicker(window);
            var (import, importWarning) = OpenImport(cache, folderPicker);
            Tips.Current.Remember(import?.Settings); // closed tips are remembered with the app's other settings
            var (uploadJournal, uploadWarning) = OpenUploadJournal();
            var systemThumbnails = SystemThumbnailsFactory.Create();

            // Where Organize puts photos (docs/storage-adapters.md): a folder on this computer, and Google Drive where supported.
            // The upload journal keys a Drive upload by the photo folder too, so a paused upload resumes.
            var sorter = new PhotoSorter(cache, TrashServiceFactory.Create());
            SortViewModel? organize = null;
            var driveTarget = driveViewModel.IsAvailable && uploadJournal is not null
                ? new GoogleDriveStorageTarget(drive, new DriveUploader(uploadJournal, hashCache: cache), () => organize?.Scope is { Length: > 0 } scope ? scope : null)
                : null;
            var targets = new StorageTargets(driveTarget is null ? [new LocalStorageTarget(sorter)] : [new LocalStorageTarget(sorter), driveTarget]);
            var sort = new SortViewModel(
                sorter, folderPicker, new ThumbnailLoader(sources, system: systemThumbnails), import?.Settings,
                uri => window.Launcher.LaunchUriAsync(uri), new FileLauncher(),
                inboxFolder: () => import?.DestinationFolder, // the Inbox in Organize: where phone imports land
                drive: driveViewModel.IsAvailable
                    ? new OrganizeDrive(drive, cache, new Md5FileHasher(), driveViewModel.ChooseFolderAsync, driveTarget, // the Drive folder in the tree
                        busy => driveViewModel.SetAppBusy(busy, "organize"))
                    : null,
                targets: targets);
            organize = sort;
            driveViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(GoogleDriveViewModel.IsConnected) or nameof(GoogleDriveViewModel.CanUpload))
                {
                    _ = sort.OnDriveConnectionChangedAsync();
                }
            };
            _ = sort.InitializeAsync();

            window.DataContext = new MainWindowViewModel(
                new DuplicateScanner(sources),
                new SafeDeleter(sources),
                folderPicker,
                new ThumbnailLoader(sources, system: systemThumbnails),
                cacheWarning ?? importWarning ?? uploadWarning,
                driveViewModel,
                import,
                sort,
                import?.Settings);

            window.RememberPlacement(import?.Settings);
            desktop.MainWindow = window;
            desktop.Exit += (_, _) =>
            {
                sort.RememberView(); // the open folders in Sort photos; saved before the settings are closed
                import?.Dispose();
                import?.Settings.Dispose();
                uploadJournal?.Dispose();
                (cache as IDisposable)?.Dispose();
                http.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Opens Google's sign-in page in the user's default browser (never an embedded web view).</summary>
    private static async Task OpenBrowserAsync(TopLevel window, Uri uri)
    {
        if (!await window.Launcher.LaunchUriAsync(uri))
        {
            throw new InvalidOperationException("The web browser could not be opened.");
        }
    }

    private static (ImportViewModel? Import, string? Warning) OpenImport(IHashCache cache, IFolderPicker folderPicker)
    {
        try
        {
            var settings = new SettingsDatabase(SettingsDatabase.DefaultPath);
            return (new ImportViewModel(new PhotoImporter(cache), settings, PhoneProviderFactory.Create(), folderPicker,
                new CopiedFilesRemover(), TrashServiceFactory.Create()), null);
        }
        catch (Exception ex)
        {
            return (null, $"Phone import is unavailable: PhotoSift's settings could not be opened. {ex.Message}");
        }
    }

    private static (UploadJournal? Journal, string? Warning) OpenUploadJournal()
    {
        try
        {
            return (new UploadJournal(UploadJournal.DefaultPath), null);
        }
        catch (Exception ex)
        {
            return (null, $"Uploading is unavailable: the upload journal could not be opened. {ex.Message}");
        }
    }

    private static (IHashCache Cache, string? Warning) OpenHashCache()
    {
        try
        {
            return (new SqliteHashCache(SqliteHashCache.DefaultPath), null);
        }
        catch (Exception ex)
        {
            return (NullHashCache.Instance, $"Hash cache could not be opened; scans will not reuse previous hashes. {ex.Message}");
        }
    }
}
