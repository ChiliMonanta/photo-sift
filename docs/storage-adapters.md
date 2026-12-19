# Storage adapters (Organize targets) — implementation spec

Status: stage 1 of the storage plan is done (all six steps of §8). The types this plan names as today's code (`DriveListing`, `DriveMirror`, `DrivePairing`, `DriveUploader.PlanAsync`) are gone: Drive's folder reading is part of `GoogleDriveStorageTarget`, the Inbox marks use `StorageMirror`, and the Drive folder in Organize is a `StorageRoot`. `DriveUploader` remains as the Drive target's upload engine.
Scope: the **local folder** adapter and the **Google Drive** adapter.
Later adapters (OneDrive, AWS S3, Dropbox) must fit the same interface without changing it.

`SPEC.md` stays the source of truth for product behavior. This document only describes **how** the code is restructured.

---

## 1. Goal

Organize (SPEC §12) currently talks to two destinations through unrelated code paths:

| Destination | Today |
| :--- | :--- |
| Folder on this computer (incl. a NAS mounted in the file system) | `PhotoSorter.Move` / `CreateFolder`, `OutboxItem.MoveTo` |
| Google Drive folder | `DriveListing`, `DriveMirror`, `DriveUploader.PlanFilesAsync` / `RunAsync`, `OutboxItem.DriveFolder` + `DriveRoot`, `DrivePairing` |

Stage 1 puts both behind one interface, `IStorageTarget`, so that:

* `Outbox`, the question, and running the queue work on "a target", not on "local or Drive".
* A new provider is one new adapter class plus its tests, with no changes to Organize.

### Non-goals in stage 1

* **No behavior change.** Everything in SPEC §10–§12 works exactly as before, and all existing tests stay green.
* **No new providers and no UI changes.**
* **No third-party libraries** (project decision). REST calls and hash algorithms are written in-house.
* **No extra hash files or sidecars.** Identity is decided by computing the provider's own hash locally and comparing it with the hash the provider reports.

---

## 2. Relationship to `IFileSource`

`IFileSource` (Core/Sources) is the **read and delete side** used by Find duplicates: enumerate, hash, verify, and trash. It stays as it is.

`IStorageTarget` is the **write side** used by Organize: list a paired root, create folders, and move or copy files into it. A provider normally has one class per side, and both share the provider's API client:

* `LocalFileSource` and `LocalStorageTarget`
* `GoogleDriveFileSource` and `GoogleDriveStorageTarget`, which share `IDriveApi` and `IDriveSession`

Merging the two interfaces is out of scope.

---

## 3. Core types

Put them in a new namespace and folder, `PhotoSift.Core.Storage`.

### 3.1 Content hashes

```csharp
public enum HashKind { Md5 /* later: QuickXor, DropboxContentHash, Crc64Nvme, S3Etag */ }

/// Lowercase hex (Md5). Compare with Equals: the same kind and the same value, ordinal ignore case.
public readonly record struct ContentHash(HashKind Kind, string Value);

public interface IContentHasher
{
    HashKind Kind { get; }
    Task<ContentHash> ComputeAsync(string localPath, CancellationToken cancellationToken);
}
```

* Stage 1 only needs `Md5`. Wrap the existing `Md5FileHasher` and keep `IFileHasher` for existing callers.
* Every target declares the one `HashKind` it compares by (`StorageCapabilities.HashKind`). Local files are hashed with that kind before comparing.
* **Hash cache (removed since):** PhotoSift no longer keeps any hashes; every local file is read and hashed whenever it is compared, and `IHashCache` is gone. What follows is the original plan. `IHashCache` stores MD5 only today. Do not change its schema in stage 1. When a second kind arrives (OneDrive), the cache key becomes `(path, size, lastWriteUtc, kind)`; the SQLite migration belongs to that stage. Design the call sites so they already pass the kind, using a thin `HashCacheExtensions.TryGet(kind, …)` that only supports `Md5` for now.

### 3.2 Roots, paths, and entries

```csharp
/// The folder a target is paired with in Organize (generalizes DrivePairing).
/// RootId: local = normalized absolute path; Drive = folder id.
/// AccountId: null for local; Drive = permissionId.
public sealed record StorageRoot(string TargetId, string? AccountId, string RootId, string DisplayPath);

/// A file in a target.
/// RelativeFolder uses '/' between names, "" is the root.
/// Hash: null when the target does not get it for free (see ListingIncludesHashes).
public sealed record StorageEntry(
    string Id,              // local: full path; Drive: file id
    string RelativeFolder,
    string Name,
    long Size,
    DateTime ModifiedUtc,
    ContentHash? Hash,
    string? ThumbnailLink = null);
```

**Relative path rules** apply to all targets, as `DriveListing` does today:

* `/` separates names, and `""` is the root.
* Folder names are compared **ignoring case** (`StringComparer.OrdinalIgnoreCase`), and two folders whose names differ only by case are read as one.
* Names are validated with `PhotoSorter.ValidateFolderName` before any target sees them.

### 3.3 Listing

This generalizes `DriveListing`. Move its logic out of `Organize/DriveMirror.cs`.

```csharp
public sealed class StorageListing
{
    public StorageRoot Root { get; }
    public DateTime ReadUtc { get; }
    public IReadOnlyDictionary<string, StorageFolder> Folders { get; } // key: RelativeFolder, ignore case
    public string? FolderOf(ContentHash hash);  // first folder by path holding these contents; null if none
}

public sealed class StorageFolder
{
    public string RelativePath { get; }
    public string Name { get; }
    public IReadOnlyList<StorageEntry> Files { get; }
}
```

`DriveListing` becomes a thin wrapper or is replaced. Keep `DriveListing.IsMedia` as a shared helper (`StorageMedia.IsMedia(name, mimeType?)`).

### 3.4 Capabilities

```csharp
public enum TransferMode { Move, Copy }

public sealed record StorageCapabilities(
    HashKind HashKind,
    TransferMode Mode,              // Local: Move. Drive: Copy (the photo stays on this computer, marked ✓ Uploaded).
    bool ListingIncludesHashes,     // Drive: true (md5Checksum). Local: false, hashed on demand through the cache.
    bool SkipsContentAlreadyThere,  // Drive: true (SPEC §10). Local: false (today's moves do not check contents).
    bool FoldersArePlanned,         // Drive: true (created on run). Local: false (created at once).
    bool CanRenameOrMoveFolders,    // Local: true. Drive: false (SPEC §12).
    bool CanBrowseFiles,            // Drive grid is read-only; Local photos are selectable.
    bool ProvidesThumbnails,        // Drive: true. Local: false (ThumbnailLoader decodes the file).
    bool CanResume);                // Drive: true (upload journal). Local: false.
```

Organize **must only branch on capabilities**, never on `TargetId == "gdrive"`. This is the test of whether the abstraction works.

### 3.5 The interface

```csharp
public interface IStorageTarget
{
    /// "local", "gdrive". Stored in the Outbox; must never change.
    string Id { get; }

    /// "This computer", "Google Drive".
    string DisplayName { get; }

    StorageCapabilities Capabilities { get; }

    /// Null when usable now. Otherwise why not: not connected, read-only sign-in,
    /// platform not supported, folder gone. Shown in the review (SPEC §12).
    string? UnavailableReason(StorageRoot root);

    /// Reads the root and all subfolders (metadata only for remote targets).
    /// Unreadable subfolders are reported through problems and reading continues.
    /// Throws StorageException when the root itself cannot be read.
    Task<StorageListing> ReadAsync(
        StorageRoot root, IProgress<int>? filesRead, IList<string> problems, CancellationToken cancellationToken);

    /// Creates a folder now. Only when !Capabilities.FoldersArePlanned;
    /// planned folders are created by RunAsync.
    Task CreateFolderAsync(StorageRoot root, string relativeFolder, CancellationToken cancellationToken);

    /// Works out what RunAsync would do. Changes nothing, sends nothing.
    Task<TransferPlan> PlanAsync(
        StorageRoot root, IReadOnlyList<TransferRequest> requests,
        IProgress<string>? status, CancellationToken cancellationToken);

    /// Carries out the plan. Never overwrites, never deletes the source.
    /// For Move, the source path disappears only because File.Move moved it.
    Task<TransferReport> RunAsync(
        TransferPlan plan, IProgress<TransferProgress>? progress, CancellationToken cancellationToken);

    /// Just before the user trashes a local photo that was copied (✓ Uploaded):
    /// null when the target still has a file with these contents, otherwise why not.
    Task<string?> VerifyStillThereAsync(
        StorageRoot root, string relativeFolder, ContentHash hash, CancellationToken cancellationToken);
}
```

### 3.6 Plan and report

This generalizes `UploadPlan`, `UploadReport`, and `MoveReport`.

```csharp
/// One photo to put in a folder below the root.
/// KeepOriginal: on this computer, copy it (the original stays; its photo folder keeps its photos). Drive ignores it.
public sealed record TransferRequest(string LocalPath, string RelativeFolder, bool Approved, bool KeepOriginal = false);

public sealed class TransferPlan
{
    public required StorageRoot Root { get; init; }
    public required IReadOnlyList<TransferItem> ToSend { get; init; }     // TransferItem(Request, Size, Hash?, Resume?)
    public required IReadOnlyList<TransferItem> AlreadyThere { get; init; } // contents anywhere in the root (+ folder via FolderOf)
    public required IReadOnlyList<TransferItem> Identical { get; init; }    // the same contents as an item in ToSend; sent once
    public required IReadOnlyList<string> FoldersToCreate { get; init; }    // parents first
    public required IReadOnlyList<TransferProblem> Problems { get; init; }  // missing, unreadable, empty, folder gone
    public long BytesToSend { get; }

    /// Adapter-private state (e.g. Drive's folder tree, IDriveApi). Opaque to Organize.
    internal object? State { get; init; }
}

public enum TransferStatus { Done, Failed, SkippedAlreadyThere }

/// Destination: local = new full path; Drive = "Photos/2024/Summer/IMG_1 (2).jpg".
/// Hash: verified hash at the destination (Drive: md5Checksum after upload).
public sealed record TransferOutcome(TransferItem Item, TransferStatus Status, string? Destination, ContentHash? Hash, string? Reason);

public sealed class TransferReport
{
    public IReadOnlyList<TransferOutcome> Outcomes { get; }
    public bool WasCanceled { get; }
    public string? StopReason { get; }  // e.g. storage full, sign-in expired
    public int NotStarted { get; }
}
```

`TransferProgress` is today's `UploadProgress`, renamed.

### 3.7 Errors

```csharp
public enum StorageErrorKind { SignInRequired, Forbidden, NotFound, QuotaExceeded, Transient, Other }
public sealed class StorageException(StorageErrorKind kind, string message, Exception? inner = null) : Exception(message, inner);
```

* Adapters translate their own exceptions: `DriveApiException`, `DriveSignInRequiredException`, `IOException`, and `UnauthorizedAccessException`.
* Organize only sees `StorageException` and `OperationCanceledException`.
* Retry and backoff for `Transient` errors stay **inside** the adapter (Drive: 1, 2, 4… s, at most 5 retries, as now).

---

## 4. Local adapter — `LocalStorageTarget`

Id: `"local"`. It wraps `PhotoSorter`; move the logic rather than duplicating it.

| Member | Behavior (must equal today's) |
| :--- | :--- |
| `Capabilities` | `Md5`, `Move`, listing without hashes, does not skip existing contents, folders created at once, can rename/move folders, can browse files, no thumbnails, no resume. |
| `UnavailableReason` | Null when `Directory.Exists(root.RootId)`; otherwise "The folder no longer exists or is not accessible." |
| `ReadAsync` | Walks the root like `LocalFileSource` and `PhotoSorter.CountContents`: skips hidden and system folders and symbolic links/junctions, keeps media files only (`MediaFormats`), and leaves `Hash` null. Unreadable folders go to `problems`. |
| `CreateFolderAsync` | `PhotoSorter.CreateFolder(parentPath, name)` for each missing segment. |
| `PlanAsync` | For each request: the file is missing → Problem "⚠ Missing"; the target folder is gone → Problem (the photo stays queued, SPEC §12); the file is already in that folder → Problem "already in that folder"; another drive (volume) → Problem "Files are only moved within the same drive." (see §4.1), except for a request with `KeepOriginal` (a copy, which may go to another drive). No hashing, `AlreadyThere` and `Identical` are empty, and `FoldersToCreate` is empty. |
| `RunAsync` | `PhotoSorter.Move` grouped by folder; a request with `KeepOriginal` is copied instead (`PhotoSorter.CopyOne`: written as `<name>.photosift-copy`, flushed, read back and compared by MD5 with the bytes read from the original, then renamed to its final, numbered if needed, name with the original's modified date; nothing is overwritten). `TrashAlreadyThereAsync` never trashes a `KeepOriginal` request. A name clash gets a numbered name (`IMG_1 (2).jpg`), `overwrite: false`, and the hash cache entry moves with the file. It returns one `TransferOutcome` per file, with `Destination` = the new path. The report is also convertible to `MoveReport` (`ToMoveReport`), so the photos moved follow in the Outbox and moves made at once report like the rest. |
| `VerifyStillThereAsync` | Not used (`Mode == Move`). It throws `NotSupportedException`. |

A NAS mounted as a drive letter or mount point is simply a local root, and nothing NAS-specific is needed.

### 4.1 Moving across volumes (decided: not now)

**Decision (2026-12-06):** the Inbox stays local, and moves between volumes stay refused, as SPEC §11 requires ("Files are only renamed … never copied and deleted, so a move cannot lose data"). No change in stage 1.

**When it is added later,** it will be a `Copy` target, not a cross-volume `File.Move`. A folder on another volume (e.g. a mounted NAS) is then a target with `Mode = Copy`, like Drive:

1. Copy to `<name>.photosift-partial`, flush, and check the size and the MD5 of the bytes read (as the phone import does, SPEC §9).
2. Rename the copy to its final (numbered if needed) name.
3. The photo stays on this computer, marked ✓ Copied in the Outbox. The user moves the originals to the trash with the existing **Move uploaded to trash…** flow, which re-verifies the copy (`VerifyStillThereAsync`) first.

The interface in §3 already allows this without changes. It needs a SPEC update when it is planned.

---

## 5. Google Drive adapter — `GoogleDriveStorageTarget`

Id: `"gdrive"`. Constructor: `(IDriveSession session, UploadJournal journal, IContentHasher hasher, IHashCache cache, …)`. It wraps `DriveListing` and `DriveUploader`.

| Member | Behavior (must equal today's) |
| :--- | :--- |
| `Capabilities` | `Md5`, `Copy`, listing with hashes, skips existing contents, planned folders, cannot rename/move folders, read-only browsing, thumbnails, resume. |
| `UnavailableReason` | Not connected → "Google Drive is not connected." `CanUpload == false` → the "Allow uploads…" text used today. `root.AccountId` ≠ the signed-in `PermissionId` → "This folder belongs to another Google account." Platform without secure token storage → today's text. |
| `ReadAsync` | `DriveListing.ReadAsync` logic: breadth-first, each folder visited once, shortcuts skipped, media only, `Hash = Md5(md5Checksum)` (null when Drive has none, which is then reported once). |
| `CreateFolderAsync` | Not used (`FoldersArePlanned`). It throws `NotSupportedException`. Planned folders stay in the Outbox. |
| `PlanAsync` | `DriveUploader.PlanFilesAsync` logic: reads the tree with folder names ignoring case, hashes local files through the cache, puts contents anywhere in the root in `AlreadyThere` (if `FolderOf` equals the requested folder, the outcome is Done/"uploaded", otherwise the item stays waiting with a review note, SPEC §10), sends identical local files once, lists `FoldersToCreate`, attaches `Resume` from the journal for approved items, and reports empty files as Problems. |
| `RunAsync` | `DriveUploader.RunAsync` logic, unchanged: resumable sessions, 16 MiB chunks, 3 files in parallel, folders created and names chosen one at a time, numbered names on clash, 5 retries with backoff, stop after 3 failures in a row, quota → `StopReason`, MD5 check after upload, and a mismatch is moved to the Drive trash and reported. The local modified date is set in Drive. `Hash` in the outcome = Drive's md5Checksum. |
| `VerifyStillThereAsync` | Reads the folder (or uses a fresh listing younger than 2 minutes) and checks that a file with that MD5 exists anywhere in the root. Used by **Move uploaded to trash…** (SPEC §12). |
| Thumbnails | Unchanged; they stay on `GoogleDriveFileSource : IThumbnailProvider` and are reused by the grid. |

**Security (unchanged):** the access token is sent only to Google hosts over HTTPS, and upload sessions only to `https://www.googleapis.com/upload/drive/...` (`DriveRestClient.IsTrustedUploadSession`).

**Journal:** `UploadJournal` stays Drive-internal. Its key becomes `"gdrive|<accountId>|<rootId>|<library>"`. Keep the current key format readable, so that a paused upload from an older build still resumes.

---

## 6. Changes outside the adapters

### 6.1 `StorageTargets` registry

```csharp
public sealed class StorageTargets(params IEnumerable<IStorageTarget> targets)
{
    public IReadOnlyList<IStorageTarget> All { get; }
    public IStorageTarget? Get(string id);
}
```

It is built in `App.axaml.cs` next to `FileSources`. Drive is only added on platforms where it is supported; elsewhere Organize works with the computer alone (SPEC §12).

### 6.2 Outbox model

Generalize `OutboxItem`:

```csharp
public sealed record OutboxItem(
    string LocalPath,
    string TargetId,          // "local" | "gdrive"
    string RootId,            // local: photo folder path; Drive: root folder id
    string RelativeFolder,    // below the root, "" = root
    OutboxStatus Status = OutboxStatus.Waiting,
    ContentHash? Hash = null, // once copied: the hash as the target confirmed it
    bool Approved = false);
```

* `Outbox.Place(paths, StorageRoot root, string relativeFolder)` replaces `Place` and `PlaceMove`.
* Views per target are derived from the item list instead of `Moves`, `Waiting`, and `Uploaded`, for example `ItemsFor(StorageRoot)`, `WaitingFor(root)`, and `DoneFor(root)`.
* "Other root" (today's `OtherDrive`) = items whose `TargetId` matches a current pairing but whose `RootId` does not. They stay queued and are not run.
* Planned folders are keyed `"<targetId>\u001f<rootId>\u001f<path>"`.
* **Backward-compatible load (required):**
  * An old item with `MoveTo` → `TargetId = "local"`, `RootId` = the photo folder, and `RelativeFolder` = the path of `MoveTo` relative to the photo folder. If `MoveTo` is outside the photo folder, keep it as an absolute `RootId` with `RelativeFolder ""`.
  * An old item with `DriveRoot` → `TargetId = "gdrive"`, `RootId = DriveRoot`, `RelativeFolder = DriveFolder`, and `Hash = Md5(Md5)`.
  * Old planned folders `"<id>\u001f<path>"` → `"gdrive\u001f<id>\u001f<path>"`.
  * Save in the new format only, and test it with a stored JSON string from the current build.

### 6.3 Inbox marks (`DriveMirror`)

This becomes `StorageMirror.MatchAsync(files, StorageListing listing, IContentHasher hasher, IHashCache cache, …)`. It hashes local files with `listing.Root`'s target `HashKind` and uses `listing.FolderOf(hash)`. It runs only for targets with `ListingIncludesHashes`. The UI texts stay the same ("✓ In Drive", using `DisplayName` where the text names the service).

### 6.4 Review and run (`SortViewModel.Outbox.cs`)

* The review collects one `TransferPlan` per (target, root) that has waiting items.
* **Run order stays the same:** all `Mode == Move` targets first (local moves), then `Copy` targets (uploads). A target with an `UnavailableReason` is skipped with that reason in the review notes, and the others still run.
* Pause and Resume apply to targets with `CanResume`.
* After a run, every target that ran is read again (SPEC §12).
* Remove direct uses of `DriveUploader`, `DriveListing`, `DriveMirror`, and `_sorter.Move` from the view models. `PhotoSorter` stays for folder operations on the local tree (rename, move folder, delete folder, trash photos), which are not part of the target interface in stage 1.

### 6.5 SPEC.md

No product change, so only add one line under §12: "Destinations are storage adapters (`docs/storage-adapters.md`)". Update §13 when the next provider is planned.

---

## 7. Tests

1. **Contract tests**: an abstract xUnit class `StorageTargetContractTests` that runs against both adapters (local: temp folders with generated images; Drive: `FakeDriveApi` / `FakeDriveSession` from `GoogleDriveTestSupport.cs`). It covers:
   * `ReadAsync` sees nested folders, ignores case in folder names, and skips non-media files.
   * A name clash gets a numbered name, and nothing is ever overwritten.
   * Plan changes nothing (the target and the local files are unchanged after `PlanAsync`).
   * Cancel during `RunAsync` leaves no partial file visible in the target.
   * A missing source file → Problem, and the others still run.
   * Capabilities are consistent: `CreateFolderAsync` throws iff `FoldersArePlanned`, and `VerifyStillThereAsync` throws iff `Mode == Move`.
2. **Adapter-specific tests**:
   * Local: the same-volume rule, and the hash cache entry moves with the file.
   * Drive: the existing `DriveUploadTests` move over unchanged, or are adapted 1:1 to the adapter.
3. **Outbox migration tests** (§6.2) using JSON from the current build.
4. **Existing suites** (`OrganizeInboxTests`, `OrganizeOutboxTests`, `SortPhotosTests`, `DriveUploadTests`, `GoogleDriveSourceTests`) pass, with only mechanical changes.

Run with: `dotnet build PhotoSift.sln` and `dotnet test PhotoSift.sln`.

---

## 8. Implementation order (small PRs)

1. Add the `Core/Storage` types (§3) and tests for `ContentHash` and `StorageListing.FolderOf`.
2. Add `LocalStorageTarget` and the local contract tests.
3. Add `GoogleDriveStorageTarget`, wrapping `DriveListing` and `DriveUploader`, and the Drive contract tests.
4. Generalize the Outbox model, with migration tests.
5. Move `SortViewModel.Drive.cs` and `SortViewModel.Outbox.cs` to `StorageTargets`, and remove the direct calls.
6. Remove dead code (`DrivePairing`, `DriveMirror`, and any `DriveUploader.PlanAsync` paths that are no longer used, if unused elsewhere) and add the SPEC line.

Each step builds, passes all tests, and leaves the app working.

---

## 9. Checklist for the next providers (stage 2+)

So that the interface above does not need to change:

| Provider | `HashKind` | Folders | Notes |
| :--- | :--- | :--- | :--- |
| OneDrive | `QuickXor` (publish the algorithm in `Core/Storage/Hashing`) | real folders, planned like Drive | Graph upload sessions; chunk size a multiple of 320 KiB. |
| AWS S3 (AWS only, endpoint locked to `*.amazonaws.com`) | `Crc64Nvme` → `Md5` from ETag → multipart ETag guess → size and name, with a per-file verification status | prefixes, "planned" until the first object | Requires extending `ContentHash` comparison to "verified by …" levels. |
| Dropbox | `DropboxContentHash` (4 MiB blocks, SHA-256) | real folders | Upload sessions. |

Adding a kind means: the hasher, the cache key with the kind (§3.1), and `StorageMirror` hashing per kind.
