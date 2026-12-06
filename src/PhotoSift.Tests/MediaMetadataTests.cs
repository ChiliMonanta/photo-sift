using System.Buffers.Binary;
using System.Text;
using PhotoSift.Core.Metadata;

namespace PhotoSift.Tests;

/// <summary>Reading capture times and positions from generated JPEG (EXIF) and MP4/MOV files, and from file names.</summary>
public sealed class MediaMetadataTests : IDisposable
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // ---- JPEG / EXIF -------------------------------------------------------------------

    [Fact]
    public void A_jpeg_gives_its_capture_time_offset_and_position()
    {
        var jpeg = Jpeg(Exif.Build(littleEndian: true, Exif.Taken("2025:06:12 14:03:22", "+02:00"), Exif.Gps('N', 59, 19, 45.48, 'E', 18, 4, 6.96)));

        var metadata = Read(jpeg);

        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22), metadata.Taken!.DateTime);
        Assert.Equal(TimeSpan.FromHours(2), metadata.Taken.Offset);
        Assert.Equal(CaptureTimeSource.Exif, metadata.Taken.Source);
        Assert.Equal(new DateTimeOffset(2025, 6, 12, 12, 3, 22, TimeSpan.Zero), metadata.Taken.Instant);
        Assert.Equal(59.3293, metadata.Position!.Value.Latitude, 4);
        Assert.Equal(18.0686, metadata.Position.Value.Longitude, 4);
    }

    [Fact]
    public void Big_endian_exif_without_an_offset_gives_the_clock_time_only()
    {
        var jpeg = Jpeg(Exif.Build(littleEndian: false, Exif.Taken("2019:12:24 18:00:00", offset: null), gps: null));

        var metadata = Read(jpeg);

        Assert.Equal(new DateTime(2019, 12, 24, 18, 0, 0), metadata.Taken!.DateTime);
        Assert.Null(metadata.Taken.Offset);
        Assert.Null(metadata.Taken.Instant);
        Assert.Null(metadata.Position);
    }

    [Fact]
    public void Without_an_original_time_the_digitized_or_saved_time_is_used()
    {
        var digitized = Exif.Build(true, [Exif.Ascii(0x9004, "2020:01:02 03:04:05")], gps: null);
        var savedOnly = Exif.Build(true, [], gps: null, ifd0: [Exif.Ascii(0x0132, "2018:07:08 09:10:11")]);

        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5), Read(Jpeg(digitized)).Taken!.DateTime);
        Assert.Equal(new DateTime(2018, 7, 8, 9, 10, 11), Read(Jpeg(savedOnly)).Taken!.DateTime);
    }

    [Fact]
    public void South_and_west_are_negative_and_a_zero_position_or_date_counts_as_none()
    {
        var south = Read(Jpeg(Exif.Build(true, Exif.Taken("2024:02:03 10:00:00", null), Exif.Gps('S', 33, 52, 0, 'W', 70, 30, 0))));
        Assert.Equal(-33.8667, south.Position!.Value.Latitude, 4);
        Assert.Equal(-70.5, south.Position.Value.Longitude, 4);

        var zero = Read(Jpeg(Exif.Build(true, Exif.Taken("0000:00:00 00:00:00", null), Exif.Gps('N', 0, 0, 0, 'E', 0, 0, 0))));
        Assert.Null(zero.Taken);
        Assert.Null(zero.Position);
    }

    [Fact]
    public void Exif_after_other_segments_such_as_xmp_is_found()
    {
        var xmp = Segment(0xE1, Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0<x:xmpmeta/>"));
        var jpeg = Jpeg(Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", null), gps: null), before: xmp);

        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22), Read(jpeg).Taken!.DateTime);
    }

    [Fact]
    public void A_jpeg_without_exif_gives_nothing()
    {
        Assert.Equal(MediaMetadata.Empty, Read([0xFF, 0xD8, .. Segment(0xE0, new byte[14]), 0xFF, 0xDA, 0, 2, 0xFF, 0xD9]));
    }

    // ---- MP4 / MOV ---------------------------------------------------------------------------

    [Fact]
    public void An_android_mp4_gives_its_utc_time_in_the_local_zone_and_its_position()
    {
        var utc = new DateTime(2025, 6, 12, 12, 3, 22, DateTimeKind.Utc);
        var mp4 = Mp4.File("mp42", Mp4.Box("moov", Mp4.MovieHeader(utc), Mp4.Box("udta", Mp4.Xyz("+59.3293+018.0686/"))));

        var metadata = Read(mp4);

        Assert.Equal(new DateTime(2025, 6, 12, 13, 3, 22), metadata.Taken!.DateTime);
        Assert.Equal(TimeSpan.FromHours(1), metadata.Taken.Offset);
        Assert.Equal(CaptureTimeSource.VideoMetadata, metadata.Taken.Source);
        Assert.Equal(new DateTimeOffset(utc), metadata.Taken.Instant);
        Assert.Equal(new GeoPosition(59.3293, 18.0686), metadata.Position);
    }

    [Fact]
    public void An_iphone_mov_gives_its_local_creation_date_and_location_even_after_the_media_data()
    {
        var moov = Mp4.Box("moov",
            Mp4.MovieHeader(new DateTime(2025, 6, 12, 12, 0, 0, DateTimeKind.Utc), version: 1),
            Mp4.AppleMetadata(
                ("com.apple.quicktime.make", "Apple"),
                ("com.apple.quicktime.location.ISO6709", "-33.8688+151.2093+012.000/"),
                ("com.apple.quicktime.creationdate", "2025-06-12T22:03:22+1000")));
        var mov = Mp4.File("qt  ", Mp4.LargeBox("mdat", new byte[100_000]), moov);

        var metadata = Read(mov);

        Assert.Equal(new DateTime(2025, 6, 12, 22, 3, 22), metadata.Taken!.DateTime);
        Assert.Equal(TimeSpan.FromHours(10), metadata.Taken.Offset);
        Assert.Equal(new GeoPosition(-33.8688, 151.2093), metadata.Position);
    }

    [Fact]
    public void An_old_quicktime_file_without_ftyp_is_read()
    {
        var utc = new DateTime(2012, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var mov = Mp4.Concat(Mp4.Box("wide"), Mp4.Box("mdat", new byte[64]), Mp4.Box("moov", Mp4.MovieHeader(utc)));

        Assert.Equal(new DateTimeOffset(utc), Read(mov).Taken!.Instant);
    }

    [Fact]
    public void Heic_photos_and_unknown_files_give_nothing_for_now()
    {
        Assert.Equal(MediaMetadata.Empty, Read(Mp4.File("heic", Mp4.Box("meta", new byte[16]))));
        Assert.Equal(MediaMetadata.Empty, Read(Encoding.ASCII.GetBytes("\x89PNG\r\n\x1a\n and more")));
        Assert.Equal(MediaMetadata.Empty, Read([]));
    }

    [Fact]
    public void A_video_without_a_creation_time_gives_no_time()
    {
        var mp4 = Mp4.File("isom", Mp4.Box("moov", Mp4.MovieHeader(null)));
        Assert.Null(Read(mp4).Taken);
    }

    // ---- Damaged files ----------------------------------------------------------------------------

    public static TheoryData<string> Samples => ["jpeg", "mp4", "mov", "heic"];

    [Theory]
    [MemberData(nameof(Samples))]
    public void Truncated_or_damaged_files_never_throw(string sample)
    {
        var bytes = sample switch
        {
            "jpeg" => Jpeg(Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", "+02:00"), Exif.Gps('N', 59, 19, 45, 'E', 18, 4, 7),
                ifd0: [Exif.Ascii(0x010F, "Google"), Exif.Short(0x0112, 6)]), frame: (4032, 3024)),
            "mp4" => Mp4.File("mp42", Mp4.Box("moov", Mp4.MovieHeader(DateTime.UtcNow, timeScale: 600, duration: 6000),
                Mp4.Track(1920, 1080, rotated: true), Mp4.Box("udta", Mp4.Xyz("+59.3293+018.0686/")))),
            "heic" => Heic.File(Exif.Build(false, Exif.Taken("2025:06:12 14:03:22", "+02:00"), Exif.Gps('N', 59, 19, 45, 'E', 18, 4, 7)), rotation: 1),
            _ => Mp4.File("qt  ", Mp4.Box("moov", Mp4.MovieHeader(DateTime.UtcNow), Mp4.AppleMetadata(("com.apple.quicktime.creationdate", "2025-06-12T22:03:22+1000")))),
        };

        for (var length = 0; length < bytes.Length; length++)
        {
            Read(bytes[..length]);
        }

        var random = new Random(1);
        for (var round = 0; round < 3000; round++)
        {
            var damaged = (byte[])bytes.Clone();
            for (var i = random.Next(1, 4); i > 0; i--)
            {
                damaged[random.Next(damaged.Length)] = random.Next(3) switch { 0 => 0x00, 1 => 0xFF, _ => (byte)random.Next(256) };
            }

            Read(damaged);
        }
    }

    [Fact]
    public void Hostile_offsets_and_sizes_are_ignored()
    {
        // IFD pointers to themselves, past the end, and a huge entry count.
        var tiff = new byte[64];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 0xFFFF);
        WriteEntry(tiff, 10, 0x8769, 4, 1, 8);
        WriteEntry(tiff, 22, 0x8825, 4, 1, 0xFFFFFFF0);
        WriteEntry(tiff, 34, 0x9003, 2, 0xFFFFFFFF, 0);
        Assert.Equal(MediaMetadata.Empty, Read(Jpeg(tiff)));

        // A box claiming to be larger than the file, a zero-size box, and a 64-bit size past the end.
        Assert.Equal(MediaMetadata.Empty, Read(Mp4.Concat(Mp4.Box("ftyp", "mp42"u8.ToArray()), Header(0xFFFFFFF0, "moov"))));
        Assert.Equal(MediaMetadata.Empty, Read(Mp4.Concat(Mp4.Box("ftyp", "mp42"u8.ToArray()), Header(0, "moov"), Header(4, "mvhd"))));
        Assert.Equal(MediaMetadata.Empty, Read(Mp4.Concat(Mp4.Box("ftyp", "mp42"u8.ToArray()), Header(1, "moov"), [0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF])));
    }

    [Fact]
    public void Many_tiny_boxes_stop_after_a_limit()
    {
        static byte[] FileWith(int boxes) => Mp4.Concat(
            [Mp4.Box("ftyp", "mp42"u8.ToArray()), .. Enumerable.Repeat(Mp4.Box("free"), boxes), Mp4.Box("moov", Mp4.MovieHeader(DateTime.UtcNow))]);

        Assert.NotNull(Read(FileWith(100)).Taken);
        Assert.Null(Read(FileWith(200_000)).Taken); // The movie box is beyond the limit: given up, not read for ever.
    }

    // ---- Size, camera and length --------------------------------------------------------------

    [Fact]
    public void A_jpeg_gives_its_size_and_camera()
    {
        var tiff = Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", null), gps: null,
            ifd0: [Exif.Ascii(0x010F, "Google"), Exif.Ascii(0x0110, "Pixel 8")]);

        var metadata = Read(Jpeg(tiff, frame: (4032, 3024)));

        Assert.Equal((4032, 3024), (metadata.Width, metadata.Height));
        Assert.Equal("Google Pixel 8", metadata.Camera);
        Assert.Null(metadata.Duration);
    }

    [Theory]
    [InlineData(1, 4032, 3024)]
    [InlineData(3, 4032, 3024)]
    [InlineData(6, 3024, 4032)]
    [InlineData(8, 3024, 4032)]
    public void A_jpeg_turned_by_its_orientation_gives_the_size_as_shown(int orientation, int width, int height)
    {
        var tiff = Exif.Build(true, [], gps: null, ifd0: [Exif.Short(0x0112, (ushort)orientation)]);

        var metadata = Read(Jpeg(tiff, frame: (4032, 3024)));

        Assert.Equal((width, height), (metadata.Width, metadata.Height));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(8)]
    public void The_orientation_of_a_jpeg_is_read_for_its_preview(int orientation)
    {
        var tiff = Exif.Build(true, [], gps: null, ifd0: [Exif.Short(0x0112, (ushort)orientation)]);

        Assert.Equal(orientation, MediaMetadataReader.ReadOrientation(new MemoryStream(Jpeg(tiff, frame: (40, 30)))));
    }

    [Fact]
    public void A_photo_without_an_orientation_is_shown_as_stored()
    {
        Assert.Equal(1, MediaMetadataReader.ReadOrientation(new MemoryStream(Jpeg(Exif.Build(true, [], gps: null)))));
        Assert.Equal(1, MediaMetadataReader.ReadOrientation(new MemoryStream([0x89, 0x50, 0x4E, 0x47])));
        Assert.Equal(1, MediaMetadataReader.ReadOrientation(new MemoryStream([])));
    }

    [Theory]
    [InlineData("Apple", "iPhone 15 Pro", "Apple iPhone 15 Pro")]
    [InlineData("samsung", "SM-S911B", "samsung SM-S911B")]
    [InlineData("Canon", "Canon EOS R6", "Canon EOS R6")]
    [InlineData("", "Pixel 8", "Pixel 8")]
    [InlineData("NIKON", " ", "NIKON")]
    public void The_camera_name_does_not_repeat_the_make(string make, string model, string expected)
    {
        var tiff = Exif.Build(true, [], gps: null, ifd0: [Exif.Ascii(0x010F, make), Exif.Ascii(0x0110, model)]);
        Assert.Equal(expected, Read(Jpeg(tiff)).Camera);
    }

    [Fact]
    public void A_jpeg_without_exif_still_gives_its_size()
    {
        byte[] jpeg = [0xFF, 0xD8, .. Segment(0xE0, new byte[14]), .. Frame(640, 480), 0xFF, 0xDA, 0, 2, 0xFF, 0xD9];

        var metadata = Read(jpeg);

        Assert.Equal((640, 480), (metadata.Width, metadata.Height));
        Assert.Null(metadata.Taken);
    }

    [Fact]
    public void A_png_gives_its_size()
    {
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, .. BigEndian(1920), .. BigEndian(1080), 8, 6, 0, 0, 0];

        var metadata = Read(png);

        Assert.Equal((1920, 1080), (metadata.Width, metadata.Height));
        Assert.Null(metadata.Taken);
    }

    [Fact]
    public void A_video_gives_its_length_size_and_camera()
    {
        var moov = Mp4.Box("moov",
            Mp4.MovieHeader(new DateTime(2025, 6, 12, 12, 0, 0, DateTimeKind.Utc), timeScale: 600, duration: 600 * 83 + 300),
            Mp4.Track(1920, 1080, rotated: false),
            Mp4.AppleMetadata(("com.apple.quicktime.make", "Apple"), ("com.apple.quicktime.model", "iPhone 15 Pro")));

        var metadata = Read(Mp4.File("qt  ", moov));

        Assert.Equal(TimeSpan.FromSeconds(83.5), metadata.Duration);
        Assert.Equal((1920, 1080), (metadata.Width, metadata.Height));
        Assert.Equal("Apple iPhone 15 Pro", metadata.Camera);
    }

    [Fact]
    public void A_video_filmed_upright_gives_its_size_as_shown()
    {
        var moov = Mp4.Box("moov", Mp4.MovieHeader(DateTime.UtcNow, version: 1, timeScale: 1000, duration: 5000),
            Mp4.Track(0, 0, rotated: false), // a sound track first: no picture size
            Mp4.Track(1920, 1080, rotated: true));

        var metadata = Read(Mp4.File("mp42", moov));

        Assert.Equal((1080, 1920), (metadata.Width, metadata.Height));
        Assert.Equal(TimeSpan.FromSeconds(5), metadata.Duration);
    }

    [Fact]
    public void The_capture_time_can_be_worked_out_from_metadata_already_read()
    {
        var modified = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        Assert.Equal(CaptureTimeSource.FileName, MediaMetadataReader.CaptureTimeOf(MediaMetadata.Empty, "IMG_20200101_101010.jpg", modified, Stockholm).Source);
        var fromDate = MediaMetadataReader.CaptureTimeOf(MediaMetadata.Empty, "holiday.jpg", modified, Stockholm);
        Assert.Equal((CaptureTimeSource.FileModified, new DateTime(2021, 5, 6, 8, 8, 9)), (fromDate.Source, fromDate.DateTime));
    }

    // ---- HEIC ---------------------------------------------------------------------------------

    [Fact]
    public void A_heic_photo_gives_its_time_place_camera_and_size()
    {
        var tiff = Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", "+02:00"), Exif.Gps('N', 59, 19, 45.48, 'E', 18, 4, 6.96),
            ifd0: [Exif.Ascii(0x010F, "Apple"), Exif.Ascii(0x0110, "iPhone 15 Pro")]);

        var metadata = Read(Heic.File(tiff, size: (4032, 3024)));

        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22), metadata.Taken!.DateTime);
        Assert.Equal(TimeSpan.FromHours(2), metadata.Taken.Offset);
        Assert.Equal(CaptureTimeSource.Exif, metadata.Taken.Source);
        Assert.Equal(59.3293, metadata.Position!.Value.Latitude, 4);
        Assert.Equal("Apple iPhone 15 Pro", metadata.Camera);
        Assert.Equal((4032, 3024), (metadata.Width, metadata.Height));
    }

    [Fact]
    public void A_heic_photo_taken_upright_gives_its_size_as_shown_once()
    {
        // irot turns it a quarter; the EXIF orientation says the same and must not turn it back.
        var tiff = Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", null), gps: null, ifd0: [Exif.Short(0x0112, 6)]);

        var metadata = Read(Heic.File(tiff, size: (4032, 3024), rotation: 3));

        Assert.Equal((3024, 4032), (metadata.Width, metadata.Height));
    }

    [Fact]
    public void Exif_stored_inside_the_meta_box_is_read()
    {
        var tiff = Exif.Build(false, Exif.Taken("2024:12:24 18:00:00", null), gps: null);

        var metadata = Read(Heic.File(tiff, exifInItemData: true));

        Assert.Equal(new DateTime(2024, 12, 24, 18, 0, 0), metadata.Taken!.DateTime);
    }

    [Fact]
    public void A_heic_photo_without_exif_gives_its_size_only()
    {
        var metadata = Read(Heic.File(tiff: null, size: (1920, 1440)));

        Assert.Equal((1920, 1440), (metadata.Width, metadata.Height));
        Assert.Null(metadata.Taken);
        Assert.Null(metadata.Camera);
    }

    [Fact]
    public void Avif_and_other_heif_brands_are_read_the_same_way()
    {
        var tiff = Exif.Build(true, Exif.Taken("2025:01:02 03:04:05", null), gps: null);

        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5), Read(Heic.File(tiff, brand: "mif1")).Taken!.DateTime);
        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5), Read(Heic.File(tiff, brand: "avif")).Taken!.DateTime);
    }

    // ---- Better times: the time zone from the GPS time, fractions of a second -------------------

    [Fact]
    public void Without_an_offset_the_time_zone_is_worked_out_from_the_gps_time()
    {
        // 14:03:22 on the camera's clock, 12:03:10 UTC by GPS (fixed a few seconds before): UTC+02:00.
        var gps = Exif.Gps('N', 59, 19, 45, 'E', 18, 4, 7).Concat([Exif.Ascii(0x001D, "2025:06:12"), Exif.Rationals(0x0007, 12, 3, 10)]).ToArray();

        var metadata = Read(Jpeg(Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", null), gps)));

        Assert.Equal(TimeSpan.FromHours(2), metadata.Taken!.Offset);
        Assert.Equal(new DateTimeOffset(2025, 6, 12, 12, 3, 22, TimeSpan.Zero), metadata.Taken.Instant);
    }

    [Fact]
    public void An_offset_written_by_the_camera_wins_over_the_gps_time()
    {
        var gps = Exif.Gps('N', 59, 19, 45, 'E', 18, 4, 7).Concat([Exif.Ascii(0x001D, "2025:06:12"), Exif.Rationals(0x0007, 12, 3, 10)]).ToArray();

        var metadata = Read(Jpeg(Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", "+03:00"), gps)));

        Assert.Equal(TimeSpan.FromHours(3), metadata.Taken!.Offset);
    }

    [Theory]
    [InlineData("2025-06-12 14:03:22", "2025-06-12 12:03:10", 120)] // Stockholm, summer
    [InlineData("2025-06-12 17:33:22", "2025-06-12 12:03:20", 330)] // India
    [InlineData("2025-06-12 17:48:00", "2025-06-12 12:03:00", 345)] // Nepal
    [InlineData("2025-06-12 08:33:00", "2025-06-12 12:03:00", -210)] // Newfoundland
    [InlineData("2025-06-13 00:30:00", "2025-06-12 14:30:00", 600)] // Sydney, across midnight
    public void Gps_times_give_whole_quarter_hour_zones(string local, string utc, int minutes)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(TimeSpan.FromMinutes(minutes), ExifReader_OffsetFromGps(DateTime.Parse(local, culture), DateTime.Parse(utc, culture)));
    }

    [Theory]
    [InlineData("2025-06-12 14:03:22", "2025-06-12 11:43:00")] // 2 h 20 min: a stale fix, not a time zone
    [InlineData("2025-06-12 14:03:22", "2025-06-10 12:03:22")] // two days apart
    public void Gps_times_that_do_not_fit_a_time_zone_are_ignored(string local, string utc)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Null(ExifReader_OffsetFromGps(DateTime.Parse(local, culture), DateTime.Parse(utc, culture)));
    }

    [Fact]
    public void Fractions_of_a_second_keep_burst_photos_in_order()
    {
        Exif.Entry[] Burst(string fraction) => [.. Exif.Taken("2025:06:12 14:03:22", null), Exif.Ascii(0x9291, fraction)];

        var first = Read(Jpeg(Exif.Build(true, Burst("05"), gps: null))).Taken!.DateTime;
        var second = Read(Jpeg(Exif.Build(true, Burst("45"), gps: null))).Taken!.DateTime;

        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22, 50), first);
        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22, 450), second);
        Assert.True(first < second);
        Assert.Equal(new DateTime(2025, 6, 12, 14, 3, 22), Read(Jpeg(Exif.Build(true, Burst("abc"), gps: null))).Taken!.DateTime);
    }

    private static TimeSpan? ExifReader_OffsetFromGps(DateTime local, DateTime utc)
    {
        // Through a JPEG, as the reader sees it: the clock time without an offset, and the GPS time.
        var t = utc.TimeOfDay;
        var gps = Exif.Gps('N', 1, 0, 0, 'E', 1, 0, 0)
            .Concat([Exif.Ascii(0x001D, utc.ToString("yyyy':'MM':'dd", System.Globalization.CultureInfo.InvariantCulture)), Exif.Rationals(0x0007, t.Hours, t.Minutes, t.Seconds)])
            .ToArray();
        var taken = local.ToString("yyyy':'MM':'dd HH':'mm':'ss", System.Globalization.CultureInfo.InvariantCulture);
        return Read(Jpeg(Exif.Build(true, Exif.Taken(taken, null), gps))).Taken?.Offset;
    }

    // ---- File names and fallbacks -------------------------------------------------------------

    [Theory]
    [InlineData("IMG_20250612_140322.jpg", "2025-06-12 14:03:22")]
    [InlineData("PXL_20250612_140322123.jpg", "2025-06-12 14:03:22")]
    [InlineData("VID_20250612_140322.mp4", "2025-06-12 14:03:22")]
    [InlineData("20250612_140322.jpg", "2025-06-12 14:03:22")]
    [InlineData("Screenshot_2025-06-12-14-03-22.png", "2025-06-12 14:03:22")]
    [InlineData("signal-2025-06-12-140322.jpg", "2025-06-12 14:03:22")]
    [InlineData("WhatsApp Image 2025-06-12 at 14.03.22.jpeg", "2025-06-12 14:03:22")]
    [InlineData("IMG-20250612-WA0001.jpg", "2025-06-12")]
    [InlineData("VID-20250612-WA0003.mp4", "2025-06-12")]
    [InlineData("20250612_999999.jpg", "2025-06-12")]
    public void Dates_in_file_names_are_found(string fileName, string expected)
    {
        var time = FileNameDates.FromFileName(fileName)!;

        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), time.DateTime);
        Assert.Equal(expected.Length > 10, time.HasTimeOfDay);
        Assert.Equal(CaptureTimeSource.FileName, time.Source);
        Assert.Null(time.Offset);
    }

    [Theory]
    [InlineData("IMG_1234.jpg")]
    [InlineData("DSC00042.JPG")]
    [InlineData("FB_IMG_1591234567890.jpg")]
    [InlineData("photo_20251340.jpg")]
    [InlineData("scan_19850612.jpg")]
    [InlineData("202506121.jpg")]
    public void Names_without_a_valid_date_give_none(string fileName)
    {
        Assert.Null(FileNameDates.FromFileName(fileName));
    }

    [Fact]
    public void The_capture_time_falls_back_from_metadata_to_the_name_to_the_modified_date()
    {
        var withExif = _temp.WriteBytes("IMG_20200101_000000.jpg", Jpeg(Exif.Build(true, Exif.Taken("2025:06:12 14:03:22", null), gps: null)));
        var withName = _temp.WriteImage("IMG_20200101_101010.jpg", seed: 1);
        var plain = _temp.WriteImage("holiday.jpg", seed: 2);
        var modified = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(plain, modified);

        Assert.Equal(CaptureTimeSource.Exif, MediaMetadataReader.GetCaptureTime(withExif, Stockholm).Source);

        var fromName = MediaMetadataReader.GetCaptureTime(withName, Stockholm);
        Assert.Equal((CaptureTimeSource.FileName, new DateTime(2020, 1, 1, 10, 10, 10)), (fromName.Source, fromName.DateTime));

        var fromDate = MediaMetadataReader.GetCaptureTime(plain, Stockholm);
        Assert.Equal(CaptureTimeSource.FileModified, fromDate.Source);
        Assert.True(fromDate.IsUncertain);
        Assert.Equal(new DateTime(2021, 5, 6, 8, 8, 9), fromDate.DateTime);
        Assert.Equal(new DateTimeOffset(modified), fromDate.Instant);
    }

    [Fact]
    public void A_missing_file_is_reported()
    {
        Assert.Throws<FileNotFoundException>(() => MediaMetadataReader.Read(_temp.PathOf("missing.jpg")));
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    private static MediaMetadata Read(byte[] bytes) => MediaMetadataReader.Read(new MemoryStream(bytes), Stockholm);

    internal static byte[] Segment(byte marker, byte[] payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    /// <summary>A JPEG skeleton: SOI, JFIF, optional segments, EXIF, an optional frame header, then a tiny scan and EOI.</summary>
    internal static byte[] Jpeg(byte[] tiff, byte[]? before = null, (int Width, int Height)? frame = null) =>
    [
        0xFF, 0xD8,
        .. Segment(0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]),
        .. before ?? [],
        .. Segment(0xE1, [.. "Exif\0\0"u8, .. tiff]),
        .. Segment(0xDB, new byte[65]), // a quantization table, as in real files
        .. frame is { } f ? Frame(f.Width, f.Height) : [],
        0xFF, 0xDA, 0x00, 0x02, 0x12, 0x34, 0xFF, 0xD9,
    ];

    /// <summary>A baseline start-of-frame segment: precision, height, width, and three components.</summary>
    internal static byte[] Frame(int width, int height) =>
        Segment(0xC0, [8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);

    private static byte[] Header(uint size, string type) => [.. BigEndian(size), .. Encoding.Latin1.GetBytes(type)];

    private static byte[] BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static void WriteEntry(byte[] tiff, int at, ushort tag, ushort type, uint count, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(at), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(at + 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(at + 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(at + 8), value);
    }

    /// <summary>Builds EXIF (TIFF) blocks: IFD0, an Exif IFD, and an optional GPS IFD.</summary>
    internal static class Exif
    {
        public sealed record Entry(ushort Tag, ushort Type, uint Count, Func<bool, byte[]> Value);

        public static Entry Ascii(ushort tag, string text) =>
            new(tag, 2, (uint)text.Length + 1, _ => [.. Encoding.ASCII.GetBytes(text), 0]);

        public static Entry Short(ushort tag, ushort value) => new(tag, 3, 1, little =>
        {
            var bytes = new byte[2];
            Write16(bytes, 0, value, little);
            return bytes;
        });

        public static Entry[] Taken(string dateTime, string? offset) =>
            offset is null ? [Ascii(0x9003, dateTime)] : [Ascii(0x9003, dateTime), Ascii(0x9011, offset)];

        public static Entry[] Gps(char latRef, double latDeg, double latMin, double latSec, char lonRef, double lonDeg, double lonMin, double lonSec) =>
        [
            Ascii(0x0001, latRef.ToString()),
            Rationals(0x0002, latDeg, latMin, latSec),
            Ascii(0x0003, lonRef.ToString()),
            Rationals(0x0004, lonDeg, lonMin, lonSec),
        ];

        public static Entry Rationals(ushort tag, params double[] values) => new(tag, 5, (uint)values.Length, little =>
        {
            var bytes = new byte[values.Length * 8];
            for (var i = 0; i < values.Length; i++)
            {
                Write32(bytes, i * 8, (uint)Math.Round(values[i] * 100), little);
                Write32(bytes, (i * 8) + 4, 100, little);
            }

            return bytes;
        });

        public static byte[] Build(bool littleEndian, Entry[] exif, Entry[]? gps, Entry[]? ifd0 = null)
        {
            ifd0 ??= [];
            var pointerTags = gps is null ? new ushort[] { 0x8769 } : [0x8769, 0x8825];
            var ifd0Count = ifd0.Length + pointerTags.Length;

            var output = new List<byte>(new byte[8]);
            var ifd0Start = 8;
            var exifStart = ifd0Start + IfdSize(ifd0Count, ifd0, littleEndian);
            var gpsStart = exifStart + IfdSize(exif.Length, exif, littleEndian);

            var ifd0Entries = ifd0.Concat(pointerTags.Select(tag =>
                new Entry(tag, 4, 1, little => Bytes32((uint)(tag == 0x8769 ? exifStart : gpsStart), little)))).ToArray();
            WriteIfd(output, ifd0Entries, littleEndian);
            WriteIfd(output, exif, littleEndian);
            if (gps is not null)
            {
                WriteIfd(output, gps, littleEndian);
            }

            var bytes = output.ToArray();
            bytes[0] = bytes[1] = (byte)(littleEndian ? 'I' : 'M');
            Write16(bytes, 2, 42, littleEndian);
            Write32(bytes, 4, (uint)ifd0Start, littleEndian);
            return bytes;
        }

        private static int IfdSize(int count, Entry[] entries, bool little) =>
            2 + (count * 12) + 4 + entries.Sum(e => Padded(e.Value(little).Length));

        private static int Padded(int length) => length <= 4 ? 0 : length + (length % 2);

        private static void WriteIfd(List<byte> output, Entry[] entries, bool little)
        {
            var start = output.Count;
            var dataAt = start + 2 + (entries.Length * 12) + 4;
            var table = new byte[2 + (entries.Length * 12) + 4];
            var data = new List<byte>();
            Write16(table, 0, (ushort)entries.Length, little);
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                var value = entry.Value(little);
                var at = 2 + (i * 12);
                Write16(table, at, entry.Tag, little);
                Write16(table, at + 2, entry.Type, little);
                Write32(table, at + 4, entry.Count, little);
                if (value.Length <= 4)
                {
                    value.CopyTo(table, at + 8);
                }
                else
                {
                    Write32(table, at + 8, (uint)(dataAt + data.Count), little);
                    data.AddRange(value);
                    if (value.Length % 2 == 1)
                    {
                        data.Add(0);
                    }
                }
            }

            output.AddRange(table);
            output.AddRange(data);
        }

        private static byte[] Bytes32(uint value, bool little)
        {
            var bytes = new byte[4];
            Write32(bytes, 0, value, little);
            return bytes;
        }

        private static void Write16(byte[] bytes, int at, ushort value, bool little)
        {
            if (little)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at), value);
            }
        }

        private static void Write32(byte[] bytes, int at, uint value, bool little)
        {
            if (little)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), value);
            }
        }
    }

    /// <summary>Builds MP4/QuickTime boxes.</summary>
    internal static class Mp4
    {
        public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        public static byte[] Box(string type, params byte[][] contents)
        {
            var payload = Concat(contents);
            return Concat(Header((uint)(payload.Length + 8), type), payload);
        }

        public static byte[] LargeBox(string type, byte[] payload)
        {
            var size = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(size, (ulong)payload.Length + 16);
            return Concat(Header(1, type), size, payload);
        }

        public static byte[] File(string brand, params byte[][] boxes) =>
            Concat([Box("ftyp", Encoding.Latin1.GetBytes(brand), new byte[4], Encoding.Latin1.GetBytes(brand)), .. boxes]);

        public static byte[] MovieHeader(DateTime? createdUtc, int version = 0, uint timeScale = 0, ulong duration = 0)
        {
            var seconds = createdUtc is { } utc ? (ulong)(utc - new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds : 0;
            var payload = new byte[version == 1 ? 112 : 100];
            payload[0] = (byte)version;
            if (version == 1)
            {
                BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(4), seconds);
                BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(12), seconds);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(20), timeScale);
                BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(24), duration);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), (uint)seconds);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), (uint)seconds);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(12), timeScale);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), (uint)duration);
            }

            return Box("mvhd", payload);
        }

        public static byte[] Xyz(string iso6709)
        {
            var text = Encoding.UTF8.GetBytes(iso6709);
            var payload = new byte[4 + text.Length];
            BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)text.Length);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), 0x15C7);
            text.CopyTo(payload, 4);
            return Box("©xyz", payload);
        }

        /// <summary>A track with a version 0 track header: its matrix (turned a quarter when rotated) and size.</summary>
        public static byte[] Track(int width, int height, bool rotated)
        {
            var payload = new byte[84];
            const int one = 0x00010000;
            int[] matrix = rotated ? [0, one, 0, -one, 0, 0, 0, 0, 0x40000000] : [one, 0, 0, 0, one, 0, 0, 0, 0x40000000];
            for (var i = 0; i < 9; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(40 + (i * 4)), matrix[i]);
            }

            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(76), (uint)width << 16);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(80), (uint)height << 16);
            return Box("trak", Box("tkhd", payload), Box("mdia", new byte[8]));
        }

        /// <summary>QuickTime metadata: moov/meta with hdlr, keys and ilst (not a full box).</summary>
        public static byte[] AppleMetadata(params (string Key, string Value)[] items)
        {
            var hdlr = Box("hdlr", new byte[8], "mdta"u8.ToArray(), new byte[13]);
            var keys = Box("keys", new byte[4], BigEndian((uint)items.Length),
                Concat(items.Select(i => Box("mdta", Encoding.UTF8.GetBytes(i.Key))).ToArray()));
            var list = Box("ilst", items.Select((item, index) =>
            {
                var data = Box("data", BigEndian(1), new byte[4], Encoding.UTF8.GetBytes(item.Value));
                return Concat(BigEndian((uint)data.Length + 8 + 0), BigEndian((uint)index + 1), data);
            }).ToArray());
            return Box("meta", hdlr, keys, list);
        }
    }

    /// <summary>Builds HEIF photos: ftyp, a meta box (hdlr, pitm, iinf, iloc, iprp, optional idat), and mdat.</summary>
    internal static class Heic
    {
        public static byte[] File(byte[]? tiff, (int Width, int Height)? size = null, int rotation = 0, bool exifInItemData = false, string brand = "heic")
        {
            size ??= (4032, 3024);
            byte[] exifItem = tiff is null ? [] : [.. BigEndian(6), .. "Exif\0\0"u8, .. tiff];
            var ftyp = Mp4.Box("ftyp", Encoding.Latin1.GetBytes(brand), new byte[4], "mif1"u8.ToArray(), Encoding.Latin1.GetBytes(brand));
            byte[] imageData = new byte[64];

            byte[] Meta(uint exifOffset)
            {
                var hdlr = Mp4.Box("hdlr", new byte[8], "pict"u8.ToArray(), new byte[13]);
                var pitm = Mp4.Box("pitm", [0, 0, 0, 0, 0, 1]);
                var infes = new List<byte[]> { Infe(1, "hvc1") };
                if (tiff is not null)
                {
                    infes.Add(Infe(2, "Exif"));
                }

                var iinf = Mp4.Box("iinf", [0, 0, 0, 0, 0, (byte)infes.Count, .. Mp4.Concat([.. infes])]);
                var parts = new List<byte[]> { hdlr, pitm, iinf };
                if (tiff is not null)
                {
                    // Version 1: 4-byte offsets and lengths, no base offset or index; one item with one extent.
                    byte[] iloc = [1, 0, 0, 0, 0x44, 0x00, 0, 1, 0, 2, 0, (byte)(exifInItemData ? 1 : 0), 0, 0, 0, 1,
                        .. BigEndian(exifOffset), .. BigEndian((uint)exifItem.Length)];
                    parts.Add(Mp4.Box("iloc", iloc));
                }

                var properties = new List<byte[]> { Mp4.Box("ispe", [0, 0, 0, 0, .. BigEndian((uint)size.Value.Width), .. BigEndian((uint)size.Value.Height)]) };
                if (rotation != 0)
                {
                    properties.Add(Mp4.Box("irot", [(byte)rotation]));
                }

                byte[] associations = [.. Enumerable.Range(1, properties.Count).Select(i => (byte)(0x80 | i))];
                var ipma = Mp4.Box("ipma", [0, 0, 0, 0, .. BigEndian(1), 0, 1, (byte)associations.Length, .. associations]);
                parts.Add(Mp4.Box("iprp", Mp4.Box("ipco", [.. properties.SelectMany(b => b)]), ipma));
                if (exifInItemData && tiff is not null)
                {
                    parts.Add(Mp4.Box("idat", exifItem));
                }

                return Mp4.Box("meta", [0, 0, 0, 0, .. Mp4.Concat([.. parts])]);
            }

            if (exifInItemData || tiff is null)
            {
                return Mp4.Concat(ftyp, Meta(0), Mp4.Box("mdat", imageData));
            }

            var offset = (uint)(ftyp.Length + Meta(0).Length + 8);
            return Mp4.Concat(ftyp, Meta(offset), Mp4.Box("mdat", exifItem, imageData));
        }

        private static byte[] Infe(ushort id, string type) =>
            Mp4.Box("infe", [2, 0, 0, 0, (byte)(id >> 8), (byte)id, 0, 0, .. Encoding.Latin1.GetBytes(type), 0]);
    }
}
