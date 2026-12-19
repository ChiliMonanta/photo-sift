# Claude Code Instructions

## Language
- Write all code, comments, documentation, commit messages, and user-facing responses in English.

## Project requirements
- Read `SPEC.md` before implementing features. It is the source of truth for product requirements.
- Keep the first release focused on scanning selected local folders for exact image duplicates. Google Drive and event-based photo organization are post-MVP.
- Follow the .NET 10, Avalonia UI, and MVVM technology choices in `SPEC.md`.

## Safety and reliability
- Never permanently delete user files. Deletion must move files to the operating system's trash and require explicit user confirmation.
  - Approved by the project owner, like File Explorer: in **Sort photos**, the Delete key moves the selected photos to the OS trash without asking. They must still only go to the trash (never permanently), and files that changed since they were shown are kept.
  - Approved by the project owner: in **Organize**, uploaded photos are moved to the OS trash on this computer right after the upload (except photos from a photo folder set to **Keep photos in this folder**, which are never moved to the trash by a run), without a question of their own; the one question before the queue runs says so (with up to how many, from the Outbox; the exact numbers are in the result), and **Run** in it is the confirmation. They must still only go to the trash (never permanently), and only when read and hashed again unchanged since the upload and Google Drive is asked again right before that it has them; others are kept and reported.
  - Approved by the project owner: in **Organize**, when running the queue would move a photo into a folder on this computer that already has a file with its name and the same contents (same size and MD5; also approved: for an iPhone JPEG, the same bytes except Apple's Live Photo ID, see below), the photo is moved to the OS trash instead of becoming an `IMG_1 (2).jpg` duplicate, without a question of its own; the one question before the queue runs says that this can happen (how many is known only once the photos are checked, so the exact number is in the result), and **Run** in it is the confirmation. It must still only go to the trash (never permanently), and only when both files are read and hashed again right before and still match; otherwise it is kept and reported. The file already in the folder is never touched.
  - The one exception to trash-only, approved by the project owner: **Remove copied files** on the Import tab deletes files from a phone permanently (phones have no trash over USB). It must stay limited to files whose copy in the destination folder is verified (copied in the same run with the copy's MD5 matching the data read, or read from the phone again with the same MD5 as the copy), and must always ask first, saying that the deletion is permanent.
  - Approved by the project owner: an iPhone writes a new Live Photo ID (tag 0x0011 in Apple's EXIF maker note) into a JPEG each time it sends it. Wherever files are compared (Find duplicates, Import, removing from the phone, Organize's same-photo rule), two JPEGs with Apple's maker note that are the same size and identical except those 36 bytes count as the same photo. Nothing else may ever be left out of a comparison, and files without Apple's maker note (e.g. Android) are compared by MD5 alone.
- Revalidate a file against its scanned hash before moving it to the trash. Skip changed, missing, or unreadable files and report why.
- Do not allow deletion from canceled or incomplete scans.
- Test file operations only with temporary/generated test images, never with a user's personal photo library.
- Surface errors; do not silently ignore failures or report success when an operation failed.

## Development workflow
- Keep changes focused and consistent with the existing architecture and conventions.
- Add or update focused tests for behavior changes.
- Run the relevant build and tests after code changes, and report the commands and results.
- Update `SPEC.md` when product requirements change.
