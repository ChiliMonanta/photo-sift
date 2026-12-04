# PhotoSift

**Get your photo library in order — safely.** PhotoSift copies photos and videos off your phone, finds and removes duplicate copies, helps you sort everything into folders, and backs it up to Google Drive. It never deletes a photo for good: anything you remove goes to the trash, where you can get it back.

![Sorting photos into folders, with favorite folders and the selected photo's date, camera and place](docs/images/sort-photos.png)

_All screenshots show generated demo pictures._

## What it does

### 📱 Import from your phone

Plug in your Android phone or iPhone with a USB cable and copy its photos and videos to your computer. PhotoSift remembers what it has already copied, so the next import only takes what is new, and an interrupted copy simply continues. You can pick just some files, or a share of them spread over time. To free space on the phone, PhotoSift can remove the files it has copied — but only after checking that the copy on your computer is complete and identical.

![Importing new photos from a phone](docs/images/import-from-phone.png)

### 🔍 Find and remove duplicates

The same photo often ends up in several places: an old laptop, a phone backup, a download folder. PhotoSift scans your folders (and Google Drive) and finds files that are exactly the same, whatever their name. Tell it which folders hold your "real" library, and it marks the copies elsewhere for you — or right-click a photo to keep it and mark the rest. Nothing is deleted until you have reviewed the list, and at least one copy of every photo is always kept.

![Groups of identical photos, with the copies outside the master folder marked for deletion](docs/images/find-duplicates.png)

### 🗂️ Sort into folders

Browse your photos as thumbnails and drag them into folders, or select them and press **Ctrl+1 … 9** to send them to your favorite folders. It works like File Explorer: click, Ctrl+click and Shift+click to select, arrow keys to move, Delete to send photos to the trash, and **Undo** if you moved something by mistake. Videos show a preview frame, and double-clicking a photo or video opens it in your usual app. An info bar shows when and where each photo was taken, with which camera, and opens the place on a map. Create, rename and move folders right in the folder tree.

### ☁️ Back up to Google Drive

Your Google Drive folder sits right in the folder tree, next to the folders on your computer. Drag photos from the Inbox onto a Drive folder and they wait there in the **Outbox**, marked as not uploaded yet, until you click **Upload** — after a review of exactly what will be sent. Photos that are already in Drive are skipped — even if they have another name or sit in another folder — so nothing ends up there twice. Uploads are fast (several files at a time) and can be stopped and resumed at any time. Every uploaded file is checked against the original. Once your photos are safely in Drive, PhotoSift can move them off your computer to free space.

## Safe by design

- **Nothing is deleted for good.** Removed photos go to your computer's trash or the Google Drive trash, and you can restore them. (The one exception is removing photos from a phone after copying them, since phones have no trash over USB; PhotoSift checks the copy first and always asks.)
- **You decide.** PhotoSift suggests; nothing is removed until you confirm.
- **It double-checks.** A file is compared by its contents right before it is removed, and anything that changed is left alone. Every upload is verified against the original.
- **Interruptions are fine.** Copies and uploads continue where they stopped, without leaving broken or duplicate files behind.
- **Your photos stay yours.** Photos leave your computer only when you upload them to your own Google Drive.

## Download

Get PhotoSift for **Windows**, **macOS** or **Linux** from the [Releases page](https://github.com/ChiliMonanta/photo-sift/releases). The apps are not code-signed yet, so your system may warn you the first time you open one; each release explains how to open it.

Importing directly from a phone and Google Drive currently work on **Windows**. On macOS and Linux you can import from a folder or a memory card, and find duplicates and sort photos as usual.

PhotoSift is under active development. Feedback and bug reports are welcome on the [Issues page](https://github.com/ChiliMonanta/photo-sift/issues).

## License

PhotoSift is free and open source under the [MIT License](LICENSE).

---

**Developers:** see [docs/development.md](docs/development.md) for building, testing, releasing and setting up Google Drive access.
