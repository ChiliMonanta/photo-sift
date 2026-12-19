# PhotoSift

**Get every photo off your phone, rid of duplicates, sorted into folders and backed up to Google Drive — without ever losing one.**

PhotoSift is a free desktop app that does it in three steps: **import** from your phone, **find duplicates**, and **organize** into folders on your computer and in Google Drive. It checks every file before it touches it, and nothing is ever deleted for good: what you remove goes to the trash.

**[Download PhotoSift](https://github.com/ChiliMonanta/photo-sift/releases/latest)** for Windows, macOS or Linux — free and open source.

![Organize: the Inbox, your folders and Google Drive side by side, with photos waiting to be moved and uploaded](docs/images/organize.png)

_All screenshots show generated demo pictures._

## How it works

### 1 · Import from your phone

Plug in your Android phone or iPhone and copy its photos and videos. PhotoSift only takes what is new, picks up where an interrupted copy stopped, and can free up the phone afterwards — only for files whose copy is verified.

![Importing new photos from a phone](docs/images/import-from-phone.png)

### 2 · Find duplicates

PhotoSift finds files that are exactly the same, whatever their name, across your folders and Google Drive. Mark the folders that hold your real library, and it marks the copies elsewhere for you. You review the list before anything is moved to the trash, and one copy of every photo is always kept.

![Groups of identical photos, with the copies outside the master folder marked](docs/images/find-duplicates.png)

### 3 · Organize and back up

Drag photos from the Inbox onto folders on your computer or in Google Drive, or send them to a favorite with **Ctrl+1…9**. They wait in the **Outbox** until you run the queue: one question, then it runs to the end by itself, step by step, each upload checked against the original. Uploaded photos can leave your computer to free space.

![The one question before anything is moved or uploaded](docs/images/organize-run-queue.png)

## Safe by design

- **Nothing is deleted for good** — removed files go to the trash or the Google Drive trash. (Freeing up a phone is the one exception, since phones have no trash; PhotoSift verifies the copy first and always asks.)
- **You decide** — nothing is moved, uploaded or removed until you have reviewed it.
- **It double-checks** — files are compared by their contents right before anything happens to them; changed files are left alone.
- **Your photos stay yours** — they only leave your computer when you upload them to your own Google Drive.

## Download

Get the latest version from the **[Releases page](https://github.com/ChiliMonanta/photo-sift/releases/latest)**. No installation is needed: unzip and run. The apps are not code-signed yet, so your system may warn you the first time; the release page explains how to open it. PhotoSift tells you when a new version is out.

Importing straight from a phone and Google Drive currently work on **Windows**. On macOS and Linux you can import from a folder or memory card, find duplicates and organize as usual.

Questions, bugs and ideas are welcome on the [Issues page](https://github.com/ChiliMonanta/photo-sift/issues).

## License

Free and open source under the [MIT License](LICENSE).

<sub>Building PhotoSift yourself? See the [developer docs](docs/development.md).</sub>
