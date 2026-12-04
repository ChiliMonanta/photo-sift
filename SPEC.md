# PhotoSift – Project Specification

## 1. Project Overview
**Project name:** PhotoSift  
**Purpose:** A cross-platform desktop application that identifies and manages exact photo duplicates in selected local folders. Google Drive support is planned for a later release.  
**Target platforms:** Windows, macOS, and Linux.

---

## 2. Core Features (MVP)

### A. Data Sources
* **Local file management:** Users can select one or more local root folders to scan, including subfolders.
* **File formats:** Scan image files only: JPEG, PNG, WebP, HEIC/HEIF, and RAW formats (e.g., CR2, NEF, ARW). Non-image files are excluded.

### B. Duplicate Detection (Scanning)
The app scans the selected local folders, including subfolders, and groups exact duplicates using MD5 hashes. Files with identical contents are considered duplicates regardless of filename or folder. A group can contain two or more copies; re-encoded or otherwise modified images are not considered exact duplicates.

### C. Review and Management
* **Duplicate group review:** Show every file in a group, including groups with more than two copies. Show filenames and paths so copies can be identified even when they are in different folders or have different names.
* **Thumbnails:** Show one thumbnail per duplicate group for visual confirmation. Load it only when the group is displayed, reuse it for the group's files, and limit concurrent requests to keep the interface responsive. If a thumbnail cannot be generated, show a placeholder; this must not prevent duplicate detection.
* **Choose files to delete:** Users can manually mark one or more files in each group for deletion. At least one copy in each group must stay unmarked: the last unmarked copy cannot be marked and is labeled as kept.
* **Master folders:** Users can select one or more local folders as masters. In groups with a copy in any master folder, keep the copies in the master folders and automatically mark all copies outside every master folder for deletion, regardless of filename. Users do not need to select each file to delete. If a group has no copy in a master folder, nothing is selected automatically. Copies within master folders, including duplicates spread across several master folders, are left untouched by this rule. Adding, removing, or clearing master folders reapplies the rule: marks the rule set earlier that no longer apply are removed, while marks the user set manually are never changed. Proposed deletions can be reviewed and must be confirmed before execution.
* **Keeping from the results (right-click a file, or the menu key):**
  * **Keep this copy, mark the others:** marks the other copies in that group for deletion and unmarks this one. Read-only Google Drive copies stay unmarked. A copy kept this way is never marked by the master folder rule later; **Clear marks** and a new scan forget it.
  * **Keep everything in folder (adds a master folder):** a submenu with the file's folder and the folders above it, up to the scanned folder it was found in (local folders shown from the scanned folder's name on; Drive folders as `My Drive/…`). Choosing one adds it to the master folders (once) and applies the rule to all groups, exactly as **Add master folders…** does; it can be removed from the master folder list again.
  * Nothing is deleted until the user reviews and confirms. A hint above the results mentions the menu.
* **Safe deletion:**
  * Move local files to the operating system's trash; never permanently delete them.
  * Show the files and paths selected for deletion and require explicit confirmation.
  * Before moving a file to the trash, verify that it still exists and has the same hash as during the scan. If it has changed or cannot be verified, skip it and report the reason.
  * At least one copy in every group is always kept: if every copy in a group is selected, or none of the kept copies still matches the scanned hash, the group's selected files are skipped and reported.
  * Symbolic links and junctions are not followed or scanned (they are reported as notes), so a file cannot appear as a duplicate of itself. Overlapping selected folders are scanned only once.
  * On Windows, files are moved to the Recycle Bin only on local fixed drives; files on network or removable drives are skipped and reported, because Windows may delete them permanently.

---

## 3. Technology Stack (.NET Ecosystem)

| Component | Choice | Rationale |
| :--- | :--- | :--- |
| **Target framework** | **.NET 10 (net10.0)** | Cross-platform with high performance. |
| **UI framework** | **Avalonia UI** + `CommunityToolkit.Mvvm` | A truly cross-platform GUI for Linux, macOS, and Windows. |
| **Local database** | `Microsoft.Data.Sqlite` or **LiteDB** | Caches the file index and MD5 hashes between scans. |
| **OS trash** | Platform-specific calls | `SHFileOperation` with `FOF_ALLOWUNDO` and `FOF_WANTNUKEWARNING` (Windows), `gio trash` (Linux), `osascript` (macOS). `Microsoft.VisualBasic.FileIO` is not used because it silently deletes permanently when a file cannot be recycled. |

---

## 4. Project Structure (Clean Architecture)

```text
PhotoSift/
├── .devcontainer/
│   ├── devcontainer.json
│   └── Dockerfile
├── src/
│   ├── PhotoSift.Core/          # Business logic, hashing, SQLite
│   ├── PhotoSift.Desktop/       # Avalonia UI (views, view models, platform-specific code)
│   └── PhotoSift.Tests/         # xUnit tests for hashing and comparison logic
├── PhotoSift.sln
└── SPEC.md
```

---

## 5. Development Environment: VS Code Dev Container

### `.devcontainer/Dockerfile`
```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0

# Install dependencies required to run Avalonia UI and X11 on Linux
RUN apt-get update && export DEBIAN_FRONTEND=noninteractive \
    && apt-get -y install --no-install-recommends \
    libx11-dev \
    libice-dev \
    libsm-dev \
    libfontconfig1-dev \
    libfreetype6-dev \
    libgl1-mesa-dev \
    x11-apps \
    && apt-get clean -y && rm -rf /var/lib/apt/lists/*

# Install Avalonia templates for dotnet new
RUN dotnet new install Avalonia.Templates
```

### `.devcontainer/devcontainer.json`
```json
{
  "name": "PhotoSift .NET & Avalonia",
  "build": {
    "dockerfile": "Dockerfile"
  },
  "runArgs": [
    "-e", "DISPLAY=${localEnv:DISPLAY}",
    "-v", "/tmp/.X11-unix:/tmp/.X11-unix"
  ],
  "customizations": {
    "vscode": {
      "extensions": [
        "ms-dotnettools.csdevkit",
        "AvaloniaTeam.vscode-avalonia",
        "qwtel.sqlite-viewer"
      ]
    }
  },
  "postCreateCommand": "dotnet restore"
}
```

---

## 6. Key Technical Flows

### Asynchronous Scanning (`System.Threading.Channels`)
1. **Producer:** Enumerates supported image files in the selected local folders and their subfolders.
2. **Consumer (worker pool):** Computes hashes for local files in parallel and saves the results to SQLite.

---

## 7. Non-Functional Requirements
* **Performance:** Asynchronous/multithreaded scanning so the UI never freezes, with a clear progress indicator. Users can cancel a scan.
* **Privacy:** Hashing is performed locally on the user's computer. No image data is sent to third-party servers.
* **Remembered between runs:** the folders to scan and the master folders in **Find duplicates** (Google Drive folders with their path; a folder that is gone or belongs to another Google account stays in the list, and the scan reports it, so the user sees why and can remove it), the open tab (a tab not shown now opens **Find duplicates**), and the window's size, position and maximized state (a position no longer on any screen, e.g. after a monitor was removed, is not used, and a size larger than the screen is made to fit). Scan results and marks are never remembered: after a restart, deletion needs a new complete scan. Settings are kept with the app's other data on the computer.
* **Help tips:** instructions on how a section works (e.g. how to select photos, what master folders do, how to connect a phone) are shown as tips in a light box with a ✕, until the user closes them; closed tips are remembered. A small ⓘ in each section's corner shows its tip again (or hides it), and **ⓘ Show tips** at the top right (shown only when some tips are closed) brings them all back. Texts about the current state are always shown and are not tips: status lines, progress, counts, problems, warnings and questions, empty states (e.g. "The queue is empty…"), safety notes in lists, paths, and the Google Drive connection.
* **Error handling:** Report unreadable, inaccessible, or unsupported files with their paths and reasons, and continue scanning other files. If a scan is canceled or any file cannot be scanned, mark the results incomplete; users can review them, but deletion is disabled until a complete scan has finished.
* **Distribution:** Releases are published as GitHub Releases with self-contained, single-file builds (no .NET installation required) for Windows x64 (`.zip`), macOS Apple Silicon and Intel (`PhotoSift.app` in a `.zip`), and Linux x64 (`.tar.gz`), plus a `SHA256SUMS.txt`. Pushing a `vX.Y.Z` tag (or `vX.Y.Z-suffix` for a pre-release) runs the tests on all three platforms and creates a draft release that a maintainer publishes manually. Builds are not code-signed for 0.x releases; the release notes explain how to open the app despite OS warnings. The app shows its version in the window title.

---

## 8. Google Drive (Post-MVP, Planned)

Anyone who downloads PhotoSift can connect **their own Google Drive** as an alternative or addition to local folders. Delivered in stages:

1. **File sources (done):** Core scans, verifies, and trashes files through file sources (`IFileSource`). The local file system is the first source; every file has a source id, a unique location (an absolute path, or a URI such as `gdrive://<account>/<fileId>` for other sources), and a display path. Files from different sources are compared with each other.
2. **Read-only Drive (first Drive release; implemented on Windows):**
   * **Scope:** only the user's own **My Drive**. Shared drives and files shared with the user are not scanned.
   * **Access:** OAuth 2.0. New sign-ins ask for the `drive` scope, because uploading (section 10) adds files to existing folders; scanning stays read-only. Sign-ins made with `drive.readonly` (before uploading existed) still scan; the user clicks **Allow uploads…** to connect again with the broader scope. Scanning never downloads photo contents from Drive, only metadata and small thumbnails. Sign-ins made with the old `drive.metadata.readonly` scope are not used; the user is asked to connect again, and the old access is revoked.
   * **Scanning:** Drive folders are chosen in an in-app Drive folder browser and can be combined with local folders. Hashes come from Drive's `md5Checksum` metadata, so no files are downloaded; local and Drive copies with the same MD5 are grouped together. Files without a checksum and shortcuts are skipped and reported as notes; folders that cannot be read are errors that make the scan incomplete. Folders outside My Drive are errors. Drive folders can be master folders. Drive files have locations `gdrive://<permissionId>/file/<fileId>` and folders `gdrive://<permissionId>/folder/<folderId>`, where `permissionId` identifies the Google account; display paths look like `My Drive/Photos/IMG_1.jpg`.
   * **Deletion:** see stage 4. With a read-only sign-in (`drive.readonly`), Drive files cannot be moved to the trash; they can be kept copies when deleting local duplicates. Selecting such a Drive file for deletion is prevented, and any that reach deletion are skipped with the reason.
   * **Thumbnails:** a local copy the app can decode is used first, so Drive is not contacted. Otherwise the group shows the small thumbnail Drive generates (which also covers HEIC and RAW): the link comes with the scan's file listing (no extra requests), the image is requested at display size (about 192 px), at most two downloads run at once, and downloaded thumbnails are cached in memory by content hash for the session. An expired link is replaced once per file. The access token is only sent to Google hosts over HTTPS. If Google refuses thumbnails for several files in a row (e.g. because of the scope), no more are requested and placeholders are shown.
3. **Upload (implemented on Windows):** see section 10.
4. **Drive trash (implemented on Windows):** in **Find duplicates**, Drive copies can be marked and moved to the **Drive trash** (`files.update` with `trashed: true`, never `files.delete`), where the user can restore them for 30 days. It uses the `drive` scope that uploading already needs; a read-only sign-in keeps Drive copies read-only, and **Allow uploads…** connects again with the broader scope. Marks update when the access changes (connecting with more access, or disconnecting, which unmarks Drive copies).
   * The same rules as for local files: only after a complete scan and the user's confirmation; at least one verified copy of every image is kept (a Drive copy, a local copy, or both).
   * Right before trashing, each Drive file is checked again: it must still exist, not be in the trash, and have the scanned size and `md5Checksum`; otherwise it is skipped with the reason. Files Drive does not let the user trash (`capabilities.canTrash` false, e.g. shared into My Drive by someone else), and requests Google refuses, are reported as failed and left in place.
   * The question says how many of the files are in Google Drive and that they go to the Google Drive trash. Rows show "(Google Drive)" for copies that can be trashed, and "(Google Drive · read-only, kept)" otherwise.
   * A Google Drive file and a local copy in a Google Drive for desktop folder (see **Safety** below) may be the same synced file, so neither counts as the kept copy when the other is trashed; such a group is skipped with the reason unless another copy is kept.

**Sign-in and credentials:**
* OAuth for installed apps: system browser (never an embedded web view), loopback redirect on `127.0.0.1` with a random port, PKCE with `S256`, and a random `state` that the redirect must match (other requests to the port are answered and ignored). The app checks that the Drive scope was granted.
* The OAuth client ID and client secret are embedded in released builds. For desktop apps they are not confidential (RFC 8252 "public client"); security comes from the user's consent and PKCE. They are kept out of the repository: tag (release) builds receive them from GitHub Actions secrets, while manual and pull request builds are built without them; developers use `dotnet user-secrets` (Debug builds only). The environment variables `PHOTOSIFT_GOOGLE_CLIENT_ID` and `PHOTOSIFT_GOOGLE_CLIENT_SECRET` override the built-in client, so users can supply their own (an in-app setting may come later). Without a client, Drive cannot be connected and the app says why. Setting up a client is documented in [docs/google-oauth-setup.md](docs/google-oauth-setup.md).
* The refresh token is stored only in the OS's secure storage, never in a plain file; access tokens are kept in memory only. Windows uses DPAPI (current user). macOS Keychain and Linux libsecret are planned; until then, Drive cannot be connected on those platforms, and the app says so rather than falling back to an unprotected file.
* One Google account is connected at a time. **Disconnect** deletes the saved sign-in and revokes PhotoSift's access at Google; if revoking fails, the local sign-in is still deleted and the user is told how to remove access in their Google account. An expired or revoked sign-in is reported, and the user connects again.
* The Drive connection is shown at the top of the **Find duplicates** and **Upload to Google Drive** tabs. Connecting and disconnecting are disabled while a scan, deletion, or upload runs.
* Google requires verification for public apps that use restricted Drive scopes (privacy policy and home page on a verified domain, a demo video, and a scope justification). Until verified, the app runs in Testing mode with listed test users.

**Safety:** if a scanned local folder is inside a Google Drive for desktop folder (e.g. `G:\My Drive`, `~/Library/CloudStorage/GoogleDrive-*`) and Drive is also scanned through the API, the app warns that the same file may appear twice and that deleting the local copy also deletes it from Drive. When deleting, such a local copy and a Drive copy never count as each other's kept copy (stage 4).

**Not covered:** Google Photos (a separate service, not visible through the Drive API).

---

## 9. Import from Phone (Post-MVP)

Copies photos and videos from a phone to the computer, in its own **"Import from phone"** tab. The tabs follow the usual workflow: **Import from phone**, **Find duplicates**, **Sort photos**, **Upload to Google Drive**.

* **Sources:** Android phones (unlocked, USB mode "File transfer") and iPhones (unlocked, "Trust this computer") through Windows Portable Devices; on other platforms phones are not available yet. Any folder can also be imported from (e.g. a memory card, or a phone the OS mounts as a folder). From phones, the `DCIM`, `Pictures`, and `Movies` folders of each storage are imported.
* **Files:** the image formats PhotoSift scans, plus common video formats (MP4, MOV, 3GP, MKV, and others). Other files are ignored.
* **Copy only:** copying never changes or deletes anything on the phone. Removing files from the phone is a separate, explicit step (below).
* **No record of earlier imports:** what is already copied is decided by the destination folder alone (below). The intended workflow is to remove photos from the phone once they are copied, so sorting them away from the destination later does not matter.
* **Remove from the phone after copying** (a checkbox, remembered, off at first) frees space on the phone (or memory card) as part of **Start copy**. Start copy then first asks, saying that the files are deleted for good (or moved to the trash for a folder). After the copy (not after a cancel or a stop), every file on the source whose copy in the destination folder is verified is removed. Files without a copy (e.g. not selected) are kept.
  * A file is removed only if its copy is verified now: a file copied in this run, whose copy on disk matched the MD5 of the data read from the source and is still there with the same size; or a file already in the destination (same path and size, below), which is read from the source again and must have the same MD5 as its copy. Everything else is kept, and copies with other contents are listed under Problems. The copy is checked again (exists, same size) right before each file is removed.
  * **Phones:** files are deleted permanently. Phones have no trash over USB, so this is the one exception to the rule that PhotoSift never deletes permanently, and the confirmation says so. The phone is connected with write access only for this step.
  * **Folders and memory cards:** files are moved to the computer's trash.
  * Removing stops after three files in a row fail (e.g. the phone was disconnected) and can be canceled.
* **Destination:** a folder the user chooses (remembered; default: the user's Pictures folder). The phone's folder structure is kept below a folder named after the phone, e.g. `Pictures\Pixel 8\Internal shared storage\DCIM\Camera\IMG_1.jpg`. Copies get the source file's modification date. Names are made valid for the file system, and paths from the phone can never point outside the destination.
* **Check before copying:** the app lists **every** photo and video on the source, and each row says whether the destination folder has it: **In destination** (in green) or **Not copied**. Nothing is hidden. The summary counts the files on the source (and their size), how many are in the destination folder, and how many are not copied (and their size). It refuses to start if the destination drive does not have room for the files to copy plus a margin, or if the destination is inside the folder being imported from.
* **Choosing files:** the list shows name, folder, date, size and state, newest first, each with a checkbox; the files not in the destination are selected at first, and only the selected files are copied (a file the destination has can be selected too; an identical copy is not made twice). **Select all** and **Select none** help, and **Select 5 / 10 / 25 / 50 %** selects that share of the files not copied yet (rounded up, at least one) and nothing else: the **newest** ones, or ones **spread over time** (evenly from the oldest to the newest, e.g. to try an import first). Files without a date count as the oldest. When the selected files do not fit on the destination drive, the user can select fewer; the room is checked again for the selection. **Start copy** can be clicked only when files are ticked (so Check comes first); the "Remove from the phone after copying" option does not change that.
* **Select in destination** selects exactly the files the destination folder has (In destination or Copied).
* **Remove selected from the phone…** (for a folder or memory card: **Move selected to the trash…**) frees space on the source: it asks first, stating the number and size of the selected files, how many of them are not in the destination folder, and that files deleted from a phone cannot be restored. Only after **Remove** is anything removed, and only the selected files whose copy is verified now (by the rules under "Remove from the phone after copying"); the others are kept, and the status says how many and why. Removed files show **Removed from source**.
* **After copying,** the list stays: each copied file shows **Copied** and is no longer selected, failed files show **Failed** (the reason in their tooltip) and stay selected to try again, and files removed from the source show **Removed from source** and cannot be selected. **Check** reads the source again.
* **Smart copying:**
  * A file is already copied when the destination has a file at its path (below the folder named after the phone), or at a numbered name of it, with the same size. Those files are skipped without reading them. A photo moved away from the destination (e.g. sorted) is new again and copied again if it is still on the phone.
  * A different file with the same name at the destination is kept, and the new copy gets a numbered name (`IMG_1 (2).jpg`). An identical file already there (same MD5, also under a numbered name) is not copied twice.
  * Imported files are added to the hash cache, so a duplicate scan of them does not hash them again.
* **Safe and resumable:**
  * Each file is written to a `<name>.photosift-partial` file first, flushed to disk, and checked: the size must match the source, and the data on disk must have the same MD5 as the data read. Only then is it renamed to its real name. A broken or incomplete file therefore never gets a real name.
  * If an import is canceled, the app closes or crashes, the computer loses power, or the phone is disconnected, the next check finds the partial files left in the destination, tells the user, removes them, and copies those files again. Clicking **Start copy** again continues with the files that are left (the ones not in the destination yet).
  * A file that fails (e.g. it arrives shorter than reported) is discarded, reported with the reason, and tried again next time. After three failures in a row, or when the destination drive is full, the import stops and says why.
* **Progress:** files left out of the total, bytes copied, current file, speed, and estimated time left, with a Cancel button. Afterwards: how many files were copied, already on the computer, and failed, with the reason for each failure.
* **iPhone:** with "Transfer to Mac or PC: Automatic", iOS converts photos while copying, so their size differs from what the phone reports and they fail the check. The app tells users to choose "Keep Originals".

---

## 10. Upload to Google Drive (Post-MVP)

Uploads photos and videos from a folder on the computer to a Google Drive folder, in the **"Upload to Google Drive"** tab. The intended workflow is: import from the phone, remove duplicates and unwanted photos, then upload what is left. Files land on the computer first because cleaning up is easier there, the local copy is a backup, and a phone import and an upload never fail together.

* **Two trees:** the tab shows the folders of a local folder the user chooses (remembered) and the folders in My Drive. Drive subfolders are read when a folder is expanded. Hidden and system folders and symbolic links are skipped in the local tree. Each local folder shows how many photos and videos it holds directly, as in Sort photos (`Inbox (12)`; just the name when there are none), counted as the upload picks files; the counts are read again after files are moved to the trash. Small icon buttons above the trees, as in Sort photos: the local tree has **+** (expand all), **−** (collapse all but the top folder) and **⟳** (read the folders again; open folders and the selected folder are kept); the Drive tree has **−** and **⟳** (no expand all, which would read every folder in Drive).
* **Upload queue:** dragging a local folder onto a Drive folder opens a small menu at that folder with two choices, and the folder is added to the upload queue with the one chosen (Esc or clicking elsewhere adds nothing). The **Add to queue ▾** button offers the same two choices for the selected folders:
  * **Put the photos in "…"**: the local folder's photos and subfolders go straight into the Drive folder, next to what is already there (merged).
  * **Create the folder "…" in "…"**: they go into a folder named after the local folder, inside the Drive folder (as before).
  * The queue shows the choice: `Pictures/Inbox → into My Drive/Photos/Summer`, or `Pictures/Inbox → My Drive/Photos/Summer/Inbox`. It is saved with the queue. To change it, remove the folder from the queue and add it again. Nothing is uploaded until the user clicks **Upload**. The queue shows each folder's destination and status; folders can be removed from it. Folders not uploaded yet are remembered, so the queue survives a restart; finished folders stay listed until the queue is cleared. **Remove** takes the selected folder out of the queue, and **Clear** empties it (waiting and finished folders); neither changes anything on the computer or in Drive. Folders queued for another Google account are not uploaded.
  * The same local folder and Drive folder are not queued twice.
  * Queuing a local folder that is already in the queue (or was uploaded in this session) for another Drive folder, or a folder inside or around one in the queue, shows a warning that the same photos can end up in Google Drive twice. The user chooses **Add anyway** or **Cancel**.
* **Uploading the queue:** the folders are uploaded one after the other. After each folder that uploaded files, its Drive folder is read again and opened in the Drive tree, so folders the upload created show at once; its subfolders that were open stay open, and the selected Drive folder stays selected. Each folder is checked just before it is uploaded, so files an earlier folder already put in the same Drive folder are skipped. **Check** counts the new files of every queued folder without uploading. A storage-full or connection stop ends the whole run; a cancel leaves the rest of the queue for the next run.
* **Folders in Drive:** the files keep their local folder structure below the destination. With **Create the folder**, dropping `Pixel 8` on `My Drive/Photos` gives `My Drive/Photos/Pixel 8/DCIM/Camera/IMG_1.jpg`; with **Put the photos in**, it gives `My Drive/Photos/DCIM/Camera/IMG_1.jpg`. Folders are created as needed; an existing folder with the same name is reused, so subfolders merge with Drive folders of the same name.
* **Files:** the same photo and video formats as phone import. Empty files are reported and not uploaded.
* **Add only:** existing Drive files are never changed or deleted, and local files are only read unless the user asks to move them to the trash (below). The only exception in Drive is PhotoSift's own upload that fails verification (below), which goes to the Drive trash, where it can be restored.
* **Move to trash after upload (optional):** frees space on this computer.
  * Each queued folder has a **Move to trash after upload** option. A setting decides whether it is ticked for folders added from then on (remembered, off by default); the option is saved with the queue.
  * When **Upload** is clicked and any queued folder has the option, the app first asks, naming those folders. Nothing is uploaded or moved before **Upload and move**; **Cancel** does nothing. It asks again on every Upload click.
  * After a folder is uploaded (also after failures or a stop, but not after a cancel), each photo and video in it is hashed again (not from the cache) and moved to the OS trash only if Google Drive has a file with that MD5 in the Drive folder of the upload: read before uploading, plus this upload's files that Drive confirmed by MD5 (an upload Drive verified only by size does not count). Everything else is kept and listed under Problems: files that failed, changed, are empty, or could not be moved. Other files (e.g. `.txt`, sidecar files) are left as they are.
  * **Emptied folders:** folders this move left empty are moved to the OS trash too, deepest first (so a folder whose subfolders all went goes as well), including the queued folder itself. Only folders that held a moved file (or such a folder) are considered, never a subfolder that was empty already, and never the folder chosen for the tab's local tree. The queued folder itself goes whenever it ends up empty, also when it was empty already (the user asked for it to go). A folder with any other file or subfolder is kept. The OS's own hidden files (`Thumbs.db`, `desktop.ini`, `.DS_Store`) do not count as contents and go to the trash with the folder. A folder that is kept says why under Problems: what it still contains (hidden items marked as hidden), or the error when it could not be moved; the status line counts the kept folders. The questions say that emptied folders go to the trash too, and the local tree is read again afterwards. The same applies to **Move uploaded to trash…**.
  * Drive is not read again for this, so it adds no time for large Drive folders beyond the check that the upload does anyway.
* **Move uploaded to trash… (later):** for a folder uploaded without the option. It works on the selected queued folder, or else on the local folder and Drive folder selected in the two trees (e.g. after a restart, when finished folders are no longer queued). It reads the Drive folder (as the upload check does), hashes the local photos and videos, and asks, stating the number and size of the files whose contents are in that Drive folder. Only after **Move to trash** are they moved, each hashed again right before; files that changed since are kept. Files not in Drive are listed under Problems.
* **Check before uploading:** for each queued folder, the app reads the Drive folder (with all subfolders) and the local folder, and shows how many files are new (and their size), how many are already in Google Drive, and how many were uploaded before.
* **Smart uploading:**
  * Files whose contents (MD5) are already anywhere in the Drive folder are skipped, wherever they are and whatever their name, so photos already uploaded another way are not uploaded twice.
  * Files uploaded before from this folder to this Drive folder, and unchanged since (same size and modification date), are skipped without hashing them again.
  * Identical local files are uploaded once.
  * A different file with the same name in the Drive folder is kept, and the upload gets a numbered name (`IMG_1 (2).jpg`).
  * Local hashes use the hash cache.
* **Safe and resumable:**
  * Files are sent with Google's resumable uploads, in chunks of 16 MiB (most photos go in one request), three files at a time; folders are created and names chosen one at a time, so two files never create the same folder twice or take the same name. A cancel, a stop, or three failed files in a row end the whole run; files being sent keep their session and continue next time. A file appears in Drive only after all its bytes arrived, so an interrupted upload never leaves a broken file in Drive.
  * An upload journal (SQLite, in the user's local app data) records each upload session before the first byte is sent, and each finished file. If an upload is canceled, the app closes, or the network drops, the next run asks Google how much of the file arrived and continues from there. An expired session (after about a week) starts the file again.
  * After a network or server error, the app waits (1, 2, 4… seconds), asks Google how much arrived, and continues; after five retries the file fails and is tried again next time. After three failed files in a row the upload stops and asks the user to check the connection. A full Google storage stops the upload with that reason.
  * Each uploaded file is verified: Drive's MD5 must match the local file's MD5 from the check. A local file that changed after the check is not uploaded. If Drive's copy does not match, it is moved to the Drive trash and reported, and the file is tried again next time.
  * Uploaded files get the local file's modification date in Drive.
* **Progress:** files left out of the total, bytes uploaded, the files being sent, speed, and estimated time left, with a **Cancel upload** button next to the progress bar (and Cancel next to Upload). A cancel keeps what was sent; **Upload** continues later and skips what is already in Drive. A small graph shows the total upload speed every second over the whole upload (long uploads are averaged so they fit), with the highest, the average (also as a dashed line) and the latest speed; a flat line at the bottom shows an upload that is stuck. It stays visible until the next upload. Afterwards: how many files were uploaded and failed, with the reason for each failure.
* **Security:** the access token is only sent to `https://www.googleapis.com/upload/drive/...` session addresses; any other session address from the server is refused.
* **Not covered:** Google Photos (its API no longer lets apps see a user's whole library, so duplicates could not be checked), shared drives, and deleting from Drive.

---

## 11. Sort Photos (Post-MVP)

Sorting photos into folders, in the **"Sort photos"** tab (after **Find duplicates**); it becomes the **Organize** tab (section 12). The first version is manual; automatic sorting (e.g. by date, place, or event) builds on it later.

* **Photo folder:** the user chooses a local folder (remembered). The tab shows its folders as a tree, with the number of photos and videos directly in each folder. Hidden and system folders and symbolic links are skipped. Above the tree, small buttons (as in VS Code's Explorer) make a **new folder**, expand all folders (**+**), collapse all folders except the photo folder (**−**), and **Refresh** (⟳) reads the folders and photos again. The selected folder and the open folders are remembered per photo folder, so the tree opens where the user left it (the photo folder when the remembered folder is gone).
* **Photos:** selecting a folder shows its photos and videos (the same formats as phone import) as a grid of previews. Previews load only for the photos shown, from local files. Formats the app cannot decode itself, including videos, use the operating system's own preview, as its file manager shows it: the Windows shell thumbnail (a frame from a video with the codecs Windows has; HEIC when the HEIF extension is installed), Quick Look on macOS, and on Linux a video frame from `ffmpegthumbnailer` or `ffmpeg` when installed. Only real previews are used, never a file type icon; without one the tile shows a placeholder ("Video" for videos). Videos have a play symbol in the corner. No video library or ffmpeg is bundled. Photos are selected as in file managers:
  * A click selects only that photo; **Ctrl**+click (Cmd on macOS) adds or removes it; **Shift**+click selects the range from the last clicked photo (Ctrl+Shift adds the range). Each tile also has a checkbox in its corner that adds or removes the photo, like Ctrl+click, for users who do not know the keys.
  * Selected photos have an accent background; the photo with the keyboard focus has a frame. Clicking a photo gives the grid the keyboard focus.
  * Keys: the arrow keys (one row up or down), Page Up/Down and Home/End move the focus and select that photo; with **Shift** they select the range from the last clicked photo; with **Ctrl** only the focus moves, and **Space** adds or removes the focused photo. **Ctrl+A** selects all, **Esc** none (also **Select all** and **Select none**).
  * **Double-click** a photo or video, or press **Enter** on the focused one, to open it in the app the operating system uses for it (e.g. play a video in the system's player). PhotoSift does not play videos itself. A file that is gone, or that the system cannot open, is reported in the status line. On Windows the file is opened through File Explorer, as a double-click there would (starting the app directly fails for Store apps such as Media Player or Photos in some setups); on macOS with `open`, on Linux with `xdg-open`. Only photo and video files are ever opened, never programs.
  * **Delete** (the key, or the **Move to trash** button next to Select all / Select none) moves the selected photos to the OS trash at once, without asking, like File Explorer (approved exception to the confirmation rule; see CLAUDE.md). The status line says what was moved and that it can be restored from the trash; nothing is deleted permanently. A photo that changed (size or date) since the folder was read, or is gone, is kept and listed under Problems. The focus moves to the next remaining photo. Undo last move does not bring deleted photos back; the trash does.
* **Editing in the tree, as in File Explorer:** New folder and Rename are typed directly in the folder tree; there is no separate name box. **Enter** saves, **Esc** cancels, and clicking elsewhere saves (an invalid name then cancels, and the status line says why). An invalid or taken name after Enter is shown under the name, which stays editable. Right-clicking a folder selects it and opens a menu with **New folder** (Ctrl+Shift+N), **Rename** (F2; Enter on macOS, as in Finder), **Delete folder…** (Delete) and **Refresh**; the keys work on the selected folder in the tree (Ctrl+Shift+N also in the photo grid).
* **New folder:** a temporary row under the selected folder, named "New folder" (or "New folder (2)" … when taken) with the name selected for typing; nothing is created before Enter, and Esc removes the row. The folder is a subfolder of the selected folder, with a name that is valid on every OS (no `< > : " / \ | ? *`, no leading or trailing space or trailing period, no reserved Windows names). An existing folder is never replaced. The new folder is chosen as the move target.
* **Rename folder:** the selected folder's name becomes editable in the tree (same name rules; changing only upper/lower case works). The photo folder itself cannot be renamed. A name already used by another folder or file is refused.
* **Delete folder…** (in the folder menu, or the Delete key in the tree; named so it is not mistaken for deleting photos): moves the selected folder, with everything in it, to the OS trash (never a permanent delete), after the user confirms. The question says what the folder contains (photos and videos, other files including hidden ones, subfolders). If the contents change before the user confirms, the app asks again with the new contents. A folder that could not be moved to the trash is reported and left in place. The photo folder itself cannot be deleted. Afterwards the folder shown directly above the deleted one (inside open folders; the parent for a first subfolder) is selected, the open folders stay open, and the keyboard focus goes back to the tree, also after **Cancel** (or Esc). When the question appears, its **Delete folder** button has the keyboard focus, so Delete then Enter deletes a folder, and Esc cancels.
* **Moving folders:** a folder is dragged onto another folder to move it there, with everything in it, as in File Explorer (no question; it can be dragged back). Dropping it on the photo folder moves it to the top. The folder under the pointer is highlighted when the drop is allowed, and a closed folder opens when a dragged item stays over it for a moment. Not allowed: into itself or one of its own folders, where it already is, to another drive, or when the name is taken there (nothing is overwritten or merged; the status line says why). The photo folder itself cannot be moved. Within a folder, folders are always sorted by name, as on disk. The move is a rename on the same drive (nothing is copied), cached hashes follow the files, the moved folder stays selected, open folders stay open, and Undo last move is cleared.
* **The tree keeps its state:** reading the folders again (after a rename, a delete, or Refresh) keeps open folders open; a renamed folder stays open under its new name.
* **Move:** the selected photos are moved to the folder chosen under **Move selected to**.
  * Files are only renamed (moved within the same drive), never copied and deleted, so a move cannot lose data. Moves to another drive are refused.
  * Nothing is overwritten: a file with a taken name gets a numbered name (`IMG_1 (2).jpg`).
  * Missing files, files already in the target folder, and files that cannot be moved are skipped and listed under Problems with the reason.
  * Cached hashes follow the moved files, so the next duplicate scan does not hash them again.
* **Drag and drop:** photos can be dragged from the grid onto a folder in the tree; the folder is highlighted while it can take them. Dragging a selected photo moves all selected photos; dragging an unselected photo selects and moves only it. Dropping on the folder the photos are in does nothing. A drop moves files exactly like **Move**, and can be undone. Drags stay inside PhotoSift (photos are not offered to other apps, and files dropped from other apps are not accepted).
* **Undo last move:** moves the photos of the last move back where they were, unless another file has taken that place (then it is reported and nothing is replaced).
* **Favorite folders:** a **★ Favorites** section above the folder tree holds shortcuts to the folders the user sorts into most, so they need not be found in a large tree.
  * **The star in the tree:** each folder has a star at the right of its row. A favorite's star is filled (★) and always shown; other folders show an outline (☆) only on the row under the pointer and on the selected row. Clicking the star adds the folder to favorites or removes it, without selecting the folder or starting a drag.
  * **Also:** right-click a folder → **Add to favorites** / **Remove from favorites**, or right-click a favorite → **Remove from favorites**. Removing only removes the shortcut, never the folder or its photos.
  * **Using:** photos dropped on a favorite are moved exactly as when dropped on its folder in the tree (folders can be dropped on it too); both are highlighted during the drag. **Ctrl+1 … Ctrl+9** (⌘ on macOS) move the selected photos to favorites 1 to 9 (in the photo grid or the tree); the status line says why when nothing can be moved. Moves can be undone with **Undo last move**. Clicking a favorite shows its folder in the tree and its photos; the shown folder's favorite is highlighted.
  * Favorites are listed in the order they were added, with their photo count and shortcut; two favorites with the same name also show their parent folder (`2024/Summer`, `2025/Summer`).
  * They are remembered per photo folder (as paths relative to it). A folder renamed or moved in PhotoSift keeps its favorite; a folder deleted in PhotoSift loses it. A favorite whose folder disappeared outside PhotoSift is shown as "(not found)" until the folder is back (Refresh) or the favorite is removed.
  * **Not yet:** reordering favorites, and favorites outside the photo folder.
* **Info bar:** a one-line bar under the photos (above **Move selected to**) shows details of the photo with the focus frame, so it follows clicks and the arrow keys. The **ⓘ Info** button turns it on and off (remembered).
  * **One photo:** name, file size, dimensions (as shown, turned by the camera's orientation), a video's length, when it was taken, the camera or phone, and the position (`59.3293° N, 18.0686° E`). Parts that are not known are left out. The date says where it came from when not from the photo itself: "(from the file name)", or "Modified … (when it was taken is unknown)". Dates and times use the system's short date and time format (e.g. `2025-06-12 14:03` with Swedish settings) and the computer's current time zone: a time whose offset from UTC is known (EXIF offset, videos) is converted to it, so a photo taken at 22:03 in Sydney reads 14:03 in Stockholm; a time without a known offset is shown as the camera wrote it. No UTC offset is shown. Coordinates always use a decimal point, so they can be pasted into map services.
  * **Map ↗** (shown when there is a position) opens the place on OpenStreetMap in the web browser; nothing is sent anywhere until it is clicked.
  * **Several selected:** how many, their total size, and the range of dates they were taken (e.g. "Taken 2025-06-12 – 2025-06-14"), plus how many have no known date. Dates are left out above 500 selected photos.
  * The details are read from the start of each file the first time it is shown here (in the background), using the metadata reader in section 13. A file that cannot be read says why.
* **Not yet:** sorting Google Drive folders, and moving sidecar files (e.g. `.xmp`, `.aae`) with their photos.

---

## 12. Organize (Post-MVP, Planned)

Sorting and uploading become one tab, **Organize**, built on Sort photos (section 11). The tabs read as steps: **1 · Import from phone**, **2 · Find duplicates**, **3 · Organize**. Photos come in through an **Inbox**, are sorted into a **library** folder on the computer, and the library is kept in a paired Google Drive folder. Nothing goes to Drive until the user clicks **Upload**. Delivered in stages; each stage keeps everything Sort photos does (favorites, Ctrl+1 … 9, drag and drop, new/rename/move/delete folders, Delete to trash, Undo last move, the info bar, opening files).

**Stage 1 – Organize tab with an Inbox (local):**
* The **Sort photos** tab is renamed **3 · Organize**; the other tabs get their numbers. **Upload to Google Drive** stays as a fourth tab for uploading folders outside the library.
* **Library:** the photo folder of Sort photos (remembered as before).
* **Inbox:** the destination folder of Import from phone (by default the user's Pictures folder). It is shown at the top of the folder tree with the number of photos and videos in it, **including all its subfolders** (phone imports land in folders such as `Pixel 8\Internal shared storage\DCIM\Camera`), but **never the library**: when the library is inside the Inbox folder (e.g. `Pictures` and `Pictures\Photos`), the library's photos are not Inbox photos. Hidden and system folders and symbolic links are skipped, as in the tree. Selecting the Inbox shows all its photos in one grid, newest first (by the file's date, which a phone import keeps). Photos are moved out of the Inbox into library folders as from any folder (move bar, favorites, drag and drop), and can be moved to the trash with Delete. Folders inside the Inbox that this leaves empty go to the trash too (by section 10's rules for emptied folders), never the Inbox folder itself or a folder holding the library. The Inbox cannot be renamed, deleted, made a favorite, or get new folders, and nothing can be dropped on it.
* When the Inbox folder is inside the library, it is shown only as the Inbox, not also in the tree. When the Inbox folder is the library itself, the Inbox is not shown, and the tab says why.
* The Inbox count is read again when the tab is shown (e.g. after an import) and on **Refresh**.

**Stage 2 – A library paired with Google Drive (Windows first, like all Drive features):**
* The library is paired with one Drive folder (e.g. `Pictures\Photos` ↔ `My Drive/Photos`), chosen with **Change…** at the top of the tab and remembered per library and Google account. Without Drive (not connected, or not supported on the platform) Organize works as in stage 1 and shows no Drive status.
* PhotoSift lists the paired Drive folder with all subfolders (metadata only) when the tab is shown (unless it was read in the last two minutes) and on **Refresh**, and compares by **relative path and MD5** (local hashes from the hash cache; folder names match ignoring case). After moving or deleting photos, only the local side is compared again. Reading and comparing run in the background with progress next to the Drive folder; sorting goes on meanwhile. Photos that cannot be read count as not in Drive yet and are listed under Problems.
  * **On both:** the matching Drive folder has a file with the same contents.
  * **Not in Drive yet:** a local photo whose contents are not in the matching Drive folder. These form the **Upload queue**.
  * **Only in Drive:** a Drive file whose contents are not in the matching local folder. Shown with Drive's thumbnail (as in Find duplicates), slightly faded.
* The tree shows the library's folders and Drive folders that exist only in Drive. Each folder has a badge for its own photos (not its subfolders'): `↑ 4` (photos not in Drive yet), **Synced**, or **Only in Drive**. Folders only in Drive are not created on this computer and cannot be renamed, deleted, made favorites, moved, or moved into. The Inbox has no Drive status in this stage. A local folder that does not exist in Drive has a dashed icon (it is created on upload). A legend at the bottom of the left column explains the colors.
* A folder's grid has filters **All**, **Not in Drive yet**, **Only in Drive**, **On both**, and its subtitle counts each. Each photo has a small mark (↑ not in Drive yet, ✓ on both, ☁ only in Drive). Photos hidden by a filter are no longer selected.
* **Only in Drive** photos are read-only in this version: they cannot be selected, moved or deleted from Organize, and nothing in Drive is ever changed except by uploading (stage 3).

**Stage 3 – Uploading from Organize:**
* **Upload queue** (a row at the top of the tree, below the Inbox, with a count) lists every photo in the library that is not in Drive yet, from all folders, each with the folder it goes to (e.g. "→ 2024 / Summer"). It is shown once the library is compared with Drive. Sorting a new photo into a library folder puts it in the queue; **Back to Inbox** moves selected photos (from the queue or a library folder) back to the Inbox folder itself. Photos in the queue can be moved and moved to the trash as in any folder. There is no separate queue to manage: the queue is what the library has and Drive does not. The queue cannot be renamed, deleted, made a favorite, or dropped on.
* **Inbox:** once compared, photos whose contents are anywhere in the paired Drive folder are marked **✓ In Drive**, with the folder in the tooltip (e.g. "Same photo in 2024 / Summer"); **Select the N already in Drive** selects them, e.g. to move them to the trash with Delete. Other Inbox photos are marked **New**. The Inbox's subtitle counts both.
* **Upload N photos (size)…** (next to the Drive folder) opens a review: the photos per folder, which Drive folders will be created, that photos Drive already has (same contents, anywhere in the paired folder) are skipped and stay in the queue, identical photos are uploaded once, and what happens on the computer afterwards (in this stage: nothing). Nothing is sent before **Upload** in it; **Cancel** closes it. While the review is open and while uploading, photos cannot be moved or deleted. Uploading needs Drive connected with permission to upload; otherwise the button is disabled and says why.
* Files go to the same relative path in the paired Drive folder (folder names match ignoring case, as in the comparison). Uploading uses the upload engine of section 10 unchanged: resumable sessions, the upload journal, MD5 verification, numbered names for different files with the same name, three files at a time, progress with speed and Cancel. Unlike the Upload tab, a file the journal has as uploaded is not skipped when it is in the queue (e.g. it was deleted in Drive since): the comparison decides. Failed files are listed under Problems and stay in the queue. After uploading, Drive is read again.
* **Everything is in Google Drive** is shown when the queue is empty.

**Stage 4 – What stays on the computer:**
* A setting in the left column, **After upload, on this computer** (remembered per library; shown once the library is paired), with a line saying what the choice means:
  * **Everything (full mirror)** (the default): nothing is moved to the trash.
  * **Chosen folders:** folders with **Keep this folder on this computer** ticked keep their copies; the others' uploaded photos go to the trash. The tick is above the selected folder's photos; ticking a folder keeps its subfolders too (theirs then reads "Kept on this computer with 2024" and cannot be changed there). Kept folders are marked **kept** in the tree. The ticks are remembered per library and follow a folder that is renamed or moved.
  * **Nothing (waiting area):** all uploaded photos go to the trash. Their folders stay in the tree as **Only in Drive**.
* What goes: the photos this upload sent, and identical copies of them in the queue, from folders not kept. Photos skipped because Drive already has them in another folder stay (they stay in the queue). Nothing goes after a cancel; after failures or a stop, only what was sent.
* Moving to the trash follows section 10's rules exactly: each file is hashed again right before, and goes only when Drive confirmed a file with that MD5; files that changed or are not confirmed are kept and listed under Problems; emptied folders go to the trash too, never the library folder or the Inbox folder. The review before uploading states plainly how many photos (and their size) will be moved to the trash, per folder; **Upload** there is the confirmation. Nothing is ever deleted permanently. Afterwards the folders and Drive are read again.
* **Download N from Drive (size):** above the photos of a folder kept on the computer (full mirror, or a kept folder) that has Only-in-Drive photos; it copies them into the local folder, one at a time, with progress and Cancel. Downloads are verified against Drive's MD5 (the copy is read back from the disk), written to a temporary file in the folder and renamed only when complete, keep Drive's modification date, and never replace an existing file (a different file with the same name gets a numbered name, e.g. `IMG_1 (1).jpg`; a file with the same name and contents counts as here already). Characters a file name cannot have become `_`. Files that fail or do not match are listed under Problems and leave nothing behind. Photo contents are downloaded only when the user asks for this. Folders that exist only in Drive are not downloaded in this version.

**Stage 5 – Similar folder names:**
* When a library folder that would be created in Drive has a sibling in Drive with a similar name, Organize asks before uploading: e.g. **"2025 / Ski trip" is not in Drive. Drive has a folder with a similar name, 2025 / Skiing. Same trip?** with **Use "Skiing"** (the local folder is renamed to match, and its photos go there) and **Keep "Ski trip" as a new folder** (remembered, not asked again). The review dialog repeats an open question. Names are similar when, ignoring case, they differ by at most two letters, or the first word of one (at least three letters) starts the first word of the other.

---

## 13. Future Features (Post-MVP)
* Scheduled background scanning.
* EXIF handling (the ability to copy metadata from a duplicate before deleting it).
* Support for additional cloud services (OneDrive, Dropbox).
* **Capture time and place (groundwork for event-based organization and a timeline):** PhotoSift reads when and where a photo or video was taken with its own small reader (no external library), reading only the start of a file and a video's header:
  * **JPEG:** EXIF capture time (`DateTimeOriginal`, else when digitized or saved), its UTC offset when the camera wrote one, the GPS position, the camera (make and model), and the size from the frame header (turned by the EXIF orientation).
  * **HEIC/HEIF (iPhone and many Android phones; also AVIF):** the same EXIF data as JPEG (from the photo's `Exif` item, stored in the file or inside its `meta` box), and the primary image's size (`ispe`), turned by its rotation (`irot`); the EXIF orientation is not applied again.
  * **Time zone from GPS:** when a photo has no UTC offset but has a GPS date and time (always UTC), the offset is the difference between the camera's clock and the GPS time, if that is a whole quarter hour within 3 minutes and at most 14 hours; otherwise it stays unknown. An offset written by the camera always wins.
  * **Fractions of a second** (`SubSecTimeOriginal` and its siblings) are added to the time, so burst photos keep their order.
  * **PNG:** the size only.
  * **MP4/MOV videos:** Apple's local creation date, ISO 6709 location and camera when present; otherwise the movie header's creation time (UTC, shown in the computer's time zone) and the `©xyz` location (Android). Also the length, and the video track's size (turned when the track is rotated, as phones do when filming upright).
  * **When the contents say nothing:** a date in the file name (`IMG_20250612_140322`, `PXL_…`, `IMG-20250612-WA0001` (date only), `Screenshot_2025-06-12-14-03-22`, …), else the file's modified date, marked as uncertain.
  * Damaged or unexpected files give no or partial metadata and never stop the app; files that cannot be read are reported. A 0,0 position or an all-zero date counts as none.
  * **Not yet:** WebP, EXIF in PNG, and RAW files (issue #31).
* **Event-based photo organization:** The user enters a folder name (e.g., "Vacation" or "Party") and selects a reference photo. The app suggests related photos, which the user can review and select; the user can also add photos manually. After confirmation, the app creates the named folder and moves the selected photos into it. This feature supports both local folders and Google Drive.

---

## 14. MVP Acceptance Criteria
* Only supported image files in the selected local folders and subfolders are scanned; non-image files are excluded.
* Files with identical contents are grouped together regardless of filename or folder. Groups contain all copies, including groups with three or more files; modified or re-encoded images are not grouped as exact duplicates.
* A master-folder selection keeps copies in any of the selected master folders and marks matching copies outside all of them for deletion. If no copy exists in a master folder, no file in that group is selected automatically.
* A user can review the selected files and paths, and no file is moved to the trash without explicit confirmation.
* Before deletion, each selected file is revalidated against its scanned hash. Changed, missing, or unreadable files are not moved to the trash and are reported.
* A scan can be canceled. Canceled scans and scans with files that could not be read are labeled incomplete; their results can be reviewed, but cannot be used to delete files.
* Unreadable or inaccessible files are reported with their paths and reasons, without stopping the scan of other files.
* If a thumbnail cannot be generated for an image, a placeholder is shown and duplicate detection still works.
