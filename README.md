# PhotoSift

Cross-platform desktop app (.NET 10, Avalonia) that finds exact duplicate photos in local folders and safely moves selected copies to the OS trash. See [SPEC.md](SPEC.md) for requirements.

![PhotoSift showing groups of identical photos, with the copies outside the master folder marked for deletion](docs/images/find-duplicates.png)

_Screenshots show generated demo images._

Scan folders, then tick the copies to delete, or let PhotoSift mark them: add **master folders** (copies outside them are marked), or right-click a file and choose **Keep this copy, mark the others** or **Keep everything in folder**, which makes that folder (or one above it) a master folder. Nothing is deleted until you review the list and confirm; files go to the trash.

## Run

Requires the .NET 10 SDK. From the repository root:

```sh
dotnet run --project src/PhotoSift.Desktop
```

(Plain `dotnet run` only works from inside `src/PhotoSift.Desktop`; the repository root contains the solution, not a runnable project.)

## Build and test

```sh
dotnet build PhotoSift.sln
dotnet test PhotoSift.sln
```

## Download

Prebuilt apps for Windows, macOS, and Linux are on the [Releases page](https://github.com/ChiliMonanta/photo-sift/releases). They are not code-signed yet; each release explains how to open the app the first time.

## Making a release

1. Make sure `main` is green and contains everything for the release.
2. Tag and push (use a suffix such as `-rc.1` for a pre-release):
   ```sh
   git tag v0.1.0
   git push origin v0.1.0
   ```
3. The [Release workflow](.github/workflows/release.yml) runs the tests, builds all platforms, and creates a **draft** release with the packages, checksums, and generated notes.
4. Review the draft on GitHub and click **Publish release**.

To try the packaging without releasing, run the Release workflow manually from the Actions tab; the packages are attached to the run as artifacts.

## Import from phone

The **Import from phone** tab copies photos and videos from an Android phone or iPhone (Windows), or from any folder such as a memory card. Connect the phone with a USB cable and unlock it (Android: choose "File transfer"; iPhone: tap "Trust" and set Settings > Photos > Transfer to Mac or PC to "Keep Originals"), click **Refresh**, choose the phone, and click **Start copy**. To copy only some files, click **Check** first: it lists the new files with checkboxes, and you can tick files by hand or select a share of them (5–50 %, the newest or spread over time).

Copying never changes anything on the phone. Files imported before are skipped, and if the import is interrupted, clicking **Start copy** again continues where it stopped; a file whose copy was cut off is copied again, so no broken files are left behind.

To free space on the phone, tick **Remove from the phone after copying** before **Start copy**, or do it later: click **Find copied files** to see which files were copied, then **Remove copied files…**. Only files whose copy on the computer is checked (same MD5 as when it was copied, and unchanged on the phone) are removed, and you are asked first. **Files deleted from a phone cannot be restored**, since phones have no trash over USB; from a folder or memory card they go to the trash.

![The Import from phone tab after copying three new files from a phone](docs/images/import-from-phone.png)

## Sort photos

The **Sort photos** tab shows the folders in your photo folder and the photos in the selected folder. Create a folder, then drag photos onto it (or select photos, choose the folder under **Move selected to**, and click **Move**). Nothing is overwritten (a taken name gets a number), files are only moved within the same drive, and **Undo last move** puts the photos back. Folders can also be renamed, and deleted (after a question, to the trash).

The info bar under the photos shows the selected photo's size, dimensions, when it was taken, the camera, and where (with a link to the map); with several selected, their count, total size and dates. Turn it off with **ⓘ Info**.

Folders you sort into often can be added to **★ Favorites** above the tree (click the ☆ next to a folder). Drop photos on a favorite, or select photos and press **Ctrl+1 … Ctrl+9** to move them to favorite 1 to 9.

Select photos as in File Explorer: click, **Ctrl**+click to add, **Shift**+click for a range, or tick the checkbox in a photo's corner. The arrow keys move between photos (a frame shows which one), **Space** adds or removes it, **Ctrl+A** selects all, and **Delete** (or the **Move to trash** button) moves the selected photos to the trash at once, like File Explorer (restore them from the trash if needed). Folders are made and renamed directly in the tree, as in File Explorer: click the new-folder icon above the tree (or press Ctrl+Shift+N), or select a folder and press F2 (Enter on macOS), type the name and press Enter (Esc cancels). Right-click a folder for New folder, Rename and **Delete folder…**, which deletes a whole folder after a question. Drag a folder onto another folder to move it there (onto the top folder to move it out); hold it over a closed folder for a moment to open it.

## Google Drive (in development)

PhotoSift can scan folders in your own My Drive, read-only, together with local folders, and upload photos to Drive (Windows only for now). Click **Connect Google Drive…**, sign in in your browser, then **Browse Google Drive…** to add Drive folders to scan or as master folders. Hashes come from Drive's metadata, so no photos are downloaded. Duplicates in Drive can be marked like local ones and go to the **Google Drive trash** (restorable there for 30 days), never deleted for good; each is checked against the scan first, and at least one copy of every photo is always kept. A sign-in from before uploading existed is read-only: click **Allow uploads…** to also allow moving Drive files to the trash.

The **Upload to Google Drive** tab shows the folders on your computer next to your Google Drive folders. Drag a local folder onto a Drive folder and choose **Put the photos in "…"** (they go straight into that folder, merged with what is there) or **Create the folder "…" in "…"** (they go into a new folder with the local folder's name). The folder is added to the upload queue; click **Upload** when the queue is ready, nothing is uploaded before that. Subfolders keep their structure, and Drive folders with the same name are reused. PhotoSift warns you if you queue the same folder (or a folder inside it) for two places. Photos whose contents are already anywhere in that Drive folder are skipped, and an interrupted upload continues where it stopped. A good order is: import from the phone, remove duplicates, then upload. Nothing in Google Drive is changed or deleted.

To free space on your computer, tick **Move to trash after upload** for a queued folder (or for all folders you add, with the checkbox next to "Upload queue"). After asking, PhotoSift uploads the folder and then moves its photos and videos to the trash, but only those whose contents Google Drive has, checked by MD5. Folders left empty go to the trash too (never one that was empty before, or the folder shown in the tab). Everything else is kept. If you forgot to tick it, select the folder in the queue (or the local and Drive folders in the two trees) and click **Move uploaded to trash…**.

Google Drive support needs a Google OAuth client. The credentials are not in this repository; to build with Drive support (for example in a fork), create your own client by following [docs/google-oauth-setup.md](docs/google-oauth-setup.md).
