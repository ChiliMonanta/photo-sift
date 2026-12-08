# Developing PhotoSift

PhotoSift is a cross-platform desktop app built with **.NET 10** and **Avalonia UI** (MVVM with CommunityToolkit.Mvvm). The product requirements are in [SPEC.md](../SPEC.md), which is the source of truth for how each feature should behave.

## Repository layout

| Path | What it holds |
|---|---|
| `src/PhotoSift.Core` | Platform-independent logic: scanning and hashing, safe deletion, phone import, sorting, Google Drive (scan, upload), photo metadata (EXIF, HEIC, MP4/MOV). |
| `src/PhotoSift.Desktop` | The Avalonia app: view models, views, and platform services (trash, phones over USB, token storage, thumbnails). |
| `src/PhotoSift.Tests` | xUnit tests for Core and the view models, using generated files and a simulated Google Drive. |
| `samples/test-photos` | Small generated sample images used by tests. |
| `build/` | Packaging resources (e.g. the macOS app bundle). |
| `.github/workflows` | `pr-check.yml` (build and test on Windows, macOS and Linux) and `release.yml`. |

## Run

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). From the repository root:

```sh
dotnet run --project src/PhotoSift.Desktop
```

Plain `dotnet run` only works from inside `src/PhotoSift.Desktop`; the repository root contains the solution, not a runnable project.

## Build and test

```sh
dotnet build PhotoSift.sln
dotnet test PhotoSift.sln
```

Tests only use generated files and temporary folders, never a real photo library. Google Drive is simulated (`FakeDriveApi` in the tests), so no network or account is needed.

## Contributing

- Read [SPEC.md](../SPEC.md) before changing a feature, and update it when requirements change.
- Work on a branch and open a pull request; the PR check builds and tests on all three platforms.
- Add or update focused tests for every behavior change.
- Safety rules that must hold: files are only ever moved to the OS trash (or the Google Drive trash), never deleted permanently — the sole exception is removing verified copies from a phone, which always asks first. Files are checked against their scanned hash right before they are moved, and nothing is deleted from incomplete or canceled scans.

## Google Drive access

Google Drive support needs a Google OAuth client (client ID and secret). The credentials are not in this repository. To build with Drive support, for example in a fork, create your own client by following [google-oauth-setup.md](google-oauth-setup.md). Without credentials the app still runs; Drive features say they are unavailable.

## Making a release

1. Make sure `main` is green and contains everything for the release.
2. Tag and push (use a suffix such as `-rc.1` for a pre-release):
   ```sh
   git tag v0.1.0
   git push origin v0.1.0
   ```
3. The [Release workflow](../.github/workflows/release.yml) runs the tests, builds all platforms, and creates a **draft** release with the packages, checksums, and generated notes.
4. Review the draft on GitHub and click **Publish release**.

To try the packaging without releasing, run the Release workflow manually from the Actions tab; the packages are attached to the run as artifacts.

## Screenshots

The screenshots in [docs/images](images) are made with Avalonia's headless renderer from generated pictures, a demo drive letter (`P:`, a `subst` of an empty temporary folder) and a simulated Google account (`user@example.com`), so they never contain personal paths or photos.

They are made by `ReadmeScreenshots` in the test project, which renders the real window. It runs only on Windows and only when `PHOTOSIFT_SCREENSHOTS` names the folder to write to (`P:` must be free); in other test runs it does nothing. To make them again, from the repository root in PowerShell:

```powershell
$env:PHOTOSIFT_SCREENSHOTS = "$PWD\docs\images"
dotnet test src/PhotoSift.Tests --filter ReadmeScreenshots
Remove-Item Env:PHOTOSIFT_SCREENSHOTS
```
