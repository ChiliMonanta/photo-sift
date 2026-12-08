using System.Buffers.Binary;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PhotoSift.Core;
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
using PhotoSift.Desktop;
using PhotoSift.Desktop.Services;
using PhotoSift.Desktop.ViewModels;
using PhotoSift.Desktop.Views;
using SkiaSharp;

namespace PhotoSift.Tests;

/// <summary>
/// Makes the README's screenshots (docs/images): the real window, rendered without a screen, from generated pictures
/// on a demo drive letter (<c>P:</c>, a <c>subst</c> of an empty temporary folder) and a simulated Google account
/// (user@example.com), so they never show personal paths or photos. Runs only on Windows and only when the
/// PHOTOSIFT_SCREENSHOTS environment variable names the folder to write them to; otherwise it does nothing.
/// <code>
/// $env:PHOTOSIFT_SCREENSHOTS = "$PWD\docs\images"; dotnet test src/PhotoSift.Tests --filter ReadmeScreenshots
/// </code>
/// </summary>
public sealed class ReadmeScreenshots
{
    private const string Drive = @"P:\";
    private const int Width = 1280;
    private const int Height = 940;

    [Fact]
    public async Task Make_the_README_screenshots()
    {
        var output = Environment.GetEnvironmentVariable("PHOTOSIFT_SCREENSHOTS");
        if (string.IsNullOrEmpty(output) || !OperatingSystem.IsWindows())
        {
            return; // only when asked for
        }

        Assert.False(Directory.Exists(Drive), "P: is in use; the screenshots need it as a demo drive.");
        Directory.CreateDirectory(output);
        using var temp = new TempFolder();
        var demo = temp.PathOf("demo");
        Directory.CreateDirectory(demo);
        Subst($"P: \"{demo}\"");
        try
        {
            var drive = DemoFiles.Write();
            using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));
            await session.Dispatch(() => MakeAsync(output, temp, drive), CancellationToken.None);
        }
        finally
        {
            Subst("P: /D");
        }
    }

    private static async Task<bool> MakeAsync(string output, TempFolder temp, FakeDriveApi api)
    {
        // English numbers and dates, whatever this computer uses.
        var english = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture = english;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = english;

        using var settings = new SettingsDatabase(temp.PathOf("settings.db"));
        using var journal = new UploadJournal(temp.PathOf("upload.db"));
        settings.SetSetting("sort.library", @"P:\Pictures");
        var picker = new Picker();

        // A simulated Google account, connected with permission to upload.
        var store = new FakeTokenStore { Saved = new StoredDriveAccount("demo", api.Account.PermissionId, "user@example.com", GoogleOAuthClient.Scope) };
        var connection = new DriveConnection(
            new GoogleOAuthClient(new HttpClient(), new OAuthClientCredentials("demo.apps.googleusercontent.com", "demo")), store, _ => api);
        connection.Restore();
        var sources = new FileSources(
            new LocalFileSource(new Md5FileHasher(), trash: new FakeTrashService()),
            new GoogleDriveFileSource(connection));

        using var import = new ImportViewModel(new PhotoImporter(freeSpaceOf: _ => null), settings, new Phone(), picker);
        picker.Next = [@"P:\Inbox"];
        import.ChangeDestinationCommand.Execute(null);
        var photosId = api.Items.Single(i => i.Name == "Photos" && i.IsFolder).Id;
        var sort = new SortViewModel(new PhotoSorter(new FakeTrashService()), picker, new ThumbnailLoader(sources), settings,
            inboxFolder: () => @"P:\Inbox",
            drive: new OrganizeDrive(connection, new Md5FileHasher(),
                _ => Task.FromResult<DriveFolderChoice?>(new DriveFolderChoice(api.Account.PermissionId, photosId, "My Drive/Photos")),
                new GoogleDriveStorageTarget(connection, new DriveUploader(journal), () => @"P:\Pictures")));
        var vm = new MainWindowViewModel(new DuplicateScanner(sources), new SafeDeleter(sources), picker, new ThumbnailLoader(sources),
            drive: new GoogleDriveViewModel(connection, (_, _) => Task.CompletedTask), import: import, sort: sort, settings: settings,
            updates: new UpdatesViewModel(null, "0.1.0"));

        // 1. Import from phone: a phone with new photos, some imported before.
        await import.RefreshPhonesCommand.ExecuteAsync(null);
        await import.CheckCommand.ExecuteAsync(null);
        await ShootAsync(vm, 0, Path.Combine(output, "import-from-phone.png"));

        // 2. Find duplicates: the photo library as master folder, a phone backup and downloads with copies.
        vm.Folders.Add(@"P:\Pictures");
        vm.Folders.Add(@"P:\Phone backup");
        vm.Folders.Add(@"P:\Downloads");
        vm.MasterFolders.Add(@"P:\Pictures");
        await vm.ScanCommand.ExecuteAsync(null);
        await ShootAsync(vm, 1, Path.Combine(output, "find-duplicates.png"));

        // 3. Organize: the Inbox, the photo folder and the Google Drive folder, with favorites and photos queued.
        await sort.InitializeAsync();
        await sort.PhotosTask;
        await sort.ChangeDriveFolderCommand.ExecuteAsync(null);
        await sort.DriveTask;
        sort.ToggleFavorite(Local(sort, "Christmas"));
        sort.ToggleFavorite(Local(sort, "Kids"));
        await SelectAsync(sort, sort.Inbox!);
        await sort.DropAsync(Local(sort, "Kids"), sort.Photos.Where(p => p.FileName == "IMG_2044.jpg").ToList());
        var summer = sort.Folders.SelectMany(Walk).Single(f => f.IsDrive && f.DriveRelative == "2025/Summer");
        await sort.DropAsync(summer, sort.Photos.Take(3).ToList());
        await SelectAsync(sort, sort.Inbox!);
        sort.ClickPhoto(sort.Photos[2], ctrl: false, shift: false);
        await ShootAsync(vm, 2, Path.Combine(output, "organize.png"));

        // 4. Run queue: the review before anything is moved or sent.
        await sort.ReviewUploadCommand.ExecuteAsync(null);
        await ShootAsync(vm, 2, Path.Combine(output, "organize-run-queue.png"));
        sort.CancelUploadCommand.Execute(null);
        return true;
    }

    private static async Task ShootAsync(MainWindowViewModel vm, int tab, string file)
    {
        var window = new MainWindow { Width = Width, Height = Height, DataContext = vm };
        vm.SelectedTabIndex = tab;
        window.Show();
        for (var i = 0; i < 40; i++) // previews load in the background
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(50);
        }

        window.CaptureRenderedFrame()!.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        window.Close();
    }

    private static IEnumerable<SortFolderViewModel> Walk(SortFolderViewModel f) => f.Children.SelectMany(Walk).Prepend(f);

    private static SortFolderViewModel Local(SortViewModel vm, string name) =>
        vm.Folders.SelectMany(Walk).First(f => !f.IsDrive && !f.IsSpecial && f.Name == name);

    private static async Task SelectAsync(SortViewModel vm, SortFolderViewModel folder)
    {
        vm.SelectedFolder = folder;
        await vm.PhotosTask;
    }

    private static void Subst(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("subst", arguments) { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
    }

    /// <summary>The demo library on P:, the phone's photos, and the Google Drive folder (with real previews).</summary>
    private static class DemoFiles
    {
        public static FakeDriveApi Write()
        {
            var seed = 100;
            var day = new DateTime(2025, 6, 12, 9, 15, 0);
            string Picture(string path, int when = 0, bool exif = false)
            {
                var taken = day.AddMinutes(when * 37);
                var bytes = Landscape.Jpeg(seed++, exif ? taken : null);
                var full = Path.Combine(Drive, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
                File.SetLastWriteTime(full, exif ? taken : day.AddDays(-seed)); // as a camera leaves them
                return full;
            }

            void Copy(string from, string to)
            {
                var full = Path.Combine(Drive, to);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.Copy(from, full);
                File.SetLastWriteTime(full, File.GetLastWriteTime(from));
            }

            // The photo library.
            var rome = Enumerable.Range(1, 4).Select(i => Picture($@"Pictures\2023\Rome\IMG_{4100 + i}.jpg")).ToList();
            var summer = Enumerable.Range(1, 5).Select(i => Picture($@"Pictures\2024\Summer\IMG_{5200 + i}.jpg")).ToList();
            var christmas = Enumerable.Range(1, 3).Select(i => Picture($@"Pictures\2024\Christmas\IMG_{6300 + i}.jpg")).ToList();
            Picture(@"Pictures\Kids\IMG_7001.jpg");
            Picture(@"Pictures\Kids\IMG_7002.jpg");
            Directory.CreateDirectory(Path.Combine(Drive, @"Pictures\2025\Summer"));

            // Copies elsewhere: a phone backup and downloads.
            Copy(rome[0], @"Phone backup\DCIM\IMG_4101.jpg");
            Copy(rome[1], @"Phone backup\DCIM\IMG_4102 (1).jpg");
            Copy(summer[0], @"Phone backup\DCIM\beach.jpg");
            Copy(summer[2], @"Downloads\IMG_5203.jpg");
            Copy(christmas[1], @"Downloads\christmas-tree.jpg");
            Copy(christmas[1], @"Phone backup\DCIM\IMG_6302.jpg");
            Picture(@"Downloads\wallpaper.jpg");

            // The phone: imported before (also in the Inbox), and new.
            for (var i = 0; i < 18; i++)
            {
                var name = $"IMG_{2041 + i}.jpg";
                var onPhone = Picture($@"phone\DCIM\Camera\{name}", i, exif: true);
                if (i < 12)
                {
                    Copy(onPhone, $@"Inbox\Pixel 8\DCIM\Camera\{name}");
                }
            }

            // Google Drive: My Drive/Photos/{2023/Rome, 2024/Summer, 2025/Summer}.
            var api = new FakeDriveApi { ContentsAsThumbnails = true };
            var photos = api.AddFolder("Photos");
            var y2023 = api.AddFolder("2023", photos);
            var y2024 = api.AddFolder("2024", photos);
            var y2025 = api.AddFolder("2025", photos);
            var driveRome = api.AddFolder("Rome", y2023);
            api.AddFolder("Summer", y2024);
            var driveSummer = api.AddFolder("Summer", y2025);
            foreach (var file in rome)
            {
                api.AddFile(Path.GetFileName(file), driveRome, File.ReadAllBytes(file));
            }

            api.AddFile("IMG_1988.jpg", driveSummer, Landscape.Jpeg(seed++, null));
            api.AddFile("IMG_1989.jpg", driveSummer, Landscape.Jpeg(seed++, null));
            return api;
        }
    }

    /// <summary>Generated landscape pictures: sky, sun, hills and a field, different for every seed.</summary>
    private static class Landscape
    {
        private static readonly (SKColor Top, SKColor Bottom)[] Skies =
        [
            (new(0x3B, 0x82, 0xC4), new(0xA8, 0xD8, 0xF0)), (new(0xF2, 0x8C, 0x5A), new(0xFB, 0xD2, 0x8C)),
            (new(0x1E, 0x2A, 0x5A), new(0x6A, 0x5A, 0x9C)), (new(0x7F, 0xB8, 0xE0), new(0xE8, 0xF4, 0xFA)),
            (new(0xE0, 0x6C, 0x4C), new(0xF6, 0xC1, 0x6E)),
        ];

        private static readonly SKColor[] Hills =
        [
            new(0x4E, 0x7D, 0x4A), new(0x3B, 0x63, 0x3A), new(0x6B, 0x8F, 0x5A), new(0x5A, 0x6E, 0x7A), new(0x8A, 0x7A, 0x4A),
        ];

        public static byte[] Jpeg(int seed, DateTime? taken)
        {
            const int w = 1200, h = 900;
            var random = new Random(seed);
            using var surface = SKSurface.Create(new SKImageInfo(w, h));
            var canvas = surface.Canvas;
            var (top, bottom) = Skies[random.Next(Skies.Length)];
            using (var sky = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(0, h * 0.7f), [top, bottom], SKShaderTileMode.Clamp) })
            {
                canvas.DrawRect(0, 0, w, h, sky);
            }

            using (var sun = new SKPaint { Color = new SKColor(0xFF, 0xD5, 0x4A), IsAntialias = true })
            {
                canvas.DrawCircle(random.Next(150, w - 150), random.Next(90, 260), random.Next(45, 80), sun);
            }

            for (var layer = 0; layer < 3; layer++)
            {
                var baseY = h * (0.45f + layer * 0.12f);
                using var path = new SKPath();
                path.MoveTo(0, h);
                var phase = random.NextDouble() * Math.PI * 2;
                var height = 40 + random.Next(60);
                for (var x = 0; x <= w; x += 20)
                {
                    path.LineTo(x, baseY - (float)(height * (0.6 * Math.Sin(x / 180.0 + phase) + 0.4 * Math.Sin(x / 67.0 + phase * 2))));
                }

                path.LineTo(w, h);
                path.Close();
                using var paint = new SKPaint { Color = Hills[(seed + layer) % Hills.Length], IsAntialias = true };
                canvas.DrawPath(path, paint);
            }

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            var jpeg = data.ToArray();
            return taken is { } when ? WithExif(jpeg, when) : jpeg;
        }

        /// <summary>Adds EXIF after the start-of-image marker: when it was taken, the camera, and where.</summary>
        private static byte[] WithExif(byte[] jpeg, DateTime taken)
        {
            var tiff = MediaMetadataTests.Exif.Build(true,
                MediaMetadataTests.Exif.Taken(taken.ToString("yyyy:MM:dd HH:mm:ss"), "+02:00"),
                MediaMetadataTests.Exif.Gps('N', 59, 19, 45.48, 'E', 18, 4, 6.96),
                [MediaMetadataTests.Exif.Ascii(0x010F, "Google"), MediaMetadataTests.Exif.Ascii(0x0110, "Pixel 8")]);
            byte[] payload = [.. "Exif\0\0"u8, .. tiff];
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(payload.Length + 2));
            return [0xFF, 0xD8, 0xFF, 0xE1, .. length, .. payload, .. jpeg.AsSpan(2)];
        }
    }

    private sealed class Phone : IPhoneProvider
    {
        public string? UnavailableReason => null;

        public Task<IReadOnlyList<PhoneInfo>> GetPhonesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PhoneInfo>>([new PhoneInfo("usb#1", "Pixel 8", "Google Pixel 8")]);

        public Task<IImportSource> OpenAsync(PhoneInfo phone, CancellationToken cancellationToken) =>
            Task.FromResult<IImportSource>(new Named(new FolderImportSource(@"P:\phone"), phone.Name));

        private sealed class Named(FolderImportSource inner, string name) : IImportSource
        {
            public string Id => "phone:" + name;

            public string DisplayName => name;

            public IAsyncEnumerable<ImportItem> EnumerateAsync(IProgress<int>? found, CancellationToken cancellationToken) =>
                inner.EnumerateAsync(found, cancellationToken);

            public Task<Stream> OpenReadAsync(ImportItem item, CancellationToken cancellationToken) => inner.OpenReadAsync(item, cancellationToken);

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class Picker : IFolderPicker
    {
        public IReadOnlyList<string> Next { get; set; } = [];

        public Task<FolderPickResult> PickFoldersAsync(string title, bool allowMultiple) => Task.FromResult(new FolderPickResult(Next, 0));
    }
}

/// <summary>The app as the screenshots render it: PhotoSift's own styles and fonts, drawn with Skia, without a screen.</summary>
public static class ScreenshotApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();
}
