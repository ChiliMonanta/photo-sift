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
The app scans the selected local folders, including subfolders, and groups exact duplicates using MD5 hashes. **Every local file is read and hashed on every scan:** PhotoSift keeps no hashes between runs or comparisons (no hash cache anywhere: not in Find duplicates, Import, Organize, or uploading), so a file whose contents changed while its size and date stayed the same is still compared correctly. A large folder therefore takes as long as reading all of it. **Photos and videos** (the same formats as phone import) are compared alike, by every byte; previews of videos come from the operating system, as in Organize. After the scan, the status line says how many photos and videos were read and hashed on this computer and how many came from Google Drive. Files with identical contents are considered duplicates regardless of filename or folder. A group can contain two or more copies; re-encoded or otherwise modified images are not considered exact duplicates.

### C. Review and Management
* **Duplicate group review:** Show every file in a group, including groups with more than two copies. Show filenames and paths so copies can be identified even when they are in different folders or have different names.
* **Thumbnails:** Show one thumbnail per duplicate group for visual confirmation. Load it only when the group is displayed, reuse it for the group's files, and limit concurrent requests to keep the interface responsive. If a thumbnail cannot be generated, show a placeholder; this must not prevent duplicate detection.
* **Choose files to delete:** Users can manually mark one or more files in each group for deletion. At least one copy in each group must stay unmarked: the last unmarked copy cannot be marked and is labeled as kept.
* **One list of folders to scan; ★ marks the master folders:** every folder in the list (on this computer, or in Google Drive) is scanned. Each row has **☆/★** to make it a master folder or an ordinary folder again, and **✕** to stop scanning it (it is then no longer a master folder either; nothing in it changes). **+ Add** on the list's header row (as in Organize) offers **Folder on this computer…** and **Google Drive folder…**, which opens the Drive folder browser (it says to connect Google Drive first, top right, when not connected); the browser can add a Drive folder directly as a master folder (★). Cloud storage is named by its provider, so other providers can be added to the menu later. A folder inside another one in the list can be its own row, e.g. a ★ subfolder of a scanned folder; each file is still counted once. There is no separate master folder list: a master folder is always scanned. Master folders saved by earlier versions that were not among the folders to scan are added to the list as ★ rows. Above the results, as in Organize: **Select by master folders** (shown when there are master folders) marks the copies outside them again, also ones the user unmarked, and **Select none** unmarks every copy. The master folder rule is also applied by itself after a scan and whenever the master folders change.
* **Master folders:** In groups with a copy in any master folder, keep the copies in the master folders and automatically mark all copies outside every master folder for deletion, regardless of filename. Users do not need to select each file to delete. If a group has no copy in a master folder, nothing is selected automatically. Copies within master folders, including duplicates spread across several master folders, are left untouched by this rule. Making a folder a master folder or an ordinary one again, or removing a master folder from the list, reapplies the rule: marks the rule set earlier that no longer apply are removed, while marks the user set manually are never changed. Proposed deletions can be reviewed and must be confirmed before execution. While the confirmed files are checked and moved to the trash, the window is covered by a progress panel ("… 12 of 40", locked meanwhile) with **Cancel**, which stops after the file being handled: files moved already stay in the trash, the rest stay where they are and are reported as skipped. **Folders left empty:** after files on this computer are moved to the trash, the folders this left empty (no subfolders, no files except the OS's own such as Thumbs.db) go to the trash too, also the folders above them that became empty; never a scanned folder or a master folder (or one holding it). Folders that still hold anything are kept without a word; ones that could not be moved are listed in the result. Google Drive folders are not removed. The review list and the result list use compact rows.
* **Keeping from the results (right-click a file, or the menu key):**
  * **Keep this copy, mark the others:** marks the other copies in that group for deletion and unmarks this one. Read-only Google Drive copies stay unmarked. A copy kept this way is never marked by the master folder rule later; **Select none** and a new scan forget it.
  * **Keep everything in folder (adds a master folder):** a submenu with the file's folder and the folders above it, up to the scanned folder it was found in (local folders shown from the scanned folder's name on; Drive folders as `My Drive/…`). Choosing one makes it a master folder (★; added to the list when it is not there) and applies the rule to all groups; its ★ can be clicked again to undo it.
  * Nothing is deleted until the user reviews and confirms. A hint above the results mentions the menu.
* **Safe deletion:**
  * Move local files to the operating system's trash; never permanently delete them.
  * Show the files and paths selected for deletion and require explicit confirmation.
  * Before moving a file to the trash, verify that it still exists and has the same hash as during the scan. If it has changed or cannot be verified, skip it and report the reason.
  * At least one copy in every group is always kept: if every copy in a group is selected, or none of the kept copies still matches the scanned hash, the group's selected files are skipped and reported.
  * Symbolic links and junctions are not followed or scanned (they are reported as notes), so a file cannot appear as a duplicate of itself. Overlapping selected folders are scanned only once.
  * On Windows, files are moved to the Recycle Bin only on local fixed drives; files on network or removable drives are skipped and reported, because Windows may delete them permanently.
* **Result windows** (here and in Organize): the key results first ("230 moved to trash, 3 skipped, 0 failed."), then the problems by **kind**, not file by file, so the window stays short for 3 files or 3,000 and long paths never hide the file name. Each kind says how many (e.g. "3 file(s) were skipped and left where they are"), why, with the most common reasons and how often each happened (at most 3; the others are counted), and where the files are now and what to do. **Copy log** copies every file, with its full path and what happened to it, to the clipboard.

---

## 3. Technology Stack (.NET Ecosystem)

| Component | Choice | Rationale |
| :--- | :--- | :--- |
| **Target framework** | **.NET 10 (net10.0)** | Cross-platform with high performance. |
| **UI framework** | **Avalonia UI** + `CommunityToolkit.Mvvm` | A truly cross-platform GUI for Linux, macOS, and Windows. |
| **Local database** | `Microsoft.Data.Sqlite` or **LiteDB** | The settings and the upload journal. No hashes are kept: files are read and hashed whenever they are compared (the hash cache of earlier versions is deleted at start). |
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
2. **Consumer (worker pool):** Reads and hashes every local file in parallel, on every scan (nothing is cached).

---

## 7. Non-Functional Requirements
* **Performance:** Asynchronous/multithreaded scanning so the UI never freezes, with a clear progress indicator. Users can cancel a scan.
* **Privacy:** Hashing is performed locally on the user's computer. No image data is sent to third-party servers. The check for a new version (below) asks only GitHub, with "PhotoSift/version" and no personal data; GitHub sees the request as it sees any web page visit. It can be turned off in About.
* **Remembered between runs:** the folders to scan in **Find duplicates** and which of them are master folders (Google Drive folders with their path; a folder that is gone or belongs to another Google account stays in the list, and the scan reports it, so the user sees why and can remove it), the open tab (a tab not shown now opens **Find duplicates**), and the window's size, position and maximized state (a position no longer on any screen, e.g. after a monitor was removed, is not used, and a size larger than the screen is made to fit). Scan results and marks are never remembered: after a restart, deletion needs a new complete scan. Settings are kept with the app's other data on the computer.
* **Help tips:** instructions on how a section works (e.g. how to select photos, what master folders do, how to connect a phone) are shown as tips in a light box with a ✕, until the user closes them; closed tips are remembered. A small ⓘ in each section's corner shows its tip again (or hides it), and **ⓘ Show tips** at the top right (shown only when some tips are closed) brings them all back. Texts about the current state are always shown and are not tips: status lines, progress, counts, problems, warnings and questions, empty states (e.g. "The queue is empty…"), safety notes in lists, paths, and the Google Drive connection.
* **Error handling:** Report unreadable, inaccessible, or unsupported files with their paths and reasons, and continue scanning other files. If a scan is canceled or any file cannot be scanned, mark the results incomplete; users can review them, but deletion is disabled until a complete scan has finished.
* **Distribution:** Releases are published as GitHub Releases with self-contained, single-file builds (no .NET installation required) for Windows x64 (`.zip`), macOS Apple Silicon and Intel (`PhotoSift.app` in a `.zip`), and Linux x64 (`.tar.gz`), plus a `SHA256SUMS.txt`. Pushing a `vX.Y.Z` tag (or `vX.Y.Z-suffix` for a pre-release) runs the tests on all three platforms and creates a draft release that a maintainer publishes manually. Builds are not code-signed for 0.x releases; the release notes explain how to open the app despite OS warnings. The app shows its version in the window title.
* **New versions (no automatic updating):** PhotoSift tells the user when a newer version is published and links to it; it never downloads or installs anything.
  * **The check:** GitHub's latest published release (`api.github.com/repos/ChiliMonanta/photo-sift/releases/latest`; drafts and pre-releases are left out), compared with the running version. Automatically in the background at startup, at most once a day, when **Check for updates automatically** is on (the default; remembered). Not automatically for builds made on a computer or by CI (version 0.0.0-…). It never delays startup or anything else, and gives up after 10 seconds.
  * **Without GitHub:** when GitHub cannot be reached (offline, a firewall, an error answer), nothing is shown, nothing else is affected, and the next start tries again. Only **Check for updates** in About, clicked by the user, says it could not check, and why.
  * **The bar:** a small bar at the top of the window, never a popup and never in the way of what is running: "PhotoSift 1.3.0 is available (you have 1.2.0)." with **Download…** (opens the release page on GitHub, with what is new and the files; the user downloads and installs), **Skip this version** (no bar for it again; a later version is shown), and **✕** (hidden until the next start). A newer version found before is shown at startup without asking GitHub again.
  * **Links:** only to PhotoSift's pages on GitHub, built from the version number (`…/releases/tag/vX.Y.Z`), never a link from GitHub's answer.
  * **About** (top right): the version, a short description and the license (MIT), links to the repository, all releases and **Report a problem** (GitHub Issues), **Check for updates automatically**, and **Check for updates** (says "You have the latest version", that a newer one is available — shown even if it was skipped — or why it could not check).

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
3. **Upload (implemented on Windows):** from Organize's Outbox; see sections 10 and 12.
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
* The Google Drive account is in the window's top right corner, beside the tabs, for every tab: **Connect Google Drive…** when signed out (with why, in short, and **Cancel sign-in** while signing in), or the account ("☁ you@gmail.com ▾") with a menu: **Allow uploads…** (for a read-only sign-in) and **Disconnect**. Connecting and disconnecting are disabled while a scan, deletion, or upload runs. In **Find duplicates**, **+ Add → Google Drive folder…** opens the Drive folder browser, to add Drive folders to scan (as in Organize, there is no separate Google Drive section).
* Google requires verification for public apps that use restricted Drive scopes (privacy policy and home page on a verified domain, a demo video, and a scope justification). Until verified, the app runs in Testing mode with listed test users.

**Safety:** if a scanned local folder is inside a Google Drive for desktop folder (e.g. `G:\My Drive`, `~/Library/CloudStorage/GoogleDrive-*`) and Drive is also scanned through the API, the app warns that the same file may appear twice and that deleting the local copy also deletes it from Drive. When deleting, such a local copy and a Drive copy never count as each other's kept copy (stage 4).

**Not covered:** Google Photos (a separate service, not visible through the Drive API).

---

## 9. Import from Phone (Post-MVP)

Copies photos and videos from a phone to the computer, in its own **"Import from phone"** tab. The tabs follow the usual workflow: **1 · Import from phone**, **2 · Find duplicates**, **3 · Organize** (sorting, and uploading to Google Drive).

* **Sources:** Android phones (unlocked, USB mode "File transfer") and iPhones (unlocked, "Trust this computer") through Windows Portable Devices; on other platforms phones are not available yet. Any folder can also be imported from (e.g. a memory card, or a phone the OS mounts as a folder). From phones, the `DCIM`, `Pictures`, and `Movies` folders of each storage are imported.
* **Files:** the image formats PhotoSift scans, plus common video formats (MP4, MOV, 3GP, MKV, and others). Other files are ignored.
* **Copy only, unless asked:** copying never changes or deletes anything on the phone. Files are removed from the phone only when the user asks for it, with the option or with **Remove selected** (below), and only after their copy is verified.
* **No record of earlier imports:** what is already copied is decided by the destination folder alone (below). The intended workflow is to remove photos from the phone once they are copied, so sorting them away from the destination later does not matter.
* **Remove each selected file from the phone once its copy is verified** (a checkbox, remembered, off at first) frees space on the phone (or memory card) as part of **Start copy**. Start copy then first asks, stating the number and size of the selected files and that they are deleted for good (or moved to the trash for a folder). Only the **selected** files are removed, never others: what is removed is what the user sees ticked.
  * **One file at a time:** each file is copied, its copy verified, and the file removed from the source, before the next file is copied. So a cancel, a stop (three failures in a row, a full disk) or a pulled cable leaves every file either still on the source, or verified on the computer and removed; nothing waits for the end of the run. A removal that has started is finished when Cancel is clicked. Each file leaves the list as soon as it is removed from the source.
  * Before a copied file is removed, the copy and its new name are written through to the disk (not only to the OS cache), so a power cut right after cannot lose it.
  * A file copied (or found identical in the destination) but not removed, e.g. because the phone refused, stays on the phone and is listed under Problems; after three such files in a row the import stops.
  * Files the destination already had and that were not selected stay on the source. The status says how many, and that **Select in destination**, then **Remove selected**, removes them.
* **Removing from the source** (with the option above, and with **Remove selected**) needs a **verified copy**: a file copied in this run, whose copy on disk matched the MD5 of the data read from the source and is still there with the same size; or a file already in the destination (same path and size, below), which is read from the source again and must have the same MD5 as its copy. Everything else is kept, and copies with other contents are listed under Problems. The copy is checked again (exists, same size) right before each file is removed.
  * **Phones:** files are deleted permanently. Phones have no trash over USB, so this is the one exception to the rule that PhotoSift never deletes permanently, and the confirmation says so. The phone is connected with write access only for this step.
  * **Folders and memory cards:** files are moved to the computer's trash.
  * Removing stops after three files in a row fail (e.g. the phone was disconnected) and can be canceled.
* **Destination:** a folder the user chooses (remembered; default: the user's Pictures folder). The phone's folder structure is kept below a folder named after the phone, e.g. `Pictures\Pixel 8\Internal shared storage\DCIM\Camera\IMG_1.jpg`. Copies get the source file's modification date. Names are made valid for the file system, and paths from the phone can never point outside the destination.
* **Check before copying:** the app lists **every** photo and video on the source, and each row says whether the destination folder has it: **In destination** (in green) or **Not copied**. Nothing is hidden. The summary counts the files on the source (and their size), how many are in the destination folder, and how many are not copied (and their size). It refuses to start if the destination drive does not have room for the files to copy plus a margin, or if the destination is inside the folder being imported from.
* **Choosing files:** the list shows name, folder, date, size and state, newest first, each with a checkbox; the files not in the destination are selected at first, and only the selected files are copied (a file the destination has can be selected too; an identical copy is not made twice). **Select all** and **Select none** help, and **Select 5 / 10 / 25 / 50 %** selects that share of the files not copied yet (rounded up, at least one) and nothing else: the **newest** ones, or ones **spread over time** (evenly from the oldest to the newest, e.g. to try an import first). Files without a date count as the oldest. When the selected files do not fit on the destination drive, the user can select fewer; the room is checked again for the selection. **Start copy** can be clicked only when files are ticked (so Check comes first); the option to remove files after copying does not change that.
* **Select in destination** selects exactly the files the destination folder has (In destination or Copied).
* **Remove selected from the phone…** (for a folder or memory card: **Move selected to the trash…**) frees space on the source: it asks first, stating the number and size of the selected files, how many of them are not in the destination folder, and that files deleted from a phone cannot be restored. Only after **Remove** is anything removed, and only the selected files whose copy is verified now (by the rules under "Removing from the source"); the others are kept, and the status says how many and why. Removed files leave the list.
* **After copying,** the list stays: each copied file shows **Copied** and is no longer selected, failed files show **Failed** (the reason in their tooltip) and stay selected to try again, and files removed from the source leave the list (the summary counts how many were removed; Check reads the source again). **Check** reads the source again.
* **Smart copying:**
  * A file is already copied when the destination has a file at its path (below the folder named after the phone), or at a numbered name of it, with the same size. Those files are skipped without reading them. A photo moved away from the destination (e.g. sorted) is new again and copied again if it is still on the phone.
  * A different file with the same name at the destination is kept, and the new copy gets a numbered name (`IMG_1 (2).jpg`). An identical file already there (same MD5, also under a numbered name) is not copied twice.
* **Safe and resumable:**
  * Each file is written to a `<name>.photosift-partial` file first, flushed to disk, and checked: the size must match the source, and the data on disk must have the same MD5 as the data read. Only then is it renamed to its real name. A broken or incomplete file therefore never gets a real name.
  * If an import is canceled, the app closes or crashes, the computer loses power, or the phone is disconnected, the next check finds the partial files left in the destination, tells the user, removes them, and copies those files again. Clicking **Start copy** again continues with the files that are left (the ones not in the destination yet).
  * A file that fails (e.g. it arrives shorter than reported) is discarded, reported with the reason, and tried again next time. After three failures in a row, or when the destination drive is full, the import stops and says why.
* **Progress:** files left out of the total, bytes copied, current file, speed, and estimated time left, with a Cancel button. Afterwards: how many files were copied, already on the computer, and failed, with the reason for each failure.
* **iPhone:** with "Transfer to Mac or PC: Automatic", iOS converts photos while copying, so their size differs from what the phone reports and they fail the check. The app tells users to choose "Keep Originals".

---

## 10. Uploading to Google Drive (Post-MVP)

Uploading is done from **Organize** (section 12): photos are placed in Google Drive folders and uploaded from its Outbox. (The separate **Upload to Google Drive** tab is gone; Organize does what it did.) This section describes the upload itself.

* **Files:** the same photo and video formats as phone import. Empty files are reported and not uploaded.
* **Add only:** existing Drive files are never changed or deleted. Local files are only read while uploading; afterwards the uploaded ones go to the OS trash (section 12, **Uploaded photos**). The only exception in Drive is PhotoSift's own upload that fails verification (below), which goes to the Drive trash, where it can be restored.
* **Folders in Drive:** each photo goes to the Drive folder it was placed in. Folders are created as needed (planned folders, section 12); an existing folder with the same name (ignoring case) is used.
* **Smart uploading:**
  * Only the Drive folders the photos go to are read (and the folders on the way down to them), never the rest of the Drive folder: a large library would take long to read, and duplicates elsewhere are what Find duplicates is for (the tabs are used in order: import, find duplicates, organize). Photos whose contents (MD5) are already in the folder they go to are skipped, whatever their name, so running the queue again never puts the same photo twice in a folder; they count as uploaded and the review says so.
  * Identical waiting photos are uploaded once.
  * A different file with the same name in the Drive folder is kept, and the upload gets a numbered name (`IMG_1 (2).jpg`).
  * Every local photo is read and hashed for each plan (no hash is kept).
* **Safe and resumable:**
  * Files are sent with Google's resumable uploads, in chunks of 16 MiB (most photos go in one request), three files at a time; folders are created and names chosen one at a time, so two files never create the same folder twice or take the same name. A cancel, a stop, or three failed files in a row end the whole run; files being sent keep their session and continue next time. A file appears in Drive only once all its bytes have arrived.
  * An upload journal (SQLite, in the user's local app data) records each upload session before the first byte is sent, so an upload that was canceled, or cut off by closing the app or a dropped network, continues where it stopped next time (an expired session, after about a week, starts the file again). The journal never decides what is uploaded: the Outbox does.
  * After a network or server error, the app waits (1, 2, 4… seconds), asks Google how much arrived, and continues; after five retries the file fails and stays in the Outbox. A full Google storage stops the upload with that reason.
  * Each uploaded file is verified: Drive's MD5 must match the local file's MD5 from the review. A local file that changed after the review is not uploaded. If Drive's copy does not match, it is moved to the Drive trash and reported, and the photo stays in the Outbox.
  * Uploaded files get the local file's modification date in Drive.
* **Security:** the access token is only sent to `https://www.googleapis.com/upload/drive/...` session addresses; any other session address from the server is refused.
* **Not covered:** Google Photos (its API no longer lets apps see a user's whole library, so duplicates could not be checked), shared drives, and deleting from Drive.

---

## 11. Sort Photos (Post-MVP)

Sorting photos into folders, in the **"Sort photos"** tab (after **Find duplicates**); it becomes the **Organize** tab (section 12). The first version is manual; automatic sorting (e.g. by date, place, or event) builds on it later.

* **Photo folder:** the user chooses a local folder (remembered). The tab shows its folders as a tree, with the number of photos and videos directly in each folder. Hidden and system folders and symbolic links are skipped. Above the tree, small buttons (as in VS Code's Explorer) make a **new folder**, expand all folders (**+**), collapse all folders except the photo folder (**−**), and **Refresh** (⟳) reads the folders and photos again. The selected folder and the open folders are remembered per photo folder, so the tree opens where the user left it (the photo folder when the remembered folder is gone).
* **Photos:** selecting a folder shows its photos and videos (the same formats as phone import) as a grid of previews. Previews load only for the photos shown, from local files. Opening another folder stops the previews still loading (or waiting their turn) for the folder shown before, so the new folder's previews come first; going back loads the rest again, and Google Drive previews already downloaded are shown at once. Photos are turned the way their EXIF orientation says (phones often store a photo sideways and only tag how to turn it), as File Explorer and Google Drive show them; the same goes for the previews in Find duplicates. Formats the app cannot decode itself, including videos, use the operating system's own preview, as its file manager shows it: the Windows shell thumbnail (a frame from a video with the codecs Windows has; HEIC when the HEIF extension is installed), Quick Look on macOS, and on Linux a video frame from `ffmpegthumbnailer` when installed. **Videos the system's previews cannot show** (e.g. iPhone HDR video, HEVC 10-bit with Dolby Vision, which Windows 10's thumbnail service cannot read) get a frame another way. **Windows:** PhotoSift reads a frame itself with Windows' own video system (Media Foundation), as video players do, with the codecs Windows has (for iPhone video: HEVC Video Extensions from Microsoft); Media Foundation scales it and converts it to ordinary 8-bit colors, and a video recorded sideways is turned as it is shown. Only Microsoft's code runs, so nothing from anyone else is ever recommended or used on Windows; when no decoder is installed, the tile says so (HEVC Video Extensions from the Microsoft Store). **macOS and Linux:** FFmpeg, only when the user has installed it **and** turned on **Use FFmpeg for video previews** (off at first, remembered). FFmpeg is only looked for in the folders on PATH and its usual install places (Homebrew, /usr/local/bin, /usr/bin), never in the current folder, and looked up each time. It only reads a frame into a temporary folder; videos are never changed. Only when a video has no preview for this reason, the tab (Organize or Find duplicates) shows a note: FFmpeg is free and open source and used only for previews of videos, never changing, moving or sending them; that ffmpeg.org only publishes the source code and the programs are built by others; how to install it from a source that builds it itself (macOS: Homebrew, `brew install ffmpeg`; Linux: the distribution's signed package), not from other places; a link to https://ffmpeg.org/download.html; and the switch. When FFmpeg is installed already, the note only says to turn it on. ✕ hides the note until PhotoSift is started again. Only real previews are used, never a file type icon; without one the tile shows a placeholder ("Video" for videos). Videos have a **play button** in the corner with their length ("▶ 0:12", read from the video's header): clicking it plays the video in the system's player, as double-click does, without changing the selection; under the pointer it grows a little and shows a hand cursor and "Play in your video player". **Photos and videos only in Google Drive** open on their own page on drive.google.com in the web browser (double-click, or a video's play button): photos are shown large and videos play in Google's player, also formats this computer cannot decode. The link names the signed-in Google account, so a browser signed in to several uses that one. Nothing is downloaded to this computer. Their length is not shown (it is read from a file on this computer). No video library or ffmpeg is bundled. Photos are selected as in file managers:
  * A click selects only that photo; **Ctrl**+click (Cmd on macOS) adds or removes it; **Shift**+click selects the range from the last clicked photo (Ctrl+Shift adds the range). Each tile also has a checkbox in its corner that adds or removes the photo, like Ctrl+click, for users who do not know the keys.
  * Selected photos have an accent background; the photo with the keyboard focus has a frame. Clicking a photo gives the grid the keyboard focus.
  * Keys: the arrow keys (one row up or down), Page Up/Down and Home/End move the focus and select that photo; with **Shift** they select the range from the last clicked photo; with **Ctrl** only the focus moves, and **Space** adds or removes the focused photo. **Ctrl+A** selects all, **Esc** none (also **Select all** and **Select none**).
  * **Double-click** a photo or video, or press **Enter** on the focused one, to open it in the app the operating system uses for it (e.g. play a video in the system's player). PhotoSift does not play videos itself. A file that is gone, or that the system cannot open, is reported in the status line. On Windows the file is opened through File Explorer, as a double-click there would (starting the app directly fails for Store apps such as Media Player or Photos in some setups); on macOS with `open`, on Linux with `xdg-open`. Only photo and video files are ever opened, never programs.
  * **Delete** (the key, or the **Move to trash** button next to Select all / Select none) moves the selected photos to the OS trash at once, without asking, like File Explorer (approved exception to the confirmation rule; see CLAUDE.md). The status line says what was moved and that it can be restored from the trash; nothing is deleted permanently. A photo that changed (size or date) since the folder was read, or is gone, is kept and listed under Problems. The focus moves to the next remaining photo. Undo last move does not bring deleted photos back; the trash does.
* **Editing in the tree, as in File Explorer:** New folder and Rename are typed directly in the folder tree; there is no separate name box. **Enter** saves, **Esc** cancels, and clicking elsewhere saves (an invalid name then cancels, and the status line says why). An invalid or taken name after Enter is shown under the name, which stays editable. Right-clicking a folder selects it and opens a menu with **New folder** (Ctrl+Shift+N), **Rename** (F2; Enter on macOS, as in Finder), **Delete folder…** (Delete) and **Refresh**; the keys work on the selected folder in the tree (Ctrl+Shift+N also in the photo grid).
* **New folder:** a temporary row under the selected folder, named "New folder" (or "New folder (2)" … when taken) with the name selected for typing; nothing is created before Enter, and Esc removes the row. The folder is a subfolder of the selected folder, with a name that is valid on every OS (no `< > : " / \ | ? *`, no leading or trailing space or trailing period, no reserved Windows names). An existing folder is never replaced. The new folder is chosen as the move target.
* **Rename folder:** the selected folder's name becomes editable in the tree (same name rules; changing only upper/lower case works). The photo folder itself cannot be renamed. A name already used by another folder or file is refused.
* **Delete folder…** (in the folder menu, or the Delete key in the tree; named so it is not mistaken for deleting photos): moves the selected folder, with everything in it, to the OS trash (never a permanent delete), after the user confirms. The question says what the folder contains (photos and videos, other files including hidden ones, subfolders). If the contents change before the user confirms, the app asks again with the new contents. A folder that could not be moved to the trash is reported and left in place. The photo folder itself cannot be deleted. Afterwards the folder shown directly above the deleted one (inside open folders; the parent for a first subfolder) is selected, the open folders stay open, and the keyboard focus goes back to the tree, also after **Cancel** (or Esc). When the question appears, its **Delete folder** button has the keyboard focus, so Delete then Enter deletes a folder, and Esc cancels.
* **Moving folders:** a folder is dragged onto another folder to move it there, with everything in it, as in File Explorer (no question; it can be dragged back). Dropping it on the photo folder moves it to the top. The folder under the pointer is highlighted when the drop is allowed, and a closed folder opens when a dragged item stays over it for a moment. Not allowed: into itself or one of its own folders, where it already is, to another drive, or when the name is taken there (nothing is overwritten or merged; the status line says why). The photo folder itself cannot be moved. Within a folder, folders are always sorted by name, as on disk. The move is a rename on the same drive (nothing is copied), the moved folder stays selected, open folders stay open, and Undo last move is cleared.
* **The tree keeps its state:** reading the folders again (after a rename, a delete, or Refresh) keeps open folders open; a renamed folder stays open under its new name.
* **Move:** the selected photos are moved to the folder chosen under **Move selected to**.
  * Files are only renamed (moved within the same drive), never copied and deleted, so a move cannot lose data. Moves to another drive are refused.
  * Nothing is overwritten: a file with a taken name gets a numbered name (`IMG_1 (2).jpg`).
  * Missing files, files already in the target folder, and files that cannot be moved are skipped and listed under Problems with the reason.
* **Drag and drop:** photos can be dragged from the grid onto a folder in the tree; the folder is highlighted while it can take them. Dragging a selected photo moves all selected photos; dragging an unselected photo selects and moves only it. Dropping on the folder the photos are in does nothing. A drop moves files exactly like **Move**, and can be undone. Drags stay inside PhotoSift (photos are not offered to other apps, and files dropped from other apps are not accepted).
* **Undo last move:** moves the photos of the last move back where they were, unless another file has taken that place (then it is reported and nothing is replaced).
* **Favorite folders:** a **★ Favorites** section above the folder tree holds shortcuts to the folders the user sorts into most, so they need not be found in a large tree.
  * **The star in the tree:** each folder has a star at the right of its row. A favorite's star is filled (★) and always shown; other folders show an outline (☆) only on the row under the pointer and on the selected row. Clicking the star adds the folder to favorites or removes it, without selecting the folder or starting a drag.
  * **Also:** right-click a folder → **Add to favorites** / **Remove from favorites**, or right-click a favorite → **Remove from favorites**. Removing only removes the shortcut, never the folder or its photos.
  * **Using:** photos dropped on a favorite are moved exactly as when dropped on its folder in the tree (folders can be dropped on it too); both are highlighted during the drag. **Ctrl+1 … Ctrl+9** (⌘ on macOS) move the selected photos to favorites 1 to 9 (in the photo grid or the tree); the status line says why when nothing can be moved. Moves can be undone with **Undo last move**. Clicking a favorite shows its folder in the tree and its photos; the shown folder's favorite is highlighted.
  * Favorites are listed in the order they were added, with their photo count and shortcut; two favorites with the same name also show their parent folder (`2024/Summer`, `2025/Summer`).
  * They are remembered, for all photo folders together (section 12). A folder renamed or moved in PhotoSift keeps its favorite; a folder deleted in PhotoSift loses it. A favorite whose folder disappeared outside PhotoSift is shown as "(not found)" until the folder is back (Refresh) or the favorite is removed.
  * **Not yet:** reordering favorites, and favorites outside the photo folders.
* **Info bar:** a one-line bar under the photos (above **Move selected to**) shows details of the photo with the focus frame, so it follows clicks and the arrow keys. The **ⓘ Info** button turns it on and off (remembered).
  * **One photo:** name, file size, dimensions (as shown, turned by the camera's orientation), a video's length, when it was taken, the camera or phone, and the position (`59.3293° N, 18.0686° E`). Parts that are not known are left out. The date says where it came from when not from the photo itself: "(from the file name)", or "Modified … (when it was taken is unknown)". Dates and times use the system's short date and time format (e.g. `2025-06-12 14:03` with Swedish settings) and the computer's current time zone: a time whose offset from UTC is known (EXIF offset, videos) is converted to it, so a photo taken at 22:03 in Sydney reads 14:03 in Stockholm; a time without a known offset is shown as the camera wrote it. No UTC offset is shown. Coordinates always use a decimal point, so they can be pasted into map services.
  * **Map ↗** (shown when there is a position) opens the place on OpenStreetMap in the web browser; nothing is sent anywhere until it is clicked.
  * **Several selected:** how many, their total size, and the range of dates they were taken (e.g. "Taken 2025-06-12 – 2025-06-14"), plus how many have no known date. Dates are left out above 500 selected photos.
  * The details are read from the start of each file the first time it is shown here (in the background), using the metadata reader in section 13. A file that cannot be read says why.
* **Not yet:** sorting Google Drive folders, and moving sidecar files (e.g. `.xmp`, `.aae`) with their photos.

---

## 12. Organize (Post-MVP)

Sorting and uploading are one tab, **3 · Organize**, built on Sort photos (section 11). The tabs read as steps: **1 · Import from phone**, **2 · Find duplicates**, **3 · Organize**. Photos come in through an **Inbox** and are sorted once, into a folder on this computer or a folder in Google Drive. Sorting only **queues** them, in the **Outbox**: nothing moves and nothing is sent until the user runs the queue, after a review. Everything else Sort photos does keeps working (favorites, Ctrl+1 … 9, drag and drop, new/rename/move/delete folders, Delete to trash, Undo, the info bar, opening files).

**The tree:** **Inbox**, **Outbox**, the **photo folders** on this computer, and the **Google Drive folder** (once chosen). Each part is optional: **+ Add** on the tree's header row adds an Inbox (when there is none), a photo folder, or the Google Drive folder (when none is shown), and the **⋯** on the Inbox's, a photo folder's or the Drive folder's row (also in its right-click menu) has **Change folder…** and **Remove from Organize**. Removing only takes it out of Organize: no file or folder is changed, on this computer or in Google Drive, and it can be added again. With nothing added, the tab says to start with + Add. Folders on the computer and in Drive work alike: photos are dropped on them (or sent with the Move list or Ctrl+1 … 9), they can be favorites, and New folder works in both.

* **Inbox and photo folders are two kinds:** the Inbox is a **flat view** of the photos to sort (all its photos in one grid, also those in subfolders, no folder structure: phone dumps have only `DCIM\Camera`-like folders); a photo folder is shown **with its folder structure**, to sort photos into and organize (new, rename and move folders).
* **Photo folders:** any number of folders on this computer, each a root in the tree with its subfolders, in the order added (remembered). A folder that is a photo folder already, is inside one, or holds one is not added (the tab says why). A photo folder that cannot be read (e.g. an unplugged drive) stays in the tree, empty, under Problems. The photo folder of earlier versions is the first one; the queue, favorites, the remembered view and the Drive folder saved with it are kept. Photos queued to move into a removed photo folder stay in the Outbox (the status says how many). Favorites in a removed photo folder show as not found, and are back when it is added again.
* **Inbox:** at most one, optional. A folder the user chooses (remembered); at first the destination of Import from phone (by default the user's Pictures folder). It is shown at the top of the tree with the number of photos and videos in it, **including all its subfolders** (phone imports land in folders such as `Pixel 8\Internal shared storage\DCIM\Camera`), but **never the photo folders'** (when one is inside it) and **never photos in the Outbox**. Hidden and system folders and symbolic links are skipped. Selecting the Inbox shows all its photos in one grid, by when they were taken, oldest first (read like a book, from a date onwards): the capture time in the photo or video, else a date in the file name, else the modified date (which is often when a file was copied or edited); taken at the same time, by file name. Photos can be moved to the trash with Delete. Folders inside it that are left empty (by running the queue, or Delete) go to the trash too (by the rules for emptied folders), never the Inbox folder itself, the photo folder, or a folder in it. The Inbox cannot be renamed, deleted, made a favorite, or get new folders, and nothing can be dropped on it. When the Inbox folder is inside the photo folder, it is shown only as the Inbox; when it is the photo folder itself, it is not shown, and the tab says why. Its count is read again when the tab is shown and on **Refresh**.
* **Google Drive folder (Windows first, like all Drive features):** added with **+ Add → Google Drive folder…** (connect Google Drive first, top right), remembered per Google account. One Drive folder, of the signed-in account; photos are only sorted into it from this computer (photos already in Drive are not moved between Drive folders). Removing it keeps the photos queued for it in the Outbox; they are uploaded once it is added again. Without Drive (not connected, or not supported on the platform) Organize works with the computer alone. Only the Drive folder's **folder structure** is read (asking Drive for folders alone, no files) when the tab is shown and on **Refresh**, with progress next to it; sorting goes on meanwhile. It is shown in the tree as "Photos (Google Drive)" with its subfolders, each with a folder icon. **A Drive folder's photos are read from Drive when it is opened** (each time; nothing read earlier is shown), so its count is known only once opened; before that a Drive folder only counts the photos waiting to go there. A Drive folder's grid shows its photos in Drive (Drive's previews, read-only: they cannot be selected, moved or deleted here) and the photos queued for it.
* **No comparison with Drive in the Inbox:** Organize does not look for the Inbox's photos in Google Drive (no In Drive/New marks), so the Inbox's photos are not hashed to show it. Duplicates are found and cleaned up in **Find duplicates**; Organize only sorts. Whether Drive has a photo already is checked when it would be uploaded: photos whose contents are already in the Drive folder are not uploaded again, and the upload's review says which and where (see section 10).

**Sorting (queuing) photos:**
* Photos dropped on a folder are **queued** for it: on a folder on this computer, to be moved there; on a Drive folder, to be uploaded there. Nothing moves on this computer and nothing is sent. A photo is sorted once: queued photos leave the folder they were shown in (the Inbox or any folder) and show in the folder they go to as placeholders, with an orange frame and **→ Waiting to move** or **↑ Not uploaded**. The folder gets a badge with the number waiting (`→ 3` on this computer, `↑ 3` in Drive), and its count is the photos in it.
* **Sort by date into…** (on the Inbox) queues the selected photos and videos, or all in the Inbox when none is selected, for a folder per month below a photo folder or the Google Drive folder, chosen from its menu: `<year>/<year><month>`, e.g. `2024/202406`, by when each was taken (the capture time in the file, else a date in its name; the camera's clock time). The pattern is in one place in the code, so it can become a setting later.
  * Folders that are there are used (on this computer whatever their case), so there is never a second `2024` or `202406`. Missing ones are created on this computer at once (as New folder does there), and planned in Google Drive (created on upload, once).
  * Photos with no reliable capture time (only the file's modified date) or that cannot be read stay in the Inbox; the status says how many, to sort by hand.
  * Like any sorting it only queues: nothing is moved or uploaded until the queue runs, with its review. **Undo last move** takes the photos out of the Outbox again (folders created on this computer stay).
 (dropped on it, on this computer or in Drive), or taken out with **Back to Inbox** (then they are in the Inbox again, or just in their folder). They cannot be moved to the trash while queued. **Undo last move** undoes the last queuing, and after a run, the run's moves.
* A **folder on this computer** dropped on a Drive folder queues all its photos (and its subfolders') for a folder with its name inside the Drive folder, keeping the subfolders. Folders themselves dragged within the tree on this computer move at once, as in File Explorer.
* **New folder** in the Drive part creates a **planned** folder (dashed icon): it is created in Drive on upload, when photos queued for it are uploaded. An empty planned folder can be deleted again; Drive folders cannot be renamed or deleted here.
* Photos moved, or folders renamed or moved, on this computer by PhotoSift keep their places in the queue, and so do moves into them. A queued photo that is gone shows **⚠ Missing**. Deleting a folder on this computer takes its photos, and moves into it, out of the queue.
* The queue and planned folders are remembered (one Outbox for all folders; uploads with their Drive folder), so sorting can go on another day. Uploads queued for another Drive folder than the one chosen now stay in the Outbox, marked so, and are not uploaded.

**The Outbox and running the queue:**
* The **Outbox** row (below the Inbox, with the number waiting) shows every queued photo, each with where it goes: the moves, the uploads waiting, then the uploaded ones. **Empty Outbox…** starts over: after asking, it takes every photo out (waiting and uploaded) and forgets the planned Drive folders. Nothing on this computer or in Google Drive is changed; the photos are in the Inbox again.
* **Run queue: move N, upload M (size)…** (at the top of the tab) opens a dialog over the window, as **Review and move to trash…** in Find duplicates does. It shows **Preparing the queue** (with **Cancel**) while Drive and the photos are read, then a review: the moves per folder on this computer, the uploads per Drive folder, which Drive folders will be created, photos skipped because Drive already has them, identical photos uploaded once, missing photos, and what happens on this computer. Nothing moves or is sent before **Run** in it; **Cancel** closes it. While the review is open and while running, photos cannot be moved or queued. **Run** first moves the photos on this computer (folders that are gone keep their photos queued, under Problems), then uploads. Uploading needs Drive connected with permission to upload; otherwise the moves run and the review says why the uploads do not.
* **Running and the result:** after **Run** the dialog stays open and the rest of the window is locked. It shows each step (moving on this computer, uploading, moving the uploaded photos to the trash, reading the folders again) with its progress and the current photo. **Stop** ends the run after the current photo: photos not handled stay in the Outbox, and once stopped while moving, nothing is uploaded. While uploading the button is **Pause** (see below). When the run ends, the dialog shows the result (section 2, **Result windows**): the key results ("Moved 12 · Uploaded 40 · Moved to the trash 38 · Problems 2"), notes such as paused or stopped, and the problems by kind (could not be moved, could not be uploaded, uploaded but kept on this computer, Inbox folders left empty not moved to the trash), each saying where the photos are now and what to do. **Show the Outbox** (when photos are left there) closes it and opens the Outbox; **Copy log** copies what was done photo by photo (moved from → to, uploaded to which Drive folder, already in Drive, moved to the trash, each problem) with full paths; **Close** closes it. The summary stays under the tab, and the problems under Problems.
* Uploading follows section 10, with progress, speed and **Pause**. Failed photos are listed under Problems and stay in the Outbox. After running, the folders and Drive are read again: the moved photos are in their folders, the uploaded photos in their Drive folders, and planned folders that now exist are ordinary Drive folders.
* **Pause and resume:** **Pause** stops a running upload. **Resume upload (N photos, size)** continues it without a new review, also after closing PhotoSift or turning off the computer (or when an upload was cut off without a pause): the photos approved in its review are remembered with the Outbox, and files that were partly sent continue where they stopped. Photos queued after the pause go through a review as usual. When an upload runs to its end, photos left waiting (failed, or skipped because Drive has them elsewhere) are no longer resumed; they go through the review again.
* **Uploaded photos leave this computer by themselves (approved by the project owner):** right after an upload, each uploaded photo is moved to the OS trash on this computer (never deleted permanently; it can be restored from the trash), together with the folders this left empty: in the Inbox, and in photo folders (so a photo folder moved to Drive leaves no empty folders behind). Never a photo folder itself, the Inbox folder, a favorite, or a folder photos are still queued to move into; a folder that still holds anything stays. The review before **Run** says so, with how many, so running the queue is the confirmation. A photo goes only when it is read and hashed again and unchanged since the upload, and Google Drive is asked again right before that it has it (the folder it was placed in, then the whole Drive folder; nothing read earlier is used). Photos Drive already had in the folder they were placed in (not uploaded again) count as uploaded and go too. Others are kept on this computer, marked **✓ Uploaded** in the Outbox and listed under Problems with why; the next run checks them again, and **Clear uploaded** takes them out of the Outbox and keeps them (in the Inbox again if they are there). There is no separate "Move uploaded to trash" step.

**Destinations are storage adapters:** a folder on this computer and Google Drive are the two targets Organize sorts into, behind one interface, so later services fit without changing Organize (design and plan: `docs/storage-adapters.md`). This changes no behavior described here.

**Later:** similar folder names (e.g. asking whether "2025 / Ski trip" is the same as Drive's "2025 / Skiing" before creating it) are postponed.

---

## 13. Future Features (Post-MVP)
* Scheduled background scanning.
* EXIF handling (the ability to copy metadata from a duplicate before deleting it).
* Support for additional cloud services (OneDrive, Dropbox, AWS S3), as Organize targets through storage adapters (`docs/storage-adapters.md` §9).
* Copying to a folder on another drive (e.g. a NAS): today photos are only moved within the same drive (section 11). It would be a target that copies, verifies and keeps the original until the user moves it to the trash, like uploading (`docs/storage-adapters.md` §4.1).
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
